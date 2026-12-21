using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal sealed record PoseRobotResult(
    VisionRobotTarget2D? RobotTarget,
    string? RobotTargetJson,
    double TcpX,
    double TcpY,
    double TcpZ,
    string BaseFrame,
    string ToolFrame,
    bool WorkspaceChecked,
    bool WorkspaceValid,
    string WorkspaceBoundsJson);

internal static class TransformPoseRobot
{
    public static PoseRobotResult Build(PoseTransformOutcome o)
    {
        var options = o.Options;
        if (o.Binding.Status != "bound")
            throw new InvalidOperationException($"coordinate.transformPose.robotTargetRequiresCalibration: refusing to emit a robot target from an uncalibrated pose (calibrationStatus={o.Binding.Status}). Pin calibrationAsset+calibrationVersion or embed assetId/version in calibrationJson so every robot target carries a versioned calibration basis.");
        var baseFrame = TransformPoseImplementation.ResolveBaseFrame(options, o.Frame);
        var toolFrame = TransformPoseImplementation.ResolveToolFrame(options, o.SourceFrame);
        if (o.IsThreeD)
        {
            var rotation = FromQuaternion(o.Qw, o.Qx, o.Qy, o.Qz);
            var rawTcpX = o.X + rotation[0] * options.TcpOffsetX + rotation[1] * options.TcpOffsetY + rotation[2] * options.TcpOffsetZ;
            var rawTcpY = o.Y + rotation[3] * options.TcpOffsetX + rotation[4] * options.TcpOffsetY + rotation[5] * options.TcpOffsetZ;
            var rawTcpZ = o.Z + rotation[6] * options.TcpOffsetX + rotation[7] * options.TcpOffsetY + rotation[8] * options.TcpOffsetZ;
            var workspace = TransformPoseImplementation.ValidateWorkspace(options, rawTcpX, rawTcpY, rawTcpZ, o.Unit);
            var payload = new Dictionary<string, object?>
            {
                ["poseType"] = "Pose3D", ["mode"] = o.Mode,
                ["x"] = rawTcpX, ["y"] = rawTcpY, ["z"] = rawTcpZ,
                ["qw"] = o.Qw, ["qx"] = o.Qx, ["qy"] = o.Qy, ["qz"] = o.Qz,
                ["thetaDeg"] = o.ReportedThetaDeg, ["eulerXDeg"] = o.EulerXDeg, ["eulerYDeg"] = o.EulerYDeg, ["eulerZDeg"] = o.EulerZDeg,
                ["eulerOrder"] = o.EulerOrder, ["eulerConvention"] = o.EulerConvention, ["eulerComposition"] = o.EulerComposition,
                ["frame"] = o.Frame, ["unit"] = o.Unit, ["robot"] = options.Robot, ["guidanceMode"] = options.GuidanceMode,
                ["baseFrame"] = baseFrame, ["toolFrame"] = toolFrame,
                ["tcpOffset"] = new Dictionary<string, object?> { ["x"] = options.TcpOffsetX, ["y"] = options.TcpOffsetY, ["z"] = options.TcpOffsetZ, ["unit"] = o.Unit },
                ["rotationDirection"] = options.RotationDirection, ["angleRange"] = options.AngleRange,
                ["calibrationAsset"] = o.Binding.Asset, ["calibrationVersion"] = o.Binding.Version, ["calibrationStatus"] = o.Binding.Status,
                ["calibrationHash"] = o.Calibration?.Hash ?? "",
                ["workspace"] = new Dictionary<string, object?> { ["enforced"] = options.EnforceWorkspace, ["checked"] = workspace.Checked, ["valid"] = workspace.Valid, ["boundsJson"] = workspace.BoundsJson }
            };
            return new PoseRobotResult(null, JsonSerializer.Serialize(payload), rawTcpX, rawTcpY, rawTcpZ, baseFrame, toolFrame, workspace.Checked, workspace.Valid, workspace.BoundsJson);
        }

        var radians = o.GeometricThetaDeg * Math.PI / 180.0;
        var cos = Math.Cos(radians); var sin = Math.Sin(radians);
        var tcpX = o.X + cos * options.TcpOffsetX - sin * options.TcpOffsetY;
        var tcpY = o.Y + sin * options.TcpOffsetX + cos * options.TcpOffsetY;
        var tcpZ = o.Z + options.TcpOffsetZ;
        var workspace2D = TransformPoseImplementation.ValidateWorkspace(options, tcpX, tcpY, null, o.Unit);
        var target = new VisionRobotTarget2D(tcpX, tcpY, o.ReportedThetaDeg, o.Frame, o.Unit, options.Robot, options.GuidanceMode, tcpZ, o.Timestamp, true, default);
        var json = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["poseType"] = "Pose2D", ["mode"] = o.Mode,
            ["x"] = tcpX, ["y"] = tcpY, ["z"] = tcpZ, ["thetaDeg"] = o.ReportedThetaDeg, ["frame"] = o.Frame, ["unit"] = o.Unit,
            ["robot"] = options.Robot, ["guidanceMode"] = options.GuidanceMode, ["baseFrame"] = baseFrame, ["toolFrame"] = toolFrame,
            ["tcpOffset"] = new Dictionary<string, object?> { ["x"] = options.TcpOffsetX, ["y"] = options.TcpOffsetY, ["z"] = options.TcpOffsetZ, ["unit"] = o.Unit },
            ["rotationDirection"] = options.RotationDirection, ["angleRange"] = options.AngleRange,
            ["calibrationAsset"] = o.Binding.Asset, ["calibrationVersion"] = o.Binding.Version, ["calibrationStatus"] = o.Binding.Status,
            ["calibrationHash"] = o.Calibration?.Hash ?? "",
            ["workspace"] = new Dictionary<string, object?> { ["enforced"] = options.EnforceWorkspace, ["checked"] = workspace2D.Checked, ["valid"] = workspace2D.Valid, ["boundsJson"] = workspace2D.BoundsJson }
        });
        return new PoseRobotResult(target, json, tcpX, tcpY, tcpZ, baseFrame, toolFrame, workspace2D.Checked, workspace2D.Valid, workspace2D.BoundsJson);
    }

    private static double[] FromQuaternion(double w, double x, double y, double z) =>
    [
        1 - 2 * (y * y + z * z), 2 * (x * y - w * z), 2 * (x * z + w * y),
        2 * (x * y + w * z), 1 - 2 * (x * x + z * z), 2 * (y * z - w * x),
        2 * (x * z - w * y), 2 * (y * z + w * x), 1 - 2 * (x * x + y * y)
    ];
}
