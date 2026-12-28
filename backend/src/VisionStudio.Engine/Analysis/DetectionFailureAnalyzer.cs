using System.Globalization;
using System.Text.Json;

namespace VisionStudio.Engine.Analysis;

public sealed record FailureAnalysisInput(
    string RunId,
    string OriginalDisposition,
    string UpdatedDisposition,
    WorkflowDefinition Workflow,
    IReadOnlyList<NodeRunReport> NodeReports,
    double? BaselineMeanBrightness = null,
    double? CurrentMeanBrightness = null,
    double? BaselineOffsetX = null,
    double? BaselineOffsetY = null,
    double? CurrentOffsetX = null,
    double? CurrentOffsetY = null,
    int HistoricalFalsePositivesCount = 0,
    int RecentNgToOkCountForJob = 0,
    double? HistoricalOkValidCalipers = null,
    double? HistoricalOkMeanContrast = null,
    string? HistoricalOkRunId = null);

public sealed record FailureAnalysisQuickAction(
    string ActionId,
    string Label,
    string Description);

public sealed record AutoFailureDiagnosisSummary(
    string AbnormalNodeId,
    string AbnormalNodeName,
    string AbnormalNodeType,
    string PrimarySuspectCause,
    string? HistoricalOkValidCalipersText,
    string? CurrentValidCalipersText,
    double? HistoricalOkContrast,
    double? CurrentContrast,
    double? CurrentMinContrast,
    string? HistoricalOkRunId,
    string AdviceText,
    IReadOnlyList<FailureAnalysisQuickAction> QuickActions);

public sealed record FirstFailingNodeFinding(
    string NodeId,
    string NodeType,
    string NodeName,
    long ExecutionSequence,
    string Reason);

public sealed record SuspectParameterFinding(
    string NodeId,
    string ParameterName,
    double CurrentValue,
    double SuggestedValue,
    string Unit,
    double? ObservedMetricValue,
    string Explanation);

public sealed record ThresholdProximityFinding(
    bool IsNearThreshold,
    string? MetricName,
    double? ObservedValue,
    double? ThresholdValue,
    double? RelativeMarginRatio,
    string Summary);

public sealed record AlignmentShiftFinding(
    bool HasShift,
    double? DeltaX,
    double? DeltaY,
    double? RadialShiftPx,
    string Summary);

public sealed record BrightnessAnomalyFinding(
    bool HasAnomaly,
    double? BaselineBrightness,
    double? CurrentBrightness,
    double? RelativeDriftRatio,
    string Summary);

public sealed record NewNormalAppearanceFinding(
    bool LikelyNewNormalAppearance,
    int RecentSimilarOverrides,
    string Summary);

public sealed record MissesRiskFinding(
    string RiskLevel,
    int EstimatedIntroducedMisses,
    string Summary);

public sealed record FailureAnalysisRecommendation(
    string SuspectNodeId,
    string SuspectNodeName,
    string ParameterName,
    double CurrentValue,
    double SuggestedValue,
    string Unit,
    int HistoricalFalsePositives,
    int? ProjectedFalsePositives,
    int? IntroducedFalseNegatives,
    int? ValidationSampleCount,
    bool IndependentValidationRequired,
    bool IndependentValidationPassed,
    string? ValidationRunId,
    bool CandidateRecipeEligible);

public sealed record DetectionFailureAnalysisReport(
    string AnalysisId,
    string RunId,
    string Direction,
    FirstFailingNodeFinding? FirstFailingNode,
    SuspectParameterFinding? SuspectParameter,
    ThresholdProximityFinding ThresholdProximity,
    AlignmentShiftFinding AlignmentShift,
    BrightnessAnomalyFinding BrightnessAnomaly,
    NewNormalAppearanceFinding NewNormalAppearance,
    MissesRiskFinding MissesRisk,
    FailureAnalysisRecommendation? Recommendation,
    DateTimeOffset AnalyzedAt,
    AutoFailureDiagnosisSummary? AutoDiagnosis = null);

