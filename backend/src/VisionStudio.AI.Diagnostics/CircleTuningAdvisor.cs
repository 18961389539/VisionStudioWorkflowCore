using System.Globalization;
using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Diagnostics;

/// <summary>
/// 圆拟合参数诊断的确定性规则引擎（第一阶段核心）。
///
/// 设计原则：
/// 1. 所有建议数值由这里的规则/统计得出，LLM 只能解释不能修改；
/// 2. 输入只包含结构化观测量与历史样本摘要，不含图像像素，客户图像默认留在本地；
/// 3. 纯函数、无外部依赖，可离线运行并单测。
/// </summary>
public static class CircleTuningAdvisor
{
    private const double OverexposureWarningRatio = 0.02;
    private const int MaxCaliperCount = 361;
    private const int MaxFitOutliers = 16;
    private const double MinimumSigma = 0.4;

    public static CircleDiagnosticAnalysis Advise(CircleDiagnosticInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (string.IsNullOrWhiteSpace(input.NodeId))
            throw new ArgumentException("NodeId is required.", nameof(input));
        RequireFinite(input.NominalRadius, nameof(input.NominalRadius));
        RequireFinite(input.FitError, nameof(input.FitError));
        RequireFinite(input.MinContrast, nameof(input.MinContrast));
        RequireFinite(input.MeanEdgeContrast, nameof(input.MeanEdgeContrast));
        RequireFinite(input.RadialBand, nameof(input.RadialBand));
        RequireFinite(input.Sigma, nameof(input.Sigma));

        var findings = new List<CircleDiagnosticFinding>();
        var recommendations = new Dictionary<string, CircleParameterRecommendation>(StringComparer.Ordinal);
        var evidence = new List<string>
        {
            $"validCalipers={input.ValidCaliperCount}/{input.CaliperCount}",
            $"fitError={Format(input.FitError)}px",
            $"meanEdgeContrast={Format(input.MeanEdgeContrast)}",
            $"minContrast={Format(input.MinContrast)}",
            $"radialBand={Format(input.RadialBand)}px"
        };

        void AddFinding(string reasonCode, string severity, string message)
            => findings.Add(new CircleDiagnosticFinding(reasonCode, severity, message));

        void Recommend(
            string parameter,
            string current,
            string recommended,
            string reason,
            double confidence,
            string risk)
        {
            var candidate = new CircleParameterRecommendation(
                parameter, current, recommended, reason, Math.Round(confidence, 2), risk);
            if (!recommendations.TryGetValue(parameter, out var existing) || existing.Confidence <= candidate.Confidence)
                recommendations[parameter] = candidate;
        }

        if (!string.IsNullOrWhiteSpace(input.FailureReason))
        {
            AddFinding(
                "runtime-failure",
                "Critical",
                $"运行报告给出失败原因“{DescribeFailure(input.FailureReason)}”；以下建议先解决该原因，再验证拟合质量。");
        }

        // 1) 有效边缘点不足：优先增加采样数量与径向搜索带，并保留弱边缘。
        var minimumValid = Math.Max(3, (int)Math.Ceiling(input.CaliperCount * 0.6));
        if (input.ValidCaliperCount < minimumValid)
        {
            AddFinding(
                "insufficient-valid-calipers",
                "Critical",
                $"有效卡尺仅 {input.ValidCaliperCount}/{input.CaliperCount}（下限 {minimumValid}），"
                + "有效边缘点不足会放大噪声并让圆拟合失去约束。");
            var suggestedCount = Math.Min(MaxCaliperCount, Math.Max(input.CaliperCount * 2, minimumValid * 3));
            Recommend(
                "caliperCount",
                Integer(input.CaliperCount),
                Integer(suggestedCount),
                "增加径向卡尺数量，在圆弧上取得更多有效边缘样本（示例 72→144）。",
                0.92,
                "Low");
            Recommend(
                "radialBand",
                Number(input.RadialBand),
                Number(Math.Min(500, Math.Max(input.RadialBand * 1.5, input.RadialBand + 4))),
                "适度扩大径向搜索带，让弱边缘落入采样范围（示例 8→12px）。",
                0.86,
                "Low");
            Recommend(
                "minContrast",
                Number(input.MinContrast),
                Number(Math.Max(1, Math.Round(input.MinContrast * 0.6))),
                "降低最小对比度阈值以保留弱边缘；调整后必须用历史样本回归验证（示例 8→5）。",
                0.78,
                "Medium");
            evidence.Add($"minimumValidCalipers={minimumValid}");
        }

        // 2) 平均边缘对比度低于阈值。
        if (input.MeanEdgeContrast < input.MinContrast)
        {
            AddFinding(
                "low-edge-contrast",
                "Warning",
                $"平均边缘对比度 {Format(input.MeanEdgeContrast)} 低于阈值 {Format(input.MinContrast)}；"
                + "先排查照明与曝光，再考虑降低阈值或平滑。");
            Recommend(
                "minContrast",
                Number(input.MinContrast),
                Number(Math.Max(1, Math.Round(input.MinContrast * 0.6))),
                "对比度偏低时降低边缘阈值可保留弱边缘（示例 8→5）。",
                0.8,
                "Medium");
            Recommend(
                "sigma",
                Number(input.Sigma),
                Number(Math.Max(MinimumSigma, Math.Round(input.Sigma * 0.5, 1))),
                "降低高斯平滑，避免弱边缘被抹平（示例 1.0→0.5）。",
                0.7,
                "Low");
        }

        // 3) 图像过曝：饱和像素会直接丢失边缘梯度，这是光源/曝光问题，不应由节点参数硬扛。
        if (input.OverexposedRatio > OverexposureWarningRatio)
        {
            AddFinding(
                "overexposed",
                "Warning",
                $"过曝像素占比 {Percent(input.OverexposedRatio)}；饱和区域没有可用的灰度梯度，"
                + "请降低曝光/增益或调整右侧光源角度。");
            evidence.Add($"overexposedRatio={Percent(input.OverexposedRatio)}");
        }

        // 4) 拟合残差超过质量门限：建议开启鲁棒拟合并适度扩大离群点剔除。
        if (input.MaxFitErrorLimit > 0 && input.FitError > input.MaxFitErrorLimit)
        {
            AddFinding(
                "high-fit-residual",
                "Critical",
                $"拟合残差 {Format(input.FitError)}px 超过门限 {Format(input.MaxFitErrorLimit)}px；"
                + "可能存在反光、局部缺边或错误边缘点。");
            Recommend(
                "maxFitOutliers",
                Integer(input.MaxFitOutliers),
                Integer(Math.Min(MaxFitOutliers, input.MaxFitOutliers + 2)),
                "允许剔除更多离群边缘点后再拟合（示例 2→4）。",
                0.82,
                "Medium");
            Recommend(
                "fitOutlierThreshold",
                Number(input.FitOutlierThreshold),
                Number(Math.Round(input.FitOutlierThreshold * 1.5, 2)),
                "适度放宽单点残差阈值，避免真实边缘被过早判为离群（示例 2→3px）。",
                0.74,
                "Medium");
            if (!string.Equals(input.AcceptanceMetric, "robust", StringComparison.OrdinalIgnoreCase))
            {
                Recommend(
                    "acceptanceMetric",
                    input.AcceptanceMetric,
                    "robust",
                    "开启鲁棒拟合（按内点 RMS 验收），降低局部反光对整体判定的影响。",
                    0.8,
                    "Medium");
            }
        }

        // 5) 拟合半径偏离名义半径：可能是产品换型、镜头变化或搜索带错误。
        if (input.FitRadiusTolerance > 0 && input.FittedRadius is { } fittedRadius
            && Math.Abs(fittedRadius - input.NominalRadius) > input.FitRadiusTolerance)
        {
            AddFinding(
                "radius-out-of-tolerance",
                "Warning",
                $"拟合半径 {Format(fittedRadius)}px 与名义半径 {Format(input.NominalRadius)}px 相差 "
                + $"{Format(Math.Abs(fittedRadius - input.NominalRadius))}px，超过容差 {Format(input.FitRadiusTolerance)}px。");
            Recommend(
                "radius",
                Number(input.NominalRadius),
                Number(Math.Round(fittedRadius, 3)),
                "仅在确认产品换型或镜头未变化后，把名义半径更新为当前稳定拟合值；否则应先检查 ROI/搜索带。",
                0.65,
                "High");
        }

        // 6) 角度覆盖不足：提示遮挡/ROI 只覆盖局部圆弧，而不是直接放宽质量门限。
        if (input.MinCoverageDegLimit is { } minCoverage && input.CoverageDeg is { } coverage
            && minCoverage > 0 && coverage < minCoverage)
        {
            AddFinding(
                "low-angular-coverage",
                "Warning",
                $"有效边缘角度覆盖 {Format(coverage)}° 低于要求 {Format(minCoverage)}°；"
                + "常见原因是 ROI 只覆盖局部圆弧、工件遮挡或一侧反光。");
            evidence.Add($"coverageDeg={Format(coverage)}/{Format(minCoverage)}");
        }

        if (input.MaxAngularGapLimitDeg is { } maxGapLimit && input.MaxAngularGapDeg is { } maxGap
            && maxGapLimit > 0 && maxGap > maxGapLimit)
        {
            AddFinding(
                "angular-gap-large",
                "Warning",
                $"最大角度缺口 {Format(maxGap)}° 超过上限 {Format(maxGapLimit)}°；请检查缺口方向是否存在遮挡或反光。");
            evidence.Add($"maxAngularGapDeg={Format(maxGap)}/{Format(maxGapLimit)}");
        }

        // 7) 历史样本对照：只说事实，不自动把历史最优值套到当前产品上。
        var successful = input.SuccessfulSamples?.Where(sample =>
            string.Equals(sample.Outcome, "OK", StringComparison.OrdinalIgnoreCase)
            && sample.FitError is > 0).ToArray() ?? [];
        if (successful.Length >= 2)
        {
            var average = successful.Average(sample => sample.FitError!.Value);
            evidence.Add($"historicalOkSamples={successful.Length},avgFitError={Format(average)}px");
            if (average > 0 && input.FitError > average * 2 && input.FitError > 0.01)
            {
                AddFinding(
                    "historical-regression",
                    "Warning",
                    $"当前拟合残差 {Format(input.FitError)}px 是历史成功样本均值 {Format(average)}px 的 "
                    + $"{Format(input.FitError / average)} 倍，说明本次是相对历史基线的退化。");
            }
        }

        if (input.RecentFailures is { Count: > 0 })
            evidence.Add($"recentFailureSamples={input.RecentFailures.Count}");

        if (findings.Count == 0)
        {
            AddFinding("no-obvious-issue", "Info", "参数与拟合质量未触发任何规则阈值，建议直接用数据集验证确认稳定性。");
        }

        var severity = findings.Any(finding => finding.Severity == "Critical")
            ? "Critical"
            : findings.Any(finding => finding.Severity == "Warning") ? "Warning" : "Info";
        var summary = BuildSummary(input, findings, recommendations.Count);
        var ordered = recommendations.Values.OrderBy(rec => Order(rec.Parameter)).ToArray();
        return new CircleDiagnosticAnalysis(
            input.NodeId,
            input.NodeType,
            severity,
            summary,
            findings,
            ordered,
            evidence);
    }

