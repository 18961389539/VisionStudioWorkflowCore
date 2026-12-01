using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 自定义协议通信（device.tcpRequest / device.udpMessage / device.serialPort）测试。
///
/// TCP/UDP 用本机回环真实收发（不是 mock 传输层），覆盖终止符、固定长度、超时、超限、
/// 正则校验与"必须匹配"策略；串口因 CI 无硬件只验证配置校验与错误归类。
/// </summary>
public sealed class CustomProtocolNodeTests
{
    [Fact]
    public async Task Tcp_SendsTerminatedRequestAndStripsReplyTerminator()
    {
        await using var server = new LoopbackTcpServer(reply: Encoding.UTF8.GetBytes("PONG\r\n"));
        var result = await Run(new TcpRequestNode(),
            Def(new() { ["host"] = "127.0.0.1", ["port"] = server.Port, ["payload"] = "PING", ["sendTerminator"] = "crlf", ["expectPattern"] = "^PONG$", ["requireMatch"] = true }));

        Assert.Equal("PONG", result.Outputs["response"].Require<string>("response"));
        Assert.Equal(4L, result.Outputs["bytesRead"].Require<long>("bytesRead"));
        Assert.True(result.Outputs["matched"].Require<bool>("matched"));
        // 请求按配置带上了 CRLF。
        Assert.Equal("PING\r\n", Encoding.UTF8.GetString(server.LastRequest!));
    }

    [Fact]
    public async Task Tcp_SupportsHexPayloadAndFixedLengthReply()
    {
        await using var server = new LoopbackTcpServer(reply: [0x02, 0x41, 0x03]);
        var result = await Run(new TcpRequestNode(),
            Def(new()
            {
                ["host"] = "127.0.0.1", ["port"] = server.Port,
                ["payload"] = "02 31 03", ["payloadEncoding"] = "hex",
                ["readMode"] = "fixedLength", ["readLength"] = 3
            }));

        Assert.Equal(new byte[] { 0x02, 0x31, 0x03 }, server.LastRequest);
        Assert.Equal("02 41 03", result.Outputs["responseHex"].Require<string>("responseHex"));
    }

