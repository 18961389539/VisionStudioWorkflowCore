namespace VisionStudio.AI.Abstractions;

/// <summary>
/// 一条历史样本摘要。只保留统计量与结论，不包含图像路径或像素数据，便于本地知识库长期保存。
/// </summary>
public sealed record AiSampleSummary(
    string SampleId,
    string Outcome,
    double? FitError = null,
    int? ValidPointCount = null,
    double? MeanContrast = null,
    double? Radius = null,
    string? Note = null);

/// <summary>
/// 圆拟合节点（measure.caliperCircle / measure.fitCircle）一次失败或低质运行的诊断输入。
/// 数据来自执行报告、节点参数与本地历史样本摘要；图像本身不进入此契约。
/// </summary>
public sealed record CircleDiagnosticInput(
    string NodeId,
    string NodeType = "measure.caliperCircle",
    double NominalRadius = 100,
    double? FittedRadius = null,
    double? FitError = null,
    double? RobustRms = null,
    double? MaxResidual = null,
    int CaliperCount = 72,
    int? ValidCaliperCount = null,
    int CandidateCount = 0,
    int IgnoredCount = 0,
    double MinContrast = 8,
    double? MeanEdgeContrast = null,
    double RadialBand = 8,
    double Sigma = 1,
    int MaxFitOutliers = 2,
    double FitOutlierThreshold = 2,
    double? CoverageDeg = null,
    double? MaxAngularGapDeg = null,
    double? MinCoverageDegLimit = null,
    double? MaxAngularGapLimitDeg = null,
    double? OverexposedRatio = null,
    double? MeanGradient = null,
    double MaxFitErrorLimit = 0,
    double FitRadiusTolerance = 0,
    string AcceptanceMetric = "all",
    bool Found = false,
    string? FailureReason = null,
    IReadOnlyList<AiSampleSummary>? SuccessfulSamples = null,
    IReadOnlyList<AiSampleSummary>? RecentFailures = null);

public sealed record CircleDiagnosticFinding(string ReasonCode, string Severity, string Message);

/// <summary>结构化诊断指标：明确记录实际值、允许值、偏差、数据来源、有效性及是否超限，缺失项不填 0。</summary>
public sealed record CircleDiagnosticMetric(
    string Name,
    string? ActualValue,
    string? AllowedValue,
    string? Deviation,
    string DataSource,
    string Validity,
    string IsOutOfLimit);

/// <summary>AI 参数建议的三类执行分类。</summary>
public static class AiRecommendationActionKinds
{
    public const string DirectApply = "DirectApply";
    public const string CanvasManual = "CanvasManual";
    public const string FieldReference = "FieldReference";
}

/// <summary>
/// 一项可执行参数建议。Risk 使用 Low / Medium / High，High 表示必须由工程师确认后才能应用。
/// 只有通过节点目录类型、范围、枚举和依赖条件校验的建议（ActionKind == DirectApply && CanOneClickApply）才允许一键应用。
/// </summary>
public sealed record CircleParameterRecommendation(
    string Parameter,
    string CurrentValue,
    string RecommendedValue,
    string Reason,
    double Confidence,
    string Risk,
    string ActionKind = AiRecommendationActionKinds.DirectApply,
    bool CanOneClickApply = true,
    string? ValidationNote = null);

/// <summary>规则引擎的确定性分析结果（不含任何自由文本模型输出）。</summary>
public sealed record CircleDiagnosticAnalysis(
    string NodeId,
    string NodeType,
    string Severity,
    string Summary,
    IReadOnlyList<CircleDiagnosticFinding> Findings,
    IReadOnlyList<CircleParameterRecommendation> Recommendations,
    IReadOnlyList<string> Evidence,
    IReadOnlyList<CircleDiagnosticMetric>? Metrics = null);

/// <summary>诊断叙述：AI 只负责解释，建议数值始终来自规则引擎。</summary>
public sealed record CircleDiagnosticNarrative(
    string Text,
    string Source,
    bool AiUsed,
    string? ModelError = null,
    bool EvidenceValidated = true,
    string? EvidenceValidationNote = null);

