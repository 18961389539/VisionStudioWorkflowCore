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
