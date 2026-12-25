using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using VisionStudio.Engine;
using VisionStudio.Engine.Diagnostics;
using VisionStudio.Engine.Runtime;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api;

internal sealed partial class ProductionStationRuntime
{
    private async Task LoopCoreAsync(PublishedJobSnapshot locked, ProductionTraceWriter writer, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            writer.ThrowIfFaulted();

            // 周期级 span（2026-12-01）：节点级 span 已经存在，但"这一件卡在哪一步"此前只能靠
            // 时间戳日志拼。触发等待、执行槽排队、工作流执行、追溯提交、守卫评估从此同属一条 trace。
            // 无监听者时 StartActivity 返回 null，开销只是几次静态判断，不改变任何控制流。
            using var cycleActivity = EngineTelemetry.ActivitySource.StartActivity("production.cycle");
            cycleActivity?.SetTag("production.station_id", _stationId);
            cycleActivity?.SetTag("production.job_id", locked.JobId);

            WorkflowRunResult result;
            ProductionRuntimeConfig config;
            lock (_stateSync) config = _config;

            ProductionTriggerEvent? triggerEvent = null;
            if (config.TriggerMode == ProductionTriggerMode.ExternalSignal)
            {
                triggerEvent = _triggerQueue?.TryBeginNext();
                if (triggerEvent is null)
                {
                    var triggered = await _triggerSignal.WaitAsync(config.TriggerTimeoutMs, ct);
                    if (!triggered) continue;
                    triggerEvent = _triggerQueue?.TryBeginNext();
                    if (_triggerQueue is not null && triggerEvent is null) continue;
                }
            }

            var cycleClock = Stopwatch.StartNew();
            using var cycleBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cycleBudget.CancelAfter(config.MaxCycleMs);

            // 周期开始即分配 RunId 并耐久写入起始记录：执行中/排队中进程被杀或断电时，重启后
            // 能列出"已接受未完成"的周期，而不是整条记录缺失（内存队列只承载大图编码，关键
            // 元数据与恢复标记不再仅驻留内存）。起始记录不可写时不盲跑设备，本周期按失败处理。
            var runId = RunTraceRecorder.NewRunId();
            cycleActivity?.SetTag("production.run_id", runId);
            var traceContext = new RunTraceContext(_traceSource, locked.JobId, locked.Version, locked.WorkflowHash,
                DependencyManifestHash: locked.DependencyManifest.ManifestHash,
                StationId: _stationId);
            bool sideEffectsAtStart;
            string? batchId;
            lock (_stateSync)
            {
                sideEffectsAtStart = _hasDeviceSideEffects;
                batchId = _batchId ?? _sessionId;
            }
            var cameraId = locked.DependencyManifest.Cameras.FirstOrDefault()?.Id;
            var productId = locked.JobId;
            var recipeCode = $"{locked.JobId}:v{locked.Version}";
            _frameDropTelemetry?.RecordLifecycle(
                FrameLifecycleEventKind.Received,
                batchId: batchId,
                stationId: _stationId,
                cameraId: cameraId,
                productId: productId,
                recipeCode: recipeCode,
                frameId: triggerEvent?.EventId,
                runId: runId);

            string? startRecordError = null;
            try
            {
                using var beginTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                // R03：动作类周期的起始登记是关键恢复锚点——强持久提交（断电后"已接受未完成"依然可见）。
                // 纯计算周期没有需要在断电后闭合的设备动作意图，用 WAL+NORMAL 写入即可：记录仍然落库，
                // 只是不再为每个周期付一次 fsync。
                await _traces.BeginAsync(runId, DateTimeOffset.UtcNow, locked.Workflow, traceContext, beginTimeout.Token, strongDurability: sideEffectsAtStart);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                startRecordError = $"Production cycle start record could not be persisted: {ex.Message}";
            }

            var cycleAdmitted = true;
            if (startRecordError is not null)
            {
                cycleAdmitted = false;
                result = new WorkflowRunResult(runId, false, 0, false, 0, 0, [], [], null, startRecordError, "Error")
                {
                    ErrorCode = VisionRunErrorCodes.RuntimeError
                };
            }
            else
            {
                var executionSlotAcquired = false;
                try
                {
                    if (_executionSlotGate is not null)
                    {
                        await _executionSlotGate.WaitAsync(cycleBudget.Token);
                        executionSlotAcquired = true;
                    }

                    var realtime = config.Realtime ?? _hostRealtime;
                    if (!TryAdmitCycle(realtime, runId, cycleClock, out var refused))
                    {
                        cycleAdmitted = false;
                        result = refused!;
                    }
                    else
                    {
                    // Q01：副作用流程在**执行任何设备动作之前**耐久登记意图（RunId + 锁定清单 + 指纹）。
                    // 先获得执行槽，避免排队超时产生一个从未派发到硬件的未决动作标记。
                    // 磁盘和内存预算也在登记之前拒绝，避免一次没派发的周期留下未决动作。
                    var intentRecorded = !sideEffectsAtStart || RecordDeviceActionIntent(locked.DependencyManifest, runId);
                    if (!intentRecorded)
                    {
                        cycleAdmitted = false;
                        // 安全状态无法持久化 ⇒ 绝不执行设备动作（宁可不跑，不可无记录地跑）。
                        result = new WorkflowRunResult(runId, false, 0, false, 0, 0, [], [], null,
                            "Refused to execute device side effects: the device-action intent could not be persisted. " +
                            "Resolve the storage problem before resuming production.", "Error")
                        {
                            ErrorCode = VisionRunErrorCodes.RuntimeError
                        };
                    }
                    else
                    {
                        var remainingMs = config.MaxCycleMs - (int)Math.Ceiling(cycleClock.Elapsed.TotalMilliseconds);
                        if (remainingMs <= 0)
                            throw new OperationCanceledException("Production cycle budget expired before workflow dispatch.", cycleBudget.Token);
                        if (realtime.RunTimeoutMs > 0)
                            remainingMs = Math.Min(remainingMs, realtime.RunTimeoutMs);

                        _frameDropTelemetry?.RecordLifecycle(
                            FrameLifecycleEventKind.Queued,
                            batchId: batchId,
                            stationId: _stationId,
                            cameraId: cameraId,
                            productId: productId,
                            recipeCode: recipeCode,
                            frameId: triggerEvent?.EventId,
                            runId: runId);
                        _frameDropTelemetry?.RecordLifecycle(
                            FrameLifecycleEventKind.Started,
                            batchId: batchId,
                            stationId: _stationId,
                            cameraId: cameraId,
                            productId: productId,
                            recipeCode: recipeCode,
                            frameId: triggerEvent?.EventId,
                            runId: runId);

                        // A02：生产循环的真实派发携带生产租约令牌——令牌被换代/撤销后，
                        // 旧周期的后续设备命令在派发边界被拒绝。
                        using var commandScope = DeviceCommandOwnership.Enter(_lease);
                        var captureShadowFrame = _shadowRunService?.IsSessionActive(_stationId) == true;
                        result = await _runner.RunAsync(
                            locked.Workflow,
                            new VisionRunOptions(DebugRunMode.Full, TimeoutMs: remainingMs, Artifacts: writer.ArtifactOptions)
                            {
                                CaptureShadowFrame = captureShadowFrame,
                                Trace = new ExecutionTraceContext(
                                    RecipeVersion: locked.Version.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                    FrameId: triggerEvent?.EventId,
                                    HostTimestamp: DateTimeOffset.UtcNow),
                                Realtime = realtime
                            },
                            runId: runId,
                            cancellationToken: cycleBudget.Token);
                    }
                    }
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    result = new WorkflowRunResult(runId, false, cycleClock.Elapsed.TotalMilliseconds, false, 0, 0, [], [], null,
                        $"Production cycle exceeded its {config.MaxCycleMs} ms end-to-end execution budget: {ex.Message}", "Error")
                    {
                        ErrorCode = VisionRunErrorCodes.Timeout
                    };
                }
                catch (Exception ex)
                {
                    result = new WorkflowRunResult(runId, false, cycleClock.Elapsed.TotalMilliseconds, false, 0, 0, [], [], null, ex.Message, "Error")
                    {
                        ErrorCode = ct.IsCancellationRequested ? VisionRunErrorCodes.Cancelled : VisionRunErrorCodes.RuntimeError
                    };
                }
                finally
                {
                    if (executionSlotAcquired) _executionSlotGate!.Release();
                }
            }

            // 保留真实周期墙钟耗时，包含安全登记、执行槽排队与执行，不使用执行器内部耗时冒充整周期。
            result = result with { TotalDurationMs = Math.Max(result.TotalDurationMs, cycleClock.Elapsed.TotalMilliseconds) };

            // Frame drops must NEVER be silently treated as a normal/OK result.
            if (string.Equals(result.ErrorCode, VisionRunErrorCodes.FrameDropped, StringComparison.OrdinalIgnoreCase) && result.Success)
            {
                result = result with
                {
                    Success = false,
                    Error = result.Error ?? "Frame was dropped due to backpressure or queue limit.",
                    QualityDisposition = "ERROR"
                };
            }

            RecordCycleTelemetry(
                cycleAdmitted,
                startRecordError,
                result,
                batchId,
                cameraId,
                productId,
                recipeCode,
                triggerEvent?.EventId);

            // Q01：安全判定与置位必须发生在追溯证据落地之前——追溯 writer 故障（队列满/磁盘问题）
            // 绝不能阻断"设备动作不确定"的标记；此前的顺序让 EnqueueAsync 先抛错时置位被整体跳过，
            // 设备动作从此无人核对。
            bool sideEffects;
            lock (_stateSync) sideEffects = _hasDeviceSideEffects;
            var needsManualReconciliation = result.Success && RequiresManualActionReconciliation(locked.Workflow, result);
            var clearIntentAfterTrace = sideEffects && result.Success && !needsManualReconciliation;
            if (needsManualReconciliation)
            {
                const string message = "The workflow reported an unconfirmed device action; administrator reconciliation is required before another cycle.";
                result = result with { Success = false, Error = message, ErrorCode = VisionRunErrorCodes.RuntimeError, QualityDisposition = "ERROR" };
            }
            if (sideEffects && !clearIntentAfterTrace)
            {
                SetDeviceActionUnknownState(locked.DependencyManifest,
                    needsManualReconciliation
                        ? "robot command was accepted without confirmed completion; actual motion state requires administrator reconciliation"
                        : ct.IsCancellationRequested
                            ? "cycle was cancelled while executing a side-effect workflow; device actions may have been partially applied"
                            : "side-effect workflow failed; device actions from the failed cycle are indeterminate",
                    result.RunId);
            }

            // 生产使用等待式写入：Task 完成只在 TraceabilityStore 的持久化步骤成功后返回。
            // 未确认动作、动作失败或 trace 写入失败时意图一直保留；只有同步动作成功且 trace 已提交，
            // 才删除意图记录。取消/进程终止也不会走到清除分支。
            // 耐久强度按副作用区分：动作类周期必须 FULL（意图闭合以"证据已耐久"为前提）；
            // 纯计算周期用 WAL+NORMAL，去掉每件两次 fsync 但仍等待提交，保持既有顺序与失败语义。
            var tracePersisted = false;
            try
            {
                // R05：提交等待必须有界（含图像编码/文件 I/O/数据库提交）。超限进入 Faulted 并保留意图，
                // 在途提交未收尾前禁止新周期——不允许"超时返回继续生产"。
                using var traceBudget = new CancellationTokenSource(TimeSpan.FromMilliseconds(Math.Max(1_000, _traceOptions.CommitBudgetMs)));
                using var traceWait = CancellationTokenSource.CreateLinkedTokenSource(ct, traceBudget.Token);
                await writer.EnqueueAndPersistAsync(result, locked.Workflow, traceContext, strongDurability: sideEffects, ct: traceWait.Token);
                tracePersisted = true;
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                // 提交预算耗尽：后台提交可能仍未收尾（writer 记入在途闸门，Drain 也会再有界等待一次）。
                _drainingTraceWriter = writer;
                if (triggerEvent is not null)
                    _triggerQueue!.MarkNeedsReview(triggerEvent.EventId, result.RunId,
                        "The cycle trace exceeded its persistence budget; automatic replay is disabled until an operator reviews the event.");
                var message = $"Trace evidence for run '{result.RunId}' was not committed within the {_traceOptions.CommitBudgetMs} ms budget; " +
                              "the loop stops in Faulted until the pending record drains. The device-action intent remains in force.";
                _logger.LogError(ex, "Production trace commit budget exhausted for run {RunId}.", result.RunId);
                lock (_stateSync)
                {
                    _state = ProductionRuntimeState.Faulted;
                    _lastError = message;
                }
                await _alarms.RaiseAsync("PROD-TRACE-TIMEOUT", AlarmSeverity.Critical, _alarmSource, message, result.RunId, CancellationToken.None);
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Production trace evidence for run {RunId} could not be durably committed; the device-action intent remains in force.", result.RunId);
                if (sideEffects && clearIntentAfterTrace)
                    result = result with { Success = false, Error = $"Trace evidence was not committed: {ex.Message}", ErrorCode = VisionRunErrorCodes.RuntimeError, QualityDisposition = "ERROR" };
            }
            cycleActivity?.SetTag("production.trace_persisted", tracePersisted);
            if (clearIntentAfterTrace && tracePersisted)
            {
                try { ClearDeviceActionUnknownState(); }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Run {RunId} trace was committed, but clearing its safety intent failed; the runtime remains gated.", result.RunId);
                    result = result with { Success = false, Error = $"Device-action safety state could not be cleared: {ex.Message}", ErrorCode = VisionRunErrorCodes.RuntimeError, QualityDisposition = "ERROR" };
                }
            }
            if (triggerEvent is not null)
            {
                if (!tracePersisted)
                    _triggerQueue!.MarkNeedsReview(triggerEvent.EventId, result.RunId,
                        "Cycle trace was not durably committed; automatic replay is disabled until an operator reviews the event.");
                else if (result.Success)
                    _triggerQueue!.Complete(triggerEvent.EventId, result.RunId);
                else if (sideEffects)
                    _triggerQueue!.MarkNeedsReview(triggerEvent.EventId, result.RunId,
                        result.Error ?? "A side-effect cycle failed; inspect actual hardware state before retrying.");
                else
                    _triggerQueue!.Fail(triggerEvent.EventId, result.RunId, result.Error ?? "The cycle failed.");
            }
            if (ct.IsCancellationRequested)
            {
                // F01：取消可能发生在设备动作执行中途——安全置位已在上方统一处理（与追溯队列无关），
                // 此处只需停止循环。
                break;
            }

