using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Diagnostics;

/// <summary>3D 测量与表面重建诊断：点云有效率、配准/拟合 RMS、光度立体伪影、深度噪声。</summary>
public sealed class ThreeDMeasurementTuningAdvisor : NodeDiagnosisAdvisorBase
{
    public override string NodeType => "measure.pointCloudCompare3D";
    public override string AdvisorId => "three-d-measurement";
    public override string Title => "3D 测量与表面重建诊断";
    public override IReadOnlyList<string> SupportedNodeTypes =>
        ["measure.pointCloudCompare3D", "surface.photometricStereo", "calibration.handEye3D"];
    public override IReadOnlyList<string> MetricHints =>
        ["validPointRatio", "holeRatio", "rmsError", "icpRmsError", "planeFitRmsError", "depthNoiseStd", "shadowRatio", "specularRatio"];
    public override IReadOnlyList<string> ParameterHints =>
        ["filterRadius", "voxelSize", "icpMaxIterations", "icpDistanceThreshold", "regularizationWeight"];
    public override IReadOnlyList<string> Capabilities =>
        ["point-cloud-quality", "icp-registration", "photometric-stereo", "depth-noise"];

    protected override NodeDiagnosisResult DiagnoseCore(NodeDiagnosisContext context)
    {
        var draft = NewDraft();
        var validPointRatio = Metric(context, "validPointRatio");
        var holeRatio = Metric(context, "holeRatio");
        var rmsError = Metric(context, "rmsError") ?? Metric(context, "icpRmsError") ?? Metric(context, "planeFitRmsError");
        var depthNoiseStd = Metric(context, "depthNoiseStd");
        var shadowRatio = Metric(context, "shadowRatio");
        var specularRatio = Metric(context, "specularRatio");

        var filterRadius = Number(context, "filterRadius", 1.5);
        var voxelSize = Number(context, "voxelSize", 0.5);
        var icpMaxIterations = Number(context, "icpMaxIterations", 50);
        var icpDistanceThreshold = Number(context, "icpDistanceThreshold", 0.5);
        var regularizationWeight = Number(context, "regularizationWeight", 0.05);

        draft.Observe($"filterRadius={Format(filterRadius)}");
        draft.Observe($"voxelSize={Format(voxelSize)}");
        if (validPointRatio is { } valid) draft.Observe($"validPointRatio={Percent(valid)}");
        if (holeRatio is { } hole) draft.Observe($"holeRatio={Percent(hole)}");
        if (rmsError is { } rms) draft.Observe($"rmsError={Format(rms)}");
        if (depthNoiseStd is { } noise) draft.Observe($"depthNoiseStd={Format(noise)}");

        if ((validPointRatio is { } v && v < 0.7) || (holeRatio is { } h && h > 0.2))
        {
            var severity = (validPointRatio is { } vCrit && vCrit < 0.4) || (holeRatio is { } hCrit && hCrit > 0.4)
                ? "Critical"
                : "Warning";
            draft.Finding("low-point-cloud-validity", severity,
                $"点云有效率偏低或空洞率过高（有效率 {(validPointRatio is { } vr ? Percent(vr) : "未知")}，空洞率 {(holeRatio is { } hr ? Percent(hr) : "未知")}）；会直接影响 3D 拟合与配准精度。");
            draft.Recommend("filterRadius", Format(filterRadius), Format(Math.Round(filterRadius * 1.3, 3)),
                "适度增大滤波半径以补全稀疏邻域并抑制孤立缺失点，同时注意避免过度平滑边界。", 0.76, "Low");
            draft.Recommend("voxelSize", Format(voxelSize), Format(Math.Max(0.1, Math.Round(voxelSize * 0.8, 3))),
                "减小体素降采样尺寸以保留更多有效采样点，缓解局部空洞导致的点云稀疏。", 0.7, "Low");
        }

        if (rmsError is { } rmsVal && rmsVal > icpDistanceThreshold)
        {
            var severity = rmsVal > Math.Max(1.5, icpDistanceThreshold * 2.0) ? "Critical" : "Warning";
            draft.Finding("high-3d-rms-error", severity,
                $"3D 配准/平面拟合 RMS 误差 {Format(rmsVal)} 超过距离阈值 {Format(icpDistanceThreshold)}；可能存在初始位姿偏差、外点干扰或迭代未收敛。");
            draft.Recommend("icpMaxIterations", Integer(icpMaxIterations), Integer(Math.Min(200, Math.Round(icpMaxIterations * 1.5))),
                "增加 ICP 最大迭代次数，让点云配准在复杂局部极小值附近充分收敛。", 0.8, "Low");
            draft.Recommend("icpDistanceThreshold", Format(icpDistanceThreshold), Format(Math.Max(0.05, Math.Round(icpDistanceThreshold * 0.75, 3))),
                "收紧 ICP 对应点距离阈值以剔除远距离外点对 RMS 的拉偏。", 0.78, "Medium");
        }

        if ((shadowRatio is { } shadow && shadow > 0.15) || (specularRatio is { } spec && spec > 0.08))
        {
            draft.Finding("photometric-surface-artifacts", "Warning",
                $"光度立体表面存在明显阴影/反光伪影（阴影占比 {(shadowRatio is { } s ? Percent(s) : "未知")}，高光占比 {(specularRatio is { } sp ? Percent(sp) : "未知")}）；法线积分易出现漂移。");
            draft.Recommend("regularizationWeight", Format(regularizationWeight), Format(Math.Round(Math.Max(0.05, regularizationWeight * 1.5), 4)),
                "提高正则化权重以平滑阴影与高光区域的法线积分畸变。", 0.82, "Medium");
            draft.Observe("建议检查多角度光源标定方向与偏振片设置，减少镜面高光与自遮挡阴影。");
        }

        if (depthNoiseStd is { } depthNoise && depthNoise > 0.3)
        {
            draft.Finding("excessive-depth-noise", "Warning",
                $"深度噪声标准差 {Format(depthNoise)} 偏高；高频 Z 向抖动会放大平面度与高度差测量误差。");
            draft.Recommend("filterRadius", Format(filterRadius), Format(Math.Round(filterRadius * 1.4, 3)),
                "增大统计/半径滤波半径以压制高频深度噪声。", 0.82, "Low");
            draft.Recommend("voxelSize", Format(voxelSize), Format(Math.Round(voxelSize * 1.25, 3)),
                "适度增大体素降采样尺寸对局部点云求平均，降低 Z 向随机噪声。", 0.74, "Medium");
        }

        return Finalize(context, draft);
    }
}
