using VisionStudio.Engine.Diagnostics;

namespace VisionStudio.Api;

public sealed record ObservabilityDeviceSample(
    string Id,
    string Name,
    string Protocol,
    string State,
    bool Connected,
    long ReconnectCount,
    double LastRoundTripMs,
    double AverageRoundTripMs,
    string? Error);

public sealed record ObservabilityCameraSample(
    string Id,
    string Name,
    string State,
    double FramesPerSecond,
    long DroppedFrames,
    long FramesPublished,
    long ReconnectCount,
    string? Error,
    long RingOverwrites = 0,
    double LastAcquisitionDurationMs = 0);

public sealed record ObservabilityWorkerSample(
    string Id,
    string Kind,
    string State,
    int Busy,
    int Running,
    int PoolSize,
    int RestartCount,
    bool CircuitOpen,
    long WorkingSetBytes,
    string? LastError);

public sealed record ObservabilitySample(
    DateTimeOffset SampledAt,
    long MemoryBytes,
    long ManagedHeapBytes,
    long SqliteWalBytes,
    long DiskFreeBytes,
    IReadOnlyList<ObservabilityDeviceSample> Devices,
    IReadOnlyList<ObservabilityCameraSample> Cameras,
    IReadOnlyList<ObservabilityWorkerSample> Workers,
    double CpuUsagePercent = 0,
    double TotalProcessorTimeSeconds = 0);

public sealed record FieldReconnectRecord(
    DateTimeOffset At,
    string Kind,
    string Id,
    string Name,
    long ReconnectCount,
    long Delta,
    string State,
    string? Error);

public sealed record FieldRuntimeStatus(
    string State,
    string? JobId,
    int? LockedJobVersion,
    string? CurrentRunId,
    long CycleCount,
    long OkCount,
    long NgCount,
    long ErrorCount,
    int ConsecutiveFailures,
    double LastDurationMs,
    string? LastDisposition,
    string? LastError,
    bool ProductionLocked,
    int StationCount,
    int ConnectedDevices,
    int DeviceCount,
    int StreamingCameras,
    int CameraCount);

public sealed record FieldFailureSummary(
    string RunId,
    DateTimeOffset StartedAt,
    string WorkflowName,
    string Disposition,
    string ExecutionStatus,
    string? ErrorCode,
    string? Error,
    string? JobId,
    int? JobVersion);

public sealed record FieldExecutionSummary(
    string RunId,
    DateTimeOffset StartedAt,
    string Source,
    string? JobId,
    int? JobVersion,
    string WorkflowId,
    string WorkflowName,
    string ExecutionStatus,
    string Disposition,
    double TotalDurationMs,
    int NodeCount,
    string? ErrorCode,
    string? Error);

public sealed record FieldNodeDurationRank(
    string NodeType,
    int Samples,
    double P50Ms,
    double P95Ms,
    double MaxMs,
    int TimeoutCount,
    long Executions,
    long Failures,
    double LastDurationMs);

public sealed record FieldRecipeChange(
    long Sequence,
    string JobId,
    int Version,
    string Action,
    DateTimeOffset At,
    string? DependencyManifestHash);

public sealed record FieldBackendCount(string Backend, long Executions);

public sealed record FieldQualityCounts(
    long FalsePositivesSinceStart,
    long ManualReviewsSinceStart,
    int PersistedReviewCount,
    int PersistedNgCount,
    int PersistedErrorCount,
    long FalseNegativesSinceStart = 0);

public sealed record FieldObservabilityReport(
    DateTimeOffset SampledAt,
    FieldRuntimeStatus Runtime,
    FieldFailureSummary? LastFailure,
    IReadOnlyList<FieldExecutionSummary> RecentExecutions,
    IReadOnlyList<FieldReconnectRecord> DeviceReconnects,
    IReadOnlyList<FieldNodeDurationRank> NodeDurationRanking,
    IReadOnlyList<FieldRecipeChange> RecipeChanges,
    ObservabilitySample Resources,
    IReadOnlyList<FieldBackendCount> AlgorithmBackends,
    FieldQualityCounts Quality,
    ObservabilitySignalSnapshot Signals);

public sealed record ResultTraceStep(
    long Sequence,
    string NodeId,
    string NodeType,
    string Phase,
    bool Success,
    double StartOffsetMs,
    double DurationMs,
    string? Error,
    string AlgorithmBackend);

public sealed record ResultTraceChain(
    string RunId,
    DateTimeOffset StartedAt,
    string Source,
    string? JobId,
    int? JobVersion,
    string WorkflowId,
    string WorkflowName,
    string? WorkflowHash,
    string? DependencyManifestHash,
    string ExecutionStatus,
    string Disposition,
    double TotalDurationMs,
    int NodeCount,
    int OverlayCount,
    bool HasPreview,
    bool HasReplayInput,
    string? Error,
    string? ErrorCode,
    string? Note,
    IReadOnlyList<ResultTraceStep> Steps);
