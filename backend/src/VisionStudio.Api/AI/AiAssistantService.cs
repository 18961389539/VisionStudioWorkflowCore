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
/// - 任何 apply/undo 只改建议记录状态，不发布配方、不写设备、不触发运动。
/// </summary>
public sealed class AiAssistantService(
    AiProviderRegistry providers,
    AiSuggestionStore suggestions,
    DiagnosticNarrator narrator,
    NaturalLanguageWorkflowBuilder workflowBuilder,
    VisionWorkflowCompiler compiler,
    ILogger<AiAssistantService> logger)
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
        logger.LogInformation(
            "AI circle diagnosis recorded {SuggestionId} for node {NodeId}; provider {Provider}; severity {Severity}.",
            suggestionId, request.Input.NodeId, narrative.Source, analysis.Severity);
        return new CircleDiagnosticResponse(suggestionId, analysis, narrative);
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
        logger.LogInformation(
            "AI workflow draft recorded {SuggestionId} ({WorkflowId}); compile status {Status}.",
            draft.DraftId, draft.WorkflowId, validation.Status);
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
        var record = new AiSuggestionRecord(
            suggestionId,
            "Optimization",
            $"参数优化排名 · {request.Plan.NodeId}",
            top is null
                ? "没有可用的候选评估结果。"
                : $"首选 {top.CandidateId}，评分 {top.Score:0.###}；仅用于下一轮数据集验证排序。",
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
            record.UndoneAt)).ToArray();
    }

    public async Task<AiSuggestionRecord> GetSuggestionAsync(string suggestionId, CancellationToken cancellationToken)
    {
        var record = await suggestions.GetAsync(suggestionId, cancellationToken).ConfigureAwait(false)
            ?? throw new ApiNotFoundException($"AI 建议 '{suggestionId}' 不存在。");
        return record;
    }

    public async Task<AiSuggestionRecord> ApplySuggestionAsync(
        string suggestionId,
        string? actor,
        string? note,
        CancellationToken cancellationToken)
    {
        try
        {
            return await suggestions.ApplyAsync(suggestionId, actor, note, cancellationToken).ConfigureAwait(false);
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

    public async Task<AiSuggestionRecord> UndoSuggestionAsync(
        string suggestionId,
        string? actor,
        string? note,
        CancellationToken cancellationToken)
    {
        try
        {
            return await suggestions.UndoAsync(suggestionId, actor, note, cancellationToken).ConfigureAwait(false);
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