using VisionStudio.Engine.Measurements;

namespace VisionStudio.Api.Metrology;

/// <summary>计量试验类型：覆盖需求 3.3 的一键测量能力验证清单。</summary>
public enum MetrologyStudyType
{
    /// <summary>同一标准件连续重复测量（均值/标准差/极差/偏倚）。</summary>
    Repeatability,
    /// <summary>多人员 × 多工件 GR&amp;R（ANOVA）。</summary>
    GageRr,
    /// <summary>标准件偏倚分析。</summary>
    Bias,
    /// <summary>不同位置/量程的线性分析。</summary>
    Linearity,
    /// <summary>长时间稳定性（子组均值趋势 + 控制带）。</summary>
    Stability,
    /// <summary>标准件重新装夹测试（夹持内 / 装夹间误差分离）。</summary>
    LoadingRepeatability,
    /// <summary>Type 1 量具能力分析（Cg / Cgk）。</summary>
    GaugeCapability,
    /// <summary>过程能力分析（Cp / Cpk / Cpu / Cpl）。</summary>
    ProcessCapability,
    /// <summary>GUM 测量不确定度预算（Type A / Type B 合成与有效自由度）。</summary>
    UncertaintyBudget,
    /// <summary>临界尺寸保护带判定（ISO 14253-1 / ASME B89.7.3.1 / ILAC-G8）。</summary>
    Guardband
}

/// <summary>
/// 采集方式。固定图像重复计算只能证明算法重复性，不能冒充真实重新采集。
/// 服务端会校验 captureId / imageHash 证据，两种模式绝不混算。
/// </summary>
public enum MetrologyAcquisitionMode
{
    /// <summary>同一张图像重复计算：不含采集、对焦、装夹与温漂变异。</summary>
    FixedImageRepeat,
    /// <summary>每个样本重新采集：要求每个样本带唯一 captureId（可选 imageHash）。</summary>
    LiveReacquire
}

public enum MetrologyStudyStatus
{
    Completed,
    Invalid
}

/// <summary>一条测量样本。真实采集模式下 CaptureId 是必填证据；ImageHash 用于识别重复图像。</summary>
public sealed record MetrologySample(
    int Index,
    double Value,
    double? Reference = null,
    string? Appraiser = null,
    string? Part = null,
    int? Trial = null,
    string? Load = null,
    string? CaptureId = null,
    string? ImageHash = null,
    DateTimeOffset? MeasuredAt = null);

/// <summary>
/// 报告必须携带的设备与配方上下文（需求 3.3 验收：相机、镜头、标定、配方及算法版本）。
/// 缺失字段在报告中明确显示“未提供”，不伪造设备信息。
/// </summary>
public sealed record MetrologyEquipmentContext(
    string? StationId = null,
    string? CameraId = null,
    string? CameraModel = null,
    string? LensModel = null,
    string? CalibrationId = null,
    int? CalibrationVersion = null,
    string? CalibrationStatus = null,
    string? JobId = null,
    int? RecipeVersion = null,
    string? WorkflowHash = null,
    string? AlgorithmBackend = null,
    string? AlgorithmVersion = null,
    string? SoftwareVersion = null);

/// <summary>
/// 创建计量试验的请求。精度指标必须由客户公差/精度要求约定，服务端不设统一的 0.01 mm 承诺。
/// <para>
/// <see cref="Unit"/> 为可选测量单位（如 mm / µm / px），写入统计与报告；未提供时报告明确标注“未指定”。
/// <see cref="PeriodOrder"/> 为稳定性/装夹分组的显式顺序（当样本没有 MeasuredAt 且分组键不是数值时的兜底）。
/// </para>
/// </summary>
public sealed record MetrologyStudyRequest(
    string Name,
    MetrologyStudyType StudyType,
    MetrologyAcquisitionMode AcquisitionMode,
    IReadOnlyList<MetrologySample> Samples,
    double? ReferenceValue = null,
    double? Tolerance = null,
    double? LowerLimit = null,
    double? UpperLimit = null,
    double? AccuracyRequirement = null,
    MetrologyEquipmentContext? Equipment = null,
    string? Notes = null,
    string? Unit = null,
    IReadOnlyList<string>? PeriodOrder = null,
    double? GaugeStudySigma = null,
    double? GaugeToleranceShare = null,
    IReadOnlyList<UncertaintyBudgetComponentInput>? UncertaintyComponents = null,
    double? CoverageFactor = null,
    GuardbandRule? GuardbandRule = null,
    double? GuardbandMultiplier = null,
    double? ExpandedUncertainty = null);

/// <summary>采集证据评估。Status：Proven / FixedImageOnly / Missing / Insufficient / Conflicted。</summary>
public sealed record MetrologyEvidence(
    int DistinctCaptureIds,
    int DistinctImageHashes,
    bool ReacquisitionProven,
    string Status,
    string Message);

