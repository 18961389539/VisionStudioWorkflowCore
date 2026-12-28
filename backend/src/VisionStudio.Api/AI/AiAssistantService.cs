using System.Security.Cryptography;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Diagnostics;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.AI.Workflow;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine.Runtime;
using VisionStudio.Optimization;

namespace VisionStudio.Api.AI;

/// <summary>
/// AI 视觉调试助手编排服务。
///
/// 安全边界（硬约束，不依赖提示词）：
/// - 诊断只接受结构化统计，不读取/上传图像；
/// - 生成工作流只返回内存文档，并强制走 VisionWorkflowCompiler；
/// - apply 只在工程师提交应用前后工作流时记录节点参数变更事务；undo 必须校验当前工作流、
///   展示恢复差异、恢复原始参数并重新编译工作流后才更新审计记录；
/// - 任何 apply/undo 都不发布配方、不写设备、不触发运动。</summary>
public sealed class AiAssistantService(
    AiProviderRegistry providers,
    AiSuggestionStore suggestions,
    DiagnosticNarrator narrator,
    NodeTuningAdvisorRegistry nodeAdvisors,
    NaturalLanguageWorkflowBuilder workflowBuilder,
    VisionWorkflowCompiler compiler,
    WorkflowStore workflowStore,
    ILogger<AiAssistantService> logger,
    IAiInvocationAuditor? auditor = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<AiStatusResult> GetStatusAsync(CancellationToken cancellationToken)
    {
        var count = await suggestions.CountAsync(cancellationToken).ConfigureAwait(false);
        return await providers.BuildStatusAsync(count, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CircleDiagnosticResponse> DiagnoseCircleAsync(
        CircleDiagnosticRequest request,
        string? actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Input is null)
            throw new ApiValidationException("Circle diagnostic input is required.");

        CircleDiagnosticAnalysis analysis;
        try
        {
            analysis = CircleTuningAdvisor.Advise(request.Input);
            analysis = analysis with
            {
                Recommendations = NodeCatalogRecommendationValidator.ClassifyAndValidateCircle(
                    analysis.NodeType, analysis.Recommendations)
            };
        }
        catch (ArgumentException exception)
        {
            throw new ApiValidationException(exception.Message, exception);
        }

        var narrative = await narrator.ComposeAsync(
            analysis, request.Input, request.UseAiNarrative, cancellationToken).ConfigureAwait(false);
        var suggestionId = $"ai-diag-{Guid.NewGuid():N}";
        var before = JsonSerializer.Serialize(new
        {
            request.Input.MinContrast,
            request.Input.Sigma,
            request.Input.RadialBand,
            request.Input.CaliperCount,
            request.Input.MaxFitOutliers,
            request.Input.FitOutlierThreshold,
            request.Input.AcceptanceMetric,
            request.Input.NominalRadius
        }, JsonOptions);
        var record = new AiSuggestionRecord(
            suggestionId,
            "Diagnostic",
            $"圆拟合参数诊断 · {request.Input.NodeId}",
            analysis.Summary,
            request.Input.NodeId,
            WorkflowId: null,
            ProviderId: narrative.Source,
            IsLocalProvider: !narrative.AiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            CreatedAt: DateTimeOffset.UtcNow,
            Status: "Proposed",
            BeforeJson: before,
            AfterJson: JsonSerializer.Serialize(analysis.Recommendations, JsonOptions),
            EvidenceJson: JsonSerializer.Serialize(analysis.Evidence, JsonOptions),
            Actor: actor);
        await suggestions.RecordAsync(record, cancellationToken).ConfigureAwait(false);
        VisionStudio.Engine.Diagnostics.ObservabilitySignals.RecordAiOperation(
            "diagnose-circle", narrative.Source, 0, success: true, detail: $"node={request.Input.NodeId};severity={analysis.Severity}");
        logger.LogInformation(
            "AI circle diagnosis recorded {SuggestionId} for node {NodeId}; provider {Provider}; severity {Severity}.",
            suggestionId, request.Input.NodeId, narrative.Source, analysis.Severity);
        return new CircleDiagnosticResponse(suggestionId, analysis, narrative);
    }

    /// <summary>通用节点诊断：按节点类型路由到 INodeTuningAdvisor 规则引擎，叙述仍只做解释。</summary>
    public async Task<NodeDiagnosisResponse> DiagnoseNodeAsync(
        NodeDiagnosisRequest request,
        string? actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Context is null) throw new ApiValidationException("Diagnosis context is required.");
        NodeDiagnosisResult result;
        NodeDiagnosisNarrative narrative;
        try
        {
            result = await nodeAdvisors.DiagnoseAsync(request.Context, cancellationToken).ConfigureAwait(false);
            result = result with
            {
                Recommendations = NodeCatalogRecommendationValidator.ClassifyAndValidate(
                    result.NodeType, result.Recommendations, request.Context.Parameters)
            };
            narrative = await narrator.ComposeNodeAsync(result, request.Context, request.UseAiNarrative, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            throw new ApiValidationException(exception.Message, exception);
        }

        var suggestionId = $"ai-node-diag-{Guid.NewGuid():N}";
        var record = new AiSuggestionRecord(
            suggestionId,
            "NodeDiagnostic",
            $"节点诊断 · {request.Context.NodeType}",
            result.Summary,
            request.Context.NodeId,
            WorkflowId: null,
            ProviderId: narrative.Source,
            IsLocalProvider: !narrative.AiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            CreatedAt: DateTimeOffset.UtcNow,
            Status: "Proposed",
            BeforeJson: JsonSerializer.Serialize(new { request.Context.NodeId, request.Context.NodeType, request.Context.Parameters, request.Context.Metrics, request.Context.Facts }, JsonOptions),
            AfterJson: JsonSerializer.Serialize(result.Recommendations, JsonOptions),
            EvidenceJson: JsonSerializer.Serialize(result, JsonOptions),
            Actor: actor);
        await suggestions.RecordAsync(record, cancellationToken).ConfigureAwait(false);
        VisionStudio.Engine.Diagnostics.ObservabilitySignals.RecordAiOperation(
            "diagnose-node", narrative.Source, 0, success: true, detail: $"node={request.Context.NodeId};type={request.Context.NodeType}");
        logger.LogInformation(
            "AI node diagnosis recorded {SuggestionId} for {NodeType} node {NodeId}; advisor {Advisor}; severity {Severity}.",
            suggestionId, request.Context.NodeType, request.Context.NodeId, result.AdvisorId, result.Severity);
        return new NodeDiagnosisResponse(suggestionId, result, narrative);
    }

    public async Task<WorkflowDraftResult> DraftWorkflowAsync(
        WorkflowDraftRequest request,
        string? actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        WorkflowDraftResult draft;
        try
        {
            draft = workflowBuilder.Build(request);
        }
        catch (ArgumentException exception)
        {
            throw new ApiValidationException(exception.Message, exception);
        }
        catch (InvalidOperationException exception)
        {
            throw new ApiValidationException(exception.Message, exception);
        }

        var validation = Validate(draft.Workflow, out var warnings);
        draft = draft with { Validation = validation };
        var record = new AiSuggestionRecord(
            draft.DraftId,
            "WorkflowDraft",
            $"AI 工作流草案 · {draft.Name}",
            $"生成 {draft.Workflow.Nodes.Count} 个节点，编译校验：{validation.Status}。",
            NodeId: null,
            WorkflowId: draft.WorkflowId,
            ProviderId: "local-template",
            IsLocalProvider: true,
            CreatedAt: DateTimeOffset.UtcNow,
            Status: "Proposed",
            BeforeJson: "{}",
            AfterJson: JsonSerializer.Serialize(draft.Workflow, JsonOptions),
            EvidenceJson: JsonSerializer.Serialize(new
            {
                draft.Steps,
                draft.Assumptions,
                draft.RequiredConfirmations,
                validation = new { validation.Status, validation.Errors, validation.Warnings }
            }, JsonOptions),
            Actor: actor,
            History: null);
        await suggestions.RecordAsync(record, cancellationToken).ConfigureAwait(false);
        if (auditor is not null)
        {
            await auditor.RecordAsync(new AiInvocationTrace(
                TraceId: $"ai-trace-{Guid.NewGuid():N}"[..22],
                Purpose: "workflow-draft",
                PlanId: null,
                SuggestionId: draft.DraftId,
                Actor: actor,
                Role: null,
                SystemPrompt: "NaturalLanguageWorkflowBuilder",
                UserPrompt: request.Requirement,
                ProviderId: "local-template",
                ModelVersion: "workflow-builder-v1",
                IsLocalProvider: true,
                ToolCalls:
                [
                    new AiToolCallRecord("NaturalLanguageWorkflowBuilder.Build", $"camera={request.CameraId}", "Success", 0, $"nodes={draft.Workflow.Nodes.Count}"),
                    new AiToolCallRecord("VisionWorkflowCompiler.Compile", $"workflow={draft.WorkflowId}", validation.Status, 0)
                ],
                FinalStatus: "Planned",
                FinalResultSummary: $"生成 {draft.Workflow.Nodes.Count} 个节点，编译校验：{validation.Status}。",
                ApprovalId: null,
                PreExecutionVersionId: null,
                RegressionStatus: null,
                CreatedAt: DateTimeOffset.UtcNow,
                CompletedAt: DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false);
        }
        logger.LogInformation(
            "AI workflow draft recorded {SuggestionId} ({WorkflowId}); compile status {Status}.",
            draft.DraftId, draft.WorkflowId, validation.Status);
        VisionStudio.Engine.Diagnostics.ObservabilitySignals.RecordAiOperation(
            "draft-workflow", "local-template", 0, success: validation.Status == "Passed", detail: $"workflow={draft.WorkflowId}");
        return draft;
    }

    public WorkflowValidateResult ValidateWorkflow(WorkflowDefinition workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        var validation = Validate(workflow, out var warnings);
        IReadOnlyList<string> ordered = [];
        if (validation.Status == "Passed")
        {
            try
            {
                ordered = compiler.Compile(workflow).OrderedNodeIds;
            }
            catch (InvalidOperationException)
            {
                // Validate 已返回失败；这里只做顺序展示，不改变结论。
            }
        }
        return new WorkflowValidateResult(
            validation.Status == "Passed",
            validation.Errors,
            warnings,
            ordered);
    }

    public OptimizationPlan PlanOptimization(OptimizationPlanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            return ParameterSearchPlanner.CreatePlan(
                request.NodeId, request.Objective, request.Parameters, request.MaxCandidates);
        }
        catch (ArgumentException exception)
        {
            throw new ApiValidationException(exception.Message, exception);
        }
    }

    public async Task<OptimizationRankResponse> RankOptimizationAsync(
        OptimizationRankRequest request,
        string? actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Plan);
        OptimizationRanking ranking;
        try
        {
            ranking = ParameterRanker.Rank(request.Plan, request.Trials ?? []);
        }
        catch (ArgumentException exception)
        {
            throw new ApiValidationException(exception.Message, exception);
        }

        var suggestionId = $"ai-opt-{Guid.NewGuid():N}";
        var top = ranking.Ranking.FirstOrDefault();
        var hasRecommendation = ranking.RecommendedCandidateId is not null
            && top is not null
            && top.EvidenceStatus == EvaluationEvidenceStatus.Valid;
        var summary = hasRecommendation
            ? $"首选 {top!.CandidateId}，评分 {top.Score:0.###}；仅用于下一轮数据集验证排序。"
            : "无可用方案：所有候选均缺少可用的验证证据或验证数据无效，不能推荐任何参数；请补充正负样本与缺陷类型覆盖的验证结果。";
        var record = new AiSuggestionRecord(
            suggestionId,
            "Optimization",
            $"参数优化排名 · {request.Plan.NodeId}",
            summary,
            request.Plan.NodeId,
            WorkflowId: null,
            ProviderId: "deterministic-optimizer",
            IsLocalProvider: true,
            CreatedAt: DateTimeOffset.UtcNow,
            Status: "Proposed",
            BeforeJson: JsonSerializer.Serialize(request.Plan, JsonOptions),
            AfterJson: JsonSerializer.Serialize(ranking, JsonOptions),
            EvidenceJson: JsonSerializer.Serialize(request.Trials ?? [], JsonOptions),
            Actor: actor);
        await suggestions.RecordAsync(record, cancellationToken).ConfigureAwait(false);
        return new OptimizationRankResponse(suggestionId, ranking);
    }

    public async Task<IReadOnlyList<AiSuggestionSummary>> ListSuggestionsAsync(
        int take,
        CancellationToken cancellationToken)
    {
        var records = await suggestions.ListAsync(take, cancellationToken).ConfigureAwait(false);
        return records.Select(record => new AiSuggestionSummary(
            record.SuggestionId,
            record.Kind,
            record.Title,
            record.Summary,
            record.NodeId,
            record.WorkflowId,
            record.ProviderId,
            record.IsLocalProvider,
            record.CreatedAt,
            record.Status,
            record.AppliedAt,
            record.UndoneAt,
            record.BeforeVersion,
            record.AfterVersion,
            record.UndoStatus,
            record.HasChangeTransaction,
            record.AppliedBy)).ToArray();
    }

    public async Task<AiSuggestionRecord> GetSuggestionAsync(string suggestionId, CancellationToken cancellationToken)
    {
        var record = await suggestions.GetAsync(suggestionId, cancellationToken).ConfigureAwait(false)
            ?? throw new ApiNotFoundException($"AI 建议 '{suggestionId}' 不存在。");
        return record;
    }

    /// <summary>
    /// 应用建议。旧调用（只传 Note）仅把状态标记为 Applied；若同时提交应用前后的工作流，
    /// 后端校验节点存在、类型一致且参数确实发生变化后，落库完整参数变更事务供撤销恢复。
    /// </summary>
    public async Task<AiSuggestionRecord> ApplySuggestionAsync(
        string suggestionId,
        string? actor,
        AiSuggestionApplyRequest? request,
        CancellationToken cancellationToken)
    {
        try
        {
            var hasWorkflowPayload = request?.BeforeWorkflow is not null || request?.AfterWorkflow is not null;
            if (!hasWorkflowPayload)
            {
                if (!string.IsNullOrWhiteSpace(request?.WorkflowId) || !string.IsNullOrWhiteSpace(request?.NodeId))
                {
                    throw new ApiValidationException(
                        "提供 workflowId/nodeId 时还必须同时提供应用前工作流（beforeWorkflow）和应用后工作流（afterWorkflow），才能记录节点参数变更事务。");
                }
                return await suggestions.ApplyAsync(suggestionId, actor, request?.Note, cancellationToken).ConfigureAwait(false);
            }

            if (request!.BeforeWorkflow is null || request.AfterWorkflow is null)
            {
                throw new ApiValidationException(
                    "必须同时提供应用前工作流（beforeWorkflow）和应用后工作流（afterWorkflow），才能记录可撤销的参数变更事务。");
            }

            var beforeWorkflow = request.BeforeWorkflow;
            var afterWorkflow = request.AfterWorkflow;
            if (string.IsNullOrWhiteSpace(beforeWorkflow.Id)
                || string.IsNullOrWhiteSpace(afterWorkflow.Id)
                || !string.Equals(beforeWorkflow.Id, afterWorkflow.Id, StringComparison.Ordinal))
            {
                throw new ApiValidationException("应用前后工作流 ID 必须一致且非空。");
            }
            if (!string.IsNullOrWhiteSpace(request.WorkflowId)
                && !string.Equals(request.WorkflowId.Trim(), afterWorkflow.Id, StringComparison.Ordinal))
            {
                throw new ApiValidationException(
                    $"请求中的工作流 ID '{request.WorkflowId}' 与实际工作流 '{afterWorkflow.Id}' 不一致。");
            }

            var current = await suggestions.GetAsync(suggestionId, cancellationToken).ConfigureAwait(false)
                ?? throw new ApiNotFoundException($"AI 建议 '{suggestionId}' 不存在。");
            if (!string.IsNullOrWhiteSpace(current.WorkflowId)
                && !string.Equals(current.WorkflowId, afterWorkflow.Id, StringComparison.Ordinal))
            {
                throw new ApiValidationException(
                    $"建议 '{suggestionId}' 属于工作流 '{current.WorkflowId}'，与提交的工作流 '{afterWorkflow.Id}' 不一致。");
            }

            var nodeId = !string.IsNullOrWhiteSpace(request.NodeId) ? request.NodeId.Trim() : current.NodeId;
            if (string.IsNullOrWhiteSpace(nodeId))
                throw new ApiValidationException("该建议未关联节点，无法记录节点参数变更事务。");
            if (!string.IsNullOrWhiteSpace(current.NodeId)
                && !string.Equals(current.NodeId, nodeId, StringComparison.Ordinal))
            {
                throw new ApiValidationException(
                    $"建议 '{suggestionId}' 关联节点为 '{current.NodeId}'，与提交节点 '{nodeId}' 不一致。");
            }

            var beforeNode = beforeWorkflow.Nodes.FirstOrDefault(node => string.Equals(node.Id, nodeId, StringComparison.Ordinal))
                ?? throw new ApiValidationException($"应用前工作流中不存在节点 '{nodeId}'。");
            var afterNode = afterWorkflow.Nodes.FirstOrDefault(node => string.Equals(node.Id, nodeId, StringComparison.Ordinal))
                ?? throw new ApiValidationException($"应用后工作流中不存在节点 '{nodeId}'。");
            if (!string.Equals(beforeNode.Type, afterNode.Type, StringComparison.Ordinal))
            {
                throw new ApiValidationException(
                    $"节点 '{nodeId}' 的类型从 '{beforeNode.Type}' 变为 '{afterNode.Type}'，不支持作为参数变更事务撤销。");
            }

            var beforeParameters = AiSuggestionParameterDiff.ToObjectElement(beforeNode.Parameters);
            var afterParameters = AiSuggestionParameterDiff.ToObjectElement(afterNode.Parameters);
            if (AiSuggestionParameterDiff.AreEquivalent(beforeParameters, afterParameters))
                throw new ApiValidationException("应用前后节点参数没有变化，不能建立撤销事务。");

            var transaction = new AiSuggestionChangeTransaction(
                afterWorkflow.Id,
                nodeId,
                beforeParameters,
                afterParameters,
                ComputeWorkflowVersion(beforeWorkflow),
                ComputeWorkflowVersion(afterWorkflow));
            return await suggestions.ApplyTransactionAsync(
                suggestionId, actor, transaction, request.Note, cancellationToken).ConfigureAwait(false);
        }
        catch (KeyNotFoundException exception)
        {
            throw new ApiNotFoundException(exception.Message, exception);
        }
        catch (InvalidOperationException exception)
        {
            throw new ApiValidationException(exception.Message, exception);
        }
    }

    /// <summary>
    /// 撤销建议。顺序固定：
    /// 1) 获取当前工作流（优先请求中的设计器正文，否则按 WorkflowId 从 WorkflowStore 加载）；
    /// 2) 检查节点仍存在；3) 检查应用后是否被人工修改；4) 生成恢复参数差异（预览）；
    /// 5) 恢复 BeforeParameters；6) 重新编译工作流；7) 更新审计记录。
    /// Preview=true 只执行检查与编译校验并返回差异，不修改记录与工作流。
    /// 没有参数事务的旧记录/工作流级建议只允许“标记已撤销”，不触碰任何参数。
    /// </summary>
    public async Task<AiSuggestionUndoResult> UndoSuggestionAsync(
        string suggestionId,
        string? actor,
        AiSuggestionUndoRequest? request,
        CancellationToken cancellationToken)
    {
        var preview = request?.Preview == true;
        var record = await suggestions.GetAsync(suggestionId, cancellationToken).ConfigureAwait(false)
            ?? throw new ApiNotFoundException($"AI 建议 '{suggestionId}' 不存在。");
        if (record.Status != "Applied")
            throw new ApiValidationException($"建议 '{suggestionId}' 当前状态为 {record.Status}，不能转换为 Undone。");

        if (!record.HasChangeTransaction)
        {
            if (preview)
            {
                return new AiSuggestionUndoResult(
                    record.SuggestionId, true, "Preview", SuggestionUndoCodes.StatusOnly,
                    "该建议没有记录节点参数变更事务，只能“标记已撤销”，不会恢复任何节点参数。",
                    NodeExists: true, HasManualEdits: false,
                    Differences: [], CompileErrors: [], CompileWarnings: [],
                    RestoredVersion: null, RestoredWorkflow: null, Suggestion: record, History: record.History);
            }
            try
            {
                var undone = await suggestions.UndoAsync(suggestionId, actor, request?.Note, cancellationToken).ConfigureAwait(false);
                return new AiSuggestionUndoResult(
                    undone.SuggestionId, false, "Undone", SuggestionUndoCodes.StatusOnly,
                    "已标记为已撤销（仅更新建议状态）；该建议没有可恢复的节点参数事务。",
                    NodeExists: false, HasManualEdits: false,
                    Differences: [], CompileErrors: [], CompileWarnings: [],
                    RestoredVersion: null, RestoredWorkflow: null, Suggestion: undone, History: undone.History);
            }
            catch (KeyNotFoundException exception)
            {
                throw new ApiNotFoundException(exception.Message, exception);
            }
            catch (InvalidOperationException exception)
            {
                throw new ApiValidationException(exception.Message, exception);
            }
        }

        var note = request?.Note;
        var workflow = request?.Workflow;
        if (workflow is null && !string.IsNullOrWhiteSpace(record.WorkflowId))
        {
            workflow = await workflowStore.LoadAsync(record.WorkflowId, cancellationToken).ConfigureAwait(false);
        }
        if (workflow is null)
        {
            // 无法获取当前工作流时直接拒绝请求：尤其不能把“只传 note”的旧式状态撤销当作成功，
            // 否则审计记录会显示已撤销而节点参数并未恢复。
            throw new ApiValidationException(
                string.IsNullOrWhiteSpace(record.WorkflowId)
                    ? "该建议未记录工作流 ID，且请求未提供当前工作流，无法恢复原始参数；不能只修改记录状态。"
                    : $"未找到工作流 '{record.WorkflowId}' 的当前正文，且请求未提供当前工作流；请先在设计器中打开该工作流并重新发起撤销。");
        }
        if (!string.IsNullOrWhiteSpace(record.WorkflowId)
            && !string.Equals(workflow.Id, record.WorkflowId, StringComparison.Ordinal))
        {
            return await BlockUndoSuggestionAsync(
                record, preview, SuggestionUndoCodes.WorkflowMismatch,
                $"当前工作流为 '{workflow.Id}'，与建议所属工作流 '{record.WorkflowId}' 不一致；请切换到对应工作流后再撤销。",
                SuggestionUndoStatuses.Conflict, nodeExists: false, hasManualEdits: false,
                differences: [], compileErrors: [], compileWarnings: [],
                actor, note, cancellationToken).ConfigureAwait(false);
        }

        // 步骤 2：节点是否仍存在。
        var node = workflow.Nodes.FirstOrDefault(item => string.Equals(item.Id, record.NodeId, StringComparison.Ordinal));
        if (node is null)
        {
            return await BlockUndoSuggestionAsync(
                record, preview, SuggestionUndoCodes.NodeMissing,
                $"节点 '{record.NodeId}' 已不存在于当前工作流，无法恢复原始参数；未修改任何参数。",
                SuggestionUndoStatuses.Conflict, nodeExists: false, hasManualEdits: false,
                differences: [], compileErrors: [], compileWarnings: [],
                actor, note, cancellationToken).ConfigureAwait(false);
        }

        // 步骤 3/4：检查人工修改，并生成当前参数 → 原始参数的恢复差异。
        var currentParameters = AiSuggestionParameterDiff.ToObjectElement(node.Parameters);
        var hasManualEdits = AiSuggestionParameterDiff.HasManualEdits(currentParameters, record.AfterParameters);
        var differences = AiSuggestionParameterDiff.BuildDifferences(
            currentParameters, record.AfterParameters, record.BeforeParameters);

        // 步骤 5：只替换目标节点的参数为应用前原始参数，其余节点、连线与人工修改保持不变。
        var restoredWorkflow = workflow with
        {
            Nodes = workflow.Nodes.Select(item => string.Equals(item.Id, node.Id, StringComparison.Ordinal)
                ? item with { Parameters = AiSuggestionParameterDiff.ToParameterDictionary(record.BeforeParameters) }
                : item).ToArray()
        };

        // 步骤 6：重新编译工作流（含参数 schema 校验），编译失败不允许撤销。
        IReadOnlyList<string> compileErrors = [];
        IReadOnlyList<string> compileWarnings = [];
        try
        {
            var compiled = compiler.Compile(restoredWorkflow);
            compileWarnings = compiled.Warnings
                .Select(warning => $"{warning.Code}: {warning.Message}{(warning.NodeId is null ? string.Empty : $" (node {warning.NodeId})")}")
                .ToArray();
        }
        catch (InvalidOperationException exception)
        {
            compileErrors = [exception.Message];
        }
        if (compileErrors.Count > 0)
        {
            return await BlockUndoSuggestionAsync(
                record, preview, SuggestionUndoCodes.CompileFailed,
                $"恢复原始参数后工作流重新编译失败：{string.Join("；", compileErrors)}",
                SuggestionUndoStatuses.Failed, nodeExists: true, hasManualEdits,
                differences, compileErrors, compileWarnings,
                actor, note, cancellationToken).ConfigureAwait(false);
        }

        var restoredVersion = ComputeWorkflowVersion(restoredWorkflow);
        if (preview)
        {
            var message = hasManualEdits
                ? "检测到应用后节点参数被人工修改；确认撤销将覆盖这些人工修改并恢复原始参数（恢复后的工作流已通过重新编译校验）。"
                : "已生成恢复参数差异并完成重新编译校验；确认后将恢复原始参数并更新审计记录。";
            return new AiSuggestionUndoResult(
                record.SuggestionId, true, "Preview", SuggestionUndoCodes.PreviewReady,
                message, NodeExists: true, hasManualEdits, differences,
                CompileErrors: [], compileWarnings, restoredVersion, restoredWorkflow,
                Suggestion: record, History: record.History);
        }

        // 人工修改必须由工程师显式确认覆盖，避免撤销悄悄抹掉人的修改。
        if (hasManualEdits && request?.ConfirmManualEdits != true)
        {
            return await BlockUndoSuggestionAsync(
                record, false, SuggestionUndoCodes.ManualEdits,
                "应用后节点参数已被人工修改；必须明确确认覆盖这些人工修改后才能恢复原始参数。",
                SuggestionUndoStatuses.Conflict, nodeExists: true, hasManualEdits,
                differences, compileErrors: [], compileWarnings,
                actor, note, cancellationToken).ConfigureAwait(false);
        }

        // 步骤 7：更新审计记录（绑定恢复后的状态与历史）。
        AiSuggestionRecord updated;
        try
        {
            updated = await suggestions.CompleteUndoAsync(
                record.SuggestionId, actor, note,
                "已恢复应用前的节点原始参数，并重新编译工作流通过。", cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException exception)
        {
            throw new ApiValidationException(exception.Message, exception);
        }
        return new AiSuggestionUndoResult(
            updated.SuggestionId, false, "Undone", SuggestionUndoCodes.ParameterRestored,
            "已恢复原始参数，工作流重新编译通过，审计记录已更新。",
            NodeExists: true, hasManualEdits, differences,
            CompileErrors: [], compileWarnings, restoredVersion, restoredWorkflow,
            Suggestion: updated, History: updated.History);
    }

    private async Task<AiSuggestionUndoResult> BlockUndoSuggestionAsync(
        AiSuggestionRecord record,
        bool preview,
        string code,
        string message,
        string undoStatus,
        bool nodeExists,
        bool hasManualEdits,
        IReadOnlyList<AiSuggestionParameterDifference> differences,
        IReadOnlyList<string> compileErrors,
        IReadOnlyList<string> compileWarnings,
        string? actor,
        string? note,
        CancellationToken cancellationToken)
    {
        var current = record;
        if (!preview)
        {
            try
            {
                current = await suggestions.RecordUndoBlockedAsync(
                    record.SuggestionId, undoStatus, message, actor, note, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                // 状态被并发请求改变（例如已被撤销/拒绝）：不覆盖较新的审计状态，返回存储中的最新记录。
                current = await suggestions.GetAsync(record.SuggestionId, cancellationToken).ConfigureAwait(false) ?? record;
            }
            catch (KeyNotFoundException exception)
            {
                throw new ApiNotFoundException(exception.Message, exception);
            }
        }
        return new AiSuggestionUndoResult(
            record.SuggestionId, preview, "Blocked", code, message,
            nodeExists, hasManualEdits, differences, compileErrors, compileWarnings,
            RestoredVersion: null, RestoredWorkflow: null, Suggestion: current, History: current.History);
    }

    private static string ComputeWorkflowVersion(WorkflowDefinition workflow)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            workflow with { SchemaVersion = WorkflowDocumentSchema.CurrentVersion }, JsonOptions);
        return Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
    }

    public async Task<AiSuggestionRecord> RejectSuggestionAsync(
        string suggestionId,
        string? actor,
        string? note,
        CancellationToken cancellationToken)
    {
        try
        {
            return await suggestions.RejectAsync(suggestionId, actor, note, cancellationToken).ConfigureAwait(false);
        }
        catch (KeyNotFoundException exception)
        {
            throw new ApiNotFoundException(exception.Message, exception);
        }
        catch (InvalidOperationException exception)
        {
            throw new ApiValidationException(exception.Message, exception);
        }
    }

    private WorkflowDraftValidation Validate(WorkflowDefinition workflow, out IReadOnlyList<string> warnings)
    {
        try
        {
            var compiled = compiler.Compile(workflow);
            warnings = compiled.Warnings
                .Select(warning => $"{warning.Code}: {warning.Message}{(warning.NodeId is null ? string.Empty : $" (node {warning.NodeId})")}")
                .ToArray();
            return new WorkflowDraftValidation("Passed", [], warnings);
        }
        catch (InvalidOperationException exception)
        {
            warnings = [];
            return new WorkflowDraftValidation("Failed", [exception.Message], warnings);
        }
    }
}