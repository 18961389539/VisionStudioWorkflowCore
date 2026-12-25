using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 缺陷节点统一契约（2026-12-18）——与 <see cref="MatchingContract"/> 对齐的缺陷侧契约。
///
/// 所有 Category=Defect 节点统一输出：
/// found / confirmed / passed / defectCount / defectType / defectLevel / confidence /
/// totalArea / maxArea / maxLength / maxWidth / centroid / boundingBox /
/// contours / mask / severity / quality / diagnosticsJson。
///
/// 三个判定概念严格分开（现场最容易混掉的三件事）：
/// <list type="bullet">
/// <item><c>found</c>：检测到候选缺陷（算法给出的候选，尚未确认）。</item>
/// <item><c>confirmed</c>：经过规则或分类确认（filter/classify/几何门限后仍成立）。</item>
/// <item><c>passed</c>：是否满足产品判定标准（可含数量/等级/面积限额，与“有没有缺陷”不同）。</item>
/// </list>
///
/// 没有确认阶段的节点 <c>confirmed ≡ found</c>；没有产品判定门限的节点 <c>passed</c> 默认
/// “无 confirmed 缺陷即合格”，并在 diagnosticsJson.semantics 写明，不假装各节点口径相同。
/// 几何量统一以 measurementUnit / scale 输出（scale 为像素→物理单位的比例尺）。
/// </summary>
internal sealed record DefectCandidateInfo(
    int Index,
    double Area,
    double Length,
    double Width,
    double CentroidX,
    double CentroidY,
    VisionRectangle2D BoundingBox,
    string Type,
    string Level,
    double Confidence,
    double Severity,
    bool Confirmed,
    string? Reason = null,
    IReadOnlyDictionary<string, object?>? Extra = null);

internal sealed class DefectContractReport
{
    public required string NodeType { get; init; }
    public required string AlgorithmBackend { get; init; }
    public string AlgorithmVersion { get; init; } = "1";
    public string ThresholdVersion { get; init; } = "1";
    public string? ModelVersion { get; init; }
    public double? Threshold { get; init; }
    public string? TrainingSetVersion { get; init; }
    public string? SampleId { get; init; }
    public string? SampleSource { get; init; }
    public bool? ReviewRequired { get; init; }
    public bool? HardSample { get; init; }
    public string? MaskRef { get; init; }
    public double HardSampleConfidenceMin { get; init; } = 0.35;
    public double HardSampleConfidenceMax { get; init; } = 0.75;
    public string Schema { get; init; } = DefectContract.Schema;

    // 三概念：null 表示由契约根据候选/确认/判定推导。
    public bool? Found { get; init; }
    public bool? Confirmed { get; init; }
    public bool? Passed { get; init; }

    public long CandidateCount { get; init; }
    public long ConfirmedCount { get; init; }
    /// <summary>写入 defectCount 的显式值；省略时取 ConfirmedCount，再退回 CandidateCount。</summary>
    public long? DefectCount { get; init; }

    public string? DefectType { get; init; }
    public string? DefectLevel { get; init; }
    public double? Confidence { get; init; }

    public double? TotalArea { get; init; }
    public double? MaxArea { get; init; }
    public double? MaxLength { get; init; }
    public double? MaxWidth { get; init; }
    public VisionPoint2D? Centroid { get; init; }
    public VisionRectangle2D? BoundingBox { get; init; }

    /// <summary>0..1 严重度分数；与 defectLevel（minor/major/critical）互补。</summary>
    public double? Severity { get; init; }
    /// <summary>0..1 检测/配准/边缘质量；无物理量时输出 1 并在 semantics 标明 not-applicable。</summary>
    public double? Quality { get; init; }

    public string Unit { get; init; } = "px";
    public string MeasurementUnit { get; init; } = "px";
    /// <summary>每个采样单位（通常为像素）对应多少 measurementUnit。</summary>
    public double Scale { get; init; } = 1d;

    public string? CoordinateFrame { get; init; }
    public IReadOnlyList<DefectCandidateInfo>? Candidates { get; init; }

    // 原图 / 预处理图 / 缺陷图关联（可选，用于追溯与样本回流）。
    public string? SourceImageRef { get; init; }
    public string? PreprocessImageRef { get; init; }
    public string? DefectImageRef { get; init; }

    // 误报 / 漏报 / 召回统计（有真值或对照时才非 null）。
    public long? TruePositiveCount { get; init; }
    public long? FalsePositiveCount { get; init; }
    public long? TrueNegativeCount { get; init; }
    public long? FalseNegativeCount { get; init; }
    public double? FalsePositiveRate { get; init; }
    public double? FalseNegativeRate { get; init; }
    public double? Recall { get; init; }

    // 面积与分级统计（可选由节点或后处理填充）。
    public double? CanvasAreaPx { get; init; }
    public double? ModerateLevelThreshold { get; init; }
    public double? MajorLevelThreshold { get; init; }
    public double? CriticalLevelThreshold { get; init; }

    public string? SamplePath { get; init; }
    public string? FailureReason { get; init; }
    public IDictionary<string, object?>? Parameters { get; init; }
    public IDictionary<string, object?>? ExtraDiagnostics { get; init; }
    public IDictionary<string, object?>? Capabilities { get; init; }
    public double ElapsedMs { get; init; }
}

internal static class DefectContract
{
    public const string Schema = "defect-contract-v1";
    public const int CandidateJsonLimit = 200;

    public const string FoundSemantics = "true when at least one candidate defect was detected (before or without confirmation)";
    public const string ConfirmedSemantics = "true when at least one defect survived rules/classification; equals found when the node has no confirmation stage";
    public const string PassedSemantics = "true when the product meets judgment criteria (quantity/level/area limits); independent of whether any defect was found";

    /// <summary>
    /// 目录声明的统一端口。DefectCatalogContract 与 PostProcess 共用这一处，避免声明与产出漂移。
    /// </summary>
    public static readonly string[] UnifiedOutputs =
    [
        "found", "confirmed", "passed", "defectCount", "defectType", "defectLevel", "confidence",
        "totalArea", "maxArea", "maxLength", "maxWidth", "centroid", "boundingBox",
        "contours", "mask", "severity", "quality", "diagnosticsJson"
    ];

