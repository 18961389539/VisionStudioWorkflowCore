// 标定视图/请求/模型（2026-11-25 从 Engine/Nodes/CalibrationAdvancedNodes.cs 下沉）。
// 三者此前定义在节点执行器文件顶部，被算法层（CalibrationIntrinsicsWizard、JLVisionCalibration）
// 逆向引用；它们是纯 DTO，与执行无关，因此归入契约程序集。

namespace VisionStudio.Abstractions;

public sealed record CameraCalibrationBoardInfo(
    string Kind,
    int Columns,
    int Rows,
    double SquareLengthMm,
    double? MarkerLengthMm = null,
    string? Dictionary = null,
    bool? LegacyPattern = null,
    string? DictionaryFingerprint = null,
    string? BoardFingerprint = null);

/// <summary>单项质量检查（弱视图失败项）。Severity 为 fail（拒绝项）或 warn（带告警接受项）。</summary>
public sealed record CameraCalibrationViewIssue(
    string Id,
    string Severity,
    string Reason,
    double? Actual,
    double? Threshold,
    string Message);

/// <summary>随视图一起落库的质量结论与失败项，多视图累计后仍能回查每个弱视图为何被判弱。</summary>
public sealed record CameraCalibrationViewQuality(
    string Verdict,
    string Reason,
    string Guidance,
    int CornerCount,
    int ExpectedCorners,
    double CoverageX,
    double CoverageY,
    double BlurVariance,
    List<CameraCalibrationViewIssue> FailedChecks);

public sealed record CameraCalibrationView(
    List<List<double>> ObjectPoints,
    List<List<double>> ImagePoints,
    int? ImageWidth = null,
    int? ImageHeight = null,
    CameraCalibrationBoardInfo? Board = null,
    CameraCalibrationViewQuality? Quality = null);

public sealed record CameraCalibrationRequest(int ImageWidth, int ImageHeight, List<CameraCalibrationView> Views);

/// <summary>
/// Camera working configuration captured before an intrinsic model is published.
/// It pins the acquisition mode, ROI/crop, resolution and lens setup so later use can be
/// constrained to the same optical path instead of silently reusing intrinsics across modes.
/// </summary>
public sealed record CameraWorkingProfile(
    string WorkingMode,
    string RoiMode,
    int RoiOffsetX,
    int RoiOffsetY,
    int RoiWidth,
    int RoiHeight,
    int ImageWidth,
    int ImageHeight,
    string LensType,
    string LensSetting,
    double? LensFocalLengthMm = null,
    double? LensWorkingDistanceMm = null,
    double? TelecentricMagnification = null,
    double? PixelSizeUm = null,
    string? Note = null);

public sealed record CameraCalibrationModel(
    int ImageWidth,
    int ImageHeight,
    double[][] CameraMatrix,
    double[] DistCoeffs,
    double Rms,
    string? NativeCameraType = null,
    double[]? NativeCameraParameters = null,
    string? LensModel = null,
    CameraWorkingProfile? WorkingProfile = null);
