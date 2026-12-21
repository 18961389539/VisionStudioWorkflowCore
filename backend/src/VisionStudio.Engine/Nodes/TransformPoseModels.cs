using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal sealed record PoseTransformOutcome(
    TransformPoseOptions Options,
    string Mode,
    string PoseSourceKind,
    string InputPoseType,
    VisionPose2D? InputPose,
    bool IsThreeD,
    double X, double Y, double Z,
    double Qw, double Qx, double Qy, double Qz,
    double ReportedThetaDeg,
    double GeometricThetaDeg,
    double EulerXDeg, double EulerYDeg, double EulerZDeg,
    string EulerOrder, string EulerConvention, string EulerComposition,
    double Determinant, double ConditionNumber, string TransformType,
    bool HandednessChanged, bool HasHandedness,
    string Frame, string Unit, string SourceFrame, string TransformChain,
    LoadedCalibration? Calibration, CalibrationBinding Binding, string DistortionMode,
    bool PixelMapped, double CalX, double CalY, double UndistX, double UndistY,
    double? Confidence, bool ConfidenceKnown, double? ReprojectionRmsPx, double? RayScale, bool ExtrinsicsUsed,
    DateTimeOffset? Timestamp, string TransformId);
