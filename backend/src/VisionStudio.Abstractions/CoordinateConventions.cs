namespace VisionStudio.Abstractions;

/// <summary>
/// Broad coordinate-space category used to enforce distinct conventions across image, robot and world frames.
/// </summary>
public enum VisionCoordinateSpaceKind
{
    Unspecified = 0,
    Image = 1,
    Robot = 2,
    World = 3
}

/// <summary>
/// Project-wide coordinate system, unit and orientation conventions:
/// - Image coordinates: +X right, +Y down (left-handed 2D pixel grid), unit "px".
/// - Robot coordinates: right-handed coordinate system, mechanical unit "mm".
/// - World coordinates: explicitly defined by the calibration asset (VisionFrameContract).
/// - Angles: unified in degrees ("deg") across graph contracts and robot/coordinate nodes.
/// </summary>
public static class VisionCoordinateConventions
{
    public const string PixelUnit = "px";
    public const string MechanicalUnit = "mm";
    public const string CanonicalAngleUnit = "deg";

    public const string ImageOrigin = "top-left pixel center";
    public const string ImageXAxis = "+X right";
    public const string ImageYAxis = "+Y down";
    public const string ImageZAxis = "n/a";
    public const VisionCoordinateHandedness ImageHandedness = VisionCoordinateHandedness.LeftHanded;
    public const VisionCoordinateHandedness RobotHandedness = VisionCoordinateHandedness.RightHanded;

    public const string DefaultImageFrame = "ImagePixel";
    public const string DefaultRobotBaseFrame = "RobotBase";
    public const string DefaultRobotToolFrame = "RobotTool";

    private static readonly string[] MechanicalUnits = ["mm", "cm", "m", "um", "in"];
    private static readonly string[] KnownImageFrames = ["image", "imagepixel", "currentimage", "referenceimage", "camera_1"];
    private static readonly string[] KnownRobotFrames = ["robotbase", "robottool"];

    // 语义上属于物理/机械空间的帧名（机器人基座/工具单独判定）。用于识别"像素单位 + 物理帧"这类
    // 界面标了工件/世界坐标系、实际却是像素坐标的语义污染（例如 Workpiece + px 被当毫米使用）。
    // 注意：仅在"像素来源"这类明确上下文里作为拒绝依据，不放进全局帧/单位一致性校验，
    // 以免误伤 px→px 变换中合法的自定义世界帧名（如 ConstantTransform 的 World + px）。
    private static readonly string[] KnownPhysicalFrames = ["workpiece", "world", "part", "fixture", "base", "object"];

    public static bool IsPixelUnit(string? unit)
        => string.Equals(unit?.Trim(), PixelUnit, StringComparison.OrdinalIgnoreCase);

    public static bool IsMechanicalUnit(string? unit)
        => !string.IsNullOrWhiteSpace(unit)
        && MechanicalUnits.Any(allowed => allowed.Equals(unit.Trim(), StringComparison.OrdinalIgnoreCase));

    public static bool IsKnownImageFrameName(string? frame)
    {
        if (string.IsNullOrWhiteSpace(frame)) return false;
        var trimmed = frame.Trim();
        return KnownImageFrames.Any(known => known.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            || trimmed.StartsWith("image:", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsKnownRobotFrameName(string? frame)
    {
        if (string.IsNullOrWhiteSpace(frame)) return false;
        var trimmed = frame.Trim();
        return KnownRobotFrames.Any(known => known.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>帧名是否带有明确的物理/机械空间语义（如 Workpiece、World、Part）。用于拒绝把像素值标成物理帧。</summary>
    public static bool IsKnownPhysicalFrameName(string? frame)
    {
        if (string.IsNullOrWhiteSpace(frame)) return false;
        var trimmed = frame.Trim();
        return KnownPhysicalFrames.Any(known => known.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 坐标系强类型解析：把帧名（可选带帧契约）解析为 <see cref="VisionCoordinateSpaceKind"/>。
    /// 优先采用帧契约声明的单位：契约单位 px → Image；机械单位且帧名为机器人基座/工具 → Robot，否则 World。
    /// 无契约时按已知帧名推断：图像帧 → Image，机器人帧 → Robot，物理/世界帧 → World；
    /// 其余为自定义帧（Unspecified），必须由显式契约才能证明其空间与单位。
    /// </summary>
    public static VisionCoordinateSpaceKind ResolveFrameSpace(string? frame, VisionFrameContract? contract = null)
    {
        if (contract is not null)
        {
            if (IsPixelUnit(contract.Unit)) return VisionCoordinateSpaceKind.Image;
            if (IsMechanicalUnit(contract.Unit))
                return IsKnownRobotFrameName(frame) ? VisionCoordinateSpaceKind.Robot : VisionCoordinateSpaceKind.World;
        }
        if (IsKnownImageFrameName(frame)) return VisionCoordinateSpaceKind.Image;
        if (IsKnownRobotFrameName(frame)) return VisionCoordinateSpaceKind.Robot;
        if (IsKnownPhysicalFrameName(frame)) return VisionCoordinateSpaceKind.World;
        return VisionCoordinateSpaceKind.Unspecified;
    }

    public static VisionFrameContract ImageFrameContract(string frameName = DefaultImageFrame)
        => new VisionFrameContract(
            CoordinateValidation.RequireFrame(frameName, nameof(frameName)),
            PixelUnit,
            ImageOrigin,
            ImageXAxis,
            ImageYAxis,
            ImageZAxis,
            ImageHandedness).Validate();

    public static VisionFrameContract RobotFrameContract(
        string frameName = DefaultRobotBaseFrame,
        string unit = MechanicalUnit)
    {
        var checkedUnit = CoordinateValidation.RequireMechanicalUnit(unit, nameof(unit));
        return new VisionFrameContract(
            CoordinateValidation.RequireFrame(frameName, nameof(frameName)),
            checkedUnit,
            "robot base origin",
            "+X right-handed",
            "+Y right-handed",
            "+Z up (right-handed)",
            RobotHandedness).Validate();
    }

    public static VisionFrameContract ValidateSpaceContract(
        VisionFrameContract contract,
        VisionCoordinateSpaceKind expectedSpace,
        string name = "frameContract")
    {
        ArgumentNullException.ThrowIfNull(contract);
        contract.Validate();
        switch (expectedSpace)
        {
            case VisionCoordinateSpaceKind.Image:
                if (!IsPixelUnit(contract.Unit))
                    throw new InvalidOperationException(
                        $"{name} image coordinate contract must use unit '{PixelUnit}', got '{contract.Unit}'.");
                if (contract.Handedness != ImageHandedness)
                    throw new InvalidOperationException(
                        $"{name} image coordinate contract (+X right, +Y down) must declare LeftHanded handedness, got '{contract.Handedness}'.");
                break;

            case VisionCoordinateSpaceKind.Robot:
                if (!IsMechanicalUnit(contract.Unit))
                    throw new InvalidOperationException(
                        $"{name} robot coordinate contract must use a mechanical length unit (mm/cm/m/um/in), got '{contract.Unit}'.");
                if (contract.Handedness != RobotHandedness)
                    throw new InvalidOperationException(
                        $"{name} robot coordinate contract must declare RightHanded handedness, got '{contract.Handedness}'.");
                break;

            case VisionCoordinateSpaceKind.World:
                if (!IsMechanicalUnit(contract.Unit))
                    throw new InvalidOperationException(
                        $"{name} calibrated world coordinate contract must use a mechanical length unit (mm/cm/m/um/in), got '{contract.Unit}'.");
                break;
        }
        return contract;
    }
}
