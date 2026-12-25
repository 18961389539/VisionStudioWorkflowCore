using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Optical;

namespace VisionStudio.Api.Optical;

public sealed record OpticalHardwareSnapshot(
    string CameraId,
    CameraSettings CameraSettings,
    string? LightControllerId,
    IReadOnlyList<LightChannelState> LightChannels,
    string? FocusActuatorId,
    double? FocusPositionMm,
    string? PolarizerId,
    PolarizerMode? PolarizerMode,
    double? PolarizerAngleDeg,
    IReadOnlyList<double> ExposureMultipliers,
    DateTimeOffset CapturedAt);

/// <summary>实际从硬件读回的配置；与待执行配置和已确认的有效试验分开保存。</summary>
public sealed record OpticalHardwareReadback(
    string CameraId,
    CameraSettings CameraSettings,
    bool CameraConnected,
    string? LightControllerId,
    IReadOnlyList<LightChannelState> LightChannels,
    bool? LightConnected,
    string? FocusActuatorId,
    double? FocusPositionMm,
    bool? FocusConnected,
    string? PolarizerId,
    PolarizerMode? PolarizerMode,
    double? PolarizerAngleDeg,
    bool? PolarizerConnected,
    DateTimeOffset ReadAt);

public sealed record OpticalCandidateConfig(
    double ExposureUs,
    double GainDb,
    IReadOnlyList<LightChannelState> LightChannels,
    double? FocusPositionMm = null,
    PolarizerMode? PolarizerMode = null,
    double? PolarizerAngleDeg = null,
    IReadOnlyList<double>? ExposureMultipliers = null);

public sealed record OpticalTrialRecord(
    int TrialIndex,
    string Stage,
    OpticalCandidateConfig Config,
    OpticalEvaluationResult Evaluation,
    bool IsBest,
    DateTimeOffset RecordedAt,
    bool RequiresManualAction = false,
    string? ManualActionPrompt = null);

public sealed record OpticalDebugSessionInfo(
    string SessionId,
    string Actor,
    bool AuthorizedDebugMode,
    string CameraId,
    string? LightControllerId,
    string? FocusActuatorId,
    string? PolarizerId,
    bool FocusMotorized,
    bool PolarizerMotorized,
    OpticalHardwareSnapshot Baseline,
    OpticalCandidateConfig Current,
    OpticalTrialRecord? BestTrial,
    IReadOnlyList<OpticalTrialRecord> History,
    bool BaselineRestored,
    string Status,
    string? PendingManualPrompt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    OpticalCandidateConfig? PendingConfig = null,
    OpticalHardwareReadback? HardwareReadback = null,
    string? LastError = null);

/// <summary>一次评估尝试的结果：手动暂停时 Trial 为空且不写入历史/最佳试验。</summary>
public sealed record OpticalTrialOutcome(
    OpticalTrialRecord? Trial,
    bool RequiresManualAction,
    string? ManualActionPrompt,
    OpticalCandidateConfig? PendingConfig,
    OpticalDebugSessionInfo Session);

public sealed record StartOpticalDebugSessionRequest(
    string CameraId,
    string? LightControllerId = null,
    string? FocusActuatorId = null,
    string? PolarizerId = null);