/// <summary>
/// 误检漏检自动分析引擎：
/// 当人工将运行结果从 NG 改判为 OK（或 OK 改判为 NG）时，自动执行 7 项诊断并生成参数调优建议。
/// 所有建议必须经独立验证集验证（且新增漏检为 0）后才允许进入候选配方。
/// </summary>
public static class DetectionFailureAnalyzer
{
    private static readonly (string ParamKey, string[] SummaryKeys, string Unit, bool IncreaseToSuppressFp)[] ParameterCandidates =
    [
        ("minLength", ["length", "maxLength", "defectLength", "scratchLength"], "px", true),
        ("minArea", ["area", "maxArea", "defectArea", "blobArea"], "px²", true),
        ("minScore", ["score", "matchScore", "confidence", "similarity"], "", false),
        ("minContrast", ["contrast", "edgeContrast", "defectContrast"], "", true),
        ("threshold", ["intensity", "response", "defectScore", "grayDiff"], "", true),
        ("maxDefects", ["defectCount", "count", "defects"], "个", true)
    ];

    public static DetectionFailureAnalysisReport Analyze(FailureAnalysisInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(input.Workflow);
        ArgumentNullException.ThrowIfNull(input.NodeReports);

        var direction = string.Equals(input.OriginalDisposition, "NG", StringComparison.OrdinalIgnoreCase)
            && string.Equals(input.UpdatedDisposition, "NG", StringComparison.OrdinalIgnoreCase)
            ? "AUTO_NG_DIAGNOSIS"
            : string.Equals(input.OriginalDisposition, "NG", StringComparison.OrdinalIgnoreCase)
                && string.Equals(input.UpdatedDisposition, "OK", StringComparison.OrdinalIgnoreCase)
                ? "NG_TO_OK"
                : string.Equals(input.OriginalDisposition, "OK", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(input.UpdatedDisposition, "NG", StringComparison.OrdinalIgnoreCase)
                    ? "OK_TO_NG"
                    : $"{input.OriginalDisposition}_TO_{input.UpdatedDisposition}";

        var isFalsePositive = direction is "NG_TO_OK" or "AUTO_NG_DIAGNOSIS";
        var orderedReports = input.NodeReports
            .OrderBy(r => r.ExecutionSequence)
            .ToArray();

        // 1. 哪个节点首先产生错误结果
        var firstFailing = FindFirstFailingNode(input.Workflow, orderedReports, isFalsePositive);

        // 2 & 3. 哪个参数导致判定失败 & 缺陷面积/特征是否接近阈值
        var (suspectParam, thresholdProximity) = AnalyzeParameterAndProximity(
            input.Workflow, firstFailing, orderedReports, direction == "NG_TO_OK");

        // 4. 定位结果是否偏移
        var alignmentShift = AnalyzeAlignmentShift(input, orderedReports);

        // 5. 图像亮度是否异常
        var brightnessAnomaly = AnalyzeBrightnessAnomaly(input, orderedReports);

        // 6. 产品是否属于新的正常外观
        var newNormal = AnalyzeNewNormalAppearance(
            isFalsePositive, alignmentShift, brightnessAnomaly, thresholdProximity, input.RecentNgToOkCountForJob);

        // 7. 修改参数后是否引入新的漏检（预检评估，最终必须由独立验证集实测）
        var missesRisk = EvaluateMissesRisk(suspectParam, thresholdProximity, alignmentShift, brightnessAnomaly);

        FailureAnalysisRecommendation? recommendation = null;
        if (firstFailing is not null && suspectParam is not null)
        {
            recommendation = new FailureAnalysisRecommendation(
                SuspectNodeId: firstFailing.NodeId,
                SuspectNodeName: firstFailing.NodeName,
                ParameterName: suspectParam.ParameterName,
                CurrentValue: suspectParam.CurrentValue,
                SuggestedValue: suspectParam.SuggestedValue,
                Unit: suspectParam.Unit,
                HistoricalFalsePositives: Math.Max(1, input.HistoricalFalsePositivesCount),
                ProjectedFalsePositives: null,
                IntroducedFalseNegatives: null,
                ValidationSampleCount: null,
                IndependentValidationRequired: true,
                IndependentValidationPassed: false,
                ValidationRunId: null,
                CandidateRecipeEligible: false);
        }

        var autoDiagnosis = BuildAutoDiagnosis(input, firstFailing, suspectParam, orderedReports, brightnessAnomaly);

        return new DetectionFailureAnalysisReport(
            AnalysisId: Guid.NewGuid().ToString("N"),
            RunId: input.RunId,
            Direction: direction,
            FirstFailingNode: firstFailing,
            SuspectParameter: suspectParam,
            ThresholdProximity: thresholdProximity,
            AlignmentShift: alignmentShift,
            BrightnessAnomaly: brightnessAnomaly,
            NewNormalAppearance: newNormal,
            MissesRisk: missesRisk,
            Recommendation: recommendation,
            AnalyzedAt: DateTimeOffset.UtcNow,
            AutoDiagnosis: autoDiagnosis);
    }

    private static AutoFailureDiagnosisSummary? BuildAutoDiagnosis(
        FailureAnalysisInput input,
        FirstFailingNodeFinding? firstFailing,
        SuspectParameterFinding? suspectParam,
        IReadOnlyList<NodeRunReport> orderedReports,
        BrightnessAnomalyFinding brightnessAnomaly)
    {
        if (firstFailing is null) return null;

        var report = orderedReports.FirstOrDefault(r => string.Equals(r.NodeId, firstFailing.NodeId, StringComparison.OrdinalIgnoreCase));
        var nodeDef = input.Workflow.Nodes.FirstOrDefault(n => string.Equals(n.Id, firstFailing.NodeId, StringComparison.OrdinalIgnoreCase));

        double? totalCalipers = null;
        if (nodeDef?.Parameters is not null && TryGetNumericParam(nodeDef.Parameters, "caliperCount", out var cp))
            totalCalipers = cp;
        else if (report is not null && TryGetNumericSummary(report.Summary, "caliperCount", out var cs))
            totalCalipers = cs;

        double? currentValid = null;
        if (report is not null)
        {
            foreach (var key in new[] { "validCaliperCount", "validCalipers", "sampleCount", "inlierCount", "edgePoints" })
            {
                if (TryGetNumericSummary(report.Summary, key, out var v)) { currentValid = v; break; }
            }
        }

        double? currentContrast = null;
        if (report is not null)
        {
            foreach (var key in new[] { "meanEdgeContrast", "meanContrast", "edgeContrast" })
            {
                if (TryGetNumericSummary(report.Summary, key, out var v)) { currentContrast = v; break; }
            }
        }

        double? currentMinContrast = null;
        if (nodeDef?.Parameters is not null && TryGetNumericParam(nodeDef.Parameters, "minContrast", out var mc))
            currentMinContrast = mc;

        double? overexposedRatio = null;
        if (report is not null && TryGetNumericSummary(report.Summary, "overexposedRatio", out var ov))
            overexposedRatio = ov;

        var primaryCause = overexposedRatio is > 0.02 || brightnessAnomaly.HasAnomaly
            ? "局部反光导致有效边缘数量下降"
            : currentContrast is { } cc && currentMinContrast is { } cmc && cc < cmc
                ? "边缘对比度低于阈值导致有效边缘数量下降"
                : firstFailing.Reason;

        string? histCalipersText = input.HistoricalOkValidCalipers is { } hv
            ? (totalCalipers is { } tc ? $"{Math.Round(hv)}/{Math.Round(tc)}" : $"{Math.Round(hv)}")
            : null;
        string? currCalipersText = currentValid is { } cv
            ? (totalCalipers is { } tc2 ? $"{Math.Round(cv)}/{Math.Round(tc2)}" : $"{Math.Round(cv)}")
            : null;

        var adviceParts = new List<string>();
        if (overexposedRatio is > 0.02 || brightnessAnomaly.HasAnomaly)
            adviceParts.Add("建议优先检查光源角度与曝光");
        if (suspectParam is not null)
            adviceParts.Add($"试验将 {suspectParam.ParameterName} 从 {suspectParam.CurrentValue}{suspectParam.Unit} 调整到 {suspectParam.SuggestedValue}{suspectParam.Unit}");
        adviceParts.Add("并使用历史样本验证误检和漏检变化。");

        var quickActions = new FailureAnalysisQuickAction[]
        {
            new("view-anomaly-region", "查看异常区域", "打开异常节点叠加图与回放调试视图"),
            new("compare-historical-ok", "对比历史 OK 图片", "与最近一次历史 OK 运行图像同屏对比"),
            new("generate-candidate-params", "生成候选参数", "生成包含推荐参数的修改计划草案"),
            new("batch-replay-verify", "批量回放验证", "在独立验证集上运行离线批量回放"),
            new("save-verified-case", "保存已验证案例", "将验证通过的定位与调参结论沉淀为历史案例")
        };

        return new AutoFailureDiagnosisSummary(
            AbnormalNodeId: firstFailing.NodeId,
            AbnormalNodeName: firstFailing.NodeName,
            AbnormalNodeType: firstFailing.NodeType,
            PrimarySuspectCause: primaryCause,
            HistoricalOkValidCalipersText: histCalipersText,
            CurrentValidCalipersText: currCalipersText,
            HistoricalOkContrast: input.HistoricalOkMeanContrast,
            CurrentContrast: currentContrast,
            CurrentMinContrast: currentMinContrast,
            HistoricalOkRunId: input.HistoricalOkRunId,
            AdviceText: string.Join("，", adviceParts),
            QuickActions: quickActions);
    }

    private static FirstFailingNodeFinding? FindFirstFailingNode(
        WorkflowDefinition workflow,
        IReadOnlyList<NodeRunReport> orderedReports,
        bool isFalsePositive)
    {
        foreach (var report in orderedReports)
        {
            var nodeDef = workflow.Nodes.FirstOrDefault(n => string.Equals(n.Id, report.NodeId, StringComparison.OrdinalIgnoreCase));
            var nodeName = nodeDef?.Name ?? report.NodeType;

            if (!report.Success)
            {
                return new FirstFailingNodeFinding(
                    report.NodeId, report.NodeType, nodeName, report.ExecutionSequence,
                    report.Error ?? "节点执行失败");
            }

            if (isFalsePositive && IsNgReport(report))
            {
                return new FirstFailingNodeFinding(
                    report.NodeId, report.NodeType, nodeName, report.ExecutionSequence,
                    "节点输出 NG / 检出缺陷，人工复判为正常（误检）");
            }

            if (!isFalsePositive && IsInspectionOrJudgmentNode(report.NodeType))
            {
                return new FirstFailingNodeFinding(
                    report.NodeId, report.NodeType, nodeName, report.ExecutionSequence,
                    "节点输出 OK，人工复判为存在缺陷（漏检）");
            }
        }

        var fallback = orderedReports.LastOrDefault();
        if (fallback is null) return null;
        var fallbackDef = workflow.Nodes.FirstOrDefault(n => string.Equals(n.Id, fallback.NodeId, StringComparison.OrdinalIgnoreCase));
        return new FirstFailingNodeFinding(
            fallback.NodeId, fallback.NodeType, fallbackDef?.Name ?? fallback.NodeType, fallback.ExecutionSequence,
            "未命中显式 NG 标记，定位到末端判定节点");
    }

    private static (SuspectParameterFinding?, ThresholdProximityFinding) AnalyzeParameterAndProximity(
        WorkflowDefinition workflow,
        FirstFailingNodeFinding? failingNode,
        IReadOnlyList<NodeRunReport> reports,
        bool isFalsePositive)
    {
        if (failingNode is null)
        {
            return (null, new ThresholdProximityFinding(false, null, null, null, null, "未识别到异常节点"));
        }

        var nodeDef = workflow.Nodes.FirstOrDefault(n => string.Equals(n.Id, failingNode.NodeId, StringComparison.OrdinalIgnoreCase));
        var report = reports.FirstOrDefault(r => string.Equals(r.NodeId, failingNode.NodeId, StringComparison.OrdinalIgnoreCase));
        if (nodeDef is null || report is null)
        {
            return (null, new ThresholdProximityFinding(false, null, null, null, null, "缺少节点定义或运行报告"));
        }

        foreach (var (paramKey, summaryKeys, unit, increaseToSuppressFp) in ParameterCandidates)
        {
            if (nodeDef.Parameters is null || !TryGetNumericParam(nodeDef.Parameters, paramKey, out var currentVal))
                continue;

            double? observedVal = null;
            string? observedKey = null;
            foreach (var sk in summaryKeys)
            {
                if (TryGetNumericSummary(report.Summary, sk, out var v))
                {
                    observedVal = v;
                    observedKey = sk;
                    break;
                }
            }

            // Compute suggested value: push past observed value or adjust by 25%..35%
            double suggestedVal;
            if (isFalsePositive)
            {
                if (increaseToSuppressFp)
                {
                    var baseTarget = observedVal.HasValue && observedVal.Value >= currentVal
                        ? observedVal.Value * 1.15
                        : currentVal * 1.33;
                    suggestedVal = Math.Round(Math.Max(currentVal + 1, baseTarget), 2);
                }
                else
                {
                    var baseTarget = observedVal.HasValue && observedVal.Value <= currentVal
                        ? observedVal.Value * 0.90
                        : currentVal * 0.85;
                    suggestedVal = Math.Round(Math.Max(0.01, baseTarget), 3);
                }
            }
            else
            {
                // False negative: tighten threshold
                suggestedVal = increaseToSuppressFp
                    ? Math.Round(Math.Max(1, currentVal * 0.75), 2)
                    : Math.Round(Math.Min(0.99, currentVal * 1.10), 3);
            }

            var marginRatio = observedVal.HasValue && Math.Abs(currentVal) > 1e-6
                ? Math.Abs(observedVal.Value - currentVal) / Math.Abs(currentVal)
                : (double?)null;
            var isNear = marginRatio.HasValue && marginRatio.Value <= 0.30;

            var proximity = new ThresholdProximityFinding(
                IsNearThreshold: isNear,
                MetricName: observedKey ?? paramKey,
                ObservedValue: observedVal,
                ThresholdValue: currentVal,
                RelativeMarginRatio: marginRatio.HasValue ? Math.Round(marginRatio.Value, 4) : null,
                Summary: observedVal.HasValue
                    ? $"观测值 {observedVal.Value:F2} 与阈值 {currentVal:F2} 相差 {(marginRatio ?? 0):P1}（{(isNear ? "接近阈值边界" : "远离阈值边界")}）"
                    : $"参数 {paramKey} 当前值为 {currentVal:F2}，缺少单帧特征观测值");

            var suspect = new SuspectParameterFinding(
                NodeId: failingNode.NodeId,
                ParameterName: paramKey,
                CurrentValue: currentVal,
                SuggestedValue: suggestedVal,
                Unit: unit,
                ObservedMetricValue: observedVal,
                Explanation: isFalsePositive
                    ? $"节点 '{failingNode.NodeName}' 的参数 {paramKey} 当前为 {currentVal}{unit}，建议调整为 {suggestedVal}{unit} 以消除边界误检。"
                    : $"节点 '{failingNode.NodeName}' 的参数 {paramKey} 当前为 {currentVal}{unit}，建议收紧至 {suggestedVal}{unit} 以减少漏检。");

            return (suspect, proximity);
        }

        return (null, new ThresholdProximityFinding(false, null, null, null, null, "该节点未匹配到标准数值判定参数"));
    }

    private static AlignmentShiftFinding AnalyzeAlignmentShift(
        FailureAnalysisInput input,
        IReadOnlyList<NodeRunReport> reports)
    {
        var curX = input.CurrentOffsetX;
        var curY = input.CurrentOffsetY;
        if (!curX.HasValue || !curY.HasValue)
        {
            foreach (var r in reports)
            {
                if (TryGetNumericSummary(r.Summary, "offsetX", out var ox) && TryGetNumericSummary(r.Summary, "offsetY", out var oy))
                {
                    curX = ox;
                    curY = oy;
                    break;
                }
            }
        }

        if (!curX.HasValue || !curY.HasValue || !input.BaselineOffsetX.HasValue || !input.BaselineOffsetY.HasValue)
        {
            return new AlignmentShiftFinding(false, null, null, null, "未记录定位偏移基线，跳过偏移比对");
        }

        var dx = curX.Value - input.BaselineOffsetX.Value;
        var dy = curY.Value - input.BaselineOffsetY.Value;
        var radial = Math.Sqrt(dx * dx + dy * dy);
        var shifted = radial > 3.0;
        return new AlignmentShiftFinding(
            HasShift: shifted,
            DeltaX: Math.Round(dx, 2),
            DeltaY: Math.Round(dy, 2),
            RadialShiftPx: Math.Round(radial, 2),
            Summary: shifted
                ? $"定位偏移 {radial:F2} px (ΔX={dx:F2}, ΔY={dy:F2})，可能引起 ROI 错位误检"
                : $"定位稳定 (偏移 {radial:F2} px <= 3.0 px)");
    }

    private static BrightnessAnomalyFinding AnalyzeBrightnessAnomaly(
        FailureAnalysisInput input,
        IReadOnlyList<NodeRunReport> reports)
    {
        var cur = input.CurrentMeanBrightness;
        if (!cur.HasValue)
        {
            foreach (var r in reports)
            {
                if (TryGetNumericSummary(r.Summary, "meanGray", out var mg) || TryGetNumericSummary(r.Summary, "meanBrightness", out mg))
                {
                    cur = mg;
                    break;
                }
            }
        }

        if (!cur.HasValue || !input.BaselineMeanBrightness.HasValue || input.BaselineMeanBrightness.Value <= 1.0)
        {
            return new BrightnessAnomalyFinding(false, input.BaselineMeanBrightness, cur, null, "未记录图像亮度基线，跳过亮度漂移比对");
        }

        var drift = Math.Abs(cur.Value - input.BaselineMeanBrightness.Value) / input.BaselineMeanBrightness.Value;
        var anomaly = drift > 0.15 || cur.Value < 25 || cur.Value > 235;
        return new BrightnessAnomalyFinding(
            HasAnomaly: anomaly,
            BaselineBrightness: Math.Round(input.BaselineMeanBrightness.Value, 2),
            CurrentBrightness: Math.Round(cur.Value, 2),
            RelativeDriftRatio: Math.Round(drift, 4),
            Summary: anomaly
                ? $"图像亮度异常：当前 {cur.Value:F1} vs 基线 {input.BaselineMeanBrightness.Value:F1}（漂移 {drift:P1}）"
                : $"图像亮度正常：当前 {cur.Value:F1} vs 基线 {input.BaselineMeanBrightness.Value:F1}");
    }

    private static NewNormalAppearanceFinding AnalyzeNewNormalAppearance(
        bool isFalsePositive,
        AlignmentShiftFinding alignment,
        BrightnessAnomalyFinding brightness,
        ThresholdProximityFinding proximity,
        int recentOverrides)
    {
        var likelyNewNormal = isFalsePositive
            && !alignment.HasShift
            && !brightness.HasAnomaly
            && (recentOverrides >= 3 || !proximity.IsNearThreshold);

        return new NewNormalAppearanceFinding(
            LikelyNewNormalAppearance: likelyNewNormal,
            RecentSimilarOverrides: recentOverrides,
            Summary: likelyNewNormal
                ? $"定位与亮度均正常，且近期已出现 {recentOverrides} 次人工改判 OK，高度疑似产品新正常外观/批次来料纹理变化。"
                : "暂不符合典型新正常外观特征（优先排查阈值边界、定位或光学条件）。");
    }

    private static MissesRiskFinding EvaluateMissesRisk(
        SuspectParameterFinding? suspect,
        ThresholdProximityFinding proximity,
        AlignmentShiftFinding alignment,
        BrightnessAnomalyFinding brightness)
    {
        if (suspect is null)
            return new MissesRiskFinding("Unknown", 0, "尚未生成参数修改建议，无法预估漏检风险。");

        if (alignment.HasShift || brightness.HasAnomaly)
            return new MissesRiskFinding("High", 0, "当前存在定位偏移或亮度异常，直接放宽参数有较高漏检风险，请先排除硬件/定位漂移并通过独立验证集验证。");

        if (proximity.IsNearThreshold)
            return new MissesRiskFinding("Low", 0, "特征接近阈值边界，建议在独立验证集上复核新增漏检是否为 0。");

        return new MissesRiskFinding("Medium", 0, "参数调整幅度较大，必须通过独立验证集验证（新增漏检=0）后才能进入候选配方。");
    }

    private static bool IsNgReport(NodeRunReport report)
    {
        if (report.Summary.TryGetValue("passed", out var passedObj) && TryGetBool(passedObj, out var passed) && !passed)
            return true;
        if (report.Summary.TryGetValue("decision", out var decObj) && string.Equals(decObj?.ToString(), "NG", StringComparison.OrdinalIgnoreCase))
            return true;
        if (TryGetNumericSummary(report.Summary, "defectCount", out var defects) && defects > 0)
            return true;
        return false;
    }

    private static bool IsInspectionOrJudgmentNode(string nodeType)
        => nodeType.Contains("defect", StringComparison.OrdinalIgnoreCase)
           || nodeType.Contains("scratch", StringComparison.OrdinalIgnoreCase)
           || nodeType.Contains("judgment", StringComparison.OrdinalIgnoreCase)
           || nodeType.Contains("measure", StringComparison.OrdinalIgnoreCase);

    private static bool TryGetBool(object? raw, out bool value)
    {
        switch (raw)
        {
            case bool b:
                value = b;
                return true;
            case JsonElement je when je.ValueKind is JsonValueKind.True or JsonValueKind.False:
                value = je.GetBoolean();
                return true;
            default:
                value = false;
                return false;
        }
    }

    private static bool TryGetNumericParam(IReadOnlyDictionary<string, JsonElement> parameters, string key, out double value)
    {
        foreach (var kv in parameters)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)
                && kv.Value.ValueKind == JsonValueKind.Number
                && kv.Value.TryGetDouble(out value))
            {
                return true;
            }
        }
        value = 0;
        return false;
    }

    private static bool TryGetNumericSummary(IReadOnlyDictionary<string, object?> summary, string key, out double value)
    {
        foreach (var kv in summary)
        {
            if (!string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) || kv.Value is null)
                continue;

            switch (kv.Value)
            {
                case double d when double.IsFinite(d):
                    value = d;
                    return true;
                case float f when float.IsFinite(f):
                    value = f;
                    return true;
                case int i:
                    value = i;
                    return true;
                case long l:
                    value = l;
                    return true;
                case decimal m:
                    value = (double)m;
                    return true;
                case JsonElement je when je.ValueKind == JsonValueKind.Number && je.TryGetDouble(out var jd):
                    value = jd;
                    return true;
                case string s when double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var sd):
                    value = sd;
                    return true;
            }
        }
        value = 0;
        return false;
    }
}