            var qualityDisposition = VisionStudio.Abstractions.QualityDispositions.Resolve(
                result.Success,
                result.QualityDisposition,
                result.ErrorCode,
                string.Equals(result.DebugState, "Cancelled", StringComparison.OrdinalIgnoreCase));
            var disposition = VisionStudio.Abstractions.QualityDispositions.ToWireString(qualityDisposition);
            cycleActivity?.SetTag("production.disposition", disposition);
            cycleActivity?.SetTag("production.success", result.Success);
            cycleActivity?.SetTag("production.duration_ms", result.TotalDurationMs);
            long cycleSequence;
            string? sessionId;
            lock (_stateSync)
            {
                _currentRunId = result.RunId;
                _lastCycleAt = DateTimeOffset.UtcNow;
                _lastDurationMs = result.TotalDurationMs;
                _lastDisposition = disposition;
                _lastError = result.Error;
                _cycleCount++;
                cycleSequence = _cycleCount;
                sessionId = _sessionId;
            }
            // 统一周期身份：工位 + 会话 + 周期序号；采集编号与周期绑定，供快照与追溯对账。
            var cycleId = $"{_stationId}:{sessionId}:{cycleSequence}";
            var captureId = $"{cycleId}:capture";
            var productSn = ProductionResultFacts.ProductSn(result);
            var (cameraSerial, hardwareFrameId, captureTimestamp) = ProductionResultFacts.CameraProvenance(result);
            var traceLink = new VisionStudio.Engine.Device.ProductionCycleTraceLink(
                PlcTriggerId: triggerEvent?.EventId,
                CycleId: cycleId,
                CameraSerialNumber: cameraSerial,
                HardwareFrameId: hardwareFrameId,
                CaptureTimestamp: captureTimestamp ?? result.StartedAt,
                RunId: result.RunId,
                ResultId: $"{cycleId}:result",
                AckTimestamp: null,
                ProductSn: productSn);
            var defectResult = ProductionResultFacts.DefectResult(result, disposition, captureId);
            NotifyCycleCompleted(locked, result, disposition, sessionId, cycleId, captureId, productSn, traceLink, defectResult);
            if (defectResult is not null && (defectResult.ReviewRequired || defectResult.HardSample))
                await TryEnqueueDefectReviewAsync(defectResult, locked, result, ct);

