using VisionStudio.Optimization;

namespace VisionStudio.AI.Workflow;

/// <summary>
/// 定位与检测算法推荐引擎：
/// 结合识别出的检测目标、图像质量分析报告与节拍/旋转约束，
/// 为每个子目标推荐定位算法、检测算法组合及自动参数搜索空间。
/// </summary>
public sealed class AlgorithmRecommendationEngine
{
    public IReadOnlyList<AlgorithmRecommendation> Recommend(
        RequirementParseResult parsed,
        ImageQualityReport? quality)
    {
        ArgumentNullException.ThrowIfNull(parsed);
        var lowContrast = quality is { AnalyzedCount: > 0, AverageContrast: < 22 };
        var lowSharpness = quality is { AnalyzedCount: > 0, AverageSharpness: < 45 };
        var hasOverexposure = quality is { AnalyzedCount: > 0, MaxOverexposedRatio: > 0.08 };
        var fastCycleRequired = parsed.MaxCycleTimeMs is > 0 and <= 60;
        var hasAny3D = quality?.SampleMetrics.Any(m => m.HasDepthChannel) ?? false;

        var recommendations = new List<AlgorithmRecommendation>(parsed.Targets.Count);
        foreach (var target in parsed.Targets)
        {
            switch (target.Category)
            {
                case InspectionTargetCategory.Localization:
                {
                    var minScore = lowContrast || lowSharpness ? 0.55 : 0.68;
                    var rationale = $"允许旋转 ±{parsed.AllowedRotationDeg:0.#}°，"
                        + (lowContrast ? "样本对比度偏低，适当下调匹配阈值至 0.55 并建议前置对比度增强。" : "采用模板定位保证旋转/平移下各子 ROI 对齐。");
                    recommendations.Add(new AlgorithmRecommendation(
                        target.TargetId,
                        target.Name,
                        "match.template",
                        ["match.template"],
                        rationale,
                        new Dictionary<string, ParameterRange>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["minScore"] = new("minScore", Math.Max(0.4, minScore - 0.1), 0.85, 0.05, minScore)
                        }));
                    break;
                }
                case InspectionTargetCategory.MissingComponent:
                {
                    var algos = lowContrast
                        ? new[] { "image.threshold", "region.blob", "value.range" }
                        : new[] { "region.blob", "value.range" };
                    var rationale = "缺针/缺失类目标适合通过阈值分割 + Blob 连通域计数/面积判定；"
                        + (hasOverexposure ? "存在局部反光，搜索范围放宽面积下限并过滤高光伪影。" : "参数搜索聚焦 minArea 与灰度阈值。");
                    recommendations.Add(new AlgorithmRecommendation(
                        target.TargetId,
                        target.Name,
                        "match.template",
                        algos,
                        rationale,
                        new Dictionary<string, ParameterRange>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["minArea"] = new("minArea", 20, 300, 40, 60),
                            ["thresholdMin"] = new("thresholdMin", 40, 180, 20, 85)
                        }));
                    break;
                }
                case InspectionTargetCategory.AlignmentOrAngle:
                {
                    var algos = fastCycleRequired
                        ? new[] { "measure.caliperCircle", "value.range" }
                        : new[] { "measure.caliperCircle", "measure.circleSpacing", "value.range" };
                    var rationale = "歪针/偏移类目标需亚像素边缘定位与中心距/偏转角校验，采用卡尺圆拟合 + 间距范围判定。";
                    recommendations.Add(new AlgorithmRecommendation(
                        target.TargetId,
                        target.Name,
                        "match.template",
                        algos,
                        rationale,
                        new Dictionary<string, ParameterRange>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["minContrast"] = new("minContrast", lowContrast ? 4 : 8, 28, 4, lowContrast ? 6 : 10),
                            ["maxFitError"] = new("maxFitError", 0.5, 3.0, 0.5, 1.0)
                        }));
                    break;
                }
                case InspectionTargetCategory.HeightOr3D:
                {
                    var algos = hasAny3D
                        ? new[] { "threed.planeFit", "value.range" }
                        : new[] { "measure.caliperCircle", "value.range" };
                    var rationale = hasAny3D
                        ? "样本含 3D 深度通道，推荐 3D 平面度/高度拟合 + 公差范围判定。"
                        : "当前样本仅含 2D 图像，暂以 2D 针尖投影/卡尺高度代理分支运行，生产前建议接入 3D 线激光/结构光通道。";
                    recommendations.Add(new AlgorithmRecommendation(
                        target.TargetId,
                        target.Name,
                        "match.template",
                        algos,
                        rationale,
                        new Dictionary<string, ParameterRange>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["minContrast"] = new("minContrast", 6, 24, 3, 10)
                        }));
                    break;
                }
                case InspectionTargetCategory.SurfaceDefect:
                {
                    var algos = fastCycleRequired
                        ? new[] { "image.threshold", "region.blob" }
                        : new[] { "image.threshold", "region.blob", "value.range" };
                    var rationale = "壳体破损/裂纹属于表面区域异常，推荐阈值分割 + Blob 异常面积统计"
                        + (hasOverexposure ? "（已针对高反光放宽灰度上限）。" : "。");
                    recommendations.Add(new AlgorithmRecommendation(
                        target.TargetId,
                        target.Name,
                        "match.template",
                        algos,
                        rationale,
                        new Dictionary<string, ParameterRange>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["thresholdMin"] = new("thresholdMin", 30, 190, 20, 85),
                            ["minArea"] = new("minArea", 30, 500, 50, 80)
                        }));
                    break;
                }
                default:
                {
                    recommendations.Add(new AlgorithmRecommendation(
                        target.TargetId,
                        target.Name,
                        "match.template",
                        ["image.threshold", "value.range"],
                        "通用阈值/尺寸检测分支，自动搜索阈值与判别边界。",
                        new Dictionary<string, ParameterRange>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["thresholdMin"] = new("thresholdMin", 50, 200, 25, 85)
                        }));
                    break;
                }
            }
        }

        return recommendations;
    }
}
