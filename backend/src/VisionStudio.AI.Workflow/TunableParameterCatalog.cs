namespace VisionStudio.AI.Workflow;

public sealed record TunableParameterRule(
    string ParameterName,
    bool Allowed,
    double Min,
    double Max,
    double Step,
    string Reason);

/// <summary>
/// 节点级可调参数白名单与建议搜索范围：
/// 禁止自动调参修改 ROI 几何位置（centerX/centerY）、工件名义尺寸（radius）与图纸公差（value.range 的 min/max）。
/// </summary>
public static class TunableParameterCatalog
{
    private static readonly IReadOnlyDictionary<string, TunableParameterRule[]> RulesByNodeType =
        new Dictionary<string, TunableParameterRule[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["measure.caliperCircle"] =
            [
                new("centerX", false, 0, 0, 0, "默认禁止：单独进行 ROI 优化"),
                new("centerY", false, 0, 0, 0, "默认禁止：单独进行 ROI 优化"),
                new("radius", false, 0, 0, 0, "默认禁止：由工件确定"),
                new("minContrast", true, 4, 30, 2, "边缘对比度阈值"),
                new("sigma", true, 0.5, 3.0, 0.5, "高斯平滑系数"),
                new("caliperCount", true, 36, 180, 12, "径向卡尺采样数"),
                new("radialBand", true, 4, 30, 2, "径向搜索带宽")
            ],
            ["measure.fitCircle"] =
            [
                new("radius", false, 0, 0, 0, "默认禁止：由工件确定"),
                new("fitOutlierThreshold", true, 0.5, 5.0, 0.5, "离群点残差阈值"),
                new("maxFitOutliers", true, 0, 8, 1, "最大剔除离群点数")
            ],
            ["measure.caliperLine"] =
            [
                new("minContrast", true, 4, 30, 2, "边缘对比度阈值"),
                new("sigma", true, 0.5, 3.0, 0.5, "高斯平滑系数"),
                new("caliperCount", true, 12, 72, 6, "卡尺采样数")
            ],
            ["value.range"] =
            [
                new("min", false, 0, 0, 0, "禁止：产品尺寸公差由图纸确定"),
                new("max", false, 0, 0, 0, "禁止：产品尺寸公差由图纸确定")
            ],
            ["match.template"] =
            [
                new("angleMin", false, 0, 0, 0, "默认禁止：由工艺允许旋转角确定"),
                new("angleMax", false, 0, 0, 0, "默认禁止：由工艺允许旋转角确定"),
                new("minScore", true, 0.4, 0.9, 0.05, "模板匹配最小得分")
            ],
            ["image.threshold"] =
            [
                new("threshold", true, 30, 200, 15, "二值化阈值")
            ],
            ["region.connectedComponents"] =
            [
                new("minArea", true, 10, 300, 20, "最小连通域面积")
            ],
            ["defect.scratch"] =
            [
                new("low", true, 1.0, 20.0, 1.0, "划痕弱响应阈值"),
                new("high", true, 3.0, 40.0, 2.0, "划痕强响应阈值")
            ],
            ["defect.referenceCompare"] =
            [
                new("threshold", true, 20, 180, 15, "参考图差异阈值")
            ],
            ["recognition.ocr"] =
            [
                new("minConfidence", true, 0.4, 0.95, 0.05, "OCR 最小置信度")
            ]
        };

    public static IReadOnlyList<TunableParameterRule> GetRules(string nodeType)
        => RulesByNodeType.TryGetValue(nodeType, out var rules) ? rules : [];

    public static bool IsAllowed(string nodeType, string parameterName)
        => GetRules(nodeType).Any(r => r.Allowed && r.ParameterName.Equals(parameterName, StringComparison.OrdinalIgnoreCase));

    public static TunableParameterRule? SelectPrimaryTunableParameter(
        string nodeType,
        IReadOnlyDictionary<string, double> numericParams)
    {
        foreach (var rule in GetRules(nodeType))
        {
            if (rule.Allowed && numericParams.ContainsKey(rule.ParameterName))
                return rule;
        }
        return null;
    }

    public static IReadOnlyList<double> BuildCandidateValues(TunableParameterRule rule, double baseVal)
    {
        var clampedBase = Math.Clamp(baseVal, rule.Min, rule.Max);
        var lower = Math.Clamp(Math.Round(clampedBase - rule.Step, 4), rule.Min, rule.Max);
        var upper = Math.Clamp(Math.Round(clampedBase + rule.Step, 4), rule.Min, rule.Max);
        return new[] { clampedBase, lower, upper }
            .Distinct()
            .ToArray();
    }
}
