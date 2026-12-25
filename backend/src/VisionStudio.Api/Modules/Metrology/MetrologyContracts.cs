using VisionStudio.Algorithms;
using VisionStudio.Algorithms.Contracts;
using VisionStudio.Algorithms.ThreeD;
using VisionStudio.Api.Metrology;

namespace VisionStudio.Api.Modules.Metrology;

public sealed record Vec3dInput(double X, double Y, double Z);

public sealed record ThreeDDeviationReportRequest(
    string Name,
    IReadOnlyList<Vec3dInput> MeasuredPoints,
    IReadOnlyList<Vec3dInput> ReferencePoints,
    double Tolerance = 0.5,
    int MaxHeatmapPoints = 2000,
    string ColorScale = "coolwarm",
    string Unit = "mm",
    string CameraFrame = "Camera",
    string WorkpieceFrame = "Workpiece",
    string RobotFrame = "RobotBase",
    string? CalibrationId = null,
    string? CalibrationVersion = null,
    string? CadVersion = null,
    string HeightMapMode = "cadNormalDeviation",
    double HeightMapGridResolution = 0.0,
    string HeightMapVoidFill = "none");

public sealed record ThreeDDeviationExportResponse(
    string Name,
    DateTimeOffset GeneratedAt,
    CadDeviationResult Deviation,
    SurfaceHeatmapPayload Heatmap,
    string Unit = "mm",
    string CameraFrame = "Camera",
    string WorkpieceFrame = "Workpiece",
    string RobotFrame = "RobotBase",
    string? CalibrationId = null,
    string? CalibrationVersion = null,
    string? CadVersion = null,
    PointCloudDensityReport? PointCloudQuality = null,
    HeightMapPayload? HeightMap = null);

public sealed record ThreeDStudyReport(
    string StudyId,
    string Name,
    string StudyType,
    string QualityGrade,
    string AccuracyClaim,
    int SampleCount,
    double Mean,
    double StandardDeviation,
    double MaxDeviation,
    double RmsDeviation,
    double PassRate,
    MetrologyEquipmentContext Context,
    DateTimeOffset GeneratedAt);

/// <summary>轴对齐模板 ROI（训练缓冲与检测区域一致）；旋转 ROI 需先在编辑器里裁成轴对齐再调用。</summary>
public sealed record MatchingAutoTuneRoi(double X, double Y, double Width, double Height, double AngleDeg = 0);

public sealed record MatchingAutoTuneHttpRequest(
    string NodeType = "match.shape",
    string? TemplatePath = null,
    MatchingAutoTuneRoi? Roi = null,
    double AngleStartDeg = -180,
    double AngleRangeDeg = 360,
    double ScaleTolerancePercent = 0,
    string Metric = "use_polarity",
    int MinContrast = 5,
    int CurrentNumLevels = 0,
    double CurrentAngleStepDeg = 1,
    string Profile = "balanced",
    string? LockedParameters = null,
    string? Parameters = null);

public sealed record MatchingAutoTuneProvenance(
    string AutoTuneVersion,
    string NativeLibrary,
    string TemplateSha256,
    int TemplateWidth,
    int TemplateHeight,
    DateTimeOffset ComputedAt);

public sealed record MatchingAutoTuneHttpResponse(
    string NodeType,
    int PyramidLevels,
    double AngleStepDeg,
    int? Contrast,
    int MinContrast,
    string Optimization,
    MatchingModelInspect Inspect,
    IReadOnlyList<MatchingAutoTuneWarning> Warnings,
    IReadOnlyList<string> IgnoredParameters,
    IReadOnlyDictionary<string, string> Raw,
    IReadOnlyDictionary<string, object?> Apply,
    MatchingAutoTuneProvenance Provenance);

public sealed record CreateOcrTemplateRequest(
    string TemplateName,
    string? ExpectedText = null,
    string? Charset = null,
    string? RegexPattern = null,
    string? PositionalPattern = null,
    string? ExpectedPositionsJson = null,
    double MinCharConfidence = 0.6,
    bool Activate = false,
    string? Author = null);

public sealed record UpdateOcrTemplateRulesRequest(
    string? ExpectedText = null,
    string? Charset = null,
    string? RegexPattern = null,
    string? PositionalPattern = null,
    string? ExpectedPositionsJson = null,
    double? MinCharConfidence = null,
    bool Activate = true,
    string? Author = null);
