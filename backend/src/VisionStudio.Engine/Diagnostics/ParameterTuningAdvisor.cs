namespace VisionStudio.Engine.Diagnostics;

/// <summary>
/// 卡尺（measure.caliper 等）一次失败/低质运行的诊断输入。字段均来自执行器既有诊断输出
/// （edgeQuality / signalToNoise / positionUncertainty / ignoredCount / polarity / 过曝比例等）与节点参数。
/// 本阶段用传统统计 + 规则引擎给出诊断与参数建议；后续可把这些结构化结果交给 LLM 做自然语言解释。
/// </summary>
public sealed record CaliperTuningInput(
    string NodeType = "measure.caliper",
    double CurrentEdgeThreshold = 50,
    double CurrentSigma = 2.5,
    double CurrentCaliperWidth = 5,
    int CurrentCaliperCount = 10,
    double MinEdgeContrast = 60,
    double MeanEdgeContrast = 60,
    string ExpectedPolarity = "any",
    string? DetectedPolarity = null,
    double SearchAngleDeg = 90,
    double ExpectedPerpendicularDeg = 90,
    double OverexposedRatio = 0,
    double SubpixelUncertaintyPx = 0,
    double SubpixelUncertaintyLimitPx = 0.5,
    double RoiCoverageRatio = 1,
    double MinRoiCoverageRatio = 0.6,
    int ValidCaliperCount = 10,
    int? MinValidCaliperCount = null,
    int IgnoredCaliperCount = 0);

/// <summary>一条诊断问题：稳定 code + 分级(critical/warning/info) + 可读说明。</summary>
public sealed record TuningIssue(string Code, string Severity, string Message);

/// <summary>一项参数建议（当前值 → 推荐值 + 原因 + 置信度）。用字符串承载，兼容数值与枚举/角度参数。</summary>
public sealed record ParameterRecommendation(string Parameter, string Current, string Recommended, string Reason, double Confidence);

/// <summary>诊断结论：问题清单 + 参数建议表 + 一句话摘要。</summary>
public sealed record TuningAdvice(
    string NodeType,
    IReadOnlyList<TuningIssue> Issues,
    IReadOnlyList<ParameterRecommendation> Recommendations,
    string Summary);

/// <summary>
/// 智能参数调试助手（卡尺第一阶段）：传统算法 + 统计分析 + 规则引擎。
/// 输入一次运行的诊断观测量，输出“问题 + 当前值→推荐值”的可执行建议。纯函数、无原生依赖，可单测。
/// 规则覆盖：ROI 覆盖不足、边缘对比度过低、边缘极性错误、搜索方向错误、图像过曝、
/// 亚像素拟合不稳定、有效卡尺数量不足。
/// </summary>
public static class ParameterTuningAdvisor
{
    private const double DirectionToleranceDeg = 15;
    private const double OverexposureWarningRatio = 0.02;
    private const double MinComfortableCaliperWidth = 12;

