using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Operations;
using VisionStudio.Engine.Reporting;

namespace VisionStudio.Api.AI;

public sealed record AcceptanceSummaryAiRequest(
    string? ReportId = null,
    GenerateAcceptanceReportRequest? GenerateRequest = null,
    bool UseAiNarrative = false);

public sealed record AcceptanceSummaryAiResponse(
    string EvaluationId,
    string ReportId,
    string ReportType,
    string ProjectName,
    string CustomerName,
    string EquipmentCode,
    string Conclusion,
    double? PassRatePercent,
    int TotalValidatedSamples,
    double? DetectionAccuracy,
    double? FalsePositiveRate,
    double? FalseNegativeRate,
    bool MeetsTakt,
    double TaktP95Ms,
    double TargetTaktMs,
    double? UptimePercent,
    IReadOnlyList<string> Blockers,
    IReadOnlyList<string> RemainingRisks,
    string CustomerSummary,
    string Narrative,
    string ProviderId,
    string ModelVersion,
    bool AiUsed,
    string AuditTraceId,
    DateTimeOffset CreatedAt);

public sealed record BenchmarkExplainAiRequest(
    string? PluginId = null,
    int MaxRuns = 20,
    bool UseAiNarrative = false);

public sealed record BenchmarkPluginFinding(
    string PluginId,
    string RunId,
    string PluginVersion,
    string Status,
    string? RegressionStatus,
    double? BestP95Ms,
    double? BestThroughputPerSecond,
    long? ObservedWorkingSetBytes,
    double MaxFailureRate,
    bool HasLatencyRegression,
    bool HasMemoryRegression,
    bool HasHighFailureRate,
    IReadOnlyList<string> Issues,
    IReadOnlyList<string> Recommendations);

public sealed record BenchmarkExplainAiResponse(
    string EvaluationId,
    string? PluginId,
    int EvaluatedRunCount,
    int DegradedPluginCount,
    int HighFailurePluginCount,
    IReadOnlyList<BenchmarkPluginFinding> Findings,
    IReadOnlyList<string> OptimizationSuggestions,
    string Summary,
    string Narrative,
    string ProviderId,
    string ModelVersion,
    bool AiUsed,
    string AuditTraceId,
    DateTimeOffset CreatedAt);

