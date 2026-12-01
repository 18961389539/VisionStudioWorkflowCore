using System.Diagnostics;
using System.Globalization;
using System.IO.Ports;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using VisionStudio.Engine.Device;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 私有协议报文收发的公共部分：编码、终止符、按模式读取应答、正则校验。
/// 三个传输节点（TCP / UDP / 串口）共用同一套语义，避免"同一个终止符在三个节点里三种解释"。
/// </summary>
internal sealed class ProtocolIncompleteResponseException(string message) : InvalidOperationException(message);

/// <summary>One decoded protocol frame plus any bytes that followed it in the same read.</summary>
internal sealed record ProtocolResponse(byte[] Payload, byte[] Trailing);

internal static class ProtocolFraming
{
    public const int MaxRequestBytes = 65536;
    public const int MaxResponseCeiling = 1048576;
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);
    // 进程会话随机起点：即使上一次运行的最后一个序号相同，旧响应也不会被当成当前请求的应答。
    private static long _nextSequence = RandomNumberGenerator.GetInt32(0, 1 << 20);

    public static uint NextSequence() => unchecked((uint)Interlocked.Increment(ref _nextSequence));

    public static byte[] ApplySequence(string payload, string encoding, string format, uint sequence, out byte[] echo)
    {
        echo = format.ToLowerInvariant() switch
        {
            "binary2" => [(byte)(sequence & 0xFF), (byte)((sequence >> 8) & 0xFF)],
            "binary4" => [(byte)(sequence & 0xFF), (byte)((sequence >> 8) & 0xFF), (byte)((sequence >> 16) & 0xFF), (byte)((sequence >> 24) & 0xFF)],
            _ => []
        };
        if (format.Equals("none", StringComparison.OrdinalIgnoreCase)) return EncodePayload(payload, encoding);
        var token = format.ToLowerInvariant() switch
        {
            "ascii" => sequence.ToString(CultureInfo.InvariantCulture),
            "hex" => sequence.ToString("X8", CultureInfo.InvariantCulture),
            _ => string.Empty
        };
        if (token.Length > 0)
        {
            const string placeholder = "{sequence}";
            payload = payload.Contains(placeholder, StringComparison.Ordinal)
                ? payload.Replace(placeholder, token, StringComparison.Ordinal)
                : payload + token;
            return EncodePayload(payload, encoding);
        }
        return EncodePayload(payload, encoding).Concat(echo).ToArray();
    }

    public static bool HasSequenceEcho(ReadOnlySpan<byte> response, string format, uint sequence)
    {
        if (format.Equals("none", StringComparison.OrdinalIgnoreCase)) return true;
        if (format.Equals("ascii", StringComparison.OrdinalIgnoreCase))
            return ContainsStandaloneToken(response, sequence.ToString(CultureInfo.InvariantCulture), hexToken: false);
        if (format.Equals("hex", StringComparison.OrdinalIgnoreCase))
            return ContainsStandaloneToken(response, sequence.ToString("X8", CultureInfo.InvariantCulture), hexToken: true);
        var echo = format.Equals("binary2", StringComparison.OrdinalIgnoreCase)
            ? new byte[] { (byte)(sequence & 0xFF), (byte)((sequence >> 8) & 0xFF) }
            : new byte[] { (byte)(sequence & 0xFF), (byte)((sequence >> 8) & 0xFF), (byte)((sequence >> 16) & 0xFF), (byte)((sequence >> 24) & 0xFF) };
        return response.IndexOf(echo) >= 0;
    }

    private static bool ContainsStandaloneToken(ReadOnlySpan<byte> response, string token, bool hexToken)
    {
        if (response.IsEmpty || token.Length == 0) return false;
        var text = Encoding.ASCII.GetString(response);
        // 序号必须是独立数值字段：9 1234 里的 1234 或 12345 里的 1234 都不是本请求的关联号。
        var pattern = hexToken
            ? $"(?<![0-9A-Fa-f]){Regex.Escape(token)}(?![0-9A-Fa-f])"
            : $"(?<![0-9]){Regex.Escape(token)}(?![0-9])";
        return Regex.IsMatch(text, pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    }

    /// <summary>Fixed response layout for private protocols: prefix/suffix, length, checksum and a fixed sequence field.</summary>
    internal sealed record ResponseProfile(byte[] Prefix, byte[] Suffix, int FrameLength, string Checksum, int SequenceOffset)
    {
        public bool Configured => Prefix.Length > 0 || Suffix.Length > 0 || FrameLength > 0
            || !Checksum.Equals("none", StringComparison.OrdinalIgnoreCase) || SequenceOffset >= 0;
    }

    public static byte[]? SequenceEcho(string format, uint sequence) => format.ToLowerInvariant() switch
    {
        "none" => null,
        "ascii" => Encoding.ASCII.GetBytes(sequence.ToString(CultureInfo.InvariantCulture)),
        "hex" => Encoding.ASCII.GetBytes(sequence.ToString("X8", CultureInfo.InvariantCulture)),
        "binary2" => [(byte)(sequence & 0xFF), (byte)((sequence >> 8) & 0xFF)],
        "binary4" => [(byte)(sequence & 0xFF), (byte)((sequence >> 8) & 0xFF), (byte)((sequence >> 16) & 0xFF), (byte)((sequence >> 24) & 0xFF)],
        _ => throw new InvalidOperationException($"sequenceFormat '{format}' is not supported.")
    };

    /// <summary>
    /// Validate a response against a fixed protocol profile. Returns null when valid, otherwise a
    /// human-readable reason. The checksum field is assumed to be the last 1 (xor8/sum8) or 2
    /// (crc16modbus) bytes before the suffix, covering the bytes between prefix and checksum.
    /// </summary>
    public static string? ValidateResponseProfile(ReadOnlySpan<byte> response, ResponseProfile profile, string sequenceFormat, uint sequence)
    {
        if (!profile.Configured) return null;
        if (profile.FrameLength > 0 && response.Length != profile.FrameLength)
            return $"response length {response.Length} does not equal responseFrameLength={profile.FrameLength}.";
        if (profile.Prefix.Length > 0 && !response.StartsWith(profile.Prefix))
            return $"response does not start with prefix {ToHex(profile.Prefix)}.";
        if (profile.Suffix.Length > 0 && !response.EndsWith(profile.Suffix))
            return $"response does not end with suffix {ToHex(profile.Suffix)}.";
        if (profile.SequenceOffset >= 0)
        {
            var echo = SequenceEcho(sequenceFormat, sequence)
                ?? throw new InvalidOperationException("responseSequenceOffset requires sequenceFormat other than none.");
            if (profile.SequenceOffset + echo.Length > response.Length)
                return $"sequence field at offset {profile.SequenceOffset} exceeds the {response.Length}-byte response.";
            if (!response.Slice(profile.SequenceOffset, echo.Length).SequenceEqual(echo))
                return $"sequence field at offset {profile.SequenceOffset} does not echo request sequence {sequence} ({sequenceFormat}).";
        }
        if (!profile.Checksum.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            var checksumLength = profile.Checksum.Equals("crc16modbus", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
            var payloadEnd = response.Length - profile.Suffix.Length - checksumLength;
            if (payloadEnd <= profile.Prefix.Length)
                return "response is too short for the configured checksum field.";
            var payload = response[profile.Prefix.Length..payloadEnd];
            var actual = response[payloadEnd..(payloadEnd + checksumLength)];
            int expected;
            switch (profile.Checksum.ToLowerInvariant())
            {
                case "xor8":
                    expected = 0;
                    foreach (var value in payload) expected ^= value;
                    break;
                case "sum8":
                    expected = 0;
                    foreach (var value in payload) expected = (expected + value) & 0xFF;
                    break;
                case "crc16modbus":
                    expected = Crc16Modbus(payload);
                    break;
                default:
                    throw new InvalidOperationException($"responseChecksum '{profile.Checksum}' is not supported.");
            }
            var actualValue = checksumLength == 1 ? actual[0] : actual[0] | (actual[1] << 8);
            if (actualValue != expected)
                return $"response checksum {(checksumLength == 1 ? actualValue.ToString("X2") : actualValue.ToString("X4"))} does not match computed {expected.ToString(checksumLength == 1 ? "X2" : "X4")} ({profile.Checksum}).";
        }
        return null;
    }

    private static int Crc16Modbus(ReadOnlySpan<byte> payload)
    {
        var crc = 0xFFFF;
        foreach (var value in payload)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) == 1 ? (crc >> 1) ^ 0xA001 : crc >> 1;
        }
        return crc;
    }

    public static InvalidOperationException Failure(
        string type, string deviceId, string endpoint, string requestId, string stage,
        bool sent, string detail, Exception? inner = null)
    {
        var state = sent ? stage == "readIncomplete" ? "sentIncomplete" : stage == "read" ? "sentUnconfirmed" : "sentOutcomeUnknown" : "notSent";
        var retry = sent ? "forbidden until device state is reconciled" : "allowed only for a pre-send failure";
        return new InvalidOperationException(
            $"{type} '{deviceId}' failed at {endpoint}; stage={stage}; requestState={state}; requestId={requestId}; " +
            $"automaticRetry={retry}. {detail}", inner);
    }

    /// <summary>按 text（UTF-8）或 hex（"0D 0A" / "0D0A" 均可）把参数转换成发送字节。</summary>
    public static byte[] EncodePayload(string payload, string encoding)
    {
        if (encoding.Equals("hex", StringComparison.OrdinalIgnoreCase))
        {
            var compact = new string(payload.Where(ch => !char.IsWhiteSpace(ch) && ch is not '-' and not ':').ToArray());
            if (compact.Length == 0) return [];
            if (compact.Length % 2 != 0)
                throw new InvalidOperationException("protocol payload hex encoding requires an even number of digits.");
            var bytes = new byte[compact.Length / 2];
            for (var index = 0; index < bytes.Length; index++)
            {
                if (!byte.TryParse(compact.AsSpan(index * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[index]))
                    throw new InvalidOperationException($"protocol payload hex encoding contains a non-hex pair at position {index * 2}: '{compact.Substring(index * 2, 2)}'.");
            }
            return bytes;
        }
        return Encoding.UTF8.GetBytes(payload);
    }

    /// <summary>终止符：none / cr / lf / crlf。</summary>
    public static byte[] Terminator(string name) => name.Trim().ToLowerInvariant() switch
    {
        "none" or "" => [],
        "cr" => [0x0D],
        "lf" => [0x0A],
        "crlf" => [0x0D, 0x0A],
        _ => throw new InvalidOperationException($"terminator '{name}' is not supported; use none, cr, lf or crlf.")
    };

    public static string ToHex(ReadOnlySpan<byte> bytes)
        => bytes.Length == 0 ? string.Empty : Convert.ToHexString(bytes).Chunk(2).Select(chunk => new string(chunk)).Aggregate((left, right) => left + " " + right);

    public static int RequireRange(int value, int minimum, int maximum, string name)
    {
        if (value < minimum || value > maximum)
            throw new InvalidOperationException($"{name} must be within {minimum}..{maximum}; got {value}.");
        return value;
    }

    /// <summary>读取应答：直到首个终止符、固定长度或空。</summary>
    public static async Task<ProtocolResponse> ReadResponseAsync(
        Stream stream,
        string readMode,
        byte[] readTerminator,
        int readLength,
        int maxResponseBytes,
        CancellationToken cancellationToken,
        int? interByteTimeoutMs = null)
    {
        if (readMode.Equals("none", StringComparison.OrdinalIgnoreCase)) return new ProtocolResponse([], []);

        var buffer = new byte[1024];
        using var collected = new MemoryStream();
        while (true)
        {
            if (readMode.Equals("fixedLength", StringComparison.OrdinalIgnoreCase) && collected.Length >= readLength) break;

            var want = readMode.Equals("fixedLength", StringComparison.OrdinalIgnoreCase)
                ? Math.Min(buffer.Length, readLength - (int)collected.Length)
                : buffer.Length;
            int read;
            if (interByteTimeoutMs is > 0)
            {
                using var interByte = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                interByte.CancelAfter(interByteTimeoutMs.Value);
                try
                {
                    read = await stream.ReadAsync(buffer.AsMemory(0, want), interByte.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new ProtocolIncompleteResponseException(collected.Length == 0
                        ? $"no response byte arrived within interByteTimeoutMs={interByteTimeoutMs.Value}."
                        : $"response stalled for interByteTimeoutMs={interByteTimeoutMs.Value} after {collected.Length} byte(s); the frame is incomplete.");
                }
            }
            else
            {
                read = await stream.ReadAsync(buffer.AsMemory(0, want), cancellationToken).ConfigureAwait(false);
            }
            if (read == 0) break;
            collected.Write(buffer, 0, read);

            if (collected.Length > maxResponseBytes)
                throw new InvalidOperationException($"protocol response exceeded maxResponseBytes={maxResponseBytes}; increase the limit deliberately instead of silently truncating.");

            if (readMode.Equals("untilTerminator", StringComparison.OrdinalIgnoreCase) && readTerminator.Length > 0)
            {
                // Return the first complete frame. Bytes after its terminator may be another
                // frame glued into the same read; they are reported instead of concatenated.
                var bytes = collected.GetBuffer().AsSpan(0, (int)collected.Length);
                var terminatorIndex = bytes.IndexOf(readTerminator);
                if (terminatorIndex >= 0)
                {
                    var payload = bytes[..terminatorIndex].ToArray();
                    var trailing = bytes[(terminatorIndex + readTerminator.Length)..].ToArray();
                    return new ProtocolResponse(payload, trailing);
                }
            }
        }

        var result = collected.ToArray();
        if (readMode.Equals("untilTerminator", StringComparison.OrdinalIgnoreCase) && readTerminator.Length > 0)
            throw new ProtocolIncompleteResponseException($"protocol response did not contain the configured terminator ({ToHex(readTerminator)}) before the connection closed; got {result.Length} bytes.");
        if (readMode.Equals("fixedLength", StringComparison.OrdinalIgnoreCase) && result.Length < readLength)
            throw new ProtocolIncompleteResponseException($"protocol response returned {result.Length} bytes but readLength={readLength} was requested.");
        return new ProtocolResponse(result, []);
    }

    public static void ValidateNoReplyMatch(string type, string readMode, string expectPattern, bool requireMatch)
    {
        if (readMode.Equals("none", StringComparison.OrdinalIgnoreCase)
            && (!string.IsNullOrWhiteSpace(expectPattern) || requireMatch))
            throw new InvalidOperationException($"{type} readMode=none cannot evaluate expectPattern/requireMatch; disable response matching or select a reply read mode.");
    }

    public static bool MatchesResponse(ReadOnlySpan<byte> response, string matchOn, string pattern, bool ignoreCase, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return true;
        var text = matchOn.ToLowerInvariant() switch
        {
            "hex" => ToHex(response),
            "binary" => Encoding.Latin1.GetString(response),
            _ => Encoding.UTF8.GetString(response)
        };
        return Matches(text, pattern, ignoreCase, cancellationToken);
    }

    /// <summary>可选正则校验；返回是否匹配。pattern 为空视为不校验（matched=true）。</summary>
    public static bool Matches(string text, string pattern, bool ignoreCase, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return true;
        if (pattern.Length > 4096) throw new InvalidOperationException("expectPattern must be at most 4096 characters.");
        var options = RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
        try
        {
            return Regex.IsMatch(text, pattern, options, MatchTimeout);
        }
        catch (RegexMatchTimeoutException)
        {
            throw new InvalidOperationException($"expectPattern evaluation exceeded {MatchTimeout.TotalMilliseconds} ms.");
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException("expectPattern is not a valid regular expression: " + ex.Message, ex);
        }
    }

    /// <summary>统一构造结果；三个节点共用一套端口，避免下游按传输类型换接线。</summary>
    public static NodeExecutorResult Result(
        string type,
        string deviceId,
        string endpoint,
        string transport,
        byte[] response,
        bool matched,
        double elapsedMs,
        Dictionary<string, object?> detail,
        string requestId,
        string requestState,
        uint sequence,
        string sequenceFormat,
        bool matchEvaluated = true,
        double? connectMs = null,
        double? sendMs = null,
        double? readMs = null,
        string? matchOn = null,
        byte[]? trailing = null,
        IReadOnlyDictionary<string, VisionValue>? extraOutputs = null,
        IReadOnlyDictionary<string, object?>? extraSummary = null)
    {
        var text = Encoding.UTF8.GetString(response);
        var trailingText = trailing is { Length: > 0 } ? Encoding.UTF8.GetString(trailing) : string.Empty;
        var diagnostics = CoordinateValidation.Diagnostics(
            type,
            [("deviceId", deviceId), ("endpoint", endpoint), ("transport", transport),
             ("bytesRead", response.Length), ("matched", matched), ("matchEvaluated", matchEvaluated), ("matchOn", matchOn),
             ("elapsedMs", elapsedMs), ("connectMs", connectMs), ("sendMs", sendMs), ("readMs", readMs),
             ("requestId", requestId), ("requestState", requestState), ("sequence", sequence),
             ("sequenceFormat", sequenceFormat), ("automaticRetry", false),
             ("trailingBytes", trailing?.Length ?? 0),
             ("trailingHex", trailing is { Length: > 0 } ? ToHex(trailing.AsSpan(0, Math.Min(trailing.Length, 128))) : null),
             ("responseHex", ToHex(response.AsSpan(0, Math.Min(response.Length, 256))))]);
        var summary = new Dictionary<string, object?>(detail)
        {
            ["deviceId"] = deviceId,
            ["endpoint"] = endpoint,
            ["transport"] = transport,
            ["bytesRead"] = response.Length,
            ["matched"] = matched,
            ["matchEvaluated"] = matchEvaluated,
            ["matchOn"] = matchOn,
            ["elapsedMs"] = elapsedMs,
            ["connectMs"] = connectMs,
            ["sendMs"] = sendMs,
            ["readMs"] = readMs,
            ["requestId"] = requestId,
            ["requestState"] = requestState,
            ["sequence"] = sequence,
            ["sequenceFormat"] = sequenceFormat,
            ["automaticRetry"] = false,
            ["trailingBytes"] = trailing?.Length ?? 0,
            ["trailingHex"] = trailing is { Length: > 0 } ? ToHex(trailing.AsSpan(0, Math.Min(trailing.Length, 128))) : null,
            ["trailingText"] = trailingText.Length <= 200 ? trailingText : trailingText[..200] + "…",
            ["response"] = text.Length <= 200 ? text : text[..200] + "…",
            ["diagnostics"] = diagnostics
        };
        var outputs = new Dictionary<string, VisionValue>
        {
            ["response"] = VisionValue.String(text),
            ["responseHex"] = VisionValue.String(ToHex(response)),
            ["bytesRead"] = VisionValue.Integer(response.Length),
            ["matched"] = VisionValue.Boolean(matched),
            ["matchEvaluated"] = VisionValue.Boolean(matchEvaluated),
            ["matchOn"] = VisionValue.String(matchOn ?? "text"),
            ["endpoint"] = VisionValue.String(endpoint),
            ["connectMs"] = VisionValue.Double(connectMs ?? 0),
            ["sendMs"] = VisionValue.Double(sendMs ?? 0),
            ["readMs"] = VisionValue.Double(readMs ?? 0),
            ["elapsedMs"] = VisionValue.Double(elapsedMs),
            ["requestId"] = VisionValue.String(requestId),
            ["requestState"] = VisionValue.String(requestState),
            ["sequence"] = VisionValue.Integer(sequence),
            ["sequenceFormat"] = VisionValue.String(sequenceFormat),
            ["automaticRetry"] = VisionValue.Boolean(false),
            ["trailingBytes"] = VisionValue.Integer(trailing?.Length ?? 0),
            ["trailingHex"] = VisionValue.String(trailing is { Length: > 0 } ? ToHex(trailing.AsSpan(0, Math.Min(trailing.Length, 128))) : string.Empty),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        if (extraOutputs is not null)
            foreach (var pair in extraOutputs) outputs[pair.Key] = pair.Value;
        if (extraSummary is not null)
            foreach (var pair in extraSummary) summary[pair.Key] = pair.Value;
        return new NodeExecutorResult(outputs, summary);
    }
}

/// <summary>
/// 自定义 TCP 协议请求（device.tcpRequest，2026-10-26 · 缺口分析 P0-7）。
///
/// 定位：现场大量设备只有私有 ASCII/二进制协议（扫码枪、光源控制器、拧紧枪、力传感器），既没有 HTTP 也没有
/// PLC 寄存器。此前只能靠上位机转接或写插件。
///
/// 传输语义刻意保持"一次请求一条连接"：
/// - 不维持长连接，避免引入连接池状态、半包粘包与会话泄漏；
/// - 每次请求独立超时，超时即关闭连接，不重发（协议是否已到达对端未知，自动重发可能造成重复动作）；
/// - 真实派发前后持有设备所有权许可（IDeviceCommandOwnershipGate），与 PLC/机器人写入共用同一套安全闸门。
/// </summary>
public sealed class TcpRequestNode(IDeviceCommandOwnershipGate? ownershipGate = null) : IVisionNodeExecutor
{
    public string Type => "device.tcpRequest";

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

        var payload = context.TryGetValue("payload", out var connected)
            ? connected.Require<string>("payload")
            : node.GetString("payload", string.Empty);
        var requestId = Guid.NewGuid().ToString("N");
        var sequence = ProtocolFraming.NextSequence();
        var sequenceFormat = node.GetString("sequenceFormat", "none").Trim().ToLowerInvariant();
        if (sequenceFormat is not ("none" or "ascii" or "hex" or "binary2" or "binary4"))
            throw new InvalidOperationException("device.tcpRequest sequenceFormat must be none, ascii, hex, binary2 or binary4.");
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
        var stopwatch = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
        byte[] response;
        byte[] trailing = [];
        bool matched;
        var transmissionAttempted = false;
        var stage = "connect";
        double connectMs = 0, sendMs = 0, readMs = 0;
        // 派发边界：所有权失效（租约被释放/换代）时闸门抛错，请求根本不会发出。
        using var permit = (ownershipGate ?? AllowAllDeviceCommandOwnershipGate.Instance)
            .AcquireCommandPermit(DeviceCommandResourceKinds.Device, deviceId);
        try
        {
            using var client = new TcpClient { NoDelay = true };
            var connectWatch = Stopwatch.StartNew();
            await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            connectWatch.Stop(); connectMs = connectWatch.Elapsed.TotalMilliseconds;
            var stream = client.GetStream();
            if (frame.Length > 0)
            {
                stage = "send";
                transmissionAttempted = true;
                var sendWatch = Stopwatch.StartNew();
                await stream.WriteAsync(frame, timeout.Token).ConfigureAwait(false);
                await stream.FlushAsync(timeout.Token).ConfigureAwait(false);
                sendWatch.Stop(); sendMs = sendWatch.Elapsed.TotalMilliseconds;
            }
            stage = "read";
            var readWatch = Stopwatch.StartNew();
            var readResult = await ProtocolFraming.ReadResponseAsync(stream, readMode, readTerminator, readLength, maxResponse, timeout.Token, interByteTimeoutMs).ConfigureAwait(false);
            response = readResult.Payload;
            trailing = readResult.Trailing;
            readWatch.Stop(); readMs = readWatch.Elapsed.TotalMilliseconds;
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
            if (!matched && node.GetBool("requireMatch", false))
                throw new InvalidOperationException(
                    $"device.tcpRequest '{deviceId}' response from {endpoint} did not match expectPattern '{node.GetString("expectPattern", string.Empty)}'; got '{Clip(text)}'.");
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
            throw ProtocolFraming.Failure(Type, deviceId, endpoint, requestId, stage, transmissionAttempted,
                $"failed talking to {endpoint}: {ex.SocketErrorCode} {ex.Message}{warning}", ex);
        }
        catch (IOException ex)
        {
            throw ProtocolFraming.Failure(Type, deviceId, endpoint, requestId, stage, transmissionAttempted,
                $"failed talking to {endpoint}: {ex.Message}" + (transmissionAttempted ? " The request may already have reached the peer; verify device state before retrying." : " The request was not sent."), ex);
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
        return ProtocolFraming.Result(Type, deviceId, endpoint, "tcp", response, matched, stopwatch.Elapsed.TotalMilliseconds,
            new Dictionary<string, object?> { ["requestBytes"] = frame.Length, ["readMode"] = readMode, ["interByteTimeoutMs"] = interByteTimeoutMs, ["trailingBytes"] = trailing.Length, ["responseSequenceOffset"] = sequenceOffset },
            requestId, readMode == "none" ? "sentNoReply" : "responseConfirmed", sequence, sequenceFormat,
            matchEvaluated: readMode != "none", connectMs: connectMs, sendMs: sendMs, readMs: readMs, trailing: trailing);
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

/// <summary>
/// 自定义 UDP 协议（device.udpMessage）。与 TCP 共用报文语义，但按数据报收发：
/// 每次请求一个数据报，可等待一个应答数据报。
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
        var expectPattern = node.GetString("expectPattern", string.Empty);
        var requireMatch = node.GetBool("requireMatch", false);
        if (!expectsReply && (!string.IsNullOrWhiteSpace(expectPattern) || requireMatch))
            throw new InvalidOperationException("device.udpMessage expectReply=false cannot evaluate expectPattern/requireMatch; disable response matching or enable replies.");
        var maxResponse = ProtocolFraming.RequireRange(node.GetInt("maxResponseBytes", 4096), 16, ProtocolFraming.MaxResponseCeiling, "device.udpMessage maxResponseBytes");
        var endpoint = $"{host}:{port}";
        var stopwatch = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
        byte[] response = [];
        var sent = false;
        var stage = "resolve";
        using var permit = (ownershipGate ?? AllowAllDeviceCommandOwnershipGate.Instance)
            .AcquireCommandPermit(DeviceCommandResourceKinds.Device, deviceId);
        try
        {
            using var client = new UdpClient();
            var remote = new System.Net.IPEndPoint(System.Net.IPAddress.Parse(await ResolveAsync(host, timeout.Token)), port);
            client.Connect(remote); // filters every datagram not from the expected endpoint
            stage = "send";
            await client.SendAsync(datagram, timeout.Token).ConfigureAwait(false);
            sent = true;
            if (expectsReply)
            {
                stage = "read";
                while (true)
                {
                    var received = await client.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                    if (received.Buffer.Length > maxResponse)
                        throw new InvalidOperationException($"device.udpMessage reply is {received.Buffer.Length} bytes which exceeds maxResponseBytes={maxResponse}; the datagram was rejected without truncation.");
                    // A missing/mismatched echo is an old or unrelated datagram: discard it and
                    // keep waiting within the original budget rather than accepting stale data.
                    if (sequenceFormat == "none" || ProtocolFraming.HasSequenceEcho(received.Buffer, sequenceFormat, sequence))
                    {
                        response = received.Buffer;
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw ProtocolFraming.Failure(Type, deviceId, endpoint, requestId, stage, sent,
                sent ? $"timed out after {timeoutMs} ms waiting for a correlated reply from {endpoint}; the datagram may already have been executed and must not be blindly resent."
                     : $"timed out after {timeoutMs} ms before sending to {endpoint}; request was not sent.", ex);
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
            new Dictionary<string, object?> { ["sentBytes"] = datagram.Length, ["expectReply"] = expectsReply, ["maxResponseBytes"] = maxResponse, ["warnings"] = warnings },
            requestId, requestState, sequence, sequenceFormat,
            matchEvaluated: expectsReply,
            extraOutputs: new Dictionary<string, VisionValue>
            {
                ["warningCount"] = VisionValue.Integer(uncorrelated ? 1 : 0),
                ["warnings"] = VisionValue.String(warnings)
            },
            extraSummary: new Dictionary<string, object?> { ["warningCount"] = uncorrelated ? 1 : 0 });
    }

    private static async Task<string> ResolveAsync(string host, CancellationToken cancellationToken)
    {
        if (System.Net.IPAddress.TryParse(host, out var literal)) return literal.ToString();
        var addresses = await System.Net.Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        return addresses.FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork)?.ToString()
            ?? throw new InvalidOperationException($"device.udpMessage cannot resolve '{host}' to an IPv4 address.");
    }
}

/// <summary>
/// 自定义串口协议（device.serialPort）。面向光源控制器、扫码枪、拧紧枪这类只有 RS-232/485 文本协议的设备。
///
/// 参数命名与应答模式同 TCP 节点，但请求校验不同：串口总是要求非空负载，TCP 仅在 readMode != none 时要求。
/// 传输层差异：
/// - 每次请求打开-发送-接收-关闭；串口是独占资源，长期占用会挡住其他工位与手动调试；
/// - DTR/RTS 可配（不少 485 转换器与老设备依赖其电平）；
/// - 超时后关闭端口，不重发。
/// </summary>
public sealed class SerialRequestNode(IDeviceCommandOwnershipGate? ownershipGate = null) : IVisionNodeExecutor
{
    public string Type => "device.serialPort";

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
            using var port = new SerialPort(portName, baudRate, parity, dataBits, stopBits)
            {
                Handshake = Handshake.None,
                DtrEnable = node.GetBool("dtrEnable", false),
                RtsEnable = node.GetBool("rtsEnable", false),
                ReadTimeout = interByteTimeoutMs,
                WriteTimeout = timeoutMs
            };
            port.Open();
            port.DiscardInBuffer(); // never let a previous frame satisfy this request
            stage = "send";
            sent = true; // a failed write still has an unknown device outcome
            port.Write(frame, 0, frame.Length);
            // 串口读不支持可靠的异步取消（Windows 上 BaseStream.ReadAsync 无视 CancellationToken），
            // 因此用同步 Read + ReadTimeout 逐字节读，并在每字节之间检查取消，避免超时后仍挂住。
            stage = "read";
            // SerialPort.Read 是同步阻塞调用，CancellationToken 不能中断它。读取放到独立任务，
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
            new Dictionary<string, object?> { ["requestBytes"] = frame.Length, ["readMode"] = readMode, ["interByteTimeoutMs"] = interByteTimeoutMs, ["inputBufferDiscarded"] = true, ["profileConfigured"] = profile.Configured },
            requestId, readMode == "none" ? "sentNoReply" : "responseConfirmed", sequence, sequenceFormat,
            matchEvaluated: readMode != "none", matchOn: matchOn, extraOutputs: profileOutputs, extraSummary: profileSummary);
    }

    /// <summary>同步读取串口应答：ReadTimeout 由端口配置承担，逐字节读取以便每字节检查取消。</summary>
    private static byte[] ReadSerial(SerialPort port, string readMode, byte[] readTerminator, int readLength, int maxResponseBytes, CancellationToken cancellationToken)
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
