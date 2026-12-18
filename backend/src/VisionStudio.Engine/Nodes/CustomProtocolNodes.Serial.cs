using System.Diagnostics;
using System.IO.Ports;
using System.Text;
using VisionStudio.Engine.Device;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 自定义串口协议（device.serialPort）。面向光源控制器、扫码枪、拧紧枪这类只有 RS-232/485 文本协议的设备。
///
/// 参数命名与应答模式同 TCP 节点，但请求校验不同：串口总是要求非空负载，TCP 仅在 readMode != none 时要求。
/// 传输层差异：
/// - 每次请求打开-发送-接收-关闭；串口是独占资源，长期占用会挡住其他工位与手动调试；
/// - DTR/RTS 可配（不少 485 转换器与老设备依赖其电平）；
/// - flowControl 可配 none/xonxoff/rtscts（对应 Handshake），真实波特率/流控需现场验证；
/// - 传输经 <see cref="ISerialTransportFactory"/> 抽象注入，CI 可用内存环回验证帧与配置传播；
/// - 超时后关闭端口，不重发。
/// </summary>
public sealed class SerialRequestNode(IDeviceCommandOwnershipGate? ownershipGate = null,
    ISerialTransportFactory? transportFactory = null) : IVisionNodeExecutor
{
    public string Type => "device.serialPort";

    private static readonly ISerialTransportFactory DefaultTransportFactory = new SystemSerialTransportFactory();

    private ISerialTransportFactory TransportFactory => transportFactory ?? DefaultTransportFactory;

    public async ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var deviceId = DeviceNodeValidation.RequireId(node.GetString("deviceId", "serial-1"), "device.serialPort deviceId");
        var portName = node.GetString("portName", "COM1").Trim();
        if (portName.Length == 0) throw new InvalidOperationException("device.serialPort portName must be non-empty.");
        var baudRate = ProtocolFraming.RequireRange(node.GetInt("baudRate", 9600), 50, 4_000_000, "device.serialPort baudRate");
        var dataBits = ProtocolFraming.RequireRange(node.GetInt("dataBits", 8), 5, 8, "device.serialPort dataBits");
        var timeoutMs = ProtocolFraming.RequireRange(node.GetInt("timeoutMs", 1000), 50, 60000, "device.serialPort timeoutMs");
        var maxResponse = ProtocolFraming.RequireRange(node.GetInt("maxResponseBytes", 4096), 16, ProtocolFraming.MaxResponseCeiling, "device.serialPort maxResponseBytes");
        var parity = node.GetString("parity", "none").Trim().ToLowerInvariant() switch
        {
            "none" => Parity.None,
            "odd" => Parity.Odd,
            "even" => Parity.Even,
            "mark" => Parity.Mark,
            "space" => Parity.Space,
            _ => throw new InvalidOperationException("device.serialPort parity must be none, odd, even, mark or space.")
        };
        var stopBits = node.GetString("stopBits", "one").Trim().ToLowerInvariant() switch
        {
            "one" => StopBits.One,
            "onepointfive" => StopBits.OnePointFive,
            "two" => StopBits.Two,
            _ => throw new InvalidOperationException("device.serialPort stopBits must be one, onePointFive or two.")
        };
        var flowControl = node.GetString("flowControl", "none").Trim().ToLowerInvariant();
        var handshake = flowControl switch
        {
            "none" => Handshake.None,
            "xonxoff" => Handshake.XOnXOff,
            "rtscts" => Handshake.RequestToSend,
            _ => throw new InvalidOperationException("device.serialPort flowControl must be none, xonxoff or rtscts.")
        };
        var dtrEnable = node.GetBool("dtrEnable", false);
        var rtsEnable = node.GetBool("rtsEnable", false);
        if (handshake != Handshake.None && rtsEnable)
            throw new InvalidOperationException("device.serialPort rtsEnable cannot be combined with flowControl=rtscts or xonxoff hardware handshake; let flowControl drive RTS or set flowControl=none.");
        var readMode = TcpRequestNode.ReadMode(node);
        var expectPattern = node.GetString("expectPattern", string.Empty);
        var requireMatch = node.GetBool("requireMatch", false);
        ProtocolFraming.ValidateNoReplyMatch(Type, readMode, expectPattern, requireMatch);
        var interByteTimeoutMs = ProtocolFraming.RequireRange(node.GetInt("interByteTimeoutMs", Math.Min(1000, timeoutMs)), 10, timeoutMs, "device.serialPort interByteTimeoutMs");
        var matchOn = node.GetString("matchOn", "text").Trim().ToLowerInvariant();
        if (matchOn is not ("text" or "binary" or "hex"))
            throw new InvalidOperationException("device.serialPort matchOn must be text, binary or hex.");
        var readTerminator = ProtocolFraming.Terminator(node.GetString("readTerminator", "crlf"));
        var readLength = ProtocolFraming.RequireRange(node.GetInt("readLength", 0), 0, 65535, "device.serialPort readLength");
        if (readMode == "fixedLength" && readLength == 0)
            throw new InvalidOperationException("device.serialPort readLength must be > 0 when readMode=fixedLength.");

        var payload = context.TryGetValue("payload", out var connected)
            ? connected.Require<string>("payload")
            : node.GetString("payload", string.Empty);
        var requestId = Guid.NewGuid().ToString("N");
        var sequence = ProtocolFraming.NextSequence();
        var sequenceFormat = node.GetString("sequenceFormat", "none").Trim().ToLowerInvariant();
        if (sequenceFormat is not ("none" or "ascii" or "hex" or "binary2" or "binary4"))
            throw new InvalidOperationException("device.serialPort sequenceFormat must be none, ascii, hex, binary2 or binary4.");
        // Fixed response layout: prefix/suffix, exact length, checksum and an exact sequence field
        // replace "the number appears somewhere in the reply" for private protocols.
        var responsePrefix = ProtocolFraming.EncodePayload(node.GetString("responsePrefixHex", string.Empty), "hex");
        var responseSuffix = ProtocolFraming.EncodePayload(node.GetString("responseSuffixHex", string.Empty), "hex");
        var responseFrameLength = ProtocolFraming.RequireRange(node.GetInt("responseFrameLength", 0), 0, 65535, "device.serialPort responseFrameLength");
        var responseChecksum = node.GetString("responseChecksum", "none").Trim().ToLowerInvariant();
        if (responseChecksum is not ("none" or "xor8" or "sum8" or "crc16modbus"))
            throw new InvalidOperationException("device.serialPort responseChecksum must be none, xor8, sum8 or crc16modbus.");
        var sequenceOffset = node.GetInt("responseSequenceOffset", -1);
        if (sequenceOffset is < -1 or > 65535)
            throw new InvalidOperationException("device.serialPort responseSequenceOffset must be -1 (search anywhere) or 0..65535.");
        if (sequenceOffset >= 0 && sequenceFormat == "none")
            throw new InvalidOperationException("device.serialPort responseSequenceOffset requires sequenceFormat other than none.");
        var profile = new ProtocolFraming.ResponseProfile(responsePrefix, responseSuffix, responseFrameLength, responseChecksum, sequenceOffset);
        var frame = ProtocolFraming.ApplySequence(payload, node.GetString("payloadEncoding", "text"), sequenceFormat, sequence, out _)
            .Concat(ProtocolFraming.Terminator(node.GetString("sendTerminator", "crlf"))).ToArray();
        if (frame.Length == 0) throw new InvalidOperationException("device.serialPort requires a non-empty payload.");
        if (frame.Length > ProtocolFraming.MaxRequestBytes)
            throw new InvalidOperationException($"device.serialPort request is {frame.Length} bytes; the limit is {ProtocolFraming.MaxRequestBytes}.");

        var endpoint = $"{portName}@{baudRate},{dataBits},{parity},{stopBits}";
        var stopwatch = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
        byte[] response;
        var sent = false;
        var stage = "open";
        using var permit = (ownershipGate ?? AllowAllDeviceCommandOwnershipGate.Instance)
            .AcquireCommandPermit(DeviceCommandResourceKinds.Device, deviceId);
        try
        {
            var settings = new SerialTransportSettings(
                portName, baudRate, parity, dataBits, stopBits, handshake,
                dtrEnable, rtsEnable, interByteTimeoutMs, timeoutMs);
            using var port = TransportFactory.Create(settings);
            port.Open();
            port.DiscardInBuffer(); // never let a previous frame satisfy this request
            stage = "send";
            sent = true; // a failed write still has an unknown device outcome
            port.Write(frame, 0, frame.Length);
            // 串口读不支持可靠的异步取消（Windows 上 BaseStream.ReadAsync 无视 CancellationToken），
            // 因此用同步 Read + ReadTimeout 逐字节读，并在每字节之间检查取消，避免超时后仍挂住。
            stage = "read";
            // 同步阻塞调用无法被 CancellationToken 中断。读取放到独立任务，
            // 超时时先关闭端口解除阻塞并等待任务退出，再让 using 释放，避免 Dispose 与读线程竞态。
            var readTask = Task.Run(() => ReadSerial(port, readMode, readTerminator, readLength, maxResponse, timeout.Token));
            try
            {
                response = await readTask.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                try { port.Close(); } catch (Exception closeError) when (closeError is IOException or InvalidOperationException or ObjectDisposedException) { }
                try { await readTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
                catch (Exception readError) when (readError is TimeoutException or OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException) { }
                throw new TimeoutException($"serial read did not finish within {timeoutMs} ms; the port was closed to release the blocking read.");
            }
            stage = "validate";
            if (readMode != "none")
            {
                if (sequenceOffset < 0 && !ProtocolFraming.HasSequenceEcho(response, sequenceFormat, sequence))
                    throw new InvalidOperationException($"response did not echo sequence {sequence} in {sequenceFormat} format.");
                var profileError = ProtocolFraming.ValidateResponseProfile(response, profile, sequenceFormat, sequence);
                if (profileError is not null)
                    throw new InvalidOperationException($"serial response profile rejected: {profileError}");
            }
        }
        catch (TimeoutException ex)
        {
            throw ProtocolFraming.Failure(Type, deviceId, endpoint, requestId, stage, sent,
                $"timed out after {timeoutMs} ms during {stage}. The command may already have reached the device; verify state before retrying.", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw ProtocolFraming.Failure(Type, deviceId, endpoint, requestId, stage, sent,
                sent ? $"timed out after {timeoutMs} ms during {stage}. Verify device state before retrying."
                     : $"timed out after {timeoutMs} ms during {stage}; request was not sent.", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw ProtocolFraming.Failure(Type, deviceId, endpoint, requestId, "open", false,
                $"cannot open {portName}: {ex.Message}. Another program may hold the port.", ex);
        }
        catch (IOException ex)
        {
            throw ProtocolFraming.Failure(Type, deviceId, endpoint, requestId, stage, sent,
                $"failed during {stage} on {portName}: {ex.Message}" + (sent ? "; the command may already have reached the device." : "; request was not sent."), ex);
        }
        catch (ProtocolIncompleteResponseException ex) when (sent)
        {
            throw ProtocolFraming.Failure(Type, deviceId, endpoint, requestId, "readIncomplete", true,
                $"{ex.Message} The command may already have reached the device; verify state before retrying.", ex);
        }
        catch (InvalidOperationException ex) when (sent)
        {
            throw ProtocolFraming.Failure(Type, deviceId, endpoint, requestId, stage, true,
                $"{ex.Message} The command may already have reached the device; verify state before retrying.", ex);
        }
        stopwatch.Stop();

        var text = Encoding.UTF8.GetString(response);
        var matched = readMode == "none" ? false : ProtocolFraming.MatchesResponse(response, matchOn, expectPattern, node.GetBool("ignoreCase", false), cancellationToken);
        if (readMode != "none" && !matched && requireMatch)
            throw ProtocolFraming.Failure(Type, deviceId, endpoint, requestId, "validate", true,
                $"response from {portName} did not match expectPattern using matchOn={matchOn}; got '{TcpRequestNode.Clip(text)}'.");

        var profileOutputs = new Dictionary<string, VisionValue>();
        var profileSummary = new Dictionary<string, object?>();
        if (profile.Configured)
        {
            profileOutputs["profileValid"] = VisionValue.Boolean(true);
            profileOutputs["profileErrors"] = VisionValue.String(string.Empty);
            profileSummary["profileValid"] = true;
            profileSummary["profileErrors"] = string.Empty;
            profileSummary["responseProfile"] = $"prefix={ProtocolFraming.ToHex(profile.Prefix)}, suffix={ProtocolFraming.ToHex(profile.Suffix)}, length={profile.FrameLength}, checksum={profile.Checksum}, sequenceOffset={profile.SequenceOffset}";
        }
        return ProtocolFraming.Result(Type, deviceId, endpoint, "serial", response, matched, stopwatch.Elapsed.TotalMilliseconds,
            new Dictionary<string, object?>
            {
                ["requestBytes"] = frame.Length, ["readMode"] = readMode, ["interByteTimeoutMs"] = interByteTimeoutMs,
                ["inputBufferDiscarded"] = true, ["profileConfigured"] = profile.Configured, ["flowControl"] = flowControl
            },
            requestId, readMode == "none" ? "sentNoReply" : "responseConfirmed", sequence, sequenceFormat,
            matchEvaluated: readMode != "none", matchOn: matchOn, extraOutputs: profileOutputs, extraSummary: profileSummary);
    }

    /// <summary>同步读取串口应答：ReadTimeout 由传输配置承担，逐字节读取以便每字节检查取消。</summary>
    private static byte[] ReadSerial(ISerialTransport port, string readMode, byte[] readTerminator, int readLength, int maxResponseBytes, CancellationToken cancellationToken)
    {
        if (readMode.Equals("none", StringComparison.OrdinalIgnoreCase)) return [];
        using var collected = new MemoryStream();
        var single = new byte[1];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (readMode.Equals("fixedLength", StringComparison.OrdinalIgnoreCase) && collected.Length >= readLength) break;
            int read;
            try
            {
                read = port.Read(single, 0, 1);
            }
            catch (TimeoutException)
            {
                if (collected.Length == 0)
                    throw new ProtocolIncompleteResponseException($"no response byte arrived within interByteTimeoutMs={port.ReadTimeout} ms.");
                // 固定长度模式读到部分数据、或直到终止符模式没等到终止符：都要明确报错，不能静默返回半包。
                if (readMode.Equals("untilTerminator", StringComparison.OrdinalIgnoreCase))
                    throw new ProtocolIncompleteResponseException($"protocol response stalled before the configured terminator after {collected.Length} byte(s); interByteTimeoutMs={port.ReadTimeout} ms.");
                if (readMode.Equals("fixedLength", StringComparison.OrdinalIgnoreCase))
                    throw new ProtocolIncompleteResponseException($"protocol response stalled after {collected.Length} byte(s) but readLength={readLength} was requested; interByteTimeoutMs={port.ReadTimeout} ms.");
                throw;
            }
            if (read <= 0) break;
            collected.WriteByte(single[0]);
            if (collected.Length > maxResponseBytes)
                throw new InvalidOperationException($"protocol response exceeded maxResponseBytes={maxResponseBytes}; increase the limit deliberately instead of silently truncating.");
            if (readMode.Equals("untilTerminator", StringComparison.OrdinalIgnoreCase) && readTerminator.Length > 0)
            {
                var bytes = collected.GetBuffer().AsSpan(0, (int)collected.Length);
                if (bytes.EndsWith(readTerminator)) break;
            }
        }
        var result = collected.ToArray();
        if (readMode.Equals("untilTerminator", StringComparison.OrdinalIgnoreCase) && readTerminator.Length > 0)
        {
            if (!result.AsSpan().EndsWith(readTerminator))
                throw new InvalidOperationException($"protocol response did not end with the configured terminator ({ProtocolFraming.ToHex(readTerminator)}); got {result.Length} bytes.");
            result = result[..^readTerminator.Length];
        }
        if (readMode.Equals("fixedLength", StringComparison.OrdinalIgnoreCase) && result.Length < readLength)
            throw new ProtocolIncompleteResponseException($"protocol response returned {result.Length} bytes but readLength={readLength} was requested.");
        return result;
    }
}
