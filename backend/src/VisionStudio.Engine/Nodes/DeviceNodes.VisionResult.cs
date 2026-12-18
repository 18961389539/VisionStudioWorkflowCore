using System.Diagnostics;
using System.Globalization;
using VisionStudio.Engine.Device;

namespace VisionStudio.Engine.Nodes;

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
        var timeoutMs = ProtocolFraming.RequireRange(node.GetInt("timeoutMs", 5000), 50, 120_000, "device.writeVisionResult timeoutMs");
        var retryPolicy = NodeCompletionGuards.RetryPolicy(node);
        var requestedAttempts = NodeCompletionGuards.RetryAttempts(retryPolicy);
        var allowWriteRetry = node.GetBool("allowWriteRetry", false);
        var preWriteAttempts = allowWriteRetry ? requestedAttempts : 1;
        var retrySuppressed = requestedAttempts > 1 && !allowWriteRetry;
        var retrySuppressedReason = retrySuppressed ? "write-retry-disabled" : null;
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
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeoutMs);
        var previousReadyObserved = false;
        var previousAckObserved = false;
        var previousWaitMs = 0d;
        var preWriteAttemptCount = 1;
        if (autoConnect && devices.Get(deviceId).ConnectionState != DeviceConnectionState.Connected)
        {
            for (var attempt = 1; ; attempt++)
            {
                preWriteAttemptCount = attempt;
                try
                {
                    await devices.ConnectAsync(deviceId, timeoutCts.Token).ConfigureAwait(false);
                    break;
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
                {
                    throw new TimeoutException($"device.writeVisionResult timed out after {timeoutMs} ms before writing to '{deviceId}'.", ex);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && attempt < preWriteAttempts)
                {
                    await Task.Delay(100 * attempt, timeoutCts.Token).ConfigureAwait(false);
                }
            }
        }

        if (waitForPreviousResult)
        {
            var waitStarted = Stopwatch.GetTimestamp();
            while (true)
            {
                timeoutCts.Token.ThrowIfCancellationRequested();
                DeviceTagSample readySample;
                try
                {
                    readySample = await devices.ReadTagAsync(deviceId, readyTag, fresh: true, autoConnect, timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
                {
                    throw new TimeoutException($"device.writeVisionResult timed out after {timeoutMs} ms while checking '{readyTag}' on '{deviceId}'.", ex);
                }
                if (readySample.Quality is DeviceTagQuality.Bad or DeviceTagQuality.Disconnected or DeviceTagQuality.Uncertain)
                    throw new InvalidOperationException(
                        $"device.writeVisionResult.previousResultUnknown: cannot read previous '{readyTag}' state (quality={readySample.Quality}); refusing to overwrite an unconsumed result.");
                // 从未写入过的标签返回 null：视为未就绪/未确认，而不是把 null 当异常中断首件生产。
                previousReadyObserved = readySample.Value is not null && readySample.AsBoolean();
                if (ackTag.Length > 0)
                {
                    DeviceTagSample ackSample;
                    try
                    {
                        ackSample = await devices.ReadTagAsync(deviceId, ackTag, fresh: true, autoConnect, timeoutCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
                    {
                        throw new TimeoutException($"device.writeVisionResult timed out after {timeoutMs} ms while checking '{ackTag}' on '{deviceId}'.", ex);
                    }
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
                try { await Task.Delay(25, timeoutCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
                {
                    throw new TimeoutException($"device.writeVisionResult timed out after {timeoutMs} ms while waiting for '{readyTag}' to clear on '{deviceId}'.", ex);
                }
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
                timeoutCts.Token,
                (index, confirmed) =>
                {
                    activeWrite = confirmed ? null : index;
                    if (confirmed) confirmedWrites = index + 1;
                });
        }
        catch (Exception ex)
        {
            var timedOut = ex is OperationCanceledException && !cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested;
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
            var reasonText = timedOut ? $"timed out after {timeoutMs} ms" : ex.Message;
            var message = $"device.writeVisionResult failed for '{deviceId}' at {stage}; " +
                $"confirmed writes: {confirmedWrites}/{writes.Count}, last confirmed tag: {lastConfirmed}, " +
                $"write with unknown outcome: {uncertain}. Compensation: {compensation.Description}; " +
                $"readbackConfirmed={compensation.ReadbackConfirmed}, readback={compensation.Readback}. The sequence was NOT retried. {reasonText}";
            // The Ready=1 write is the one that makes the frame visible to the PLC. When its outcome
            // is unknown, downstream/audit must see an explicit unconfirmed state, not a generic error.
            var writeOutcome = stage == "preflight" ? "notSent"
                : uncertain == readyTag ? "readyPublishUnknown" : "payloadWriteUnknown";
            if (ex is OperationCanceledException canceled && !timedOut)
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
            ("previousWaitMs", previousWaitMs), ("timeoutMs", timeoutMs), ("retryPolicy", retryPolicy),
            ("allowWriteRetry", allowWriteRetry), ("retrySuppressed", retrySuppressed), ("retrySuppressedReason", retrySuppressedReason),
            ("attemptCount", preWriteAttemptCount), ("warningCount", retrySuppressed ? 1 : 0),
            ("writeOutcome", "published"), ("writeConfirmed", true));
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
