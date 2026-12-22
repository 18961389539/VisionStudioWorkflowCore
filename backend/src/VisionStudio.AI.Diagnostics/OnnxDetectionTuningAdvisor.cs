using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Diagnostics;

/// <summary>ONNX 检测诊断：置信度、NMS、漏检分布。</summary>
public sealed class OnnxDetectionTuningAdvisor : NodeDiagnosisAdvisorBase
{
    public override string NodeType => "inference.detection";
    public override string AdvisorId => "onnx-detection";
    public override string Title => "ONNX 检测诊断";
    public override IReadOnlyList<string> SupportedNodeTypes =>
        ["inference.detection", "inference.obb", "inference.instanceSegmentation", "inference.segmentation", "inference.classification", "inference.pose"];
    public override IReadOnlyList<string> MetricHints =>
        ["detectionCount", "expectedCount", "missedRatio", "smallObjectMissedRatio", "meanConfidence", "duplicateRatio", "preNmsCount", "postNmsCount"];
    public override IReadOnlyList<string> ParameterHints =>
        ["confidenceThreshold", "nmsThreshold", "inputWidth", "inputHeight", "maxDetections", "nmsMode"];
    public override IReadOnlyList<string> Capabilities => ["confidence", "nms", "missed-distribution"];

    protected override NodeDiagnosisResult DiagnoseCore(NodeDiagnosisContext context)
    {
        var draft = NewDraft();
        var count = Metric(context, "detectionCount") ?? Metric(context, "count");
        var expected = Metric(context, "expectedCount");
        var missedRatio = Metric(context, "missedRatio");
        var smallMissed = Metric(context, "smallObjectMissedRatio");
        var confidence = Metric(context, "meanConfidence") ?? Metric(context, "confidence");
        var duplicates = Metric(context, "duplicateRatio");
        var preNms = Metric(context, "preNmsCount");
        var postNms = Metric(context, "postNmsCount");
        var confidenceThreshold = Number(context, "confidenceThreshold", 0.25);
        var nmsThreshold = Number(context, "nmsThreshold", 0.45);
        var inputWidth = Number(context, "inputWidth", 640);
        var inputHeight = Number(context, "inputHeight", 640);

        draft.Observe($"confidenceThreshold={Format(confidenceThreshold)}");
        draft.Observe($"nmsThreshold={Format(nmsThreshold)}");
        if (count is { } countValue) draft.Observe($"detectionCount={Format(countValue)}");
        if (confidence is { } conf) draft.Observe($"meanConfidence={Format(conf)}");

        var effectiveMissed = missedRatio ?? (expected is { } exp && count is { } actual && exp > 0 ? Math.Max(0, (exp - actual) / exp) : null);
        if (effectiveMissed is { } missed && missed > 0.1)
        {
            draft.Finding("missed-detections", "Warning",
                $"漏检比例 {Percent(missed)}；置信度阈值 {Format(confidenceThreshold)} 或输入分辨率可能不适合当前目标。");
            draft.Recommend("confidenceThreshold", Format(confidenceThreshold),
                Format(Math.Max(0.05, Math.Round(confidenceThreshold * 0.8, 3))),
                "小幅降低置信度阈值（约 20%）可找回低置信度目标，随后用负样本核对误检。", 0.78, "Medium");
            if (smallMissed is { } small && small > 0.5)
            {
                draft.Finding("small-object-missed-distribution", "Warning",
                    $"漏检中 {Percent(small)} 集中在中小目标；缩小下采样倍数或提高输入分辨率可改善小目标召回。");
                draft.Recommend("inputWidth", Format(inputWidth), Format(Math.Max(inputWidth, Math.Round(inputWidth * 1.25))),
                    "提高模型输入宽度以保留小目标细节（同步调整 inputHeight 并按需重新评估耗时）。", 0.7, "Medium");
                draft.Recommend("inputHeight", Format(inputHeight), Format(Math.Max(inputHeight, Math.Round(inputHeight * 1.25))),
                    "同步提高模型输入高度，避免长宽比失真。", 0.7, "Medium");
            }
        }

        if (duplicates is { } duplicateRatio && duplicateRatio > 0.15
            || (preNms is { } pre && postNms is { } post && pre > 0 && (pre - post) / pre > 0.5 && (duplicates is null || duplicates > 0.1)))
        {
            var ratioText = duplicates is { } d ? Percent(d) : "NMS 前候选大量重叠";
            draft.Finding("nms-insufficient", "Warning",
                $"重复框/重叠比例偏高（{ratioText}）；NMS 阈值 {Format(nmsThreshold)} 可能过高或类别无关 NMS 设置不合适。");
            draft.Recommend("nmsThreshold", Format(nmsThreshold), Format(Math.Max(0.05, Math.Round(nmsThreshold * 0.8, 3))),
                "降低 NMS IoU 阈值（如 0.45→0.35）以合并同一目标的重复框。", 0.76, "Medium");
            if (context.Parameters?.ContainsKey("nmsMode") == true && !string.Equals(Text(context, "nmsMode"), "auto", StringComparison.OrdinalIgnoreCase))
                draft.Observe($"nmsMode={Text(context, "nmsMode")}");
        }

        if (confidence is { } mean && mean < 0.4)
        {
            draft.Finding("low-detection-confidence", "Warning",
                $"平均检测置信度 {Format(mean)} 偏低；模型与现场图像分布可能存在域偏移（光照、倍率、产品批次）。");
            draft.Observe("建议核查训练数据与现场图像分布差异，必要时补充现场样本微调，而不是只调阈值。");
        }

        return Finalize(context, draft);
    }
}