            using (var capturedFrame = result.CapturedShadowFrame)
            {
                if (capturedFrame is not null && _shadowRunService?.IsSessionActive(_stationId) == true)
                {
                    _shadowRunService.TryEnqueueShadowFrame(new VisionStudio.Api.Shadow.ShadowPrimaryCycleInput(
                        StationId: _stationId,
                        CycleId: cycleId,
                        PrimaryRunId: result.RunId,
                        PrimaryDisposition: disposition,
                        PrimaryDurationMs: result.TotalDurationMs,
                        FrameReference: captureId,
                        HardwareFrameId: hardwareFrameId,
                        Width: capturedFrame.Width,
                        Height: capturedFrame.Height,
                        SharedFrame: capturedFrame,
                        PrimaryFrameHash: result.InputFrameHash ?? capturedFrame.ContentHash));
                }
            }

            if (result.Success)
            {
                ProductionStreakUpdate streakUpdate;
                long consecutiveNg = 0;
                string? stopReason = null;
                ProductionNgRecoveryRecord? recovery = null;
                var completedAt = DateTimeOffset.UtcNow;
                var isNg = qualityDisposition == VisionStudio.Abstractions.QualityDisposition.Ng;
                lock (_stateSync)
                {
                    _consecutiveFailures = 0;
                    _recoveryAttempts = 0; // 故障事件结束：恢复预算随成功运行重置
                    switch (qualityDisposition)
                    {
                        case VisionStudio.Abstractions.QualityDisposition.Ok:
                            _okCount++;
                            break;
                        case VisionStudio.Abstractions.QualityDisposition.Ng:
                            _ngCount++;
                            break;
                        case VisionStudio.Abstractions.QualityDisposition.Review:
                            _reviewCount++;
                            break;
                        case VisionStudio.Abstractions.QualityDisposition.Skipped:
                            _skippedCount++;
                            break;
                        case VisionStudio.Abstractions.QualityDisposition.Cancelled:
                            _cancelledCount++;
                            break;
                        case VisionStudio.Abstractions.QualityDisposition.Error:
                            _errorCount++;
                            break;
                        default:
                            _unknownCount++;
                            break;
                    }
                    streakUpdate = _streak.OnSuccess(disposition, result.RunId, completedAt,
                        isNg ? ProductionResultFacts.DefectTypes(result) : null, config);
                    consecutiveNg = _streak.ConsecutiveNg;
                    stopReason = _streak.ConsecutiveNgStopReason;
                    recovery = _streak.LastNgRecovery;
                    if (streakUpdate.NgStopRequested)
                    {
                        _state = ProductionRuntimeState.Faulted;
                        _lastError = stopReason;
                    }
                }
                await _alarms.RecoverAsync("PROD-RUN-FAILURE", _alarmSource, CancellationToken.None);
                await _alarms.RecoverAsync("PROD-WATCHDOG", _alarmSource, CancellationToken.None);
                if (streakUpdate.NgWarningRaised)
                    await _alarms.RaiseAsync("PROD-CONSECUTIVE-NG", AlarmSeverity.Warning, _alarmSource,
                        $"Consecutive NG count reached {config.ConsecutiveNgWarningThreshold} (current {consecutiveNg}); inspect the process before continuing.",
                        result.RunId, CancellationToken.None);
                if (streakUpdate.NgWarningCleared)
                    await _alarms.RecoverAsync("PROD-CONSECUTIVE-NG", _alarmSource, CancellationToken.None);
                if (streakUpdate.ErrorWarningCleared)
                    await _alarms.RecoverAsync("PROD-CONSECUTIVE-ERROR", _alarmSource, CancellationToken.None);
                if (streakUpdate.NgRecovered && recovery is not null)
                {
                    _logger.LogInformation("Consecutive NG streak recovered after {Count} NG part(s) by run {RunId} ({Disposition}).",
                        recovery.PreviousConsecutiveNg, result.RunId, recovery.RecoveredByDisposition);
                    if (_audit is not null)
                    {
                        await _audit.RecordSystemEventAsync(
                            "production.ng-streak.recovered",
                            "production",
                            $"{_stationId}:prev={recovery.PreviousConsecutiveNg}:by={recovery.RecoveredByDisposition}",
                            "system",
                            result.RunId,
                            CancellationToken.None);
                    }
                }
                if (streakUpdate.NgStopRequested)
                {
                    // 连续 NG 停机请求：沿用运行时既有的安全停止路径（锁定 Faulted、等待人工核对后 Recover），
                    // 与设备/同步守卫的停机语义保持一致，避免在循环内部直接再入 StopAsync 造成死锁。
                    var reason = stopReason ?? "Consecutive NG stop request.";
                    await _alarms.RaiseAsync("PROD-CONSECUTIVE-NG-STOP", AlarmSeverity.Critical, _alarmSource,
                        reason + " Stop requested through the production interlock; verify the quality issue before recovery.",
                        result.RunId, CancellationToken.None);
                    await _alarms.RaiseAsync("PROD-FAULTED", AlarmSeverity.Critical, _alarmSource, reason, result.RunId, CancellationToken.None);
                    return;
                }
            }
            else if (!await HandleCycleFailureAsync(config, result, ct))
            {
                // 副作用流程失败即锁定、或恢复预算耗尽：安全状态已由上面的意图登记与
                // 追溯落地顺序保证，这里只需要停止循环等待人工核对。
                return;
            }

