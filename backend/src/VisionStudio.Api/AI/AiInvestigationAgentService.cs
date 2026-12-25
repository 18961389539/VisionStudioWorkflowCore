using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Api.AI;

/// <summary>
/// 只读调查型 AI Agent：
/// - 仅注入只读查询服务（TraceabilityStore、AuditEventStore、NodeDurationStatistics、WorkflowStore）；
/// - 按步骤自主调用只读工具链（追溯统计 → 失败样本 → Run 对比 → 节点耗时瓶颈 → 审计变更）；
/// - 绝不执行任何写操作或设备控制，所有工具调用与提示词/模型版本完整记录至 AiInvocationAuditStore。
/// </summary>
public sealed class AiInvestigationAgentService(
    TraceabilityStore traces,
    AuditEventStore auditEvents,
    NodeDurationStatistics nodeDurations,
    WorkflowStore workflowStore,
    AiProviderRegistry providers,
    AiInvocationAuditStore auditStore,
    AiCaseMemoryStore? caseMemory = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string SystemPrompt =
        "你是工业机器视觉只读排查 Agent。你只能基于提供的工具观测证据分析产线良率波动、节点耗时瓶颈或运行对比差异，"
        + "禁止编造未观测到的测量值，禁止直接修改工作流、发布配方或操作设备。";

    public async Task<AiInvestigationReport> InvestigateAsync(
        AiInvestigationRequest request,
        ClaimsPrincipal? user,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Question))
            throw new ApiValidationException("排查问题 question 不能为空。");

        var investigationId = $"ai-inv-{Guid.NewGuid():N}"[..20];
        var traceId = $"ai-trace-{Guid.NewGuid():N}"[..22];
        var now = DateTimeOffset.UtcNow;
        var days = Math.Clamp(request.LookbackDays, 1, 90);
        var toolCalls = new List<AiToolCallRecord>();
        var evidences = new List<AiInvestigationEvidence>();
        var nextSteps = new List<string>();

        // Tool 1: 追溯统计
        var sw = Stopwatch.StartNew();
        var stats = await traces.StatsAsync(days, ct).ConfigureAwait(false);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "TraceabilityStore.StatsAsync",
            $"days={days}",
            "Success",
            sw.ElapsedMilliseconds,
            $"total={stats.Total}, ng={stats.Ng}, failed={stats.Errors}"));

        if (stats.Total > 0)
        {
            var ngRate = (double)stats.Ng / stats.Total;
            var severity = stats.Errors > 0 || ngRate > 0.15 ? "Warning" : "Info";
            evidences.Add(new AiInvestigationEvidence(
                "TraceStats",
                $"近 {days} 天运行统计",
                $"总运行 {stats.Total} 次：OK {stats.Ok}、NG {stats.Ng}（{ngRate:P1}）、异常失败 {stats.Errors}。",
                severity));
            if (stats.Errors > 0)
                nextSteps.Add("优先排查异常失败（Failed）记录中的首失败节点与错误信息。");
        }
        else
        {
            evidences.Add(new AiInvestigationEvidence(
                "TraceStats",
                $"近 {days} 天无运行记录",
                "当前时间窗口内没有追溯运行记录。",
                "Info"));
        }

        // Tool 2: 最近异常/NG Run 列表
        sw.Restart();
        var recentRuns = await traces.ListAsync(20, request.JobId, disposition: null, ct).ConfigureAwait(false);
        sw.Stop();
        var ngOrFailed = recentRuns.Where(r => !string.Equals(r.ExecutionStatus, "Succeeded", StringComparison.OrdinalIgnoreCase) || string.Equals(r.Disposition, "NG", StringComparison.OrdinalIgnoreCase)).Take(5).ToArray();
        toolCalls.Add(new AiToolCallRecord(
            "TraceabilityStore.ListAsync",
            $"take=20, jobId={request.JobId ?? "*"}",
            "Success",
            sw.ElapsedMilliseconds,
            $"recent={recentRuns.Count}, ngOrFailed={ngOrFailed.Length}"));

        if (ngOrFailed.Length > 0)
        {
            var topErrors = ngOrFailed
                .Select(r => $"{r.RunId}({r.Disposition}, {r.TotalDurationMs:0.0}ms{(string.IsNullOrWhiteSpace(r.Error) ? string.Empty : $", err={r.Error}")})")
                .ToArray();
            evidences.Add(new AiInvestigationEvidence(
                "RecentFailures",
                $"最近 {ngOrFailed.Length} 条 NG/异常运行",
                string.Join("；", topErrors),
                "Warning"));
        }

        // Tool 3: Run 对比（显式指定或自动选取最近 OK vs 最近 NG）
        var baselineId = request.BaselineRunId;
        var targetId = request.TargetRunId;
        if (string.IsNullOrWhiteSpace(baselineId) && string.IsNullOrWhiteSpace(targetId) && recentRuns.Count >= 2)
        {
            baselineId = recentRuns.FirstOrDefault(r => string.Equals(r.ExecutionStatus, "Succeeded", StringComparison.OrdinalIgnoreCase) && string.Equals(r.Disposition, "OK", StringComparison.OrdinalIgnoreCase))?.RunId;
            targetId = ngOrFailed.FirstOrDefault()?.RunId;
        }
        if (!string.IsNullOrWhiteSpace(baselineId) && !string.IsNullOrWhiteSpace(targetId)
            && !string.Equals(baselineId, targetId, StringComparison.Ordinal))
        {
            sw.Restart();
            var baseRun = await traces.GetAsync(baselineId, ct).ConfigureAwait(false);
            var targetRun = await traces.GetAsync(targetId, ct).ConfigureAwait(false);
            sw.Stop();
            toolCalls.Add(new AiToolCallRecord(
                "TraceabilityStore.CompareRuns",
                $"baseline={baselineId}, target={targetId}",
                baseRun is not null && targetRun is not null ? "Success" : "NotFound",
                sw.ElapsedMilliseconds));

            if (baseRun is not null && targetRun is not null)
            {
                var durationDelta = targetRun.TotalDurationMs - baseRun.TotalDurationMs;
                evidences.Add(new AiInvestigationEvidence(
                    "RunComparison",
                    $"运行对比：{baseRun.RunId} vs {targetRun.RunId}",
                    $"耗时变化 {durationDelta:+0.0;-0.0;0.0} ms（{baseRun.TotalDurationMs:0.0}ms → {targetRun.TotalDurationMs:0.0}ms）；"
                    + $"基线判定 {baseRun.Disposition}，目标判定 {targetRun.Disposition}。",
                    Math.Abs(durationDelta) > 20 || !string.Equals(targetRun.ExecutionStatus, "Succeeded", StringComparison.OrdinalIgnoreCase) ? "Warning" : "Info"));
            }
        }

        // Tool 4: 节点耗时分布与超时瓶颈
        sw.Restart();
        var durationStats = nodeDurations.Snapshot();
        sw.Stop();
        var bottlenecks = durationStats.Where(d => d.HasTimedOut || d.TimeoutTooTight).ToArray();
        toolCalls.Add(new AiToolCallRecord(
            "NodeDurationStatistics.Snapshot",
            "in-memory",
            "Success",
            sw.ElapsedMilliseconds,
            $"nodeTypes={durationStats.Count}, bottlenecks={bottlenecks.Length}"));

        foreach (var b in bottlenecks.Take(5))
        {
            evidences.Add(new AiInvestigationEvidence(
                "NodeDuration",
                $"节点耗时风险：{b.NodeType}",
                $"P95={b.P95Ms:0.0}ms，Max={b.MaxMs:0.0}ms，已配置超时={b.ConfiguredTimeoutMs?.ToString() ?? "未配置"}ms，超时次数={b.TimeoutCount}，建议超时={b.SuggestedTimeoutMs?.ToString() ?? "-"}ms。",
                b.HasTimedOut ? "Critical" : "Warning"));
            nextSteps.Add($"检查节点类型 {b.NodeType} 的 ROI 大小或将 __timeoutMs 调整至建议值 {b.SuggestedTimeoutMs ?? (int)Math.Ceiling(b.P95Ms * 1.5)}ms（通过修改计划提交）。");
        }

        // Tool 5: 近期审计变更记录
        sw.Restart();
        var recentAudits = await auditEvents.ListAsync(0, 15, username: null, action: null, ct).ConfigureAwait(false);
        sw.Stop();
        var relevantChanges = recentAudits
            .Where(a => a.Action.Contains("workflow", StringComparison.OrdinalIgnoreCase)
                || a.Action.Contains("recipe", StringComparison.OrdinalIgnoreCase)
                || a.Action.Contains("calibration", StringComparison.OrdinalIgnoreCase)
                || a.Action.Contains("ai.plan", StringComparison.OrdinalIgnoreCase))
            .Take(5)
            .ToArray();
        toolCalls.Add(new AiToolCallRecord(
            "AuditEventStore.ListAsync",
            "limit=15",
            "Success",
            sw.ElapsedMilliseconds,
            $"relevantChanges={relevantChanges.Length}"));

        if (relevantChanges.Length > 0)
        {
            evidences.Add(new AiInvestigationEvidence(
                "RecentAuditChanges",
                $"近期关键变更 ({relevantChanges.Length} 条)",
                string.Join("；", relevantChanges.Select(c => $"{c.Action} by {c.Username ?? "system"} ({c.Target ?? "-"})")),
                "Info"));
        }

        // Tool 6: 可选读取工作流拓扑
        if (!string.IsNullOrWhiteSpace(request.WorkflowId))
        {
            sw.Restart();
            var wf = await workflowStore.LoadAsync(request.WorkflowId.Trim(), ct).ConfigureAwait(false);
            sw.Stop();
            toolCalls.Add(new AiToolCallRecord(
                "WorkflowStore.LoadAsync",
                $"workflowId={request.WorkflowId.Trim()}",
                wf is null ? "NotFound" : "Success",
                sw.ElapsedMilliseconds));
            if (wf is not null)
            {
                evidences.Add(new AiInvestigationEvidence(
                    "WorkflowStructure",
                    $"工作流：{wf.Name} ({wf.Id})",
                    $"共 {wf.Nodes.Count} 个节点、{wf.Edges.Count} 条连线。",
                    "Info"));
            }
        }

        if (nextSteps.Count == 0)
            nextSteps.Add("当前未发现显著超时或变更异常；如仍需调优参数，请在参数诊断或自动调参中生成修改计划并运行数据集回归。");

        // Tool 7: 检索历史成功案例库 (Case Memory)
        if (caseMemory is not null)
        {
            sw.Restart();
            var nodeTypes = bottlenecks.Select(b => b.NodeType).ToArray();
            var matchedCases = await caseMemory.SearchAsync(request.Question, nodeTypes, take: 3, ct).ConfigureAwait(false);
            sw.Stop();
            toolCalls.Add(new AiToolCallRecord(
                "AiCaseMemoryStore.SearchAsync",
                $"query={request.Question[..Math.Min(30, request.Question.Length)]}",
                "Success",
                sw.ElapsedMilliseconds,
                $"matches={matchedCases.Count}"));

            foreach (var match in matchedCases)
            {
                evidences.Add(new AiInvestigationEvidence(
                    "CaseMemory",
                    $"历史相似案例 ({match.SimilarityScore:P0})：{match.Case.Title}",
                    $"{match.Case.ResolutionSummary}（原因：{string.Join("、", match.MatchedReasons)}）",
                    "Info"));
                nextSteps.Add($"可参考历史成功案例 [{match.Case.CaseId}]：{match.Case.Title}。");
            }
        }

        var localSummary = $"已完成 {toolCalls.Count} 项只读工具排查，收集 {evidences.Count} 条证据。";
        var localNarrative = BuildLocalNarrative(request.Question, evidences, nextSteps);

        var providerId = "local-rules";
        var modelVersion = "investigation-agent-v1";
        var aiUsed = false;
        var finalNarrative = localNarrative;

        var client = request.UseAiNarrative ? providers.NarrativeClient : null;
        if (client is not null)
        {
            using var healthTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            healthTimeout.CancelAfter(TimeSpan.FromSeconds(2));
            var health = await client.CheckHealthAsync(healthTimeout.Token).ConfigureAwait(false);
            if (health.Online)
            {
                var promptPayload = JsonSerializer.Serialize(new { request.Question, evidences, nextSteps }, JsonOptions);
                var completion = await client.CompleteAsync(new AiCompletionRequest(
                    Purpose: "read-only-investigation",
                    SystemPrompt: SystemPrompt,
                    UserPrompt: $"请根据以下只读工具排查证据用简体中文输出结构化排查结论：\n{promptPayload}",
                    ContainsCustomerImage: false,
                    MaxOutputChars: 3500), ct).ConfigureAwait(false);

                providerId = client.Descriptor.Id;
                modelVersion = client.Descriptor.Model;
                if (completion.Success && !string.IsNullOrWhiteSpace(completion.Text))
                {
                    finalNarrative = completion.Text.Trim();
                    aiUsed = true;
                }
            }
        }

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "read-only-investigation",
            PlanId: null,
            SuggestionId: null,
            Actor: user?.Identity?.Name,
            Role: user?.FindFirstValue(ClaimTypes.Role),
            SystemPrompt: SystemPrompt,
            UserPrompt: request.Question,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            IsLocalProvider: !aiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            ToolCalls: toolCalls,
            FinalStatus: "Completed",
            FinalResultSummary: localSummary,
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new AiInvestigationReport(
            InvestigationId: investigationId,
            Question: request.Question.Trim(),
            Summary: localSummary,
            Narrative: finalNarrative,
            Evidences: evidences,
            ToolCalls: toolCalls,
            RecommendedNextSteps: nextSteps,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId,
            CreatedAt: now);
    }

    private static string BuildLocalNarrative(
        string question,
        IReadOnlyList<AiInvestigationEvidence> evidences,
        IReadOnlyList<string> nextSteps)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## 排查问题：{question}");
        sb.AppendLine();
        sb.AppendLine("### 工具观测证据");
        foreach (var ev in evidences)
            sb.AppendLine($"- **[{ev.Severity}] {ev.Title}**：{ev.Detail}");
        sb.AppendLine();
        sb.AppendLine("### 下一步建议（只读排查，未做任何修改）");
        foreach (var step in nextSteps)
            sb.AppendLine($"- {step}");
        return sb.ToString().TrimEnd();
    }
}