/// <summary>API 请求：input 为结构化观测量，UseAiNarrative 仅在本地/已授权模型可用时生效。</summary>
public sealed record CircleDiagnosticRequest(CircleDiagnosticInput Input, bool UseAiNarrative = true);

/// <summary>诊断响应同时返回结构化结论、叙述与可追溯的 SuggestionId。</summary>
public sealed record CircleDiagnosticResponse(
    string SuggestionId,
    CircleDiagnosticAnalysis Analysis,
    CircleDiagnosticNarrative Narrative);
// ── 通用节点诊断契约（P1 2026-12-22：从圆拟合扩展到 12 类视觉节点） ────────────────

/// <summary>通用节点诊断上下文：只携带结构化指标/事实，不包含原始图像像素。</summary>
public sealed record NodeDiagnosisContext(
    string NodeId,
    string NodeType,
    // 节点当前参数（JSON 标量/对象），用于给出当前值并推导建议值。
    IReadOnlyDictionary<string, System.Text.Json.JsonElement>? Parameters = null,
    // 归一化后的结构化指标（例如 fitError、meanEdgeContrast、score、reprojectionErrorPx）。
    IReadOnlyDictionary<string, double>? Metrics = null,
    // 字符串/布尔事实（例如 polarity=positive、failureReason=...、method=adaptive）。
    IReadOnlyDictionary<string, string>? Facts = null,
    // 可选历史样本摘要（Outcome=OK/NG 与指标集合）。
    IReadOnlyList<NodeDiagnosisSample>? Samples = null);

public sealed record NodeDiagnosisSample(
    string SampleId,
    string Outcome,
    IReadOnlyDictionary<string, double>? Metrics = null,
    string? Note = null);

public sealed record NodeDiagnosisFinding(string ReasonCode, string Severity, string Message);

/// <summary>一项可执行参数建议；Risk 使用 Low / Medium / High，High 表示必须由工程师确认后才能应用。</summary>
public sealed record NodeDiagnosisRecommendation(
    string Parameter,
    string CurrentValue,
    string RecommendedValue,
    string Reason,
    double Confidence,
    string Risk,
    string ActionKind = AiRecommendationActionKinds.DirectApply,
    bool CanOneClickApply = true,
    string? ValidationNote = null);

/// <summary>确定性规则引擎输出的通用节点诊断结果。</summary>
public sealed record NodeDiagnosisResult(
    string NodeId,
    string NodeType,
    string AdvisorId,
    string Family,
    string Severity,
    string Summary,
    IReadOnlyList<NodeDiagnosisFinding> Findings,
    IReadOnlyList<NodeDiagnosisRecommendation> Recommendations,
    IReadOnlyList<string> Evidence);

/// <summary>诊断叙述：AI 只负责解释，建议数值始终来自确定性规则引擎。</summary>
public sealed record NodeDiagnosisNarrative(
    string Text,
    string Source,
    bool AiUsed,
    string? ModelError = null,
    bool EvidenceValidated = true,
    string? EvidenceValidationNote = null);

/// <summary>标准节点调优顾问接口：新增算法节点配套实现该接口即可接入 AI 诊断。</summary>
public interface INodeTuningAdvisor
{
    string NodeType { get; }

    Task<NodeDiagnosisResult> DiagnoseAsync(
        NodeDiagnosisContext context,
        CancellationToken cancellationToken);
}

/// <summary>顾问元数据（用于前端动态生成指标输入与能力列表）。</summary>
public sealed record NodeDiagnosisAdvisorDescriptor(
    string AdvisorId,
    string Family,
    string Title,
    string NodeType,
    IReadOnlyList<string> NodeTypes,
    IReadOnlyList<string> Metrics,
    IReadOnlyList<string> Parameters,
    IReadOnlyList<string> Capabilities);

public sealed record NodeDiagnosisRequest(NodeDiagnosisContext Context, bool UseAiNarrative = true);

public sealed record NodeDiagnosisResponse(
    string SuggestionId,
    NodeDiagnosisResult Result,
    NodeDiagnosisNarrative Narrative);
