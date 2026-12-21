namespace VisionStudio.Engine.Matching;

/// <summary>模板质量指标输入（由模板图像质量评估产出，纯数据，便于单测与跨层复用）。</summary>
public sealed record TemplateQualityInput(
    double StdDev,
    double DynamicRange,
    double ContrastScore,
    double EdgeDensity,
    double GradientDirectionEntropyNormalized,
    double Uniqueness,
    double SymmetryRisk,
    double BackgroundLeakage,
    bool BorderTruncated,
    double BlurScore,
    double SaturationRatio,
    int Width,
    int Height);

/// <summary>模板创建向导的一条告警。</summary>
public sealed record TemplateIssue(string Code, string Severity, string Message, string Guidance);

/// <summary>模板匹配参数的自动建议。</summary>
public sealed record TemplateRecommendations(int PyramidLevels, double AngleStepDeg, int CandidateCount, double MinScore);

/// <summary>模板质量评分报告。</summary>
public sealed record TemplateQualityReport(
    double OverallScore,
    string Grade,
    IReadOnlyList<TemplateIssue> Issues,
    TemplateRecommendations Recommendations);

/// <summary>
/// 模板创建顾问：把质量指标转成 0..100 评分、可执行的告警与参数建议。
/// 对应“模板质量评分 / 创建向导提示纹理不足·对称过强·有效边缘不足 / 自动金字塔层数 / 自动角度步长 / 多候选”。
/// 纯函数、无原生依赖。
/// </summary>
public static class TemplateCreationAdvisor
{
    public static TemplateQualityReport Evaluate(TemplateQualityInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var contrast = Clamp01(input.ContrastScore);
        var edges = Clamp01(input.EdgeDensity / 0.08); // 8% 边缘密度视为满分
        var uniqueness = Clamp01(input.Uniqueness);
        var symmetry = Clamp01(1 - input.SymmetryRisk);
        var background = Clamp01(1 - input.BackgroundLeakage);
        var sharpness = Clamp01(1 - input.BlurScore);

        var score = 100 * (0.20 * contrast + 0.20 * edges + 0.20 * uniqueness
                           + 0.15 * symmetry + 0.10 * background + 0.15 * sharpness);
        score = Math.Round(score, 2);
        var grade = score >= 85 ? "A" : score >= 70 ? "B" : score >= 50 ? "C" : "D";

        var issues = new List<TemplateIssue>();
        void Add(string code, string severity, string message, string guidance)
            => issues.Add(new TemplateIssue(code, severity, message, guidance));

        if (input.ContrastScore < 0.25 || input.StdDev < 8)
            Add("low-contrast", "high", "纹理/对比度不足", "换用纹理更丰富的区域或增强照明，避免模板与背景灰度接近。");
        if (input.EdgeDensity < 0.02)
            Add("insufficient-edges", "high", "有效边缘不足", "包含更多清晰边缘/角点，或缩小 ROI 以提升边缘占比。");
        if (input.GradientDirectionEntropyNormalized < 0.35)
            Add("single-direction", "medium", "纹理方向过于单一", "加入不同方向的边缘特征，降低沿单一方向滑移的误匹配。");
        if (input.SymmetryRisk >= 0.9)
            Add("too-symmetric", "high", "对称性过强", "避开高度对称区域，或保留可区分的不对称特征，避免 180°/镜像误匹配。");
        if (input.Uniqueness < 0.3)
            Add("repeated-texture", "high", "重复纹理/唯一性不足", "模板含周期性重复图案，易多点命中；扩大或更换到唯一性更高的区域。");
        if (input.BackgroundLeakage > 0.5)
            Add("background-leak", "medium", "背景占比过高", "收紧模板到工件本体，减少背景进入模板导致的光照敏感。");
        if (input.BorderTruncated)
            Add("border-truncated", "medium", "模板边界被截断", "扩大 ROI，避免特征在模板边界被切断。");
        if (input.BlurScore > 0.6)
            Add("blurry", "high", "模板模糊", "重新对焦/缩短曝光或更换清晰样本重建模板。");
        if (input.SaturationRatio > 0.1)
            Add("saturation", "medium", "过曝/欠曝", "调整曝光或光源，避免高光/暗部被裁剪丢失灰度层次。");

        var maxDimension = Math.Max(input.Width, input.Height);
        var pyramid = maxDimension >= 512 ? 4 : maxDimension >= 256 ? 3 : maxDimension >= 128 ? 2 : 1;
        if (input.EdgeDensity < 0.02 || input.ContrastScore < 0.25) pyramid = Math.Max(1, pyramid - 1);
        if (input.StdDev < 4) pyramid = 1;

        var angleStep = input.Height <= 128 ? 0.5 : input.EdgeDensity >= 0.05 ? 1.0 : 2.0;
        if (input.SymmetryRisk >= 0.9) angleStep = Math.Min(angleStep, 0.5);

        var candidates = input.Uniqueness < 0.3 || input.SymmetryRisk >= 0.9 ? 5
            : input.SymmetryRisk >= 0.7 ? 3 : 2;
        var minScore = input.ContrastScore < 0.25 ? 0.6 : 0.75;

        return new TemplateQualityReport(score, grade, issues,
            new TemplateRecommendations(pyramid, Math.Round(angleStep, 3), candidates, minScore));
    }

    private static double Clamp01(double value)
        => double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
}