/// <summary>
/// 统计结果。所有字段命名保持英文 PascalCase，便于报表与 MES 直接映射。
/// <para>
/// GR&amp;R 口径区分：<see cref="Grr"/>/<see cref="Reproducibility"/> 为 6σ 研究变差；
/// <see cref="GrrStandardDeviation"/>/<see cref="RepeatabilityStdDev"/>/<see cref="ReproducibilityStdDev"/> 为 1σ 标准差；
/// <see cref="ExpandedUncertainty"/> = <see cref="CoverageFactor"/> × 标准不确定度；
/// <see cref="PercentGrr"/> 为研究变差占比（%Study Variation），<see cref="PercentTolerance"/> 为公差占比（6σ / Tolerance × 100）。
/// <see cref="DistinctCategories"/> 为 ndc 分辨类别数，<see cref="MeasurementResolution"/>/<see cref="ResolutionVerdict"/> 为 10% 分辨率法则检查。
/// </para>
/// </summary>
public sealed record MetrologyStatistics(
    int SampleCount,
    double Mean,
    double StandardDeviation,
    double Minimum,
    double Maximum,
    double Range,
    double? Bias = null,
    double? BiasPercent = null,
    double? RepeatabilityStdDev = null,
    double? ExpandedUncertainty = null,
    double? TotalError = null,
    double? PercentTolerance = null,
    double? Grr = null,
    double? PercentGrr = null,
    double? Reproducibility = null,
    double? DistinctCategories = null,
    double? Slope = null,
    double? RSquared = null,
    int? OutOfControlSubgroups = null,
    string? Detail = null,
    string? Unit = null,
    double? CoverageFactor = null,
    double? GrrStandardDeviation = null,
    double? ReproducibilityStdDev = null,
    double? PercentEv = null,
    double? PercentAv = null,
    double? PercentPv = null,
    double? MeasurementResolution = null,
    bool? ResolutionAdequate = null,
    string? ResolutionVerdict = null,
    double? Intercept = null,
    double? SlopeCiLow = null,
    double? SlopeCiHigh = null,
    double? SlopeStandardError = null,
    double? ResidualStandardDeviation = null,
    double? MaxAbsResidual = null,
    double? MeanBias = null,
    double? ReferenceRange = null,
    int? DistinctReferences = null,
    int? MissingReferenceSamples = null,
    int? MinReplicatesPerReference = null,
    IReadOnlyList<LinearityReferenceSummary>? LinearityReferences = null,
    string? OrderingBasis = null,
    IReadOnlyList<string>? PeriodOrder = null,
    IReadOnlyList<MetrologyChart>? Charts = null,
    double? Cg = null,
    double? Cgk = null,
    double? Cp = null,
    double? Cpk = null,
    double? Cpu = null,
    double? Cpl = null,
    double? CombinedUncertainty = null,
    double? EffectiveDegreesOfFreedom = null,
    double? TypeAVariancePercent = null,
    double? TypeBVariancePercent = null,
    IReadOnlyList<UncertaintyBudgetComponentResult>? UncertaintyComponents = null,
    double? AcceptanceLower = null,
    double? AcceptanceUpper = null,
    double? RejectionLower = null,
    double? RejectionUpper = null,
    double? GuardbandWidth = null,
    double? Tur = null,
    string? GuardbandVerdict = null,
    int? ConformantCount = null,
    int? ReviewCount = null,
    int? NonConformantCount = null);

/// <summary>图表数据点。X 为数值轴（柱状图/直方图用序号或区间中心），Label 为分类/时间标签。</summary>
public sealed record MetrologyChartPoint(
    double X,
    double Y,
    string? Label = null,
    double? Y2 = null,
    double? Lower = null,
    double? Upper = null);

/// <summary>图表数据系列。Style：line=折线，points=散点，null=按图表类型默认。</summary>
public sealed record MetrologyChartSeries(
    string Name,
    IReadOnlyList<MetrologyChartPoint> Points,
    string? Style = null);

/// <summary>图表参考线（控制限/中心线/零偏倚/阈值等）。Axis 默认 y。</summary>
public sealed record MetrologyChartReferenceLine(string Name, double Value, string Axis = "y");

/// <summary>
/// 可视化分析图表（由后端根据原始样本与统计结果统一生成，界面、Excel、PDF 共用，避免三处口径不一致）。
/// Kind：histogram（直方图）/ bar（柱状图，可带 Lower/Upper 误差条）/ line（折线/控制图）/ scatter（散点+拟合线）。
/// </summary>
public sealed record MetrologyChart(
    string Key,
    string Title,
    string Kind,
    string? XLabel = null,
    string? YLabel = null,
    IReadOnlyList<MetrologyChartSeries>? Series = null,
    IReadOnlyList<MetrologyChartReferenceLine>? ReferenceLines = null,
    string? Summary = null);

/// <summary>一次计量试验的完整记录（含样本与上下文，可直接重算与审计）。</summary>
public sealed record MetrologyStudy(
    string Id,
    string Name,
    MetrologyStudyType StudyType,
    MetrologyAcquisitionMode AcquisitionMode,
    MetrologyStudyStatus Status,
    string QualityGrade,
    string ReasonCode,
    double? ReferenceValue,
    double? Tolerance,
    double? LowerLimit,
    double? UpperLimit,
    double? AccuracyRequirement,
    string AccuracyClaim,
    int SampleCount,
    IReadOnlyList<MetrologySample> Samples,
    MetrologyEquipmentContext Equipment,
    MetrologyStatistics Statistics,
    MetrologyEvidence Evidence,
    string? Notes,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset CompletedAt);

/// <summary>计量试验列表摘要（不含逐样本负载）。</summary>
public sealed record MetrologyStudySummary(
    string Id,
    string Name,
    MetrologyStudyType StudyType,
    MetrologyAcquisitionMode AcquisitionMode,
    MetrologyStudyStatus Status,
    string QualityGrade,
    string ReasonCode,
    int SampleCount,
    double? PercentGrr,
    double? PercentTolerance,
    DateTimeOffset CreatedAt);

/// <summary>计算中间结果。</summary>
public sealed record MetrologyEvaluation(
    MetrologyStudyStatus Status,
    string QualityGrade,
    string ReasonCode,
    MetrologyStatistics Statistics,
    MetrologyEvidence Evidence,
    string AccuracyClaim);