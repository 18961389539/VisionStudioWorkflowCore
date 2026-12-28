using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Providers;
using VisionStudio.AI.Workflow;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Media;
using VisionStudio.Api.Shadow;
using VisionStudio.Engine;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Api.AI;

public sealed record SolutionUploadedSampleRequest(
    string SampleId,
    string ExpectedDisposition,
    string? ImageRef = null,
    string? ImageBase64 = null,
    string? FileName = null,
    IReadOnlyList<string>? DefectTypes = null,
    string? ProductSerialNumber = null,
    bool HasDepthChannel = false,
    string? ProductionBatch = null,
    string? CaptureGroupId = null,
    string? ImageContentHash = null,
    string? SourceKind = null);

public sealed record StartSolutionSessionRequest(
    string Requirement,
    string? DatasetId = null,
    IReadOnlyList<SolutionUploadedSampleRequest>? Samples = null,
    string? CameraId = null,
    string? JobId = null,
    int? BaseJobVersion = null,
    double? MaxCycleTimeMs = null,
    double? AllowedRotationDeg = null,
    SolutionAcceptanceCriteria? AcceptanceCriteria = null,
    int MaxIterations = 3);

public sealed record StartSolutionShadowRequest(
    string? StationId = null,
    string? PrimaryJobId = null,
    int? PrimaryJobVersion = null,
    double ShadowBudgetMs = 250);

public sealed record ApproveSolutionRequest(
    string? JobId = null,
    string? CreateJobName = null,
    string? Note = null,
    bool AcknowledgeUnaccepted = false);

public sealed record RollbackSolutionRequest(
    string? RevisionId = null,
    string? JobId = null,
    int? TargetJobVersion = null,
    bool RollbackPublishedJob = false,
    string? Note = null);

public sealed record SolutionApprovalResult(
    SolutionProposalSession Session,
    string? JobId,
    int? CreatedJobVersion);

