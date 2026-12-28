using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Diagnostics;

/// <summary>
/// ONNX 专项诊断：按任务类型（分类、检测/OBB、分割、姿态）分别建立确定性诊断规则。
/// </summary>
public sealed class OnnxDetectionTuningAdvisor : NodeDiagnosisAdvisorBase
{
    public override string NodeType => "inference.detection";
    public override string AdvisorId => "onnx-detection";
    public override string Title => "ONNX 专项诊断（分类/检测/分割/姿态）";
    public override IReadOnlyList<string> SupportedNodeTypes =>
        ["inference.detection", "inference.obb", "inference.instanceSegmentation", "inference.segmentation", "inference.classification", "inference.pose"];
    public override IReadOnlyList<string> MetricHints =>
        [
            "detectionCount", "expectedCount", "missedRatio", "smallObjectMissedRatio", "meanConfidence", "duplicateRatio", "preNmsCount", "postNmsCount",
            "top1Confidence", "top2Confidence", "rejectionRate", "misclassificationRate",
            "maskAreaRatio", "meanIou", "fragmentCount",
            "keypointMeanConfidence", "keypointMissingRatio", "poseErrorPx"
        ];
    public override IReadOnlyList<string> ParameterHints =>
        ["confidenceThreshold", "nmsThreshold", "inputWidth", "inputHeight", "maxDetections", "nmsMode", "maskThreshold", "minArea", "keypointThreshold"];
    public override IReadOnlyList<string> Capabilities => ["nms", "confidence", "classification", "detection-nms", "segmentation-mask", "pose-keypoints"];

    protected override NodeDiagnosisResult DiagnoseCore(NodeDiagnosisContext context)
    {
        var nodeType = (context.NodeType ?? NodeType).Trim().ToLowerInvariant();
        return nodeType switch
        {
            "inference.classification" => DiagnoseClassification(context),
            "inference.segmentation" or "inference.instancesegmentation" => DiagnoseSegmentation(context),
            "inference.pose" => DiagnosePose(context),
            _ => DiagnoseDetection(context)
        };
    }

    private NodeDiagnosisResult DiagnoseClassification(NodeDiagnosisContext context)
    {
        var draft = NewDraft();
        var top1 = Metric(context, "top1Confidence") ?? Metric(context, "meanConfidence") ?? Metric(context, "confidence");
        var top2 = Metric(context, "top2Confidence");
        var rejectionRate = Metric(context, "rejectionRate");
        var misclassRate = Metric(context, "misclassificationRate");
        var confidenceThreshold = Number(context, "confidenceThreshold", 0.5);

        draft.Observe($"task=classification");
        draft.Observe($"confidenceThreshold={Format(confidenceThreshold)}");
        if (top1 is { } t1) draft.Observe($"top1Confidence={Format(t1)}");
        if (top2 is { } t2) draft.Observe($"top2Confidence={Format(t2)}");

        if (top1 is { } c1 && top2 is { } c2 && c1 - c2 < 0.15)
        {
            draft.Finding("classification-low-margin", "Warning",
                $"分类 Top-1 ({Format(c1)}) 与 Top-2 ({Format(c2)}) 置信度间隔仅 {Format(c1 - c2)}，类别边界模糊易发生混淆。");
            draft.Recommend("confidenceThreshold", Format(confidenceThreshold),
                Format(Math.Min(0.95, Math.Round(Math.Max(confidenceThreshold, c1 + 0.05), 3))),
                "提高分类置信度门限，将模糊样本转入人工复核（REVIEW）避免误放行。", 0.8, "Medium");
        }

        if (rejectionRate is { } rej && rej > 0.15)
        {
            draft.Finding("classification-high-rejection", "Warning",
                $"分类未知/拒识率达到 {Percent(rej)}，置信度阈值 {Format(confidenceThreshold)} 可能偏高或存在光照偏移。");
            draft.Recommend("confidenceThreshold", Format(confidenceThreshold),
                Format(Math.Max(0.1, Math.Round(confidenceThreshold * 0.85, 3))),
                "适度下调分类置信度阈值（约 15%），并结合代表性样本复核误分类风险。", 0.76, "Medium");
        }

        if (misclassRate is { } mis && mis > 0.05)
        {
            draft.Finding("classification-misclassification", "Critical",
                $"分类误判率达到 {Percent(mis)}，单纯调节阈值难以解决类别特征重叠，建议补充混淆类别的困难样本重新训练。");
        }

        if (top1 is { } meanConf && meanConf < 0.5)
        {
            draft.Finding("low-classification-confidence", "Warning",
                $"平均分类置信度 {Format(meanConf)} 偏低，请核查裁剪 ROI、光照一致性及训练样本覆盖度。");
        }

        return Finalize(context, draft);
    }

