using System.IO.Ports;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 通信节点增强回归：TCP 长连接复用/自动重连/TLS/连接阶段重试、UDP 显式重传与忽略应答统计、
/// 串口环回传输（验证配置传播、帧逻辑、半帧超时）及可选的真实串口硬件环回。
/// </summary>
public sealed class CustomProtocolEnhancementTests
{
    [Fact]
    public async Task Tcp_PersistentModeReusesOneConnectionAcrossRequests()
    {
        await using var server = new PersistentTcpServer(keepAlive: true, useTls: false, certificate: null);
        using var node = new TcpRequestNode();
        var definition = Def(new()
        {
            ["host"] = "127.0.0.1", ["port"] = server.Port, ["payload"] = "PING", ["sendTerminator"] = "crlf",
            ["readTerminator"] = "crlf", ["sequenceFormat"] = "ascii", ["connectionMode"] = "persistent"
        });

        var first = await Run(node, definition);
        var second = await Run(node, definition);

        Assert.False(first.Outputs["connectionReused"].Require<bool>("connectionReused"));
        Assert.True(second.Outputs["connectionReused"].Require<bool>("connectionReused"));
        Assert.Equal(0L, second.Outputs["reconnectCount"].Require<long>("reconnectCount"));
        Assert.Equal(1, server.AcceptedConnections);
        Assert.Equal("ACK" + first.Outputs["sequence"].Require<long>("sequence"), first.Outputs["response"].Require<string>("response"));
        Assert.Equal("ACK" + second.Outputs["sequence"].Require<long>("sequence"), second.Outputs["response"].Require<string>("response"));
    }

    [Fact]
    public async Task Tcp_PersistentModeReconnectsAfterPeerCloses()
    {
        await using var server = new PersistentTcpServer(keepAlive: false, useTls: false, certificate: null);
        using var node = new TcpRequestNode();
        var definition = Def(new()
        {
            ["host"] = "127.0.0.1", ["port"] = server.Port, ["payload"] = "PING", ["sendTerminator"] = "crlf",
            ["readTerminator"] = "crlf", ["sequenceFormat"] = "ascii", ["connectionMode"] = "persistent"
        });

        var first = await Run(node, definition);
        await server.FirstConnectionClosed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(80);

        var second = await Run(node, definition);

        Assert.False(second.Outputs["connectionReused"].Require<bool>("connectionReused"));
        Assert.True(second.Outputs["reconnectCount"].Require<long>("reconnectCount") >= 1);
        Assert.Equal(2, server.AcceptedConnections);
        Assert.EndsWith("ACK" + first.Outputs["sequence"].Require<long>("sequence"), first.Outputs["response"].Require<string>("response"));
        Assert.Equal("ACK" + second.Outputs["sequence"].Require<long>("sequence"), second.Outputs["response"].Require<string>("response"));
    }

