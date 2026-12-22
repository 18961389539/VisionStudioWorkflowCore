using System.Collections.Concurrent;
using System.Diagnostics;
using VisionStudio.Abstractions;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine;
using VisionStudio.Engine.Runtime;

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
    int Height = 0);

public interface IShadowWorkflowExecutor
{
    Task<WorkflowRunResult> ExecuteShadowAsync(
        WorkflowDefinition candidateWorkflow,
        ShadowPrimaryCycleInput frameInput,
        CancellationToken ct);
}

public sealed class RunnerShadowWorkflowExecutor(IVisionWorkflowRunner runner) : IShadowWorkflowExecutor
{
    public Task<WorkflowRunResult> ExecuteShadowAsync(
        WorkflowDefinition candidateWorkflow,
        ShadowPrimaryCycleInput frameInput,
        CancellationToken ct)
    {
        var runId = $"shadow-{Guid.NewGuid():N}";
        return runner.RunAsync(
            candidateWorkflow,
            new VisionRunOptions(DebugRunMode.Full)
            {
                CaptureReplayInput = false,
                Trace = new ExecutionTraceContext(
                    FrameId: frameInput.FrameReference ?? frameInput.HardwareFrameId?.ToString(),
                    HostTimestamp: DateTimeOffset.UtcNow)
            },
            runId,
            ct);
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

    private sealed class ShadowSessionState(
        ShadowRunConfig config,
        ShadowResourceLimiter limiter,
        DateTimeOffset startedAt)
    {
        public ShadowRunConfig Config { get; } = config;
        public ShadowResourceLimiter Limiter { get; } = limiter;
        public ShadowResultComparer Comparer { get; } = new();
        public DateTimeOffset StartedAt { get; } = startedAt;
        public DateTimeOffset? StoppedAt { get; set; }
        public bool Active { get; set; } = true;
    }

    private readonly ConcurrentDictionary<string, ShadowSessionState> _sessions = new(StringComparer.OrdinalIgnoreCase);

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
        var state = new ShadowSessionState(config, limiter, DateTimeOffset.UtcNow);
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
        return BuildReport(state);
    }

    /// <summary>
    /// 正式生产周期完成后触发影子运行（非阻塞、异常隔离、资源受限时自动跳过）。
    /// 返回是否已调度执行（资源不足或未开启时返回 false）。
    /// </summary>
    public Task<bool> EvaluateShadowFrameAsync(ShadowPrimaryCycleInput input, CancellationToken ct = default)
    {
        var normalized = ProductionRuntimeStationIds.Normalize(input.StationId);
        if (!_sessions.TryGetValue(normalized, out var state) || !state.Active)
            return Task.FromResult(false);

        if (!state.Limiter.TryEnqueue())
            return Task.FromResult(false);

        if (!state.Limiter.TryEnterExecution())
            return Task.FromResult(false);

        return ExecuteIsolatedAsync(state, input, ct);
    }

    private async Task<bool> ExecuteIsolatedAsync(
        ShadowSessionState state, ShadowPrimaryCycleInput input, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (state.Config.ShadowBudgetMs > 0)
                budget.CancelAfter(state.Config.ShadowBudgetMs);

            WorkflowRunResult shadowResult;
            try
            {
                shadowResult = await executor.ExecuteShadowAsync(state.Config.CandidateWorkflow, input, budget.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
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

            var disagreed = state.Comparer.RecordComparison(
                primaryDisp, input.PrimaryDurationMs, shadowDisp, shadowDuration, shadowResult.Success);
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

    public async Task<ValidationDatasetDetail> CreateReviewDatasetAsync(
        string? stationId, string datasetName, CancellationToken ct)
    {
        if (datasets is null) throw new InvalidOperationException("DatasetValidationStore is not configured.");
        var normalized = ProductionRuntimeStationIds.Normalize(stationId);
        var sessionId = _sessions.TryGetValue(normalized, out var state) ? state.Config.ShadowSessionId : null;
        return await disagreements.CreateReviewDatasetAsync(datasets, datasetName, sessionId, ct);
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
        var summary = $"已对比 {metrics.TotalCompared} 帧，一致率 {metrics.AgreementRate:P1}，判定不一致 {metrics.DisagreementCount} 件（已自动加入复核列表）；"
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
