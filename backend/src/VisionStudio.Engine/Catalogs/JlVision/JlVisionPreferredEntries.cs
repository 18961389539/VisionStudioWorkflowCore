using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

/// <summary>
/// 万能算子节点里与标准节点重复的算子 → 标准入口对照表（2026-12-18 P1"高级/兼容入口"标记）。
///
/// jlvision.* 万能节点是原生 JLVision 算子全集入口；其中大量算子与 image.* / region.* /
/// contour.* 标准节点重复（标准节点带 ROI、像素预算与质量诊断，是新用户的首选入口）。
/// 本表只收"有明确标准对应"的算子，在下拉选项标签上加 "— prefer &lt;标准节点&gt;" 后缀，
/// 让表单里直接可见，避免新用户在两套入口之间踩坑。
///
/// 口径：严格等价或近似等价（preferred 节点的某个参数取值可覆盖该算子）才收；
/// 没有标准对应的算子（双图代数、位运算、Golay 系、矩阵/齐次变换等）不标，它们是
/// 万能节点的独有卖点。前端把后缀本地化为"（推荐 &lt;标准节点&gt;）"，不维护第二份对照表。
///
/// 防漂移：JlVisionPreferredEntryTests 断言本表 key 都存在于算子表、目标类型存在于目录。
/// </summary>
public static class JlVisionPreferredEntries
{
    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> ByNode =
        new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal)
        {
            ["jlvision.imageOp"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["gauss"] = "image.filter",
                ["medianRect"] = "image.filter",
                ["grayErosion"] = "image.morphology",
                ["grayDilation"] = "image.morphology",
                ["grayOpening"] = "image.morphology",
                ["grayClosing"] = "image.morphology",
                ["grayTophat"] = "image.morphology",
                ["grayBothat"] = "image.morphology",
                ["grayErosionRect"] = "image.morphology",
                ["grayDilationRect"] = "image.morphology",
                ["grayOpeningRect"] = "image.morphology",
                ["grayClosingRect"] = "image.morphology",
                ["grayErosionShape"] = "image.morphology",
                ["grayDilationShape"] = "image.morphology",
                ["grayOpeningShape"] = "image.morphology",
                ["grayClosingShape"] = "image.morphology",
                ["cropPart"] = "image.crop",
                ["cropRectangle2"] = "image.crop",
                ["cropDomainRel"] = "image.crop",
                ["changeFormat"] = "image.crop",
                ["rotateImage"] = "image.rotate",
                ["zoomImageFactor"] = "image.resize",
                ["rgb1ToGray"] = "image.channel",
                ["rgb3ToGray"] = "image.channel",
                ["accessChannel"] = "image.channel",
                ["scale"] = "image.contrastNormalize",
                ["scaleMax"] = "image.contrastNormalize",
                ["equHisto"] = "image.clahe",
                ["absDiff"] = "image.difference"
            },
            ["jlvision.regionOp"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["complement"] = "region.boolean",
                ["difference"] = "region.boolean",
                ["erosion1"] = "region.morphology",
                ["erosion2"] = "region.morphology",
                ["erosionCircle"] = "region.morphology",
                ["dilation1"] = "region.morphology",
                ["dilation2"] = "region.morphology",
                ["opening"] = "region.morphology",
                ["openingCircle"] = "region.morphology",
                ["closing"] = "region.morphology",
                ["closingCircle"] = "region.morphology",
                ["topHat"] = "region.morphology",
                ["bottomHat"] = "region.morphology",
                ["morphHat"] = "region.morphology",
                ["morphSkeleton"] = "region.skeleton",
                ["fillUpShape"] = "region.fillHoles",
                ["fitting"] = "region.convexHull",
                ["clipRegion"] = "region.transform",
                ["clipRegionRel"] = "region.transform",
                ["moveRegion"] = "region.transform",
                ["zoomRegion"] = "region.transform",
                ["mirrorRegion"] = "region.transform",
                ["transposeRegion"] = "region.transform",
                ["selectShapeStd"] = "region.filter"
            },
            ["jlvision.threshold"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["threshold"] = "image.threshold",
                ["autoThreshold"] = "image.threshold",
                ["fastThreshold"] = "image.threshold",
                ["binThreshold"] = "image.threshold",
                ["localThreshold"] = "image.threshold",
                ["varThreshold"] = "image.threshold",
                ["dynThreshold"] = "image.dynamicThreshold"
            },
            ["jlvision.contourOp"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["closeContours"] = "contour.merge",
                ["unionAdjacentContours"] = "contour.merge",
                ["unionCollinearContours"] = "contour.merge",
                ["unionCollinearContoursExtXld"] = "contour.merge",
                ["unionCocircularContours"] = "contour.merge",
                ["unionCotangentialContoursXld"] = "contour.merge",
                ["unionStraightContoursHistoXld"] = "contour.merge"
            },
            ["jlvision.geometry"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["distancePp"] = "geometry.distance",
                ["distancePl"] = "geometry.distance",
                ["distancePs"] = "geometry.distance",
                ["distanceSl"] = "geometry.distance",
                ["distanceSs"] = "geometry.distance",
                ["distancePointLine"] = "measure.pointLineDistance",
                ["intersectionLl"] = "geometry.intersections"
            },
            ["jlvision.regionFeature"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["area"] = "region.properties",
                ["circularity"] = "region.properties",
                ["rectangularity"] = "region.properties",
                ["heightWidthRatio"] = "region.properties",
                ["diameterRegion"] = "region.properties",
                ["smallestRectangle2"] = "region.properties"
            },
            ["jlvision.contourFeature"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["convexity"] = "contour.convexity"
            }
        };

    /// <summary>查标准入口；没有重复对应时返回 null。</summary>
    internal static string? Preferred(string nodeType, string operationKey)
        => ByNode.TryGetValue(nodeType, out var table) && table.TryGetValue(operationKey, out var preferred) ? preferred : null;

    /// <summary>给下拉选项标签加 "— prefer &lt;标准节点&gt;" 后缀；没有对应时原样返回。</summary>
    internal static string WithPreferredSuffix(string nodeType, string label, string operationKey)
        => Preferred(nodeType, operationKey) is { } preferred ? $"{label} — prefer {preferred}" : label;

    /// <summary>全部对照条目（防漂移测试用）。</summary>
    internal static IEnumerable<(string NodeType, string OperationKey, string Preferred)> All
    {
        get
        {
            foreach (var (nodeType, table) in ByNode)
                foreach (var (key, preferred) in table)
                    yield return (nodeType, key, preferred);
        }
    }
}
