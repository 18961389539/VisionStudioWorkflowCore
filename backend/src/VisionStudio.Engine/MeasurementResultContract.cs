using System.Text.Json;
using System.Text.Json.Nodes;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine;

/// <summary>
/// 测量节点统一结果模型（2026-12-18）。
///
/// 所有内置测量节点（<c>measure.*</c>、<c>tolerance.*</c> 与 <c>jlvision.measure1d</c>）在目录里统一声明
/// 同一组输出端口，并在调度器返回前由 <see cref="Enrich"/> 集中补齐：
/// <list type="bullet">
/// <item><description>核心字段始终输出：<c>found</c> / <c>passed</c> / <c>unit</c> / <c>algorithmBackend</c> / <c>diagnosticsJson</c>。</description></item>
/// <item><description>可选项仅在节点有对应证据时输出：<c>value</c> / <c>nominal</c> / <c>tolerance</c> / <c>deviation</c> /
/// <c>uncertainty</c> / <c>repeatability</c> / <c>confidence</c> / <c>sampleCount</c> / <c>inlierCount</c> / <c>outlierCount</c>。
/// 引擎不允许发 NaN/Infinity，因此“无此项证据”时省略端口而不是伪造 0。</description></item>
/// </list>
/// 节点原有的同名字段（例如 <c>measure.parallelism.deviation</c> 表示端点漂移）保持原语义，不被覆盖；
/// 统一模型的偏差只在节点未声明同名端口时写入。<c>diagnosticsJson</c> 复用节点已有的 <c>diagnostics</c> JSON，
/// 原本没有诊断输出的节点（如 <c>measure.fuzzyEdge</c>）会得到由统一字段合成的最小 JSON。
/// </summary>
public static class MeasurementResultContract
{
    public const string Found = "found";
    public const string Passed = "passed";
    public const string Value = "value";
    public const string Unit = "unit";
    public const string Nominal = "nominal";
    public const string Tolerance = "tolerance";
    public const string Deviation = "deviation";
    public const string Uncertainty = "uncertainty";
    public const string Repeatability = "repeatability";
    public const string Confidence = "confidence";
    public const string SampleCount = "sampleCount";
    public const string InlierCount = "inlierCount";
    public const string OutlierCount = "outlierCount";
    public const string AlgorithmBackend = "algorithmBackend";
    public const string DiagnosticsJson = "diagnosticsJson";

    // ---- 测量质量信息（2026-12：3.2 每次测量都输出质量信息）----
    /// <summary>统一质量判定：Pass / Fail / Uncertain / Invalid / Error / Skipped（与 AlgorithmOutcome 同值）。</summary>
    public const string QualityGrade = "qualityGrade";
    /// <summary>稳定的机器可读原因代码（camelCase）：ok / toleranceExceeded / rmsExceeded / calibrationInvalid ...</summary>
    public const string ReasonCode = "reasonCode";
    /// <summary>拟合残差 RMS（与节点单位一致）。</summary>
    public const string ResidualRms = "residualRms";
    /// <summary>有效覆盖比例 0..1（圆弧覆盖率、卡尺连续覆盖等）。</summary>
    public const string CoverageRatio = "coverageRatio";
    /// <summary>综合质量评分 0..1（来自边缘评分/内点率等现有证据，不新造质量）。</summary>
    public const string QualityScore = "qualityScore";
    /// <summary>标定状态：Valid / Unbound / Invalid / NotRequired / Unknown（PascalCase）。</summary>
    public const string CalibrationStatus = "calibrationStatus";

    /// <summary>统一结果模型的完整字段顺序（目录端口与摘要键均按此顺序补齐）。</summary>
    public static IReadOnlyList<string> FieldNames { get; } =
    [
        Found, Passed, Value, Unit, Nominal, Tolerance, Deviation, Uncertainty, Repeatability,
        Confidence, SampleCount, InlierCount, OutlierCount, AlgorithmBackend, DiagnosticsJson,
        QualityGrade, ReasonCode, ResidualRms, CoverageRatio, QualityScore, CalibrationStatus
    ];

    private static readonly PortDescriptor[] UnifiedPorts =
    [
        new(Found, VisionDataType.Boolean, Required: true),
        new(Passed, VisionDataType.Boolean, Required: true),
        new(Value, VisionDataType.Double, Required: false),
        new(Unit, VisionDataType.String, Required: true),
        new(Nominal, VisionDataType.Double, Required: false),
        new(Tolerance, VisionDataType.Double, Required: false),
        new(Deviation, VisionDataType.Double, Required: false),
        new(Uncertainty, VisionDataType.Double, Required: false),
        new(Repeatability, VisionDataType.Double, Required: false),
        new(Confidence, VisionDataType.Double, Required: false),
        new(SampleCount, VisionDataType.Integer, Required: false),
        new(InlierCount, VisionDataType.Integer, Required: false),
        new(OutlierCount, VisionDataType.Integer, Required: false),
        new(AlgorithmBackend, VisionDataType.String, Required: true),
        new(DiagnosticsJson, VisionDataType.String, Required: true),
        new(QualityGrade, VisionDataType.String, Required: true),
        new(ReasonCode, VisionDataType.String, Required: true),
        new(ResidualRms, VisionDataType.Double, Required: false),
        new(CoverageRatio, VisionDataType.Double, Required: false),
        new(QualityScore, VisionDataType.Double, Required: false),
        new(CalibrationStatus, VisionDataType.String, Required: true)
    ];