    public static TuningAdvice Advise(CaliperTuningInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var issues = new List<TuningIssue>();
        var recommendations = new Dictionary<string, ParameterRecommendation>(StringComparer.Ordinal);

        void AddIssue(string code, string severity, string message) => issues.Add(new TuningIssue(code, severity, message));

        void Recommend(string parameter, string current, string recommended, string reason, double confidence)
        {
            if (recommendations.TryGetValue(parameter, out var existing) && existing.Confidence >= confidence) return;
            recommendations[parameter] = new ParameterRecommendation(parameter, current, recommended, reason, Math.Round(confidence, 2));
        }

        // 1) ROI 是否覆盖目标。
        if (input.RoiCoverageRatio < input.MinRoiCoverageRatio)
            AddIssue("roi-coverage-low", "warning",
                $"ROI 覆盖率 {Pct(input.RoiCoverageRatio)} 低于下限 {Pct(input.MinRoiCoverageRatio)}，可能未覆盖目标边缘；请扩大或平移 ROI。");

        // 2) 边缘对比度是否过低 → 降低边缘阈值、降低平滑 Sigma（避免把弱边缘抹平）。
        if (input.MeanEdgeContrast < input.MinEdgeContrast)
        {
            AddIssue("low-contrast", "warning",
                $"平均边缘对比度 {input.MeanEdgeContrast:0.##} 低于阈值 {input.MinEdgeContrast:0.##}；考虑改善照明，或降低边缘阈值/平滑 Sigma。");
            Recommend("edgeThreshold", Num(input.CurrentEdgeThreshold), Num(Math.Max(1, input.CurrentEdgeThreshold * 0.5)),
                "对比度偏低时降低边缘阈值可保留弱边缘（示例 50→25）。", 0.8);
            Recommend("sigma", Num(input.CurrentSigma), Num(Math.Round(input.CurrentSigma * 0.5, 1)),
                "过大的平滑会抹平弱边缘；适当降低 Sigma（示例 2.5→1.2）。", 0.7);
        }

        // 3) 边缘极性是否错误。
        var expected = NormalizePolarity(input.ExpectedPolarity);
        var detected = NormalizePolarity(input.DetectedPolarity);
        if (expected != "any" && detected is not ("any" or null) && detected != expected)
            AddIssue("polarity-mismatch", "warning",
                $"检测到边缘极性 '{detected}' 与期望 '{expected}' 相反；请反转极性设置。");
        if (expected != "any" && detected is not ("any" or null) && detected != expected)
            Recommend("polarity", expected, detected, "实际边缘极性与期望相反，建议按实际极性采集。", 0.85);

        // 4) 搜索方向是否错误（与目标垂直方向偏差过大）。
        var directionError = AngularDistance180(input.SearchAngleDeg, input.ExpectedPerpendicularDeg);
        if (directionError > DirectionToleranceDeg)
        {
            AddIssue("search-direction", "warning",
                $"搜索方向 {input.SearchAngleDeg:0.#}° 与目标法向 {input.ExpectedPerpendicularDeg:0.#}° 偏差 {directionError:0.#}°，可能沿边缘而非垂直搜索。");
            Recommend("searchAngleDeg", Num(input.SearchAngleDeg), Num(input.ExpectedPerpendicularDeg),
                "搜索线应垂直于被测边界，否则测得的是沿搜索线的倾斜距离。", 0.8);
        }

        // 5) 图像是否过曝。
        if (input.OverexposedRatio > OverexposureWarningRatio)
            AddIssue("overexposed", "warning",
                $"过曝像素占比 {Pct(input.OverexposedRatio)}；饱和像素会丢失边缘梯度，请降低曝光/增益或调整照明。");

        // 6) 亚像素拟合是否稳定 → 增大卡尺宽度（更多像素参与平均，抑制抖动）。
        if (input.SubpixelUncertaintyPx > input.SubpixelUncertaintyLimitPx)
        {
            AddIssue("subpixel-unstable", "warning",
                $"亚像素位置不确定度 {input.SubpixelUncertaintyPx:0.###}px 超过上限 {input.SubpixelUncertaintyLimitPx:0.###}px；拟合不稳定。");
            var widened = Math.Max(MinComfortableCaliperWidth, input.CurrentCaliperWidth * 1.5);
            Recommend("caliperWidth", Num(input.CurrentCaliperWidth), Num(Math.Round(widened)),
                "增大卡尺宽度以平均更多像素、降低亚像素抖动。", 0.75);
        }

        // 7) 有效卡尺数量是否不足 → 增加卡尺数量与宽度。
        var minValid = input.MinValidCaliperCount ?? Math.Max(1, (int)Math.Ceiling(input.CurrentCaliperCount * 0.6));
        if (input.ValidCaliperCount < minValid)
        {
            AddIssue("insufficient-valid-calipers", "critical",
                $"有效卡尺仅 {input.ValidCaliperCount}/{input.CurrentCaliperCount}（下限 {minValid}），有效样本不足会放大噪声与拟合误差。");
            Recommend("caliperCount", Num(input.CurrentCaliperCount), Num(Math.Max(input.CurrentCaliperCount * 3, minValid * 3)),
                "增加卡尺数量以在边缘上取得更多有效样本（示例 10→30）。", 0.9);
            var widened = Math.Max(MinComfortableCaliperWidth, input.CurrentCaliperWidth * 1.5);
            Recommend("caliperWidth", Num(input.CurrentCaliperWidth), Num(Math.Round(widened)),
                "适当增大卡尺宽度，使弱边缘落在有效采样区内（示例 5→12）。", 0.85);
        }

        // 信息：被忽略的卡尺数提示（不单列建议，作为辅助说明）。
        if (input.IgnoredCaliperCount > 0 && input.ValidCaliperCount >= minValid)
            AddIssue("calipers-ignored", "info",
                $"有 {input.IgnoredCaliperCount} 个卡尺被忽略（超出 ROI/图像或未检出边缘）；若持续偏多请检查 ROI 与对比度。");

        var orderedRecommendations = recommendations.Values
            .OrderBy(rec => RecommendationOrder(rec.Parameter))
            .ToArray();
        var summary = issues.Count == 0
            ? "参数看起来合理，未发现明显问题。"
            : $"发现 {issues.Count} 个问题，给出 {orderedRecommendations.Length} 项参数建议。";
        return new TuningAdvice(input.NodeType, issues, orderedRecommendations, summary);
    }

