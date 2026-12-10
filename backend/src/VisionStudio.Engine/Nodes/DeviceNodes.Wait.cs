using System.Diagnostics;
using System.Globalization;
using VisionStudio.Engine.Device;

namespace VisionStudio.Engine.Nodes;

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