/// <summary>
/// 验收报告与插件性能基准只读 AI 解读服务：
/// - 提炼 FAT/SAT 客户可读验收结论、通过率与遗留风险项；
/// - 识别插件性能基准中的耗时/内存退化或失败率偏高插件并给出优化建议；
/// - 全程只读，所有调用完整写入 AiInvocationAuditStore。
/// </summary>
public sealed class AcceptanceBenchmarkAiService(
    AcceptanceReportService acceptanceReports,
    PluginBenchmarkStore benchmarks,
    AiProviderRegistry providers,
    AiInvocationAuditStore auditStore)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string AcceptanceSystemPrompt =
        "你是工业机器视觉 FAT/SAT 客户验收报告只读解读助手。请基于提供的验收指标、阻断项与遗留风险，"
        + "用简体中文提炼面向客户与工程团队的验收结论，禁止篡改验收结论或隐瞒阻断项。";

    private const string BenchmarkSystemPrompt =
        "你是工业机器视觉插件性能基准只读分析助手。请基于提供的插件基准运行结果与回归门禁数据，"
        + "用简体中文指出耗时/内存退化与失败率偏高的插件并给出可执行优化建议。";

    public async Task<AcceptanceSummaryAiResponse> SummarizeAcceptanceAsync(
        AcceptanceSummaryAiRequest request,
        ClaimsPrincipal? user,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ReportId) && request.GenerateRequest is null)
            throw new ApiValidationException("Either ReportId or GenerateRequest is required.");

        var evaluationId = $"acc-ai-{Guid.NewGuid():N}"[..20];
        var traceId = $"ai-acc-{Guid.NewGuid():N}"[..22];
        var now = DateTimeOffset.UtcNow;
        var toolCalls = new List<AiToolCallRecord>();

        AcceptanceReport report;
        var sw = Stopwatch.StartNew();
        if (request.GenerateRequest is not null)
        {
            var preparedBy = user?.Identity?.Name ?? "ai-acceptance-advisor";
            report = await acceptanceReports.GenerateAsync(request.GenerateRequest, preparedBy, ct).ConfigureAwait(false);
            sw.Stop();
            toolCalls.Add(new AiToolCallRecord(
                "AcceptanceReportService.GenerateAsync",
                $"project={request.GenerateRequest.ProjectName}, type={request.GenerateRequest.ReportType}",
                "Success",
                sw.ElapsedMilliseconds,
                $"reportId={report.Project.ReportId}, conclusion={report.SignOff.Conclusion}"));
        }
        else
        {
            var reportId = request.ReportId!.Trim();
            report = acceptanceReports.Get(reportId);
            sw.Stop();
            toolCalls.Add(new AiToolCallRecord(
                "AcceptanceReportService.Get",
                $"reportId={reportId}",
                "Success",
                sw.ElapsedMilliseconds,
                $"conclusion={report.SignOff.Conclusion}"));
        }

        double? passRatePercent = report.QualityRates.DetectionAccuracy is { } accuracy
            ? Math.Round(accuracy * 100.0, 2)
            : report.Stability.UptimePercent is { } uptime
                ? Math.Round(uptime, 2)
                : null;

        var blockers = report.Evidence?.Blockers ?? [];
        var remainingRisks = CollectRemainingRisks(report);
        var customerSummary = BuildAcceptanceCustomerSummary(report, passRatePercent, blockers, remainingRisks);
        var localNarrative = BuildAcceptanceNarrative(customerSummary, blockers, remainingRisks);

        var providerId = "local-rules";
        var modelVersion = "acceptance-summary-v1";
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
                var payload = JsonSerializer.Serialize(new
                {
                    reportId = report.Project.ReportId,
                    reportType = report.Project.ReportType,
                    project = report.Project.ProjectName,
                    customer = report.Project.CustomerName,
                    conclusion = report.SignOff.Conclusion,
                    passRatePercent,
                    taktP95Ms = report.Takt.P95Ms,
                    targetTaktMs = report.Takt.TargetTaktMs,
                    meetsTakt = report.Takt.MeetsTakt,
                    uptimePercent = report.Stability.UptimePercent,
                    blockers,
                    remainingRisks
                }, JsonOptions);

                var completion = await client.CompleteAsync(new AiCompletionRequest(
                    Purpose: "acceptance-report-summarize",
                    SystemPrompt: AcceptanceSystemPrompt,
                    UserPrompt: $"请根据以下 {report.Project.ReportType} 验收报告数据生成面向客户的验收解读：\n{payload}",
                    ContainsCustomerImage: false,
                    MaxOutputChars: 2500), ct).ConfigureAwait(false);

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
            Purpose: "acceptance-report-summarize",
            PlanId: null,
            SuggestionId: null,
            Actor: user?.Identity?.Name,
            Role: user?.FindFirstValue(ClaimTypes.Role),
            SystemPrompt: AcceptanceSystemPrompt,
            UserPrompt: $"reportId={report.Project.ReportId}, type={report.Project.ReportType}, conclusion={report.SignOff.Conclusion}",
            ProviderId: providerId,
            ModelVersion: modelVersion,
            IsLocalProvider: !aiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            ToolCalls: toolCalls,
            FinalStatus: "Completed",
            FinalResultSummary: customerSummary,
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new AcceptanceSummaryAiResponse(
            EvaluationId: evaluationId,
            ReportId: report.Project.ReportId,
            ReportType: report.Project.ReportType,
            ProjectName: report.Project.ProjectName,
            CustomerName: report.Project.CustomerName,
            EquipmentCode: report.Project.EquipmentCode,
            Conclusion: report.SignOff.Conclusion,
            PassRatePercent: passRatePercent,
            TotalValidatedSamples: report.QualityRates.TotalValidated,
            DetectionAccuracy: report.QualityRates.DetectionAccuracy,
            FalsePositiveRate: report.QualityRates.FalsePositiveRate,
            FalseNegativeRate: report.QualityRates.FalseNegativeRate,
            MeetsTakt: report.Takt.MeetsTakt,
            TaktP95Ms: report.Takt.P95Ms,
            TargetTaktMs: report.Takt.TargetTaktMs,
            UptimePercent: report.Stability.UptimePercent,
            Blockers: blockers,
            RemainingRisks: remainingRisks,
            CustomerSummary: customerSummary,
            Narrative: finalNarrative,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId,
            CreatedAt: now);
    }

    public async Task<BenchmarkExplainAiResponse> ExplainBenchmarksAsync(
        BenchmarkExplainAiRequest request,
        ClaimsPrincipal? user,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var evaluationId = $"bench-ai-{Guid.NewGuid():N}"[..20];
        var traceId = $"ai-bench-{Guid.NewGuid():N}"[..22];
        var now = DateTimeOffset.UtcNow;
        var pluginFilter = string.IsNullOrWhiteSpace(request.PluginId) ? null : request.PluginId.Trim();
        var maxRuns = Math.Clamp(request.MaxRuns, 1, 100);
        var toolCalls = new List<AiToolCallRecord>();

        var sw = Stopwatch.StartNew();
        var allRuns = await benchmarks.ListAsync(pluginFilter, ct).ConfigureAwait(false);
        var runs = allRuns.Take(maxRuns).ToArray();
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "PluginBenchmarkStore.ListAsync",
            $"pluginId={pluginFilter ?? "*"}, maxRuns={maxRuns}",
            "Success",
            sw.ElapsedMilliseconds,
            $"returnedRuns={runs.Length}"));

        var findings = new List<BenchmarkPluginFinding>();
        var optimizationSuggestions = new List<string>();

        foreach (var pluginGroup in runs.GroupBy(r => r.PluginId, StringComparer.OrdinalIgnoreCase))
        {
            var orderedRuns = pluginGroup
                .OrderByDescending(r => r.StartedAt)
                .ToArray();
            var latest = orderedRuns[0];
            var previousCompleted = orderedRuns
                .Skip(1)
                .FirstOrDefault(r => string.Equals(r.Status, "Completed", StringComparison.OrdinalIgnoreCase)
                                     && r.Results is { Count: > 0 });

            var poolResults = latest.Results ?? [];
            var bestP95 = poolResults.Count > 0 ? poolResults.Min(p => p.WorkflowDuration.P95Ms) : (double?)null;
            var bestThroughput = poolResults.Count > 0 ? poolResults.Max(p => p.ThroughputPerSecond) : (double?)null;
            var maxWorkingSet = poolResults.Count > 0 ? poolResults.Max(p => p.ObservedWorkingSetBytes) : (long?)null;
            var maxFailureRate = poolResults.Count > 0 ? poolResults.Max(p => p.FailureRate) : 0.0;

            var gate = latest.RegressionGate;
            var hasLatencyRegression = gate is not null
                && ((gate.P95DeltaPercent is { } p95d && p95d > latest.RegressionPolicy.MaximumP95RegressionPercent)
                    || (gate.P99DeltaPercent is { } p99d && p99d > latest.RegressionPolicy.MaximumP99RegressionPercent)
                    || (gate.ThroughputRatio is { } tr && tr < latest.RegressionPolicy.MinimumThroughputRatio));

            var hasMemoryRegression = gate is not null
                && gate.WorkingSetDeltaPercent is { } memd
                && memd > latest.RegressionPolicy.MaximumWorkingSetRegressionPercent;

            // 若未携带 RegressionGate，尝试与同插件上一条已完成基准做历史对比
            if (gate is null && previousCompleted?.Results is { Count: > 0 } prevResults && poolResults.Count > 0)
            {
                var prevBestP95 = prevResults.Min(p => p.WorkflowDuration.P95Ms);
                var prevMaxMem = prevResults.Max(p => p.ObservedWorkingSetBytes);
                if (prevBestP95 > 0 && bestP95.HasValue && (bestP95.Value - prevBestP95) / prevBestP95 * 100.0 > latest.RegressionPolicy.MaximumP95RegressionPercent)
                    hasLatencyRegression = true;
                if (prevMaxMem > 0 && maxWorkingSet.HasValue && (maxWorkingSet.Value - prevMaxMem) / (double)prevMaxMem * 100.0 > latest.RegressionPolicy.MaximumWorkingSetRegressionPercent)
                    hasMemoryRegression = true;
            }

            var hasHighFailureRate = string.Equals(latest.Status, "Failed", StringComparison.OrdinalIgnoreCase)
                                     || maxFailureRate > latest.RegressionPolicy.MaximumFailureRate;

            var issues = new List<string>();
            var recs = new List<string>();

            if (hasLatencyRegression)
            {
                var p95DeltaText = gate?.P95DeltaPercent is { } d ? $"P95 变化 {d:+0.0;-0.0;0.0}%" : $"当前最佳 P95={bestP95:F1}ms";
                issues.Add($"检测到耗时/吞吐退化（{p95DeltaText}）。");
                var dominantStage = poolResults
                    .Select(p => p.WorkerPerformance.DominantStage)
                    .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
                recs.Add(dominantStage is not null
                    ? $"优先排查 Worker 性能瓶颈阶段 '{dominantStage}'，并评估调整并发池大小（建议池大小={latest.Recommendation?.RecommendedPoolSize ?? 1}）。"
                    : $"检查算子执行耗时与 IPC 队列等待，参考建议池大小={latest.Recommendation?.RecommendedPoolSize ?? 1}。");
            }

            if (hasMemoryRegression)
            {
                var memText = gate?.WorkingSetDeltaPercent is { } m
                    ? $"工作集内存增长 {m:+0.0;-0.0;0.0}%"
                    : $"当前峰值工作集 {FormatMb(maxWorkingSet ?? 0)}";
                issues.Add($"检测到内存占用退化（{memText}）。");
                recs.Add("排查插件原生内存/图像缓冲池未释放或大对象频繁分配问题，必要时限制 Worker 池大小。");
            }

            if (hasHighFailureRate)
            {
                issues.Add($"运行失败率偏高（状态={latest.Status}，最高失败率={maxFailureRate:P2}{(string.IsNullOrWhiteSpace(latest.Error) ? "" : $"，错误={latest.Error}")}）。");
                recs.Add("优先修复 Worker 执行异常与超时错误，在失败率清零前勿扩大并发池。");
            }

            if (gate?.Reasons is { Count: > 0 })
            {
                foreach (var reason in gate.Reasons)
                {
                    if (!issues.Contains(reason, StringComparer.Ordinal))
                        issues.Add(reason);
                }
            }

            if (issues.Count == 0 && latest.Recommendation is not null)
                recs.Add(latest.Recommendation.Reason);

            findings.Add(new BenchmarkPluginFinding(
                PluginId: latest.PluginId,
                RunId: latest.RunId,
                PluginVersion: latest.PluginVersion,
                Status: latest.Status,
                RegressionStatus: gate?.Status,
                BestP95Ms: bestP95 is { } p95 ? Math.Round(p95, 2) : null,
                BestThroughputPerSecond: bestThroughput is { } tp ? Math.Round(tp, 2) : null,
                ObservedWorkingSetBytes: maxWorkingSet,
                MaxFailureRate: Math.Round(maxFailureRate, 4),
                HasLatencyRegression: hasLatencyRegression,
                HasMemoryRegression: hasMemoryRegression,
                HasHighFailureRate: hasHighFailureRate,
                Issues: issues,
                Recommendations: recs));

            foreach (var r in recs)
            {
                var line = $"[{latest.PluginId}] {r}";
                if (!optimizationSuggestions.Contains(line, StringComparer.Ordinal))
                    optimizationSuggestions.Add(line);
            }
        }

        var degradedCount = findings.Count(f => f.HasLatencyRegression || f.HasMemoryRegression);
        var highFailureCount = findings.Count(f => f.HasHighFailureRate);

        if (findings.Count == 0)
            optimizationSuggestions.Add("暂无插件性能基准记录，请先在验证集上运行插件基准测试。");

        var summary = $"共分析 {runs.Length} 条插件基准记录（覆盖 {findings.Count} 个插件），"
                    + $"识别耗时/内存退化插件 {degradedCount} 个，失败率偏高插件 {highFailureCount} 个。";
        var localNarrative = BuildBenchmarkNarrative(summary, findings, optimizationSuggestions);

        var providerId = "local-rules";
        var modelVersion = "benchmark-explain-v1";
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
                var payload = JsonSerializer.Serialize(new
                {
                    pluginFilter,
                    evaluatedRunCount = runs.Length,
                    degradedCount,
                    highFailureCount,
                    findings = findings.Take(10),
                    optimizationSuggestions = optimizationSuggestions.Take(10)
                }, JsonOptions);

                var completion = await client.CompleteAsync(new AiCompletionRequest(
                    Purpose: "plugin-benchmark-explain",
                    SystemPrompt: BenchmarkSystemPrompt,
                    UserPrompt: $"请根据以下插件性能基准分析结果生成优化建议：\n{payload}",
                    ContainsCustomerImage: false,
                    MaxOutputChars: 2500), ct).ConfigureAwait(false);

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
            Purpose: "plugin-benchmark-explain",
            PlanId: null,
            SuggestionId: null,
            Actor: user?.Identity?.Name,
            Role: user?.FindFirstValue(ClaimTypes.Role),
            SystemPrompt: BenchmarkSystemPrompt,
            UserPrompt: $"pluginId={pluginFilter ?? "*"}, maxRuns={maxRuns}, runs={runs.Length}",
            ProviderId: providerId,
            ModelVersion: modelVersion,
            IsLocalProvider: !aiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            ToolCalls: toolCalls,
            FinalStatus: "Completed",
            FinalResultSummary: summary,
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new BenchmarkExplainAiResponse(
            EvaluationId: evaluationId,
            PluginId: pluginFilter,
            EvaluatedRunCount: runs.Length,
            DegradedPluginCount: degradedCount,
            HighFailurePluginCount: highFailureCount,
            Findings: findings,
            OptimizationSuggestions: optimizationSuggestions,
            Summary: summary,
            Narrative: finalNarrative,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId,
            CreatedAt: now);
    }

    private static IReadOnlyList<string> CollectRemainingRisks(AcceptanceReport report)
    {
        var risks = new List<string>();
        if (report.Evidence?.Issues is { Count: > 0 })
            risks.AddRange(report.Evidence.Issues);

        if (report.SignOff.Conditions is { Count: > 0 })
            risks.AddRange(report.SignOff.Conditions);

        if (!report.Takt.MeetsTakt)
            risks.Add($"节拍未达标：P95={report.Takt.P95Ms:F1}ms，高于目标节拍 {report.Takt.TargetTaktMs:F1}ms。");

        if (report.QualityRates.FalseNegativeRate is { } fnr && fnr > 0)
            risks.Add($"存在漏检风险：漏检率 {fnr:P2}（{report.QualityRates.FalseNegativeCount} 例）。");

        if (report.QualityRates.FalsePositiveRate is { } fpr && fpr > 0.02)
            risks.Add($"误检率偏高：误检率 {fpr:P2}（{report.QualityRates.FalsePositiveCount} 例）。");

        if (report.Stability.FaultedRuns > 0 || report.Stability.DroppedFrames > 0)
            risks.Add($"稳定性存在异常：故障运行 {report.Stability.FaultedRuns} 次，丢帧 {report.Stability.DroppedFrames} 帧。");

        if (report.Repeatability.Required && !report.Repeatability.Valid)
            risks.Add($"重复测量精度（MSA）未通过：{report.Repeatability.Issue ?? report.Repeatability.QualityGrade}。");

        return risks
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static string BuildAcceptanceCustomerSummary(
        AcceptanceReport report,
        double? passRatePercent,
        IReadOnlyList<string> blockers,
        IReadOnlyList<string> remainingRisks)
    {
        var passRateText = passRatePercent.HasValue ? $"{passRatePercent.Value:F2}%" : "N/A";
        var taktText = report.Takt.MeetsTakt ? "达标" : "未达标";
        return $"{report.Project.ReportType} 验收结论：{report.SignOff.Conclusion}（项目 {report.Project.ProjectName}，客户 {report.Project.CustomerName}，设备 {report.Project.EquipmentCode}）。"
             + $"综合通过率={passRateText}（已验证样本 {report.QualityRates.TotalValidated}），节拍 {taktText}（P95={report.Takt.P95Ms:F1}ms / 目标={report.Takt.TargetTaktMs:F1}ms），"
             + $"阻断项 {blockers.Count} 项，遗留风险 {remainingRisks.Count} 项。";
    }

    private static string BuildAcceptanceNarrative(
        string customerSummary,
        IReadOnlyList<string> blockers,
        IReadOnlyList<string> remainingRisks)
    {
        var sb = new StringBuilder();
        sb.AppendLine(customerSummary);
        if (blockers.Count > 0)
        {
            sb.AppendLine("验收阻断项：");
            foreach (var b in blockers)
                sb.AppendLine($"- {b}");
        }
        if (remainingRisks.Count > 0)
        {
            sb.AppendLine("遗留风险与关注事项：");
            foreach (var r in remainingRisks)
                sb.AppendLine($"- {r}");
        }
        if (blockers.Count == 0 && remainingRisks.Count == 0)
            sb.AppendLine("当前所有验收门禁与质量指标均已满足，无阻断项或遗留风险。");
        return sb.ToString().Trim();
    }

    private static string BuildBenchmarkNarrative(
        string summary,
        IReadOnlyList<BenchmarkPluginFinding> findings,
        IReadOnlyList<string> suggestions)
    {
        var sb = new StringBuilder();
        sb.AppendLine(summary);
        foreach (var f in findings.Take(5))
        {
            var flags = new List<string>();
            if (f.HasLatencyRegression) flags.Add("耗时退化");
            if (f.HasMemoryRegression) flags.Add("内存退化");
            if (f.HasHighFailureRate) flags.Add("失败率偏高");
            var flagText = flags.Count > 0 ? string.Join("/", flags) : "正常";
            sb.AppendLine($"- 插件 {f.PluginId} (v{f.PluginVersion}, {flagText}): P95={f.BestP95Ms?.ToString("F1") ?? "N/A"}ms, 失败率={f.MaxFailureRate:P2}");
        }
        if (suggestions.Count > 0)
        {
            sb.AppendLine("优化建议：");
            foreach (var s in suggestions.Take(5))
                sb.AppendLine($"- {s}");
        }
        return sb.ToString().Trim();
    }

    private static string FormatMb(long bytes)
        => $"{bytes / (1024.0 * 1024.0):F1} MB";
}