    private NodeDiagnosisResult DiagnoseSegmentation(NodeDiagnosisContext context)
    {
        var draft = NewDraft();
        var maskAreaRatio = Metric(context, "maskAreaRatio");
        var meanIou = Metric(context, "meanIou");
        var fragmentCount = Metric(context, "fragmentCount");
        var confidence = Metric(context, "meanConfidence") ?? Metric(context, "confidence");
        var maskThreshold = Number(context, "maskThreshold", 0.5);
        var confidenceThreshold = Number(context, "confidenceThreshold", 0.25);
        var minArea = Number(context, "minArea", 20);

        draft.Observe("task=segmentation");
        draft.Observe($"maskThreshold={Format(maskThreshold)}");
        if (maskAreaRatio is { } areaRatio) draft.Observe($"maskAreaRatio={Percent(areaRatio)}");
        if (meanIou is { } iou) draft.Observe($"meanIou={Format(iou)}");
        if (fragmentCount is { } frag) draft.Observe($"fragmentCount={Format(frag)}");

        if (maskAreaRatio is { } ratio && (ratio < 0.002 || ratio > 0.85))
        {
            var isTooSmall = ratio < 0.002;
            draft.Finding("segmentation-mask-area-abnormal", "Warning",
                isTooSmall
                    ? $"分割前景掩码占比过低（{Percent(ratio)}），存在漏分割风险。"
                    : $"分割前景掩码占比过高（{Percent(ratio)}），存在背景误分割/过分割风险。");
            var suggestedMask = isTooSmall
                ? Math.Max(0.2, Math.Round(maskThreshold * 0.8, 3))
                : Math.Min(0.85, Math.Round(maskThreshold * 1.15, 3));
            draft.Recommend("maskThreshold", Format(maskThreshold), Format(suggestedMask),
                isTooSmall ? "适当降低像素掩码阈值以召回弱缺陷区域。" : "适当提高像素掩码阈值以抑制背景误响应。", 0.8, "Medium");
        }

        if (fragmentCount is { } fragments && fragments > 8)
        {
            draft.Finding("segmentation-fragmented-masks", "Warning",
                $"分割碎片化连通域数量偏多（{Format(fragments)} 个），存在孤立噪点。");
            draft.Recommend("minArea", Format(minArea), Format(Math.Round(minArea * 1.5)),
                "提高最小连通域面积过滤门限，消除分割边缘毛刺与孤立噪点。", 0.78, "Low");
        }

        if (meanIou is { } iouScore && iouScore < 0.7)
        {
            draft.Finding("segmentation-low-iou", "Warning",
                $"分割平均 IoU 仅 {Format(iouScore)}（低于 0.70），轮廓边界精度不足。");
            var inputWidth = Number(context, "inputWidth", 640);
            draft.Recommend("inputWidth", Format(inputWidth), Format(Math.Round(inputWidth * 1.25)),
                "提升分割模型输入分辨率以改善细小缺陷边缘贴合度。", 0.72, "Medium");
        }

        if (confidence is { } conf && conf < 0.4)
        {
            draft.Finding("low-segmentation-confidence", "Warning",
                $"分割平均置信度 {Format(conf)} 偏低，建议降低 confidenceThreshold ({Format(confidenceThreshold)}) 或核查图像对比度。");
        }

        return Finalize(context, draft);
    }

    private NodeDiagnosisResult DiagnosePose(NodeDiagnosisContext context)
    {
        var draft = NewDraft();
        var kpConf = Metric(context, "keypointMeanConfidence") ?? Metric(context, "meanConfidence");
        var kpMissing = Metric(context, "keypointMissingRatio");
        var poseError = Metric(context, "poseErrorPx");
        var keypointThreshold = Number(context, "keypointThreshold", 0.3);
        var confidenceThreshold = Number(context, "confidenceThreshold", 0.25);

        draft.Observe("task=pose");
        draft.Observe($"keypointThreshold={Format(keypointThreshold)}");
        if (kpConf is { } kpc) draft.Observe($"keypointMeanConfidence={Format(kpc)}");
        if (kpMissing is { } kpm) draft.Observe($"keypointMissingRatio={Percent(kpm)}");
        if (poseError is { } pe) draft.Observe($"poseErrorPx={Format(pe)}");

        if (kpMissing is { } missing && missing > 0.1)
        {
            draft.Finding("pose-keypoints-missing", "Critical",
                $"关键点缺失率达到 {Percent(missing)}，存在遮挡或关键点阈值 {Format(keypointThreshold)} 偏高。");
            draft.Recommend("keypointThreshold", Format(keypointThreshold),
                Format(Math.Max(0.1, Math.Round(keypointThreshold * 0.75, 3))),
                "适当下调关键点置信度阈值以保留部分遮挡下的候选关键点。", 0.8, "Medium");
        }

        if (kpConf is { } conf && conf < 0.45)
        {
            draft.Finding("pose-low-keypoint-confidence", "Warning",
                $"关键点平均置信度 {Format(conf)} 偏低；请检查目标旋转范围与局部遮挡情况。");
            draft.Recommend("confidenceThreshold", Format(confidenceThreshold),
                Format(Math.Max(0.1, Math.Round(confidenceThreshold * 0.8, 3))),
                "适度放宽目标检测前置置信度阈值，避免低分框导致整帧姿态丢失。", 0.74, "Medium");
        }

        if (poseError is { } err && err > 3.0)
        {
            draft.Finding("pose-high-localization-error", "Warning",
                $"关键点/姿态平均定位误差 {Format(err)}px 超过 3.0px；建议提高输入分辨率或复核关键点标注一致性。");
        }

        return Finalize(context, draft);
    }

    private NodeDiagnosisResult DiagnoseDetection(NodeDiagnosisContext context)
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

        draft.Observe("task=detection");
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
