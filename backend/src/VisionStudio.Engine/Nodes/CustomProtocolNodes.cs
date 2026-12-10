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
