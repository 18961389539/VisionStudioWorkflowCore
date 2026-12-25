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
/// <para>
/// 第 9 项统一测量可信度体系（<c>measurement-trust-v1</c>）：每次测量另外输出
/// <c>decision</c>（OK/NG/Review/Error）、<c>isReliable</c>、<c>conditionsMet</c>、<c>requiresManualReview</c>、
/// <c>failureReason</c>、<c>fitResidual</c>、<c>inlierRatio</c>、<c>edgeStrength</c>、<c>coverage</c>、
/// <c>calibrationId</c>/<c>calibrationVersion</c> 与 <c>uncertaintyKind</c>（Validated/AlgorithmEstimate/NotAvailable）。
/// <c>qualityScore</c>/<c>fitResidual</c>/<c>inlierRatio</c>/<c>edgeStrength</c>/<c>coverage</c> 只是算法质量证据，
/// 不是经过验证的设备测量精度；节点提供的 <c>uncertainty</c> 默认视为 AlgorithmEstimate，只有显式
/// <c>uncertaintyValidated=true</c> 才标记为 Validated。
/// </para>
/// </summary>
public static partial class MeasurementResultContract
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
    /// <summary>拟合残差 RMS（与节点单位一致）。仅代表算法拟合质量，不是设备测量精度。</summary>
    public const string ResidualRms = "residualRms";
    /// <summary>有效覆盖比例 0..1（圆弧覆盖率、卡尺连续覆盖等）。</summary>
    public const string CoverageRatio = "coverageRatio";
    /// <summary>综合算法质量评分 0..1（来自边缘评分/内点率等现有证据，不新造质量）；不是经过验证的计量准确度。</summary>
    public const string QualityScore = "qualityScore";
    /// <summary>标定状态：Valid / Unbound / Invalid / NotRequired / Unknown（PascalCase）。</summary>
    public const string CalibrationStatus = "calibrationStatus";

    // ---- 统一测量可信度体系（2026-12：第 9 项；measurement-trust-v1）----
    /// <summary>测量可信度判定：OK（可信且满足公差）/ NG（可信但超出公差）/ Review（可信度不足，需复核）/ Error（算法或设备异常）。</summary>
    public const string Decision = "decision";
    public const string DecisionOk = "OK";
    public const string DecisionNg = "NG";
    public const string DecisionReview = "Review";
    public const string DecisionError = "Error";
    /// <summary>本次测量结果是否可信（decision 为 OK/NG 时为 true；Review/Error 为 false）。</summary>
    public const string IsReliable = "isReliable";
    /// <summary>当前测量条件是否满足要求（采集/算法成功、标定有效或无需标定、基准有效、质量门通过）。</summary>
    public const string ConditionsMet = "conditionsMet";
    /// <summary>是否需要人工复核（Review 或 Error 时为 true）。</summary>
    public const string RequiresManualReview = "requiresManualReview";
    /// <summary>失败/不可信原因代码（可信且满足公差时为 "none"；NG 时为超差原因码；Review/Error 时为质量/设备原因码）。</summary>
    public const string FailureReason = "failureReason";
    /// <summary>拟合残差（与 residualRms 同值；统一命名，仅代表算法拟合残差，绝不等于设备测量精度）。</summary>
    public const string FitResidual = "fitResidual";
    /// <summary>有效点比例 0..1（节点显式输出或由 inlierCount/(inlierCount+outlierCount) 推导）。</summary>
    public const string InlierRatio = "inlierRatio";
    /// <summary>边缘强度/边缘质量证据（0..1，来自 edgeQuality / edge1Quality·edge2Quality 最小值 / fuzzy score）；无证据时省略。</summary>
    public const string EdgeStrength = "edgeStrength";
    /// <summary>几何覆盖率 0..1（与 coverageRatio 同值；统一命名）。</summary>
    public const string Coverage = "coverage";
    /// <summary>标定编号（来自节点输出/摘要/参数；无标定证据时省略端口，摘要为 null）。</summary>
    public const string CalibrationId = "calibrationId";
    /// <summary>标定版本（来自节点输出/摘要/参数；无标定证据时省略端口，摘要为 null）。</summary>
    public const string CalibrationVersion = "calibrationVersion";
    /// <summary>
    /// 测量不确定度类型：Validated（有显式 MSA/标定验证证据 uncertaintyValidated=true）/ AlgorithmEstimate（节点统计/误差传播估计，
    /// 未经过计量验证）/ NotAvailable（无不确定度证据）。该字段把算法质量评分与经过验证的计量不确定度严格分开。
    /// </summary>
    public const string UncertaintyKind = "uncertaintyKind";
    public const string UncertaintyValidated = "Validated";
    public const string UncertaintyAlgorithmEstimate = "AlgorithmEstimate";
    public const string UncertaintyNotAvailable = "NotAvailable";

    // ---- 置信区间、放行拦截与版本追溯扩展（2026-12：算法节点改进）----
    public const string ConfidenceIntervalLower = "confidenceIntervalLower";
    public const string ConfidenceIntervalUpper = "confidenceIntervalUpper";
    public const string ConfidenceLevel = "confidenceLevel";
    public const string ReleaseBlocked = "releaseBlocked";
    public const string ModelVersion = "modelVersion";
    public const string TemplateVersion = "templateVersion";
    public const string ThresholdVersion = "thresholdVersion";

    /// <summary>统一结果模型的完整字段顺序（目录端口与摘要键均按此顺序补齐）。</summary>
    public static IReadOnlyList<string> FieldNames { get; } =
    [
        Found, Passed, Value, Unit, Nominal, Tolerance, Deviation, Uncertainty, Repeatability,
        Confidence, SampleCount, InlierCount, OutlierCount, AlgorithmBackend, DiagnosticsJson,
        QualityGrade, ReasonCode, ResidualRms, CoverageRatio, QualityScore, CalibrationStatus,
        Decision, IsReliable, ConditionsMet, RequiresManualReview, FailureReason,
        FitResidual, InlierRatio, EdgeStrength, Coverage, CalibrationId, CalibrationVersion, UncertaintyKind,
        ConfidenceIntervalLower, ConfidenceIntervalUpper, ConfidenceLevel, ReleaseBlocked,
        ModelVersion, TemplateVersion, ThresholdVersion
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
        new(CalibrationStatus, VisionDataType.String, Required: true),
        new(Decision, VisionDataType.String, Required: true),
        new(IsReliable, VisionDataType.Boolean, Required: true),
        new(ConditionsMet, VisionDataType.Boolean, Required: true),
        new(RequiresManualReview, VisionDataType.Boolean, Required: true),
        new(FailureReason, VisionDataType.String, Required: true),
        new(FitResidual, VisionDataType.Double, Required: false),
        new(InlierRatio, VisionDataType.Double, Required: false),
        new(EdgeStrength, VisionDataType.Double, Required: false),
        new(Coverage, VisionDataType.Double, Required: false),
        new(CalibrationId, VisionDataType.String, Required: false),
        new(CalibrationVersion, VisionDataType.String, Required: false),
        new(UncertaintyKind, VisionDataType.String, Required: true),
        new(ConfidenceIntervalLower, VisionDataType.Double, Required: false),
        new(ConfidenceIntervalUpper, VisionDataType.Double, Required: false),
        new(ConfidenceLevel, VisionDataType.Double, Required: false),
        new(ReleaseBlocked, VisionDataType.Boolean, Required: false),
        new(ModelVersion, VisionDataType.String, Required: false),
        new(TemplateVersion, VisionDataType.String, Required: false),
        new(ThresholdVersion, VisionDataType.String, Required: false)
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
        // 统一测量可信度体系（measurement-trust-v1）：核心判定字段权威覆盖，证据字段有值才输出。
        SetOutput(Decision, VisionValue.String(string.IsNullOrWhiteSpace(fields.Decision) ? DecisionReview : fields.Decision));
        SetOutput(IsReliable, VisionValue.Boolean(fields.IsReliable));
        SetOutput(ConditionsMet, VisionValue.Boolean(fields.ConditionsMet));
        SetOutput(RequiresManualReview, VisionValue.Boolean(fields.RequiresManualReview));
        SetOutput(FailureReason, VisionValue.String(string.IsNullOrWhiteSpace(fields.FailureReason) ? "qualityGateFailed" : fields.FailureReason));
        AddFinite(FitResidual, fields.FitResidual);
        AddFinite(InlierRatio, fields.InlierRatio);
        AddFinite(EdgeStrength, fields.EdgeStrength);
        AddFinite(Coverage, fields.Coverage);
        AddText(CalibrationId, fields.CalibrationId);
        AddText(CalibrationVersion, fields.CalibrationVersion);
        SetOutput(UncertaintyKind, VisionValue.String(string.IsNullOrWhiteSpace(fields.UncertaintyKind) ? UncertaintyNotAvailable : fields.UncertaintyKind));
        AddFinite(ConfidenceIntervalLower, fields.ConfidenceIntervalLower);
        AddFinite(ConfidenceIntervalUpper, fields.ConfidenceIntervalUpper);
        AddFinite(ConfidenceLevel, fields.ConfidenceLevel);
        if (fields.ReleaseBlocked is { } blocked) SetOutput(ReleaseBlocked, VisionValue.Boolean(blocked));
        AddText(ModelVersion, fields.ModelVersion);
        AddText(TemplateVersion, fields.TemplateVersion);
        AddText(ThresholdVersion, fields.ThresholdVersion);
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

        void AddText(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) AddOutput(name, VisionValue.String(value));
        }

        // 摘要统一携带全部统一契约键（无证据的可选项写 null），已有键保留原语义。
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
        SetSummary(Decision, fields.Decision);
        SetSummary(IsReliable, fields.IsReliable);
        SetSummary(ConditionsMet, fields.ConditionsMet);
        SetSummary(RequiresManualReview, fields.RequiresManualReview);
        SetSummary(FailureReason, fields.FailureReason);
        SetSummary(FitResidual, fields.FitResidual);
        SetSummary(InlierRatio, fields.InlierRatio);
        SetSummary(EdgeStrength, fields.EdgeStrength);
        SetSummary(Coverage, fields.Coverage);
        SetSummary(CalibrationId, fields.CalibrationId);
        SetSummary(CalibrationVersion, fields.CalibrationVersion);
        SetSummary(UncertaintyKind, fields.UncertaintyKind);
        SetSummary(ConfidenceIntervalLower, fields.ConfidenceIntervalLower);
        SetSummary(ConfidenceIntervalUpper, fields.ConfidenceIntervalUpper);
        SetSummary(ConfidenceLevel, fields.ConfidenceLevel);
        SetSummary(ReleaseBlocked, fields.ReleaseBlocked);
        SetSummary(ModelVersion, fields.ModelVersion);
        SetSummary(TemplateVersion, fields.TemplateVersion);
        SetSummary(ThresholdVersion, fields.ThresholdVersion);

        void SetSummary(string name, object? value)
        {
            // 核心字段强制对齐统一模型；可选字段只在摘要里没有同名键（或原值为 null）时补入，
            // 避免覆盖节点既有的同名语义字段（例如 tolerance.profile 的 nominal="line"）。
            var core = name is Found or Passed or Unit or AlgorithmBackend or DiagnosticsJson
                or QualityGrade or ReasonCode or CalibrationStatus
                or Decision or IsReliable or ConditionsMet or RequiresManualReview or FailureReason or UncertaintyKind;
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
        public string? Decision;
        public bool? IsReliable;
        public bool? ConditionsMet;
        public bool? RequiresManualReview;
        public string? FailureReason;
        public double? FitResidual;
        public double? InlierRatio;
        public double? EdgeStrength;
        public double? Coverage;
        public string? CalibrationId;
        public string? CalibrationVersion;
        public string? UncertaintyKind;
        public string? UncertaintySource;
        public IReadOnlyList<string> UnmetConditions = [];
        public double? ConfidenceIntervalLower;
        public double? ConfidenceIntervalUpper;
        public double? ConfidenceLevel;
        public bool? ReleaseBlocked;
        public string? ModelVersion;
        public string? TemplateVersion;
        public string? ThresholdVersion;
    }
}
