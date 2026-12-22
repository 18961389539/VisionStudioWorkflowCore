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
    double FitError = 0,
    double? RobustRms = null,
    double? MaxResidual = null,
    int CaliperCount = 72,
    int ValidCaliperCount = 0,
    int CandidateCount = 0,
    int IgnoredCount = 0,
    double MinContrast = 8,
    double MeanEdgeContrast = 0,
    double RadialBand = 8,
    double Sigma = 1,
    int MaxFitOutliers = 2,
    double FitOutlierThreshold = 2,
    double? CoverageDeg = null,
    double? MaxAngularGapDeg = null,
    double? MinCoverageDegLimit = null,
    double? MaxAngularGapLimitDeg = null,
    double OverexposedRatio = 0,
    double? MeanGradient = null,
    double MaxFitErrorLimit = 0,
    double FitRadiusTolerance = 0,
    string AcceptanceMetric = "all",
    bool Found = false,
    string? FailureReason = null,
    IReadOnlyList<AiSampleSummary>? SuccessfulSamples = null,
    IReadOnlyList<AiSampleSummary>? RecentFailures = null);

public sealed record CircleDiagnosticFinding(string ReasonCode, string Severity, string Message);

/// <summary>
/// 一项可执行参数建议。Risk 使用 Low / Medium / High，High 表示必须由工程师确认后才能应用。
/// </summary>
public sealed record CircleParameterRecommendation(
    string Parameter,
    string CurrentValue,
    string RecommendedValue,
    string Reason,
    double Confidence,
    string Risk);

/// <summary>规则引擎的确定性分析结果（不含任何自由文本模型输出）。</summary>
public sealed record CircleDiagnosticAnalysis(
    string NodeId,
    string NodeType,
    string Severity,
    string Summary,
    IReadOnlyList<CircleDiagnosticFinding> Findings,
    IReadOnlyList<CircleParameterRecommendation> Recommendations,
    IReadOnlyList<string> Evidence);

/// <summary>诊断叙述：AI 只负责解释，建议数值始终来自规则引擎。</summary>
public sealed record CircleDiagnosticNarrative(
    string Text,
    string Source,
    bool AiUsed,
    string? ModelError = null);

/// <summary>API 请求：input 为结构化观测量，UseAiNarrative 仅在本地/已授权模型可用时生效。</summary>
public sealed record CircleDiagnosticRequest(CircleDiagnosticInput Input, bool UseAiNarrative = true);

/// <summary>诊断响应同时返回结构化结论、叙述与可追溯的 SuggestionId。</summary>
public sealed record CircleDiagnosticResponse(
    string SuggestionId,
    CircleDiagnosticAnalysis Analysis,
    CircleDiagnosticNarrative Narrative);