    /// <summary>核心判定与度量端口：缺任一项即视为契约未完成。</summary>
    public static readonly string[] RequiredUnifiedOutputs =
    [
        "found", "confirmed", "passed", "defectCount", "confidence",
        "totalArea", "maxArea", "maxLength", "maxWidth", "centroid", "boundingBox",
        "severity", "quality", "diagnosticsJson"
    ];

    /// <summary>
    /// 调度器后处理入口：在 ValidateOutputs 之前调用，把已有 outputs/summary/detections
    /// 归一成统一缺陷契约。节点若已给出同名端口则保留节点原值（节点口径优先）。
    /// </summary>
    public static NodeExecutorResult PostProcess(
        NodeDefinition node,
        NodeCatalogItem catalog,
        NodeExecutorResult raw,
        double elapsedMs)
    {
        if (!IsDefectNode(catalog)) return raw;

        var outputs = new Dictionary<string, VisionValue>(raw.Outputs, StringComparer.OrdinalIgnoreCase);
        var summary = new Dictionary<string, object?>(raw.Summary, StringComparer.OrdinalIgnoreCase);

        var thresholdVersion = ReadString(outputs, summary, "thresholdVersion")
            ?? NullIfBlank(node.GetString("thresholdVersion", ""))
            ?? "1";
        var algorithmVersion = ReadString(outputs, summary, "algorithmVersion")
            ?? NullIfBlank(node.GetString("algorithmVersion", ""))
            ?? ResolveAlgorithmVersion(summary);
        var modelVersion = ReadString(outputs, summary, "modelVersion")
            ?? NullIfBlank(node.GetString("modelVersion", ""))
            ?? NullIfBlank(node.GetString("referenceVersion", ""))
            ?? algorithmVersion;
        var threshold = ReadDouble(outputs, summary, "threshold")
            ?? ReadDouble(outputs, summary, "minConfidence");
        if (threshold is null)
        {
            var nodeThreshold = node.GetDouble("threshold", double.NaN);
            if (double.IsFinite(nodeThreshold)) threshold = nodeThreshold;
            else
            {
                var minConf = node.GetDouble("minConfidence", double.NaN);
                if (double.IsFinite(minConf) && minConf > 0) threshold = minConf;
            }
        }
        var trainingSetVersion = ReadString(outputs, summary, "trainingSetVersion")
            ?? ReadString(outputs, summary, "datasetVersion")
            ?? NullIfBlank(node.GetString("trainingSetVersion", ""))
            ?? NullIfBlank(node.GetString("datasetVersion", ""));
        var sampleId = ReadString(outputs, summary, "sampleId")
            ?? ReadString(outputs, summary, "sampleRef")
            ?? NullIfBlank(node.GetString("sampleId", ""));
        var sampleSource = ReadString(outputs, summary, "sampleSource")
            ?? NullIfBlank(node.GetString("sampleSource", ""))
            ?? "workflow";
        var maskRef = ReadString(outputs, summary, "maskRef")
            ?? ReadString(outputs, summary, "defectImageRef");
        bool? reviewRequired = TryReadBool(outputs, summary, "reviewRequired", out var revReq) ? revReq : null;
        bool? hardSample = TryReadBool(outputs, summary, "hardSample", out var hardSamp) ? hardSamp : null;
        var hardMin = node.GetDouble("hardSampleConfidenceMin", 0.35);
        var hardMax = node.GetDouble("hardSampleConfidenceMax", 0.75);
        if (!double.IsFinite(hardMin) || hardMin is < 0 or > 1) hardMin = 0.35;
        if (!double.IsFinite(hardMax) || hardMax < hardMin || hardMax > 1) hardMax = 0.75;
        var scale = ReadDouble(outputs, summary, "scale") ?? node.GetDouble("scale", 1d);
        if (!double.IsFinite(scale) || scale <= 0) scale = 1d;
        var measurementUnit = ReadString(outputs, summary, "measurementUnit")
            ?? NullIfBlank(node.GetString("measurementUnit", ""))
            ?? "px";
        if (measurementUnit == "px") scale = 1d;

        var canvasWidth = ReadDouble(outputs, summary, "canvasWidth") ?? node.GetDouble("canvasWidth", 0);
        var canvasHeight = ReadDouble(outputs, summary, "canvasHeight") ?? node.GetDouble("canvasHeight", 0);
        double? canvasAreaPx = canvasWidth > 0 && canvasHeight > 0 ? canvasWidth * canvasHeight : null;

        var moderateThreshold = node.GetDouble("moderateLevelThreshold", 0);
        var majorThreshold = node.GetDouble("majorLevelThreshold", 0);
        var criticalThreshold = node.GetDouble("criticalLevelThreshold", 0);

        var (tp, fp, tn, fn) = ResolveAccuracyCounts(node, outputs, summary);

        var report = new DefectContractReport
        {
            NodeType = catalog.Type,
            AlgorithmBackend = ResolveBackend(summary),
            AlgorithmVersion = algorithmVersion,
            ThresholdVersion = thresholdVersion,
            ModelVersion = modelVersion,
            Threshold = threshold,
            TrainingSetVersion = trainingSetVersion,
            SampleId = sampleId,
            SampleSource = sampleSource,
            ReviewRequired = reviewRequired,
            HardSample = hardSample,
            MaskRef = maskRef,
            HardSampleConfidenceMin = hardMin,
            HardSampleConfidenceMax = hardMax,
            MeasurementUnit = measurementUnit,
            Unit = measurementUnit,
            Scale = scale,
            CanvasAreaPx = canvasAreaPx,
            ModerateLevelThreshold = moderateThreshold > 0 ? moderateThreshold : null,
            MajorLevelThreshold = majorThreshold > 0 ? majorThreshold : null,
            CriticalLevelThreshold = criticalThreshold > 0 ? criticalThreshold : null,
            TruePositiveCount = tp,
            FalsePositiveCount = fp,
            TrueNegativeCount = tn,
            FalseNegativeCount = fn,
            ElapsedMs = elapsedMs
        };
        Apply(outputs, summary, report);
        return raw with { Outputs = outputs, Summary = summary };
    }

