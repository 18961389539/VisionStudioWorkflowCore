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
        RequireFiniteIfPresent(input.FitError, nameof(input.FitError));
        RequireFinite(input.MinContrast, nameof(input.MinContrast));
        RequireFiniteIfPresent(input.MeanEdgeContrast, nameof(input.MeanEdgeContrast));
        RequireFinite(input.RadialBand, nameof(input.RadialBand));
        RequireFinite(input.Sigma, nameof(input.Sigma));
        RequireFiniteIfPresent(input.OverexposedRatio, nameof(input.OverexposedRatio));

        var findings = new List<CircleDiagnosticFinding>();
        var recommendations = new Dictionary<string, CircleParameterRecommendation>(StringComparer.Ordinal);
        var evidence = new List<string>
        {
            $"found={input.Found}",
            $"caliperCount={input.CaliperCount}",
            $"minContrast={Format(input.MinContrast)}",
            $"radialBand={Format(input.RadialBand)}px"
        };
        if (input.ValidCaliperCount is { } validCountEvidence)
            evidence.Add($"validCalipers={validCountEvidence}/{input.CaliperCount}");
        if (input.FitError is { } fitErrorEvidence)
            evidence.Add($"fitError={Format(fitErrorEvidence)}px");
        if (input.MeanEdgeContrast is { } contrastEvidence)
            evidence.Add($"meanEdgeContrast={Format(contrastEvidence)}");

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

        // 1) 有效边缘点不足：缺失值不默认填 0，仅在有观测值时判断。
        var minimumValid = Math.Max(3, (int)Math.Ceiling(input.CaliperCount * 0.6));
        if (input.ValidCaliperCount is { } validCalipers && validCalipers < minimumValid)
        {
            AddFinding(
                "insufficient-valid-calipers",
                "Critical",
                $"有效卡尺仅 {validCalipers}/{input.CaliperCount}（下限 {minimumValid}），"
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

        // 2) 平均边缘对比度低于阈值（缺失值不参与判断）。
        if (input.MeanEdgeContrast is { } meanEdgeContrast && meanEdgeContrast < input.MinContrast)
        {
            AddFinding(
                "low-edge-contrast",
                "Warning",
                $"平均边缘对比度 {Format(meanEdgeContrast)} 低于阈值 {Format(input.MinContrast)}；"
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
        if (input.OverexposedRatio is { } overexposedRatio && overexposedRatio > OverexposureWarningRatio)
        {
            AddFinding(
                "overexposed",
                "Warning",
                $"过曝像素占比 {Percent(overexposedRatio)}；饱和区域没有可用的灰度梯度，"
                + "请降低曝光/增益或调整右侧光源角度。");
            evidence.Add($"overexposedRatio={Percent(overexposedRatio)}");
        }

        // 4) 拟合残差超过质量门限：建议开启鲁棒拟合并适度扩大离群点剔除。
        if (input.MaxFitErrorLimit > 0 && input.FitError is { } fitError && fitError > input.MaxFitErrorLimit)
        {
            AddFinding(
                "high-fit-residual",
                "Critical",
                $"拟合残差 {Format(fitError)}px 超过门限 {Format(input.MaxFitErrorLimit)}px；"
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
            var excess = maxGap - maxGapLimit;
            AddFinding(
                "angular-gap-large",
                input.Found ? "Warning" : "Critical",
                $"最大角度缺口 {Format(maxGap)}° 超过允许值 {Format(maxGapLimit)}°（超出 {Format(excess)}°）；请检查缺口方向是否存在遮挡或反光。");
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
            if (average > 0 && input.FitError is { } currentFitError && currentFitError > average * 2 && currentFitError > 0.01)
            {
                AddFinding(
                    "historical-regression",
                    "Warning",
                    $"当前拟合残差 {Format(currentFitError)}px 是历史成功样本均值 {Format(average)}px 的 "
                    + $"{Format(currentFitError / average)} 倍，说明本次是相对历史基线的退化。");
            }
        }

        if (input.RecentFailures is { Count: > 0 })
            evidence.Add($"recentFailureSamples={input.RecentFailures.Count}");

        if (!input.Found && findings.All(finding => finding.Severity != "Critical"))
        {
            AddFinding("circle-not-found", "Critical", "本次运行未找到圆，请结合角度缺口、有效点数与失败原因排查遮挡或边缘质量问题。");
        }

        if (findings.Count == 0)
        {
            AddFinding("no-obvious-issue", "Info", "参数与拟合质量未触发任何规则阈值，建议直接用数据集验证确认稳定性。");
        }

        var severity = findings.Any(finding => finding.Severity == "Critical")
            ? "Critical"
            : findings.Any(finding => finding.Severity == "Warning") ? "Warning" : "Info";
        var summary = BuildSummary(input, findings, recommendations.Count);
        var ordered = recommendations.Values.OrderBy(rec => Order(rec.Parameter)).ToArray();
        var metrics = BuildMetrics(input, minimumValid);
        return new CircleDiagnosticAnalysis(
            input.NodeId,
            input.NodeType,
            severity,
            summary,
            findings,
            ordered,
            evidence,
            metrics);
    }

    private static IReadOnlyList<CircleDiagnosticMetric> BuildMetrics(CircleDiagnosticInput input, int minimumValid)
    {
        var metrics = new List<CircleDiagnosticMetric>
        {
            new(
                Name: "是否找到圆",
                ActualValue: input.Found ? "是" : "否",
                AllowedValue: "是",
                Deviation: input.Found ? "0" : "未找到",
                DataSource: "本次运行结果",
                Validity: "有效",
                IsOutOfLimit: input.Found ? "否" : "是")
        };

        if (input.ValidCaliperCount is { } validCalipers)
        {
            metrics.Add(new CircleDiagnosticMetric(
                Name: "参与拟合点数",
                ActualValue: $"{validCalipers}/{input.CaliperCount}",
                AllowedValue: $">= {minimumValid}",
                Deviation: validCalipers >= minimumValid ? "0" : $"{validCalipers - minimumValid}",
                DataSource: "本次运行结果",
                Validity: "有效",
                IsOutOfLimit: validCalipers < minimumValid ? "是" : "否"));
        }
        else
        {
            metrics.Add(new CircleDiagnosticMetric(
                Name: "参与拟合点数",
                ActualValue: null,
                AllowedValue: $">= {minimumValid}",
                Deviation: null,
                DataSource: "缺失",
                Validity: "缺失",
                IsOutOfLimit: "-"));
        }

        var hasGapLimit = input.MaxAngularGapLimitDeg is > 0;
        if (input.MaxAngularGapDeg is { } maxGap)
        {
            var limit = input.MaxAngularGapLimitDeg ?? 0;
            metrics.Add(new CircleDiagnosticMetric(
                Name: "最大角度缺口",
                ActualValue: $"{Format(maxGap)}°",
                AllowedValue: hasGapLimit ? $"{Format(limit)}°" : null,
                Deviation: hasGapLimit ? FormatSigned(maxGap - limit, "°") : null,
                DataSource: "本次运行结果",
                Validity: "有效",
                IsOutOfLimit: hasGapLimit ? (maxGap > limit ? "是" : "否") : "-"));
        }
        else
        {
            metrics.Add(new CircleDiagnosticMetric(
                Name: "最大角度缺口",
                ActualValue: null,
                AllowedValue: hasGapLimit ? $"{Format(input.MaxAngularGapLimitDeg!.Value)}°" : null,
                Deviation: null,
                DataSource: "缺失",
                Validity: "缺失",
                IsOutOfLimit: "-"));
        }

        var hasCoverageLimit = input.MinCoverageDegLimit is > 0;
        metrics.Add(input.CoverageDeg is { } coverage
            ? new CircleDiagnosticMetric(
                Name: "角度覆盖",
                ActualValue: $"{Format(coverage)}°",
                AllowedValue: hasCoverageLimit ? $">= {Format(input.MinCoverageDegLimit!.Value)}°" : null,
                Deviation: hasCoverageLimit ? FormatSigned(coverage - input.MinCoverageDegLimit!.Value, "°") : null,
                DataSource: "本次运行结果",
                Validity: "有效",
                IsOutOfLimit: hasCoverageLimit ? (coverage < input.MinCoverageDegLimit!.Value ? "是" : "否") : "-")
            : new CircleDiagnosticMetric(
                Name: "角度覆盖",
                ActualValue: null,
                AllowedValue: hasCoverageLimit ? $">= {Format(input.MinCoverageDegLimit!.Value)}°" : null,
                Deviation: null,
                DataSource: "缺失",
                Validity: "缺失",
                IsOutOfLimit: "-"));

        var hasFitErrorLimit = input.MaxFitErrorLimit > 0;
        metrics.Add(input.FitError is { } fitError
            ? new CircleDiagnosticMetric(
                Name: "拟合残差",
                ActualValue: $"{Format(fitError)}px",
                AllowedValue: hasFitErrorLimit ? $"{Format(input.MaxFitErrorLimit)}px" : null,
                Deviation: hasFitErrorLimit ? FormatSigned(fitError - input.MaxFitErrorLimit, "px") : null,
                DataSource: "本次运行结果",
                Validity: "有效",
                IsOutOfLimit: hasFitErrorLimit ? (fitError > input.MaxFitErrorLimit ? "是" : "否") : "-")
            : new CircleDiagnosticMetric(
                Name: "拟合残差",
                ActualValue: null,
                AllowedValue: hasFitErrorLimit ? $"{Format(input.MaxFitErrorLimit)}px" : null,
                Deviation: null,
                DataSource: "缺失",
                Validity: "缺失",
                IsOutOfLimit: "-"));

        metrics.Add(input.MeanEdgeContrast is { } meanContrast
            ? new CircleDiagnosticMetric(
                Name: "平均边缘对比度",
                ActualValue: Format(meanContrast),
                AllowedValue: $">= {Format(input.MinContrast)}",
                Deviation: FormatSigned(meanContrast - input.MinContrast),
                DataSource: "本次运行结果",
                Validity: "有效",
                IsOutOfLimit: meanContrast < input.MinContrast ? "是" : "否")
            : new CircleDiagnosticMetric(
                Name: "平均边缘对比度",
                ActualValue: null,
                AllowedValue: $">= {Format(input.MinContrast)}",
                Deviation: null,
                DataSource: "缺失",
                Validity: "缺失",
                IsOutOfLimit: "-"));

        if (input.OverexposedRatio is { } overexposed)
        {
            metrics.Add(new CircleDiagnosticMetric(
                Name: "过曝比例",
                ActualValue: Percent(overexposed),
                AllowedValue: $"<= {Percent(OverexposureWarningRatio)}",
                Deviation: FormatSigned((overexposed - OverexposureWarningRatio) * 100, "%"),
                DataSource: "本次运行结果",
                Validity: "有效",
                IsOutOfLimit: overexposed > OverexposureWarningRatio ? "是" : "否"));
        }

        return metrics;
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
        var prefix = input.Found ? "本次检测虽通过，但存在质量风险" : "检测失败原因分析（未找到圆）";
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

    private static string FormatSigned(double value, string suffix = "")
    {
        var prefix = value > 0 ? "+" : string.Empty;
        return $"{prefix}{Format(value)}{suffix}";
    }

    private static void RequireFinite(double value, string name)
    {
        if (!double.IsFinite(value)) throw new ArgumentException($"{name} must be finite.", name);
    }

    private static void RequireFiniteIfPresent(double? value, string name)
    {
        if (value is { } present && !double.IsFinite(present))
            throw new ArgumentException($"{name} must be finite.", name);
    }
}