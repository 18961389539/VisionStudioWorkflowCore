using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.AI.Workflow;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Api.AI;

/// <summary>
/// LLM 约束工作流生成与局部重构服务：
/// - 若提供 CurrentWorkflow，则围绕现有拓扑进行受控重构（例如插入预处理节点、补全判定节点、调整参数或 LLM 约束生成）；
/// - 若未提供 CurrentWorkflow，则结合需求生成候选工作流；
/// - 任何 LLM 输出都必须通过 VisionWorkflowCompiler 校验，不合法时自动回退到本地确定性规则重构；
/// - 仅返回候选工作流并存证到 AiSuggestionStore（不直接改写现场工作流），可一键转为修改计划。
/// </summary>
public sealed class AiWorkflowRefactorService(
    NaturalLanguageWorkflowBuilder workflowBuilder,
    VisionWorkflowCompiler compiler,
    AiProviderRegistry providers,
    AiSuggestionStore suggestions,
    AiInvocationAuditStore auditStore)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string SystemPrompt =
        "你是工业机器视觉工作流重构专家。请根据用户指令对输入工作流 JSON 进行最小化、合法的重构，"
        + "仅返回合法的 WorkflowDefinition JSON（包含 id、name、nodes、edges），禁止使用不存在的节点类型，禁止直接触发设备动作。";

    public async Task<AiWorkflowRefactorResult> RefactorAsync(
        AiWorkflowRefactorRequest request,
        ClaimsPrincipal? user,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Instruction))
            throw new ApiValidationException("重构指令 instruction 不能为空。");

        var traceId = $"ai-trace-{Guid.NewGuid():N}"[..22];
        var suggestionId = $"ai-ref-{Guid.NewGuid():N}"[..18];
        var actor = user?.Identity?.Name;
        var role = user?.FindFirstValue(ClaimTypes.Role);
        var now = DateTimeOffset.UtcNow;
        var toolCalls = new List<AiToolCallRecord>();

        var baseline = request.CurrentWorkflow;
        var appliedOperations = new List<string>();
        WorkflowDefinition candidate;
        var providerId = "local-refactor-rules";
        var modelVersion = "workflow-refactor-v1";
        var aiUsed = false;

        // 1. 若启用 LLM 且在线，尝试约束生成并强制过编译器校验
        var client = request.UseAiModel ? providers.NarrativeClient : null;
        WorkflowDefinition? llmCandidate = null;
        if (client is not null)
        {
            using var healthTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            healthTimeout.CancelAfter(TimeSpan.FromSeconds(2));
            var health = await client.CheckHealthAsync(healthTimeout.Token).ConfigureAwait(false);
            if (health.Online)
            {
                var swLlm = Stopwatch.StartNew();
                var userPrompt = JsonSerializer.Serialize(new
                {
                    instruction = request.Instruction.Trim(),
                    cameraId = request.CameraId ?? "virtual-1",
                    currentWorkflow = baseline
                }, JsonOptions);
                var completion = await client.CompleteAsync(new AiCompletionRequest(
                    Purpose: "constrained-workflow-refactor",
                    SystemPrompt: SystemPrompt,
                    UserPrompt: userPrompt,
                    ContainsCustomerImage: false,
                    MaxOutputChars: 4000), ct).ConfigureAwait(false);
                swLlm.Stop();
                providerId = client.Descriptor.Id;
                modelVersion = client.Descriptor.Model;

                if (completion.Success && !string.IsNullOrWhiteSpace(completion.Text))
                {
                    llmCandidate = TryParseAndCompile(completion.Text, out var llmCompileError);
                    toolCalls.Add(new AiToolCallRecord(
                        "AiModelClient.CompleteAsync",
                        $"model={modelVersion}",
                        llmCandidate is not null ? "Success" : "FallbackLocal",
                        swLlm.ElapsedMilliseconds,
                        llmCandidate is not null ? "LLM 输出通过编译器校验" : $"LLM 输出未通过校验({llmCompileError})，回退本地规则"));
                    if (llmCandidate is not null)
                    {
                        aiUsed = true;
                        appliedOperations.Add($"由模型 {modelVersion} 生成并编译通过");
                    }
                }
            }
        }

        // 2. 回退或本地确定性重构
        if (llmCandidate is not null)
        {
            candidate = llmCandidate;
        }
        else if (baseline is not null)
        {
            var swLocal = Stopwatch.StartNew();
            candidate = ApplyDeterministicRefactor(baseline, request.Instruction, appliedOperations);
            swLocal.Stop();
            toolCalls.Add(new AiToolCallRecord(
                "DeterministicRefactor.Apply",
                $"workflow={baseline.Id}, ops={appliedOperations.Count}",
                "Success",
                swLocal.ElapsedMilliseconds,
                string.Join("; ", appliedOperations)));
        }
        else
        {
            var swDraft = Stopwatch.StartNew();
            var draft = workflowBuilder.Build(new WorkflowDraftRequest(
                request.Instruction,
                CameraId: request.CameraId));
            swDraft.Stop();
            candidate = draft.Workflow;
            appliedOperations.Add($"从自然语言生成 {candidate.Nodes.Count} 个节点的工作流草案");
            toolCalls.Add(new AiToolCallRecord(
                "NaturalLanguageWorkflowBuilder.Build",
                $"nodes={candidate.Nodes.Count}",
                "Success",
                swDraft.ElapsedMilliseconds));
        }

        // 3. 强制编译校验
        var validation = ValidateWorkflow(candidate);
        toolCalls.Add(new AiToolCallRecord(
            "VisionWorkflowCompiler.Compile",
            $"workflow={candidate.Id}",
            validation.Valid ? "Passed" : "Failed",
            0,
            validation.Valid ? "编译校验通过" : string.Join("; ", validation.Errors)));

        // 4. 存证到 AiSuggestionStore（可一键转为 AiModificationPlan）
        var record = new AiSuggestionRecord(
            SuggestionId: suggestionId,
            Kind: "WorkflowDraft",
            Title: $"工作流智能重构 · {candidate.Name}",
            Summary: string.Join("；", appliedOperations),
            NodeId: null,
            WorkflowId: candidate.Id,
            ProviderId: providerId,
            IsLocalProvider: !aiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            CreatedAt: now,
            Status: "Proposed",
            BeforeJson: baseline is null ? "{}" : JsonSerializer.Serialize(baseline, JsonOptions),
            AfterJson: JsonSerializer.Serialize(candidate, JsonOptions),
            EvidenceJson: JsonSerializer.Serialize(new { request.Instruction, appliedOperations, validation }, JsonOptions),
            Actor: actor);
        await suggestions.RecordAsync(record, ct).ConfigureAwait(false);

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "workflow-refactor",
            PlanId: null,
            SuggestionId: suggestionId,
            Actor: actor,
            Role: role,
            SystemPrompt: SystemPrompt,
            UserPrompt: request.Instruction,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            IsLocalProvider: !aiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            ToolCalls: toolCalls,
            FinalStatus: validation.Valid ? "Planned" : "CompileFailed",
            FinalResultSummary: string.Join("；", appliedOperations),
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new AiWorkflowRefactorResult(
            SuggestionId: suggestionId,
            CandidateWorkflow: candidate,
            Validation: validation,
            AppliedOperations: appliedOperations,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId);
    }

    private WorkflowDefinition? TryParseAndCompile(string text, out string error)
    {
        error = string.Empty;
        try
        {
            var start = text.IndexOf('{');
            var end = text.LastIndexOf('}');
            if (start < 0 || end <= start)
            {
                error = "未找到 JSON 对象";
                return null;
            }
            var json = text[start..(end + 1)];
            var wf = JsonSerializer.Deserialize<WorkflowDefinition>(json, JsonOptions);
            if (wf is null || wf.Nodes.Count == 0)
            {
                error = "反序列化工作流为空";
                return null;
            }
            compiler.Compile(wf);
            return wf;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            error = ex.Message;
            return null;
        }
    }

    private static WorkflowDefinition ApplyDeterministicRefactor(
        WorkflowDefinition baseline,
        string instruction,
        List<string> ops)
    {
        var nodes = baseline.Nodes.ToList();
        var edges = baseline.Edges.ToList();
        var lower = instruction.ToLowerInvariant();

        // 1. 若指令提及滤波/平滑/去噪且当前工作流缺少预处理滤波节点，则在采图节点后插入 image.gaussianBlur
        if ((lower.Contains("滤波") || lower.Contains("平滑") || lower.Contains("去噪") || lower.Contains("blur") || lower.Contains("filter"))
            && !nodes.Any(n => n.Type.Contains("blur", StringComparison.OrdinalIgnoreCase) || n.Type.Contains("filter", StringComparison.OrdinalIgnoreCase)))
        {
            var acqNode = nodes.FirstOrDefault(n => n.Type.StartsWith("image.acquire", StringComparison.OrdinalIgnoreCase));
            var blurId = $"blur-{Guid.NewGuid():N}"[..10];
            var blurNode = new NodeDefinition(
                Id: blurId,
                Type: "image.denoise",
                Name: "高斯滤波预处理",
                Position: null,
                Parameters: new Dictionary<string, JsonElement>());
            nodes.Add(blurNode);

            if (acqNode is not null)
            {
                var outs = edges.Where(e => string.Equals(e.SourceNodeId, acqNode.Id, StringComparison.Ordinal)).ToList();
                if (outs.Count > 0)
                {
                    foreach (var edge in outs)
                    {
                        edges.Remove(edge);
                        var isControl = string.Equals(edge.Kind, "control", StringComparison.OrdinalIgnoreCase);
                        var blurInPort = isControl ? "exec" : "image";
                        var blurOutPort = isControl ? "next" : "image";
                        edges.Add(new EdgeDefinition($"edge-{Guid.NewGuid():N}"[..12], acqNode.Id, edge.SourcePort ?? blurOutPort, blurId, blurInPort, edge.Kind));
                        edges.Add(new EdgeDefinition($"edge-{Guid.NewGuid():N}"[..12], blurId, blurOutPort, edge.TargetNodeId, edge.TargetPort ?? blurInPort, edge.Kind));
                    }
                }
                else
                {
                    edges.Add(new EdgeDefinition($"edge-{Guid.NewGuid():N}"[..12], acqNode.Id, "next", blurId, "exec", "control"));
                    edges.Add(new EdgeDefinition($"edge-{Guid.NewGuid():N}"[..12], acqNode.Id, "image", blurId, "image", "data"));
                }
            }
            ops.Add($"插入高斯滤波节点 '{blurId}' (image.gaussianBlur)");
        }

        // 2. 若指令提及判定/阈值/OK/NG 且缺少判定节点，则在末尾追加 flow.result
        if ((lower.Contains("判定") || lower.Contains("阈值") || lower.Contains("judge") || lower.Contains("ok") || lower.Contains("ng"))
            && !nodes.Any(n => n.Type.Equals("flow.result", StringComparison.OrdinalIgnoreCase) || n.Type.Contains("judge", StringComparison.OrdinalIgnoreCase)))
        {
            var tailNode = nodes.LastOrDefault(n => !edges.Any(e => string.Equals(e.SourceNodeId, n.Id, StringComparison.Ordinal))) ?? nodes.LastOrDefault();
            var judgeId = $"judge-{Guid.NewGuid():N}"[..11];
            nodes.Add(new NodeDefinition(
                Id: judgeId,
                Type: "flow.result",
                Name: "结果判定",
                Position: null,
                Parameters: new Dictionary<string, JsonElement>()));
            if (tailNode is not null)
            {
                edges.Add(new EdgeDefinition($"edge-{Guid.NewGuid():N}"[..12], tailNode.Id, "next", judgeId, "exec", "control"));
            }
            ops.Add($"追加判定节点 '{judgeId}' (flow.result)");
        }

        // 3. 若指令提及提高对比度/降低漏检，调整相关测量节点的 minContrast
        if (lower.Contains("对比度") || lower.Contains("contrast") || lower.Contains("漏检"))
        {
            for (var i = 0; i < nodes.Count; i++)
            {
                var node = nodes[i];
                if (node.Parameters is not null && node.Parameters.TryGetValue("minContrast", out var val) && val.ValueKind == JsonValueKind.Number)
                {
                    var currentVal = val.GetDouble();
                    var nextVal = Math.Max(4, Math.Round(currentVal * 0.8, 1));
                    var updatedParams = node.Parameters.ToDictionary(p => p.Key, p => p.Value.Clone(), StringComparer.Ordinal);
                    updatedParams["minContrast"] = JsonSerializer.SerializeToElement(nextVal, JsonOptions);
                    nodes[i] = node with { Parameters = updatedParams };
                    ops.Add($"调整节点 '{node.Id}' 的 minContrast: {currentVal} → {nextVal}");
                }
            }
        }

        if (ops.Count == 0)
        {
            ops.Add("已完成拓扑与参数安全检查（未命中特定规则变更，保持原工作流结构）");
        }

        return baseline with { Nodes = nodes.ToArray(), Edges = edges.ToArray() };
    }

    private WorkflowValidateResult ValidateWorkflow(WorkflowDefinition workflow)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        IReadOnlyList<string> ordered = [];
        try
        {
            var compiled = compiler.Compile(workflow);
            foreach (var w in compiled.Warnings)
                warnings.Add($"{w.Code}: {w.Message}");
            ordered = compiled.OrderedNodeIds;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            errors.Add(ex.Message);
        }
        return new WorkflowValidateResult(errors.Count == 0, errors, warnings, ordered);
    }
}