    public static bool IsDefectNode(NodeCatalogItem catalog)
        => string.Equals(catalog.Category, "Defect", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 把统一缺陷字段写入 outputs/summary。节点可先填好自己的端口再调用；
    /// 本方法只补缺失项，并始终重写 diagnosticsJson 为统一 schema。
    /// </summary>
    internal static void Apply(
        Dictionary<string, VisionValue> outputs,
        Dictionary<string, object?> summary,
        DefectContractReport report)
    {
        var detections = ReadDetections(outputs, summary);
        var candidates = report.Candidates ?? BuildCandidatesFromDetections(detections, summary);

        var candidateCount = report.CandidateCount > 0 ? report.CandidateCount
            : candidates.Count > 0 ? candidates.Count
            : ReadLong(outputs, summary, "candidateCount", ReadLong(outputs, summary, "inputCount", 0));
        if (candidateCount <= 0)
            candidateCount = Math.Max(0, ReadLong(outputs, summary, "count", detections?.Count ?? 0));

        var confirmedCount = report.ConfirmedCount > 0 ? report.ConfirmedCount
            : candidates.Count(c => c.Confirmed);
        if (confirmedCount <= 0 && candidateCount > 0 && !HasConfirmationStage(report.NodeType, outputs, summary))
            confirmedCount = candidateCount;
        if (confirmedCount <= 0)
            confirmedCount = Math.Max(0, ReadLong(outputs, summary, "confirmedCount", 0));

        var defectCount = report.DefectCount ?? Math.Max(confirmedCount, 0);
        if (defectCount <= 0 && candidateCount > 0 && confirmedCount <= 0 && !HasConfirmationStage(report.NodeType, outputs, summary))
            defectCount = candidateCount;

        var hasExplicitFound = outputs.ContainsKey("found") || summary.ContainsKey("found") || report.Found is not null;
        var found = report.Found ?? ReadBool(outputs, summary, "found", candidateCount > 0);
        if (!found && candidateCount > 0) found = true;
        // 非检出类缺陷节点（平场校正等）在成功完成且未显式给出 found 时置 true，避免“永远 false”的假语义。
        // 已显式输出 found 的节点（含 measure.regionIntensity 空区）一律尊重节点口径。
        if (!hasExplicitFound && candidateCount <= 0 && !LooksLikeDetector(report.NodeType))
            found = true;

        var confirmed = report.Confirmed ?? ReadBool(outputs, summary, "confirmed", confirmedCount > 0);
        if (!confirmed && confirmedCount > 0) confirmed = true;

        var passed = report.Passed ?? ResolvePassed(outputs, summary, report.NodeType, found, confirmed, defectCount);
        var reason = report.FailureReason ?? (passed ? "none" : found || confirmed ? "defect-exceeds-limit" : ReadString(outputs, summary, "reason") ?? "none");
        if (passed) reason = "none";

        var totalArea = FirstFinite(report.TotalArea,
            ReadDouble(outputs, summary, "totalArea"),
            ReadDouble(outputs, summary, "totalDefectArea"),
            ReadDouble(outputs, summary, "area"),
            Sum(candidates, c => c.Area));
        var maxArea = FirstFinite(report.MaxArea,
            ReadDouble(outputs, summary, "maxArea"),
            ReadDouble(outputs, summary, "maxDefectArea"),
            Max(candidates, c => c.Area));
        var maxLength = FirstFinite(report.MaxLength,
            ReadDouble(outputs, summary, "maxLength"),
            Max(candidates, c => c.Length));
        var maxWidth = FirstFinite(report.MaxWidth,
            ReadDouble(outputs, summary, "maxWidth"),
            Max(candidates, c => c.Width));

        var centroid = report.Centroid ?? ResolveCentroid(outputs, candidates);
        var boundingBox = report.BoundingBox ?? ResolveBoundingBox(outputs, candidates);

        var defectType = report.DefectType ?? ResolveDominantString(candidates, c => c.Type, "unknown");
        var thresholdVersion = string.IsNullOrWhiteSpace(report.ThresholdVersion)
            ? ReadString(outputs, summary, "thresholdVersion") ?? "1"
            : report.ThresholdVersion;

        var unit = string.IsNullOrWhiteSpace(report.Unit) ? "px" : report.Unit;
        var measurementUnit = string.IsNullOrWhiteSpace(report.MeasurementUnit) ? unit : report.MeasurementUnit;
        var scale = double.IsFinite(report.Scale) && report.Scale > 0 ? report.Scale : 1d;
        var coordinateFrame = report.CoordinateFrame
            ?? ReadString(outputs, summary, "coordinateFrame")
            ?? "CurrentImage";

        var gradedCandidates = ApplyLevelThresholds(
            candidates, report.ModerateLevelThreshold, report.MajorLevelThreshold, report.CriticalLevelThreshold);
        var defectLevel = report.DefectLevel ?? ResolveDominantLevel(gradedCandidates, outputs, summary);
        var gradeCounts = CountByLevel(gradedCandidates);

        // 像素面积 / 物理面积 / 面积占比
        var totalAreaPx = ReadDouble(outputs, summary, "totalAreaPx")
            ?? (candidates.Count > 0 ? Sum(candidates, c => c.Area) : totalArea / Math.Max(scale * scale, 1e-12));
        var maxAreaPx = ReadDouble(outputs, summary, "maxAreaPx")
            ?? (candidates.Count > 0 ? Max(candidates, c => c.Area) : maxArea / Math.Max(scale * scale, 1e-12));
        var totalPhysicalArea = totalAreaPx * scale * scale;
        var maxPhysicalArea = maxAreaPx * scale * scale;
        var canvasAreaPx = report.CanvasAreaPx ?? ReadDouble(outputs, summary, "canvasAreaPx");
        double? areaRatio = canvasAreaPx is > 0 ? Math.Clamp(totalAreaPx / canvasAreaPx.Value, 0d, 1d) : null;

        // 误报率 (FPR) / 漏报率 (FNR) / 召回率 (Recall) 分开统计
        var tpCount = report.TruePositiveCount ?? ReadNullableLong(outputs, summary, "truePositiveCount");
        var fpCount = report.FalsePositiveCount ?? ReadNullableLong(outputs, summary, "falsePositiveCount");
        var tnCount = report.TrueNegativeCount ?? ReadNullableLong(outputs, summary, "trueNegativeCount");
        var fnCount = report.FalseNegativeCount ?? ReadNullableLong(outputs, summary, "falseNegativeCount");
        var fpr = report.FalsePositiveRate ?? ReadDouble(outputs, summary, "falsePositiveRate");
        var fnr = report.FalseNegativeRate ?? ReadDouble(outputs, summary, "falseNegativeRate");
        var recall = report.Recall ?? ReadDouble(outputs, summary, "recall");
        if (fpr is null && fpCount is { } fpVal && tnCount is { } tnVal && fpVal + tnVal > 0)
            fpr = Math.Round(fpVal / (double)(fpVal + tnVal), 6);
        if (fnr is null && fnCount is { } fnVal && tpCount is { } tpVal && tpVal + fnVal > 0)
            fnr = Math.Round(fnVal / (double)(tpVal + fnVal), 6);
        if (recall is null && tpCount is { } tpVal2 && fnCount is { } fnVal2 && tpVal2 + fnVal2 > 0)
            recall = Math.Round(tpVal2 / (double)(tpVal2 + fnVal2), 6);

        var confidence = FirstFinite(report.Confidence,
            ReadDouble(outputs, summary, "confidence"),
            Mean(candidates, c => c.Confidence),
            found ? 1d : 0d);
        confidence = Math.Clamp(confidence, 0, 1);

        var severity = FirstFinite(report.Severity,
            ReadDouble(outputs, summary, "severity"),
            ReadDouble(outputs, summary, "maxSeverity"),
            Max(candidates, c => c.Severity),
            found ? 0.5 : 0d);
        severity = Math.Clamp(severity, 0, 1);

        var quality = FirstFinite(report.Quality,
            ReadDouble(outputs, summary, "quality"),
            ReadDouble(outputs, summary, "registrationQuality"),
            ReadDouble(outputs, summary, "edgeQuality"),
            1d);
        quality = Math.Clamp(quality, 0, 1);

        var modelVersion = NullIfBlank(report.ModelVersion)
            ?? ReadString(outputs, summary, "modelVersion")
            ?? report.AlgorithmVersion;
        var threshold = report.Threshold ?? ReadDouble(outputs, summary, "threshold") ?? 0.5;
        var trainingSetVersion = NullIfBlank(report.TrainingSetVersion)
            ?? ReadString(outputs, summary, "trainingSetVersion")
            ?? ReadString(outputs, summary, "datasetVersion");
        var sampleId = NullIfBlank(report.SampleId)
            ?? ReadString(outputs, summary, "sampleId")
            ?? NullIfBlank(report.SamplePath);
        var sampleSource = NullIfBlank(report.SampleSource)
            ?? ReadString(outputs, summary, "sampleSource")
            ?? "workflow";

        var inHardConfidenceZone = confidence >= report.HardSampleConfidenceMin && confidence <= report.HardSampleConfidenceMax;
        var hardSample = report.HardSample
            ?? (TryReadBool(outputs, summary, "hardSample", out var hsVal) ? hsVal : (inHardConfidenceZone || (found && !confirmed)));
        var reviewRequired = report.ReviewRequired
            ?? (TryReadBool(outputs, summary, "reviewRequired", out var rrVal) ? rrVal : (hardSample || (found && !confirmed)));
        var maskRef = NullIfBlank(report.MaskRef)
            ?? ReadString(outputs, summary, "maskRef")
            ?? NullIfBlank(report.DefectImageRef)
            ?? (outputs.ContainsKey("mask") ? "mask-inline" : null);
        var bboxArray = new[]
        {
            Math.Round(boundingBox.X, 2),
            Math.Round(boundingBox.Y, 2),
            Math.Round(boundingBox.Width, 2),
            Math.Round(boundingBox.Height, 2)
        };
        var evidence = new Dictionary<string, object?>
        {
            ["bbox"] = bboxArray,
            ["mask"] = maskRef
        };
        var resultVerdict = passed ? "OK" : "NG";

        // 节点已给出的同名端口保留；否则写入统一值。
        SetIfAbsent(outputs, "found", VisionValue.Boolean(found));
        SetIfAbsent(outputs, "confirmed", VisionValue.Boolean(confirmed));
        SetIfAbsent(outputs, "passed", VisionValue.Boolean(passed));
        SetIfAbsent(outputs, "defectCount", VisionValue.Integer(defectCount));
        SetIfAbsent(outputs, "defectType", VisionValue.String(defectType));
        SetIfAbsent(outputs, "defectLevel", VisionValue.String(defectLevel));
        SetIfAbsent(outputs, "confidence", VisionValue.Double(confidence));
        SetIfAbsent(outputs, "totalArea", VisionValue.Double(totalArea));
        SetIfAbsent(outputs, "maxArea", VisionValue.Double(maxArea));
        SetIfAbsent(outputs, "maxLength", VisionValue.Double(maxLength));
        SetIfAbsent(outputs, "maxWidth", VisionValue.Double(maxWidth));
        SetIfAbsent(outputs, "centroid", VisionValue.Point(centroid));
        SetIfAbsent(outputs, "boundingBox", VisionValue.Rectangle(boundingBox));
        SetIfAbsent(outputs, "severity", VisionValue.Double(severity));
        SetIfAbsent(outputs, "quality", VisionValue.Double(quality));
        if (!outputs.ContainsKey("contours") && outputs.TryGetValue("contourList", out var contourList))
            outputs["contours"] = contourList;
        if (!outputs.ContainsKey("mask") && outputs.TryGetValue("image", out var maskImage) && maskImage.Type == VisionDataType.Image)
        {
            // 仅当节点没有独立 mask 时，不把原图误当成缺陷掩膜；保持缺失由 Optional 端口表达。
        }

        summary["found"] = found;
        summary["confirmed"] = confirmed;
        summary["passed"] = passed;
        summary["defectCount"] = defectCount;
        summary["candidateCount"] = candidateCount;
        summary["confirmedCount"] = confirmedCount;
        summary["defectType"] = defectType;
        summary["defectLevel"] = defectLevel;
        summary["confidence"] = confidence;
        summary["totalArea"] = totalArea;
        summary["maxArea"] = maxArea;
        summary["maxLength"] = maxLength;
        summary["maxWidth"] = maxWidth;
        summary["severity"] = severity;
        summary["quality"] = quality;
        summary["algorithmBackend"] = report.AlgorithmBackend;
        summary["algorithmVersion"] = report.AlgorithmVersion;
        summary["thresholdVersion"] = thresholdVersion;
        summary["modelVersion"] = modelVersion;
        summary["threshold"] = Math.Round(threshold, 6);
        if (trainingSetVersion is not null) summary["trainingSetVersion"] = trainingSetVersion;
        if (sampleId is not null) summary["sampleId"] = sampleId;
        summary["sampleSource"] = sampleSource;
        summary["reviewRequired"] = reviewRequired;
        summary["hardSample"] = hardSample;
        summary["evidence"] = evidence;
        summary["result"] = resultVerdict;
        summary["unit"] = unit;
        summary["measurementUnit"] = measurementUnit;
        summary["scale"] = scale;
        summary["coordinateFrame"] = coordinateFrame;
        summary["totalAreaPx"] = Math.Round(totalAreaPx, 4);
        summary["maxAreaPx"] = Math.Round(maxAreaPx, 4);
        summary["totalPhysicalArea"] = Math.Round(totalPhysicalArea, 4);
        summary["maxPhysicalArea"] = Math.Round(maxPhysicalArea, 4);
        if (areaRatio is { } ar) summary["areaRatio"] = Math.Round(ar, 6);
        summary["gradeCounts"] = gradeCounts;
        if (fpr is { } fprOut) summary["falsePositiveRate"] = fprOut;
        if (fnr is { } fnrOut) summary["falseNegativeRate"] = fnrOut;
        if (recall is { } recOut) summary["recall"] = recOut;

        var diagnosticsJson = BuildDiagnosticsJson(
            report, thresholdVersion, modelVersion, threshold, trainingSetVersion, sampleId, sampleSource,
            reviewRequired, hardSample, evidence, resultVerdict,
            found, confirmed, passed, defectCount, candidateCount, confirmedCount,
            defectType, defectLevel, confidence, totalArea, maxArea, maxLength, maxWidth,
            centroid, boundingBox, severity, quality, unit, measurementUnit, scale,
            coordinateFrame, gradedCandidates, gradeCounts,
            totalAreaPx, maxAreaPx, totalPhysicalArea, maxPhysicalArea, areaRatio,
            tpCount, fpCount, tnCount, fnCount, fpr, fnr, recall, reason);
        // 合并进既有 diagnostics，保留节点自有的 evidence / registration / 门限明细。
        var mergedJson = MergeDiagnostics(outputs, summary, diagnosticsJson);
        outputs["diagnosticsJson"] = VisionValue.String(mergedJson);
        if (outputs.ContainsKey("diagnostics"))
            outputs["diagnostics"] = VisionValue.String(mergedJson);
        summary["diagnostics"] = mergedJson;
        summary["diagnosticsJson"] = mergedJson;
    }

    /// <summary>把统一契约字段合并进节点已有 diagnostics JSON，节点自有键优先保留。</summary>
    private static string MergeDiagnostics(
        Dictionary<string, VisionValue> outputs,
        Dictionary<string, object?> summary,
        string unifiedJson)
    {
        string? rawJson = null;
        if (outputs.TryGetValue("diagnosticsJson", out var dj) && dj.Value is string s1 && !string.IsNullOrWhiteSpace(s1))
            rawJson = s1;
        else if (outputs.TryGetValue("diagnostics", out var d) && d.Value is string s2 && !string.IsNullOrWhiteSpace(s2))
            rawJson = s2;
        else if (summary.TryGetValue("diagnostics", out var sd) && sd is string s3 && !string.IsNullOrWhiteSpace(s3))
            rawJson = s3;

        try
        {
            if (rawJson is not null && JsonNode.Parse(rawJson) is JsonObject existing
                && JsonNode.Parse(unifiedJson) is JsonObject unified)
            {
                foreach (var pair in unified)
                {
                    if (existing[pair.Key] is JsonObject existingObj && pair.Value is JsonObject unifiedObj)
                    {
                        foreach (var nested in unifiedObj)
                            existingObj[nested.Key] ??= nested.Value?.DeepClone();
                    }
                    else
                    {
                        existing[pair.Key] = pair.Value?.DeepClone();
                    }
                }
                return existing.ToJsonString();
            }
        }
        catch (JsonException)
        {
            // 节点 diagnostics 不是合法 JSON 对象时直接采用统一契约 JSON。
        }
        return unifiedJson;
    }

    private static string BuildDiagnosticsJson(
        DefectContractReport report,
        string thresholdVersion,
        string modelVersion,
        double threshold,
        string? trainingSetVersion,
        string? sampleId,
        string sampleSource,
        bool reviewRequired,
        bool hardSample,
        Dictionary<string, object?> evidence,
        string resultVerdict,
        bool found, bool confirmed, bool passed, long defectCount, long candidateCount, long confirmedCount,
        string defectType, string defectLevel, double confidence,
        double totalArea, double maxArea, double maxLength, double maxWidth,
        VisionPoint2D centroid, VisionRectangle2D boundingBox,
        double severity, double quality,
        string unit, string measurementUnit, double scale, string coordinateFrame,
        IReadOnlyList<DefectCandidateInfo> candidates,
        Dictionary<string, int> gradeCounts,
        double totalAreaPx, double maxAreaPx, double totalPhysicalArea, double maxPhysicalArea, double? areaRatio,
        long? tpCount, long? fpCount, long? tnCount, long? fnCount,
        double? fpr, double? fnr, double? recall,
        string reason)
    {
        var diagnostics = new Dictionary<string, object?>
        {
            ["schema"] = Schema,
            ["nodeType"] = report.NodeType,
            ["algorithmBackend"] = report.AlgorithmBackend,
            ["algorithmVersion"] = report.AlgorithmVersion,
            ["thresholdVersion"] = thresholdVersion,
            ["modelVersion"] = modelVersion,
            ["threshold"] = Math.Round(threshold, 6),
            ["trainingSetVersion"] = trainingSetVersion,
            ["sampleId"] = sampleId,
            ["sampleSource"] = sampleSource,
            ["reviewRequired"] = reviewRequired,
            ["hardSample"] = hardSample,
            ["evidence"] = evidence,
            ["result"] = resultVerdict,
            ["found"] = found,
            ["confirmed"] = confirmed,
            ["passed"] = passed,
            ["defectCount"] = defectCount,
            ["candidateCount"] = candidateCount,
            ["confirmedCount"] = confirmedCount,
            ["defectType"] = defectType,
            ["defectLevel"] = defectLevel,
            ["gradeCounts"] = gradeCounts,
            ["confidence"] = confidence,
            ["totalArea"] = totalArea,
            ["maxArea"] = maxArea,
            ["areaStats"] = new Dictionary<string, object?>
            {
                ["totalAreaPx"] = Math.Round(totalAreaPx, 4),
                ["maxAreaPx"] = Math.Round(maxAreaPx, 4),
                ["totalPhysicalArea"] = Math.Round(totalPhysicalArea, 4),
                ["maxPhysicalArea"] = Math.Round(maxPhysicalArea, 4),
                ["areaRatio"] = areaRatio is { } ratio ? Math.Round(ratio, 6) : null,
                ["unit"] = measurementUnit,
                ["scale"] = scale
            },
            ["maxLength"] = maxLength,
            ["maxWidth"] = maxWidth,
            ["centroid"] = new Dictionary<string, object?> { ["x"] = centroid.X, ["y"] = centroid.Y },
            ["boundingBox"] = new Dictionary<string, object?>
            {
                ["x"] = boundingBox.X, ["y"] = boundingBox.Y,
                ["width"] = boundingBox.Width, ["height"] = boundingBox.Height,
                ["angleDeg"] = boundingBox.AngleDeg
            },
            ["severity"] = severity,
            ["quality"] = quality,
            ["unit"] = unit,
            ["measurementUnit"] = measurementUnit,
            ["scale"] = scale,
            ["coordinateFrame"] = coordinateFrame,
            ["reason"] = reason,
            ["semantics"] = new Dictionary<string, object?>
            {
                ["found"] = FoundSemantics,
                ["confirmed"] = ConfirmedSemantics,
                ["passed"] = PassedSemantics
            },
            ["imageRefs"] = new Dictionary<string, object?>
            {
                ["source"] = report.SourceImageRef,
                ["preprocess"] = report.PreprocessImageRef,
                ["defect"] = report.DefectImageRef
            },
            ["accuracy"] = new Dictionary<string, object?>
            {
                ["truePositiveCount"] = tpCount,
                ["falsePositiveCount"] = fpCount,
                ["trueNegativeCount"] = tnCount,
                ["falseNegativeCount"] = fnCount,
                ["falsePositiveRate"] = fpr,
                ["falseNegativeRate"] = fnr,
                ["recall"] = recall,
                ["fprDefined"] = fpr is not null,
                ["fnrDefined"] = fnr is not null,
                ["recallDefined"] = recall is not null,
                ["available"] = fpCount is not null || fnCount is not null || tpCount is not null || tnCount is not null
                    || fpr is not null || fnr is not null || recall is not null
            },
            ["samples"] = new Dictionary<string, object?>
            {
                ["path"] = report.SamplePath,
                ["saved"] = report.SamplePath is not null
            },
            ["candidatesJsonCount"] = Math.Min(candidates.Count, CandidateJsonLimit),
            ["candidatesJsonLimit"] = CandidateJsonLimit,
            ["elapsedMs"] = report.ElapsedMs,
            ["capabilities"] = report.Capabilities,
            ["parameters"] = report.Parameters,
            ["extra"] = report.ExtraDiagnostics
        };
        return JsonSerializer.Serialize(diagnostics);
    }

    /// <summary>候选列表 JSON：与匹配契约同构，供误报回放与样本导出消费。</summary>
    internal static string SerializeCandidates(IReadOnlyList<DefectCandidateInfo> candidates)
    {
        var payload = new List<Dictionary<string, object?>>(Math.Min(candidates.Count, CandidateJsonLimit));
        for (var index = 0; index < candidates.Count && index < CandidateJsonLimit; index++)
        {
            var c = candidates[index];
            var item = new Dictionary<string, object?>
            {
                ["index"] = c.Index,
                ["area"] = c.Area,
                ["length"] = c.Length,
                ["width"] = c.Width,
                ["centroidX"] = c.CentroidX,
                ["centroidY"] = c.CentroidY,
                ["boundingBox"] = new Dictionary<string, object?>
                {
                    ["x"] = c.BoundingBox.X, ["y"] = c.BoundingBox.Y,
                    ["width"] = c.BoundingBox.Width, ["height"] = c.BoundingBox.Height
                },
                ["type"] = c.Type,
                ["level"] = c.Level,
                ["confidence"] = c.Confidence,
                ["severity"] = c.Severity,
                ["confirmed"] = c.Confirmed,
                ["reason"] = c.Reason
            };
            if (c.Extra is not null)
                foreach (var pair in c.Extra) item[pair.Key] = pair.Value;
            payload.Add(item);
        }
        return JsonSerializer.Serialize(payload);
    }

    private static IReadOnlyList<DefectCandidateInfo> BuildCandidatesFromDetections(
        IReadOnlyList<VisionDetection>? detections,
        Dictionary<string, object?> summary)
    {
        if (detections is null || detections.Count == 0) return [];
        var result = new List<DefectCandidateInfo>(detections.Count);
        for (var index = 0; index < detections.Count; index++)
        {
            var d = detections[index];
            var width = d.BoundingBox.Width > 0 ? d.BoundingBox.Width : d.Width;
            var height = d.BoundingBox.Height > 0 ? d.BoundingBox.Height : d.Height;
            var length = Math.Max(width, height);
            var shortSide = Math.Min(width, height);
            var confidence = d.Confidence ?? 1d;
            result.Add(new DefectCandidateInfo(
                d.Index,
                d.Area,
                length,
                shortSide,
                d.X + width / 2d,
                d.Y + height / 2d,
                d.BoundingBox.Width > 0 ? d.BoundingBox : new VisionRectangle2D(d.X, d.Y, width, height),
                "unknown",
                "minor",
                Math.Clamp(confidence, 0, 1),
                Math.Clamp(confidence, 0, 1),
                Confirmed: true,
                Reason: "accepted"));
        }
        return result;
    }

    private static bool LooksLikeDetector(string nodeType)
    {
        var type = nodeType.ToLowerInvariant();
        return type.StartsWith("defect.", StringComparison.Ordinal)
            || type.Contains("threshold", StringComparison.Ordinal)
            || type.Contains("difference", StringComparison.Ordinal)
            || type.Contains("compare", StringComparison.Ordinal)
            || type.Contains("scratch", StringComparison.Ordinal)
            || type.Contains("blob", StringComparison.Ordinal);
    }

    private static bool HasConfirmationStage(string nodeType, Dictionary<string, VisionValue> outputs, Dictionary<string, object?> summary)
    {
        if (nodeType.Contains("filter", StringComparison.OrdinalIgnoreCase)
            || nodeType.Contains("classify", StringComparison.OrdinalIgnoreCase)
            || nodeType.Contains("cluster", StringComparison.OrdinalIgnoreCase))
            return true;
        return outputs.ContainsKey("confirmedCount") || summary.ContainsKey("confirmedCount")
            || outputs.ContainsKey("removedCount") || summary.ContainsKey("removedCount");
    }

    private static bool ResolvePassed(
        Dictionary<string, VisionValue> outputs,
        Dictionary<string, object?> summary,
        string nodeType,
        bool found, bool confirmed, long defectCount)
    {
        // 节点自己的判定端口优先。
        foreach (var key in new[] { "passed", "pass", "qualityPassed", "withinTolerance" })
        {
            if (TryReadBool(outputs, summary, key, out var value)) return value;
        }
        if (ReadString(outputs, summary, "verdict") is { } verdict)
        {
            if (verdict.Equals("pass", StringComparison.OrdinalIgnoreCase)) return true;
            if (verdict.Equals("fail", StringComparison.OrdinalIgnoreCase)) return false;
            // uncertain 视为不通过：现场宁可复判，不静默放行。
            if (verdict.Equals("uncertain", StringComparison.OrdinalIgnoreCase)) return false;
        }

        // 默认产品判定：有 confirmed 缺陷即 NG；仅有 found 候选且无确认阶段时同样 NG。
        if (confirmed) return false;
        if (found && defectCount > 0) return false;
        return true;
    }

    private static VisionPoint2D ResolveCentroid(Dictionary<string, VisionValue> outputs, IReadOnlyList<DefectCandidateInfo> candidates)
    {
        if (TryReadPoint(outputs, "centroid", out var explicitCentroid)) return explicitCentroid;
        if (TryReadPoint(outputs, "center", out var center)) return center;
        if (candidates.Count == 0) return new VisionPoint2D(0, 0);
        double sumWeight = 0, sumX = 0, sumY = 0;
        foreach (var c in candidates)
        {
            var weight = Math.Max(c.Area, 1e-9);
            sumWeight += weight;
            sumX += c.CentroidX * weight;
            sumY += c.CentroidY * weight;
        }
        return new VisionPoint2D(sumX / sumWeight, sumY / sumWeight);
    }

    private static VisionRectangle2D ResolveBoundingBox(Dictionary<string, VisionValue> outputs, IReadOnlyList<DefectCandidateInfo> candidates)
    {
        if (outputs.TryGetValue("boundingBox", out var box) && box.Value is VisionRectangle2D explicitBox)
            return explicitBox;
        if (candidates.Count == 0) return new VisionRectangle2D(0, 0, 0, 0);
        var minX = candidates.Min(c => c.BoundingBox.X);
        var minY = candidates.Min(c => c.BoundingBox.Y);
        var maxX = candidates.Max(c => c.BoundingBox.X + c.BoundingBox.Width);
        var maxY = candidates.Max(c => c.BoundingBox.Y + c.BoundingBox.Height);
        return new VisionRectangle2D(minX, minY, maxX - minX, maxY - minY);
    }

    private static string ResolveDominantString(IReadOnlyList<DefectCandidateInfo> candidates, Func<DefectCandidateInfo, string> selector, string fallback)
    {
        if (candidates.Count == 0) return fallback;
        return candidates
            .GroupBy(selector)
            .OrderByDescending(g => g.Count())
            .ThenByDescending(g => g.Sum(c => c.Area))
            .First().Key;
    }

    private static string ResolveDominantLevel(
        IReadOnlyList<DefectCandidateInfo> candidates,
        Dictionary<string, VisionValue> outputs,
        Dictionary<string, object?> summary)
    {
        if (ReadString(outputs, summary, "defectLevel") is { } explicitLevel) return explicitLevel;
        if (candidates.Count == 0) return "none";
        // 取最高严重度：critical > major > moderate > minor。
        static int Rank(string level) => level.ToLowerInvariant() switch
        {
            "critical" => 4,
            "major" => 3,
            "moderate" => 2,
            "minor" => 1,
            _ => 0
        };
        return candidates.OrderByDescending(c => Rank(c.Level)).ThenByDescending(c => c.Severity).First().Level;
    }

    private static IReadOnlyList<DefectCandidateInfo> ApplyLevelThresholds(
        IReadOnlyList<DefectCandidateInfo> candidates,
        double? moderateThreshold,
        double? majorThreshold,
        double? criticalThreshold)
    {
        if (candidates.Count == 0 || (moderateThreshold is null && majorThreshold is null && criticalThreshold is null))
            return candidates;

        var result = new List<DefectCandidateInfo>(candidates.Count);
        foreach (var c in candidates)
        {
            var level = c.Level;
            if (criticalThreshold is { } crit && c.Area >= crit) level = "critical";
            else if (majorThreshold is { } maj && c.Area >= maj) level = "major";
            else if (moderateThreshold is { } mod && c.Area >= mod) level = "moderate";
            else level = "minor";
            result.Add(c with { Level = level });
        }
        return result;
    }

    private static Dictionary<string, int> CountByLevel(IReadOnlyList<DefectCandidateInfo> candidates)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["minor"] = 0,
            ["moderate"] = 0,
            ["major"] = 0,
            ["critical"] = 0
        };
        foreach (var c in candidates)
        {
            var key = c.Level.ToLowerInvariant();
            if (counts.ContainsKey(key)) counts[key]++;
        }
        return counts;
    }

    private static (long? Tp, long? Fp, long? Tn, long? Fn) ResolveAccuracyCounts(
        NodeDefinition node,
        Dictionary<string, VisionValue> outputs,
        Dictionary<string, object?> summary)
    {
        var tp = ReadNullableLong(outputs, summary, "truePositiveCount");
        var fp = ReadNullableLong(outputs, summary, "falsePositiveCount");
        var tn = ReadNullableLong(outputs, summary, "trueNegativeCount");
        var fn = ReadNullableLong(outputs, summary, "falseNegativeCount");

        if (tp is not null || fp is not null || tn is not null || fn is not null)
            return (tp, fp, tn, fn);

        if (!node.GetBool("enableAccuracyStats", false))
            return (null, null, null, null);

        var gtJson = node.GetString("groundTruthJson", "");
        if (string.IsNullOrWhiteSpace(gtJson))
            return (null, null, null, null);

        try
        {
            using var doc = JsonDocument.Parse(gtJson);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                long? TryGetLong(string prop)
                    => root.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var val)
                        ? val : null;
                return (
                    TryGetLong("truePositiveCount") ?? TryGetLong("tp"),
                    TryGetLong("falsePositiveCount") ?? TryGetLong("fp"),
                    TryGetLong("trueNegativeCount") ?? TryGetLong("tn"),
                    TryGetLong("falseNegativeCount") ?? TryGetLong("fn"));
            }
        }
        catch (JsonException)
        {
            // Invalid groundTruthJson does not crash execution.
        }
        return (null, null, null, null);
    }

    private static long? ReadNullableLong(Dictionary<string, VisionValue> outputs, Dictionary<string, object?> summary, string key)
    {
        if (outputs.TryGetValue(key, out var raw) && raw.Value is not null)
        {
            var parsed = ToDouble(raw.Value, double.NaN);
            if (double.IsFinite(parsed)) return (long)Math.Round(parsed);
        }
        if (summary.TryGetValue(key, out var s) && s is not null)
        {
            var parsed = ToDouble(s, double.NaN);
            if (double.IsFinite(parsed)) return (long)Math.Round(parsed);
        }
        return null;
    }

    private static double Sum(IReadOnlyList<DefectCandidateInfo> candidates, Func<DefectCandidateInfo, double> selector)
        => candidates.Count == 0 ? 0d : candidates.Sum(selector);

    private static double Max(IReadOnlyList<DefectCandidateInfo> candidates, Func<DefectCandidateInfo, double> selector)
        => candidates.Count == 0 ? 0d : candidates.Max(selector);

    private static double Mean(IReadOnlyList<DefectCandidateInfo> candidates, Func<DefectCandidateInfo, double> selector)
        => candidates.Count == 0 ? 0d : candidates.Average(selector);

    private static double FirstFinite(params double?[] values)
    {
        foreach (var value in values)
            if (value is { } v && double.IsFinite(v)) return v;
        return 0d;
    }

    private static void SetIfAbsent(Dictionary<string, VisionValue> outputs, string name, VisionValue value)
    {
        if (!outputs.ContainsKey(name)) outputs[name] = value;
    }

    private static IReadOnlyList<VisionDetection>? ReadDetections(
        Dictionary<string, VisionValue> outputs, Dictionary<string, object?> summary)
    {
        if (outputs.TryGetValue("detections", out var value) && value.Value is IReadOnlyList<VisionDetection> detections)
            return detections;
        return null;
    }

    private static bool TryReadBool(Dictionary<string, VisionValue> outputs, Dictionary<string, object?> summary, string key, out bool value)
    {
        value = false;
        if (outputs.TryGetValue(key, out var raw) && raw.Value is bool b) { value = b; return true; }
        if (summary.TryGetValue(key, out var s) && s is not null)
        {
            if (s is bool sb) { value = sb; return true; }
            if (s is JsonElement json && json.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                value = json.GetBoolean();
                return true;
            }
        }
        return false;
    }

    private static bool ReadBool(Dictionary<string, VisionValue> outputs, Dictionary<string, object?> summary, string key, bool fallback)
        => TryReadBool(outputs, summary, key, out var value) ? value : fallback;

    private static double? ReadDouble(Dictionary<string, VisionValue> outputs, Dictionary<string, object?> summary, string key)
    {
        if (outputs.TryGetValue(key, out var raw) && raw.Value is not null)
        {
            var parsed = ToDouble(raw.Value, double.NaN);
            if (double.IsFinite(parsed)) return parsed;
        }
        if (summary.TryGetValue(key, out var s) && s is not null)
        {
            var parsed = ToDouble(s, double.NaN);
            if (double.IsFinite(parsed)) return parsed;
        }
        return null;
    }

    private static long ReadLong(Dictionary<string, VisionValue> outputs, Dictionary<string, object?> summary, string key, long fallback)
    {
        if (outputs.TryGetValue(key, out var raw) && raw.Value is not null)
            return (long)Math.Round(ToDouble(raw.Value, fallback));
        if (summary.TryGetValue(key, out var s) && s is not null)
            return (long)Math.Round(ToDouble(s, fallback));
        return fallback;
    }

    private static string? ReadString(Dictionary<string, VisionValue>? outputs, Dictionary<string, object?>? summary, string key)
    {
        if (outputs is not null && outputs.TryGetValue(key, out var raw) && raw.Value is string s && !string.IsNullOrWhiteSpace(s))
            return s;
        if (summary is not null && summary.TryGetValue(key, out var v) && v is not null)
        {
            if (v is string text && !string.IsNullOrWhiteSpace(text)) return text;
            if (v is JsonElement json && json.ValueKind == JsonValueKind.String) return json.GetString();
        }
        return null;
    }

    private static string? ReadString(Dictionary<string, object?> summary, string key)
        => ReadString(null, summary, key);

    private static bool TryReadPoint(Dictionary<string, VisionValue> outputs, string name, out VisionPoint2D point)
    {
        point = default;
        if (!outputs.TryGetValue(name, out var raw)) return false;
        if (raw.Value is VisionPoint2D typed) { point = typed; return true; }
        return false;
    }

    private static string? NullIfBlank(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string ResolveBackend(Dictionary<string, object?> summary)
    {
        foreach (var key in new[] { "algorithmBackend", "matchingBackend", "recognitionBackend", "inferenceBackend" })
        {
            if (ReadString(summary, key) is { Length: > 0 } backend) return backend;
        }
        return "hybrid";
    }

    private static string ResolveAlgorithmVersion(Dictionary<string, object?> summary)
        => ReadString(summary, "algorithmVersion") ?? "1";

    private static double ToDouble(object? value, double fallback) => value switch
    {
        null => fallback,
        double d => double.IsFinite(d) ? d : fallback,
        float f => float.IsFinite(f) ? f : fallback,
        int i => i,
        long l => l,
        short s => s,
        byte b => b,
        decimal m => (double)m,
        JsonElement json => json.ValueKind == JsonValueKind.Number && json.TryGetDouble(out var parsed) ? parsed : fallback,
        _ => double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed : fallback
    };
}
