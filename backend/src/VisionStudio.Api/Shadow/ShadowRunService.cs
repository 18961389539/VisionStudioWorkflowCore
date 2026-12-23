using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using VisionStudio.Abstractions;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine;
using VisionStudio.Engine.Runtime;
using VisionStudio.Imaging;

namespace VisionStudio.Api.Shadow;

public sealed record ShadowPrimaryCycleInput(
    string StationId,
    string CycleId,
    string PrimaryRunId,
    string PrimaryDisposition,
    double PrimaryDurationMs,
    string? FrameReference = null,
    long? HardwareFrameId = null,
    byte[]? ImageBytes = null,
    int Width = 0,
    int Height = 0,
    SharedImageFrame? SharedFrame = null,
    string? PrimaryFrameHash = null);

public interface IShadowWorkflowExecutor
{
    Task<WorkflowRunResult> ExecuteShadowAsync(
        WorkflowDefinition candidateWorkflow,
        ShadowPrimaryCycleInput frameInput,
        CancellationToken ct);
}

public sealed class RunnerShadowWorkflowExecutor(IVisionWorkflowRunner runner) : IShadowWorkflowExecutor
{
    public async Task<WorkflowRunResult> ExecuteShadowAsync(
        WorkflowDefinition candidateWorkflow,
        ShadowPrimaryCycleInput frameInput,
        CancellationToken ct)
    {
        var runId = $"shadow-{Guid.NewGuid():N}";
        SharedImageFrame? localFrame = null;
        var effectiveFrame = frameInput.SharedFrame;
        if (effectiveFrame is null &&
            frameInput.ImageBytes is { Length: > 0 } &&
            frameInput.Width > 0 &&
            frameInput.Height > 0)
        {
            localFrame = SharedImageFrame.FromRawGray8(frameInput.ImageBytes, frameInput.Width, frameInput.Height);
            effectiveFrame = localFrame;
        }

        try
        {
            return await runner.RunAsync(
                candidateWorkflow,
                new VisionRunOptions(DebugRunMode.Full)
                {
                    CaptureReplayInput = false,
                    AllowSideEffects = false,
                    DryRunSideEffects = false,
                    ForbidSideEffects = true,
                    InjectedShadowFrame = effectiveFrame,
                    Trace = new ExecutionTraceContext(
                        FrameId: frameInput.FrameReference ?? frameInput.HardwareFrameId?.ToString(),
                        HostTimestamp: DateTimeOffset.UtcNow)
                },
                runId,
                ct);
        }
        finally
        {
            localFrame?.Dispose();
        }
    }
}

