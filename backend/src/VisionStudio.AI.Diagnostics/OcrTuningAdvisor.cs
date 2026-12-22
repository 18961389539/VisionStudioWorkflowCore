using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Diagnostics;

/// <summary>OCR 诊断：定位、字符置信度。</summary>
public sealed class OcrTuningAdvisor : NodeDiagnosisAdvisorBase
{
    public override string NodeType => "recognition.ocr";
    public override string AdvisorId => "ocr";
    public override string Title => "OCR 识别诊断";
    public override IReadOnlyList<string> SupportedNodeTypes => ["recognition.ocr"];
    public override IReadOnlyList<string> MetricHints =>
        ["textCount", "expectedTextCount", "localizationRate", "meanConfidence", "minConfidence", "rotationDeg", "contrast", "blurScore"];
    public override IReadOnlyList<string> ParameterHints =>
        ["minConfidence", "upscale", "binarize", "language", "psm"];
    public override IReadOnlyList<string> Capabilities => ["localization", "character-confidence"];

    protected override NodeDiagnosisResult DiagnoseCore(NodeDiagnosisContext context)
    {
        var draft = NewDraft();
        var textCount = Metric(context, "textCount") ?? Metric(context, "count");
        var expectedCount = Metric(context, "expectedTextCount");
        var localizationRate = Metric(context, "localizationRate");
        var meanConfidence = Metric(context, "meanConfidence") ?? Metric(context, "confidence");
        var minConfidence = Metric(context, "minConfidence");
        var threshold = Number(context, "minConfidence", 0);
        var rotation = Metric(context, "rotationDeg");
        var contrast = Metric(context, "contrast");
        var blur = Metric(context, "blurScore");
        var upscale = Number(context, "upscale", 1);
        var binarize = Text(context, "binarize") ?? "none";

        draft.Observe($"minConfidence={Format(threshold)}");
        draft.Observe($"upscale={Format(upscale)}");
        if (textCount is { } count) draft.Observe($"textCount={Format(count)}");
        if (meanConfidence is { } confidence) draft.Observe($"meanConfidence={Format(confidence)}");

        if ((localizationRate is { } rate && rate < 0.8) || (textCount is { } found && found <= 0 && expectedCount is not 0))
        {
            draft.Finding("ocr-localization-failed", "Warning",
                $"文本定位率 {(localizationRate is { } r ? Percent(r) : "未知")}，识别到 {Format(textCount ?? 0)} 个文本区域；字符可能太小、倾斜或 ROI 不完整。");
            draft.Recommend("upscale", Format(upscale), Format(Math.Min(4, Math.Max(2, Math.Round(upscale * 1.5, 2)))),
                "放大输入图像（1→2/3）可提升小字符定位与识别率。", 0.76, "Low");
            if (context.Parameters?.ContainsKey("psm") == true)
            {
                var psm = Text(context, "psm") ?? "auto";
                draft.Recommend("psm", psm, "6",
                    "若文本为单行/单块，固定页面分割模式（如 PSM 6/7）可减少错误定位。", 0.6, "Medium");
            }
            if (context.Parameters?.ContainsKey("minConfidence") == true && threshold > 0)
                draft.Recommend("minConfidence", Format(threshold), Format(Math.Max(0, Math.Round(threshold * 0.7, 3))),
                    "降低最小置信度门槛以保留临界字符，但必须人工抽查误识别。", 0.65, "Medium");
        }

        if (meanConfidence is { } mean && mean < 0.75)
        {
            draft.Finding("low-ocr-confidence", "Warning",
                $"平均字符置信度 {Format(mean)} 偏低；字符粘连、对比度不足或二值化策略不合适都会降低识别质量。");
            if (binarize.Equals("none", StringComparison.OrdinalIgnoreCase) && (contrast is null or < 0.4 || blur is < 0.4))
                draft.Recommend("binarize", binarize, "otsu",
                    "字符与背景对比度不足时启用 Otsu 二值化可稳定字符轮廓。", 0.72, "Low");
            if (mean < 0.5 && contrast is { } contrastValue && contrastValue < 0.4)
                draft.Finding("low-ocr-contrast", "Warning",
                    $"文本对比度 {Format(contrastValue)} 偏低，请先改善照明/对焦，再考虑放大与二值化。");
        }
        if (minConfidence is { } worst && worst < 0.5)
            draft.Finding("ocr-character-outlier", "Warning",
                $"最低字符置信度 {Format(worst)} 明显低于正常范围，存在错字/漏字风险。");

        if (rotation is { } angle && Math.Abs(angle) > 5)
        {
            draft.Finding("ocr-rotation", "Warning",
                $"文本倾斜 {Format(angle)}°；未做纠偏会使字符分割和识别精度下降。");
            draft.Observe($"rotationDeg={Format(angle)}");
        }
        if (blur is { } blurValue && blurValue < 0.3)
        {
            draft.Finding("ocr-blurry-text", "Warning",
                $"文本清晰度/锐度评分 {Format(blurValue)} 偏低；请检查对焦、运动模糊与相机曝光时间。");
            draft.Observe($"blurScore={Format(blurValue)}");
        }

        return Finalize(context, draft);
    }
}