            long cycleCount;
            lock (_stateSync) cycleCount = _cycleCount;
            var guardDecision = await EvaluateGuardsAsync(locked, config, result, cycleCount, ct);
            if (guardDecision == GuardDecision.Stop) return;
            if (guardDecision == GuardDecision.Restart) continue;

            if (config.TriggerMode != ProductionTriggerMode.ExternalSignal && config.CycleDelayMs > 0)
                await Task.Delay(config.CycleDelayMs, ct);
        }
    }

    /// <summary>守卫评估的结果：继续、立刻重开一轮（跳过节拍延时）、停止循环。</summary>
    private enum GuardDecision
    {
        Continue,
        Restart,
        Stop
    }

    /// <summary>
    /// 通知周期观察者。观察者是被外部注册的回调，抛异常不能反过来终止生产循环——
    /// 一个 UI 面板的 bug 不该让产线停机，更不能让状态机停在"执行中"。
    /// </summary>
    private void NotifyCycleCompleted(
        PublishedJobSnapshot locked, WorkflowRunResult result, string disposition,
        string? sessionId, string cycleId, string captureId, string? productSn,
        VisionStudio.Engine.Device.ProductionCycleTraceLink? traceLink = null,
        DefectProductionResult? defectResult = null)
    {
        var observer = _onCycleCompleted;
        if (observer is null) return;
        try
        {
            observer(new ProductionStationResultSnapshot(
                _stationId,
                result.RunId,
                locked.JobId,
                locked.Version,
                result.Success,
                disposition,
                result.TotalDurationMs,
                DateTimeOffset.UtcNow,
                result.Error,
                SessionId: sessionId,
                CycleId: cycleId,
                CaptureId: captureId,
                ProductSn: productSn,
                TraceLink: traceLink,
                DefectResult: defectResult));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Production cycle observer threw for run {RunId}; the loop continues but the observer may have missed this result.",
                result.RunId);
        }
    }

    private async Task TryEnqueueDefectReviewAsync(
        DefectProductionResult defectResult,
        PublishedJobSnapshot locked,
        WorkflowRunResult result,
        CancellationToken ct)
    {
        if (_dbFactory is null) return;
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            db.DefectReviewItems.Add(new VisionStudio.Api.Storage.EfCore.Entities.DefectReviewItemEntity
            {
                Id = Guid.NewGuid().ToString("N"),
                SampleRef = defectResult.SampleId,
                DatasetName = locked.JobId,
                Confidence = defectResult.Confidence,
                PredictedLabel = defectResult.Result,
                ReviewStatus = "Pending",
                SampleSource = defectResult.SampleSource,
                ModelVersion = defectResult.ModelVersion,
                ThresholdVersion = defectResult.ThresholdVersion,
                TrainingSetVersion = defectResult.TrainingSetVersion,
                DefectType = defectResult.DefectType,
                HardSample = defectResult.HardSample,
                EvidenceJson = JsonSerializer.Serialize(defectResult.Evidence),
                Note = defectResult.HardSample ? "Auto-collected hard sample from production" : "Flagged for manual review",
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to auto-enqueue defect review item for run {RunId}.", result.RunId);
        }
    }

    /// <summary>
    /// 处理一次失败周期：累计失败、置位报警、按配置决定是否自动恢复。
    /// 返回 false 表示循环必须停止（锁定 Faulted，等待人工核对设备状态）。
    /// </summary>
    private async Task<bool> HandleCycleFailureAsync(ProductionRuntimeConfig config, WorkflowRunResult result, CancellationToken ct)
    {
        var watchdog = result.ErrorCode == VisionRunErrorCodes.Timeout;
        int failures;
        bool hasDeviceSideEffects;
        ProductionStreakUpdate streakUpdate;
        long consecutiveErrors;
        var failedAt = DateTimeOffset.UtcNow;
        lock (_stateSync)
        {
            _errorCount++;
            _consecutiveFailures++;
            failures = _consecutiveFailures;
            hasDeviceSideEffects = _hasDeviceSideEffects;
            if (watchdog) _watchdogTrips++;
            streakUpdate = _streak.OnError(failedAt, config);
            consecutiveErrors = _streak.ConsecutiveErrorCount;
        }

        if (streakUpdate.NgWarningCleared)
            await _alarms.RecoverAsync("PROD-CONSECUTIVE-NG", _alarmSource, CancellationToken.None);
        if (streakUpdate.ErrorWarningRaised)
            await _alarms.RaiseAsync("PROD-CONSECUTIVE-ERROR", AlarmSeverity.Warning, _alarmSource,
                $"Consecutive error count reached {config.ConsecutiveErrorWarningThreshold} (current {consecutiveErrors}); production cycle failures are accumulating.",
                result.RunId, CancellationToken.None);

        if (watchdog)
            await _alarms.RaiseAsync("PROD-WATCHDOG", AlarmSeverity.Error, _alarmSource, result.Error ?? "Production cycle watchdog timeout.", result.RunId, CancellationToken.None);
        await _alarms.RaiseAsync("PROD-RUN-FAILURE", AlarmSeverity.Error, _alarmSource, result.Error ?? "Production cycle failed.", result.RunId, CancellationToken.None);

        // 含设备副作用（PLC 写入/机器人动作）的流程：失败一次即锁定。上一周期的真实设备
        // 动作结果在核对前不可确定，任何重跑都会再次触发物理动作——阈值只适用于可以安全
        // 重试的纯计算错误，绝不能用来给副作用流程"再多试两次"。锁定 Faulted，由人工核对
        // 设备状态后经 /api/production/recover 恢复（该入口已有启动校验与租约路径）。
        if (hasDeviceSideEffects)
        {
            var reason = $"Faulted after {failures} consecutive failure(s); the workflow has device side effects - " +
                         "device actions from the failed cycle are indeterminate, so automatic replay is disabled. " +
                         "Verify actual device state before manual recovery.";
            lock (_stateSync)
            {
                _state = ProductionRuntimeState.Faulted;
                _lastError = reason;
            }
            // F01/Q01：未知动作标记已在上方（追溯落地之前）统一置位并持久化——此处不再重复写入，
            // 保证"副作用失败"与"置位"之间不存在任何可被队列故障插入的间隙。
            await _alarms.RaiseAsync("PROD-FAULTED", AlarmSeverity.Critical, _alarmSource, reason, result.RunId, CancellationToken.None);
            return false;
        }

        if (failures >= config.MaxConsecutiveFailures)
        {
            if (!config.AutoRecover)
            {
                var reason = $"Faulted after {failures} consecutive failures.";
                lock (_stateSync)
                {
                    _state = ProductionRuntimeState.Faulted;
                    _lastError = reason;
                }
                await _alarms.RaiseAsync("PROD-FAULTED", AlarmSeverity.Critical, _alarmSource, reason, result.RunId, CancellationToken.None);
                return false;
            }

            // 纯计算流程允许自动恢复，但同一故障事件有恢复预算：耗尽后锁定 Faulted 等待人工
            // 介入，杜绝"恢复-立即再失败"的无限循环（成功运行会重置预算）。
            int attempts;
            lock (_stateSync)
            {
                _recoveryAttempts++;
                attempts = _recoveryAttempts;
            }
            if (attempts > config.MaxRecoveryAttempts)
            {
                var exhausted = $"Automatic recovery budget exhausted after {attempts - 1} attempts (MaxRecoveryAttempts={config.MaxRecoveryAttempts}); locked Faulted for manual recovery.";
                lock (_stateSync)
                {
                    _state = ProductionRuntimeState.Faulted;
                    _lastError = exhausted;
                }
                await _alarms.RaiseAsync("PROD-RECOVERY-BUDGET", AlarmSeverity.Critical, _alarmSource, exhausted, result.RunId, CancellationToken.None);
                return false;
            }

            lock (_stateSync) _state = ProductionRuntimeState.Recovering;
            if (config.RecoveryDelayMs > 0) await Task.Delay(config.RecoveryDelayMs, ct);
            lock (_stateSync)
            {
                _consecutiveFailures = 0;
                _state = ProductionRuntimeState.Running;
            }
        }
        return true;
    }

    /// <summary>
    /// 周期性健康守卫（PTP 时钟漂移 / 相机同步）。返回 Stop 表示已锁定 Faulted，
    /// Restart 表示同步链路已就地恢复、应立即重开一轮（不再等节拍延时）。
    /// </summary>
    private async Task<GuardDecision> EvaluateGuardsAsync(
        PublishedJobSnapshot locked,
        ProductionRuntimeConfig config,
        WorkflowRunResult result,
        long cycleCount,
        CancellationToken ct)
    {
        // 分母保护：CheckEveryCycles 配成 0 时旧代码会在这里除零，把"每个周期都检查"变成崩溃。
        if (config.PtpDriftGuardEnabled && config.PtpGuardCheckEveryCycles > 0 &&
            cycleCount % config.PtpGuardCheckEveryCycles == 0)
        {
            var guard = await _ptpGuard.EvaluateAsync(locked.Workflow, config, ct);
            lock (_stateSync) _ptpGuardStatus = guard;
            if (!guard.Healthy)
            {
                var error = $"Production PTP drift guard faulted runtime: {guard.Summary}";
                lock (_stateSync)
                {
                    _state = ProductionRuntimeState.Faulted;
                    _lastError = error;
                }
                await RaisePtpGuardIssuesAsync(guard, result.RunId, CancellationToken.None);
                await _alarms.RaiseAsync("PROD-FAULTED", AlarmSeverity.Critical, _alarmSource, error, result.RunId, CancellationToken.None);
                return GuardDecision.Stop;
            }
            await RecoverPtpGuardAlarmsAsync(CancellationToken.None);
        }

        if (config.SynchronizationHealthGuardEnabled && config.SynchronizationGuardCheckEveryCycles > 0 &&
            cycleCount % config.SynchronizationGuardCheckEveryCycles == 0)
        {
            var syncGuard = await _synchronizationGuard.EvaluateAsync(locked.Workflow, config, ct);
            lock (_stateSync) _synchronizationGuardStatus = syncGuard;
            if (syncGuard.Healthy)
            {
                int healthyChecks;
                lock (_stateSync)
                {
                    _synchronizationGuardUnhealthyChecks = 0;
                    _synchronizationGuardHealthyChecks++;
                    healthyChecks = _synchronizationGuardHealthyChecks;
                }
                if (healthyChecks >= config.SynchronizationGuardHealthyChecksToRecover)
                    await RecoverSynchronizationGuardAlarmsAsync(CancellationToken.None);
            }
            else
            {
                int unhealthyChecks;
                lock (_stateSync)
                {
                    _synchronizationGuardHealthyChecks = 0;
                    _synchronizationGuardUnhealthyChecks++;
                    unhealthyChecks = _synchronizationGuardUnhealthyChecks;
                }
                var faultNow = unhealthyChecks >= config.SynchronizationGuardUnhealthyChecksToFault;
                await RaiseSynchronizationGuardIssuesAsync(syncGuard, result.RunId, faultNow ? AlarmSeverity.Critical : AlarmSeverity.Warning, CancellationToken.None);
                if (faultNow)
                {
                    if (config.AutoRecover && syncGuard.LiveRecoverableOnly &&
                        await TryAutoRecoverSynchronizationGuardAsync(locked, config, result.RunId, ct))
                        return GuardDecision.Restart;

                    var error = $"Production synchronization health guard faulted runtime after {unhealthyChecks} unhealthy checks: {syncGuard.Summary}";
                    lock (_stateSync)
                    {
                        _state = ProductionRuntimeState.Faulted;
                        _lastError = error;
                    }
                    await _alarms.RaiseAsync("PROD-FAULTED", AlarmSeverity.Critical, _alarmSource, error, result.RunId, CancellationToken.None);
                    return GuardDecision.Stop;
                }
            }
        }

        return GuardDecision.Continue;
    }

    private async Task<bool> TryAutoRecoverSynchronizationGuardAsync(PublishedJobSnapshot locked, ProductionRuntimeConfig config, string? runId, CancellationToken ct)
    {
        lock (_stateSync)
        {
            _state = ProductionRuntimeState.Recovering;
            _lastError = "Synchronization transport is unhealthy; waiting for stable camera reconnect/recovery.";
        }
        await _alarms.RaiseAsync("PROD-SYNC-RECOVERING", AlarmSeverity.Warning, _alarmSource,
            "Synchronization transport fault is live-recoverable. Production is paused until the configured healthy-check hysteresis is satisfied.", runId, CancellationToken.None);

        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(config.SynchronizationGuardRecoveryTimeoutMs);
        var healthyChecks = 0;
        while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
        {
            var delay = Math.Clamp(config.RecoveryDelayMs <= 0 ? 500 : config.RecoveryDelayMs, 250, 5000);
            await Task.Delay(delay, ct);
            var snapshot = await _synchronizationGuard.EvaluateAsync(locked.Workflow, config, ct);
            lock (_stateSync) _synchronizationGuardStatus = snapshot;

            if (snapshot.Healthy)
            {
                healthyChecks++;
                lock (_stateSync) _synchronizationGuardHealthyChecks = healthyChecks;
                if (healthyChecks >= config.SynchronizationGuardHealthyChecksToRecover)
                {
                    lock (_stateSync)
                    {
                        _synchronizationGuardUnhealthyChecks = 0;
                        _state = ProductionRuntimeState.Running;
                        _lastError = null;
                    }
                    await RecoverSynchronizationGuardAlarmsAsync(CancellationToken.None);
                    return true;
                }
            }
            else
            {
                healthyChecks = 0;
                lock (_stateSync) _synchronizationGuardHealthyChecks = 0;
                await RaiseSynchronizationGuardIssuesAsync(snapshot, runId, AlarmSeverity.Warning, CancellationToken.None);
                if (!snapshot.LiveRecoverableOnly) break;
            }
        }

        return false;
    }

    private async Task RaiseSynchronizationGuardIssuesAsync(ProductionSynchronizationGuardSnapshot guard, string? runId, AlarmSeverity severity, CancellationToken ct)
    {
        foreach (var issue in guard.Issues.GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase).Select(x => x.First()))
            await _alarms.RaiseAsync(issue.Code, severity, _alarmSource, issue.Message, runId, ct);
    }

    private async Task RecoverSynchronizationGuardAlarmsAsync(CancellationToken ct)
    {
        foreach (var code in new[]
        {
            "PROD-SYNC-CAMERA-NOT-READY",
            "PROD-SYNC-ACTION",
            "PROD-SYNC-ACTION-ACK",
            "PROD-SYNC-FRAME-TIMEOUT",
            "PROD-SYNC-SKEW",
            "PROD-SYNC-FRAME-LOSS",
            "PROD-SYNC-TRANSPORT",
            "PROD-SYNC-RECOVERING"
        })
            await _alarms.RecoverAsync(code, _alarmSource, ct);
    }

    private async Task RaisePtpGuardIssuesAsync(ProductionPtpGuardSnapshot guard, string? runId, CancellationToken ct)
    {
        foreach (var issue in guard.Issues.GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase).Select(x => x.First()))
            await _alarms.RaiseAsync(issue.Code, AlarmSeverity.Critical, _alarmSource, issue.Message, runId, ct);
    }

    private async Task RecoverPtpGuardAlarmsAsync(CancellationToken ct)
    {
        await _alarms.RecoverAsync("PROD-PTP-NOT-READY", _alarmSource, ct);
        await _alarms.RecoverAsync("PROD-PTP-DRIFT", _alarmSource, ct);
        await _alarms.RecoverAsync("PROD-PTP-MASTER-CLOCK", _alarmSource, ct);
    }

    private bool TryAdmitCycle(RealtimeResourcePolicy realtime, string runId, Stopwatch cycleClock, out WorkflowRunResult? refused)
    {
        refused = null;
        if (!MemoryBudget.TryAdmit(ExecutionDiagnostics.SampleWorkingSet(), realtime.MemoryBudgetBytes, out var memoryReason))
        {
            refused = new WorkflowRunResult(runId, false, cycleClock.Elapsed.TotalMilliseconds, false, 0, 0, [], [], null, memoryReason, "Error")
            {
                ErrorCode = VisionRunErrorCodes.MemoryBudget
            };
            return false;
        }

        var backpressure = _storageCapacity.EvaluateBackpressure(isCriticalArtifact: true);
        if (backpressure == StorageBackpressureDecision.Block)
        {
            refused = new WorkflowRunResult(runId, false, cycleClock.Elapsed.TotalMilliseconds, false, 0, 0, [], [], null,
                "Storage capacity backpressure blocked cycle execution due to low disk space.", "Error")
            {
                ErrorCode = VisionRunErrorCodes.RuntimeError
            };
            return false;
        }

        if (realtime.MinFreeDiskBytes <= 0) return true;
        var free = _storageCapacity.TryReadAvailableFreeBytes();
        if (free is not null && DiskSpaceGate.TryAdmit(free.Value, realtime.MinFreeDiskBytes, out _))
            return true;

        var detail = free is null
            ? "Free disk could not be measured. The cycle was refused."
            : $"Free disk {free.Value} bytes is at or below the {realtime.MinFreeDiskBytes} byte reserve. New cycles are refused until space is freed.";
        refused = new WorkflowRunResult(runId, false, cycleClock.Elapsed.TotalMilliseconds, false, 0, 0, [], [], null, detail, "Error")
        {
            ErrorCode = VisionRunErrorCodes.DiskSpace
        };
        return false;
    }

    private void RecordCycleTelemetry(
        bool cycleAdmitted,
        string? startRecordError,
        WorkflowRunResult result,
        string? batchId,
        string? cameraId,
        string? productId,
        string? recipeCode,
        string? frameId)
    {
        if (_frameDropTelemetry is null) return;

        if (!cycleAdmitted)
        {
            var reason = startRecordError is not null
                ? "RejectedStartRecord"
                : string.Equals(result.ErrorCode, VisionRunErrorCodes.MemoryBudget, StringComparison.OrdinalIgnoreCase)
                    ? "RejectedMemory"
                    : string.Equals(result.ErrorCode, VisionRunErrorCodes.DiskSpace, StringComparison.OrdinalIgnoreCase)
                        ? "RejectedDisk"
                        : "RejectedBackpressure";

            _frameDropTelemetry.RecordLifecycle(
                FrameLifecycleEventKind.Rejected,
                batchId: batchId,
                stationId: _stationId,
                cameraId: cameraId,
                productId: productId,
                recipeCode: recipeCode,
                reason: reason,
                detail: result.Error,
                frameId: frameId,
                runId: result.RunId);
            return;
        }

        if (string.Equals(result.ErrorCode, VisionRunErrorCodes.FrameDropped, StringComparison.OrdinalIgnoreCase))
        {
            _frameDropTelemetry.RecordLifecycle(
                FrameLifecycleEventKind.Dropped,
                batchId: batchId,
                stationId: _stationId,
                cameraId: cameraId,
                productId: productId,
                recipeCode: recipeCode,
                reason: "FrameDropped",
                detail: result.Error,
                frameId: frameId,
                runId: result.RunId);
        }
        else if (string.Equals(result.ErrorCode, VisionRunErrorCodes.Timeout, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(result.ErrorCode, VisionRunErrorCodes.NodeTimeout, StringComparison.OrdinalIgnoreCase))
        {
            _frameDropTelemetry.RecordLifecycle(
                FrameLifecycleEventKind.TimedOut,
                batchId: batchId,
                stationId: _stationId,
                cameraId: cameraId,
                productId: productId,
                recipeCode: recipeCode,
                reason: result.ErrorCode,
                detail: result.Error,
                frameId: frameId,
                runId: result.RunId);
        }
        else if (string.Equals(result.ErrorCode, VisionRunErrorCodes.Cancelled, StringComparison.OrdinalIgnoreCase))
        {
            _frameDropTelemetry.RecordLifecycle(
                FrameLifecycleEventKind.Cancelled,
                batchId: batchId,
                stationId: _stationId,
                cameraId: cameraId,
                productId: productId,
                recipeCode: recipeCode,
                reason: "RejectedCancelled",
                detail: result.Error,
                frameId: frameId,
                runId: result.RunId);
        }
        else if (string.Equals(result.ErrorCode, VisionRunErrorCodes.MemoryBudget, StringComparison.OrdinalIgnoreCase))
        {
            _frameDropTelemetry.RecordLifecycle(
                FrameLifecycleEventKind.Rejected,
                batchId: batchId,
                stationId: _stationId,
                cameraId: cameraId,
                productId: productId,
                recipeCode: recipeCode,
                reason: "RejectedMemory",
                detail: result.Error,
                frameId: frameId,
                runId: result.RunId);
        }
        else if (string.Equals(result.ErrorCode, VisionRunErrorCodes.DiskSpace, StringComparison.OrdinalIgnoreCase))
        {
            _frameDropTelemetry.RecordLifecycle(
                FrameLifecycleEventKind.Rejected,
                batchId: batchId,
                stationId: _stationId,
                cameraId: cameraId,
                productId: productId,
                recipeCode: recipeCode,
                reason: "RejectedDisk",
                detail: result.Error,
                frameId: frameId,
                runId: result.RunId);
        }
        else if (result.Success)
        {
            _frameDropTelemetry.RecordLifecycle(
                FrameLifecycleEventKind.Completed,
                batchId: batchId,
                stationId: _stationId,
                cameraId: cameraId,
                productId: productId,
                recipeCode: recipeCode,
                frameId: frameId,
                runId: result.RunId);
        }
    }
}
