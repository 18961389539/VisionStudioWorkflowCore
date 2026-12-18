using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using VisionStudio.Engine.Device;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 自定义 UDP 协议（device.udpMessage）。与 TCP 共用报文语义，但按数据报收发：
/// 每次请求一个数据报，可等待一个应答数据报。
///
/// 可靠传输选项：默认不重传、要求应答回显请求序号（应用层序列号校验）；显式设置 retries &gt; 0
/// 时在单次尝试超时后原样重发同一数据报（同一序号），对端可按序号去重。重传仅在有明确序号
/// 关联且期待应答时允许，避免把无法关联的旧协议误包装成可靠语义。
/// </summary>
public sealed class UdpMessageNode(IDeviceCommandOwnershipGate? ownershipGate = null) : IVisionNodeExecutor
{
    public string Type => "device.udpMessage";

    public async ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var deviceId = DeviceNodeValidation.RequireId(node.GetString("deviceId", "udp-1"), "device.udpMessage deviceId");
        var host = node.GetString("host", "127.0.0.1").Trim();
        if (host.Length == 0) throw new InvalidOperationException("device.udpMessage host must be non-empty.");
        var port = ProtocolFraming.RequireRange(node.GetInt("port", 5001), 1, 65535, "device.udpMessage port");
        var timeoutMs = ProtocolFraming.RequireRange(node.GetInt("timeoutMs", 1000), 50, 60000, "device.udpMessage timeoutMs");
        var retries = ProtocolFraming.RequireRange(node.GetInt("retries", 0), 0, 5, "device.udpMessage retries");
        var retryDelayMs = ProtocolFraming.RequireRange(node.GetInt("retryDelayMs", 100), 0, 5000, "device.udpMessage retryDelayMs");
        var payload = context.TryGetValue("payload", out var connected)
            ? connected.Require<string>("payload")
            : node.GetString("payload", string.Empty);
        var requestId = Guid.NewGuid().ToString("N");
        var sequence = ProtocolFraming.NextSequence();
        var terminator = ProtocolFraming.Terminator(node.GetString("sendTerminator", "none"));
        // 默认关联号：none 只能显式指定，作为旧协议模式并产生警告。
        var sequenceFormat = node.GetString("sequenceFormat", "ascii").Trim().ToLowerInvariant();
        if (sequenceFormat is not ("none" or "ascii" or "hex" or "binary2" or "binary4"))
            throw new InvalidOperationException("device.udpMessage sequenceFormat must be none, ascii, hex, binary2 or binary4.");
        var datagram = ProtocolFraming.ApplySequence(payload, node.GetString("payloadEncoding", "text"), sequenceFormat, sequence, out _)
            .Concat(terminator).ToArray();
        const int maxUdpPayload = 65_507;
        if (datagram.Length > maxUdpPayload)
            throw new InvalidOperationException($"device.udpMessage payload is {datagram.Length} bytes; the IPv4 UDP payload limit is {maxUdpPayload} (65 536 minus UDP/IP headers). Split the message or use TCP.");