    /// <summary>内置测量节点范围：measure.*、tolerance.* 以及 jlvision.measure1d。</summary>
    public static bool IsMeasurementNode(string? nodeType)
    {
        if (string.IsNullOrWhiteSpace(nodeType)) return false;
        return nodeType.StartsWith("measure.", StringComparison.OrdinalIgnoreCase)
            || nodeType.StartsWith("tolerance.", StringComparison.OrdinalIgnoreCase)
            || nodeType.Equals("jlvision.measure1d", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>给目录里的全部测量节点补齐统一结果端口；原有端口（及必需位）保持不变。</summary>
    public static IReadOnlyList<NodeCatalogItem> DeclareCatalog(IReadOnlyList<NodeCatalogItem> items)
        => items.Select(DeclareOutputs).ToArray();

    /// <summary>为单个测量节点声明统一输出端口。非测量节点原样返回。</summary>
    public static NodeCatalogItem DeclareOutputs(NodeCatalogItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!IsMeasurementNode(item.Type)) return item;

        var existing = new HashSet<string>(item.Outputs.Select(port => port.Name), StringComparer.OrdinalIgnoreCase);
        var missing = UnifiedPorts.Where(port => !existing.Contains(port.Name)).ToArray();
        if (missing.Length == 0) return item;

        var outputs = new List<PortDescriptor>(item.Outputs.Count + missing.Length);
        // 保留末尾的 next 控制端口在最后：接线面板按端口顺序展示，控制流出口习惯放在最下面。
        var trailingControl = item.Outputs.Count > 0
            && item.Outputs[^1].DataType == VisionDataType.Control
            && item.Outputs[^1].Name.Equals("next", StringComparison.OrdinalIgnoreCase);
        if (trailingControl)
            outputs.AddRange(item.Outputs.Take(item.Outputs.Count - 1));
        else
            outputs.AddRange(item.Outputs);
        outputs.AddRange(missing);
        if (trailingControl) outputs.Add(item.Outputs[^1]);
        return item with { Outputs = outputs };
    }

    /// <summary>
    /// 在调度器做输出契约校验前补齐统一结果模型的输出端口与摘要键。
    /// 非内置、非测量节点原样返回；已存在的端口/摘要键不覆盖。
    /// </summary>
    public static NodeExecutorResult Enrich(NodeDefinition node, NodeCatalogItem catalog, NodeExecutorResult result)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(result);
        if (!string.Equals(catalog.PluginId, "builtin", StringComparison.Ordinal))
            return result;
        if (!IsMeasurementNode(catalog.Type))
            return result;

        var fields = Resolve(catalog.Type, node, result);

        Dictionary<string, VisionValue>? outputs = null;
        void AddOutput(string name, VisionValue value)
        {
            if (HasKey(outputs ?? result.Outputs, name)) return;
            outputs ??= new Dictionary<string, VisionValue>(result.Outputs, StringComparer.OrdinalIgnoreCase);
            outputs[name] = value;
        }

        void SetOutput(string name, VisionValue value)
        {
            outputs ??= new Dictionary<string, VisionValue>(result.Outputs, StringComparer.OrdinalIgnoreCase);
            outputs[name] = value;
        }

        AddOutput(Found, VisionValue.Boolean(fields.Found));
        AddOutput(Passed, VisionValue.Boolean(fields.Passed));
        AddFinite(Value, fields.Value);
        AddOutput(Unit, VisionValue.String(fields.Unit));
        AddFinite(Nominal, fields.Nominal);
        AddFinite(Tolerance, fields.Tolerance);
        AddFinite(Deviation, fields.Deviation);
        AddFinite(Uncertainty, fields.Uncertainty);
        AddFinite(Repeatability, fields.Repeatability);
        AddFinite(Confidence, fields.Confidence);
        AddCount(SampleCount, fields.SampleCount);
        AddCount(InlierCount, fields.InlierCount);
        AddCount(OutlierCount, fields.OutlierCount);
        AddOutput(AlgorithmBackend, VisionValue.String(fields.AlgorithmBackend));
        // 质量三件套是统一判定的权威值，必须覆盖节点原始大小写（如 calibrationStatus=unbound），
        // 否则同一结果在端口（unbound）与摘要（Unbound）之间出现两种表示。
        SetOutput(QualityGrade, VisionValue.String(fields.QualityGrade ?? nameof(VisionStudio.Abstractions.AlgorithmOutcome.Uncertain)));
        SetOutput(ReasonCode, VisionValue.String(fields.ReasonCode ?? "none"));
        AddFinite(ResidualRms, fields.ResidualRms);
        AddFinite(CoverageRatio, fields.CoverageRatio);
        AddFinite(QualityScore, fields.QualityScore);
        SetOutput(CalibrationStatus, VisionValue.String(fields.CalibrationStatus ?? "NotRequired"));
        // diagnosticsJson 合并了节点原有诊断与统一字段；若别的统一契约（如 Defect）已写过该端口，
        // 用合并后的内容替换而不是保留缺测量字段的旧值。
        if (!(TryGet(result.Outputs, DiagnosticsJson, out var currentDiagnostics)
              && currentDiagnostics.Value is string currentText
              && string.Equals(currentText, fields.DiagnosticsJson, StringComparison.Ordinal)))
        {
            outputs ??= new Dictionary<string, VisionValue>(result.Outputs, StringComparer.OrdinalIgnoreCase);
            outputs[DiagnosticsJson] = VisionValue.String(fields.DiagnosticsJson);
        }

        void AddFinite(string name, double? value)
        {
            if (value is { } number && double.IsFinite(number)) AddOutput(name, VisionValue.Double(number));
        }

        void AddCount(string name, long? value)
        {
            if (value is { } count) AddOutput(name, VisionValue.Integer(count));
        }

        // 摘要统一携带全部 15 个键（无证据的可选项写 null），已有键保留原语义。
        var summary = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in result.Summary) summary[pair.Key] = pair.Value;
        SetSummary(Found, fields.Found);
        SetSummary(Passed, fields.Passed);
        SetSummary(Value, fields.Value);
        SetSummary(Unit, fields.Unit);
        SetSummary(Nominal, fields.Nominal);
        SetSummary(Tolerance, fields.Tolerance);
        SetSummary(Deviation, fields.Deviation);
        SetSummary(Uncertainty, fields.Uncertainty);
        SetSummary(Repeatability, fields.Repeatability);
        SetSummary(Confidence, fields.Confidence);
        SetSummary(SampleCount, fields.SampleCount);
        SetSummary(InlierCount, fields.InlierCount);
        SetSummary(OutlierCount, fields.OutlierCount);
        SetSummary(AlgorithmBackend, fields.AlgorithmBackend);
        SetSummary(DiagnosticsJson, fields.DiagnosticsJson);
        SetSummary(QualityGrade, fields.QualityGrade);
        SetSummary(ReasonCode, fields.ReasonCode);
        SetSummary(ResidualRms, fields.ResidualRms);
        SetSummary(CoverageRatio, fields.CoverageRatio);
        SetSummary(QualityScore, fields.QualityScore);
        SetSummary(CalibrationStatus, fields.CalibrationStatus);

        void SetSummary(string name, object? value)
        {
            // 核心字段强制对齐统一模型；可选字段只在摘要里没有同名键（或原值为 null）时补入，
            // 避免覆盖节点既有的同名语义字段（例如 tolerance.profile 的 nominal="line"）。
            var core = name is Found or Passed or Unit or AlgorithmBackend or DiagnosticsJson
                or QualityGrade or ReasonCode or CalibrationStatus;
            if (core || !summary.TryGetValue(name, out var current) || current is null)
                summary[name] = value;
        }

