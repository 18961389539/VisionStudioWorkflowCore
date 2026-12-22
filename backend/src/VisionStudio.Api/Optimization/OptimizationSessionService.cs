using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Media;
using VisionStudio.Engine;
using VisionStudio.Optimization;

namespace VisionStudio.Api;

/// <summary>启动自动调参会话的请求：节点 + 已标注数据集 + 自然语言目标/约束（工作流默认取当前设计器快照）。</summary>
public sealed record StartOptimizationSessionRequest(
    string NodeId,
    string DatasetId,
    string RequirementText,
    WorkflowDefinition? Workflow = null,
    IReadOnlyList<ParameterRange>? Ranges = null,
    IReadOnlyList<string>? CandidateParameters = null,
    int MaxCandidates = 16,
    double HoldoutFraction = 0.3,
    OptimizationObjective? Objective = null,
    int? MaxItems = null,
    ReviewDispositionPolicy ReviewPolicy = ReviewDispositionPolicy.TreatAsNg,
    string? JobId = null,
    int? BaseJobVersion = null,
    DatasetSplitStrategy SplitStrategy = DatasetSplitStrategy.ByProductSerialNumber,
    string? SplitSeed = null,
    double? MinCriticalDefectRecall = null,
    IReadOnlyDictionary<string, double>? MinDefectRecallByType = null);

public sealed record OptimizationDecisionRequest(
    string? Note = null,
    string? JobId = null,
    bool ConfirmConflicts = false,
    bool AcknowledgeRevalidation = false);

public sealed record OptimizationAdoptionResult(
    OptimizationSession Session,
    WorkflowDefinition? PatchedWorkflow,
    int? CreatedJobVersion = null,
    OptimizationWorkflowMergeResult? MergeResult = null);