        var expectsReply = node.GetBool("expectReply", true);
        var allowUncorrelatedReply = node.GetBool("allowUncorrelatedReply", false);
        if (expectsReply && sequenceFormat == "none" && !allowUncorrelatedReply)
            throw new InvalidOperationException(
                "device.udpMessage.uncorrelatedReplyRefused: sequenceFormat=none cannot correlate a reply to this request. Configure ascii/hex/binary2/binary4, or set allowUncorrelatedReply=true only for a legacy protocol where the peer is the sole sender.");
        if (!expectsReply && retries > 0)
            throw new InvalidOperationException("device.udpMessage retries requires expectReply=true; resending a fire-and-forget datagram has no reply to detect loss.");
        if (retries > 0 && sequenceFormat == "none")
            throw new InvalidOperationException("device.udpMessage retries requires sequenceFormat other than none so the peer can correlate and deduplicate the same request sequence.");
        var expectPattern = node.GetString("expectPattern", string.Empty);
        var requireMatch = node.GetBool("requireMatch", false);
        if (!expectsReply && (!string.IsNullOrWhiteSpace(expectPattern) || requireMatch))
            throw new InvalidOperationException("device.udpMessage expectReply=false cannot evaluate expectPattern/requireMatch; disable response matching or enable replies.");
        var maxResponse = ProtocolFraming.RequireRange(node.GetInt("maxResponseBytes", 4096), 16, ProtocolFraming.MaxResponseCeiling, "device.udpMessage maxResponseBytes");
        var endpoint = $"{host}:{port}";
        var stopwatch = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var attemptsBudget = (retries + 1) * timeoutMs + retries * retryDelayMs;
        timeout.CancelAfter(TimeSpan.FromMilliseconds(attemptsBudget));
        byte[] response = [];
        var sent = false;
        var stage = "resolve";
        var attempts = 0;
        var retransmissions = 0;
        var ignoredReplies = 0;
        OperationCanceledException? finalAttemptTimeout = null;
        var finalStage = "read";
        using var permit = (ownershipGate ?? AllowAllDeviceCommandOwnershipGate.Instance)
            .AcquireCommandPermit(DeviceCommandResourceKinds.Device, deviceId);
        try
        {
            using var client = new UdpClient();
            var remote = new System.Net.IPEndPoint(System.Net.IPAddress.Parse(await ResolveAsync(host, timeout.Token)), port);
            client.Connect(remote); // filters every datagram not from the expected endpoint
            while (true)
            {
                attempts++;
                using var attemptTimeout = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                attemptTimeout.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
                try
                {
                    stage = "send";
                    await client.SendAsync(datagram, attemptTimeout.Token).ConfigureAwait(false);
                    sent = true;
                    if (expectsReply)
                    {
                        stage = "read";
                        while (true)
                        {
                            var received = await client.ReceiveAsync(attemptTimeout.Token).ConfigureAwait(false);
                            if (received.Buffer.Length > maxResponse)
                                throw new InvalidOperationException($"device.udpMessage reply is {received.Buffer.Length} bytes which exceeds maxResponseBytes={maxResponse}; the datagram was rejected without truncation.");
                            // A missing/mismatched echo is an old or unrelated datagram: discard it and
                            // keep waiting within the original budget rather than accepting stale data.
                            if (sequenceFormat == "none" || ProtocolFraming.HasSequenceEcho(received.Buffer, sequenceFormat, sequence))
                            {
                                response = received.Buffer;
                                break;
                            }
                            ignoredReplies++;
                        }
                    }
                    break;
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    if (attempts > retries)
                    {
                        finalAttemptTimeout = ex;
                        finalStage = stage;
                        break;
                    }
                    retransmissions++;
                    if (retryDelayMs > 0)
                        await Task.Delay(retryDelayMs, timeout.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw ProtocolFraming.Failure(Type, deviceId, endpoint, requestId, stage, sent,
                sent ? $"timed out after {attemptsBudget} ms across {attempts} attempt(s) waiting for a correlated reply from {endpoint}; the datagram may already have been executed and must not be blindly resent."
                     : $"timed out after {attemptsBudget} ms before sending to {endpoint}; request was not sent.", ex);
        }
        catch (SocketException ex)
        {
            throw ProtocolFraming.Failure(Type, deviceId, endpoint, requestId, stage, sent,
                $"failed talking to {endpoint}: {ex.SocketErrorCode} {ex.Message}" + (sent ? "; the datagram may already have been executed." : "; request was not sent."), ex);
        }
        catch (InvalidOperationException ex) when (sent)
        {
            throw ProtocolFraming.Failure(Type, deviceId, endpoint, requestId, stage, true, ex.Message, ex);
        }
        if (finalAttemptTimeout is not null)
        {
            var waited = retries == 0
                ? $"timed out after {timeoutMs} ms"
                : $"timed out after {attempts} attempt(s) x {timeoutMs} ms";
            var detail = sent
                ? $"{waited} waiting for a correlated reply from {endpoint}; the datagram may already have been executed and must not be blindly resent."
                : $"{waited} before sending to {endpoint}; request was not sent.";
            throw ProtocolFraming.Failure(Type, deviceId, endpoint, requestId, finalStage, sent, detail, finalAttemptTimeout);
        }
        stopwatch.Stop();

        var text = Encoding.UTF8.GetString(response);
        var matched = expectsReply && ProtocolFraming.Matches(text, expectPattern, node.GetBool("ignoreCase", false), cancellationToken);
        if (expectsReply && !matched && requireMatch)
            throw ProtocolFraming.Failure(Type, deviceId, endpoint, requestId, "validate", true,
                $"reply from {endpoint} did not match expectPattern; got '{TcpRequestNode.Clip(text)}'.");

        // sequenceFormat=none 是显式旧协议模式：应答无法关联，必须警告且不得声称已关联。
        var uncorrelated = sequenceFormat == "none";
        var warnings = !uncorrelated ? string.Empty
            : expectsReply
                ? "device.udpMessage: sequenceFormat=none is an explicit legacy protocol mode; the reply cannot be correlated to this request, requestState=responseUncorrelated."
                : "device.udpMessage: sequenceFormat=none is an explicit legacy protocol mode; no reply correlation is available for this request.";
        var requestState = !expectsReply ? "sentNoReply" : uncorrelated ? "responseUncorrelated" : "responseConfirmed";
        return ProtocolFraming.Result(Type, deviceId, endpoint, "udp", response, matched, stopwatch.Elapsed.TotalMilliseconds,
            new Dictionary<string, object?>
            {
                ["sentBytes"] = datagram.Length, ["expectReply"] = expectsReply, ["maxResponseBytes"] = maxResponse,
                ["warnings"] = warnings, ["attempts"] = attempts, ["retransmissions"] = retransmissions,
                ["ignoredReplies"] = ignoredReplies, ["retries"] = retries
            },
            requestId, requestState, sequence, sequenceFormat,
            matchEvaluated: expectsReply,
            extraOutputs: new Dictionary<string, VisionValue>
            {
                ["warningCount"] = VisionValue.Integer(uncorrelated ? 1 : 0),
                ["warnings"] = VisionValue.String(warnings),
                ["attempts"] = VisionValue.Integer(attempts),
                ["retransmissions"] = VisionValue.Integer(retransmissions),
                ["ignoredReplies"] = VisionValue.Integer(ignoredReplies)
            },
            extraSummary: new Dictionary<string, object?>
            {
                ["warningCount"] = uncorrelated ? 1 : 0,
                ["attempts"] = attempts,
                ["retransmissions"] = retransmissions,
                ["ignoredReplies"] = ignoredReplies,
                ["retries"] = retries
            });
    }

    private static async Task<string> ResolveAsync(string host, CancellationToken cancellationToken)
    {
        if (System.Net.IPAddress.TryParse(host, out var literal)) return literal.ToString();
        var addresses = await System.Net.Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        return addresses.FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork)?.ToString()
            ?? throw new InvalidOperationException($"device.udpMessage cannot resolve '{host}' to an IPv4 address.");
    }
}
