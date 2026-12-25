using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Spc;

namespace VisionStudio.Api.AI;

public sealed record SpcAiExplainRequest(
    string Dataset,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    int Limit = 2000,
    string? ChartType = null,
    int? SubgroupSize = null,
    string? Grouping = null,
    double? LowerSpecificationLimit = null,
    double? UpperSpecificationLimit = null,
    string? JobId = null,
    string? StationId = null,
    bool UseAiNarrative = true);

public sealed record SpcAiAttributionHypothesis(
    string HypothesisId,
    string Category,
    string Title,
    string Confidence,
    string Rationale,
    IReadOnlyList<string> EvidenceSignals,
    IReadOnlyList<string> RecommendedActions);

public sealed record SpcAiExplainResponse(
    string ExplanationId,
    string Dataset,
    string Status,
    SpcAnalysis Analysis,
    IReadOnlyList<string> DetectedAnomalies,
    IReadOnlyList<SpcAiAttributionHypothesis> Hypotheses,
    string SuggestedInvestigationQuestion,
    string Summary,
    string RuleSummary,
    string ProviderId,
    string ModelVersion,
    bool AiUsed,
    string AuditTraceId,
    DateTimeOffset GeneratedAt);

/// <summary>
/// SPC 统计过程控制 AI 异常归因与根因联动服务：
/// - 读取指定 dataset 数值序列并调用 SpcCalculator.Analyze(...)；
/// - 识别 CPK/PPK 不足、超限点（UCL/LCL 或 USL/LSL）、连续同侧偏移（Nelson Rule 2）与连续单调趋势（Nelson Rule 3）；
/// - 生成可解释的工程归因假设、排查动作与可直接跳转 /api/ai/investigate 的推荐问题；
/// - 可选通过 NarrativeClient 润色总结，并将调用过程完整记录至 AiInvocationAuditStore。
/// </summary>
public sealed class SpcAiAnalysisService(
    SpcSeriesReader seriesReader,
    AiProviderRegistry providers,
    AiInvocationAuditStore auditStore)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string SystemPrompt =
        "你是工业机器视觉 SPC 统计过程控制归因助手。你只能基于给定的控制图统计量、过程能力指标与规则命中证据，"
        + "用客观、可解释的工程语言总结过程异常与排查方向，禁止编造未观测到的测量值或直接修改产线参数。";

    public async Task<SpcAiExplainResponse> ExplainAsync(
        SpcAiExplainRequest request,
        string? actor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Dataset))
            throw new ApiValidationException("dataset 不能为空。");

        var dataset = request.Dataset.Trim();
        SpcAnalysisOptions options;
        try
        {
            options = SpcAnalysisOptions.Resolve(
                request.ChartType,
                request.SubgroupSize,
                request.Grouping,
                request.LowerSpecificationLimit,
                request.UpperSpecificationLimit);
        }
        catch (ArgumentException ex)
        {
            throw new ApiValidationException(ex.Message, ex);
        }

        var explanationId = $"spc-ai-{Guid.NewGuid():N}"[..20];
        var traceId = $"spc-trace-{Guid.NewGuid():N}"[..22];
        var now = DateTimeOffset.UtcNow;
        var toolCalls = new List<AiToolCallRecord>();

        var sw = Stopwatch.StartNew();
        SpcSeries series;
        try
        {
            series = await seriesReader.ReadSeriesAsync(
                dataset,
                request.From,
                request.To,
                request.Limit,
                ct).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            throw new ApiValidationException(ex.Message, ex);
        }
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "SpcSeriesReader.ReadSeriesAsync",
            $"dataset={dataset}, limit={request.Limit}",
            "Success",
            sw.ElapsedMilliseconds,
            $"records={series.RecordsRead}, samples={series.Samples.Count}"));

        sw.Restart();
        var analysis = SpcCalculator.Analyze(series, options);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "SpcCalculator.Analyze",
            $"chartType={options.ChartType}, subgroupSize={options.SubgroupSize}, grouping={options.Grouping}",
            "Success",
            sw.ElapsedMilliseconds,
            $"subgroups={analysis.SubgroupCount}, primaryViolations={analysis.PrimaryChart.Violations.Count}"));

        var detection = DetectAnomalies(analysis);
        var hypotheses = BuildHypotheses(analysis, detection);
        var status = DetermineStatus(analysis, detection);
        var suggestedQuestion = BuildSuggestedInvestigationQuestion(dataset, request, status, detection);
        var ruleSummary = BuildRuleSummary(dataset, status, analysis, detection, hypotheses);

        var providerId = "local-rules";
        var modelVersion = "spc-ai-rules-v1";
        var aiUsed = false;
        var finalSummary = ruleSummary;

        var client = request.UseAiNarrative ? providers.NarrativeClient : null;
        if (client is not null)
        {
            try
            {
                using var healthTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                healthTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                var health = await client.CheckHealthAsync(healthTimeout.Token).ConfigureAwait(false);
                if (health.Online)
                {
                    var payload = JsonSerializer.Serialize(new
                    {
                        dataset,
                        status,
                        sampleCount = analysis.SamplesUsed,
                        mean = analysis.Mean,
                        cpk = analysis.Capability?.Cpk,
                        ppk = analysis.Capability?.Ppk,
                        outOfSpecCount = analysis.Capability?.OutOfSpecificationCount,
                        anomalies = detection.Messages,
                        hypotheses = hypotheses.Select(h => new
                        {
                            h.Category,
                            h.Title,
                            h.Confidence,
                            h.Rationale,
                            h.RecommendedActions
                        })
                    }, JsonOptions);

                    var completion = await client.CompleteAsync(new AiCompletionRequest(
                        Purpose: "spc-anomaly-attribution",
                        SystemPrompt: SystemPrompt,
                        UserPrompt: $"请基于以下 SPC 分析结果与工程归因证据，用简体中文输出简洁专业的总结（禁止编造未提供的数值）：\n{payload}",
                        ContainsCustomerImage: false,
                        MaxOutputChars: 2000), ct).ConfigureAwait(false);

                    providerId = client.Descriptor.Id;
                    modelVersion = client.Descriptor.Model;
                    if (completion.Success && !string.IsNullOrWhiteSpace(completion.Text))
                    {
                        finalSummary = completion.Text.Trim();
                        aiUsed = true;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // 叙述模型离线或超时时回退到规则总结
            }
        }

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "spc-anomaly-attribution",
            PlanId: null,
            SuggestionId: null,
            Actor: actor,
            Role: null,
            SystemPrompt: SystemPrompt,
            UserPrompt: $"dataset={dataset}; chartType={options.ChartType}; subgroupSize={options.SubgroupSize}; lsl={FormatNullable(options.LowerSpecificationLimit)}; usl={FormatNullable(options.UpperSpecificationLimit)}",
            ProviderId: providerId,
            ModelVersion: modelVersion,
            IsLocalProvider: !aiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            ToolCalls: toolCalls,
            FinalStatus: "Completed",
            FinalResultSummary: finalSummary,
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new SpcAiExplainResponse(
            ExplanationId: explanationId,
            Dataset: dataset,
            Status: status,
            Analysis: analysis,
            DetectedAnomalies: detection.Messages,
            Hypotheses: hypotheses,
            SuggestedInvestigationQuestion: suggestedQuestion,
            Summary: finalSummary,
            RuleSummary: ruleSummary,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId,
            GeneratedAt: now);
    }

    private sealed record AnomalyDetectionResult(
        IReadOnlyList<string> Messages,
        bool HasControlLimitBreach,
        int ControlBreachCount,
        bool HasSpecLimitBreach,
        int OutOfSpecCount,
        bool HasLowCapability,
        bool HasCriticalCapability,
        IReadOnlyList<string> CapabilitySignals,
        bool HasNelsonRule2Shift,
        IReadOnlyList<string> SameSideShiftSignals,
        bool HasNelsonRule3Trend,
        IReadOnlyList<string> MonotonicTrendSignals);

    private static AnomalyDetectionResult DetectAnomalies(SpcAnalysis analysis)
    {
        var messages = new List<string>();
        var capabilitySignals = new List<string>();
        var sameSideSignals = new List<string>();
        var trendSignals = new List<string>();

        // 1. CPK / PPK 不足 (< 1.33 / < 1.0)
        var hasLowCap = false;
        var hasCriticalCap = false;
        if (analysis.Capability is { } cap)
        {
            if (cap.Cpk is < 1.0)
            {
                hasLowCap = true;
                hasCriticalCap = true;
                var msg = $"CPK 严重不足：Cpk={Format(cap.Cpk.Value)} (< 1.00)";
                messages.Add(msg);
                capabilitySignals.Add(msg);
            }
            else if (cap.Cpk is < 1.33)
            {
                hasLowCap = true;
                var msg = $"CPK 不足：Cpk={Format(cap.Cpk.Value)} (< 1.33)";
                messages.Add(msg);
                capabilitySignals.Add(msg);
            }

            if (cap.Ppk is < 1.0)
            {
                hasLowCap = true;
                hasCriticalCap = true;
                var msg = $"PPK 严重不足：Ppk={Format(cap.Ppk.Value)} (< 1.00)";
                messages.Add(msg);
                capabilitySignals.Add(msg);
            }
            else if (cap.Ppk is < 1.33)
            {
                hasLowCap = true;
                var msg = $"PPK 不足：Ppk={Format(cap.Ppk.Value)} (< 1.33)";
                messages.Add(msg);
                capabilitySignals.Add(msg);
            }
        }

        // 2. 超限点（超出 UCL/LCL 或 USL/LSL）
        var primaryRule1 = analysis.PrimaryChart.Violations.Where(v => v.Rule == "rule1").ToArray();
        var secondaryRule1 = analysis.SecondaryChart?.Violations.Where(v => v.Rule == "rule1").ToArray() ?? [];
        var controlBreachCount = primaryRule1.Length + secondaryRule1.Length;
        var hasControlBreach = controlBreachCount > 0;
        if (hasControlBreach)
        {
            if (primaryRule1.Length > 0)
            {
                var firstIndices = string.Join(", ", primaryRule1.Take(5).Select(v => $"#{v.StartIndex + 1}"));
                messages.Add($"主图超限点：共 {primaryRule1.Length} 点超出 UCL/LCL 控制限（点位 {firstIndices}）。");
            }
            if (secondaryRule1.Length > 0)
            {
                var firstIndices = string.Join(", ", secondaryRule1.Take(5).Select(v => $"#{v.StartIndex + 1}"));
                messages.Add($"变差图超限点：共 {secondaryRule1.Length} 点超出控制限（点位 {firstIndices}）。");
            }
        }

        var outOfSpecCount = analysis.Capability?.OutOfSpecificationCount ?? 0;
        var hasSpecBreach = outOfSpecCount > 0;
        if (hasSpecBreach)
        {
            messages.Add($"规格超限：共 {outOfSpecCount} 个样本超出 USL/LSL 规格限"
                + $" [{FormatNullable(analysis.LowerSpecificationLimit)}, {FormatNullable(analysis.UpperSpecificationLimit)}]。");
        }

        // 3. 连续同侧偏移（Nelson Rule 2：连续 9 点位于中心线同侧；同时兼容 SpcCalculator 8 点 rule4）
        var points = analysis.PrimaryChart.Points;
        if (analysis.PrimaryChart.CenterLine is { } centerLine && points.Count >= 8)
        {
            var nelson2Spans = FindSameSideRuns(points, centerLine, minLength: 9);
            if (nelson2Spans.Count > 0)
            {
                foreach (var (start, end, side) in nelson2Spans)
                {
                    var sideLabel = side > 0 ? "中心线上方" : "中心线下方";
                    var msg = $"Nelson Rule 2（连续同侧偏移）：第 {start + 1}–{end + 1} 点（共 {end - start + 1} 点）连续位于{sideLabel}。";
                    messages.Add(msg);
                    sameSideSignals.Add(msg);
                }
            }
            else
            {
                var rule4Hits = analysis.PrimaryChart.Violations.Where(v => v.Rule == "rule4").ToArray();
                foreach (var hit in rule4Hits)
                {
                    var msg = $"连续同侧偏移（8点）：第 {hit.StartIndex + 1}–{hit.EndIndex + 1} 点连续位于中心线同侧。";
                    messages.Add(msg);
                    sameSideSignals.Add(msg);
                }
            }
        }

        // 4. 连续单调趋势（Nelson Rule 3：连续 6 点单调递增或递减）
        if (points.Count >= 6)
        {
            var trendSpans = FindMonotonicRuns(points, minLength: 6);
            foreach (var (start, end, direction) in trendSpans)
            {
                var dirLabel = direction > 0 ? "单调递增" : "单调递减";
                var msg = $"Nelson Rule 3（连续单调趋势）：第 {start + 1}–{end + 1} 点（共 {end - start + 1} 点）呈连续{dirLabel}趋势。";
                messages.Add(msg);
                trendSignals.Add(msg);
            }
        }

        return new AnomalyDetectionResult(
            Messages: messages,
            HasControlLimitBreach: hasControlBreach,
            ControlBreachCount: controlBreachCount,
            HasSpecLimitBreach: hasSpecBreach,
            OutOfSpecCount: outOfSpecCount,
            HasLowCapability: hasLowCap,
            HasCriticalCapability: hasCriticalCap,
            CapabilitySignals: capabilitySignals,
            HasNelsonRule2Shift: sameSideSignals.Count > 0,
            SameSideShiftSignals: sameSideSignals,
            HasNelsonRule3Trend: trendSignals.Count > 0,
            MonotonicTrendSignals: trendSignals);
    }

    private static List<(int Start, int End, int Side)> FindSameSideRuns(
        IReadOnlyList<SpcChartPoint> points,
        double centerLine,
        int minLength)
    {
        var spans = new List<(int Start, int End, int Side)>();
        var runStart = 0;
        var runSign = 0;

        for (var i = 0; i < points.Count; i++)
        {
            var sign = points[i].Value > centerLine ? 1 : points[i].Value < centerLine ? -1 : 0;
            if (sign == 0)
            {
                if (runSign != 0 && i - runStart >= minLength)
                    spans.Add((runStart, i - 1, runSign));
                runSign = 0;
                runStart = i + 1;
            }
            else if (sign != runSign)
            {
                if (runSign != 0 && i - runStart >= minLength)
                    spans.Add((runStart, i - 1, runSign));
                runSign = sign;
                runStart = i;
            }
        }

        if (runSign != 0 && points.Count - runStart >= minLength)
            spans.Add((runStart, points.Count - 1, runSign));

        return spans;
    }

    private static List<(int Start, int End, int Direction)> FindMonotonicRuns(
        IReadOnlyList<SpcChartPoint> points,
        int minLength)
    {
        var spans = new List<(int Start, int End, int Direction)>();
        var runStart = 0;
        var runDir = 0;

        for (var i = 1; i < points.Count; i++)
        {
            var diff = points[i].Value - points[i - 1].Value;
            var dir = diff > 1e-12 ? 1 : diff < -1e-12 ? -1 : 0;
            if (dir == 0)
            {
                if (runDir != 0 && i - runStart >= minLength)
                    spans.Add((runStart, i - 1, runDir));
                runDir = 0;
                runStart = i;
            }
            else if (dir != runDir)
            {
                if (runDir != 0 && i - runStart >= minLength)
                    spans.Add((runStart, i - 1, runDir));
                runDir = dir;
                runStart = i - 1;
            }
        }

        if (runDir != 0 && points.Count - runStart >= minLength)
            spans.Add((runStart, points.Count - 1, runDir));

        return spans;
    }

    private static IReadOnlyList<SpcAiAttributionHypothesis> BuildHypotheses(
        SpcAnalysis analysis,
        AnomalyDetectionResult detection)
    {
        var hypotheses = new List<SpcAiAttributionHypothesis>();

        if (detection.HasNelsonRule3Trend)
        {
            hypotheses.Add(new SpcAiAttributionHypothesis(
                HypothesisId: "hyp-optical-degradation",
                Category: "OpticalIllumination",
                Title: "光源衰减或镜头污染导致渐进式漂移",
                Confidence: "High",
                Rationale: "测量序列出现连续 6 点及以上单调递增/递减趋势（Nelson Rule 3），通常对应光源亮度衰减、镜头积灰油污或相机连续工作热漂移。",
                EvidenceSignals: detection.MonotonicTrendSignals,
                RecommendedActions:
                [
                    "检查条形/环形光源实际电流、亮度输出及光学镜头表面洁净度。",
                    "核对近期环境温度波动与相机连续运行温升曲线。",
                    "对比趋势起点与终点样本的平均亮度、边缘对比度及图像清晰度指标。"
                ]));
        }

        if (detection.HasNelsonRule2Shift)
        {
            hypotheses.Add(new SpcAiAttributionHypothesis(
                HypothesisId: "hyp-mechanical-drift",
                Category: "MechanicalDrift",
                Title: "夹具松动、机械漂移或标定/配方阶跃变化",
                Confidence: "High",
                Rationale: "测量值连续多点位于中心线同一侧（Nelson Rule 2），表明过程均值发生持续性阶跃偏移，常见于工装夹具松动、相机支架微移或配方/标定切换。",
                EvidenceSignals: detection.SameSideShiftSignals,
                RecommendedActions:
                [
                    "检查工装夹具紧固状态、定位销磨损情况及相机安装支架锁紧度。",
                    "查询近期审计日志，确认是否发生配方发布、标定更新或设备维护。",
                    "对比偏移前后样本的定位偏差（PartOffsetX/Y）与模板匹配分数。"
                ]));
        }

        if (detection.HasControlLimitBreach || detection.HasSpecLimitBreach)
        {
            var signals = new List<string>();
            if (detection.HasControlLimitBreach)
                signals.Add($"控制图超限点 {detection.ControlBreachCount} 处");
            if (detection.HasSpecLimitBreach)
                signals.Add($"规格超限样本 {detection.OutOfSpecCount} 个");

            hypotheses.Add(new SpcAiAttributionHypothesis(
                HypothesisId: "hyp-transient-disturbance",
                Category: "TransientDisturbance",
                Title: "突发性现场干扰、触发抖动或来料个体缺陷",
                Confidence: detection.HasSpecLimitBreach ? "High" : "Medium",
                Rationale: "存在超出 3σ 控制限或 USL/LSL 规格限的离散异常点，通常由瞬时环境反光、异物遮挡、触发丢帧或来料批次个体不良引起。",
                EvidenceSignals: signals,
                RecommendedActions:
                [
                    "根据超限点对应的时间戳与 RecordKey 调取异常 Run 追溯记录与原始图像。",
                    "排查现场是否存在周期性环境光干扰、气吹/振动冲击或触发同步异常。",
                    "检查异常发生时段内的节点执行耗时是否出现尖峰或超时告警。"
                ]));
        }

        if (detection.HasLowCapability)
        {
            var cp = analysis.Capability?.Cp;
            var cpk = analysis.Capability?.Cpk;
            var centeredIssue = cp is >= 1.33 && cpk is < 1.33;
            hypotheses.Add(new SpcAiAttributionHypothesis(
                HypothesisId: "hyp-capability-threshold",
                Category: "ThresholdCalibration",
                Title: centeredIssue ? "过程均值偏心导致 CPK/PPK 不足" : "过程波动偏大或规格/判定阈值边界过严",
                Confidence: detection.HasCriticalCapability ? "High" : "Medium",
                Rationale: centeredIssue
                    ? $"过程潜在能力 Cp={FormatNullable(cp)} 尚可，但 Cpk={FormatNullable(cpk)} 偏低，说明过程中心偏离规格中心。"
                    : "CPK/PPK 低于工程目标阈值（1.33），可能源于特征提取波动偏大，或当前 USL/LSL 与节点判定阈值边界设定过严。",
                EvidenceSignals: detection.CapabilitySignals,
                RecommendedActions:
                [
                    centeredIssue
                        ? "优先校准系统偏置或工装对中基准，使过程均值回归规格中心。"
                        : "检查测量节点参数（如 Sigma、MinContrast、CaliperCount）的亚像素重复性。",
                    "结合历史合格品实测分布，复核 USL/LSL 规格限及节点判定阈值是否过严。",
                    "使用修改计划与数据集回归验证调参方案对过程能力指标的改善效果。"
                ]));
        }

        return hypotheses;
    }

    private static string DetermineStatus(SpcAnalysis analysis, AnomalyDetectionResult detection)
    {
        if (analysis.SamplesUsed < 2)
            return "InsufficientData";
        if (detection.HasControlLimitBreach || detection.HasSpecLimitBreach || detection.HasCriticalCapability)
            return "OutOfControl";
        if (detection.HasLowCapability || detection.HasNelsonRule2Shift || detection.HasNelsonRule3Trend)
            return "Warning";
        return "InControl";
    }

    private static string BuildSuggestedInvestigationQuestion(
        string dataset,
        SpcAiExplainRequest request,
        string status,
        AnomalyDetectionResult detection)
    {
        var contextParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(request.JobId))
            contextParts.Add($"Job={request.JobId.Trim()}");
        if (!string.IsNullOrWhiteSpace(request.StationId))
            contextParts.Add($"工位={request.StationId.Trim()}");
        var contextSuffix = contextParts.Count > 0 ? $"（{string.Join("，", contextParts)}）" : string.Empty;

        if (detection.Messages.Count == 0)
        {
            return $"数据集 {dataset}{contextSuffix} 当前 SPC 状态为 {status}，请例行核查近期运行良率、节点耗时稳定性与配置变更审计记录。";
        }

        var highlight = string.Join("；", detection.Messages.Take(3));
        return $"数据集 {dataset}{contextSuffix} SPC 检测到异常（状态 {status}）：{highlight} 请结合近期 NG/失败运行对比、节点耗时瓶颈及配方/标定变更记录排查根本原因。";
    }

    private static string BuildRuleSummary(
        string dataset,
        string status,
        SpcAnalysis analysis,
        AnomalyDetectionResult detection,
        IReadOnlyList<SpcAiAttributionHypothesis> hypotheses)
    {
        if (analysis.SamplesUsed < 2)
            return $"数据集 {dataset} 仅有 {analysis.SamplesUsed} 个有效样本，暂不足以评估稳定控制限与过程能力。";

        var sb = new StringBuilder();
        sb.Append($"数据集 {dataset} 共分析 {analysis.SamplesUsed} 个样本（{analysis.SubgroupCount} 个子组），状态判定：{status}");
        if (analysis.Mean is { } mean)
            sb.Append($"，均值={Format(mean)}");
        if (analysis.Capability?.Cpk is { } cpk)
            sb.Append($"，Cpk={Format(cpk)}");
        if (analysis.Capability?.Ppk is { } ppk)
            sb.Append($"，Ppk={Format(ppk)}");
        sb.Append('。');

        if (detection.Messages.Count == 0)
        {
            sb.Append("未检测到超限点、同侧偏移、单调趋势或过程能力不足异常。");
            return sb.ToString();
        }

        sb.Append($"共识别 {detection.Messages.Count} 项统计异常：{string.Join(" ", detection.Messages.Take(3))}");
        if (hypotheses.Count > 0)
            sb.Append($"优先排查方向：{string.Join("；", hypotheses.Select(h => h.Title))}。");

        return sb.ToString();
    }

    private static string Format(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
    private static string FormatNullable(double? value) => value?.ToString("0.###", CultureInfo.InvariantCulture) ?? "-";
}
