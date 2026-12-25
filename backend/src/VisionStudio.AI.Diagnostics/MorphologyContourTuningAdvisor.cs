using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Diagnostics;

/// <summary>形态学与轮廓诊断：碎点噪声、断裂/粘连、轮廓平滑度、XLD 匹配。</summary>
public sealed class MorphologyContourTuningAdvisor : NodeDiagnosisAdvisorBase
{
    public override string NodeType => "region.morphology";
    public override string AdvisorId => "morphology-contour";
    public override string Title => "形态学与轮廓诊断";
    public override IReadOnlyList<string> SupportedNodeTypes =>
        ["region.morphology", "contour.extract", "contour.filter", "contour.matchXld", "jlvision.worldPlaneContour"];
    public override IReadOnlyList<string> MetricHints =>
        ["noiseSpeckleRatio", "fragmentedRatio", "touchingRatio", "contourPointCount", "jaggednessScore", "xldMatchScore"];
    public override IReadOnlyList<string> ParameterHints =>
        ["kernelSize", "openIterations", "closeIterations", "minArea", "maxArea", "smoothSigma"];
    public override IReadOnlyList<string> Capabilities =>
        ["morphology-kernel", "contour-smoothness", "xld-matching"];

    protected override NodeDiagnosisResult DiagnoseCore(NodeDiagnosisContext context)
    {
        var draft = NewDraft();
        var speckleRatio = Metric(context, "noiseSpeckleRatio");
        var fragmentedRatio = Metric(context, "fragmentedRatio");
        var touchingRatio = Metric(context, "touchingRatio");
        var contourPointCount = Metric(context, "contourPointCount");
        var jaggedness = Metric(context, "jaggednessScore");
        var xldMatchScore = Metric(context, "xldMatchScore");

        var kernelSize = Number(context, "kernelSize", 3);
        var openIterations = Number(context, "openIterations", 1);
        var closeIterations = Number(context, "closeIterations", 1);
        var minArea = Number(context, "minArea", 50);
        var maxArea = Number(context, "maxArea", 50000);
        var smoothSigma = Number(context, "smoothSigma", 1.0);
        var minMatchScore = Number(context, "minScore", 0.6);

        draft.Observe($"kernelSize={Integer(kernelSize)}");
        draft.Observe($"openIterations={Integer(openIterations)}, closeIterations={Integer(closeIterations)}");
        if (contourPointCount is { } pts) draft.Observe($"contourPointCount={Integer(pts)}");
        if (xldMatchScore is { } score) draft.Observe($"xldMatchScore={Format(score)}");

        if (speckleRatio is { } speckle && speckle > 0.12)
        {
            draft.Finding("excessive-speckle-noise", "Warning",
                $"碎点噪声占比 {Percent(speckle)} 偏高；细小孤立像素会干扰轮廓提取与几何统计。");
            draft.Recommend("openIterations", Integer(openIterations), Integer(openIterations + 1),
                "增加开运算迭代次数以清除孤立碎点与毛刺。", 0.84, "Low");
            draft.Recommend("minArea", Format(minArea), Format(Math.Round(minArea * 1.5)),
                "提高最小面积过滤阈值，剔除残留小碎块区域。", 0.78, "Low");
        }

        if (fragmentedRatio is { } frag && frag > 0.15)
        {
            draft.Finding("target-fragmentation", "Warning",
                $"目标区域断裂比例 {Percent(frag)} 偏高；单目标被切分为多段会破坏完整轮廓闭合性。");
            draft.Recommend("closeIterations", Integer(closeIterations), Integer(closeIterations + 1),
                "增加闭运算迭代次数以桥接细小断裂间隙与孔洞。", 0.85, "Low");
            draft.Recommend("kernelSize", Integer(kernelSize), Integer(Math.Min(15, kernelSize + 2)),
                "适度增大形态学结构元核尺寸（保持奇数），增强断裂桥接能力。", 0.76, "Medium");
        }

        if (touchingRatio is { } touching && touching > 0.15)
        {
            draft.Finding("target-adhesion", "Warning",
                $"目标粘连比例 {Percent(touching)} 偏高；相邻区域合并会导致轮廓外接边界失真。");
            draft.Recommend("openIterations", Integer(openIterations), Integer(openIterations + 1),
                "增加开运算次数以切断细窄粘连通道。", 0.8, "Medium");
            draft.Recommend("maxArea", Format(maxArea), Format(Math.Round(maxArea * 0.8)),
                "收紧最大面积上限，避免粘连后的大区域误通过筛选。", 0.65, "Medium");
        }

        if (contourPointCount is { } count && count < 12)
        {
            var severity = count < 4 ? "Critical" : "Warning";
            draft.Finding("insufficient-contour-points", severity,
                $"提取轮廓点数仅 {Integer(count)} 点；过少点集无法稳定拟合直线/圆弧或进行 XLD 匹配。");
            draft.Recommend("minArea", Format(minArea), Format(Math.Max(1, Math.Round(minArea * 0.6))),
                "降低最小面积阈值，避免有效小目标或局部轮廓被提前过滤。", 0.78, "Low");
            draft.Recommend("smoothSigma", Format(smoothSigma), Format(Math.Max(0.4, Math.Round(smoothSigma * 0.7, 2))),
                "减小平滑尺度以保留微弱轮廓顶点，防止过平滑导致点数骤减。", 0.72, "Low");
        }

        if (jaggedness is { } jag && jag > 0.35)
        {
            draft.Finding("jagged-contour", "Warning",
                $"轮廓锯齿度评分 {Format(jag)} 过高；边界毛刺会引起曲率与距离测量波动。");
            draft.Recommend("smoothSigma", Format(smoothSigma), Format(Math.Round(Math.Max(1.0, smoothSigma * 1.4), 2)),
                "增大轮廓平滑参数 smoothSigma，抑制像素阶梯与高频锯齿。", 0.84, "Low");
            draft.Recommend("kernelSize", Integer(kernelSize), Integer(Math.Min(15, kernelSize + 2)),
                "增大形态学核尺寸以在二值化阶段平滑边缘毛刺。", 0.72, "Low");
        }

        if (xldMatchScore is { } xld && xld < minMatchScore)
        {
            var severity = xld < 0.35 ? "Critical" : "Warning";
            draft.Finding("low-xld-match-score", severity,
                $"XLD 轮廓匹配得分 {Format(xld)} 低于阈值 {Format(minMatchScore)}；轮廓形变、锯齿或尺度偏差可能导致匹配不稳定。");
            draft.Recommend("smoothSigma", Format(smoothSigma), Format(Math.Round(Math.Max(0.8, smoothSigma * 1.25), 2)),
                "调整轮廓平滑尺度使待测边缘梯度与模板轮廓更一致。", 0.75, "Low");
            draft.Observe("请核对 XLD 模板极性、金字塔层级及世界平面标定比例是否与当前图像一致。");
        }

        return Finalize(context, draft);
    }
}