    private static string BuildSummary(
        CircleDiagnosticInput input,
        IReadOnlyList<CircleDiagnosticFinding> findings,
        int recommendationCount)
    {
        if (findings.All(finding => finding.Severity == "Info"))
            return "未发现明显问题：当前参数未触发诊断规则，建议用历史样本或验证数据集确认稳定性。";

        var primary = findings.FirstOrDefault(finding => finding.Severity == "Critical")
            ?? findings.First(finding => finding.Severity == "Warning");
        var prefix = input.Found ? "本次检测虽通过，但存在质量风险" : "检测失败原因分析";
        return $"{prefix}：{primary.Message} 共发现 {findings.Count} 个问题，给出 {recommendationCount} 项参数建议。";
    }

    private static string DescribeFailure(string reason) => reason.Trim().ToLowerInvariant() switch
    {
        "insufficient-valid-calipers" => "有效卡尺数量不足",
        "too-few-edge-points" => "边缘点少于 3 个",
        "fit-error-exceeds-tolerance" => "拟合误差超出容差",
        "fitted-radius-outside-tolerance" => "拟合半径超出容差",
        "all-spokes-exceed-max-radius-deviation" => "所有候选均超过半径偏差",
        "search-region-outside-image" => "搜索区域位于图像外",
        "search-region-clipped-too-short" => "搜索区域裁切后过短",
        "degenerate-circle-fit" => "测点分布无法稳定拟合圆",
        _ => reason
    };

    private static int Order(string parameter) => parameter switch
    {
        "caliperCount" => 0,
        "radialBand" => 1,
        "minContrast" => 2,
        "sigma" => 3,
        "maxFitOutliers" => 4,
        "fitOutlierThreshold" => 5,
        "acceptanceMetric" => 6,
        "radius" => 7,
        _ => 9
    };

    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static string Integer(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Format(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static string Percent(double ratio) => (ratio * 100).ToString("0.##", CultureInfo.InvariantCulture) + "%";

    private static void RequireFinite(double value, string name)
    {
        if (!double.IsFinite(value)) throw new ArgumentException($"{name} must be finite.", name);
    }
}