        return result with
        {
            Outputs = outputs is null ? result.Outputs : outputs,
            Summary = summary
        };
    }

    private sealed class Fields
    {
        public bool? Found;
        public bool? Passed;
        public double? Value;
        public double? Nominal;
        public double? Tolerance;
        public double? Deviation;
        public double? Uncertainty;
        public double? Repeatability;
        public double? Confidence;
        public long? SampleCount;
        public long? InlierCount;
        public long? OutlierCount;
        public string? Unit;
        public string? QualityGrade;
        public string? ReasonCode;
        public double? ResidualRms;
        public double? CoverageRatio;
        public double? QualityScore;
        public string? CalibrationStatus;
    }

    private static MeasurementResultFields Resolve(string type, NodeDefinition node, NodeExecutorResult result)
    {
        var o = result.Outputs;
        var s = result.Summary;
        var key = type.ToLowerInvariant();
        var f = new Fields();

        switch (key)
        {
            case "measure.regionintensity":
                f.Value = Num(o, "mean");
                f.Unit = "gray-level";
                var meanNominal = node.GetDouble("meanNominal", 0);
                if (node.GetBool("enableMeanNominal", meanNominal > 0))
                {
                    var meanTolerance = node.GetDouble("tolerance", 0);
                    f.Nominal = meanNominal;
                    if (meanTolerance > 0) f.Tolerance = meanTolerance;
                    if (f.Value is { } mean) f.Deviation = mean - meanNominal;
                }
                f.SampleCount = Int(o, "pixelCount");
                break;

            case "measure.arcfit":
                f.Value = Num(o, "radius");
                f.Unit = "px";
                f.Uncertainty = Num(o, "radiusUncertainty");
                f.SampleCount = Int(o, "sampleCount");
                f.InlierCount = Int(o, "inlierCount");
                f.OutlierCount = Int(o, "rejectedPointCount");
                if (node.GetDouble("maxDeviation", 0) > 0)
                {
                    f.Nominal = 0;
                    f.Tolerance = node.GetDouble("maxDeviation", 0);
                    f.Deviation = Num(o, "deviation");
                }
                break;

            case "measure.bestfitalign":
                f.Unit = "px";
                f.Deviation = Num(o, "rmsError");
                f.SampleCount = Int(o, "pointCount");
                f.InlierCount = Int(o, "inlierCount");
                if (Int(o, "pointCount") is { } total && Int(o, "inlierCount") is { } kept)
                    f.OutlierCount = Math.Max(0, total - kept);
                break;

            case "measure.caliperarray":
                f.Value = Num(o, "widthMean");
                f.Unit = "px";
                f.Repeatability = Num(o, "widthStd");
                f.SampleCount = Int(o, "validCount");
                if (Int(o, "caliperCount") is { } stations && Int(o, "validCount") is { } valid)
                {
                    f.InlierCount = valid;
                    f.OutlierCount = Math.Max(0, stations - valid);
                }
                if (Bool(o, "toleranceEnabled") == true)
                {
                    f.Nominal = node.GetDouble("nominalWidth", 0);
                    f.Tolerance = EnvelopeTolerance(node.GetDouble("lowerTolerance", 0), node.GetDouble("upperTolerance", 0));
                    f.Deviation = Num(o, "widthDeviation");
                }
                break;

            case "measure.calipercircle":
                f.Value = Num(o, "radius");
                f.Unit = "px";
                f.SampleCount = Int(o, "sampleCount");
                if (Int(o, "sampleCount") is { } used && Int(o, "ignoredCount") is { } ignored)
                {
                    f.InlierCount = used;
                    f.OutlierCount = ignored;
                }
                break;

            case "measure.caliperline":
                f.Value = Num(o, "lineSpan");
                f.Unit = "px";
                f.SampleCount = Int(o, "sampleCount");
                if (Int(o, "sampleCount") is { } fitUsed && Int(o, "ignoredCount") is { } ignoredStations)
                {
                    f.InlierCount = fitUsed;
                    f.OutlierCount = ignoredStations;
                }
                break;

            case "measure.caliper":
                f.Unit = "px";
                f.SampleCount = Int(o, "sampleCount");
                f.Uncertainty = Num(o, "positionUncertainty");
                if (TryGet(o, "point", out var pointValue) && pointValue.Value is VisionPoint2D edgePoint
                    && TryGet(o, "effectiveSearchLine", out var lineValue) && lineValue.Value is VisionLine2D searchLine)
                    f.Value = MeasurementMath.Hypot(edgePoint.X - searchLine.Start.X, edgePoint.Y - searchLine.Start.Y);
                else if (SummaryNum(s, "position") is { } position)
                    f.Value = position;
                break;

            case "measure.caliperwidth":
                f.Value = Num(o, "width");
                f.Unit = "px";
                f.Uncertainty = Num(o, "widthUncertainty");
                f.SampleCount = Int(o, "sampleCount");
                if (Bool(o, "toleranceEnabled") == true)
                {
                    f.Nominal = node.GetDouble("nominalWidth", 0);
                    f.Tolerance = EnvelopeTolerance(node.GetDouble("lowerTolerance", 0), node.GetDouble("upperTolerance", 0));
                    f.Deviation = Num(o, "widthDeviation");
                }
                break;

            case "measure.concentricity":
                f.Value = Num(o, "measuredValue") ?? Num(o, "centerDistance");
                f.Unit = Str(o, "unit") ?? "px";
                f.Uncertainty = Num(o, "centerUncertaintyPx");
                if (Int(o, "sampleCountA") is { } samplesA && Int(o, "sampleCountB") is { } samplesB)
                    f.SampleCount = samplesA + samplesB;
                else
                    f.SampleCount = Int(o, "sampleCountA") ?? Int(o, "sampleCountB");
                if (Bool(o, "toleranceEnabled") == true && f.Value is { } distance)
                {
                    f.Nominal = 0;
                    f.Tolerance = Num(o, "toleranceLimit") ?? node.GetDouble("maxCenterDistance", 0);
                    f.Deviation = distance;
                }
                break;

            case "measure.circlespacing":
                f.Found = Bool(o, "gapValid") ?? true;
                f.Value = Num(o, "gap");
                f.Unit = "px";
                f.Uncertainty = Num(o, "gapUncertaintyPx");
                var maxGap = node.GetDouble("maxGap", 0);
                if (maxGap > 0 && f.Value is { } gap)
                {
                    f.Nominal = 0;
                    f.Tolerance = maxGap;
                    f.Deviation = gap;
                }
                break;

            case "measure.colordifference":
                f.Value = Num(o, "deltaE");
                f.Unit = "deltaE";
                f.SampleCount = Int(o, "histogramSampleCount");
                if (Bool(o, "thresholdEnabled") == true && f.Value is { } deltaE)
                {
                    f.Nominal = 0;
                    f.Tolerance = node.GetDouble("deltaEThreshold", 0);
                    f.Deviation = deltaE;
                }
                break;

            case "measure.curvature":
                f.Value = Num(o, "minRadius");
                f.Unit = "px";
                f.SampleCount = Int(o, "sampleCount");
                break;

            case "measure.contourdeviation":
                f.Value = Num(o, "deviation");
                f.Unit = "px";
                f.SampleCount = Int(o, "sampleCount");
                if (node.GetDouble("maxDeviation", 0) > 0 && f.Value is { } contourDeviation)
                {
                    f.Nominal = 0;
                    f.Tolerance = node.GetDouble("maxDeviation", 0);
                    f.Deviation = contourDeviation;
                }
                break;

            case "measure.contourdistance":
                f.Value = Num(o, "distance");
                f.Unit = "px";
                f.SampleCount = Int(o, "sampleCount");
                var distanceLimit = node.GetDouble("limit", 0);
                if (distanceLimit > 0 && f.Value is { } distanceValue)
                {
                    f.Nominal = 0;
                    f.Tolerance = distanceLimit;
                    f.Deviation = distanceValue;
                }
                break;

            case "measure.contourthickness":
                f.Value = Num(o, "meanThickness");
                f.Unit = Str(o, "unit") ?? "px";
                f.Uncertainty = Num(o, "thicknessUncertainty");
                f.Repeatability = Num(o, "stdThickness");
                f.SampleCount = Int(o, "sampleCount");
                f.OutlierCount = Int(o, "outlierCount");
                break;

            case "measure.fitellipse":
                f.Value = Num(o, "semiMajor");
                f.Unit = "px";
                f.Uncertainty = Num(o, "majorAxisStdDev");
                f.Confidence = Num(o, "confidence");
                f.SampleCount = Int(o, "supportPointCount") ?? Int(o, "count");
                f.InlierCount = Int(o, "inlierCount");
                f.OutlierCount = Int(o, "outlierCount");
                break;

            case "measure.fitcircle":
                f.Value = Num(o, "radius");
                f.Unit = "px";
                f.Uncertainty = Num(o, "radiusStdDev");
                f.Confidence = Num(o, "radiusConfidence");
                f.SampleCount = Int(o, "pointCount");
                f.InlierCount = Int(o, "inlierCount");
                f.OutlierCount = Int(o, "outlierCount");
                break;

            case "measure.fitline":
                f.Value = Num(o, "length");
                f.Unit = "px";
                f.Uncertainty = Num(o, "positionStdDev");
                f.Confidence = Num(o, "confidence");
                f.SampleCount = Int(o, "pointCount");
                f.InlierCount = Int(o, "inlierCount");
                f.OutlierCount = Int(o, "outlierCount");
                break;

            case "measure.fitcirclefixedradius":
                f.Value = Num(o, "radius");
                f.Unit = "px";
                f.Uncertainty = Num(o, "radiusUncertainty") ?? Num(o, "centerUncertaintyPx");
                f.SampleCount = Int(o, "pointCount");
                break;

            case "measure.fitrectangle":
                if (TryGet(o, "rectangle", out var rectangleValue) && rectangleValue.Value is VisionRectangle2D fittedRectangle)
                    f.Value = fittedRectangle.Width;
                f.Unit = "px";
                f.SampleCount = Int(o, "evaluatedPointCount");
                if (Bool(o, "found") is { } rectangleFound && Bool(o, "usableForDimension") is { } usable)
                    f.Passed = rectangleFound && usable;
                break;

            case "measure.fuzzyedge":
                f.Value = Num(o, "x");
                f.Unit = "px";
                var expectedX = node.GetDouble("expectedX", -1);
                if (expectedX >= 0)
                {
                    f.Nominal = expectedX;
                    f.Tolerance = node.GetDouble("tolerance", 0);
                    if (f.Value is { } edgeX) f.Deviation = edgeX - expectedX;
                }
                break;

            case "measure.fuzzycaliper":
                f.Value = Num(o, "width");
                f.Unit = "px";
                var expectedWidth = node.GetDouble("expectedWidth", 0);
                if (expectedWidth > 0)
                {
                    f.Nominal = expectedWidth;
                    f.Tolerance = node.GetDouble("tolerance", 0);
                    if (f.Value is { } caliperWidth) f.Deviation = caliperWidth - expectedWidth;
                }
                break;

            case "measure.gear":
                f.Value = Num(o, "pitchDiameter");
                f.Unit = Str(o, "unit") ?? "px";
                break;

            case "measure.grayhistogram":
                f.Value = Num(o, "mean");
                f.Unit = "gray-level";
                f.SampleCount = Int(o, "pixelCount");
                break;

            case "measure.grayprojection":
                f.Unit = "gray-level";
                if (TryGet(o, "profile", out var profileValue) && profileValue.Value is IReadOnlyList<double> profile)
                    f.SampleCount = profile.Count;
                break;

            case "measure.linespacing":
                f.Value = Num(o, "distance");
                f.Unit = "px";
                f.Repeatability = Num(o, "stdDev");
                f.SampleCount = Int(o, "sampleCount") ?? Int(o, "validSampleCount");
                var lineNominal = node.GetDouble("nominalDistance", 0);
                if (lineNominal > 0)
                {
                    f.Nominal = lineNominal;
                    f.Tolerance = node.GetDouble("tolerance", 0);
                    f.Deviation = Num(o, "deviation");
                }
                break;

            case "measure.metrology":
                f.Unit = "px";
                break;

            case "measure.metrologymodel":
                f.Unit = "1";
                break;

            case "measure.metrologyresult":
                f.Unit = "px";
                f.Value = Num(o, "radius");
                if (Str(o, "qualityStatus") is { } qualityStatus)
                {
                    var normalizedStatus = qualityStatus.Trim().ToLowerInvariant();
                    f.Passed = Bool(o, "found") == true
                        && normalizedStatus is not ("unknown" or "residual-exceeded" or "fail" or "failed" or "add-failure" or "add-failed" or "addfailed");
                }
                break;

            case "measure.mzcircle":
                f.Unit = "px";
                var gateMetric = Str(o, "gateMetric") ?? "none";
                if (gateMetric == "zoneWidth")
                {
                    f.Value = Num(o, "zoneWidth");
                    f.Nominal = 0;
                    f.Tolerance = node.GetDouble("maxZoneWidth", 0);
                    f.Deviation = Num(o, "zoneWidth");
                }
                else
                {
                    f.Value = Num(o, "radius");
                    if (gateMetric == "radius")
                    {
                        var nominalRadius = node.GetDouble("nominalRadius", 0);
                        f.Nominal = nominalRadius;
                        f.Tolerance = node.GetDouble("radiusTolerance", 0);
                        if (f.Value is { } fittedRadius) f.Deviation = fittedRadius - nominalRadius;
                    }
                }
                f.SampleCount = Int(o, "sampleCount");
                break;

            case "measure.parallelism":
                f.Value = Num(o, "angleError");
                f.Unit = "deg";
                f.Found = true;
                if (Bool(o, "toleranceEnabled") == true && f.Value is { } angleError)
                {
                    f.Nominal = 0;
                    f.Tolerance = node.GetDouble("maxAngleErrorDeg", 0);
                    // 原有 deviation 端口表示像素端漂移（orientationDeviation），保留其语义；
                    // 角度偏差由 value/nominal/tolerance 表达。
                }
                break;

            case "measure.blobs":
                f.Value = Num(o, "area");
                f.Unit = "px^2";
                break;

            case "measure.pointlinedistance":
                f.Value = Num(o, "distance");
                f.Unit = Str(o, "resultUnit") ?? Str(o, "sourceUnit") ?? Str(s, "unit") ?? node.GetString("sourceUnit", "px");
                if (node.GetDouble("maxDistance", 0) > 0 && f.Value is { } pointDistance)
                {
                    f.Nominal = 0;
                    f.Tolerance = node.GetDouble("maxDistance", 0);
                    f.Deviation = pointDistance;
                }
                break;

            case "measure.profilefilter":
                f.Value = Num(o, "residualRms");
                f.Unit = Str(o, "unit") ?? "px";
                f.SampleCount = Int(o, "sampleCount");
                break;

            case "measure.roughness":
                f.Value = Num(o, "ra");
                f.Unit = Str(o, "unit") ?? "px";
                f.SampleCount = Int(o, "sampleCount");
                var maxRa = node.GetDouble("maxRa", 0);
                if (maxRa > 0 && f.Value is { } roughness)
                {
                    f.Nominal = 0;
                    f.Tolerance = maxRa;
                    f.Deviation = roughness;
                }
                break;

            case "measure.rotatedrect":
                if (TryGet(o, "rectangle", out var rotatedValue) && rotatedValue.Value is VisionRectangle2D rotatedRectangle)
                    f.Value = rotatedRectangle.Width;
                f.Unit = Str(o, "unit") ?? "px";
                f.Found = true;
                break;

            case "measure.roundness":
                f.Value = Num(o, "deviation");
                f.Unit = Str(o, "unit") ?? "px";
                f.SampleCount = Int(o, "sampleCount");
                if (Bool(o, "toleranceEnabled") == true && f.Value is { } roundnessDeviation)
                {
                    f.Nominal = 0;
                    f.Tolerance = node.GetDouble("maxDeviation", 0);
                    f.Deviation = roundnessDeviation;
                }
                break;

            case "measure.straightness":
                f.Value = Num(o, "deviation");
                f.Unit = "px";
                f.SampleCount = Int(o, "sampleCount");
                if (node.GetDouble("maxDeviation", 0) > 0 && f.Value is { } straightnessDeviation)
                {
                    f.Nominal = 0;
                    f.Tolerance = node.GetDouble("maxDeviation", 0);
                    f.Deviation = straightnessDeviation;
                }
                break;

            case "measure.textureentropy":
                f.Value = Num(o, "entropy");
                f.Unit = "bit";
                f.SampleCount = Int(o, "count");
                f.Found = true;
                break;

            case "measure.thread":
                f.Value = Num(o, "pitchDiameter");
                f.Unit = "px";
                f.Uncertainty = Num(o, "pitchDiameterErrorBoundPx");
                f.Confidence = Num(o, "polarityConfidence");
                f.SampleCount = Int(o, "sampleCount");
                break;

            case "measure.wallthickness":
                f.Unit = Str(o, "unit") ?? "px";
                f.Value = Num(o, "meanThickness");
                f.Uncertainty = Num(o, "thicknessUncertainty");
                f.Repeatability = Num(o, "stdThickness");
                f.SampleCount = Int(o, "sampleCount");
                f.OutlierCount = Int(o, "outlierCount");
                var wallNominal = node.GetDouble("nominalThickness", 0);
                if (wallNominal > 0 && f.Value is { } meanThickness)
                {
                    f.Nominal = wallNominal;
                    f.Tolerance = node.GetDouble("tolerance", 0);
                    f.Deviation = meanThickness - wallNominal;
                }
                break;

            case "tolerance.datum":
                f.Value = Num(o, "length");
                f.Unit = Str(o, "unit") ?? "px";
                f.Uncertainty = Num(o, "originUncertainty");
                f.SampleCount = Int(o, "qualitySampleCount");
                break;

            case "tolerance.drf":
                f.Value = Num(o, "orthogonalityErrorDeg");
                f.Unit = "deg";
                var drfLimit = node.GetDouble("maxOrthogonalityErrorDeg", 0);
                if (drfLimit > 0 && f.Value is { } orthogonality)
                {
                    f.Nominal = 0;
                    f.Tolerance = drfLimit;
                    f.Deviation = orthogonality;
                }
                if (Bool(o, "found") is { } drfFound && Bool(o, "datumValid") is { } datumValid)
                    f.Passed = drfFound && datumValid;
                break;

            case "tolerance.profile":
                f.Value = Num(o, "profile");
                f.Unit = Str(o, "unit") ?? "px";
                f.SampleCount = Int(o, "sampleCount");
                var profileTolerance = node.GetDouble("tolerance", 0);
                if (profileTolerance > 0)
                {
                    f.Tolerance = profileTolerance;
                    f.Deviation = f.Value;
                }
                break;

            case "tolerance.runout":
                f.Value = Num(o, "runout");
                f.Unit = Str(o, "unit") ?? "px";
                f.SampleCount = Int(o, "sampleCount");
                var runoutTolerance = node.GetDouble("tolerance", 0);
                if (runoutTolerance > 0 && f.Value is { } runout)
                {
                    f.Nominal = 0;
                    f.Tolerance = runoutTolerance;
                    f.Deviation = runout;
                }
                break;

            case "tolerance.stackup":
                f.Unit = Str(o, "unit") ?? "px";
                f.Value = Num(o, "nominal");
                f.Nominal = Num(o, "nominal");
                f.Tolerance = node.GetDouble("tolerance", 0);
                f.Deviation = Num(o, "evaluatedDeviation");
                if (Int(o, "monteCarloSampleCount") is { } monteCarloSamples && monteCarloSamples > 0)
                    f.SampleCount = monteCarloSamples;
                break;

            case "tolerance.position":
                f.Value = Num(o, "positionDeviation");
                f.Unit = Str(o, "unit") ?? "px";
                if (Bool(o, "gateEnabled") == true && f.Value is { } positionDeviation)
                {
                    f.Nominal = 0;
                    f.Tolerance = Num(o, "effectiveTolerance") ?? node.GetDouble("diameterTolerance", 0);
                    f.Deviation = positionDeviation;
                }
                break;

            case "jlvision.measure1d":
                f.Unit = "px";
                f.SampleCount = Int(o, "validCount");
                f.OutlierCount = Int(o, "invalidCount");
                if (Bool(o, "found") is { } measureFound && Bool(o, "measurementValid") is { } measurementValid)
                    f.Passed = measureFound && measurementValid;
                break;
        }

        // ---- 通用回退：只做不会误读语义的安全推断 ----
        var found = f.Found ?? Bool(o, Found) ?? true;
        var unit = f.Unit ?? Str(o, Unit) ?? Str(s, Unit) ?? node.GetString("unit", string.Empty);
        if (string.IsNullOrWhiteSpace(unit)) unit = DefaultUnit(key);
        f.SampleCount ??= Int(o, SampleCount);
        f.InlierCount ??= Int(o, InlierCount);
        f.OutlierCount ??= Int(o, OutlierCount);
        f.Confidence ??= Num(o, Confidence);
        f.Value ??= Num(o, Value);
        EnrichQualityEvidence(key, o, f);

        var passed = f.Passed ?? ResolvePassed(o, found);
        if (!found) passed = false;
        // 3.2：质量证据不足时即使尺寸在公差内也不得放行。质量判定先于 passed 定稿，
        // 任何非 Pass 质量等级都把 passed 拉回 false（Fail 表示超差，Uncertain/Invalid/Skipped 表示不可放行）。
        AssessQuality(key, o, s, f, found, passed);
        if (f.QualityGrade is not null and not nameof(VisionStudio.Abstractions.AlgorithmOutcome.Pass)) passed = false;

        if (f.Nominal is { } nominal && !double.IsFinite(nominal)) f.Nominal = null;
        if (f.Tolerance is { } tolerance && (!double.IsFinite(tolerance) || tolerance < 0)) f.Tolerance = null;
        if (f.Deviation is { } deviation && !double.IsFinite(deviation)) f.Deviation = null;
        if (f.Uncertainty is { } uncertainty && !double.IsFinite(uncertainty)) f.Uncertainty = null;
        if (f.Repeatability is { } repeatability && !double.IsFinite(repeatability)) f.Repeatability = null;
        if (f.Confidence is { } confidenceValue && !double.IsFinite(confidenceValue)) f.Confidence = null;
        if (f.Value is { } valueNumber && !double.IsFinite(valueNumber)) f.Value = null;
        if (f.SampleCount is < 0) f.SampleCount = null;
        if (f.InlierCount is < 0) f.InlierCount = null;
        if (f.OutlierCount is < 0) f.OutlierCount = null;

        var backend = Str(s, AlgorithmBackend) ?? Str(o, AlgorithmBackend)
            ?? VisionAlgorithmRuntime.BackendFor(type)
            ?? NodeContractCatalog.ResolveBackend(type);
        if (string.IsNullOrWhiteSpace(backend)) backend = "managed";

        var diagnosticsJson = BuildDiagnosticsJson(type, o, s, f, found, passed, unit, backend);

        return new MeasurementResultFields(found, passed, f.Value, unit, f.Nominal, f.Tolerance, f.Deviation,
            f.Uncertainty, f.Repeatability, f.Confidence, f.SampleCount, f.InlierCount, f.OutlierCount, backend,
            diagnosticsJson, f.QualityGrade ?? nameof(VisionStudio.Abstractions.AlgorithmOutcome.Uncertain),
            f.ReasonCode ?? "none", f.ResidualRms, f.CoverageRatio, f.QualityScore, f.CalibrationStatus ?? "NotRequired");
    }

    /// <summary>
    /// 3.2 质量证据映射：只搬运节点已经算出的残差/覆盖率/边缘评分，不重新解释算法结果。
    /// 没有证据的节点保持 null，由统一契约省略端口而不是伪造 0。
    /// </summary>
    private static void EnrichQualityEvidence(string key, IReadOnlyDictionary<string, VisionValue> o, Fields f)
    {
        static double? Ratio(double? value, double denominator)
            => value is { } v && denominator > 0 ? Math.Clamp(v / denominator, 0, 1) : null;

        switch (key)
        {
            case "measure.fitcircle":
            case "measure.fitcirclefixedradius":
                f.ResidualRms ??= Num(o, "rmsError");
                f.CoverageRatio ??= Ratio(Num(o, "angleCoverageDeg") ?? Num(o, "arcCoverageDeg"), 360);
                f.QualityScore ??= Num(o, "inlierRatio");
                break;
            case "measure.fitline":
            case "measure.bestfitalign":
                f.ResidualRms ??= Num(o, "rmsError");
                f.QualityScore ??= Num(o, "inlierRatio");
                break;
            case "measure.fitellipse":
                f.ResidualRms ??= Num(o, "rmsError");
                f.CoverageRatio ??= Ratio(Num(o, "coverageDeg"), 360);
                f.QualityScore ??= Num(o, "inlierRatio") ?? Num(o, "confidence");
                break;
            case "measure.arcfit":
                f.ResidualRms ??= Num(o, "rmsError") ?? Num(o, "deviation");
                f.CoverageRatio ??= Ratio(Num(o, "angleCoverageDeg"), 360);
                break;
            case "measure.caliperarray":
                f.CoverageRatio ??= Num(o, "continuousRatio") ?? Num(o, "coverageRatio");
                f.QualityScore ??= Num(o, "validRatio");
                break;
            case "measure.caliperwidth":
                f.QualityScore ??= Num(o, "measurementQuality");
                if (f.QualityScore is null && Num(o, "edge1Quality") is { } edge1 && Num(o, "edge2Quality") is { } edge2)
                    f.QualityScore = Math.Min(edge1, edge2);
                break;
            case "measure.caliper":
            case "measure.calipercircle":
            case "measure.caliperline":
                f.QualityScore ??= Num(o, "edgeQuality") ?? Num(o, "qualityScore");
                break;
            case "measure.profilefilter":
                f.ResidualRms ??= Num(o, "residualRms");
                break;
            case "measure.roundness":
            case "measure.straightness":
            case "measure.contourdeviation":
                f.ResidualRms ??= Num(o, "rmsError") ?? Num(o, "deviation");
                break;
            case "measure.wallthickness":
            case "measure.contourthickness":
                f.ResidualRms ??= Num(o, "rmsError");
                break;
            case "measure.metrologyresult":
                f.ReasonCode ??= NormalizeReasonCode(Str(o, "qualityStatus"));
                break;
        }
    }

    /// <summary>
    /// 3.2 统一质量判定。质量与判定解耦：
    /// <list type="bullet">
    /// <item><description>标定失效/未绑定、基准无效 → Invalid（不可放行，需报警/复检）。</description></item>
    /// <item><description>拟合残差、覆盖率、内点率等质量门失败 → Uncertain（复检，而不是判产品超差）。</description></item>
    /// <item><description>尺寸/公差超差 → Fail。</description></item>
    /// <item><description>未找到目标 → Skipped（必检项禁止放行）。</description></item>
    /// </list>
    /// 节点已有的 reason/reasonCode/verdict 优先，避免统一契约把节点更具体的语义覆盖成泛化结果。
    /// </summary>
    private static void AssessQuality(
        string key,
        IReadOnlyDictionary<string, VisionValue> o,
        IReadOnlyDictionary<string, object?> s,
        Fields f,
        bool found,
        bool passed)
    {
        var calibration = ResolveCalibrationStatus(o);
        f.CalibrationStatus = calibration;

        var reasonCode = NormalizeReasonCode(Str(o, ReasonCode))
            ?? NormalizeReasonCode(Str(o, "reason"))
            ?? NormalizeReasonCode(Str(s, "reasonCode"))
            ?? NormalizeReasonCode(Str(s, "reason"))
            ?? FirstQualityViolation(o)
            ?? "ok";
        f.ReasonCode ??= reasonCode;

        string grade;
        if (calibration is "Invalid" or "Unbound" or "Expired")
        {
            grade = nameof(VisionStudio.Abstractions.AlgorithmOutcome.Invalid);
            f.ReasonCode = calibration == "Unbound" ? "calibrationUnbound" : "calibrationInvalid";
        }
        else if (Bool(o, "datumValid") == false)
        {
            grade = nameof(VisionStudio.Abstractions.AlgorithmOutcome.Invalid);
            f.ReasonCode = "datumInvalid";
        }
        else if (!found)
        {
            grade = IsQualityReason(f.ReasonCode)
                ? nameof(VisionStudio.Abstractions.AlgorithmOutcome.Uncertain)
                : nameof(VisionStudio.Abstractions.AlgorithmOutcome.Skipped);
            if (f.ReasonCode == "ok") f.ReasonCode = "measurementNotFound";
        }
        else if (!passed)
        {
            if (f.Tolerance is not null)
            {
                grade = nameof(VisionStudio.Abstractions.AlgorithmOutcome.Fail);
                f.ReasonCode = f.ReasonCode == "ok" ? "toleranceExceeded" : f.ReasonCode;
            }
            else
            {
                grade = nameof(VisionStudio.Abstractions.AlgorithmOutcome.Uncertain);
                if (f.ReasonCode == "ok") f.ReasonCode = "qualityGateFailed";
            }
        }
        else if (Bool(o, "qualityPassed") == false || IsQualityReason(f.ReasonCode))
        {
            // 质量门失败但节点仍报告可用（例如只做质量评分、不阻断 found）：统一契约降为复检，绝不放行。
            grade = nameof(VisionStudio.Abstractions.AlgorithmOutcome.Uncertain);
        }
        else
        {
            grade = nameof(VisionStudio.Abstractions.AlgorithmOutcome.Pass);
        }

        // 节点若已用 AlgorithmResultContract 输出 verdict，则只在比统一判定更保守时采用它（绝不把 Uncertain 抬成 Pass）。
        if (Str(o, "verdict") is { } verdict && TryParseGrade(verdict) is { } explicitGrade
            && Severity(explicitGrade) > Severity(grade))
        {
            grade = explicitGrade;
            if (explicitGrade != nameof(VisionStudio.Abstractions.AlgorithmOutcome.Pass) && f.ReasonCode == "ok")
                f.ReasonCode = NormalizeReasonCode(Str(o, ReasonCode)) ?? "nodeVerdict";
        }

        f.QualityGrade = grade;
    }

    private static string ResolveCalibrationStatus(IReadOnlyDictionary<string, VisionValue> o)
    {
        if (Str(o, "calibrationStatus") is { } raw)
        {
            return raw.Trim().ToLowerInvariant() switch
            {
                "bound" or "valid" or "ok" => "Valid",
                "unbound" or "notbound" or "not-bound" => "Unbound",
                "invalid" or "expired" or "failed" => "Invalid",
                "notrequired" or "not-required" or "none" => "NotRequired",
                _ => "Unknown"
            };
        }
        if (Bool(o, "calibrationValid") is { } valid) return valid ? "Valid" : "Invalid";
        return "NotRequired";
    }

    private static string? FirstQualityViolation(IReadOnlyDictionary<string, VisionValue> o)
    {
        var raw = Str(o, "qualityViolationsJson");
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            using var json = JsonDocument.Parse(raw);
            if (json.RootElement.ValueKind != JsonValueKind.Array || json.RootElement.GetArrayLength() == 0) return null;
            return NormalizeReasonCode(json.RootElement[0].GetString());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>把节点的 kebab-case reason 转成稳定 camelCase reasonCode；已是 camelCase 的原样保留（首字母小写）。</summary>
    private static string? NormalizeReasonCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim();
        if (text.Length > 80 || text.Any(char.IsWhiteSpace)) return null;
        if (!text.Contains('-') && !text.Contains('_') && !text.Contains('.'))
            return char.ToLowerInvariant(text[0]) + text[1..];
        var parts = text.Split(['-', '_', '.'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        var builder = new System.Text.StringBuilder(parts[0].ToLowerInvariant());
        for (var i = 1; i < parts.Length; i++)
            builder.Append(char.ToUpperInvariant(parts[i][0])).Append(parts[i][1..].ToLowerInvariant());
        return builder.ToString();
    }

    /// <summary>质量类原因：值得复检（Uncertain），而不是产品超差（Fail）或未执行（Skipped）。</summary>
    private static bool IsQualityReason(string? reasonCode) => reasonCode is
        "insufficientInliers" or "insufficientInlierRatio" or "rmsExceeded" or "residualExceeded"
        or "maxErrorExceeded" or "angleCoverageInsufficient" or "inlierAngleCoverageInsufficient"
        or "pointSpanTooSmall" or "angularGapExceeded" or "centerShiftExceeded"
        or "conditionNumberExceeded" or "qualityGateFailed" or "lowEdgeQuality" or "insufficientResolution";

    private static string? TryParseGrade(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "pass" => nameof(VisionStudio.Abstractions.AlgorithmOutcome.Pass),
        "fail" => nameof(VisionStudio.Abstractions.AlgorithmOutcome.Fail),
        "uncertain" => nameof(VisionStudio.Abstractions.AlgorithmOutcome.Uncertain),
        "invalid" => nameof(VisionStudio.Abstractions.AlgorithmOutcome.Invalid),
        "error" => nameof(VisionStudio.Abstractions.AlgorithmOutcome.Error),
        "skipped" => nameof(VisionStudio.Abstractions.AlgorithmOutcome.Skipped),
        _ => null
    };

    private static int Severity(string grade) => grade switch
    {
        nameof(VisionStudio.Abstractions.AlgorithmOutcome.Error) => 4,
        nameof(VisionStudio.Abstractions.AlgorithmOutcome.Invalid) => 3,
        nameof(VisionStudio.Abstractions.AlgorithmOutcome.Fail) => 2,
        nameof(VisionStudio.Abstractions.AlgorithmOutcome.Skipped) => 1,
        nameof(VisionStudio.Abstractions.AlgorithmOutcome.Uncertain) => 1,
        _ => 0
    };

    private static string BuildDiagnosticsJson(
        string nodeType,
        IReadOnlyDictionary<string, VisionValue> outputs,
        IReadOnlyDictionary<string, object?> summary,
        Fields fields,
        bool found,
        bool passed,
        string unit,
        string backend)
    {
        var raw = Str(outputs, DiagnosticsJson) ?? Str(outputs, "diagnostics") ?? Str(summary, "diagnostics");
        JsonObject root;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                root = JsonNode.Parse(raw) as JsonObject ?? new JsonObject { ["rawDiagnostics"] = raw };
            }
            catch (JsonException)
            {
                root = new JsonObject { ["rawDiagnostics"] = raw };
            }
        }
        else
        {
            root = new JsonObject();
        }

        if (!root.ContainsKey("node")) root["node"] = nodeType;
        // 不覆盖别的统一契约（如 Defect 的 defect-contract-v1）写入的 schema；测量模型用独立键自报版本。
        root["measurementResultSchema"] = "measurement-result-v1";
        root["measurementSemantics"] = new JsonObject
        {
            ["found"] = "true when the node produced a valid measurement result",
            ["passed"] = "found && tolerance/quality gate result; equals found when no gate is configured or the gate was not evaluated",
            ["optionalFields"] = "value/nominal/tolerance/deviation/uncertainty/repeatability/confidence/sampleCount/inlierCount/outlierCount are omitted from typed outputs when the node has no evidence; summary carries null for consistency"
        };

        root[Found] = found;
        root[Passed] = passed;
        root[Unit] = unit;
        root[AlgorithmBackend] = backend;
        SetDouble(Value, fields.Value);
        SetDouble(Nominal, fields.Nominal);
        SetDouble(Tolerance, fields.Tolerance);
        SetDouble(Deviation, fields.Deviation);
        SetDouble(Uncertainty, fields.Uncertainty);
        SetDouble(Repeatability, fields.Repeatability);
        SetDouble(Confidence, fields.Confidence);
        SetLong(SampleCount, fields.SampleCount);
        SetLong(InlierCount, fields.InlierCount);
        SetLong(OutlierCount, fields.OutlierCount);
        root[QualityGrade] = fields.QualityGrade;
        root[ReasonCode] = fields.ReasonCode;
        SetDouble(ResidualRms, fields.ResidualRms);
        SetDouble(CoverageRatio, fields.CoverageRatio);
        SetDouble(QualityScore, fields.QualityScore);
        root[CalibrationStatus] = fields.CalibrationStatus;
        return root.ToJsonString();

        void SetDouble(string name, double? value)
        {
            if (value is { } number && double.IsFinite(number)) root[name] = number;
        }

        void SetLong(string name, long? value)
        {
            if (value is { } number) root[name] = number;
        }
    }

    private static string DefaultUnit(string nodeType) => nodeType switch
    {
        "measure.regionintensity" or "measure.grayhistogram" or "measure.grayprojection" => "gray-level",
        "measure.colordifference" => "deltaE",
        "measure.textureentropy" => "bit",
        "measure.blobs" => "px^2",
        "measure.parallelism" or "tolerance.drf" => "deg",
        "measure.metrologymodel" => "1",
        _ => "px"
    };

    private static double? EnvelopeTolerance(double lower, double upper)
    {
        if (!double.IsFinite(lower) || lower <= 0) return upper > 0 && double.IsFinite(upper) ? upper : null;
        if (!double.IsFinite(upper) || upper <= 0) return lower;
        return Math.Max(lower, upper);
    }

    private static bool ResolvePassed(IReadOnlyDictionary<string, VisionValue> outputs, bool found)
    {
        if (Bool(outputs, Passed) is { } explicitPassed) return explicitPassed;
        if (Bool(outputs, "withinTolerance") is { } within)
        {
            if (Bool(outputs, "toleranceEnabled") is { } toleranceEnabled) return found && (!toleranceEnabled || within);
            if (Bool(outputs, "gateEnabled") is { } gateEnabled) return found && (!gateEnabled || within);
            if (Str(outputs, "evaluationState") is { } state)
            {
                var normalized = state.Trim().ToLowerInvariant();
                if (normalized is "not-evaluated" or "not-measured" or "measurement-only") return found;
                return found && within;
            }
            if (Str(outputs, "reason") is { } reason && IsNotEvaluatedReason(reason)) return found;
            return found && within;
        }
        if (Bool(outputs, "qualityPassed") is { } qualityPassed) return found && qualityPassed;
        if (Bool(outputs, "datumValid") is { } datumValid) return found && datumValid;
        return found;
    }

    private static bool IsNotEvaluatedReason(string reason) => reason.Trim().ToLowerInvariant() is
        "tolerance-disabled" or "not-evaluated" or "measurement-only" or "not-measured";

    private sealed record MeasurementResultFields(
        bool Found,
        bool Passed,
        double? Value,
        string Unit,
        double? Nominal,
        double? Tolerance,
        double? Deviation,
        double? Uncertainty,
        double? Repeatability,
        double? Confidence,
        long? SampleCount,
        long? InlierCount,
        long? OutlierCount,
        string AlgorithmBackend,
        string DiagnosticsJson,
        string QualityGrade,
        string ReasonCode,
        double? ResidualRms,
        double? CoverageRatio,
        double? QualityScore,
        string CalibrationStatus);

    // ---- 输出/摘要读取辅助 ----

    private static bool HasKey(IReadOnlyDictionary<string, VisionValue> outputs, string name)
    {
        if (outputs.ContainsKey(name)) return true;
        foreach (var key in outputs.Keys)
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool TryGet(IReadOnlyDictionary<string, VisionValue> outputs, string name, out VisionValue value)
    {
        if (outputs.TryGetValue(name, out value!)) return true;
        foreach (var pair in outputs)
        {
            if (!string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)) continue;
            value = pair.Value;
            return true;
        }
        value = null!;
        return false;
    }

    private static bool? Bool(IReadOnlyDictionary<string, VisionValue> outputs, string name)
        => TryGet(outputs, name, out var value) && value.Value is bool flag ? flag : null;

    private static double? Num(IReadOnlyDictionary<string, VisionValue> outputs, string name)
    {
        if (!TryGet(outputs, name, out var value)) return null;
        return value.Value switch
        {
            double number => double.IsFinite(number) ? number : null,
            float number => float.IsFinite(number) ? number : null,
            int number => number,
            long number => number,
            short number => number,
            byte number => number,
            decimal number => (double)number,
            _ => null
        };
    }

    private static long? Int(IReadOnlyDictionary<string, VisionValue> outputs, string name)
    {
        if (!TryGet(outputs, name, out var value)) return null;
        return value.Value switch
        {
            long number => number,
            int number => number,
            short number => number,
            byte number => number,
            double number when double.IsFinite(number) && Math.Abs(number - Math.Round(number)) < 1e-9 => (long)Math.Round(number),
            _ => null
        };
    }

    private static string? Str(IReadOnlyDictionary<string, VisionValue> outputs, string name)
        => TryGet(outputs, name, out var value) && value.Value is string text && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static string? Str(IReadOnlyDictionary<string, object?> summary, string name)
    {
        if (summary.TryGetValue(name, out var exact) && exact is string exactText && !string.IsNullOrWhiteSpace(exactText))
            return exactText;
        foreach (var pair in summary)
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase) && pair.Value is string text && !string.IsNullOrWhiteSpace(text))
                return text;
        return null;
    }

    private static double? SummaryNum(IReadOnlyDictionary<string, object?> summary, string name)
    {
        if (!summary.TryGetValue(name, out var value)) return null;
        return value switch
        {
            double number when double.IsFinite(number) => number,
            float number when float.IsFinite(number) => number,
            int number => number,
            long number => number,
            _ => null
        };
    }
}