    [Fact]
    public async Task Tcp_PersistentModeRequiresCorrelationSequenceBeforeTouchingNetwork()
    {
        using var node = new TcpRequestNode();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(node, Def(new()
        {
            ["host"] = "127.0.0.1", ["port"] = 1, ["payload"] = "PING", ["connectionMode"] = "persistent", ["timeoutMs"] = 50
        })));
        Assert.Contains("requires sequenceFormat other than none", error.Message);
    }

    [Fact]
    public async Task Tcp_TlsSupportsSelfSignedOptInAndRejectsUntrustedByDefault()
    {
        using var certificate = CreateSelfSignedCertificate();
        await using var tlsServer = new PersistentTcpServer(keepAlive: false, useTls: true, certificate: certificate);
        using var node = new TcpRequestNode();

        var ok = await Run(node, Def(new()
        {
            ["host"] = "127.0.0.1", ["port"] = tlsServer.Port, ["payload"] = "PING", ["sendTerminator"] = "crlf",
            ["readTerminator"] = "crlf", ["sequenceFormat"] = "ascii", ["useTls"] = true, ["tlsAllowUntrustedCertificate"] = true
        }));
        Assert.True(ok.Outputs["tls"].Require<bool>("tls"));
        Assert.Equal("ACK" + ok.Outputs["sequence"].Require<long>("sequence"), ok.Outputs["response"].Require<string>("response"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(node, Def(new()
        {
            ["host"] = "127.0.0.1", ["port"] = tlsServer.Port, ["payload"] = "PING", ["sendTerminator"] = "crlf",
            ["readTerminator"] = "crlf", ["sequenceFormat"] = "ascii", ["useTls"] = true, ["timeoutMs"] = 3000
        })));
        Assert.Contains("TLS authentication", error.Message);
        Assert.Contains("requestState=notSent", error.Message);
        Assert.Contains("not sent", error.Message);
    }

    [Fact]
    public async Task Udp_RetransmitsSameDatagramAndReportsAttempts()
    {
        using var responder = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)responder.Client.LocalEndPoint!).Port;
        var received = new List<string>();
        var responderTask = Task.Run(async () =>
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var datagram = await responder.ReceiveAsync(timeout.Token);
                var text = Encoding.UTF8.GetString(datagram.Buffer);
                received.Add(text);
                if (attempt == 1)
                {
                    var sequence = text[5..]; // "HELLO" + ascii sequence
                    await responder.SendAsync(Encoding.ASCII.GetBytes("ACK" + sequence), datagram.RemoteEndPoint, timeout.Token);
                }
            }
        });

        var node = new UdpMessageNode();
        var result = await Run(node, Def(new()
        {
            ["host"] = "127.0.0.1", ["port"] = port, ["payload"] = "HELLO",
            ["timeoutMs"] = 120, ["retries"] = 1, ["retryDelayMs"] = 10
        }));
        await responderTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, received.Count);
        Assert.Equal(received[0], received[1]);
        Assert.Equal(2L, result.Outputs["attempts"].Require<long>("attempts"));
        Assert.Equal(1L, result.Outputs["retransmissions"].Require<long>("retransmissions"));
        Assert.Equal("responseConfirmed", result.Outputs["requestState"].Require<string>("requestState"));
        Assert.Equal("ACK" + result.Outputs["sequence"].Require<long>("sequence"), result.Outputs["response"].Require<string>("response"));
    }

    [Fact]
    public async Task Udp_CountsIgnoredMismatchedReplies()
    {
        using var responder = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)responder.Client.LocalEndPoint!).Port;
        var responderTask = Task.Run(async () =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var received = await responder.ReceiveAsync(timeout.Token);
            var sequence = Encoding.UTF8.GetString(received.Buffer)[5..];
            await responder.SendAsync(Encoding.ASCII.GetBytes("OLD"), received.RemoteEndPoint, timeout.Token);
            await responder.SendAsync(Encoding.ASCII.GetBytes("ACK" + sequence), received.RemoteEndPoint, timeout.Token);
        });

        var node = new UdpMessageNode();
        var result = await Run(node, Def(new()
        {
            ["host"] = "127.0.0.1", ["port"] = port, ["payload"] = "HELLO", ["timeoutMs"] = 2000
        }));
        await responderTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1L, result.Outputs["ignoredReplies"].Require<long>("ignoredReplies"));
        Assert.Equal("ACK" + result.Outputs["sequence"].Require<long>("sequence"), result.Outputs["response"].Require<string>("response"));
    }

    [Fact]
    public async Task Udp_RetriesRequireCorrelatedReplyMode()
    {
        var node = new UdpMessageNode();
        var noReply = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(node, Def(new()
        {
            ["host"] = "127.0.0.1", ["port"] = 9, ["payload"] = "X", ["expectReply"] = false, ["retries"] = 1
        })));
        Assert.Contains("retries requires expectReply=true", noReply.Message);

        var legacy = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(node, Def(new()
        {
            ["host"] = "127.0.0.1", ["port"] = 9, ["payload"] = "X", ["sequenceFormat"] = "none",
            ["allowUncorrelatedReply"] = true, ["retries"] = 1
        })));
        Assert.Contains("retries requires sequenceFormat other than none", legacy.Message);
    }

    [Fact]
    public async Task Serial_LoopbackTransportVerifiesFramingAndConfigurationPropagation()
    {
        var transport = new LoopbackSerialTransport(request =>
        {
            var text = Encoding.UTF8.GetString(request);
            var sequence = text.StartsWith("PING", StringComparison.Ordinal) ? text[4..^2] : string.Empty;
            return Encoding.ASCII.GetBytes("ACK" + sequence + "\r\n");
        });
        var factory = new LoopbackSerialTransportFactory(transport);
        var node = new SerialRequestNode(transportFactory: factory);

        var result = await Run(node, Def(new()
        {
            ["portName"] = "LOOP1", ["baudRate"] = 115200, ["dataBits"] = 7, ["parity"] = "even",
            ["stopBits"] = "two", ["flowControl"] = "rtscts", ["dtrEnable"] = true, ["rtsEnable"] = false,
            ["payload"] = "PING", ["sendTerminator"] = "crlf", ["readTerminator"] = "crlf",
            ["sequenceFormat"] = "ascii", ["expectPattern"] = "^ACK", ["requireMatch"] = true
        }));

        var settings = Assert.Single(factory.Created);
        Assert.Equal(("LOOP1", 115200, 7, Parity.Even, StopBits.Two), (settings.PortName, settings.BaudRate, settings.DataBits, settings.Parity, settings.StopBits));
        Assert.Equal(Handshake.RequestToSend, settings.Handshake);
        Assert.True(settings.DtrEnable);
        Assert.False(settings.RtsEnable);
        Assert.True(transport.DiscardedBeforeFirstWrite);
        Assert.Equal("PING" + result.Outputs["sequence"].Require<long>("sequence") + "\r\n", Encoding.UTF8.GetString(transport.Written));
        Assert.Equal("ACK" + result.Outputs["sequence"].Require<long>("sequence"), result.Outputs["response"].Require<string>("response"));
        Assert.True(result.Outputs["matched"].Require<bool>("matched"));
    }

    [Theory]
    [InlineData("none", Handshake.None)]
    [InlineData("xonxoff", Handshake.XOnXOff)]
    [InlineData("rtscts", Handshake.RequestToSend)]
    public async Task Serial_MapsFlowControlToHandshake(string flowControl, Handshake expected)
    {
        var transport = new LoopbackSerialTransport(_ => Encoding.ASCII.GetBytes("OK\r\n"));
        var factory = new LoopbackSerialTransportFactory(transport);
        var node = new SerialRequestNode(transportFactory: factory);

        await Run(node, Def(new()
        {
            ["portName"] = "LOOP1", ["payload"] = "PING", ["sendTerminator"] = "crlf",
            ["readTerminator"] = "crlf", ["flowControl"] = flowControl
        }));

        Assert.Equal(expected, Assert.Single(factory.Created).Handshake);
    }

    [Fact]
    public async Task Serial_RejectsPartialFrameAndMarksCommandPossiblyDelivered()
    {
        var transport = new LoopbackSerialTransport(_ => Encoding.ASCII.GetBytes("ACK"), stallAfterReply: true);
        var factory = new LoopbackSerialTransportFactory(transport);
        var node = new SerialRequestNode(transportFactory: factory);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(node, Def(new()
        {
            ["portName"] = "LOOP1", ["payload"] = "PING", ["sendTerminator"] = "crlf",
            ["readTerminator"] = "crlf", ["timeoutMs"] = 500, ["interByteTimeoutMs"] = 100
        })));
        Assert.Contains("terminator", error.Message);
        Assert.Contains("may already have reached the device", error.Message);
    }

    [Fact]
    public async Task Serial_RejectsRtsEnableCombinedWithFlowControl()
    {
        var factory = new LoopbackSerialTransportFactory(new LoopbackSerialTransport(_ => []));
        var node = new SerialRequestNode(transportFactory: factory);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(node, Def(new()
        {
            ["portName"] = "LOOP1", ["payload"] = "PING", ["flowControl"] = "rtscts", ["rtsEnable"] = true
        })));
        Assert.Contains("rtsEnable", error.Message);
        Assert.Empty(factory.Created);
    }

    /// <summary>
    /// 真实串口环回（TX↔RX 物理短接）需现场硬件：设置 VISIONSTUDIO_SERIAL_LOOPBACK_PORT=COMx 后运行；
    /// CI 无硬件时直接返回，不视为失败。
    /// </summary>
    [Fact]
    public async Task Serial_RealHardwareLoopback_WhenConfiguredByEnvironment()
    {
        var port = Environment.GetEnvironmentVariable("VISIONSTUDIO_SERIAL_LOOPBACK_PORT");
        if (string.IsNullOrWhiteSpace(port)) return;

        var node = new SerialRequestNode();
        var result = await Run(node, Def(new()
        {
            ["portName"] = port, ["baudRate"] = 9600, ["payload"] = "PING", ["sendTerminator"] = "crlf",
            ["readTerminator"] = "crlf", ["timeoutMs"] = 2000, ["interByteTimeoutMs"] = 500,
            ["expectPattern"] = "^PING$", ["requireMatch"] = true
        }));
        Assert.Equal("PING", result.Outputs["response"].Require<string>("response"));
    }

    // ===== 夹具 =====

    private sealed class PersistentTcpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private readonly bool _keepAlive;
        private readonly bool _useTls;
        private readonly X509Certificate2? _certificate;
        private int _accepted;

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public int AcceptedConnections => Volatile.Read(ref _accepted);
        public TaskCompletionSource FirstConnectionClosed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public PersistentTcpServer(bool keepAlive, bool useTls, X509Certificate2? certificate)
        {
            _keepAlive = keepAlive;
            _useTls = useTls;
            _certificate = certificate;
            _listener.Start();
            _loop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                    catch (OperationCanceledException) { break; }
                    catch (SocketException) when (_stop.IsCancellationRequested) { break; }
                    Interlocked.Increment(ref _accepted);
                    _ = Task.Run(() => HandleAsync(client));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                // 测试结束关闭监听。
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            var first = true;
            try
            {
                using (client)
                using (var network = client.GetStream())
                {
                    Stream stream = network;
                    SslStream? ssl = null;
                    if (_useTls)
                    {
                        ssl = new SslStream(network, leaveInnerStreamOpen: false);
                        stream = ssl;
                        await ssl.AuthenticateAsServerAsync(_certificate!, false, SslProtocols.Tls12 | SslProtocols.Tls13, false);
                    }
                    using (ssl)
                    using (var reader = new StreamReader(stream, Encoding.UTF8, false, 1024, leaveOpen: true))
                    {
                        var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
                        while (!_stop.IsCancellationRequested)
                        {
                            var line = await reader.ReadLineAsync(_stop.Token);
                            if (line is null) break;
                            var sequence = line.StartsWith("PING", StringComparison.Ordinal) ? line[4..] : string.Empty;
                            await writer.WriteAsync("ACK" + sequence + "\r\n");
                            await writer.FlushAsync(_stop.Token);
                            if (!_keepAlive)
                            {
                                if (first) FirstConnectionClosed.TrySetResult();
                                first = false;
                                break;
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or AuthenticationException)
            {
                if (first) FirstConnectionClosed.TrySetResult();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
            _stop.Dispose();
        }
    }

    private sealed class LoopbackSerialTransport(Func<byte[], byte[]> responder, bool stallAfterReply = false) : ISerialTransport
    {
        private readonly List<byte> _written = [];
        private byte[] _reply = [];
        private int _replyPosition;
        private bool _discarded;

        public bool DiscardedBeforeFirstWrite { get; private set; }
        public bool Opened { get; private set; }
        public bool Closed { get; private set; }
        public byte[] Written => _written.ToArray();
        public string PortName => "LOOP1";
        public bool IsOpen => Opened && !Closed;
        public int ReadTimeout { get; set; }
        public int WriteTimeout { get; set; }

        public void Open() => Opened = true;
        public void Close() => Closed = true;
        public void DiscardInBuffer()
        {
            _discarded = true;
            _replyPosition = 0;
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            if (_replyPosition >= _reply.Length)
            {
                if (stallAfterReply) throw new TimeoutException("loopback read timed out");
                throw new TimeoutException("loopback read timed out");
            }
            buffer[offset] = _reply[_replyPosition++];
            return 1;
        }

        public void Write(byte[] buffer, int offset, int count)
        {
            DiscardedBeforeFirstWrite = _discarded && _written.Count == 0;
            var request = buffer[offset..(offset + count)];
            _written.AddRange(request);
            _reply = responder(request);
            _replyPosition = 0;
        }

        public void Dispose() => Close();
    }

    private sealed class LoopbackSerialTransportFactory(ISerialTransport transport) : ISerialTransportFactory
    {
        public List<SerialTransportSettings> Created { get; } = [];
        public ISerialTransport Create(SerialTransportSettings settings)
        {
            Created.Add(settings);
            return transport;
        }
    }

    private static X509Certificate2 CreateSelfSignedCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        var alternativeNames = new SubjectAlternativeNameBuilder();
        alternativeNames.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(alternativeNames.Build());
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Windows Schannel 拒绝临时私钥（ephemeral key）做服务端凭据，报"平台不支持临时密钥"。
        // 导出 PFX 再导入，让私钥落到持久密钥容器，服务端握手才拿得到凭证。
        return X509CertificateLoader.LoadPkcs12(
            generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    private static async Task<NodeExecutorResult> Run(IVisionNodeExecutor executor, NodeDefinition node)
        => await executor.ExecuteAsync(new NodeExecutionContext(new Dictionary<string, VisionValue>()), node, CancellationToken.None);

    private static NodeDefinition Def(Dictionary<string, object> parameters)
    {
        var json = JsonSerializer.Serialize(parameters);
        return new NodeDefinition("n1", "test", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    }
}
