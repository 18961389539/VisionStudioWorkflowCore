using System.Text.Json;

namespace VisionStudio.Engine.AcceptanceDatasets;

public static class AcceptanceDatasetConditions
{
    public static readonly IReadOnlyList<string> Required =
    [
        "good",
        "defect",
        "boundary",
        "illumination",
        "blur",
        "noise",
        "scale",
        "camera_lens"
    ];

    public static readonly IReadOnlyList<string> Extended =
    [
        "overexposed",
        "low_contrast",
        "specular_reflection",
        "occlusion",
        "clutter",
        "dot_matrix",
        "laser_marked",
        "pointcloud_missing",
        "registration_failed"
    ];
}

public sealed record AcceptanceDatasetMetadata(
    string DatasetId,
    string Category,
    string Version,
    string Title,
    string Description,
    IReadOnlyList<string> NodeTypes,
    IReadOnlyList<string> RequiredConditions,
    IReadOnlyList<string> Metrics,
    bool Caliper2Benchmark = false);

public sealed record AcceptanceSampleSpec(
    string SampleId,
    string Condition,
    string ImagePath,
    string? ReferencePath,
    string LabelPath,
    string NodeType,
    Dictionary<string, JsonElement> Parameters,
    int RepeatCount,
    JsonElement Expected);

public sealed record AcceptanceExpectedDocument(
    int SchemaVersion,
    string DatasetId,
    string Category,
    JsonElement ExpectedErrorRange,
    AcceptanceRuntimeRange RuntimeRangeMs,
    AcceptanceMemoryLimit MemoryLimitMb,
    JsonElement Thresholds,
    JsonElement WindowsResult,
    JsonElement LinuxResult,
    IReadOnlyList<AcceptanceSampleSpec> Samples);

public sealed record AcceptanceRuntimeRange(
    double MinMs,
    double MaxP50Ms,
    double MaxP95Ms,
    double MaxSingleMs);

public sealed record AcceptanceMemoryLimit(
    double MaxDeltaMb,
    double MaxWorkingSetMb);

public sealed record LoadedAcceptanceDataset(
    string RootDirectory,
    AcceptanceDatasetMetadata Metadata,
    AcceptanceExpectedDocument Expected);

public sealed record AcceptanceSampleResult(
    string SampleId,
    string Condition,
    string NodeType,
    bool Passed,
    double DurationMs,
    double RepeatabilitySpread,
    double? PrimaryError,
    string? FailureReason,
    IReadOnlyDictionary<string, double> Measurements);

public sealed record AcceptanceCategoryMetrics(
    double? PositionErrorPx = null,
    double? RepeatabilityPx = null,
    double? MissRate = null,
    double? FalseDetectionRate = null,
    double? GeometryErrorPx = null,
    double? OutlierRatio = null,
    double? FitFailureRate = null,
    double? Precision = null,
    double? Recall = null,
    double? F1 = null,
    double? FalseAlarmRate = null,
    double? CharacterAccuracy = null,
    double? LineAccuracy = null,
    double? ReprojectionError = null,
    double? ScaleErrorRatio = null,
    double? HoldoutError = null,
    double? HeightErrorMm = null,
    double? VolumeErrorRatio = null,
    double? PointCloudMissingRate = null,
    double? RegistrationFailureRate = null,
    double? ConfidenceCalibrationError = null,
    double? UncertainCharRecall = null,
    double? CpuGpuMaxDiff = null,
    double? SingleImageLatencyMs = null,
    double? ThroughputFps = null,
    double? PeakMemoryDeltaMb = null);

public sealed record AcceptanceDatasetReport(
    string DatasetId,
    string Category,
    string Version,
    string Platform,
    bool Passed,
    int SampleCount,
    int PassedCount,
    double P50DurationMs,
    double P95DurationMs,
    double MaxDurationMs,
    double PeakMemoryDeltaMb,
    double PeakWorkingSetMb,
    AcceptanceCategoryMetrics Metrics,
    IReadOnlyList<string> FailureReasons,
    IReadOnlyList<AcceptanceSampleResult> Samples);