/// <summary>
/// 自动调参会话门面：加载数据集与基线工作流，后台运行隔离回放闭环，提供查询/采用/拒绝。
/// 安全边界：只允许离线计算工作流；回放不写生产追溯；采用时仅创建新配方版本（不自动发布、不触发设备动作）。
/// </summary>
public sealed class OptimizationSessionService(
    DatasetValidationStore datasets,
    OfflineReplayService replay,
    MediaLibraryService media,
    OptimizationHistoryStore history,
    JobStore jobs,
    IHostApplicationLifetime lifetime,
    ILogger<OptimizationSessionService> logger)
{
    private readonly OptimizationDecisionLock _decisionLock = new();
    private readonly OptimizationAdoptionTransaction _adoptionTransactions =
        new(Path.GetDirectoryName(history.FilePath) ?? AppContext.BaseDirectory);
    private OptimizationAdoptionRecovery? _recovery;
    private OptimizationAdoptionRecovery Recovery => _recovery ??= new(history, _adoptionTransactions, jobs);
    public async Task<OptimizationSession> StartAsync(
        StartOptimizationSessionRequest request, string? actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.RequirementText))
            throw new ApiValidationException("优化需求 requirementText 不能为空。");
        if (request.Workflow is null)
            throw new ApiValidationException("必须提供当前工作流快照 workflow，自动调参不会从外部猜测流程。");

        var workflow = request.Workflow;
        var node = workflow.Nodes.FirstOrDefault(item => item.Id.Equals(request.NodeId, StringComparison.OrdinalIgnoreCase))
            ?? throw new ApiValidationException($"目标节点 '{request.NodeId}' 不在当前工作流中。");
        var blockers = OptimizationWorkflowSupport.CheckWorkflowSafety(workflow);
        if (blockers.Count > 0)
            throw new ApiConflictException("自动调参仅允许离线计算工作流：" + string.Join("；", blockers));

        var dataset = await datasets.GetDatasetAsync(request.DatasetId, ct);
        if (dataset.Items.Count == 0) throw new ApiConflictException("数据集没有样本，无法执行自动调参。");
        var topology = DatasetValidationStore.TopologyHash(workflow);
        if (!string.IsNullOrWhiteSpace(dataset.Dataset.TopologyHash)
            && !string.Equals(dataset.Dataset.TopologyHash, topology, StringComparison.OrdinalIgnoreCase))
            throw new ApiConflictException("候选工作流拓扑与数据集不一致；自动调参只允许修改参数，不允许改节点/连线。");
        if (dataset.Items.Any(item => item.SourceKind == "MEDIA")
            && workflow.Nodes.Count(item => BuiltInNodeTypes.Is(item, BuiltInNodeTypes.ImageAcquire)) != 1)
            throw new ApiConflictException("包含媒体库图像的数据集要求工作流中恰好有一个 image.acquire 节点。");
        if (dataset.Items.Any(item => !item.ReplayReady))
            throw new ApiConflictException("数据集包含不可回放样本，请先补齐回放输入或替换样本。");

        var currentParameters = OptimizationWorkflowSupport.ReadNumericParameters(node);
        if (currentParameters.Count == 0)
            throw new ApiValidationException($"目标节点 '{node.Id}' 没有可调的数值参数。");
        var ranges = request.Ranges is { Count: > 0 }
            ? request.Ranges
            : OptimizationWorkflowSupport.BuildRanges(node, currentParameters, request.CandidateParameters);
        if (ranges.Count == 0)
            throw new ApiValidationException("未能为目标节点生成数值参数范围，请显式提供 ranges。");
        // 当前参数可以为范围外（会被最近值截断到网格），但范围本身必须自洽；非法范围直接拒绝。
        foreach (var range in ranges)
        {
            if (!double.IsFinite(range.Min) || !double.IsFinite(range.Max) || !double.IsFinite(range.Step)
                || range.Step <= 0 || range.Min > range.Max)
                throw new ApiValidationException($"参数 '{range.Parameter}' 的范围无效：Min<=Max 且 Step>0。");
        }

        var maxItems = request.MaxItems is { } limit ? Math.Clamp(limit, 1, dataset.Items.Count) : dataset.Items.Count;
        var items = dataset.Items
            .Take(maxItems)
            .Select(item => new OptimizationDatasetItem(
                item.ItemId,
                item.ExpectedDisposition,
                DefectTypes: item.DefectAnnotations?
                    .Select(d => d.DefectType)
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray(),
                item.Note,
                item.SourceKind,
                item.SourceRef,
                DefectAnnotations: item.DefectAnnotations))
            .ToArray();

        var baseJobId = string.IsNullOrWhiteSpace(request.JobId) ? null : request.JobId.Trim();
        int? baseJobVersion = request.BaseJobVersion;
        if (baseJobId is not null && baseJobVersion is null)
        {
            var existingJob = await jobs.GetAsync(baseJobId, ct);
            baseJobVersion = existingJob?.LatestVersion;
        }
        var baseWorkflowHash = WorkflowFingerprint.Compute(workflow);

        var sessionId = $"opt-session-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var sessionRequest = new OptimizationSessionRequest(
            NodeId: node.Id,
            DatasetId: dataset.Dataset.Id,
            RequirementText: request.RequirementText,
            Ranges: ranges,
            MaxCandidates: Math.Clamp(request.MaxCandidates, 2, 64),
            ObjectiveOverride: request.Objective,
            HoldoutFraction: request.HoldoutFraction is > 0 and <= 0.5 ? request.HoldoutFraction : 0.3,
            CurrentParameters: currentParameters,
            WorkflowId: workflow.Id,
            WorkflowJson: OptimizationWorkflowSupport.SerializeWorkflow(workflow),
            SessionId: sessionId,
            ReviewPolicy: request.ReviewPolicy,
            BaseJobId: baseJobId,
            BaseJobVersion: baseJobVersion,
            BaseWorkflowHash: baseWorkflowHash,
            SplitStrategy: request.SplitStrategy,
            SplitSeed: string.IsNullOrWhiteSpace(request.SplitSeed) ? "optimization-holdout-v1" : request.SplitSeed.Trim(),
            MinCriticalDefectRecall: request.MinCriticalDefectRecall,
            MinDefectRecallByType: request.MinDefectRecallByType);
        var pending = new OptimizationSession(sessionId, OptimizationSessionStatus.Pending, sessionRequest, null, null, now, now);
        await history.SaveAsync(pending, ct);

        logger.LogInformation(
            "Optimization session {SessionId} queued by {Actor}: node={NodeId}, dataset={DatasetId}, items={Items}, candidates={Candidates}, requirement={Requirement}",
            sessionId, actor ?? "engineer", node.Id, dataset.Dataset.Id, items.Length, sessionRequest.MaxCandidates, request.RequirementText);

        _ = Task.Run(async () =>
        {
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
                var sampleRunner = new ReplayOptimizationSampleRunner(sessionId, node.Id, workflow, replay, media);
                var executor = new DatasetTrialExecutor(sampleRunner);
                var runner = new OptimizationRunner(executor, history);
                await runner.RunAsync(sessionRequest, items, linked.Token);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Optimization session {SessionId} failed unexpectedly.", sessionId);
                try
                {
                    await history.UpdateAsync(sessionId, item => item with
                    {
                        Status = OptimizationSessionStatus.Failed,
                        Error = ex.Message,
                        UpdatedAt = DateTimeOffset.UtcNow
                    }, CancellationToken.None);
                }
                catch (Exception saveError)
                {
                    logger.LogError(saveError, "Could not persist failure for optimization session {SessionId}.", sessionId);
                }
            }
        }, CancellationToken.None);

        return pending;
    }

    public async Task<OptimizationSession> GetAsync(string sessionId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) throw new ApiValidationException("sessionId is required.");
        var session = await history.GetAsync(sessionId.Trim(), ct)
            ?? throw new ApiNotFoundException($"Optimization session '{sessionId}' was not found.");
        if (session.Status is OptimizationSessionStatus.Adopting or OptimizationSessionStatus.RecoveryRequired)
        {
            using var _ = await _decisionLock.AcquireAsync(session.SessionId, ct);
            session = await history.GetAsync(session.SessionId, ct) ?? session;
            session = await Recovery.RecoverAsync(session, ct: ct);
        }
        return session;
    }

    public Task<IReadOnlyList<OptimizationSession>> ListAsync(int take, CancellationToken ct)
        => history.ListAsync(take, ct);

    public async Task<OptimizationAdoptionResult> AdoptAsync(
        string sessionId, OptimizationDecisionRequest? request, string? actor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) throw new ApiValidationException("sessionId is required.");
        var normalizedSessionId = sessionId.Trim();
        using var _ = await _decisionLock.AcquireAsync(normalizedSessionId, ct);

        var session = await history.GetAsync(normalizedSessionId, ct)
            ?? throw new ApiNotFoundException($"Optimization session '{sessionId}' was not found.");
        if (session.Status is OptimizationSessionStatus.Adopting or OptimizationSessionStatus.RecoveryRequired)
            session = await Recovery.RecoverAsync(session, request?.JobId, ct);

        var recommended = session.Report?.Recommended;
        var workflow = OptimizationWorkflowSupport.DeserializeWorkflow(session.Request.WorkflowJson);
        var patched = workflow is null || recommended is null
            ? null
            : OptimizationWorkflowSupport.WithNodeParameters(workflow, session.Request.NodeId, recommended.Values);

        if (session.Status == OptimizationSessionStatus.Adopted)
        {
            return new OptimizationAdoptionResult(session, patched, session.AdoptedJobVersion);
        }

        if (session.Status is not (OptimizationSessionStatus.AwaitingApproval or OptimizationSessionStatus.RecoveryRequired))
            throw new ApiConflictException($"Only AwaitingApproval optimization sessions can be adopted; current status is {session.Status}.");

        if (recommended is null)
            throw new ApiConflictException("Optimization session has no recommended candidate to adopt.");

        var requestedJobId = string.IsNullOrWhiteSpace(request?.JobId) ? null : request!.JobId.Trim();
        if (requestedJobId is not null && workflow is null)
            throw new ApiConflictException("会话缺少基线工作流快照，无法生成配方版本；请将推荐参数载入设计器后手动保存。");

        OptimizationWorkflowMergeResult? mergeResult = null;
        if (requestedJobId is not null)
        {
            var job = await jobs.GetAsync(requestedJobId, ct)
                ?? throw new ApiNotFoundException($"Job '{requestedJobId}' does not exist.");
            var currentSnapshot = await jobs.GetVersionAsync(requestedJobId, job.LatestVersion, ct)
                ?? throw new ApiNotFoundException($"Job '{requestedJobId}' v{job.LatestVersion} does not exist.");
            mergeResult = OptimizationWorkflowMerge.Merge(
                baseWorkflow: workflow!,
                currentWorkflow: currentSnapshot.Workflow,
                targetNodeId: session.Request.NodeId,
                suggestedParameters: recommended.Values,
                baseJobId: session.Request.BaseJobId,
                requestedJobId: requestedJobId,
                baseJobVersion: session.Request.BaseJobVersion,
                currentJobVersion: currentSnapshot.Version,
                confirmConflicts: request?.ConfirmConflicts == true,
                acknowledgeRevalidation: request?.AcknowledgeRevalidation == true);
            patched = mergeResult.MergedWorkflow;
        }

        var idempotencyKey = OptimizationAdoptionTransaction.BuildIdempotencyKey(
            session.SessionId, recommended.CandidateId, requestedJobId);

        var now = DateTimeOffset.UtcNow;
        session = await history.UpdateAsync(session.SessionId, item => item with
        {
            Status = OptimizationSessionStatus.Adopting,
            AdoptedCandidateId = recommended.CandidateId,
            AdoptedJobId = requestedJobId,
            AdoptionIdempotencyKey = idempotencyKey,
            Error = null,
            UpdatedAt = now
        }, ct);

        var tx = await _adoptionTransactions.BeginOrGetAsync(
            session.SessionId, recommended.CandidateId, requestedJobId, actor, request?.Note, ct);

        int? createdVersion = tx.CreatedJobVersion;
        try
        {
            if (requestedJobId is not null)
            {
                var notePrefix = OptimizationAdoptionTransaction.BuildVersionNotePrefix(session.SessionId, recommended.CandidateId);
                createdVersion ??= await jobs.FindVersionByNotePrefixAsync(requestedJobId, notePrefix, ct);
                if (createdVersion is null)
                {
                    var version = await jobs.AddVersionAsync(
                        requestedJobId,
                        new SaveJobVersionRequest(patched!,
                            $"{notePrefix}：{Truncate(session.Report!.Summary, 180)}"),
                        ct);
                    createdVersion = version.Version;
                }

                await _adoptionTransactions.MarkVersionCreatedAsync(idempotencyKey, createdVersion, ct);
            }

            var decidedAt = DateTimeOffset.UtcNow;
            var updated = await history.UpdateAsync(session.SessionId, item => item with
            {
                Status = OptimizationSessionStatus.Adopted,
                AdoptedCandidateId = recommended.CandidateId,
                AdoptedJobId = requestedJobId,
                AdoptedJobVersion = createdVersion,
                AdoptionIdempotencyKey = idempotencyKey,
                DecidedBy = actor,
                DecidedAt = decidedAt,
                DecisionNote = request?.Note,
                Error = null,
                UpdatedAt = decidedAt
            }, ct);

            await _adoptionTransactions.MarkCompletedAsync(idempotencyKey, createdVersion, ct);
            logger.LogInformation(
                "Optimization session {SessionId} adopted by {Actor}: candidate={CandidateId}, job={JobId}, createdVersion={Version}",
                session.SessionId, actor ?? "engineer", recommended.CandidateId, requestedJobId ?? "-", createdVersion);
            return new OptimizationAdoptionResult(updated, patched, createdVersion, mergeResult);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await _adoptionTransactions.MarkFailedAsync(idempotencyKey, ex.Message, CancellationToken.None);
            await history.UpdateAsync(session.SessionId, item => item with
            {
                Status = OptimizationSessionStatus.RecoveryRequired,
                AdoptedJobVersion = createdVersion ?? item.AdoptedJobVersion,
                Error = ex.Message,
                UpdatedAt = DateTimeOffset.UtcNow
            }, CancellationToken.None);
            throw;
        }
    }

    public async Task<OptimizationSession> RejectAsync(
        string sessionId, OptimizationDecisionRequest? request, string? actor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) throw new ApiValidationException("sessionId is required.");
        var normalizedSessionId = sessionId.Trim();
        using var _ = await _decisionLock.AcquireAsync(normalizedSessionId, ct);

        var session = await history.GetAsync(normalizedSessionId, ct)
            ?? throw new ApiNotFoundException($"Optimization session '{sessionId}' was not found.");
        if (session.Status is OptimizationSessionStatus.Adopting or OptimizationSessionStatus.RecoveryRequired)
            session = await Recovery.RecoverAsync(session, ct: ct);

        if (session.Status is not (OptimizationSessionStatus.AwaitingApproval or OptimizationSessionStatus.NoUsableCandidate))
            throw new ApiConflictException($"Optimization session '{sessionId}' cannot be rejected from status {session.Status}.");
        var now = DateTimeOffset.UtcNow;
        return await history.UpdateAsync(session.SessionId, item => item with
        {
            Status = OptimizationSessionStatus.Rejected,
            DecidedBy = actor,
            DecidedAt = now,
            DecisionNote = request?.Note,
            UpdatedAt = now
        }, ct);
    }

    private static string Truncate(string text, int max)
        => text.Length <= max ? text : text[..max] + "…";
}
