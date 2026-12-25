using VisionStudio.Api.Optical;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Optical;

namespace VisionStudio.Api.Modules.Camera;

public sealed record CameraCommissioningSnapshot(
    string CameraId,
    string Driver,
    CameraCommissioningCapabilities Capabilities,
    string? ProfileHash,
    CameraCommissioningProfile Profile);

public sealed record CameraFeatureUpdateResponse(
    string CameraId,
    string Key,
    string Value,
    string? ProfileHash);

public sealed record CameraFeatureProfileApplyResponse(
    CameraFeatureProfileRecord Profile,
    CameraCommissioningApplyResult Result);

public sealed record OpticalEvaluateCandidateRequest(
    string Stage,
    OpticalCandidateConfig Config,
    OpticalObjectiveWeights? Weights = null,
    OpticalRoi? TargetRoi = null,
    OpticalRoi? BackgroundRoi = null,
    OpticalDefectObservation? DefectObservation = null);

public sealed record OpticalManualConfirmRequest(
    double? FocusPositionMm = null,
    PolarizerMode? PolarizerMode = null,
    double? PolarizerAngleDeg = null);
