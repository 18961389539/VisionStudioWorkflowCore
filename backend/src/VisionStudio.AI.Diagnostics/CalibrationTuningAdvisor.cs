using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Diagnostics;

/// <summary>标定诊断：重投影误差、覆盖范围。</summary>
public sealed class CalibrationTuningAdvisor : NodeDiagnosisAdvisorBase
{
    public override string NodeType => "calibration.planar";
    public override string AdvisorId => "calibration";
    public override string Title => "标定诊断";
    public override IReadOnlyList<string> SupportedNodeTypes =>
    [
        "calibration.planar", "calibration.cameraIntrinsics", "calibration.handEye2D", "calibration.handEye3D",
        "calibration.charuco", "calibration.conveyor", "calibration.dualCameraExtrinsics",
        "calibration.detectBoard", "calibration.gridRectification"
    ];
    public override IReadOnlyList<string> MetricHints =>
        ["reprojectionErrorPx", "rmse", "maxError", "pointCount", "coverageRatio", "viewCount", "inlierRatio", "worstPairError"];
    public override IReadOnlyList<string> ParameterHints =>
        ["maxRmse", "maxPointError", "minHullAreaRatio", "boardRows", "boardCols", "squareSize"];
    public override IReadOnlyList<string> Capabilities => ["reprojection-error", "coverage"];

    protected override NodeDiagnosisResult DiagnoseCore(NodeDiagnosisContext context)
    {
        var draft = NewDraft();
        var rmse = Metric(context, "reprojectionErrorPx") ?? Metric(context, "rmse") ?? Metric(context, "reprojectionRms");
        var maxError = Metric(context, "maxError") ?? Metric(context, "worstPairError");
        var pointCount = Metric(context, "pointCount") ?? Metric(context, "pairCount");
        var coverage = Metric(context, "coverageRatio");
        var viewCount = Metric(context, "viewCount") ?? Metric(context, "pairCount");
        var inlierRatio = Metric(context, "inlierRatio");
        var maxRmseLimit = Number(context, "maxRmse", 0.5);
        var maxPointLimit = Number(context, "maxPointError", 0);
        var minCoverage = Number(context, "minHullAreaRatio", 0.6);

        draft.Observe($"maxRmse={Format(maxRmseLimit)}px");
        if (rmse is { } rmseValue) draft.Observe($"rmse={Format(rmseValue)}px");
        if (pointCount is { } points) draft.Observe($"pointCount={Format(points)}");
        if (coverage is { } coverageValue) draft.Observe($"coverageRatio={Format(coverageValue)}");

        if ((rmse is { } rmseCheck && rmseCheck > maxRmseLimit)
            || (maxPointLimit > 0 && maxError is { } worst && worst > maxPointLimit))
        {
            draft.Finding("high-reprojection-error", "Critical",
                $"重投影误差 {Format(rmse ?? 0)}px（最大 {Format(maxError ?? 0)}px）超过门限 {Format(maxRmseLimit)}px；标定板检测/角点质量或覆盖不足。");
            if (context.Parameters?.ContainsKey("maxRmse") == true)
                draft.Recommend("maxRmse", Format(maxRmseLimit), Format(Math.Round(Math.Max(maxRmseLimit, (rmse ?? maxRmseLimit) * 1.1), 3)),
                    "仅当误差来自可接受的现场噪声时才放宽门限；优先重新采集清晰、覆盖全画面的标定图。", 0.66, "High");
            draft.Observe("建议排除模糊/反光/倾斜过大的标定图，确认标定板行列数、方格尺寸与实际一致后重新采集。");
        }

        var hasCoverageSignal = coverage is not null || viewCount is not null || pointCount is not null;
        if ((coverage is { } cov && cov < Math.Min(minCoverage, 0.6))
            || (viewCount is { } views && views < 8)
            || (pointCount is { } pts && pts < 20))
        {
            draft.Finding("low-calibration-coverage", "Warning",
                $"标定覆盖不足（覆盖比例 {(coverage is { } c ? Format(c) : "未知")}，样本/视角数 {Format(viewCount ?? pointCount ?? 0)}）；边角区域外推误差会明显放大。");
            if (context.Parameters?.ContainsKey("minHullAreaRatio") == true)
                draft.Observe($"当前 minHullAreaRatio={Format(minCoverage)}：优先增加覆盖画面四角与不同姿态的标定图，而不是降低覆盖率要求。");
            draft.Observe("建议补采标定板覆盖画面四角、边缘和不同倾斜角度的图像，再重新标定验证重投影误差。");
        }

        if (inlierRatio is { } inlier && inlier < 0.9)
            draft.Finding("calibration-outliers", "Warning",
                $"内点比例 {Percent(inlier)} 偏低；部分标定图存在角点误检、遮挡或运动模糊。");

        return Finalize(context, draft);
    }
}
