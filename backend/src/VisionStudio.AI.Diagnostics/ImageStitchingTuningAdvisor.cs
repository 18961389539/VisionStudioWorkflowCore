using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Diagnostics;

/// <summary>图像拼接诊断：重影/接缝、特征点匹配数、重叠率、单应性异常。</summary>
public sealed class ImageStitchingTuningAdvisor : NodeDiagnosisAdvisorBase
{
    public override string NodeType => "image.stitch";
    public override string AdvisorId => "image-stitching";
    public override string Title => "图像拼接诊断";
    public override IReadOnlyList<string> SupportedNodeTypes => ["image.stitch"];
    public override IReadOnlyList<string> MetricHints =>
        ["ghostingScore", "seamVisibility", "matchedFeatureCount", "overlapRatio", "homographyCondition", "reprojectionErrorPx"];
    public override IReadOnlyList<string> ParameterHints =>
        ["overlapRatio", "blendWidth", "featureThreshold", "maxReprojError", "warpingMode"];
    public override IReadOnlyList<string> Capabilities =>
        ["seam-blending", "feature-matching", "homography-stability"];

    protected override NodeDiagnosisResult DiagnoseCore(NodeDiagnosisContext context)
    {
        var draft = NewDraft();
        var ghosting = Metric(context, "ghostingScore");
        var seamVisibility = Metric(context, "seamVisibility");
        var matchedFeatures = Metric(context, "matchedFeatureCount");
        var observedOverlap = Metric(context, "overlapRatio");
        var homographyCondition = Metric(context, "homographyCondition");
        var reprojError = Metric(context, "reprojectionErrorPx");

        var overlapRatio = ParameterNumber(context, "overlapRatio") ?? 0.25;
        var blendWidth = Number(context, "blendWidth", 32);
        var featureThreshold = Number(context, "featureThreshold", 0.04);
        var maxReprojError = Number(context, "maxReprojError", 3.0);

        draft.Observe($"overlapRatio={Format(overlapRatio)}");
        draft.Observe($"blendWidth={Integer(blendWidth)}");
        draft.Observe($"featureThreshold={Format(featureThreshold)}");
        if (matchedFeatures is { } mf) draft.Observe($"matchedFeatureCount={Integer(mf)}");

        if ((ghosting is { } g && g > 0.25) || (seamVisibility is { } sv && sv > 0.3))
        {
            var severity = ghosting is { } gCrit && gCrit > 0.5 ? "Critical" : "Warning";
            draft.Finding("stitch-ghosting-or-seam", severity,
                $"拼接区域存在明显重影或接缝（重影评分 {(ghosting is { } gs ? Format(gs) : "未知")}，接缝可见度 {(seamVisibility is { } svs ? Format(svs) : "未知")}）；羽化宽度或配准精度不足。");
            draft.Recommend("blendWidth", Integer(blendWidth), Integer(Math.Min(256, Math.Round(Math.Max(32, blendWidth * 1.5)))),
                "增大融合宽度以平滑过渡接缝亮度与色彩差异，减轻可见拼缝。", 0.84, "Low");
            if (overlapRatio < 0.35)
                draft.Recommend("overlapRatio", Format(overlapRatio), Format(Math.Min(0.5, Math.Round(overlapRatio + 0.08, 2))),
                    "适当提高图像重叠率，为多频段融合与最佳缝合线搜索提供更充分的冗余区域。", 0.74, "Medium");
        }

        if (matchedFeatures is { } featCount && featCount < 20)
        {
            var severity = featCount < 8 ? "Critical" : "Warning";
            draft.Finding("insufficient-stitch-features", severity,
                $"特征点匹配数量仅 {Integer(featCount)} 对，低于稳定单应性估计下限（20）；弱纹理或低对比度区域易导致拼接失败。");
            draft.Recommend("featureThreshold", Format(featureThreshold), Format(Math.Max(0.005, Math.Round(featureThreshold * 0.6, 4))),
                "降低特征点提取响应阈值以增加候选关键点数量。", 0.86, "Low");
            draft.Recommend("overlapRatio", Format(overlapRatio), Format(Math.Min(0.5, Math.Round(Math.Max(overlapRatio, 0.25) + 0.1, 2))),
                "增大相邻帧重叠率以覆盖更多共有纹理特征。", 0.76, "Medium");
        }

        if (observedOverlap is { } overlap && overlap < 0.15)
        {
            var severity = overlap < 0.08 ? "Critical" : "Warning";
            draft.Finding("low-stitch-overlap", severity,
                $"实测重叠率 {Percent(overlap)} 过低；重叠带过窄会导致特征匹配稀疏及接缝抗干扰能力下降。");
            draft.Recommend("overlapRatio", Format(overlapRatio), Format(Math.Max(0.25, Math.Round(overlap + 0.12, 2))),
                "提高拼接期望重叠率并同步调整相机步进/视场规划，建议保持在 20%~35%。", 0.85, "Medium");
        }

        if ((homographyCondition is { } cond && cond > 1000) || (reprojError is { } err && err > maxReprojError))
        {
            draft.Finding("abnormal-homography", "Critical",
                $"单应性变换矩阵病态或重投影误差过大（条件数 {(homographyCondition is { } c ? Format(c) : "未知")}，重投影误差 {(reprojError is { } e ? Format(e) : "未知")}px）；可能存在误匹配外点或非共面视差。");
            draft.Recommend("featureThreshold", Format(featureThreshold), Format(Math.Round(featureThreshold * 1.25, 4)),
                "提高特征筛选阈值以剔除重复纹理或弱边缘引起的误匹配。", 0.74, "Medium");
            draft.Recommend("maxReprojError", Format(maxReprojError), Format(Math.Max(1.0, Math.Round(maxReprojError * 0.7, 2))),
                "收紧 RANSAC 重投影误差阈值，过滤外点对单应性矩阵的扭曲。", 0.8, "Medium");
            draft.Observe("若场景存在明显高低差或镜头畸变，请先执行去畸变校正并检查相机刚性安装。");
        }

        return Finalize(context, draft);
    }
}