/// <summary>
/// AI 自动生成检测方案全流程编排服务：
/// 1) 接收自然语言需求 + OK/NG 真实样本（支持数据集导入或直接上传图像）；
/// 2) 后台执行「目标识别 → 图像质量分析 → 算法推荐 → 复合工作流生成与编译 → 参数搜索 → 独立验证 → 失败样本迭代」；
/// 3) 支持影子运行验证、人工批准落盘配方版本，以及基于完整修改记录的一键回滚。
/// </summary>
public sealed class SolutionProposalSessionService(
    SolutionProposalStore store,
    DatasetValidationStore datasets,
    OfflineReplayService replay,
    MediaLibraryService media,
    AiProviderRegistry providers,
    VisionWorkflowCompiler compiler,
    WorkflowModuleExpander modules,
    ShadowRunService shadowRun,
    JobStore jobs,
    RuntimeDependencyManifestService dependencies,
    IHostApplicationLifetime lifetime,
    ILogger<SolutionProposalSessionService> logger)
{
    private readonly string _sampleUploadRoot = Path.Combine(
        Path.GetDirectoryName(store.FilePath) ?? AppContext.BaseDirectory,
        "solution-samples");

    public async Task<SolutionProposalSession> StartSessionAsync(
        StartSolutionSessionRequest request,
        string? actor,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Requirement))
            throw new ApiValidationException("检测需求描述不能为空。");

        var (sampleInputs, imageInputs) = await ResolveSamplesAsync(request, ct).ConfigureAwait(false);
        if (sampleInputs.Count == 0)
            throw new ApiValidationException("请提供已标注数据集 (datasetId) 或上传合格/缺陷样本 (samples)。");

        var sessionId = $"solsess-{Guid.NewGuid():N}"[..20];
        var now = DateTimeOffset.UtcNow;
        var cameraId = string.IsNullOrWhiteSpace(request.CameraId) ? "virtual-1" : request.CameraId.Trim();
        var criteria = request.AcceptanceCriteria ?? new SolutionAcceptanceCriteria(
            MaxP99CycleTimeMs: request.MaxCycleTimeMs);

        var initial = new SolutionProposalSession(
            SessionId: sessionId,
            Requirement: request.Requirement.Trim(),
            DatasetId: string.IsNullOrWhiteSpace(request.DatasetId) ? null : request.DatasetId.Trim(),
            CameraId: cameraId,
            JobId: string.IsNullOrWhiteSpace(request.JobId) ? null : request.JobId.Trim(),
            BaseJobVersion: request.BaseJobVersion,
            Status: SolutionSessionStatus.Running,
            CurrentStage: "PreparingSamples",
            ProgressPercent: 5,
            ParsedRequirement: null,
            ImageQuality: null,
            AlgorithmRecommendations: [],
            AcceptanceCriteria: criteria,
            Iterations: [],
            RecommendedPlanId: null,
            RecommendedWorkflow: null,
            Revisions: [],
            CreatedAt: now,
            UpdatedAt: now);

        await store.CreateAsync(initial, ct).ConfigureAwait(false);

        _ = Task.Run(async () =>
        {
            var appCt = lifetime.ApplicationStopping;
            try
            {
                await ExecutePipelineAsync(sessionId, request, sampleInputs, imageInputs, cameraId, actor ?? "engineer", appCt)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Solution proposal session {SessionId} failed.", sessionId);
                try
                {
                    await store.UpdateAsync(sessionId, s => s with
                    {
                        Status = SolutionSessionStatus.Failed,
                        CurrentStage = "Failed",
                        Error = ex.Message,
                        UpdatedAt = DateTimeOffset.UtcNow
                    }, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception persistEx)
                {
                    logger.LogError(persistEx, "Failed to persist error for solution session {SessionId}.", sessionId);
                }
            }
        }, CancellationToken.None);

        return initial;
    }

    public async Task<SolutionProposalSession> GetAsync(string sessionId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ApiValidationException("sessionId is required.");
        return await store.GetAsync(sessionId.Trim(), ct).ConfigureAwait(false)
            ?? throw new ApiNotFoundException($"Solution proposal session '{sessionId}' was not found.");
    }

    public Task<IReadOnlyList<SolutionProposalSession>> ListAsync(int take, CancellationToken ct)
        => store.ListAsync(take, ct);

    public async Task<ShadowValidationReport> StartShadowRunAsync(
        string sessionId,
        StartSolutionShadowRequest request,
        string? actor,
        CancellationToken ct)
    {
        var session = await GetAsync(sessionId, ct).ConfigureAwait(false);
        if (session.RecommendedWorkflow is null)
            throw new ApiConflictException("当前方案尚未生成可运行的推荐工作流，无法启动影子运行。");

        ShadowExecutionGuard.ValidateReadOnlyOrThrow(session.RecommendedWorkflow);
        var stationId = ProductionRuntimeStationIds.Normalize(request.StationId);
        var shadowReport = shadowRun.StartShadow(new StartShadowRunRequest(
            StationId: stationId,
            PrimaryJobId: request.PrimaryJobId ?? session.JobId ?? "primary",
            PrimaryJobVersion: request.PrimaryJobVersion ?? session.BaseJobVersion ?? 1,
            CandidateJobId: $"ai-{session.SessionId}",
            CandidateJobVersion: session.Iterations.Count,
            CandidateWorkflow: session.RecommendedWorkflow,
            ShadowBudgetMs: (int)Math.Clamp(Math.Round(request.ShadowBudgetMs), 1, int.MaxValue)));

        var rev = new SolutionRevisionEntry(
            RevisionId: $"rev-{Guid.NewGuid():N}"[..12],
            Action: "ShadowStarted",
            Actor: actor ?? "engineer",
            Summary: $"已推送至工位 {stationId} 启动只读影子运行（ShadowSession={shadowReport.ShadowSessionId}）",
            WorkflowHash: WorkflowDiffHelper.ComputeHash(session.RecommendedWorkflow),
            WorkflowSnapshot: session.RecommendedWorkflow,
            ParameterDiffs: [],
            TopologyDiff: null,
            IterationIndex: session.Iterations.LastOrDefault()?.IterationIndex,
            CreatedJobVersion: null,
            Timestamp: DateTimeOffset.UtcNow);

        await store.UpdateAsync(session.SessionId, s => s with
        {
            Status = SolutionSessionStatus.ShadowRunning,
            CurrentStage = "ShadowRunning",
            ShadowSessionId = shadowReport.ShadowSessionId,
            ShadowStationId = stationId,
            Revisions = [.. s.Revisions, rev],
            UpdatedAt = DateTimeOffset.UtcNow
        }, ct).ConfigureAwait(false);

        return shadowReport;
    }

    public async Task<SolutionApprovalResult> ApproveAsync(
        string sessionId,
        ApproveSolutionRequest request,
        string? actor,
        CancellationToken ct)
    {
        var session = await GetAsync(sessionId, ct).ConfigureAwait(false);
        if (session.RecommendedWorkflow is null)
            throw new ApiConflictException("当前方案没有可批准的工作流。");

        var recommendedHash = WorkflowDiffHelper.ComputeHash(session.RecommendedWorkflow);
        var accepted = session.Iterations.Any(i =>
            i.Accepted
            && (session.AdoptedIterationIndex is null || i.IterationIndex == session.AdoptedIterationIndex)
            && string.Equals(
                i.WorkflowHash ?? WorkflowDiffHelper.ComputeHash(i.Workflow),
                recommendedHash,
                StringComparison.Ordinal));
        if (!accepted && !request.AcknowledgeUnaccepted)
            throw new ApiConflictException("当前方案尚未通过独立数据集验收；如需强制批准，请勾选确认人工复核 (acknowledgeUnaccepted=true)。");

        var expanded = await modules.ExpandAsync(session.RecommendedWorkflow, ct).ConfigureAwait(false);
        try
        {
            compiler.Compile(expanded.Workflow);
        }
        catch (Exception ex)
        {
            throw new ApiValidationException("工作流编译校验失败：" + ex.Message, ex);
        }

        var targetJobId = string.IsNullOrWhiteSpace(request.JobId) ? session.JobId : request.JobId.Trim();
        int? createdVersion = null;
        var note = string.IsNullOrWhiteSpace(request.Note)
            ? $"AI 自动生成检测方案 {session.SessionId} · {session.RecommendedPlanId}"
            : request.Note.Trim();

        if (!string.IsNullOrWhiteSpace(targetJobId))
        {
            var existing = await jobs.GetAsync(targetJobId, ct).ConfigureAwait(false);
            if (existing is null)
            {
                var created = await jobs.CreateAsync(new CreateJobRequest(
                    Id: targetJobId,
                    Name: request.CreateJobName ?? session.RecommendedWorkflow.Name,
                    Description: session.Requirement,
                    Workflow: session.RecommendedWorkflow,
                    Note: note), ct).ConfigureAwait(false);
                createdVersion = created.LatestVersion;
            }
            else
            {
                var snap = await jobs.AddVersionAsync(targetJobId, new SaveJobVersionRequest(
                    Workflow: session.RecommendedWorkflow,
                    Note: note), ct).ConfigureAwait(false);
                createdVersion = snap.Version;
            }
        }
        else if (!string.IsNullOrWhiteSpace(request.CreateJobName))
        {
            targetJobId = $"ai-job-{Guid.NewGuid():N}"[..16];
            var created = await jobs.CreateAsync(new CreateJobRequest(
                Id: targetJobId,
                Name: request.CreateJobName.Trim(),
                Description: session.Requirement,
                Workflow: session.RecommendedWorkflow,
                Note: note), ct).ConfigureAwait(false);
            createdVersion = created.LatestVersion;
        }

        var rev = new SolutionRevisionEntry(
            RevisionId: $"rev-{Guid.NewGuid():N}"[..12],
            Action: "Approved",
            Actor: actor ?? "engineer",
            Summary: targetJobId is not null
                ? $"人工批准方案，已生成配方 {targetJobId} v{createdVersion}（未自动发布）"
                : "人工批准方案快照",
            WorkflowHash: WorkflowDiffHelper.ComputeHash(session.RecommendedWorkflow),
            WorkflowSnapshot: session.RecommendedWorkflow,
            ParameterDiffs: [],
            TopologyDiff: null,
            IterationIndex: session.Iterations.LastOrDefault()?.IterationIndex,
            CreatedJobVersion: createdVersion,
            Timestamp: DateTimeOffset.UtcNow);

        var updated = await store.UpdateAsync(session.SessionId, s => s with
        {
            Status = SolutionSessionStatus.Approved,
            CurrentStage = "Approved",
            ProgressPercent = 100,
            JobId = targetJobId ?? s.JobId,
            AdoptedJobVersion = createdVersion ?? s.AdoptedJobVersion,
            Revisions = [.. s.Revisions, rev],
            UpdatedAt = DateTimeOffset.UtcNow
        }, ct).ConfigureAwait(false);

        return new SolutionApprovalResult(updated, targetJobId, createdVersion);
    }

    public async Task<SolutionProposalSession> RollbackAsync(
        string sessionId,
        RollbackSolutionRequest request,
        string? actor,
        CancellationToken ct)
    {
        var session = await GetAsync(sessionId, ct).ConfigureAwait(false);
        var targetRev = string.IsNullOrWhiteSpace(request.RevisionId)
            ? session.Revisions.FirstOrDefault(r => r.WorkflowSnapshot is not null)
            : session.Revisions.FirstOrDefault(r => string.Equals(r.RevisionId, request.RevisionId.Trim(), StringComparison.Ordinal));

        if (targetRev?.WorkflowSnapshot is null)
            throw new ApiNotFoundException("未找到可回滚的历史修改快照。");

        var targetJobId = string.IsNullOrWhiteSpace(request.JobId) ? session.JobId : request.JobId.Trim();
        int? rolledBackJobVersion = null;
        if (request.RollbackPublishedJob && !string.IsNullOrWhiteSpace(targetJobId) && request.TargetJobVersion is { } targetVer)
        {
            var snap = await jobs.GetVersionAsync(targetJobId, targetVer, ct).ConfigureAwait(false)
                ?? throw new ApiNotFoundException($"配方 {targetJobId} 版本 v{targetVer} 不存在。");
            var manifest = await dependencies.CaptureAsync(snap.Workflow, ct).ConfigureAwait(false);
            await jobs.PublishAsync(targetJobId, targetVer, "Rollback", manifest, ct).ConfigureAwait(false);
            rolledBackJobVersion = targetVer;
        }

        var (topoDiff, paramDiff) = WorkflowDiffHelper.ComputeDiff(session.RecommendedWorkflow, targetRev.WorkflowSnapshot);
        var rev = new SolutionRevisionEntry(
            RevisionId: $"rev-{Guid.NewGuid():N}"[..12],
            Action: "RolledBack",
            Actor: actor ?? "engineer",
            Summary: string.IsNullOrWhiteSpace(request.Note)
                ? $"回滚至历史修订 {targetRev.RevisionId}（{targetRev.Action}）"
                + (rolledBackJobVersion is { } v ? $"，并恢复配方 {targetJobId} 至 v{v}" : "")
                : request.Note.Trim(),
            WorkflowHash: WorkflowDiffHelper.ComputeHash(targetRev.WorkflowSnapshot),
            WorkflowSnapshot: targetRev.WorkflowSnapshot,
            ParameterDiffs: paramDiff,
            TopologyDiff: topoDiff,
            IterationIndex: targetRev.IterationIndex,
            CreatedJobVersion: rolledBackJobVersion,
            Timestamp: DateTimeOffset.UtcNow);

        return await store.UpdateAsync(session.SessionId, s => s with
        {
            Status = SolutionSessionStatus.RolledBack,
            CurrentStage = "RolledBack",
            RecommendedWorkflow = targetRev.WorkflowSnapshot,
            Revisions = [.. s.Revisions, rev],
            UpdatedAt = DateTimeOffset.UtcNow
        }, ct).ConfigureAwait(false);
    }

    public async Task<SolutionProposalSession> RejectAsync(
        string sessionId,
        string? note,
        string? actor,
        CancellationToken ct)
    {
        var session = await GetAsync(sessionId, ct).ConfigureAwait(false);
        var rev = new SolutionRevisionEntry(
            RevisionId: $"rev-{Guid.NewGuid():N}"[..12],
            Action: "Rejected",
            Actor: actor ?? "engineer",
            Summary: string.IsNullOrWhiteSpace(note) ? "工程师拒绝该候选方案" : note.Trim(),
            WorkflowHash: session.RecommendedWorkflow is null ? "-" : WorkflowDiffHelper.ComputeHash(session.RecommendedWorkflow),
            WorkflowSnapshot: session.RecommendedWorkflow,
            ParameterDiffs: [],
            TopologyDiff: null,
            IterationIndex: session.Iterations.LastOrDefault()?.IterationIndex,
            CreatedJobVersion: null,
            Timestamp: DateTimeOffset.UtcNow);

        return await store.UpdateAsync(session.SessionId, s => s with
        {
            Status = SolutionSessionStatus.Rejected,
            CurrentStage = "Rejected",
            Revisions = [.. s.Revisions, rev],
            UpdatedAt = DateTimeOffset.UtcNow
        }, ct).ConfigureAwait(false);
    }

    private async Task ExecutePipelineAsync(
        string sessionId,
        StartSolutionSessionRequest request,
        List<SolutionSampleInput> sampleInputs,
        List<SampleImageInput> imageInputs,
        string cameraId,
        string actor,
        CancellationToken ct)
    {
        var sampleRunner = new RealImageSolutionSampleRunner(replay, media);
        var qualityAnalyzer = new OpenCvSampleImageQualityAnalyzer();
        IReadOnlyList<string> ValidateWorkflow(WorkflowDefinition wf)
        {
            try
            {
                compiler.Compile(wf);
                return [];
            }
            catch (Exception ex)
            {
                return [ex.Message];
            }
        }

        var engine = new SolutionIterationEngine(
            sampleRunner: sampleRunner,
            qualityAnalyzer: qualityAnalyzer,
            workflowValidator: ValidateWorkflow,
            modelClient: providers.NarrativeClient);

        await store.UpdateAsync(sessionId, s => s with
        {
            CurrentStage = "AnalyzingAndOptimizing",
            ProgressPercent = 30,
            UpdatedAt = DateTimeOffset.UtcNow
        }, ct).ConfigureAwait(false);

        var report = await engine.RunAsync(new SolutionIterationRequest(
            Requirement: request.Requirement,
            Samples: sampleInputs,
            ImageInputs: imageInputs,
            CameraId: cameraId,
            MaxCycleTimeMs: request.MaxCycleTimeMs,
            AllowedRotationDeg: request.AllowedRotationDeg,
            AcceptanceCriteria: request.AcceptanceCriteria,
            MaxIterations: request.MaxIterations,
            Actor: actor), ct).ConfigureAwait(false);

        var finalStatus = report.Accepted
            ? SolutionSessionStatus.AwaitingApproval
            : SolutionSessionStatus.NeedsManualReview;

        await store.UpdateAsync(sessionId, s => s with
        {
            Status = finalStatus,
            CurrentStage = report.Accepted ? "AwaitingApproval" : "NeedsManualReview",
            ProgressPercent = 100,
            ParsedRequirement = report.ParsedRequirement,
            ImageQuality = report.ImageQuality,
            AlgorithmRecommendations = report.AlgorithmRecommendations,
            AcceptanceCriteria = report.AcceptanceCriteria,
            Iterations = report.Iterations,
            Revisions = report.Revisions,
            RecommendedPlanId = report.RecommendedPlanId,
            RecommendedWorkflow = report.RecommendedWorkflow,
            Summary = report.Summary,
            AdoptedIterationIndex = report.AdoptedIterationIndex,
            EvidenceIssues = report.EvidenceIssues,
            UpdatedAt = DateTimeOffset.UtcNow
        }, ct).ConfigureAwait(false);
    }

    private async Task<(List<SolutionSampleInput> Samples, List<SampleImageInput> Images)> ResolveSamplesAsync(
        StartSolutionSessionRequest request,
        CancellationToken ct)
    {
        var samples = new List<SolutionSampleInput>();
        var images = new List<SampleImageInput>();

        if (!string.IsNullOrWhiteSpace(request.DatasetId))
        {
            var dataset = await datasets.GetDatasetAsync(request.DatasetId.Trim(), ct).ConfigureAwait(false);
            foreach (var item in dataset.Items)
            {
                var defects = item.DefectAnnotations?
                    .Select(d => d.DefectType)
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                samples.Add(new SolutionSampleInput(
                    item.ItemId,
                    item.ExpectedDisposition,
                    ImageRef: item.SourceRef,
                    DefectTypes: defects,
                    ProductSerialNumber: item.ProductSerialNumber,
                    ProductionBatch: item.ProductionBatch,
                    CaptureGroupId: item.CaptureGroupId,
                    ImageContentHash: item.ImageContentHash,
                    SourceKind: item.SourceKind));

                string? path = null;
                if (string.Equals(item.SourceKind, "MEDIA", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(item.SourceRef))
                {
                    try { path = media.ResolveItemPath(item.SourceRef); } catch { path = null; }
                }
                images.Add(new SampleImageInput(item.ItemId, item.ExpectedDisposition, FilePath: path));
            }
        }

        if (request.Samples is { Count: > 0 })
        {
            Directory.CreateDirectory(_sampleUploadRoot);
            foreach (var s in request.Samples)
            {
                string? imageRef = s.ImageRef;
                byte[]? bytes = null;
                if (!string.IsNullOrWhiteSpace(s.ImageBase64))
                {
                    var raw = s.ImageBase64.Contains(',', StringComparison.Ordinal)
                        ? s.ImageBase64.Split(',', 2)[1]
                        : s.ImageBase64;
                    bytes = Convert.FromBase64String(raw);
                    var ext = Path.GetExtension(s.FileName ?? ".png");
                    if (string.IsNullOrWhiteSpace(ext)) ext = ".png";
                    var filePath = Path.Combine(_sampleUploadRoot, $"{Guid.NewGuid():N}{ext}");
                    await File.WriteAllBytesAsync(filePath, bytes, ct).ConfigureAwait(false);
                    imageRef = filePath;
                }

                samples.Add(new SolutionSampleInput(
                    s.SampleId,
                    s.ExpectedDisposition,
                    ImageRef: imageRef,
                    DefectTypes: s.DefectTypes,
                    ProductSerialNumber: s.ProductSerialNumber,
                    ProductionBatch: s.ProductionBatch,
                    CaptureGroupId: s.CaptureGroupId,
                    ImageContentHash: s.ImageContentHash,
                    SourceKind: s.SourceKind ?? (imageRef is null ? null : "MEDIA")));

                images.Add(new SampleImageInput(
                    s.SampleId,
                    s.ExpectedDisposition,
                    ImageBytes: bytes,
                    FilePath: imageRef is not null && File.Exists(imageRef) ? imageRef : null,
                    HasDepthChannel: s.HasDepthChannel));
            }
        }

        return (samples, images);
    }
}
