using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal sealed record TransformPoseOptions(
    string PoseSource,
    double Confidence,
    double MinConfidence,
    string RotationDirection,
    string AngleRange,
    bool AllowReflection,
    string PixelConvention,
    double RoiOffsetX,
    double RoiOffsetY,
    double ImageScaleX,
    double ImageScaleY,
    string CalibrationJson,
    string DistortionMode,
    string ExtrinsicsJson,
    string CalibrationAsset,
    string CalibrationVersion,
    string Robot,
    string GuidanceMode,
    bool EmitRobotTarget,
    string BaseFrame,
    string ToolFrame,
    double TcpOffsetX,
    double TcpOffsetY,
    double TcpOffsetZ,
    bool EnforceWorkspace,
    double WorkspaceMinX,
    double WorkspaceMaxX,
    double WorkspaceMinY,
    double WorkspaceMaxY,
    double WorkspaceMinZ,
    double WorkspaceMaxZ)
{
    public static TransformPoseOptions Read(NodeExecutionContext context, NodeDefinition node)
    {
        var poseSource = (context.TryGetValue("poseSource", out var sourceValue) ? sourceValue.Require<string>("poseSource") : node.GetString("poseSource", "manual")).Trim();
        if (poseSource.Length == 0)
            throw new InvalidOperationException("coordinate.transformPose.poseSourceRequired: poseSource must be non-empty so the pose origin is explicit (for example manual, match.feature:<nodeId>, match.pose3d:<nodeId>).");
        var confidence = context.TryGetValue("confidence", out var confidenceValue) ? confidenceValue.Require<double>("confidence") : node.GetDouble("confidence", -1);
        if (!double.IsFinite(confidence) || (confidence != -1 && (confidence < 0 || confidence > 1)))
            throw new InvalidOperationException("coordinate.transformPose.confidenceInvalid: confidence must be -1 (unknown) or within [0,1].");
        var minConfidence = node.GetDouble("minConfidence", 0);
        if (!double.IsFinite(minConfidence) || minConfidence < 0 || minConfidence > 1)
            throw new InvalidOperationException("coordinate.transformPose.confidenceInvalid: minConfidence must be within [0,1] (0 disables the gate).");
        var rawDirection = node.GetString("rotationDirection", "ccw").Trim().ToLowerInvariant();
        var rotationDirection = rawDirection switch
        {
            "ccw" or "ccwpositive" or "counterclockwise" or "counter-clockwise" => "ccw",
            "cw" or "cwpositive" or "clockwise" => "cw",
            _ => throw new InvalidOperationException($"coordinate.transformPose.rotationOptionsInvalid: rotationDirection '{rawDirection}' must be ccw or cw.")
        };
        var rawRange = node.GetString("angleRange", "signed180").Trim().ToLowerInvariant();
        var angleRange = rawRange switch
        {
            "signed180" or "signed" or "(-180,180]" => "signed180",
            "unsigned360" or "unsigned" or "[0,360)" => "unsigned360",
            _ => throw new InvalidOperationException($"coordinate.transformPose.rotationOptionsInvalid: angleRange '{rawRange}' must be signed180 or unsigned360.")
        };
        var rawConvention = node.GetString("pixelConvention", "center").Trim().ToLowerInvariant();
        var pixelConvention = rawConvention switch
        {
            "center" or "pixelcenter" or "pixel-center" => "center",
            "corner" or "pixelcorner" or "pixel-corner" => "corner",
            _ => throw new InvalidOperationException($"coordinate.transformPose.rotationOptionsInvalid: pixelConvention '{rawConvention}' must be center or corner.")
        };
        var roiOffsetX = Finite(node.GetDouble("roiOffsetX", 0), "roiOffsetX");
        var roiOffsetY = Finite(node.GetDouble("roiOffsetY", 0), "roiOffsetY");
        var imageScaleX = Finite(node.GetDouble("imageScaleX", 1), "imageScaleX");
        var imageScaleY = Finite(node.GetDouble("imageScaleY", 1), "imageScaleY");
        if (imageScaleX <= 0 || imageScaleY <= 0 || imageScaleX > 1000 || imageScaleY > 1000)
            throw new InvalidOperationException("coordinate.transformPose.rotationOptionsInvalid: imageScaleX and imageScaleY must be > 0 and <= 1000.");
        var rawMode = node.GetString("distortionMode", "auto").Trim().ToLowerInvariant();
        var distortionMode = rawMode switch
        {
            "auto" => "auto",
            "none" or "off" => "none",
            "brownconrady" or "brown_conrady" or "brown-conrady" => "brown_conrady",
            "fisheye" or "opencv_fisheye" or "opencv-fisheye" => "opencv_fisheye",
            _ => throw new InvalidOperationException($"coordinate.transformPose.rotationOptionsInvalid: distortionMode '{rawMode}' must be auto, brownConrady, fisheye or none.")
        };
        var calibrationJson = context.TryGetValue("calibrationJson", out var calValue) ? calValue.Require<string>("calibrationJson").Trim() : node.GetString("calibrationJson", "").Trim();
        var extrinsicsJson = context.TryGetValue("extrinsicsJson", out var extValue) ? extValue.Require<string>("extrinsicsJson").Trim() : node.GetString("extrinsicsJson", "").Trim();
        var robot = CoordinateValidation.RequireNonEmpty(node.GetString("robot", "ABB"), "robot");
        var rawGuidance = node.GetString("guidanceMode", "Manual").Trim();
        if (rawGuidance is not ("Manual" or "EyeToHand" or "EyeInHand"))
            throw new InvalidOperationException($"coordinate.transformPose.guidanceModeInvalid: guidanceMode '{rawGuidance}' must be Manual, EyeToHand or EyeInHand.");
        var workspaceMinX = Finite(node.GetDouble("workspaceMinX", 0), "workspaceMinX");
        var workspaceMaxX = Finite(node.GetDouble("workspaceMaxX", 0), "workspaceMaxX");
        var workspaceMinY = Finite(node.GetDouble("workspaceMinY", 0), "workspaceMinY");
        var workspaceMaxY = Finite(node.GetDouble("workspaceMaxY", 0), "workspaceMaxY");
        var workspaceMinZ = Finite(node.GetDouble("workspaceMinZ", 0), "workspaceMinZ");
        var workspaceMaxZ = Finite(node.GetDouble("workspaceMaxZ", 0), "workspaceMaxZ");
        var enforceWorkspace = node.GetBool("enforceWorkspace", false);
        return new TransformPoseOptions(
            poseSource, confidence, minConfidence, rotationDirection, angleRange, node.GetBool("allowReflection", false),
            pixelConvention, roiOffsetX, roiOffsetY, imageScaleX, imageScaleY, calibrationJson, distortionMode, extrinsicsJson,
            node.GetString("calibrationAsset", "").Trim(), node.GetString("calibrationVersion", "").Trim(),
            robot, rawGuidance, node.GetBool("emitRobotTarget", false),
            node.GetString("baseFrame", "").Trim(), node.GetString("toolFrame", "").Trim(),
            Finite(node.GetDouble("tcpOffsetX", 0), "tcpOffsetX"), Finite(node.GetDouble("tcpOffsetY", 0), "tcpOffsetY"), Finite(node.GetDouble("tcpOffsetZ", 0), "tcpOffsetZ"),
            enforceWorkspace, workspaceMinX, workspaceMaxX, workspaceMinY, workspaceMaxY, workspaceMinZ, workspaceMaxZ);
    }

    public static string SourceKind(string poseSource)
    {
        var lower = poseSource.Trim().ToLowerInvariant();
        if (lower.StartsWith("match.pose3d", StringComparison.Ordinal) || lower.StartsWith("pnp", StringComparison.Ordinal) || lower.Contains("pnp")) return "pnp";
        if (lower.StartsWith("match.feature", StringComparison.Ordinal) || lower.StartsWith("match.template", StringComparison.Ordinal)
            || lower.Contains("template") || lower.Contains("shapematch")) return "templateMatch";
        if (lower.StartsWith("manual", StringComparison.Ordinal)) return "manual";
        if (lower.Contains("detect")) return "detection";
        return "external";
    }

    private static double Finite(double value, string name)
    {
        if (!double.IsFinite(value) || Math.Abs(value) > 1e9)
            throw new InvalidOperationException($"coordinate.transformPose.invalidParameter: {name} must be finite and within +/-1e9.");
        return value;
    }
}
