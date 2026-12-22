using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Diagnostics;

/// <summary>相机采集诊断：曝光、增益、过曝、模糊。</summary>
public sealed class CameraAcquisitionTuningAdvisor : NodeDiagnosisAdvisorBase
{
    public override string NodeType => "image.acquire";
    public override string AdvisorId => "camera-acquisition";
    public override string Title => "相机采集诊断";
    public override IReadOnlyList<string> SupportedNodeTypes => ["image.acquire", "camera.syncCapture"];
    public override IReadOnlyList<string> MetricHints =>
        ["exposureUs", "gainDb", "meanIntensity", "targetMeanIntensity", "overexposedRatio", "darkRatio", "blurScore", "noiseLevel"];
    public override IReadOnlyList<string> ParameterHints =>
        ["exposureUs", "gainDb", "triggerBeforeGrab", "timeoutMs"];
    public override IReadOnlyList<string> Capabilities => ["exposure", "gain", "overexposure", "blur"];

    protected override NodeDiagnosisResult DiagnoseCore(NodeDiagnosisContext context)
    {
        var draft = NewDraft();
        var exposure = Metric(context, "exposureUs") ?? ParameterNumber(context, "exposureUs");
        var gain = Metric(context, "gainDb") ?? ParameterNumber(context, "gainDb");
        var meanIntensity = Metric(context, "meanIntensity");
        var targetIntensity = Metric(context, "targetMeanIntensity");
        var overexposed = Metric(context, "overexposedRatio");
        var dark = Metric(context, "darkRatio");
        var blur = Metric(context, "blurScore");
        var noise = Metric(context, "noiseLevel");
        var exposureName = context.Parameters?.ContainsKey("exposureUs") == true ? "exposureUs" : "exposure";
        var gainName = context.Parameters?.ContainsKey("gainDb") == true ? "gainDb" : "gain";

        if (exposure is { } exposureValue) draft.Observe($"exposureUs={Format(exposureValue)}");
        if (gain is { } gainValue) draft.Observe($"gainDb={Format(gainValue)}");
        if (overexposed is { } over) draft.Observe($"overexposedRatio={Percent(over)}");
        if (blur is { } blurValue) draft.Observe($"blurScore={Format(blurValue)}");

        if (overexposed is { } overRatio && overRatio > 0.02)
        {
            draft.Finding("overexposed", "Warning",
                $"过曝像素占比 {Percent(overRatio)}；饱和区域丢失灰度梯度，会直接造成边缘/缺陷漏检。");
            if (exposure is { } exposureCurrent && exposureCurrent > 0)
                draft.Recommend(exposureName, Format(exposureCurrent), Format(Math.Round(exposureCurrent * 0.75)),
                    "降低曝光时间约 25% 以消除饱和，同时检查光源强度。", 0.84, "Low");
            if (gain is { } gainCurrent && gainCurrent > 0)
                draft.Recommend(gainName, Format(gainCurrent), Format(Math.Max(0, Math.Round(gainCurrent * 0.7, 2))),
                    "降低增益可缓解过曝并减少噪声；优先用曝光/光源控制亮度。", 0.74, "Low");
        }

        if ((dark is { } darkRatio && darkRatio > 0.3)
            || (meanIntensity is { } mean && targetIntensity is { } target && mean < target * 0.7))
        {
            draft.Finding("underexposed", "Warning",
                "图像偏暗/暗区比例过高；目标细节信噪比不足，边缘与缺陷检测都会退化。");
            if (exposure is { } exposureCurrent)
                draft.Recommend(exposureName, Format(exposureCurrent), Format(Math.Round(Math.Max(exposureCurrent * 1.25, exposureCurrent + 500))),
                    "提高曝光时间约 25%（或增加光源亮度），并在调整后复查过曝比例。", 0.78, "Low");
            else
                draft.Observe("请检查曝光时间/光源亮度，并在调整后复查过曝比例。");
        }

        if (gain is { } gainValueHigh && gainValueHigh > 12)
        {
            draft.Finding("high-gain-noise", "Warning",
                $"增益 {Format(gainValueHigh)}dB 偏高，会放大读出噪声并降低测量重复性。");
            draft.Recommend(gainName, Format(gainValueHigh), Format(Math.Min(12, Math.Round(gainValueHigh * 0.6, 2))),
                "降低增益并改用更长曝光或更亮光源来维持亮度，可显著降低噪声。", 0.78, "Medium");
        }
        if (noise is { } noiseValue && noiseValue > 0.1)
            draft.Finding("high-camera-noise", "Warning",
                $"图像噪声水平 {Format(noiseValue)} 偏高；请结合曝光、增益与光源排查。");

        if (blur is { } blurScore && blurScore < 0.35)
        {
            draft.Finding("blurry-image", "Warning",
                $"清晰度评分 {Format(blurScore)} 偏低；可能是对焦偏移、运动模糊或曝光时间过长。");
            if (exposure is { } exposureBlur)
                draft.Recommend(exposureName, Format(exposureBlur), Format(Math.Max(100, Math.Round(exposureBlur * 0.7))),
                    "在保证亮度的前提下缩短曝光时间，降低运动模糊；同时检查镜头对焦与触发时序。", 0.72, "Medium");
            draft.Recommend("triggerBeforeGrab", Flag(context, "triggerBeforeGrab", false).ToString().ToLowerInvariant(), "true",
                "确认触发采集时序（triggerBeforeGrab）与运动节拍匹配，避免在运动中曝光。", 0.55, "Medium");
        }

        return Finalize(context, draft);
    }
}