/// <summary>
/// Shadow Mode 影子运行服务：
/// - 正式配方与候选配方使用同一帧图像并行/异步验证；
/// - 候选配方通过 <see cref="ShadowExecutionGuard"/> 禁止任何外部设备动作；
/// - 候选配方异常/超时绝不阻塞或影响正式生产；
/// - 资源不足时通过 <see cref="ShadowResourceLimiter"/> 优先暂停影子运行；
/// - 自动记录所有判定差异并支持一键创建复核数据集与导出验证报告。
/// </summary>
public sealed class ShadowRunService(
    IShadowWorkflowExecutor executor,
    ShadowDisagreementStore disagreements,
    DatasetValidationStore? datasets = null,
    ILogger<ShadowRunService>? logger = null,
    Func<double>? availableMemoryMbProvider = null)
{
    public ShadowRunService(
        IVisionWorkflowRunner runner,
        ShadowDisagreementStore disagreements,
        DatasetValidationStore datasets,
        ILogger<ShadowRunService> logger)
        : this(new RunnerShadowWorkflowExecutor(runner), disagreements, datasets, logger)
    { }

    private sealed record ShadowQueuedItem(
        ShadowPrimaryCycleInput Input,
        IDisposable? FrameLease,
        TaskCompletionSource<bool>? Completion,
        CancellationToken CallerCt);

    private sealed class ShadowSessionState : IDisposable
    {
        public ShadowRunConfig Config { get; }
        public ShadowResourceLimiter Limiter { get; }
        public ShadowResultComparer Comparer { get; } = new();
        public DateTimeOffset StartedAt { get; }
        public DateTimeOffset? StoppedAt { get; set; }
        public bool Active { get; set; } = true;
        public Channel<ShadowQueuedItem> Queue { get; }
        public CancellationTokenSource ShutdownCts { get; } = new();
        public Task[] Workers { get; }

        private int _pendingCount;
        private readonly object _idleSync = new();
        private TaskCompletionSource<bool>? _idleTcs;

        public ShadowSessionState(
            ShadowRunConfig config,
            ShadowResourceLimiter limiter,
            DateTimeOffset startedAt,
            Func<ShadowSessionState, ShadowQueuedItem, Task> workerHandler)
        {
            Config = config;
            Limiter = limiter;
            StartedAt = startedAt;
            Queue = Channel.CreateBounded<ShadowQueuedItem>(
                new BoundedChannelOptions(Math.Max(1, config.MaxQueueDepth))
                {
                    FullMode = BoundedChannelFullMode.Wait,
                    SingleReader = false,
                    SingleWriter = false
                });
            var workerCount = Math.Max(1, config.MaxConcurrentShadowRuns);
            Workers = Enumerable.Range(0, workerCount)
                .Select(_ => Task.Run(() => RunWorkerAsync(workerHandler)))
                .ToArray();
        }

        public void IncrementPending() => Interlocked.Increment(ref _pendingCount);

        public void DecrementPending()
        {
            if (Interlocked.Decrement(ref _pendingCount) == 0)
            {
                lock (_idleSync)
                {
                    _idleTcs?.TrySetResult(true);
                    _idleTcs = null;
                }
            }
        }

        public Task WaitForIdleAsync(CancellationToken ct)
        {
            if (Volatile.Read(ref _pendingCount) == 0)
                return Task.CompletedTask;

            TaskCompletionSource<bool> tcs;
            lock (_idleSync)
            {
                if (Volatile.Read(ref _pendingCount) == 0)
                    return Task.CompletedTask;
                _idleTcs ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                tcs = _idleTcs;
            }
            return tcs.Task.WaitAsync(ct);
        }

        private async Task RunWorkerAsync(Func<ShadowSessionState, ShadowQueuedItem, Task> workerHandler)
        {
            try
            {
                await foreach (var item in Queue.Reader.ReadAllAsync(ShutdownCts.Token).ConfigureAwait(false))
                {
                    try
                    {
                        await workerHandler(this, item).ConfigureAwait(false);
                    }
                    finally
                    {
                        item.FrameLease?.Dispose();
                        DecrementPending();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 会话停止时正常退出；排空剩余队列中的租约句柄防止原生内存泄漏。
            }
            finally
            {
                while (Queue.Reader.TryRead(out var leftover))
                {
                    Limiter.CancelQueued();
                    leftover.FrameLease?.Dispose();
                    leftover.Completion?.TrySetResult(false);
                    DecrementPending();
                }
            }
        }

        public void Dispose()
        {
            Active = false;
            Queue.Writer.TryComplete();
            ShutdownCts.Cancel();
            ShutdownCts.Dispose();
        }
    }

    private readonly ConcurrentDictionary<string, ShadowSessionState> _sessions = new(StringComparer.OrdinalIgnoreCase);

    public bool IsSessionActive(string? stationId)
    {
        var normalized = ProductionRuntimeStationIds.Normalize(stationId);
        return _sessions.TryGetValue(normalized, out var state) && state.Active;
    }

    public ShadowValidationReport StartShadow(StartShadowRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.CandidateWorkflow);
        ShadowExecutionGuard.ValidateReadOnlyOrThrow(request.CandidateWorkflow);

        var stationId = ProductionRuntimeStationIds.Normalize(request.StationId);
        var sessionId = $"shadow-sess-{Guid.NewGuid():N}";
        var config = new ShadowRunConfig(
            ShadowSessionId: sessionId,
            StationId: stationId,
            PrimaryJobId: request.PrimaryJobId,
            PrimaryJobVersion: request.PrimaryJobVersion,
            CandidateJobId: request.CandidateJobId,
            CandidateJobVersion: request.CandidateJobVersion,
            CandidateWorkflow: request.CandidateWorkflow,
            MaxConcurrentShadowRuns: request.MaxConcurrentShadowRuns,
            MaxQueueDepth: request.MaxQueueDepth,
            ShadowBudgetMs: request.ShadowBudgetMs,
            MinAvailableMemoryMb: request.MinAvailableMemoryMb);

        var limiter = new ShadowResourceLimiter(
            config.MaxConcurrentShadowRuns,
            config.MaxQueueDepth,
            config.MinAvailableMemoryMb,
            availableMemoryMbProvider);
        var state = new ShadowSessionState(config, limiter, DateTimeOffset.UtcNow, ProcessQueuedItemAsync);
        if (_sessions.TryGetValue(stationId, out var previous))
            previous.Dispose();
        _sessions[stationId] = state;
        return BuildReport(state);
    }

    public ShadowValidationReport StopShadow(string? stationId)
    {
        var normalized = ProductionRuntimeStationIds.Normalize(stationId);
        if (!_sessions.TryGetValue(normalized, out var state))
            throw new ApiNotFoundException($"No shadow session found for station '{normalized}'.");
        state.Active = false;
        state.StoppedAt = DateTimeOffset.UtcNow;
        state.Queue.Writer.TryComplete();
        state.ShutdownCts.Cancel();
        return BuildReport(state);
    }

    /// <summary>
    /// 正式生产周期完成后非阻塞入队影子任务（有界队列、引用计数共享帧、资源受限时自动跳过）。
    /// </summary>
    public bool TryEnqueueShadowFrame(ShadowPrimaryCycleInput input)
    {
        var normalized = ProductionRuntimeStationIds.Normalize(input.StationId);
        if (!_sessions.TryGetValue(normalized, out var state) || !state.Active)
            return false;

        if (!state.Limiter.TryEnqueue())
            return false;

        var lease = input.SharedFrame?.TryAcquireLease();
        if (input.SharedFrame is not null && lease is null)
        {
            state.Limiter.CancelQueued();
            return false;
        }

        state.IncrementPending();
        var item = new ShadowQueuedItem(input, lease, Completion: null, CancellationToken.None);
        if (!state.Queue.Writer.TryWrite(item))
        {
            state.Limiter.CancelQueued();
            lease?.Dispose();
            state.DecrementPending();
            return false;
        }

        return true;
    }

    /// <summary>
    /// 正式生产周期完成后触发影子运行并等待该帧在有界后台队列中完成（用于测试与同步验证）。
    /// </summary>
    public Task<bool> EvaluateShadowFrameAsync(ShadowPrimaryCycleInput input, CancellationToken ct = default)
    {
        var normalized = ProductionRuntimeStationIds.Normalize(input.StationId);
        if (!_sessions.TryGetValue(normalized, out var state) || !state.Active)
            return Task.FromResult(false);

        if (!state.Limiter.TryEnqueue())
            return Task.FromResult(false);

        var lease = input.SharedFrame?.TryAcquireLease();
        if (input.SharedFrame is not null && lease is null)
        {
            state.Limiter.CancelQueued();
            return Task.FromResult(false);
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        state.IncrementPending();
        var item = new ShadowQueuedItem(input, lease, tcs, ct);
        if (!state.Queue.Writer.TryWrite(item))
        {
            state.Limiter.CancelQueued();
            lease?.Dispose();
            state.DecrementPending();
            return Task.FromResult(false);
        }

        return tcs.Task;
    }

    public Task WaitForIdleAsync(string? stationId, CancellationToken ct = default)
    {
        var normalized = ProductionRuntimeStationIds.Normalize(stationId);
        if (!_sessions.TryGetValue(normalized, out var state))
            return Task.CompletedTask;
        return state.WaitForIdleAsync(ct);
    }

    private async Task ProcessQueuedItemAsync(ShadowSessionState state, ShadowQueuedItem item)
    {
        if (!state.Limiter.TryEnterExecution())
        {
            item.Completion?.TrySetResult(false);
            return;
        }

        var ok = await ExecuteIsolatedAsync(state, item.Input, item.CallerCt, state.ShutdownCts.Token).ConfigureAwait(false);
        item.Completion?.TrySetResult(ok);
    }

    private async Task<bool> ExecuteIsolatedAsync(
        ShadowSessionState state, ShadowPrimaryCycleInput input, CancellationToken callerCt, CancellationToken sessionCt)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(callerCt, sessionCt);
            if (state.Config.ShadowBudgetMs > 0)
                budget.CancelAfter(state.Config.ShadowBudgetMs);

            WorkflowRunResult shadowResult;
            try
            {
                shadowResult = await executor.ExecuteShadowAsync(state.Config.CandidateWorkflow, input, budget.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !sessionCt.IsCancellationRequested)
            {
                sw.Stop();
                logger?.LogWarning(ex, "Shadow run failed for station {Station} cycle {CycleId}; primary production is unaffected.",
                    state.Config.StationId, input.CycleId);
                shadowResult = new WorkflowRunResult(
                    $"shadow-err-{Guid.NewGuid():N}", false, sw.Elapsed.TotalMilliseconds, false, 0, 0, [], [], null,
                    Error: ex.Message, QualityDisposition: "ERROR");
            }

            sw.Stop();
            var shadowDuration = Math.Max(shadowResult.TotalDurationMs, sw.Elapsed.TotalMilliseconds);
            var shadowDisp = QualityDispositions.ToWireString(
                QualityDispositions.Resolve(shadowResult.Success, shadowResult.QualityDisposition));
            var primaryDisp = QualityDispositions.ToWireString(
                QualityDispositions.Parse(input.PrimaryDisposition));
            var primaryHash = input.PrimaryFrameHash;
            var shadowHash = shadowResult.InputFrameHash;

            var disagreed = state.Comparer.RecordComparison(
                primaryDisp, input.PrimaryDurationMs, shadowDisp, shadowDuration, shadowResult.Success,
                primaryHash, shadowHash);
            if (disagreed)
            {
                disagreements.Record(new ShadowDisagreementRecord(
                    DisagreementId: $"diff-{Guid.NewGuid():N}",
                    ShadowSessionId: state.Config.ShadowSessionId,
                    StationId: state.Config.StationId,
                    CycleId: input.CycleId,
                    PrimaryRunId: input.PrimaryRunId,
                    FrameReference: input.FrameReference ?? input.HardwareFrameId?.ToString(),
                    PrimaryDisposition: primaryDisp,
                    ShadowDisposition: shadowDisp,
                    PrimaryDurationMs: input.PrimaryDurationMs,
                    ShadowDurationMs: shadowDuration,
                    CapturedAt: DateTimeOffset.UtcNow,
                    ShadowError: shadowResult.Error));
            }
            return true;
        }
        finally
        {
            state.Limiter.ExitExecution();
        }
    }

    public ShadowValidationReport GetReport(string? stationId)
    {
        var normalized = ProductionRuntimeStationIds.Normalize(stationId);
        if (!_sessions.TryGetValue(normalized, out var state))
            throw new ApiNotFoundException($"No shadow session found for station '{normalized}'.");
        return BuildReport(state);
    }

    public IReadOnlyList<ShadowDisagreementRecord> ListDisagreements(string? stationId, int take = 500)
    {
        var normalized = ProductionRuntimeStationIds.Normalize(stationId);
        var sessionId = _sessions.TryGetValue(normalized, out var state) ? state.Config.ShadowSessionId : null;
        return disagreements.List(sessionId, take);
    }

    public ShadowDisagreementRecord ReviewDisagreement(string disagreementId, ReviewShadowDisagreementRequest request)
        => disagreements.ReviewDisagreement(disagreementId, request);

    public async Task<ValidationDatasetDetail> CreateReviewDatasetAsync(
        string? stationId, string datasetName, CancellationToken ct, bool confirmedOnly = false)
    {
        if (datasets is null) throw new InvalidOperationException("DatasetValidationStore is not configured.");
        var normalized = ProductionRuntimeStationIds.Normalize(stationId);
        var sessionId = _sessions.TryGetValue(normalized, out var state) ? state.Config.ShadowSessionId : null;
        return await disagreements.CreateReviewDatasetAsync(datasets, datasetName, sessionId, ct, confirmedOnly);
    }

    private ShadowValidationReport BuildReport(ShadowSessionState state)
    {
        var metrics = state.Comparer.Snapshot();
        var resource = state.Limiter.Status();
        var recent = disagreements.List(state.Config.ShadowSessionId, 100);
        var primaryLabel = state.Config.PrimaryJobId is null
            ? "Primary"
            : $"{state.Config.PrimaryJobId} v{state.Config.PrimaryJobVersion}";
        var candidateLabel = state.Config.CandidateJobId is null
            ? "Candidate"
            : $"{state.Config.CandidateJobId} v{state.Config.CandidateJobVersion}";
        var agreementText = metrics.AgreementRate is { } rate ? $"{rate:P1}" : "无有效可比样本";
        var coverageText = metrics.FrameVerificationCoverageRate is { } coverage ? $"{coverage:P1}" : "无样本";
        var sameFrameText = metrics.FrameSameRate is { } sameFrame ? $"{sameFrame:P1}" : "无有效可比样本";
        var summary = $"已对比 {metrics.TotalCompared} 帧，有效可比 {metrics.ValidComparableCount} 帧，有效一致率 {agreementText}，有效可比差异 {metrics.ComparableDisagreementCount} 件；"
            + $"原始判定差异 {metrics.DisagreementCount} 件（已自动加入复核列表）；帧核验覆盖率 {coverageText}，同帧率 {sameFrameText}，"
            + $"未核验 {metrics.FrameMissingCount} 帧，错帧 {metrics.FrameConsistencyMismatched} 帧；"
            + $"正式平均 {metrics.PrimaryAverageDurationMs:0.#}ms / 候选平均 {metrics.ShadowAverageDurationMs:0.#}ms。";

        return new ShadowValidationReport(
            ShadowSessionId: state.Config.ShadowSessionId,
            StationId: state.Config.StationId,
            PrimaryLabel: primaryLabel,
            CandidateLabel: candidateLabel,
            Active: state.Active,
            StartedAt: state.StartedAt,
            StoppedAt: state.StoppedAt,
            Metrics: metrics,
            ResourceStatus: resource,
            RecentDisagreements: recent,
            Summary: summary,
            GeneratedAt: DateTimeOffset.UtcNow);
    }
}
