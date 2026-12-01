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
        DeviceTagReadResult read;
        try { read = await devices.ReadTagDetailedAsync(deviceId, tagId, fresh, autoConnect, cancellationToken); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { throw new InvalidOperationException($"device.readTag failed for '{deviceId}/{tagId}': {ex.Message}", ex); }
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
        return Result(sample, deviceId, fresh, autoConnect, requireGood, maxAgeMs, read.FromCache, read.Attempts, read.DriverRoundTripMs);
    }

    internal static NodeExecutorResult Result(DeviceTagSample sample, string deviceId, bool? fresh = null, bool? autoConnect = null,
        bool? requireGoodQuality = null, double? maxAgeMs = null, bool? fromCache = null, int? readAttempts = null,
        double? driverRoundTripMs = null)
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
        var diag = CoordinateValidation.Diagnostics("device.readTag",
            ("deviceId", deviceId), ("tagId", sample.TagId), ("dataType", sample.DataType.ToString()),
            ("quality", sample.Quality.ToString()), ("fresh", fresh), ("autoConnect", autoConnect),
            ("fromCache", fromCache), ("readAttempts", readAttempts), ("driverRoundTripMs", driverRoundTripMs),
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
                ["attemptCount"] = VisionValue.Integer(readAttempts ?? 0),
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
        var commandId = Guid.NewGuid().ToString("N");
        object? value;
        var writeCompleted = false;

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
            DeviceTagSample sample;
            try
            {
                // Write and read-back share one command gate in DeviceManager, so a competing write
                // cannot land inside the verification window. Any exception after entering this call
                // is conservatively unknown: the manager may fail before or after the driver write.
                sample = await devices.WriteTagAndReadBackAsync(deviceId, tagId, expectedValue, autoConnect, cancellationToken);
                writeCompleted = true;
                cancellationToken.ThrowIfCancellationRequested();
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
            var result = DeviceReadTagNode.Result(sample, deviceId, fresh: true, autoConnect: autoConnect);
            var confirmed = sample.Quality == DeviceTagQuality.Good
                && sample.DataType == definition.DataType
                && ValuesMatch(sample.DataType, expectedValue, sample.Value, valueTolerance);
            var writeOutcome = confirmed ? "confirmed" : "unconfirmed";
            var reconciliationRequired = !confirmed;
            var recoveryAction = reconciliationRequired ? "manual-intent" : "none";
            var diag = CoordinateValidation.Diagnostics(Type,
                ("deviceId", deviceId), ("tagId", tagId), ("operation", "WriteAndVerify"),
                ("commandId", commandId), ("quality", sample.Quality.ToString()), ("autoConnect", autoConnect),
                ("valueSource", hasInput ? "input" : "fallback"),
                ("valueType", hasInput ? definition.DataType.ToString() : node.GetString("valueType", "String")),
                ("expectedValue", expectedValue), ("actualValue", sample.Value), ("valueTolerance", valueTolerance),
                ("confirmed", confirmed), ("writeOutcome", writeOutcome), ("requireConfirmation", requireConfirmation),
                ("retryAllowed", false), ("reconciliationRequired", reconciliationRequired), ("recoveryAction", recoveryAction),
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
                ["valueTolerance"] = VisionValue.Double(valueTolerance)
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

public sealed class DeviceWaitTagNode(DeviceManager devices) : IVisionNodeExecutor, IVisionNodeDefinitionValidator
{
    public string Type => "device.waitTag";

    void IVisionNodeDefinitionValidator.ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
    {
        var timeout = TimingMs(node, "timeoutMs", 5000, 50, 120000);
        var poll = TimingMs(node, "pollMs", 25, 10, 5000);
        var stable = TimingMs(node, "stableMs", 0, 0, 120000);
        if (poll > timeout || stable > timeout)
            throw new InvalidOperationException($"Node '{node.Id}' pollMs and stableMs must not exceed timeoutMs.");
    }


    public async ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var deviceId = DeviceNodeValidation.RequireId(node.GetString("deviceId", "virtual-modbus-1"), "device.waitTag deviceId");
        var tagId = DeviceNodeValidation.RequireId(node.GetString("tagId", "trigger"), "device.waitTag tagId");
        var op = CoordinateValidation.RequireNonEmpty(node.GetString("operator", "True"), "operator").Trim();
        if (!new[] { "True", "False", "==", "!=", ">", ">=", "<", "<=" }.Contains(op, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"device.waitTag operator '{op}' is not supported.");
        var compare = op.Equals("True", StringComparison.OrdinalIgnoreCase) || op.Equals("False", StringComparison.OrdinalIgnoreCase)
            ? "" : node.GetString("compareValue", "1");
        var timeoutMs = TimingMs(node, "timeoutMs", 5000, 50, 120000);
        var pollMs = TimingMs(node, "pollMs", 25, 10, 5000);
        var stableMs = TimingMs(node, "stableMs", 0, 0, 120000);
        if (pollMs > timeoutMs) throw new InvalidOperationException("device.waitTag pollMs must not exceed timeoutMs.");
        var readTimeoutMsRaw = node.GetDouble("readTimeoutMs", 0);
        if (!double.IsFinite(readTimeoutMsRaw) || readTimeoutMsRaw is < 0 or > 120000 || readTimeoutMsRaw != Math.Truncate(readTimeoutMsRaw))
            throw new InvalidOperationException("device.waitTag readTimeoutMs must be 0 (off) or an integer from 10 to 120000 ms.");
        var readTimeoutMs = (int)readTimeoutMsRaw;
        if (readTimeoutMs is > 0 and < 10)
            throw new InvalidOperationException("device.waitTag readTimeoutMs must be 0 (off) or an integer from 10 to 120000 ms.");
        if (readTimeoutMs > 0 && readTimeoutMs > timeoutMs)
            throw new InvalidOperationException("device.waitTag readTimeoutMs must not exceed timeoutMs.");
        var autoConnect = node.GetBool("autoConnect", true);
        var triggerMode = node.GetString("triggerMode", "Level").Trim();
        var qualityMode = node.GetString("qualityMode", "Any").Trim();
        var qualityLossPolicy = node.GetString("qualityLossPolicy", "resetHold").Trim();
        var onTimeout = node.GetString("onTimeout", "Fail").Trim();
        if (triggerMode.ToLowerInvariant() is not ("level" or "rising" or "falling"))
            throw new InvalidOperationException($"device.waitTag triggerMode '{triggerMode}' is not supported.");
        if (qualityMode.ToLowerInvariant() is not ("any" or "good" or "goodoruncertain"))
            throw new InvalidOperationException($"device.waitTag qualityMode '{qualityMode}' is not supported.");
        if (qualityLossPolicy.ToLowerInvariant() is not ("resethold" or "fail"))
            throw new InvalidOperationException($"device.waitTag qualityLossPolicy '{qualityLossPolicy}' is not supported.");
        if (onTimeout.ToLowerInvariant() is not ("fail" or "continue"))
            throw new InvalidOperationException($"device.waitTag onTimeout '{onTimeout}' is not supported.");
        if (stableMs > timeoutMs)
            throw new InvalidOperationException($"device.waitTag stableMs {stableMs} is greater than timeoutMs {timeoutMs}.");

        var started = Stopwatch.GetTimestamp();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeoutMs);
        DeviceTagSample? last = null;
        bool? previousLevel = null;
        var edgeArmed = !context.TryGetValue("armed", out var armedInput) || armedInput.Require<bool>("armed");
        var qualityRejectedCount = 0;
        var edgeBaselineResets = 0;
        string? lastRejectedQuality = null;
        long? stableSince = null;
        var attempts = 0;
        var lastReadMs = 0d;
        var lastQueueWaitMs = 0d;
        var timeoutStage = "wait";
        try
        {
            while (true)
            {
                timeoutCts.Token.ThrowIfCancellationRequested();
                attempts++;
                var readStarted = Stopwatch.GetTimestamp();
                timeoutStage = "read";
                DeviceTagReadResult read;
                try
                {
                    // WaitAsync bounds each driver read even when the driver ignores the token,
                    // so a stuck vendor call cannot pin the node until the overall timeout.
                    var readTask = devices.ReadTagDetailedAsync(deviceId, tagId, fresh: true, autoConnect, timeoutCts.Token);
                    read = readTimeoutMs > 0
                        ? await readTask.WaitAsync(TimeSpan.FromMilliseconds(readTimeoutMs), timeoutCts.Token)
                        : await readTask.WaitAsync(timeoutCts.Token);
                }
                catch (TimeoutException) when (!cancellationToken.IsCancellationRequested)
                {
                    lastReadMs = Stopwatch.GetElapsedTime(readStarted).TotalMilliseconds;
                    timeoutStage = "read-timeout";
                    if (onTimeout.Equals("Continue", StringComparison.OrdinalIgnoreCase))
                        return TimedOut(deviceId, tagId, last, op, compare, triggerMode, qualityMode, qualityLossPolicy,
                            edgeArmed, qualityRejectedCount, lastRejectedQuality, Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                            new WaitStats(attempts, lastReadMs, lastReadMs, readTimeoutMs, edgeBaselineResets, timeoutStage));
                    throw new TimeoutException(
                        $"device.waitTag read timed out after {readTimeoutMs:0} ms for '{deviceId}/{tagId}' (stage=read, attempts={attempts}).");
                }
                var elapsedReadCallMs = Stopwatch.GetElapsedTime(readStarted).TotalMilliseconds;
                lastReadMs = read.DriverRoundTripMs;
                lastQueueWaitMs = Math.Max(0d, elapsedReadCallMs - read.DriverRoundTripMs);
                timeoutStage = "wait";
                var sample = read.Sample;
                last = sample;
                if (!QualityAccepted(sample.Quality, qualityMode))
                {
                    qualityRejectedCount++;
                    lastRejectedQuality = sample.Quality.ToString();
                    stableSince = null;
                    // A bad-quality gap must break edge memory: false -> Bad -> true is not a rising edge.
                    if (previousLevel is not null || edgeArmed)
                    {
                        previousLevel = null;
                        edgeArmed = false;
                        edgeBaselineResets++;
                    }
                    if (qualityLossPolicy.Equals("fail", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"device.waitTag qualityLossPolicy=fail rejected quality '{sample.Quality}' for '{deviceId}/{tagId}' after {qualityRejectedCount} rejection(s).");
                    timeoutStage = "quality";
                    await Task.Delay(pollMs, timeoutCts.Token);
                    continue;
                }

                var level = Matches(sample, op, compare);
                var armed = Arm(triggerMode, level, previousLevel, ref edgeArmed);
                previousLevel = level;
                if (!armed)
                {
                    stableSince = null;
                    timeoutStage = "armed-wait";
                    await Task.Delay(pollMs, timeoutCts.Token);
                    continue;
                }

                var now = Stopwatch.GetTimestamp();
                stableSince ??= now;
                if (Stopwatch.GetElapsedTime(stableSince.Value, now).TotalMilliseconds >= stableMs)
                {
                    timeoutCts.Token.ThrowIfCancellationRequested();
                    return Matched(sample, deviceId, op, compare, triggerMode, qualityMode, qualityLossPolicy,
                        edgeArmed, qualityRejectedCount, lastRejectedQuality, Stopwatch.GetElapsedTime(started, now).TotalMilliseconds,
                        new WaitStats(attempts, lastReadMs, lastQueueWaitMs, readTimeoutMs, edgeBaselineResets, "none"));
                }
                timeoutStage = "stable-hold";
                await Task.Delay(pollMs, timeoutCts.Token);
            }
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            var stats = new WaitStats(attempts, lastReadMs, lastQueueWaitMs, readTimeoutMs, edgeBaselineResets, timeoutStage);
            if (onTimeout.Equals("Continue", StringComparison.OrdinalIgnoreCase))
                return TimedOut(deviceId, tagId, last, op, compare, triggerMode, qualityMode, qualityLossPolicy,
                    edgeArmed, qualityRejectedCount, lastRejectedQuality, Stopwatch.GetElapsedTime(started).TotalMilliseconds, stats);
            throw new TimeoutException(
                $"Timed out waiting for device '{deviceId}' tag '{tagId}' after {timeoutMs:0} ms (stage={timeoutStage}, attempts={attempts}).");
        }
    }

    private static int TimingMs(NodeDefinition node, string name, int fallback, int minimum, int maximum)
    {
        var value = node.GetDouble(name, fallback);
        if (!double.IsFinite(value) || value < minimum || value > maximum || value != Math.Truncate(value))
            throw new InvalidOperationException($"device.waitTag {name} must be an integer between {minimum} and {maximum} ms.");
        return (int)value;
    }

    private static bool Arm(string triggerMode, bool level, bool? previousLevel, ref bool edgeArmed)
    {
        if (previousLevel is null)
        {
            // The first sample establishes the baseline. Explicit armed=true enables edge
            // observation from here; it never turns the baseline itself into an edge.
            if (triggerMode.Equals("level", StringComparison.OrdinalIgnoreCase)) return level;
            return false;
        }
        switch (triggerMode.ToLowerInvariant())
        {
            case "rising":
                if (previousLevel == false && level) edgeArmed = true;
                if (!level) edgeArmed = false;
                return edgeArmed && level;
            case "falling":
                if (previousLevel == true && !level) edgeArmed = true;
                if (level) edgeArmed = false;
                return edgeArmed && !level;
            default:
                return level;
        }
    }

    private static bool QualityAccepted(DeviceTagQuality quality, string qualityMode)
        => qualityMode.ToLowerInvariant() switch
        {
            "good" => quality == DeviceTagQuality.Good,
            "goodoruncertain" => quality is DeviceTagQuality.Good or DeviceTagQuality.Uncertain,
            _ => true
        };

    private sealed record WaitStats(int Attempts, double LastReadMs, double QueueWaitMs, double ReadTimeoutMs, int EdgeBaselineResets, string TimeoutStage);

    private static NodeExecutorResult Matched(DeviceTagSample sample, string deviceId, string op, string compare,
        string triggerMode, string qualityMode, string qualityLossPolicy, bool edgeArmed,
        int qualityRejectedCount, string? lastRejectedQuality, double waitMs, WaitStats stats)
    {
        var result = DeviceReadTagNode.Result(sample, deviceId);
        var diag = WaitDiagnostics(result, op, compare, triggerMode, qualityMode, qualityLossPolicy,
            waitMs, true, edgeArmed, qualityRejectedCount, lastRejectedQuality, stats);
        var outputs = new Dictionary<string, VisionValue>(result.Outputs)
        {
            ["matched"] = VisionValue.Boolean(true),
            ["armed"] = VisionValue.Boolean(edgeArmed),
            ["qualityRejectedCount"] = VisionValue.Integer(qualityRejectedCount),
            ["qualityLossPolicy"] = VisionValue.String(qualityLossPolicy),
            ["edgeBaselineResets"] = VisionValue.Integer(stats.EdgeBaselineResets),
            ["attempts"] = VisionValue.Integer(stats.Attempts),
            ["lastReadMs"] = VisionValue.Double(stats.LastReadMs),
            ["queueWaitMs"] = VisionValue.Double(stats.QueueWaitMs),
            ["timeoutStage"] = VisionValue.String(stats.TimeoutStage),
            ["waitMs"] = VisionValue.Double(waitMs),
            ["diagnostics"] = VisionValue.String(diag)
        };
        var summary = new Dictionary<string, object?>(result.Summary)
        {
            ["operator"] = op,
            ["compareValue"] = compare,
            ["triggerMode"] = triggerMode,
            ["qualityMode"] = qualityMode,
            ["qualityLossPolicy"] = qualityLossPolicy,
            ["armed"] = edgeArmed,
            ["qualityRejectedCount"] = qualityRejectedCount,
            ["lastRejectedQuality"] = lastRejectedQuality,
            ["edgeBaselineResets"] = stats.EdgeBaselineResets,
            ["attempts"] = stats.Attempts,
            ["lastReadMs"] = Math.Round(stats.LastReadMs, 3),
            ["queueWaitMs"] = Math.Round(stats.QueueWaitMs, 3),
            ["readTimeoutMs"] = stats.ReadTimeoutMs,
            ["timeoutStage"] = stats.TimeoutStage,
            ["waitMs"] = Math.Round(waitMs, 2),
            ["matched"] = true,
            ["diagnostics"] = diag
        };
        return new NodeExecutorResult(outputs, summary);
    }

    private static NodeExecutorResult TimedOut(string deviceId, string tagId, DeviceTagSample? last, string op,
        string compare, string triggerMode, string qualityMode, string qualityLossPolicy, bool edgeArmed,
        int qualityRejectedCount, string? lastRejectedQuality, double waitMs, WaitStats stats)
    {
        var result = last is null
            ? DeviceReadTagNode.Result(new DeviceTagSample(deviceId, tagId, DeviceTagDataType.String, null, DeviceTagQuality.Disconnected, DateTimeOffset.UtcNow, "Timeout"), deviceId)
            : DeviceReadTagNode.Result(last, deviceId);
        var conditionHeld = last is not null && QualityAccepted(last.Quality, qualityMode) && Matches(last, op, compare);
        var diag = WaitDiagnostics(result, op, compare, triggerMode, qualityMode, qualityLossPolicy,
            waitMs, false, edgeArmed, qualityRejectedCount, lastRejectedQuality, stats, last is null ? "Timeout" : null, conditionHeld);
        var outputs = new Dictionary<string, VisionValue>(result.Outputs)
        {
            ["matched"] = VisionValue.Boolean(false),
            ["timedOut"] = VisionValue.Boolean(true),
            ["conditionHeld"] = VisionValue.Boolean(conditionHeld),
            ["resultValid"] = VisionValue.Boolean(false),
            ["armed"] = VisionValue.Boolean(edgeArmed),
            ["qualityRejectedCount"] = VisionValue.Integer(qualityRejectedCount),
            ["qualityLossPolicy"] = VisionValue.String(qualityLossPolicy),
            ["edgeBaselineResets"] = VisionValue.Integer(stats.EdgeBaselineResets),
            ["attempts"] = VisionValue.Integer(stats.Attempts),
            ["lastReadMs"] = VisionValue.Double(stats.LastReadMs),
            ["queueWaitMs"] = VisionValue.Double(stats.QueueWaitMs),
            ["timeoutStage"] = VisionValue.String(stats.TimeoutStage),
            ["waitMs"] = VisionValue.Double(waitMs),
            ["diagnostics"] = VisionValue.String(diag)
        };
        if (last is null) outputs["quality"] = VisionValue.String("Timeout");
        var summary = new Dictionary<string, object?>(result.Summary)
        {
            ["operator"] = op,
            ["compareValue"] = compare,
            ["triggerMode"] = triggerMode,
            ["qualityMode"] = qualityMode,
            ["qualityLossPolicy"] = qualityLossPolicy,
            ["onTimeout"] = "Continue",
            ["armed"] = edgeArmed,
            ["qualityRejectedCount"] = qualityRejectedCount,
            ["lastRejectedQuality"] = lastRejectedQuality,
            ["edgeBaselineResets"] = stats.EdgeBaselineResets,
            ["attempts"] = stats.Attempts,
            ["lastReadMs"] = Math.Round(stats.LastReadMs, 3),
            ["queueWaitMs"] = Math.Round(stats.QueueWaitMs, 3),
            ["readTimeoutMs"] = stats.ReadTimeoutMs,
            ["timeoutStage"] = stats.TimeoutStage,
            ["waitMs"] = Math.Round(waitMs, 2),
            ["matched"] = false,
            ["timedOut"] = true,
            ["conditionHeld"] = conditionHeld,
            ["resultValid"] = false,
            ["diagnostics"] = diag
        };
        if (last is null) summary["quality"] = "Timeout";
        return new NodeExecutorResult(outputs, summary);
    }

    private static string WaitDiagnostics(NodeExecutorResult result, string op, string compare, string triggerMode,
        string qualityMode, string qualityLossPolicy, double waitMs, bool matched, bool edgeArmed,
        int qualityRejectedCount, string? lastRejectedQuality, WaitStats stats, string? quality = null, bool? conditionHeld = null)
        => CoordinateValidation.Diagnostics("device.waitTag",
            ("deviceId", result.Summary["deviceId"]), ("tagId", result.Summary["tagId"]),
            ("dataType", result.Summary["dataType"]), ("quality", quality ?? result.Summary["quality"]),
            ("operator", op), ("compareValue", compare), ("triggerMode", triggerMode), ("qualityMode", qualityMode),
            ("qualityLossPolicy", qualityLossPolicy), ("armed", edgeArmed),
            ("qualityRejectedCount", qualityRejectedCount), ("lastRejectedQuality", lastRejectedQuality),
            ("edgeBaselineResets", stats.EdgeBaselineResets), ("attempts", stats.Attempts),
            ("lastReadMs", stats.LastReadMs), ("queueWaitMs", stats.QueueWaitMs), ("readTimeoutMs", stats.ReadTimeoutMs),
            ("timeoutStage", stats.TimeoutStage),
            ("waitMs", waitMs), ("matched", matched), ("conditionHeld", conditionHeld), ("resultValid", matched),
            ("boolValueValid", result.Summary["boolValueValid"]), ("numberValueValid", result.Summary["numberValueValid"]));

    private static bool Matches(DeviceTagSample sample, string op, string compare)
    {
        if (op.Equals("True", StringComparison.OrdinalIgnoreCase)) return sample.AsBoolean();
        if (op.Equals("False", StringComparison.OrdinalIgnoreCase)) return !sample.AsBoolean();
        if (sample.DataType == DeviceTagDataType.String)
        {
            var actual = sample.AsText();
            return op switch
            {
                "==" => string.Equals(actual, compare, StringComparison.OrdinalIgnoreCase),
                "!=" => !string.Equals(actual, compare, StringComparison.OrdinalIgnoreCase),
                _ => throw new InvalidOperationException($"device.waitTag operator '{op}' cannot compare a string tag; use == or !=.")
            };
        }

        if (sample.DataType == DeviceTagDataType.Integer)
        {
            if (!decimal.TryParse(compare, NumberStyles.Float, CultureInfo.InvariantCulture, out var expectedInteger))
                throw new InvalidOperationException($"device.waitTag compareValue '{compare}' is not a valid decimal for an integer tag.");
            var comparison = ((decimal)sample.AsInteger()).CompareTo(expectedInteger);
            return op switch
            {
                "==" => comparison == 0,
                "!=" => comparison != 0,
                ">" => comparison > 0,
                ">=" => comparison >= 0,
                "<" => comparison < 0,
                "<=" => comparison <= 0,
                _ => false
            };
        }

        var number = sample.AsDouble();
        if (!double.TryParse(compare, NumberStyles.Float, CultureInfo.InvariantCulture, out var expected) || !double.IsFinite(expected))
            throw new InvalidOperationException($"device.waitTag compareValue '{compare}' is not a finite number for operator '{op}'.");
        return op switch
        {
            "==" => Math.Abs(number - expected) < 1e-9,
            "!=" => Math.Abs(number - expected) >= 1e-9,
            ">" => number > expected,
            ">=" => number >= expected,
            "<" => number < expected,
            "<=" => number <= expected,
            _ => false
        };
    }
}

public sealed class DeviceWriteVisionResultNode(DeviceManager devices, IDeviceResultSequenceStore? sequences = null) : IVisionNodeExecutor
{
    public string Type => "device.writeVisionResult";

    public async ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        cancellationToken.ThrowIfCancellationRequested();
        if (context is null) throw new ArgumentNullException(nameof(context));

        var deviceId = DeviceNodeValidation.RequireId(node.GetString("deviceId", "virtual-modbus-1"), "device.writeVisionResult deviceId");
        var pass = context.Require<bool>("pass");
        var missingPolicy = node.GetString("missingCoordinatePolicy", "skip").Trim().ToLowerInvariant();
        if (missingPolicy is not ("skip" or "fail" or "zero")) throw new InvalidOperationException("缺失坐标策略必须为 skip、fail 或 zero。");
        var autoConnect = node.GetBool("autoConnect", true);

        var readyTag = DeviceNodeValidation.RequireId(node.GetString("resultReadyTag", "resultReady"), "resultReadyTag");
        var okTag = DeviceNodeValidation.RequireId(node.GetString("resultOkTag", "resultOk"), "resultOkTag");
        var ackTag = node.GetString("resultAckTag", string.Empty).Trim();
        if (ackTag.Length > 0) ackTag = DeviceNodeValidation.RequireId(ackTag, "resultAckTag");
        if (ackTag.Length > 0 && string.Equals(ackTag, readyTag, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("device.writeVisionResult resultAckTag and resultReadyTag must be different tags.");
        var waitForPreviousResult = node.GetBool("waitForPreviousResult", true);
        var previousResultTimeoutMs = ProtocolFraming.RequireRange(node.GetInt("previousResultTimeoutMs", 1000), 0, 60000, "previousResultTimeoutMs");
        var resultSequenceTag = node.GetString("resultSequenceTag", string.Empty).Trim();
        long? resultSequence = null;
        var sequenceSource = "none";
        var sequencePersisted = false;
        if (resultSequenceTag.Length > 0)
        {
            resultSequenceTag = DeviceNodeValidation.RequireId(resultSequenceTag, "resultSequenceTag");
            long? requestedSequence = null;
            if (context.TryGetValue("sequence", out var sequenceInput))
            {
                requestedSequence = sequenceInput.Require<long>("sequence");
                if (requestedSequence < 0) throw new InvalidOperationException("device.writeVisionResult sequence must be non-negative.");
            }
            var idempotencyKey = ResolveSequenceIdempotencyKey(node, context);
            if (sequences is not null)
            {
                // Host-owned sequence: survives restarts and reuses the same value for a stable result id.
                var allocation = await sequences
                    .AllocateAsync($"{deviceId}|{resultSequenceTag}", idempotencyKey, requestedSequence, cancellationToken)
                    .ConfigureAwait(false);
                resultSequence = allocation.Sequence;
                sequenceSource = allocation.Reused ? "idempotent-reuse" : requestedSequence is null ? "persistent" : "input";
                sequencePersisted = true;
            }
            else
            {
                // Direct engine construction (tests/plugins) has no persistence: keep the explicit input contract.
                if (requestedSequence is null)
                    throw new InvalidOperationException(
                        "device.writeVisionResult.resultSequenceUnavailable: resultSequenceTag is configured but this host has no persistent sequence store and no sequence input. " +
                        "Register IDeviceResultSequenceStore or connect a sequence input.");
                resultSequence = requestedSequence;
                sequenceSource = "input";
            }
        }
        var writes = new List<(string, object?)> { (readyTag, false) };
        if (resultSequenceTag.Length > 0) writes.Add((resultSequenceTag, 0L)); // invalidate the previous result before payload
        writes.Add((okTag, pass));
        var validityWrites = new List<(string, object?)>();
        var writtenCoordinates = new Dictionary<string, double>(StringComparer.Ordinal);
        var coordinateValidity = new Dictionary<string, bool>(StringComparer.Ordinal);
        var skipped = new List<string>();
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { readyTag };
        if (!tags.Add(okTag)) throw new InvalidOperationException("Ready 和 OK 标签不能相同。");
        if (resultSequenceTag.Length > 0 && !tags.Add(resultSequenceTag))
            throw new InvalidOperationException($"PLC 结果标签重复：{resultSequenceTag}。请为各字段配置独立标签。");
        foreach (var field in new[] { "x", "y", "r" })
        {
            var tag = node.GetString(field + "Tag", "result" + field.ToUpperInvariant()).Trim();
            var validTag = node.GetString(field + "ValidTag", "").Trim();
            var connected = context.TryGetValue(field, out _);
            if (validTag.Length != 0)
            {
                validTag = DeviceNodeValidation.RequireId(validTag, field + "ValidTag");
                if (!tags.Add(validTag)) throw new InvalidOperationException($"PLC 结果标签重复：{validTag}。请为各字段配置独立标签。");
                // A skipped, disabled or substituted coordinate is invalid for this result.
                var valid = tag.Length != 0 && connected;
                coordinateValidity.Add(field, valid);
                validityWrites.Add((validTag, valid));
            }
            if (tag.Length == 0) { skipped.Add(field + ":disabled"); continue; }
            tag = DeviceNodeValidation.RequireId(tag, field + "Tag");
            if (!tags.Add(tag)) throw new InvalidOperationException($"PLC 结果标签重复：{tag}。请为各字段配置独立标签。");
            if (!connected && missingPolicy == "fail") throw new InvalidOperationException($"{field} 标签已启用但坐标未接入；请连接坐标、清空标签或调整缺失坐标策略。");
            // skip/zero substitutes cannot be distinguished from a genuine coordinate without a validity channel.
            if ((!connected && missingPolicy is "skip" or "zero") && validTag.Length == 0)
                throw new InvalidOperationException($"{field} 标签已启用且 missingCoordinatePolicy={missingPolicy}，必须配置 {field}ValidTag 才能区分真实坐标与缺失替代值。");
            if (!connected && missingPolicy == "skip") { skipped.Add(field + ":missing"); continue; }
            var coordinate = connected ? context.RequireNumber(field) : 0d;
            if (!double.IsFinite(coordinate)) throw new InvalidOperationException($"PLC 坐标 {field} 必须是有限数值。");
            writes.Add((tag, coordinate)); writtenCoordinates[field] = coordinate;
        }
        writes.AddRange(validityWrites);
        if (resultSequenceTag.Length > 0) writes.Add((resultSequenceTag, resultSequence!.Value));
        writes.Add((readyTag, true));

        // 上一帧结果未被 PLC 消费就覆盖 payload，会把未读取的测量值冲掉；发布前必须等 Ready/ACK 落下。
        var previousReadyObserved = false;
        var previousAckObserved = false;
        var previousWaitMs = 0d;
        if (waitForPreviousResult)
        {
            var waitStarted = Stopwatch.GetTimestamp();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var readySample = await devices.ReadTagAsync(deviceId, readyTag, fresh: true, autoConnect, cancellationToken).ConfigureAwait(false);
                if (readySample.Quality is DeviceTagQuality.Bad or DeviceTagQuality.Disconnected or DeviceTagQuality.Uncertain)
                    throw new InvalidOperationException(
                        $"device.writeVisionResult.previousResultUnknown: cannot read previous '{readyTag}' state (quality={readySample.Quality}); refusing to overwrite an unconsumed result.");
                // 从未写入过的标签返回 null：视为未就绪/未确认，而不是把 null 当异常中断首件生产。
                previousReadyObserved = readySample.Value is not null && readySample.AsBoolean();
                if (ackTag.Length > 0)
                {
                    var ackSample = await devices.ReadTagAsync(deviceId, ackTag, fresh: true, autoConnect, cancellationToken).ConfigureAwait(false);
                    if (ackSample.Quality is DeviceTagQuality.Bad or DeviceTagQuality.Disconnected or DeviceTagQuality.Uncertain)
                        throw new InvalidOperationException(
                            $"device.writeVisionResult.previousResultUnknown: cannot read previous '{ackTag}' state (quality={ackSample.Quality}); refusing to overwrite an unconsumed result.");
                    previousAckObserved = ackSample.Value is not null && ackSample.AsBoolean();
                }
                if (!previousReadyObserved && (!ackTag.Equals(string.Empty) ? !previousAckObserved : true)) break;
                previousWaitMs = Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds;
                if (previousWaitMs >= previousResultTimeoutMs)
                    throw new InvalidOperationException(
                        $"device.writeVisionResult.previousResultNotConsumed: Ready={previousReadyObserved}, Ack={(ackTag.Length > 0 ? previousAckObserved.ToString() : "not-configured")} after {previousWaitMs:0} ms; the PLC has not consumed the previous result, so the payload was not written.");
                await Task.Delay(25, cancellationToken).ConfigureAwait(false);
            }
        }

        // One mutually exclusive device command: lower Ready, write payload, raise Ready last.
        var confirmedWrites = 0;
        int? activeWrite = null;
        try
        {
            await devices.WriteSequenceAsync(
                deviceId,
                writes,
                autoConnect,
                cancellationToken,
                (index, confirmed) =>
                {
                    activeWrite = confirmed ? null : index;
                    if (confirmed) confirmedWrites = index + 1;
                });
        }
        catch (Exception ex)
        {
            var next = activeWrite ?? confirmedWrites;
            var stage = next switch
            {
                0 when activeWrite is null => "preflight",
                0 => "ready-clear",
                _ when next == writes.Count - 1 => "ready-publish",
                _ => "payload"
            };
            var lastConfirmed = confirmedWrites == 0 ? "none" : writes[confirmedWrites - 1].Item1;
            var uncertain = activeWrite is { } index ? writes[index].Item1 : "none";
            var compensation = stage == "preflight"
                ? new CompensationResult("not required; validation failed before any write", true, "not-required")
                : await CompensateAsync(devices, deviceId, readyTag, validityWrites, CancellationToken.None);
            var message = $"device.writeVisionResult failed for '{deviceId}' at {stage}; " +
                $"confirmed writes: {confirmedWrites}/{writes.Count}, last confirmed tag: {lastConfirmed}, " +
                $"write with unknown outcome: {uncertain}. Compensation: {compensation.Description}; " +
                $"readbackConfirmed={compensation.ReadbackConfirmed}, readback={compensation.Readback}. The sequence was NOT retried. {ex.Message}";
            // The Ready=1 write is the one that makes the frame visible to the PLC. When its outcome
            // is unknown, downstream/audit must see an explicit unconfirmed state, not a generic error.
            var writeOutcome = stage == "preflight" ? "notSent"
                : uncertain == readyTag ? "readyPublishUnknown" : "payloadWriteUnknown";
            if (ex is OperationCanceledException canceled)
            {
                var canceledFailure = new OperationCanceledException(message, canceled, canceled.CancellationToken);
                canceledFailure.Data["writeOutcome"] = writeOutcome;
                canceledFailure.Data["compensationConfirmed"] = compensation.ReadbackConfirmed;
                canceledFailure.Data["compensationReadback"] = compensation.Readback;
                throw canceledFailure;
            }
            var failure = new InvalidOperationException(message, ex);
            failure.Data["writeOutcome"] = writeOutcome;
            failure.Data["compensationConfirmed"] = compensation.ReadbackConfirmed;
            failure.Data["compensationReadback"] = compensation.Readback;
            throw failure;
        }

        var diag = CoordinateValidation.Diagnostics(Type,
            ("deviceId", deviceId), ("pass", pass), ("coordinatesWritten", writtenCoordinates), ("coordinateValidity", coordinateValidity),
            ("skippedCoordinates", skipped), ("missingCoordinatePolicy", missingPolicy),
            ("resultSequenceTag", resultSequenceTag.Length == 0 ? null : resultSequenceTag), ("resultSequence", resultSequence),
            ("resultSequenceSource", sequenceSource), ("sequencePersisted", sequencePersisted),
            ("autoConnect", autoConnect), ("readyTag", readyTag), ("okTag", okTag), ("tagsWritten", writes.Count),
            ("waitForPreviousResult", waitForPreviousResult), ("resultAckTag", ackTag.Length == 0 ? null : ackTag),
            ("previousReadyObserved", previousReadyObserved), ("previousAckObserved", ackTag.Length == 0 ? null : previousAckObserved),
            ("previousWaitMs", previousWaitMs), ("writeOutcome", "published"), ("writeConfirmed", true));
        var outputs = new Dictionary<string, VisionValue>
            {
                ["written"] = VisionValue.Boolean(true),
                ["writeOutcome"] = VisionValue.String("published"),
                ["writeConfirmed"] = VisionValue.Boolean(true),
                ["pass"] = VisionValue.Boolean(pass),
                ["xWritten"] = VisionValue.Boolean(writtenCoordinates.ContainsKey("x")),
                ["yWritten"] = VisionValue.Boolean(writtenCoordinates.ContainsKey("y")),
                ["rWritten"] = VisionValue.Boolean(writtenCoordinates.ContainsKey("r")),
                ["tagsWritten"] = VisionValue.Integer(writes.Count),
                ["resultSequence"] = VisionValue.Integer(resultSequence ?? 0),
                ["resultSequenceSource"] = VisionValue.String(sequenceSource),
                ["sequencePersisted"] = VisionValue.Boolean(sequencePersisted),
                ["previousReadyObserved"] = VisionValue.Boolean(previousReadyObserved),
                ["previousAckObserved"] = ackTag.Length == 0 ? new VisionValue(VisionDataType.Boolean, null) : VisionValue.Boolean(previousAckObserved),
                ["previousWaitMs"] = VisionValue.Double(previousWaitMs),
                ["diagnostics"] = VisionValue.String(diag)
            };
        if (resultSequenceTag.Length > 0) outputs["resultSequenceTag"] = VisionValue.String(resultSequenceTag);
        foreach (var (field, coordinate) in writtenCoordinates) outputs[field] = VisionValue.Double(coordinate);
        return new NodeExecutorResult(outputs,
            new Dictionary<string, object?>
            {
                ["deviceId"] = deviceId,
                ["resultReadyTag"] = readyTag,
                ["pass"] = pass,
                ["coordinatesWritten"] = writtenCoordinates,
                ["coordinateValidity"] = coordinateValidity,
                ["skippedCoordinates"] = skipped,
                ["resultSequenceTag"] = resultSequenceTag.Length == 0 ? null : resultSequenceTag,
                ["resultSequence"] = resultSequence,
                ["resultSequenceSource"] = sequenceSource,
                ["sequencePersisted"] = sequencePersisted,
                ["tagsWritten"] = writes.Count,
                ["writeOutcome"] = "published",
                ["writeConfirmed"] = true,
                ["writeOrder"] = $"{readyTag}=0 -> payload and configured validity flags -> {readyTag}=1",
                ["waitForPreviousResult"] = waitForPreviousResult, ["previousWaitMs"] = previousWaitMs,
                ["diagnostics"] = diag
            });
    }

    private static string? ResolveSequenceIdempotencyKey(NodeDefinition node, NodeExecutionContext context)
    {
        var key = context.TryGetValue("resultId", out var resultIdInput)
            ? resultIdInput.Require<string>("resultId").Trim()
            : node.GetString("sequenceKey", string.Empty).Trim();
        if (key.Length == 0) return null;
        if (key.Length > 256)
            throw new InvalidOperationException("device.writeVisionResult resultId/sequenceKey must be at most 256 characters.");
        return key;
    }

    private sealed record CompensationResult(string Description, bool ReadbackConfirmed, string Readback);

    private static async Task<CompensationResult> CompensateAsync(
        DeviceManager devices,
        string deviceId,
        string readyTag,
        IReadOnlyList<(string TagId, object? Value)> validityWrites,
        CancellationToken cancellationToken)
    {
        // Best effort only: never rerun the payload sequence. Independent token and bounded budget
        // keep a dead PLC from hanging failure handling; an unconfirmed compensation is reported.
        using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cleanup.CancelAfter(TimeSpan.FromSeconds(3));
        var confirmed = new List<string>();
        var failures = new List<string>();
        var writes = new[] { (readyTag, (object?)false) }
            .Concat(validityWrites.Select(write => (write.TagId, (object?)false)))
            .ToArray();
        foreach (var (tagId, value) in writes)
        {
            try
            {
                await devices.WriteTagAsync(deviceId, tagId, value, autoConnect: false, cancellationToken: cleanup.Token);
                confirmed.Add(tagId);
            }
            catch (OperationCanceledException) when (cleanup.IsCancellationRequested)
            {
                failures.Add($"{tagId}=unconfirmed(cleanup-timeout)");
                break;
            }
            catch (Exception ex)
            {
                failures.Add($"{tagId}=unconfirmed({ex.Message})");
            }
        }
        var description = confirmed.Count == 0 ? $"none confirmed; {string.Join("; ", failures)}" :
            $"confirmed [{string.Join(", ", confirmed)}]; failures [{string.Join("; ", failures)}]";
        if (failures.Count > 0)
            return new CompensationResult(description, false, "skipped because compensation writes failed");

        // Read back the compensated tags: a successful write API call does not prove the PLC
        // actually cleared Ready(e.g. when the Ready=1 write outcome was unknown).
        var readback = new List<string>();
        var readbackConfirmed = true;
        try
        {
            var ready = await devices.ReadTagAsync(deviceId, readyTag, fresh: true, autoConnect: false, cancellationToken: cleanup.Token);
            var readyCleared = ready.Value is not null && !ready.AsBoolean();
            if (!readyCleared) readbackConfirmed = false;
            readback.Add($"{readyTag}={(ready.Value is null ? "null" : ready.AsBoolean().ToString())}(quality={ready.Quality})");
            foreach (var (tagId, _) in validityWrites)
            {
                var sample = await devices.ReadTagAsync(deviceId, tagId, fresh: true, autoConnect: false, cancellationToken: cleanup.Token);
                var cleared = sample.Value is not null && !sample.AsBoolean();
                if (!cleared) readbackConfirmed = false;
                readback.Add($"{tagId}={(sample.Value is null ? "null" : sample.AsBoolean().ToString())}(quality={sample.Quality})");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            readbackConfirmed = false;
            readback.Add($"readback-failed({ex.Message})");
        }
        return new CompensationResult(description, readbackConfirmed, string.Join(", ", readback));
    }
}

