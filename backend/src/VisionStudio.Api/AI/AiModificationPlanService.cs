using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Optimization;

namespace VisionStudio.Api.AI;

/// <summary>
/// AI 修改计划编排服务（工业安全边界核心）：
/// 1) 默认只生成修改计划（CreatePlanAsync），绝不直接改写工作流/配方/设备；
/// 2) 输出结构化参数变更清单与影响范围（AiImpactAnalyzer）；
/// 3) 执行前强制经过 AiSafetyGuard（权限 + 二人审批 + 防绕过）；
/// 4) 执行前自动创建工作流版本快照（WorkflowStore.CreateVersionSnapshotAsync）；
/// 5) 执行后自动运行回归测试（AiRegressionRunner）；
/// 6) 全程记录提示词、模型版本、工具调用与最终结果（AiInvocationAuditStore）。
/// </summary>
public sealed class AiModificationPlanService(
    AiModificationPlanStore store,
    WorkflowStore workflowStore,
    AiSafetyGuard safetyGuard,
    AiRegressionRunner regressionRunner,
    AiInvocationAuditStore auditStore,
    AuditEventStore auditEvents,
    AiSuggestionStore suggestionStore,
    OptimizationSessionService optimizationSessions,
    SolutionProposalSessionService solutionSessions,
    AiCaseMemoryStore? caseMemory = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public async Task<AiModificationPlan> CreatePlanAsync(
        CreateAiModificationPlanRequest request,
        ClaimsPrincipal? user,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Title))
            throw new ApiValidationException("修改计划标题不能为空。");
        if (request.BeforeWorkflow is null || request.ProposedWorkflow is null)
            throw new ApiValidationException("必须同时提供修改前工作流 (beforeWorkflow) 与候选工作流 (proposedWorkflow)。");

        var sw = Stopwatch.StartNew();
        var (changes, impactScope) = AiImpactAnalyzer.Analyze(
            request.BeforeWorkflow,
            request.ProposedWorkflow,
            request.JobId,
            request.TouchesProduction,
            request.TouchesCalibration,
            request.TouchesDataDeletion,
            request.Reason);
        sw.Stop();

        var planId = $"ai-plan-{Guid.NewGuid():N}"[..20];
        var traceId = $"ai-trace-{Guid.NewGuid():N}"[..22];
        var now = DateTimeOffset.UtcNow;
        var actor = user?.Identity?.Name;
        var role = user?.FindFirstValue(ClaimTypes.Role);
        var workflowId = string.IsNullOrWhiteSpace(request.WorkflowId)
            ? request.ProposedWorkflow.Id
            : request.WorkflowId.Trim();
        var baseRevision = request.ExpectedRevision
            ?? await workflowStore.GetRevisionAsync(workflowId, ct).ConfigureAwait(false)
            ?? string.Empty;

        var initialStatus = impactScope.RequiresApproval
            ? AiPlanStatuses.PendingApproval
            : AiPlanStatuses.Planned;

        var summary = string.IsNullOrWhiteSpace(request.Summary)
            ? impactScope.Summary
            : request.Summary.Trim();

        var plan = new AiModificationPlan(
            PlanId: planId,
            SourceKind: string.IsNullOrWhiteSpace(request.SourceKind) ? "ManualPlan" : request.SourceKind.Trim(),
            SourceId: string.IsNullOrWhiteSpace(request.SourceId) ? null : request.SourceId.Trim(),
            Title: request.Title.Trim(),
            Summary: summary,
            Status: initialStatus,
            WorkflowId: workflowId,
            JobId: string.IsNullOrWhiteSpace(request.JobId) ? null : request.JobId.Trim(),
            DatasetId: string.IsNullOrWhiteSpace(request.DatasetId) ? null : request.DatasetId.Trim(),
            BeforeWorkflow: request.BeforeWorkflow,
            ProposedWorkflow: request.ProposedWorkflow,
            Changes: changes,
            ImpactScope: impactScope,
            RequiresApproval: impactScope.RequiresApproval,
            RequiredCriticalActionId: impactScope.RequiredCriticalActionId,
            ApprovalId: null,
            PreExecutionVersionId: null,
            PreExecutionRevision: null,
            PostExecutionRevision: null,
            RegressionResult: null,
            AuditTraceId: traceId,
            CreatedBy: actor,
            CreatedAt: now,
            BaseRevision: baseRevision);

        await store.SaveAsync(plan, ct).ConfigureAwait(false);
        VisionStudio.Engine.Diagnostics.ObservabilitySignals.RecordAiOperation(
            "create-modification-plan",
            string.IsNullOrWhiteSpace(request.ProviderId) ? "local-rules" : request.ProviderId.Trim(),
            sw.ElapsedMilliseconds,
            success: true,
            detail: $"plan={planId}");

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "create-modification-plan",
            PlanId: planId,
            SuggestionId: plan.SourceId,
            Actor: actor,
            Role: role,
            SystemPrompt: request.SystemPrompt,
            UserPrompt: request.UserPrompt,
            ProviderId: string.IsNullOrWhiteSpace(request.ProviderId) ? "local-rules" : request.ProviderId.Trim(),
            ModelVersion: string.IsNullOrWhiteSpace(request.ModelVersion) ? "deterministic-rules-v1" : request.ModelVersion.Trim(),
            IsLocalProvider: true,
            ToolCalls:
            [
                new AiToolCallRecord(
                    "AiImpactAnalyzer.Analyze",
                    $"workflow={workflowId}, changes={changes.Count}",
                    "Success",
                    sw.ElapsedMilliseconds,
                    impactScope.Summary)
            ],
            FinalStatus: initialStatus,
            FinalResultSummary: summary,
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return plan;
    }

    public Task<IReadOnlyList<AiModificationPlan>> ListAsync(int take, CancellationToken ct)
        => store.ListAsync(take, ct);

    public async Task<AiModificationPlan> GetAsync(string planId, CancellationToken ct)
        => await store.GetAsync(planId, ct).ConfigureAwait(false)
            ?? throw new ApiNotFoundException($"AI 修改计划 '{planId}' 不存在。");

    public async Task<AiModificationPlan> ExecutePlanAsync(
        string planId,
        ExecuteAiModificationPlanRequest? request,
        ClaimsPrincipal? user,
        string? approvalId,
        CancellationToken ct)
    {
        var plan = await GetAsync(planId, ct).ConfigureAwait(false);
        if (plan.Status == AiPlanStatuses.Executed)
            throw new ApiConflictException($"AI 修改计划 '{planId}' 已执行，禁止重复执行。");
        if (plan.Status == AiPlanStatuses.Rejected)
            throw new ApiConflictException($"AI 修改计划 '{planId}' 已被拒绝，无法执行。");
        if (plan.ProposedWorkflow is null)
            throw new ApiConflictException($"AI 修改计划 '{planId}' 缺少候选工作流定义。");

        // 1. 服务层防绕过守卫：权限 + 禁止服务令牌 + 二人审批校验
        var consumedApprovalId = await safetyGuard.EnsureCanExecuteAsync(plan, user, approvalId, ct).ConfigureAwait(false);

        var actor = user?.Identity?.Name ?? "unknown";
        var toolCalls = new List<AiToolCallRecord>();
        var workflowId = !string.IsNullOrWhiteSpace(plan.WorkflowId) ? plan.WorkflowId! : plan.ProposedWorkflow.Id;

        // 2. 先在候选副本上执行编译检查与离线样本验证，验证未通过绝不写入原工作流
        var swReg = Stopwatch.StartNew();
        var datasetId = !string.IsNullOrWhiteSpace(request?.DatasetId) ? request.DatasetId.Trim() : plan.DatasetId;
        var regression = await regressionRunner.RunAsync(plan.ProposedWorkflow, datasetId, ct, plan.BeforeWorkflow).ConfigureAwait(false);
        swReg.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "AiRegressionRunner.Run",
            $"workflow={workflowId}, dataset={datasetId ?? "none"}",
            regression.Status,
            swReg.ElapsedMilliseconds,
            regression.Message));

        var verificationBlocked = !regression.CompilePassed
            || regression.Status is AiRegressionStatuses.Failed
                or AiRegressionStatuses.Timeout
                or AiRegressionStatuses.Cancelled
                or AiRegressionStatuses.InsufficientEvidence;
        if (verificationBlocked)
        {
            var blockedPlan = plan with
            {
                Status = AiPlanStatuses.Failed,
                ApprovalId = consumedApprovalId ?? plan.ApprovalId,
                RegressionResult = regression,
                ExecutedBy = actor,
                ExecutedAt = DateTimeOffset.UtcNow,
                Error = regression.Message
            };
            await store.SaveAsync(blockedPlan, ct).ConfigureAwait(false);
            await UpdateAuditTraceAsync(plan.AuditTraceId, blockedPlan, toolCalls, ct).ConfigureAwait(false);
            await auditEvents.RecordSystemEventAsync(
                "ai.plan.verification_failed", "ai-plan", plan.PlanId, actor, ct: ct).ConfigureAwait(false);
            return blockedPlan;
        }

        // 3. 校验当前版本，防止在工程师审批/验证期间并发修改被静默覆盖
        var expectedRevision = request?.ExpectedRevision ?? plan.BaseRevision ?? plan.PreExecutionRevision ?? string.Empty;
        var currentRevision = await workflowStore.GetRevisionAsync(workflowId, ct).ConfigureAwait(false) ?? string.Empty;
        if (!string.Equals(expectedRevision, currentRevision, StringComparison.Ordinal))
        {
            throw new ApiConflictException(
                $"工作流 '{workflowId}' 在执行前已被其他修改更新（期望版本 '{expectedRevision}'，当前版本 '{currentRevision}'），"
                + "请重新加载最新版本并重新生成修改计划。");
        }

        // 4. 创建执行前版本快照
        var swVersion = Stopwatch.StartNew();
        var snapshot = await workflowStore.CreateVersionSnapshotAsync(
            workflowId,
            plan.BeforeWorkflow,
            trigger: "ai-pre-execution",
            planId: plan.PlanId,
            createdBy: actor,
            ct).ConfigureAwait(false);
        swVersion.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "WorkflowStore.CreateVersionSnapshot",
            $"workflow={workflowId}",
            "Success",
            swVersion.ElapsedMilliseconds,
            $"versionId={snapshot.VersionId}"));

        // 5. 携带 expectedRevision 原子落盘候选工作流并记录验证证据
        var swSave = Stopwatch.StartNew();
        var saveOutcome = await workflowStore.SaveAsync(
            workflowId, plan.ProposedWorkflow, ct, expectedRevision: expectedRevision).ConfigureAwait(false);
        swSave.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "WorkflowStore.Save",
            $"workflow={workflowId}",
            "Success",
            swSave.ElapsedMilliseconds,
            $"revision={saveOutcome.Revision}"));

        var updated = plan with
        {
            Status = AiPlanStatuses.Executed,
            ApprovalId = consumedApprovalId ?? plan.ApprovalId,
            PreExecutionVersionId = snapshot.VersionId,
            PreExecutionRevision = snapshot.RevisionSha256,
            PostExecutionRevision = saveOutcome.Revision,
            RegressionResult = regression,
            ExecutedBy = actor,
            ExecutedAt = DateTimeOffset.UtcNow,
            RolledBackBy = null,
            RolledBackAt = null
        };
        await store.SaveAsync(updated, ct).ConfigureAwait(false);

        await UpdateAuditTraceAsync(plan.AuditTraceId, updated, toolCalls, ct).ConfigureAwait(false);
        await auditEvents.RecordSystemEventAsync(
            "ai.plan.executed", "ai-plan", plan.PlanId, actor, ct: ct).ConfigureAwait(false);

        if (caseMemory is not null && updated.Status == AiPlanStatuses.Executed && regression.CompilePassed && regression.Status == AiRegressionStatuses.Passed)
        {
            var nodeTypes = plan.Changes.Select(c => c.NodeType).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var tags = plan.ImpactScope.AffectedDomains
                .Concat(plan.Changes.Select(c => c.Parameter))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            await caseMemory.RecordAsync(new AiCaseMemoryEntry(
                CaseId: $"case-{plan.PlanId}",
                Title: plan.Title,
                SymptomSummary: plan.Summary,
                NodeTypes: nodeTypes,
                WorkflowId: workflowId,
                PlanId: plan.PlanId,
                Changes: plan.Changes,
                RegressionAccuracy: regression.Accuracy,
                Tags: tags,
                ResolutionSummary: regression.Message,
                CreatedBy: actor,
                CreatedAt: DateTimeOffset.UtcNow,
                RegressionFalseNegativeRate: regression.FalseOkRate,
                RegressionFalsePositiveRate: regression.FalseNgRate,
                SampleCount: regression.TotalSamples), ct).ConfigureAwait(false);
        }

        return updated;
    }

    public async Task<AiModificationPlan> RollbackPlanAsync(
        string planId,
        RollbackAiModificationPlanRequest? request,
        ClaimsPrincipal? user,
        CancellationToken ct)
    {
        var plan = await GetAsync(planId, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(plan.PreExecutionVersionId) || string.IsNullOrWhiteSpace(plan.WorkflowId))
            throw new ApiConflictException($"AI 修改计划 '{planId}' 没有可回滚的执行前工作流版本快照。");

        var actor = user?.Identity?.Name ?? "unknown";
        await workflowStore.RestoreVersionAsync(plan.WorkflowId, plan.PreExecutionVersionId, ct).ConfigureAwait(false);
        var updated = plan with
        {
            Status = AiPlanStatuses.RolledBack,
            RolledBackBy = actor,
            RolledBackAt = DateTimeOffset.UtcNow
        };
        await store.SaveAsync(updated, ct).ConfigureAwait(false);

        await UpdateAuditTraceAsync(
            plan.AuditTraceId,
            updated,
            [new AiToolCallRecord("WorkflowStore.RestoreVersion", $"versionId={plan.PreExecutionVersionId}", "Success", 0, request?.Note)],
            ct).ConfigureAwait(false);
        await auditEvents.RecordSystemEventAsync(
            "ai.plan.rolled_back", "ai-plan", plan.PlanId, actor, ct: ct).ConfigureAwait(false);

        return updated;
    }

    private async Task UpdateAuditTraceAsync(
        string? traceId,
        AiModificationPlan plan,
        IReadOnlyList<AiToolCallRecord> newCalls,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(traceId)) return;
        var existing = await auditStore.GetAsync(traceId, ct).ConfigureAwait(false);
        if (existing is null) return;
        var mergedCalls = existing.ToolCalls.Concat(newCalls).ToArray();
        await auditStore.RecordAsync(existing with
        {
            ToolCalls = mergedCalls,
            FinalStatus = plan.Status,
            FinalResultSummary = plan.RegressionResult?.Message ?? plan.Summary,
            ApprovalId = plan.ApprovalId,
            PreExecutionVersionId = plan.PreExecutionVersionId,
            RegressionStatus = plan.RegressionResult?.Status,
            CompletedAt = DateTimeOffset.UtcNow
        }, ct).ConfigureAwait(false);
    }

    public async Task<AiModificationPlan> CreatePlanFromSuggestionAsync(
        string suggestionId,
        CreatePlanFromSuggestionRequest? request,
        ClaimsPrincipal? user,
        CancellationToken ct)
    {
        var record = await suggestionStore.GetAsync(suggestionId, ct).ConfigureAwait(false)
            ?? throw new ApiNotFoundException($"AI 建议 '{suggestionId}' 不存在。");

        WorkflowDefinition? beforeWorkflow = request?.CurrentWorkflow;
        WorkflowDefinition proposedWorkflow;

        if (string.Equals(record.Kind, "WorkflowDraft", StringComparison.OrdinalIgnoreCase))
        {
            proposedWorkflow = JsonSerializer.Deserialize<WorkflowDefinition>(record.AfterJson, JsonOptions)
                ?? throw new ApiValidationException($"建议 '{suggestionId}' 缺少有效的工作流草案。");
            beforeWorkflow ??= await workflowStore.LoadAsync(proposedWorkflow.Id, ct).ConfigureAwait(false)
                ?? new WorkflowDefinition(proposedWorkflow.Id, proposedWorkflow.Name, [], []);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(record.NodeId))
                throw new ApiValidationException($"建议 '{suggestionId}' 未关联节点，无法生成工作流修改计划。");
            if (beforeWorkflow is null && !string.IsNullOrWhiteSpace(record.WorkflowId))
                beforeWorkflow = await workflowStore.LoadAsync(record.WorkflowId, ct).ConfigureAwait(false);
            if (beforeWorkflow is null)
                throw new ApiValidationException("生成修改计划时必须提供当前工作流（currentWorkflow）或关联已保存的工作流。");

            var targetNode = beforeWorkflow.Nodes.FirstOrDefault(n => string.Equals(n.Id, record.NodeId, StringComparison.Ordinal))
                ?? throw new ApiValidationException($"当前工作流中不存在节点 '{record.NodeId}'。");

            var recommendations = JsonSerializer.Deserialize<List<JsonElement>>(record.AfterJson, JsonOptions) ?? [];
            if (recommendations.Count == 0)
                throw new ApiValidationException($"建议 '{suggestionId}' 没有可执行的参数调整项。");

            var updatedParams = targetNode.Parameters is null
                ? new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                : targetNode.Parameters.ToDictionary(p => p.Key, p => p.Value.Clone(), StringComparer.Ordinal);

            foreach (var rec in recommendations)
            {
                if (!rec.TryGetProperty("parameter", out var paramProp) || paramProp.ValueKind != JsonValueKind.String)
                    continue;
                var paramName = paramProp.GetString();
                if (string.IsNullOrWhiteSpace(paramName)) continue;
                if (!rec.TryGetProperty("recommendedValue", out var valProp)) continue;
                updatedParams[paramName] = ParseSuggestedJsonValue(valProp);
            }

            proposedWorkflow = beforeWorkflow with
            {
                Nodes = beforeWorkflow.Nodes.Select(n => string.Equals(n.Id, targetNode.Id, StringComparison.Ordinal)
                    ? n with { Parameters = updatedParams }
                    : n).ToArray()
            };
        }

        return await CreatePlanAsync(new CreateAiModificationPlanRequest(
            Title: record.Title,
            Summary: record.Summary,
            SourceKind: record.Kind,
            SourceId: record.SuggestionId,
            WorkflowId: proposedWorkflow.Id,
            JobId: request?.JobId,
            DatasetId: request?.DatasetId,
            BeforeWorkflow: beforeWorkflow,
            ProposedWorkflow: proposedWorkflow,
            Reason: record.Summary,
            ProviderId: record.ProviderId,
            ModelVersion: record.IsLocalProvider ? "local-rules" : record.ProviderId), user, ct).ConfigureAwait(false);
    }

    public async Task<AiModificationPlan> CreatePlanFromOptimizationAsync(
        string sessionId,
        CreatePlanFromOptimizationRequest? request,
        ClaimsPrincipal? user,
        CancellationToken ct)
    {
        var session = await optimizationSessions.GetAsync(sessionId, ct).ConfigureAwait(false);
        var recommended = session.Report?.Recommended
            ?? throw new ApiConflictException($"调参会话 '{sessionId}' 尚未生成推荐候选参数。");

        var beforeWorkflow = request?.CurrentWorkflow;
        if (beforeWorkflow is null && !string.IsNullOrWhiteSpace(session.Request.WorkflowJson))
        {
            beforeWorkflow = JsonSerializer.Deserialize<WorkflowDefinition>(session.Request.WorkflowJson, JsonOptions);
        }
        if (beforeWorkflow is null && !string.IsNullOrWhiteSpace(session.Request.WorkflowId))
        {
            beforeWorkflow = await workflowStore.LoadAsync(session.Request.WorkflowId, ct).ConfigureAwait(false);
        }
        if (beforeWorkflow is null)
            throw new ApiValidationException($"调参会话 '{sessionId}' 缺少基线工作流，请提供 currentWorkflow。");

        var node = beforeWorkflow.Nodes.FirstOrDefault(n => string.Equals(n.Id, session.Request.NodeId, StringComparison.OrdinalIgnoreCase))
            ?? throw new ApiValidationException($"节点 '{session.Request.NodeId}' 不在基线工作流中。");

        var updatedParams = node.Parameters is null
            ? new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            : node.Parameters.ToDictionary(p => p.Key, p => p.Value.Clone(), StringComparer.Ordinal);

        foreach (var pair in recommended.Values)
        {
            updatedParams[pair.Key] = JsonSerializer.SerializeToElement(pair.Value, JsonOptions);
        }

        var proposedWorkflow = beforeWorkflow with
        {
            Nodes = beforeWorkflow.Nodes.Select(n => string.Equals(n.Id, node.Id, StringComparison.Ordinal)
                ? n with { Parameters = updatedParams }
                : n).ToArray()
        };

        return await CreatePlanAsync(new CreateAiModificationPlanRequest(
            Title: $"自动调参应用 · {node.Id} ({recommended.CandidateId})",
            Summary: session.Report?.Summary,
            SourceKind: "OptimizationSession",
            SourceId: session.SessionId,
            WorkflowId: proposedWorkflow.Id,
            JobId: request?.JobId ?? session.Request.BaseJobId,
            DatasetId: session.Request.DatasetId,
            BeforeWorkflow: beforeWorkflow,
            ProposedWorkflow: proposedWorkflow,
            Reason: session.Request.RequirementText,
            UserPrompt: session.Request.RequirementText,
            ProviderId: "deterministic-optimizer",
            ModelVersion: "optimization-v1"), user, ct).ConfigureAwait(false);
    }

    public async Task<AiModificationPlan> CreatePlanFromSolutionAsync(
        string sessionId,
        CreatePlanFromSolutionRequest? request,
        ClaimsPrincipal? user,
        CancellationToken ct)
    {
        var session = await solutionSessions.GetAsync(sessionId, ct).ConfigureAwait(false);
        var proposedWorkflow = session.RecommendedWorkflow
            ?? throw new ApiConflictException($"方案会话 '{sessionId}' 尚未生成推荐工作流。");

        var beforeWorkflow = request?.CurrentWorkflow
            ?? await workflowStore.LoadAsync(proposedWorkflow.Id, ct).ConfigureAwait(false)
            ?? new WorkflowDefinition(proposedWorkflow.Id, proposedWorkflow.Name, [], []);

        return await CreatePlanAsync(new CreateAiModificationPlanRequest(
            Title: $"AI 方案应用 · {proposedWorkflow.Name}",
            Summary: $"基于需求生成检测方案（迭代 {session.Iterations.Count} 轮）",
            SourceKind: "SolutionProposalSession",
            SourceId: session.SessionId,
            WorkflowId: proposedWorkflow.Id,
            JobId: request?.JobId ?? session.JobId,
            DatasetId: session.DatasetId,
            BeforeWorkflow: beforeWorkflow,
            ProposedWorkflow: proposedWorkflow,
            Reason: session.Requirement,
            UserPrompt: session.Requirement,
            ProviderId: "solution-pipeline",
            ModelVersion: "solution-pipeline-v1"), user, ct).ConfigureAwait(false);
    }

    private static JsonElement ParseSuggestedJsonValue(JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.String)
            return raw.Clone();
        var text = raw.GetString()?.Trim();
        if (string.Equals(text, "true", StringComparison.OrdinalIgnoreCase))
            return JsonSerializer.SerializeToElement(true, JsonOptions);
        if (string.Equals(text, "false", StringComparison.OrdinalIgnoreCase))
            return JsonSerializer.SerializeToElement(false, JsonOptions);
        if (double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var num))
            return JsonSerializer.SerializeToElement(num, JsonOptions);
        return raw.Clone();
    }
}
