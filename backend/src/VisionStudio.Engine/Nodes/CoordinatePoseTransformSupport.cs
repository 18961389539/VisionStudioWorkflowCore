using System.Collections.Immutable;
using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal static partial class CoordinatePoseTransformImplementation
{
    private sealed record RobotOptions(
        string BaseFrameParameter, string ToolFrameParameter, string Robot, string GuidanceMode,
        double TcpOffsetX, double TcpOffsetY, double TcpOffsetZ,
        string CalibrationAsset, string CalibrationVersion, string CalibrationStatus,
        bool EnforceWorkspace,
        double WorkspaceMinX, double WorkspaceMaxX, double WorkspaceMinY, double WorkspaceMaxY,
        double WorkspaceMinZ, double WorkspaceMaxZ);

    private sealed record Rigid3DValidation(double HomogeneousMaxResidual, double OrthogonalityMaxResidual, double Determinant, double Residual);

    private static RobotOptions ReadRobotOptions(NodeDefinition node)
    {
        var baseFrame = node.GetString("baseFrame", "").Trim();
        var toolFrame = node.GetString("toolFrame", "").Trim();
        var robot = CoordinateValidation.RequireNonEmpty(node.GetString("robot", "ABB"), "robot");
        var guidanceMode = node.GetString("guidanceMode", "Manual").Trim();
        if (guidanceMode is not ("EyeToHand" or "EyeInHand" or "Manual"))
            throw new InvalidOperationException($"coordinate.transformCoordinatePose.guidanceModeInvalid: guidanceMode '{guidanceMode}' is not supported; use EyeToHand, EyeInHand or Manual.");
        var tcpX = RequireOption(node.GetDouble("tcpOffsetX", 0), "tcpOffsetX");
        var tcpY = RequireOption(node.GetDouble("tcpOffsetY", 0), "tcpOffsetY");
        var tcpZ = RequireOption(node.GetDouble("tcpOffsetZ", 0), "tcpOffsetZ");
        var calibrationAsset = node.GetString("calibrationAsset", "").Trim();
        var calibrationVersion = node.GetString("calibrationVersion", "").Trim();
        if ((calibrationAsset.Length == 0) != (calibrationVersion.Length == 0))
            throw new InvalidOperationException("coordinate.transformCoordinatePose.calibrationAssetIncomplete: calibrationAsset and calibrationVersion must be provided together so robot targets cannot silently ignore calibration version.");
        var calibrationStatus = calibrationAsset.Length == 0 ? "unbound" : "bound";
        return new RobotOptions(baseFrame, toolFrame, robot, guidanceMode, tcpX, tcpY, tcpZ, calibrationAsset, calibrationVersion, calibrationStatus,
            node.GetBool("enforceWorkspace", false),
            RequireOption(node.GetDouble("workspaceMinX", 0), "workspaceMinX"), RequireOption(node.GetDouble("workspaceMaxX", 0), "workspaceMaxX"),
            RequireOption(node.GetDouble("workspaceMinY", 0), "workspaceMinY"), RequireOption(node.GetDouble("workspaceMaxY", 0), "workspaceMaxY"),
            RequireOption(node.GetDouble("workspaceMinZ", 0), "workspaceMinZ"), RequireOption(node.GetDouble("workspaceMaxZ", 0), "workspaceMaxZ"));
    }

    private static double RequireOption(double value, string name)
    {
        if (!double.IsFinite(value) || Math.Abs(value) > 1e9)
            throw new InvalidOperationException($"coordinate.transformCoordinatePose {name} must be finite and within +/-1e9.");
        return value;
    }

    private static (string Path, string PathNodesJson, int HopCount, bool ResolvedFromTree) ResolvePath(NodeExecutionContext context, string sourceFrame, string targetFrame)
    {
        if (context.TryGetValue("tree", out var treeValue))
        {
            var tree = treeValue.Require<VisionFrameTree2D>("tree");
            VisionFrameResolveResult resolved;
            try { resolved = tree.Resolve(sourceFrame, targetFrame); }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException($"coordinate.transformCoordinatePose no path from '{sourceFrame}' to '{targetFrame}' in the connected frame tree: {ex.Message}", ex);
            }
            var nodes = resolved.Path.ToArray();
            return (string.Join(" -> ", nodes), JsonSerializer.Serialize(nodes), Math.Max(0, nodes.Length - 1), true);
        }
        var direct = sourceFrame.Equals(targetFrame, StringComparison.OrdinalIgnoreCase) ? new[] { sourceFrame } : new[] { sourceFrame, targetFrame };
        return (string.Join(" -> ", direct), JsonSerializer.Serialize(direct), direct.Length - 1, false);
    }

    private static (string BaseFrame, string ToolFrame) ResolveRobotFrames(RobotOptions options, string targetFrame, string sourceFrame)
    {
        var baseFrame = options.BaseFrameParameter.Length == 0 ? targetFrame : CoordinateValidation.RequireFrame(options.BaseFrameParameter, "baseFrame");
        if (!baseFrame.Equals(targetFrame, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"coordinate.transformCoordinatePose.baseFrameMismatch: configured baseFrame '{baseFrame}' does not match transformed pose frame '{targetFrame}'.");
        var toolFrame = options.ToolFrameParameter.Length == 0 ? CoordinateValidation.RequireFrame(sourceFrame, "transform.sourceFrame") : CoordinateValidation.RequireFrame(options.ToolFrameParameter, "toolFrame");
        return (baseFrame, toolFrame);
    }

    private static (bool Checked, bool Valid, string BoundsJson) ValidateWorkspace(RobotOptions options, double x, double y, double? z, bool includeZ, string unit)
    {
        if (!options.EnforceWorkspace) return (false, true, string.Empty);
        if (options.WorkspaceMinX >= options.WorkspaceMaxX || options.WorkspaceMinY >= options.WorkspaceMaxY || (includeZ && options.WorkspaceMinZ >= options.WorkspaceMaxZ))
            throw new InvalidOperationException($"coordinate.transformCoordinatePose.invalidWorkspace: workspace bounds must have min < max for each enforced axis (X=[{options.WorkspaceMinX},{options.WorkspaceMaxX}], Y=[{options.WorkspaceMinY},{options.WorkspaceMaxY}]{(includeZ ? $", Z=[{options.WorkspaceMinZ},{options.WorkspaceMaxZ}]" : "")}).");
        var valid = x >= options.WorkspaceMinX && x <= options.WorkspaceMaxX && y >= options.WorkspaceMinY && y <= options.WorkspaceMaxY;
        if (includeZ && z is { } zv) valid &= zv >= options.WorkspaceMinZ && zv <= options.WorkspaceMaxZ;
        var boundsJson = includeZ
            ? JsonSerializer.Serialize(new { minX = options.WorkspaceMinX, maxX = options.WorkspaceMaxX, minY = options.WorkspaceMinY, maxY = options.WorkspaceMaxY, minZ = options.WorkspaceMinZ, maxZ = options.WorkspaceMaxZ, unit })
            : JsonSerializer.Serialize(new { minX = options.WorkspaceMinX, maxX = options.WorkspaceMaxX, minY = options.WorkspaceMinY, maxY = options.WorkspaceMaxY, unit });
        if (!valid)
            throw new InvalidOperationException($"coordinate.transformCoordinatePose.workspaceOutOfBounds: robot TCP target ({x:0.###}, {y:0.###}{(includeZ && z is { } zz ? $", {zz:0.###}" : "")}) {unit} is outside X=[{options.WorkspaceMinX},{options.WorkspaceMaxX}], Y=[{options.WorkspaceMinY},{options.WorkspaceMaxY}]{(includeZ ? $", Z=[{options.WorkspaceMinZ},{options.WorkspaceMaxZ}]" : "")}.");
        return (true, true, boundsJson);
    }

    private static double Determinant3x3(ImmutableArray<double> m) =>
        m[0] * (m[5] * m[10] - m[6] * m[9]) - m[1] * (m[4] * m[10] - m[6] * m[8]) + m[2] * (m[4] * m[9] - m[5] * m[8]);

    private static Rigid3DValidation ValidateRigidTransform3D(VisionTransform3D transform)
    {
        CoordinateValidation.RequireFrame(transform.SourceFrame, "transform3D.sourceFrame");
        CoordinateValidation.RequireFrame(transform.TargetFrame, "transform3D.targetFrame");
        CoordinateValidation.RequireUnit(transform.Unit, "transform3D.unit", "mm", "cm", "m");
        if (transform.Matrix is not { Length: 16 } || transform.Matrix.Any(x => !double.IsFinite(x) || Math.Abs(x) > 1e9))
            throw new InvalidOperationException("coordinate.transformCoordinatePose.matrixInvalid: transform3D.matrix must be a finite row-major 4x4 matrix.");
        var matrix = transform.Matrix;
        var violations = new List<string>();
        var residuals = new[] { matrix[12], matrix[13], matrix[14], matrix[15] - 1 };
        var homogeneousMax = residuals.Max(Math.Abs);
        for (var i = 0; i < residuals.Length; i++)
            if (Math.Abs(residuals[i]) > 1e-6) violations.Add($"homogeneous[{i}] residual={residuals[i]:0.####}");
        var orthogonalityMax = 0d;
        for (var r = 0; r < 3; r++)
        for (var c = 0; c < 3; c++)
        {
            var dot = 0d;
            for (var k = 0; k < 3; k++) dot += matrix[k * 4 + r] * matrix[k * 4 + c];
            var residual = Math.Abs(dot - (r == c ? 1 : 0));
            orthogonalityMax = Math.Max(orthogonalityMax, residual);
            if (residual > 1e-3) violations.Add($"orthogonality[{r},{c}] residual={dot - (r == c ? 1 : 0):0.####}");
        }
        var determinant = Determinant3x3(matrix);
        if (Math.Abs(determinant - 1) > 1e-3) violations.Add($"rotation determinant={determinant:0.####} (expected +1)");
        if (violations.Count > 0)
            throw new InvalidOperationException($"coordinate.transformCoordinatePose.rigidTransform: matrix is not a rigid transform: {string.Join("; ", violations)}.");
        return new Rigid3DValidation(Math.Round(homogeneousMax, 9), Math.Round(orthogonalityMax, 9), Math.Round(determinant, 9), Math.Max(homogeneousMax, orthogonalityMax));
    }
}
