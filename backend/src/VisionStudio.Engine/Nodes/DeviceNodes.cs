using System.Diagnostics;
using System.Globalization;
using VisionStudio.Engine.Device;

namespace VisionStudio.Engine.Nodes;

public static class DeviceNodeValidation
{
    public static string RequireId(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException($"{name} must be non-empty.");
        var trimmed = value.Trim();
        if (trimmed.Length > 128) throw new InvalidOperationException($"{name} must be at most 128 characters.");
        return trimmed;
    }
}

public sealed class DeviceReadTagNode(DeviceManager devices) : IVisionNodeExecutor
{
    public string Type => "device.readTag";

    public async ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");

        cancellationToken.ThrowIfCancellationRequested();

        if (context is null) throw new ArgumentNullException(nameof(context));

        var deviceId = DeviceNodeValidation.RequireId(node.GetString("deviceId", "virtual-modbus-1"), "device.readTag deviceId");
        var tagId = DeviceNodeValidation.RequireId(node.GetString("tagId", "trigger"), "device.readTag tagId");
        var fresh = node.GetBool("fresh", false);
        var autoConnect = node.GetBool("autoConnect", true);
        var requireGood = node.GetBool("requireGoodQuality", false);
        var maxAgeMs = node.GetDouble("maxAgeMs", 0);
        if (!double.IsFinite(maxAgeMs) || maxAgeMs < 0) throw new InvalidOperationException("device.readTag maxAgeMs must be finite and >= 0 (0 disables).");
        var rejectNullValue = node.GetBool("rejectNullValue", false);
        var timeoutMs = ProtocolFraming.RequireRange(node.GetInt("timeoutMs", 5000), 50, 120_000, "device.readTag timeoutMs");
        var retryPolicy = NodeCompletionGuards.RetryPolicy(node);
        var maxAttempts = NodeCompletionGuards.RetryAttempts(retryPolicy);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeoutMs);

        DeviceTagReadResult read;
        var attempts = 0;
        for (var attempt = 1; ; attempt++)
        {
            attempts = attempt;
            timeoutCts.Token.ThrowIfCancellationRequested();
            try
            {
                read = await devices.ReadTagDetailedAsync(deviceId, tagId, fresh, autoConnect, timeoutCts.Token).ConfigureAwait(false);
                break;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
            {
                throw new TimeoutException($"device.readTag timed out after {timeoutMs} ms for '{deviceId}/{tagId}' (attempts={attempts}).");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (attempt >= maxAttempts)
                    throw new InvalidOperationException($"device.readTag failed for '{deviceId}/{tagId}' after {attempts} attempt(s): {ex.Message}", ex);
                try { await Task.Delay(100 * attempt, timeoutCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
                {
                    throw new TimeoutException($"device.readTag timed out after {timeoutMs} ms for '{deviceId}/{tagId}' (attempts={attempts}).");
                }
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        var sample = read.Sample;
        cancellationToken.ThrowIfCancellationRequested();
        if (requireGood && !string.Equals(sample.Quality.ToString(), "Good", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"device.readTag requireGoodQuality rejected quality '{sample.Quality}' for '{deviceId}/{tagId}'.");
        var ageMs = Math.Max(0d, (DateTimeOffset.UtcNow - sample.Timestamp).TotalMilliseconds);
        var timestampValid = IsTimestampValid(sample.Timestamp);
        if (maxAgeMs > 0 && !timestampValid)
            throw new InvalidOperationException($"device.readTag timestamp is missing, invalid or in the future for '{deviceId}/{tagId}'; maxAgeMs cannot be evaluated.");
        if (maxAgeMs > 0 && ageMs > maxAgeMs)
            throw new InvalidOperationException($"device.readTag sample age {ageMs:0} ms exceeds maxAgeMs {maxAgeMs:0} ms for '{deviceId}/{tagId}'.");
        if (rejectNullValue && sample.Value is null)
            throw new InvalidOperationException($"device.readTag rejectNullValue rejected null value for '{deviceId}/{tagId}'.");
        return Result(sample, deviceId, fresh, autoConnect, requireGood, maxAgeMs, read.FromCache, read.Attempts, read.DriverRoundTripMs, attempts, timeoutMs, retryPolicy);
    }

    internal static NodeExecutorResult Result(DeviceTagSample sample, string deviceId, bool? fresh = null, bool? autoConnect = null,
        bool? requireGoodQuality = null, double? maxAgeMs = null, bool? fromCache = null, int? readAttempts = null,
        double? driverRoundTripMs = null, int? nodeAttempts = null, int? timeoutMs = null, string? retryPolicy = null)
    {
        if (sample.Value is double d && !double.IsFinite(d) || sample.Value is float f && !float.IsFinite(f))
            throw new InvalidOperationException($"Device tag '{deviceId}/{sample.TagId}' returned a non-finite numeric value.");
        var tagValue = new VisionDeviceTagValue(deviceId, sample.TagId, sample.DataType.ToString(), sample.Value, sample.Quality.ToString(), sample.Timestamp);
        var boolValue = false;
        var boolValueValid = false;
        try { boolValue = sample.AsBoolean(); boolValueValid = true; } catch (InvalidOperationException) { /* 值不是布尔类型：跳过该输出 */ }
        var numberValue = 0d;
        var numberValueValid = false;
        try { numberValue = sample.AsDouble(); numberValueValid = true; } catch (InvalidOperationException) { /* 值不是数值类型：跳过该输出 */ }
        var integerValue = 0L;
        var integerValueValid = false;
        try { integerValue = sample.AsInteger(); integerValueValid = true; } catch (InvalidOperationException) { /* 值不是整数类型：跳过该输出 */ }
        var numberValueLossless = numberValueValid && (!integerValueValid || (decimal)numberValue == (decimal)integerValue);
        var ageMs = Math.Max(0d, (DateTimeOffset.UtcNow - sample.Timestamp).TotalMilliseconds);
        var timestampValid = IsTimestampValid(sample.Timestamp);
        var observableAgeMs = timestampValid ? ageMs : -1d;
        var hasValue = sample.Value is not null;
        var textValueValid = hasValue;
        var textValue = sample.AsText();
        var effectiveAttempts = nodeAttempts ?? readAttempts ?? 0;
        var diag = CoordinateValidation.Diagnostics("device.readTag",
            ("deviceId", deviceId), ("tagId", sample.TagId), ("dataType", sample.DataType.ToString()),
            ("quality", sample.Quality.ToString()), ("fresh", fresh), ("autoConnect", autoConnect),
            ("fromCache", fromCache), ("readAttempts", readAttempts), ("attemptCount", effectiveAttempts),
            ("timeoutMs", timeoutMs), ("retryPolicy", retryPolicy), ("driverRoundTripMs", driverRoundTripMs),
            ("requireGoodQuality", requireGoodQuality), ("maxAgeMs", maxAgeMs), ("ageMs", observableAgeMs),
            ("timestampValid", timestampValid), ("hasValue", hasValue), ("boolValue", boolValue), ("numberValue", numberValue),
            ("boolValueValid", boolValueValid), ("numberValueValid", numberValueValid),
            ("integerValue", integerValue), ("integerValueValid", integerValueValid), ("numberValueLossless", numberValueLossless));
        return new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["value"] = VisionValue.DeviceTag(tagValue),
                ["boolValue"] = VisionValue.Boolean(boolValue),
                ["boolValueValid"] = VisionValue.Boolean(boolValueValid),
                ["numberValue"] = VisionValue.Double(numberValue),
                ["numberValueValid"] = VisionValue.Boolean(numberValueValid),
                ["integerValue"] = VisionValue.Integer(integerValue),
                ["integerValueValid"] = VisionValue.Boolean(integerValueValid),
                ["numberValueLossless"] = VisionValue.Boolean(numberValueLossless),
                ["textValue"] = VisionValue.String(textValue),
                ["hasValue"] = VisionValue.Boolean(hasValue),
                ["textValueValid"] = VisionValue.Boolean(textValueValid),
                ["fromCache"] = VisionValue.Boolean(fromCache ?? false),
                ["readAttempts"] = VisionValue.Integer(readAttempts ?? 0),
                ["attemptCount"] = VisionValue.Integer(effectiveAttempts),
                ["warningCount"] = VisionValue.Integer(0),
                ["driverRoundTripMs"] = VisionValue.Double(driverRoundTripMs ?? 0),
                ["quality"] = VisionValue.String(sample.Quality.ToString()),
                ["timestamp"] = VisionValue.String(sample.Timestamp.ToString("O")),
                ["timestampValid"] = VisionValue.Boolean(timestampValid),
                ["ageMs"] = VisionValue.Double(observableAgeMs),
                ["isGoodQuality"] = VisionValue.Boolean(sample.Quality == DeviceTagQuality.Good),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["deviceId"] = deviceId,
                ["tagId"] = sample.TagId,
                ["dataType"] = sample.DataType.ToString(),
                ["value"] = sample.Value,
                ["quality"] = sample.Quality.ToString(),
                ["timestamp"] = sample.Timestamp,
                ["timestampValid"] = timestampValid,
                ["ageMs"] = observableAgeMs,
                ["boolValueValid"] = boolValueValid,
                ["numberValueValid"] = numberValueValid,
                ["integerValue"] = integerValue,
                ["integerValueValid"] = integerValueValid,
                ["numberValueLossless"] = numberValueLossless,
                ["hasValue"] = hasValue, ["textValue"] = textValue, ["textValueValid"] = textValueValid,
                ["fromCache"] = fromCache, ["readAttempts"] = readAttempts, ["driverRoundTripMs"] = driverRoundTripMs,
                ["diagnostics"] = diag
            });
    }

    internal static bool IsTimestampValid(DateTimeOffset timestamp)
    {
        if (timestamp == default) return false;
        var now = DateTimeOffset.UtcNow;
        // A small skew allowance avoids rejecting devices whose clock is only marginally ahead.
        return timestamp <= now.AddSeconds(1);
    }
}

public sealed class DeviceWriteTagNode(DeviceManager devices) : IVisionNodeExecutor
{
    public string Type => "device.writeTag";

    public async ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        cancellationToken.ThrowIfCancellationRequested();

        if (context is null) throw new ArgumentNullException(nameof(context));

        var deviceId = DeviceNodeValidation.RequireId(node.GetString("deviceId", "virtual-modbus-1"), "device.writeTag deviceId");
        var tagId = DeviceNodeValidation.RequireId(node.GetString("tagId", "statusText"), "device.writeTag tagId");
        var autoConnect = node.GetBool("autoConnect", true);
        var requireConfirmation = node.GetBool("requireConfirmation", false);
        var valueTolerance = node.GetDouble("valueTolerance", 1e-9);
        if (!double.IsFinite(valueTolerance) || valueTolerance < 0)
            throw new InvalidOperationException("device.writeTag valueTolerance must be finite and >= 0.");
        var timeoutMs = ProtocolFraming.RequireRange(node.GetInt("timeoutMs", 5000), 50, 120_000, "device.writeTag timeoutMs");
        var retryPolicy = NodeCompletionGuards.RetryPolicy(node);
        var requestedAttempts = NodeCompletionGuards.RetryAttempts(retryPolicy);
        var allowWriteRetry = node.GetBool("allowWriteRetry", false);
        var preWriteAttempts = allowWriteRetry ? requestedAttempts : 1;
        var retrySuppressed = requestedAttempts > 1 && !allowWriteRetry;
        var retrySuppressedReason = retrySuppressed ? "write-retry-disabled" : null;
        var commandId = Guid.NewGuid().ToString("N");
        object? value;
        var writeCompleted = false;
        var attempts = 1;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeoutMs);

        try
        {
            var hasInput = context.TryGetValue("value", out var incoming);
            if (hasInput)
            {
                value = incoming.Value is VisionDeviceTagValue tagged ? tagged.Value : incoming.Value;
            }
            else
            {
                value = ParseFallback(node.GetString("valueType", "String"), node.GetString("fallbackValue", "Vision OK"));
            }

            if (value is null) throw new InvalidOperationException($"device.writeTag value is null for '{deviceId}/{tagId}'.");
            var definition = devices.Require(deviceId).Tags.FirstOrDefault(tag => tag.Id.Equals(tagId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"device.writeTag tag '{tagId}' is not defined on '{deviceId}'.");
            var expectedValue = DeviceValueConversion.ConvertTo(definition.DataType, value);
            if (autoConnect && devices.Get(deviceId).ConnectionState != DeviceConnectionState.Connected)
            {
                for (var attempt = 1; ; attempt++)
                {
                    attempts = attempt;
                    try
                    {
                        await devices.ConnectAsync(deviceId, timeoutCts.Token).ConfigureAwait(false);
                        break;
                    }
                    catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
                    {
                        var error = new TimeoutException($"device.writeTag timed out after {timeoutMs} ms while connecting to '{deviceId}' before writing.", ex);
                        AttachRecoveryData(error, "notSent", false, commandId);
                        throw error;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        if (attempt >= preWriteAttempts)
                        {
                            var error = new InvalidOperationException($"device.writeTag failed connecting to '{deviceId}' before write (attempts={attempts}): {ex.Message}", ex);
                            AttachRecoveryData(error, "notSent", false, commandId);
                            throw error;
                        }
                        await Task.Delay(100 * attempt, timeoutCts.Token).ConfigureAwait(false);
                    }
                }
            }

            DeviceTagSample sample;
            try
            {
                // Write and read-back share one command gate in DeviceManager, so a competing write
                // cannot land inside the verification window. Any exception after entering this call
                // is conservatively unknown: the manager may fail before or after the driver write.
                sample = await devices.WriteTagAndReadBackAsync(deviceId, tagId, expectedValue, autoConnect, timeoutCts.Token);
                writeCompleted = true;
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
            {
                var error = new TimeoutException(
                    $"device.writeTag outcomeUnknown: the write/read-back for '{deviceId}/{tagId}' timed out after {timeoutMs} ms and may already be applied (commandId={commandId}).", ex);
                AttachRecoveryData(error, "outcomeUnknown", true, commandId);
                throw error;
            }
            catch (OperationCanceledException ex)
            {
                var error = new OperationCanceledException(
                    $"device.writeTag outcomeUnknown: the write/read-back for '{deviceId}/{tagId}' was cancelled and may already be applied (commandId={commandId}). {ex.Message}", ex, ex.CancellationToken);
                AttachRecoveryData(error, "outcomeUnknown", true, commandId);
                throw error;
            }
            catch (Exception ex)
            {
                var error = new InvalidOperationException(
                    $"device.writeTag outcomeUnknown: wrote '{deviceId}/{tagId}' but write/read-back failed; the write may already be applied (commandId={commandId}). {ex.Message}", ex);
                AttachRecoveryData(error, "outcomeUnknown", true, commandId);
                throw error;
            }
            var result = DeviceReadTagNode.Result(sample, deviceId, fresh: true, autoConnect: autoConnect, nodeAttempts: attempts, timeoutMs: timeoutMs, retryPolicy: retryPolicy);
            var confirmed = sample.Quality == DeviceTagQuality.Good
                && sample.DataType == definition.DataType
                && ValuesMatch(sample.DataType, expectedValue, sample.Value, valueTolerance);
            var writeOutcome = confirmed ? "confirmed" : "unconfirmed";
            var reconciliationRequired = !confirmed;
            var recoveryAction = reconciliationRequired ? "manual-intent" : "none";
            var warnings = retrySuppressed ? 1 : 0;
            var diag = CoordinateValidation.Diagnostics(Type,
                ("deviceId", deviceId), ("tagId", tagId), ("operation", "WriteAndVerify"),
                ("commandId", commandId), ("quality", sample.Quality.ToString()), ("autoConnect", autoConnect),
                ("valueSource", hasInput ? "input" : "fallback"),
                ("valueType", hasInput ? definition.DataType.ToString() : node.GetString("valueType", "String")),
                ("expectedValue", expectedValue), ("actualValue", sample.Value), ("valueTolerance", valueTolerance),
                ("confirmed", confirmed), ("writeOutcome", writeOutcome), ("requireConfirmation", requireConfirmation),
                ("retryAllowed", false), ("retryPolicy", retryPolicy), ("allowWriteRetry", allowWriteRetry),
                ("retrySuppressed", retrySuppressed), ("retrySuppressedReason", retrySuppressedReason),
                ("timeoutMs", timeoutMs), ("attemptCount", attempts), ("warningCount", warnings),
                ("reconciliationRequired", reconciliationRequired), ("recoveryAction", recoveryAction),
                ("boolValueValid", result.Summary["boolValueValid"]), ("numberValueValid", result.Summary["numberValueValid"]));
            if (requireConfirmation && !confirmed)
            {
                var error = new InvalidOperationException(
                    $"device.writeTag.unconfirmed: '{deviceId}/{tagId}' expected '{expectedValue}' but read back '{sample.Value}' (quality={sample.Quality}, commandId={commandId}); requireConfirmation=true rejects the run. retryAllowed=false; manual reconciliation is required.");
                AttachRecoveryData(error, writeOutcome, true, commandId);
                error.Data["diagnostics"] = diag;
                throw error;
            }
            var outputs = new Dictionary<string, VisionValue>(result.Outputs)
            {
                ["diagnostics"] = VisionValue.String(diag),
                ["confirmed"] = VisionValue.Boolean(confirmed),
                ["writeOutcome"] = VisionValue.String(writeOutcome),
                ["retryAllowed"] = VisionValue.Boolean(false),
                ["reconciliationRequired"] = VisionValue.Boolean(reconciliationRequired),
                ["recoveryAction"] = VisionValue.String(recoveryAction),
                ["commandId"] = VisionValue.String(commandId),
                ["expectedValue"] = VisionValue.String(Convert.ToString(expectedValue, CultureInfo.InvariantCulture) ?? string.Empty),
                ["actualValue"] = VisionValue.String(Convert.ToString(sample.Value, CultureInfo.InvariantCulture) ?? string.Empty),
                ["valueTolerance"] = VisionValue.Double(valueTolerance),
                ["attemptCount"] = VisionValue.Integer(attempts),
                ["warningCount"] = VisionValue.Integer(warnings)
            };
            return result with
            {
                Outputs = outputs,
                Summary = new Dictionary<string, object?>(result.Summary)
                {
                    ["operation"] = "WriteAndVerify",
                    ["commandId"] = commandId,
                    ["writtenValue"] = sample.Value,
                    ["expectedValue"] = expectedValue,
                    ["actualValue"] = sample.Value,
                    ["valueTolerance"] = valueTolerance,
                    ["confirmed"] = confirmed,
                    ["writeOutcome"] = writeOutcome,
                    ["requireConfirmation"] = requireConfirmation,
                    ["retryAllowed"] = false,
                    ["reconciliationRequired"] = reconciliationRequired,
                    ["recoveryAction"] = recoveryAction,
                    ["diagnostics"] = diag
                }
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (ex.Data.Contains("writeOutcome")) throw;
            var outcome = writeCompleted ? "outcomeUnknown" : "notSent";
            var error = new InvalidOperationException($"device.writeTag failed for '{deviceId}/{tagId}': {ex.Message}", ex);
            AttachRecoveryData(error, outcome, writeCompleted, commandId);
            throw error;
        }
    }

    private static void AttachRecoveryData(Exception error, string writeOutcome, bool reconciliationRequired, string commandId)
    {
        error.Data["writeOutcome"] = writeOutcome;
        error.Data["retryAllowed"] = false;
        error.Data["reconciliationRequired"] = reconciliationRequired;
        error.Data["recoveryAction"] = reconciliationRequired ? "manual-intent" : "none";
        error.Data["commandId"] = commandId;
    }

    private static bool ValuesMatch(DeviceTagDataType type, object? expected, object? actual, double tolerance)
    {
        if (expected is null || actual is null) return expected is null && actual is null;
        return type switch
        {
            DeviceTagDataType.Boolean => expected is bool e && actual is bool a && e == a,
            DeviceTagDataType.Integer => expected is long e && actual is long a && e == a,
            DeviceTagDataType.Double => expected is double e && actual is double a && Math.Abs(e - a) <= tolerance,
            DeviceTagDataType.String => string.Equals(Convert.ToString(expected, CultureInfo.InvariantCulture),
                Convert.ToString(actual, CultureInfo.InvariantCulture), StringComparison.Ordinal),
            _ => false
        };
    }

    private static object ParseFallback(string type, string text)
        => type.Trim().ToLowerInvariant() switch
        {
            "boolean" or "bool" => bool.TryParse(text, out var b)
                ? b
                : text.Trim().Equals("1", StringComparison.Ordinal) || text.Trim().Equals("on", StringComparison.OrdinalIgnoreCase)
                    ? true
                    : text.Trim().Equals("0", StringComparison.Ordinal) || text.Trim().Equals("off", StringComparison.OrdinalIgnoreCase)
                        ? false
                        : throw new InvalidOperationException($"device.writeTag fallbackValue '{text}' is not a valid boolean."),
            "integer" or "int" => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)
                ? i
                : throw new InvalidOperationException($"device.writeTag fallbackValue '{text}' is not a valid integer."),
            "double" or "number" => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d)
                ? d
                : throw new InvalidOperationException($"device.writeTag fallbackValue '{text}' is not a finite number."),
            "string" => text,
            _ => throw new InvalidOperationException($"device.writeTag valueType '{type}' is not supported.")
        };
}
