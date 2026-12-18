using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using VisionStudio.Engine.Device;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 自定义 TCP 协议请求（device.tcpRequest，2026-10-26 · 缺口分析 P0-7）。
///
/// 现场大量设备只有私有 ASCII/二进制协议（扫码枪、光源控制器、拧紧枪、力传感器），既没有 HTTP 也没有
/// PLC 寄存器。此前只能靠上位机转接或写插件。
///
/// 传输语义：
/// - 默认 connectionMode=perRequest：一次请求一条连接，不维持连接状态，超时即关闭且不重发
///   （协议是否已到达对端未知，自动重发可能造成重复动作）；
/// - connectionMode=persistent：按 endpoint 复用长连接，连接失效/有残留数据时自动重连；强制要求
///   sequenceFormat != none，让迟到或串线的旧应答因序号不匹配被拒绝；
/// - useTls：TLS 加密（SNI 可选，默认用 host；tlsAllowUntrustedCertificate 显式允许自签证书）；
/// - connectRetries：仅在连接建立阶段重试（请求尚未发送，重试安全）；发送后的重试仍然禁止；
/// - 真实派发前后持有设备所有权许可（IDeviceCommandOwnershipGate），与 PLC/机器人写入共用同一套安全闸门。
/// </summary>
public sealed class TcpRequestNode(IDeviceCommandOwnershipGate? ownershipGate = null, ITcpRequestConnectionPool? connectionPool = null)
    : IVisionNodeExecutor, IDisposable
{
    public string Type => "device.tcpRequest";

    private TcpRequestConnectionPool? _ownedPool;
    private int _disposed;

    private ITcpRequestConnectionPool Pool
    {
        get
        {
            if (connectionPool is not null) return connectionPool;
            var existing = Volatile.Read(ref _ownedPool);
            if (existing is not null) return existing;
            var created = new TcpRequestConnectionPool();
            var winner = Interlocked.CompareExchange(ref _ownedPool, created, null);
            if (winner is null) return created;
            created.Dispose();
            return winner;
        }
    }

    public async ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var deviceId = DeviceNodeValidation.RequireId(node.GetString("deviceId", "tcp-1"), "device.tcpRequest deviceId");
        var host = node.GetString("host", "127.0.0.1").Trim();
        if (host.Length == 0) throw new InvalidOperationException("device.tcpRequest host must be non-empty.");
        var port = ProtocolFraming.RequireRange(node.GetInt("port", 5000), 1, 65535, "device.tcpRequest port");
        var timeoutMs = ProtocolFraming.RequireRange(node.GetInt("timeoutMs", 1000), 50, 60000, "device.tcpRequest timeoutMs");
        var maxResponse = ProtocolFraming.RequireRange(node.GetInt("maxResponseBytes", 4096), 16, ProtocolFraming.MaxResponseCeiling, "device.tcpRequest maxResponseBytes");
        var readMode = ReadMode(node);
        var expectPattern = node.GetString("expectPattern", string.Empty);
        var requireMatch = node.GetBool("requireMatch", false);
        ProtocolFraming.ValidateNoReplyMatch(Type, readMode, expectPattern, requireMatch);
        var interByteTimeoutMs = ProtocolFraming.RequireRange(node.GetInt("interByteTimeoutMs", Math.Min(1000, timeoutMs)), 10, timeoutMs, "device.tcpRequest interByteTimeoutMs");
        var readTerminator = ProtocolFraming.Terminator(node.GetString("readTerminator", "crlf"));
        var readLength = ProtocolFraming.RequireRange(node.GetInt("readLength", 0), 0, 65535, "device.tcpRequest readLength");
        if (readMode == "fixedLength" && readLength == 0)
            throw new InvalidOperationException("device.tcpRequest readLength must be > 0 when readMode=fixedLength.");

        var connectionMode = node.GetString("connectionMode", "perRequest").Trim().ToLowerInvariant();
        if (connectionMode is not ("perrequest" or "persistent"))
            throw new InvalidOperationException("device.tcpRequest connectionMode must be perRequest or persistent.");
        var persistent = connectionMode == "persistent";
        var connectRetries = ProtocolFraming.RequireRange(node.GetInt("connectRetries", 0), 0, 5, "device.tcpRequest connectRetries");
        var connectRetryDelayMs = ProtocolFraming.RequireRange(node.GetInt("connectRetryDelayMs", 100), 0, 5000, "device.tcpRequest connectRetryDelayMs");
        var useTls = node.GetBool("useTls", false);
        var tlsServerName = node.GetString("tlsServerName", string.Empty).Trim();
        if (tlsServerName.Length > 255)
            throw new InvalidOperationException("device.tcpRequest tlsServerName must be at most 255 characters.");
        var allowUntrustedCertificate = node.GetBool("tlsAllowUntrustedCertificate", false);

        var payload = context.TryGetValue("payload", out var connected)
            ? connected.Require<string>("payload")
            : node.GetString("payload", string.Empty);
        var requestId = Guid.NewGuid().ToString("N");
        var sequence = ProtocolFraming.NextSequence();
        var sequenceFormat = node.GetString("sequenceFormat", "none").Trim().ToLowerInvariant();
        if (sequenceFormat is not ("none" or "ascii" or "hex" or "binary2" or "binary4"))
            throw new InvalidOperationException("device.tcpRequest sequenceFormat must be none, ascii, hex, binary2 or binary4.");
        if (persistent && sequenceFormat == "none")
            throw new InvalidOperationException(
                "device.tcpRequest connectionMode=persistent requires sequenceFormat other than none: a reused connection can receive a late reply from the previous request, and without correlation it could be mistaken for the current one.");
        // 序号使用精确相关字段定位，而非整包子串：固定偏移下 ascii/hex/binary2/binary4 都只比对该字段。
        var sequenceOffset = node.GetInt("responseSequenceOffset", -1);
        if (sequenceOffset is < -1 or > 65535)
            throw new InvalidOperationException("device.tcpRequest responseSequenceOffset must be -1 (search anywhere) or 0..65535.");
        if (sequenceOffset >= 0 && sequenceFormat == "none")
            throw new InvalidOperationException("device.tcpRequest responseSequenceOffset requires sequenceFormat other than none.");
        var terminator = ProtocolFraming.Terminator(node.GetString("sendTerminator", "none"));
        var frame = ProtocolFraming.ApplySequence(payload, node.GetString("payloadEncoding", "text"), sequenceFormat, sequence, out _).Concat(terminator).ToArray();
        if (frame.Length > ProtocolFraming.MaxRequestBytes)
            throw new InvalidOperationException($"device.tcpRequest request is {frame.Length} bytes; the limit is {ProtocolFraming.MaxRequestBytes}.");
        if (readMode != "none" && frame.Length == 0)
            throw new InvalidOperationException("device.tcpRequest requires a non-empty payload when a response is expected.");

        var endpoint = $"{host}:{port}";
        var target = new TcpRequestEndpoint(host, port, useTls, tlsServerName, allowUntrustedCertificate);
        var stopwatch = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
        byte[] response;
        byte[] trailing = [];
        bool matched;
        var transmissionAttempted = false;
        var stage = "connect";
        double connectMs = 0, sendMs = 0, readMs = 0;
        var connectAttempts = 0;
        var connectionReused = false;
        var reconnectCount = 0;
        // 派发边界：所有权失效（租约被释放/换代）时闸门抛错，请求根本不会发出。
        using var permit = (ownershipGate ?? AllowAllDeviceCommandOwnershipGate.Instance)
            .AcquireCommandPermit(DeviceCommandResourceKinds.Device, deviceId);
        try
        {
            TcpRequestLease? lease = null;
            TcpRequestConnection? connection = null;
            try
            {
                var connectWatch = Stopwatch.StartNew();
                while (true)
                {
                    connectAttempts++;
                    try
                    {
                        if (persistent)
                        {
                            lease = await Pool.AcquireAsync(target, timeout.Token).ConfigureAwait(false);
                            connectionReused = lease.ConnectionReused;
                            reconnectCount = lease.ReconnectCount;
                            connection = null;
                        }
                        else
                        {
                            connection = await TcpRequestConnection.ConnectAsync(target, timeout.Token).ConfigureAwait(false);
                        }
                        break;
                    }
                    catch (SocketException) when (connectAttempts <= connectRetries)
                    {
                        if (connectRetryDelayMs > 0)
                            await Task.Delay(connectRetryDelayMs, timeout.Token).ConfigureAwait(false);
                    }
                }
                connectWatch.Stop();
                connectMs = connectionReused ? 0 : connectWatch.Elapsed.TotalMilliseconds;
                var stream = lease?.Stream ?? connection!.Stream;
                if (frame.Length > 0)
                {
                    stage = "send";
                    transmissionAttempted = true;
                    var sendWatch = Stopwatch.StartNew();
                    await stream.WriteAsync(frame, timeout.Token).ConfigureAwait(false);
                    await stream.FlushAsync(timeout.Token).ConfigureAwait(false);
                    sendWatch.Stop();
                    sendMs = sendWatch.Elapsed.TotalMilliseconds;
                }
                stage = "read";
                var readWatch = Stopwatch.StartNew();
                var readResult = await ProtocolFraming.ReadResponseAsync(stream, readMode, readTerminator, readLength, maxResponse, timeout.Token, interByteTimeoutMs).ConfigureAwait(false);
                response = readResult.Payload;
                trailing = readResult.Trailing;
                readWatch.Stop();
                readMs = readWatch.Elapsed.TotalMilliseconds;
                stage = "validate";
                if (readMode != "none")
                {
                    if (sequenceOffset < 0 && !ProtocolFraming.HasSequenceEcho(response, sequenceFormat, sequence))
                        throw new InvalidOperationException($"response did not echo sequence {sequence} in {sequenceFormat} format.");
                    var sequenceFieldError = ProtocolFraming.ValidateResponseProfile(
                        response, new ProtocolFraming.ResponseProfile([], [], 0, "none", sequenceOffset), sequenceFormat, sequence);
                    if (sequenceFieldError is not null)
                        throw new InvalidOperationException($"response sequence field rejected: {sequenceFieldError}");
                }
                stopwatch.Stop();
                var text = Encoding.UTF8.GetString(response);
                matched = readMode == "none" ? false : ProtocolFraming.Matches(text, expectPattern, node.GetBool("ignoreCase", false), cancellationToken);
                if (!matched && requireMatch)
                    throw new InvalidOperationException(
                        $"device.tcpRequest '{deviceId}' response from {endpoint} did not match expectPattern '{node.GetString("expectPattern", string.Empty)}'; got '{Clip(text)}'.");
            }
            catch
            {
                // 持久连接出现协议/IO 异常后底层流可能已错位，丢弃并让下一次请求重连。
                lease?.MarkBroken();
                throw;
            }
            finally
            {
                lease?.Dispose();
                connection?.Dispose();
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            var detail = transmissionAttempted
                ? $"timed out after {timeoutMs} ms talking to {endpoint}. The request may already have reached the peer; verify device state before retrying."
                : $"timed out after {timeoutMs} ms connecting to {endpoint}; request was not sent.";
            throw ProtocolFraming.Failure(Type, deviceId, endpoint, requestId, stage, transmissionAttempted, detail, ex);
        }
        catch (SocketException ex)
        {
            var warning = transmissionAttempted ? " The request may already have reached the peer; verify device state before retrying." : string.Empty;
            var attempts = connectAttempts > 1 ? $" after {connectAttempts} connect attempt(s)" : string.Empty;
            throw ProtocolFraming.Failure(Type, deviceId, endpoint, requestId, stage, transmissionAttempted,
                $"failed talking to {endpoint}{attempts}: {ex.SocketErrorCode} {ex.Message}{warning}", ex);
        }
        catch (AuthenticationException ex)
        {
            throw ProtocolFraming.Failure(Type, deviceId, endpoint, requestId, "connect", false,
                $"TLS authentication with {endpoint} failed: {ex.Message} The request was not sent.", ex);
        }
        catch (IOException ex)
        {
            var detail = useTls && stage == "connect"
                ? $"TLS authentication with {endpoint} failed: {ex.Message} The request was not sent."
                : $"failed talking to {endpoint}: {ex.Message}" + (transmissionAttempted ? " The request may already have reached the peer; verify device state before retrying." : " The request was not sent.");
            throw ProtocolFraming.Failure(Type, deviceId, endpoint, requestId, stage, transmissionAttempted, detail, ex);
        }
        catch (ProtocolIncompleteResponseException ex) when (transmissionAttempted)
        {
            throw ProtocolFraming.Failure(Type, deviceId, endpoint, requestId, "readIncomplete", true,
                $"{ex.Message} The request may already have reached the peer; verify device state before retrying.", ex);
        }
        catch (InvalidOperationException ex) when (transmissionAttempted)
        {
            throw ProtocolFraming.Failure(Type, deviceId, endpoint, requestId, stage, true,
                $"{ex.Message} The request may already have reached the peer; verify device state before retrying.", ex);
        }
        var extraOutputs = new Dictionary<string, VisionValue>
        {
            ["connectionReused"] = VisionValue.Boolean(connectionReused),
            ["tls"] = VisionValue.Boolean(useTls),
            ["connectAttempts"] = VisionValue.Integer(connectAttempts),
            ["reconnectCount"] = VisionValue.Integer(reconnectCount)
        };
        var extraSummary = new Dictionary<string, object?>
        {
            ["connectionMode"] = persistent ? "persistent" : "perRequest",
            ["connectionReused"] = connectionReused,
            ["tls"] = useTls,
            ["tlsServerName"] = useTls ? (tlsServerName.Length > 0 ? tlsServerName : host) : null,
            ["allowUntrustedCertificate"] = useTls && allowUntrustedCertificate,
            ["connectAttempts"] = connectAttempts,
            ["connectRetries"] = connectRetries,
            ["reconnectCount"] = reconnectCount
        };
        return ProtocolFraming.Result(Type, deviceId, endpoint, useTls ? "tls" : "tcp", response, matched, stopwatch.Elapsed.TotalMilliseconds,
            new Dictionary<string, object?>
            {
                ["requestBytes"] = frame.Length, ["readMode"] = readMode, ["interByteTimeoutMs"] = interByteTimeoutMs,
                ["trailingBytes"] = trailing.Length, ["responseSequenceOffset"] = sequenceOffset,
                ["connectionMode"] = persistent ? "persistent" : "perRequest", ["connectionReused"] = connectionReused,
                ["tls"] = useTls, ["connectAttempts"] = connectAttempts, ["reconnectCount"] = reconnectCount
            },
            requestId, readMode == "none" ? "sentNoReply" : "responseConfirmed", sequence, sequenceFormat,
            matchEvaluated: readMode != "none", connectMs: connectMs, sendMs: sendMs, readMs: readMs, trailing: trailing,
            extraOutputs: extraOutputs, extraSummary: extraSummary);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _ownedPool?.Dispose();
    }

    internal static string ReadMode(NodeDefinition node)
    {
        var mode = node.GetString("readMode", "untilTerminator").Trim().ToLowerInvariant();
        return mode switch
        {
            "none" => "none",
            "untilterminator" => "untilTerminator",
            "fixedlength" => "fixedLength",
            _ => throw new InvalidOperationException($"readMode '{mode}' is not supported; use none, untilTerminator or fixedLength.")
        };
    }

    internal static string Clip(string text) => text.Length <= 120 ? text : text[..120] + "…";
}