    /// <summary>把诊断结论渲染成可读报告（Markdown 表格：参数 / 当前值 / 推荐值 / 原因）。</summary>
    public static string RenderMarkdown(TuningAdvice advice)
    {
        ArgumentNullException.ThrowIfNull(advice);
        var sb = new System.Text.StringBuilder();
        sb.Append("# 参数调试建议（").Append(advice.NodeType).AppendLine("）");
        sb.AppendLine(advice.Summary);
        sb.AppendLine();
        if (advice.Issues.Count > 0)
        {
            sb.AppendLine("## 诊断问题");
            foreach (var issue in advice.Issues)
                sb.AppendFormat("- [{0}] {1}（{2}）\n", issue.Severity, issue.Message, issue.Code);
            sb.AppendLine();
        }
        if (advice.Recommendations.Count > 0)
        {
            sb.AppendLine("## 参数建议");
            sb.AppendLine("| 参数 | 当前值 | 推荐值 | 原因 |");
            sb.AppendLine("|---|---|---|---|");
            foreach (var rec in advice.Recommendations)
                sb.AppendFormat("| {0} | {1} | {2} | {3} |\n", rec.Parameter, rec.Current, rec.Recommended, rec.Reason);
        }
        return sb.ToString();
    }

    private static string NormalizePolarity(string? polarity)
    {
        var value = (polarity ?? "any").Trim().ToLowerInvariant();
        return value switch
        {
            "positivedarktolight" or "darktolight" or "positive" => "darkToLight",
            "negativelighttodark" or "lighttodark" or "negative" => "lightToDark",
            "any" or "both" or "bidirectional" => "any",
            _ => value
        };
    }

    private static double AngularDistance180(double a, double b)
    {
        var diff = Math.Abs(a - b) % 180;
        return diff > 90 ? 180 - diff : diff;
    }

    private static int RecommendationOrder(string parameter) => parameter switch
    {
        "roi" => 0,
        "edgeThreshold" => 1,
        "sigma" => 2,
        "polarity" => 3,
        "searchAngleDeg" => 4,
        "caliperWidth" => 5,
        "caliperCount" => 6,
        _ => 9
    };

    private static string Num(double value) => value.ToString("0.###");

    private static string Pct(double ratio) => (ratio * 100).ToString("0.#") + "%";
}