    [Fact]
    public async Task Tcp_FailsWithActionableMessageWhenPeerDoesNotReply()
    {
        await using var server = new LoopbackTcpServer(reply: null); // 接受连接但永不回复
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new TcpRequestNode(),
            Def(new() { ["host"] = "127.0.0.1", ["port"] = server.Port, ["payload"] = "PING", ["timeoutMs"] = 300 })));

        Assert.Contains("timed out after 300 ms", error.Message);
        // 超时后必须提示"请求可能已到达对端"，避免上层自动重发造成重复动作。
        Assert.Contains("may already have reached", error.Message);
    }

    [Theory]
    [InlineData("fixedLength", "readLength=4")]
    [InlineData("untilTerminator", "configured terminator")]
    public async Task Tcp_FailsWhenPeerClosesBeforeCompleteResponse(string readMode, string expectedMessage)
    {
        await using var server = new LoopbackTcpServer(reply: Encoding.UTF8.GetBytes("OK"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new TcpRequestNode(),
            Def(new()
            {
                ["host"] = "127.0.0.1", ["port"] = server.Port, ["payload"] = "PING",
                ["readMode"] = readMode, ["readLength"] = 4, ["timeoutMs"] = 5000
            })));

        Assert.Contains(expectedMessage, error.Message);
        Assert.Contains("may already have reached", error.Message);
        Assert.Equal("PING", Encoding.UTF8.GetString(server.LastRequest!));
    }

    [Fact]
    public async Task Tcp_RejectsOversizedReply()
    {
        await using var server = new LoopbackTcpServer(reply: Encoding.UTF8.GetBytes(new string('x', 64) + "\r\n"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new TcpRequestNode(),
            Def(new() { ["host"] = "127.0.0.1", ["port"] = server.Port, ["payload"] = "PING", ["maxResponseBytes"] = 16 })));

        Assert.Contains("maxResponseBytes", error.Message);
    }

    [Fact]
    public async Task Tcp_RequireMatchTurnsMismatchIntoFailure()
    {
        // 回环服务器一次只接受一条连接，因此每次请求都用独立实例。
        await using var softServer = new LoopbackTcpServer(reply: Encoding.UTF8.GetBytes("ERR\r\n"));
        // 默认只置 matched=false，不打断流程。
        var soft = await Run(new TcpRequestNode(),
            Def(new() { ["host"] = "127.0.0.1", ["port"] = softServer.Port, ["payload"] = "PING", ["expectPattern"] = "^OK$" }));
        Assert.False(soft.Outputs["matched"].Require<bool>("matched"));

        await using var strictServer = new LoopbackTcpServer(reply: Encoding.UTF8.GetBytes("ERR\r\n"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new TcpRequestNode(),
            Def(new() { ["host"] = "127.0.0.1", ["port"] = strictServer.Port, ["payload"] = "PING", ["expectPattern"] = "^OK$", ["requireMatch"] = true })));
        Assert.Contains("did not match expectPattern", error.Message);
        Assert.Contains("may already have reached the peer", error.Message);
    }

    [Fact]
    public async Task Tcp_RejectsInvalidConfigurationBeforeTouchingNetwork()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new TcpRequestNode(),
            Def(new() { ["port"] = 0, ["payload"] = "X" })));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new TcpRequestNode(),
            Def(new() { ["port"] = 5000, ["readMode"] = "fixedLength", ["readLength"] = 0, ["payload"] = "X" })));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new TcpRequestNode(),
            Def(new() { ["port"] = 5000, ["payload"] = "0D0", ["payloadEncoding"] = "hex" })));
        // 固定序号字段必须搭配相关号格式；在触网之前拒绝。
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new TcpRequestNode(),
            Def(new() { ["port"] = 5000, ["payload"] = "X", ["responseSequenceOffset"] = 0 })));
    }

    [Fact]
    public async Task Tcp_ResponseSequenceOffsetLocatesTheExactSequenceField()
    {
        // 序号使用精确相关字段定位，而非整包子串：正确序号出现在别的字段也要拒绝。
        await using var exact = new LoopbackTcpServer(request =>
        {
            var sequence = Encoding.ASCII.GetString(request)[4..]; // 请求为 "PING" + ascii 序号
            return Encoding.ASCII.GetBytes("R" + sequence + "\r\n");
        });
        var ok = await Run(new TcpRequestNode(),
            Def(new()
            {
                ["host"] = "127.0.0.1", ["port"] = exact.Port, ["payload"] = "PING{sequence}",
                ["sequenceFormat"] = "ascii", ["responseSequenceOffset"] = 1
            }));
        Assert.Equal("R" + ok.Outputs["sequence"].Require<long>("sequence"), ok.Outputs["response"].Require<string>("response"));

        await using var wrongField = new LoopbackTcpServer(request =>
        {
            var sequence = Encoding.ASCII.GetString(request)[4..];
            return Encoding.ASCII.GetBytes(sequence + "X0000\r\n"); // 序号在字段 0，配置却指向字段 5
        });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new TcpRequestNode(),
            Def(new()
            {
                ["host"] = "127.0.0.1", ["port"] = wrongField.Port, ["payload"] = "PING{sequence}",
                ["sequenceFormat"] = "ascii", ["responseSequenceOffset"] = 5
            })));
        Assert.Contains("does not echo", error.Message);
    }

    [Fact]
    public async Task Tcp_ResponseSequenceOffsetRejectsWrongBinaryField()
    {
        // binary2 序号同样按固定偏移定位，而不是整包 IndexOf。
        await using var exact = new LoopbackTcpServer(request =>
        {
            var echo = request[^2..]; // 请求尾部即 binary2 序号
            return new byte[] { 0xAA, echo[0], echo[1], 0x0D, 0x0A };
        });
        var ok = await Run(new TcpRequestNode(),
            Def(new()
            {
                ["host"] = "127.0.0.1", ["port"] = exact.Port, ["payload"] = "PING",
                ["sequenceFormat"] = "binary2", ["responseSequenceOffset"] = 1
            }));
        Assert.Equal(3L, ok.Outputs["bytesRead"].Require<long>("bytesRead"));

        await using var wrongField = new LoopbackTcpServer(request =>
        {
            var echo = request[^2..];
            return new byte[] { 0xAA, (byte)(echo[0] + 1), echo[1], echo[0], echo[1], 0x0D, 0x0A }; // 真序号在偏移 3
        });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new TcpRequestNode(),
            Def(new()
            {
                ["host"] = "127.0.0.1", ["port"] = wrongField.Port, ["payload"] = "PING",
                ["sequenceFormat"] = "binary2", ["responseSequenceOffset"] = 1
            })));
        Assert.Contains("does not echo", error.Message);
    }

    [Fact]
    public async Task Udp_SendsDatagramAndReadsReply()
    {
        using var responder = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)responder.Client.LocalEndPoint!).Port;
        var responderTask = Task.Run(async () =>
        {
            var received = await responder.ReceiveAsync();
            await responder.SendAsync(Encoding.UTF8.GetBytes("ACK"), received.RemoteEndPoint);
        });

        // 未关联应答只在显式旧协议模式（sequenceFormat=none + allowUncorrelatedReply）下放行。
        var result = await Run(new UdpMessageNode(),
            Def(new() { ["host"] = "127.0.0.1", ["port"] = port, ["payload"] = "HELLO", ["sequenceFormat"] = "none", ["allowUncorrelatedReply"] = true }));
        await responderTask;

        Assert.Equal("ACK", result.Outputs["response"].Require<string>("response"));
        Assert.True(result.Outputs["matched"].Require<bool>("matched"));
    }

    [Fact]
    public async Task Udp_DefaultsToCorrelatedSequenceAndConfirmsOnlyEchoedReplies()
    {
        // 默认关联号：请求携带序号，应答必须回显才算已关联；未关联数据报持续丢弃。
        using var responder = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)responder.Client.LocalEndPoint!).Port;
        var responderTask = Task.Run(async () =>
        {
            var received = await responder.ReceiveAsync();
            var sequence = Encoding.ASCII.GetString(received.Buffer)[5..]; // "HELLO" + ascii 序号
            await responder.SendAsync(Encoding.ASCII.GetBytes("OLD"), received.RemoteEndPoint);
            await responder.SendAsync(Encoding.ASCII.GetBytes("ACK" + sequence), received.RemoteEndPoint);
        });

        var result = await Run(new UdpMessageNode(),
            Def(new() { ["host"] = "127.0.0.1", ["port"] = port, ["payload"] = "HELLO", ["timeoutMs"] = 2000 }));
        await responderTask;

        Assert.Equal("ACK" + result.Outputs["sequence"].Require<long>("sequence"), result.Outputs["response"].Require<string>("response"));
        Assert.Equal("responseConfirmed", result.Outputs["requestState"].Require<string>("requestState"));
        Assert.Equal(0L, result.Outputs["warningCount"].Require<long>("warningCount"));
    }

    [Fact]
    public async Task Udp_ExplicitNoneModeIsMarkedUncorrelatedWithWarning()
    {
        // sequenceFormat=none 不应声称响应已关联：放行时标 responseUncorrelated 并输出警告。
        using var responder = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)responder.Client.LocalEndPoint!).Port;
        var responderTask = Task.Run(async () =>
        {
            var received = await responder.ReceiveAsync();
            await responder.SendAsync(Encoding.UTF8.GetBytes("ACK"), received.RemoteEndPoint);
        });

        var result = await Run(new UdpMessageNode(),
            Def(new() { ["host"] = "127.0.0.1", ["port"] = port, ["payload"] = "HELLO", ["sequenceFormat"] = "none", ["allowUncorrelatedReply"] = true }));
        await responderTask;

        Assert.Equal("responseUncorrelated", result.Outputs["requestState"].Require<string>("requestState"));
        Assert.True(result.Outputs["warningCount"].Require<long>("warningCount") > 0);
        Assert.Contains("legacy", result.Outputs["warnings"].Require<string>("warnings"));
    }

    [Fact]
    public async Task Udp_RefusesUncorrelatedRepliesUnlessExplicitlyEnabled()
    {
        using var sink = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)sink.Client.LocalEndPoint!).Port;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new UdpMessageNode(),
            Def(new() { ["host"] = "127.0.0.1", ["port"] = port, ["payload"] = "HELLO", ["sequenceFormat"] = "none" })));
        Assert.Contains("uncorrelatedReplyRefused", error.Message);
    }

    [Fact]
    public async Task Udp_CanSendWithoutWaitingForReply()
    {
        using var sink = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)sink.Client.LocalEndPoint!).Port;

        var result = await Run(new UdpMessageNode(),
            Def(new() { ["host"] = "127.0.0.1", ["port"] = port, ["payload"] = "FIRE", ["expectReply"] = false }));

        Assert.Equal(0L, result.Outputs["bytesRead"].Require<long>("bytesRead"));
        var received = await sink.ReceiveAsync();
        Assert.Equal("FIRE" + result.Outputs["sequence"].Require<long>("sequence"), Encoding.UTF8.GetString(received.Buffer));
    }

    [Fact]
    public async Task Tcp_UntilTerminatorReturnsFirstFrameAndReportsTrailingBytes()
    {
        await using var server = new LoopbackTcpServer(reply: Encoding.UTF8.GetBytes("OK1\r\nOK2\r\n"));
        var result = await Run(new TcpRequestNode(),
            Def(new() { ["host"] = "127.0.0.1", ["port"] = server.Port, ["payload"] = "PING" }));

        Assert.Equal("OK1", result.Outputs["response"].Require<string>("response"));
        Assert.Equal(5L, result.Outputs["trailingBytes"].Require<long>("trailingBytes"));
        Assert.Equal("4F 4B 32 0D 0A", result.Outputs["trailingHex"].Require<string>("trailingHex"));
        Assert.Contains("trailingBytes", result.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public void ProtocolProfileValidatesPrefixSuffixLengthChecksumAndSequenceOffset()
    {
        var payload = Encoding.ASCII.GetBytes("123456789");
        // CRC-16/MODBUS("123456789") = 0x4B37, stored little-endian.
        var frame = new byte[] { 0x02 }.Concat(payload).Concat(new byte[] { 0x37, 0x4B }).Concat(new byte[] { 0x03 }).ToArray();
        var profile = new ProtocolFraming.ResponseProfile([0x02], [0x03], frame.Length, "crc16modbus", -1);
        Assert.Null(ProtocolFraming.ValidateResponseProfile(frame, profile, "none", 0));

        var badCrc = (byte[])frame.Clone();
        badCrc[^2] ^= 0xFF;
        Assert.Contains("checksum", ProtocolFraming.ValidateResponseProfile(badCrc, profile, "none", 0));
        Assert.Contains("length", ProtocolFraming.ValidateResponseProfile(frame, profile with { FrameLength = 3 }, "none", 0));

        var badPrefix = (byte[])frame.Clone();
        badPrefix[0] = 0x01;
        Assert.Contains("prefix", ProtocolFraming.ValidateResponseProfile(badPrefix, profile with { Checksum = "none" }, "none", 0));
        var badSuffix = (byte[])frame.Clone();
        badSuffix[^1] = 0x04;
        Assert.Contains("suffix", ProtocolFraming.ValidateResponseProfile(badSuffix, profile with { Checksum = "none" }, "none", 0));

        var sequenceFrame = Encoding.ASCII.GetBytes("X42Y");
        var atOffset = new ProtocolFraming.ResponseProfile([], [], 0, "none", 1);
        Assert.Null(ProtocolFraming.ValidateResponseProfile(sequenceFrame, atOffset, "ascii", 42));
        Assert.Contains("does not echo", ProtocolFraming.ValidateResponseProfile(sequenceFrame, atOffset, "ascii", 43));

        var xorFrame = new byte[] { (byte)'A', (byte)'B', (byte)('A' ^ 'B') };
        var xorProfile = new ProtocolFraming.ResponseProfile([], [], 0, "xor8", -1);
        Assert.Null(ProtocolFraming.ValidateResponseProfile(xorFrame, xorProfile, "none", 0));
        xorFrame[^1] = 0;
        Assert.Contains("checksum", ProtocolFraming.ValidateResponseProfile(xorFrame, xorProfile, "none", 0));
    }

    [Fact]
    public async Task Serial_ValidatesConfigurationWithoutHardware()
    {
        // CI 没有串口硬件：只验证配置校验与错误归类，不做真实 I/O。
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new SerialRequestNode(),
            Def(new() { ["portName"] = "  ", ["payload"] = "X" })));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new SerialRequestNode(),
            Def(new() { ["portName"] = "COM1", ["payload"] = "X", ["parity"] = "wat" })));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new SerialRequestNode(),
            Def(new() { ["portName"] = "COM1", ["payload"] = "X", ["readMode"] = "fixedLength", ["readLength"] = 0 })));
        // A fixed sequence field needs a correlation format; the check must run before opening the port.
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new SerialRequestNode(),
            Def(new() { ["portName"] = "COM1", ["payload"] = "X", ["responseSequenceOffset"] = 0 })));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new SerialRequestNode(),
            Def(new() { ["portName"] = "COM1", ["payload"] = "X", ["responseChecksum"] = "md5" })));
    }

    [Fact]
    public void Catalog_DeclaresProtocolNodesAsDeviceActions()
    {
        foreach (var type in new[] { "device.tcpRequest", "device.udpMessage", "device.serialPort" })
        {
            var item = BuiltInNodeCatalog.Require(type);
            var action = Assert.Single(item.Actions!);
            Assert.Equal(NodeActionKind.DeviceWrite, action.Kind);
            var resource = Assert.Single(item.Resources!);
            Assert.Equal("device", resource.Kind);
            Assert.Equal("deviceId", resource.Parameter);
        }
    }

    // ===== 夹具 =====

    private sealed class LoopbackTcpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private readonly byte[]? _reply;
        private readonly Func<byte[], byte[]>? _replyBuilder;
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public byte[]? LastRequest { get; private set; }

        public LoopbackTcpServer(byte[]? reply) : this(reply, null) { }

        /// <summary>应答内容依赖请求（例如按请求回显序号字段）时用构造器动态生成。</summary>
        public LoopbackTcpServer(Func<byte[], byte[]> replyBuilder) : this(null, replyBuilder) { }

        private LoopbackTcpServer(byte[]? reply, Func<byte[], byte[]>? replyBuilder)
        {
            _reply = reply;
            _replyBuilder = replyBuilder;
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                try
                {
                    using var client = await _listener.AcceptTcpClientAsync();
                    using var stream = client.GetStream();
                    var buffer = new byte[1024];
                    var read = await stream.ReadAsync(buffer);
                    LastRequest = buffer[..read];
                    var payload = _replyBuilder?.Invoke(LastRequest) ?? _reply;
                    if (payload is null) { await Task.Delay(Timeout.Infinite, _stop.Token); }
                    await stream.WriteAsync(payload);
                    await stream.FlushAsync();
                    await Task.Delay(200);
                }
                catch (Exception) { /* 测试结束时监听被关闭属于正常路径 */ }
            });
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* ignore */ }
            _stop.Dispose();
        }
    }

    private static async Task<NodeExecutorResult> Run(IVisionNodeExecutor executor, NodeDefinition node)
        => await executor.ExecuteAsync(new NodeExecutionContext(new Dictionary<string, VisionValue>()), node, CancellationToken.None);

    private static NodeDefinition Def(Dictionary<string, object> parameters)
    {
        var json = JsonSerializer.Serialize(parameters);
        return new NodeDefinition("n1", "test", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    }
}
