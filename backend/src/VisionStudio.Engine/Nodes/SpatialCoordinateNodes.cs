using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

public sealed class CoordinatePoint3DNode : IVisionNodeExecutor
{
    public string Type => "coordinate.point3D";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var x = ReadNumber("x", 0);
        var y = ReadNumber("y", 0);
        var z = ReadNumber("z", 0);
        var frame = CoordinateValidation.RequireFrame(node.GetString("frame", "Workpiece"), "frame");
        if (string.IsNullOrWhiteSpace(frame))
            throw new InvalidOperationException("coordinate.point3D frame must be a non-empty name.");
        var unit = CoordinateValidation.RequireUnit(node.GetString("unit", "mm"), "unit", "mm", "cm", "m");
        CoordinateValidation.RequireFrameAndUnitConsistent(frame, unit, Type);
        var frameValidation = "unverified";
        if (context.TryGetValue("tree", out var treeValue))
        {
            var tree = treeValue.Require<VisionFrameTree2D>("tree");
            var known = tree.Transforms
                .SelectMany(transform => new[] { transform.SourceFrame, transform.TargetFrame })
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (!known.Any(name => name.Equals(frame, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(
                    $"coordinate.point3D frame '{frame}' is not in the connected frame tree. Known frames: {string.Join(", ", known)}.");
            frameValidation = "verified";
        }
        if (frameValidation == "unverified" && node.GetBool("requireVerifiedFrame", false))
            throw new InvalidOperationException(
                $"coordinate.point3D frame '{frame}' is unverified because no frame tree is connected; connect a tree or disable requireVerifiedFrame.");
        var metadata = CoordinateLiteral.ReadMetadata(node, frame, unit, Type);
        var point = new VisionCoordinatePoint3D(x, y, z, frame, unit,
            metadata.Timestamp, metadata.Valid, metadata.Uncertainty);
        var xyMagnitude = double.Hypot(x, y);
        var magnitude = double.Hypot(xyMagnitude, z);
        if (!double.IsFinite(magnitude) || !double.IsFinite(xyMagnitude))
            throw new InvalidOperationException("coordinate.point3D magnitude must be finite.");
        var azimuthDefined = !(x == 0 && y == 0);
        var azimuthDeg = azimuthDefined ? VisionTransform2D.NormalizeAngleDeg(Math.Atan2(y, x) * 180 / Math.PI) : 0;
        var elevationDeg = Math.Atan2(z, xyMagnitude) * 180 / Math.PI;
        var isOrigin = Math.Abs(x) < 1e-15 && Math.Abs(y) < 1e-15 && Math.Abs(z) < 1e-15;
        var diagnostics = CoordinateValidation.Diagnostics(Type,
            ("x", x), ("y", y), ("z", z), ("magnitude", magnitude), ("xyMagnitude", xyMagnitude),
            ("azimuthDeg", azimuthDeg), ("elevationDeg", elevationDeg),
            ("isOrigin", isOrigin), ("frame", frame), ("unit", unit), ("azimuthDefined",azimuthDefined),
            ("frameValidation", frameValidation),
            ("timestamp", point.Timestamp?.ToString("o") ?? ""), ("valid", point.Valid),
            ("sigmaX", point.Uncertainty?.SigmaX ?? 0), ("sigmaY", point.Uncertainty?.SigmaY ?? 0), ("sigmaZ", point.Uncertainty?.SigmaZ ?? 0),
            ("frameContractDefined", metadata.FrameContract is not null),
            ("azimuthConvention","atan2(Y,X), +X=0, CCW positive, (-180,180]; 0 when XY projection is zero"),
            ("elevationConvention","atan2(Z,hypot(X,Y)), [-90,90]"),("sources",CoordinateLiteral.Sources(context,"x","y","z")));
        var coordinateJson = point.ToUnified().ToJson();
        var frameContractJson = metadata.FrameContract?.ToJson() ?? "";
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["point"] = VisionValue.CoordinatePoint3D(point), ["x"] = VisionValue.Double(x),
                ["y"] = VisionValue.Double(y), ["z"] = VisionValue.Double(z),
                ["magnitude"] = VisionValue.Double(magnitude),
                ["xyMagnitude"] = VisionValue.Double(xyMagnitude),
                ["azimuthDeg"] = VisionValue.Double(azimuthDeg), ["azimuthDefined"] = VisionValue.Boolean(azimuthDefined),
                ["elevationDeg"] = VisionValue.Double(elevationDeg),
                ["frame"] = VisionValue.String(frame), ["unit"] = VisionValue.String(unit),
                ["frameValidation"] = VisionValue.String(frameValidation),
                ["coordinateJson"] = VisionValue.String(coordinateJson), ["frameContractJson"] = VisionValue.String(frameContractJson),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>
            {
                ["point"] = point, ["magnitude"] = magnitude, ["xyMagnitude"] = xyMagnitude,
                ["azimuthDeg"] = azimuthDeg, ["elevationDeg"] = elevationDeg, ["isOrigin"] = isOrigin,
                ["frame"] = frame, ["unit"] = unit, ["frameValidation"] = frameValidation,
                ["coordinateJson"] = coordinateJson, ["frameContractJson"] = frameContractJson, ["diagnostics"] = diagnostics
            }));

        double ReadNumber(string name, double fallback)
        {
            var value = context.TryGetValue(name, out _) ? context.RequireNumber(name) : node.GetDouble(name, fallback);
            if (!double.IsFinite(value) || Math.Abs(value) > 1e9)
                throw new InvalidOperationException($"{name} must be finite and within +/-1e9.");
            return value;
        }
    }
}

public sealed class TransformCoordinatePoint3DNode : IVisionNodeExecutor
{
    public string Type => "coordinate.transformPoint3D";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var point = context.Require<VisionCoordinatePoint3D>("point");
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y) || !double.IsFinite(point.Z))
            throw new InvalidOperationException("point coordinates must be finite.");
        var sourceFrame = CoordinateValidation.RequireFrame(point.Frame, "point.frame");
        var sourceUnit = CoordinateValidation.RequireUnit(point.Unit, "point.unit", "mm", "cm", "m");
        var transform = context.Require<VisionTransform3D>("transform");
        var rigid = ValidateTransform(transform);
        if (!sourceFrame.Equals(transform.SourceFrame, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"coordinate.transformPoint3D.frameMismatch: point is in '{sourceFrame}', transform expects '{transform.SourceFrame}'.");
        if (!sourceUnit.Equals(transform.Unit, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"coordinate.transformPoint3D.unitMismatch: point uses '{sourceUnit}', transform expects '{transform.Unit}'. Convert the point before applying this transform.");

        var m = transform.Matrix;
        var x = m[0] * point.X + m[1] * point.Y + m[2] * point.Z + m[3];
        var y = m[4] * point.X + m[5] * point.Y + m[6] * point.Z + m[7];
        var z = m[8] * point.X + m[9] * point.Y + m[10] * point.Z + m[11];
        if (new[] { x, y, z }.Any(value => !double.IsFinite(value) || Math.Abs(value) > 1e12))
            throw new InvalidOperationException("coordinate.transformPoint3D.rangeExceeded: transformed coordinates are non-finite or beyond +/-1e12.");
        // Rigid 4x4 transform: translation does not change uncertainty and rotation preserves the
        // magnitude of per-axis sigma, so carrying them over is exact in norm (correlation is not modeled).
        var result = new VisionCoordinatePoint3D(x, y, z, transform.TargetFrame, transform.Unit,
            point.Timestamp, point.Valid, point.Uncertainty);
        var sourceImageId = (context.TryGetValue("sourceImageId", out var sourceValue)
            ? sourceValue.Require<string>("sourceImageId")
            : node.GetString("sourceImageId", "unattributed")).Trim();
        var diagnostics = CoordinateValidation.Diagnostics(Type, ("sourceFrame", sourceFrame), ("targetFrame", transform.TargetFrame),
            ("sourceUnit", sourceUnit), ("unit", transform.Unit), ("x", x), ("y", y), ("z", z),
            ("transformId",node.Id),("sourceImageId",sourceImageId),("rigidValidation",rigid),
            ("timestamp", point.Timestamp?.ToString("o") ?? ""), ("valid", point.Valid),
            ("convention","row-major 4x4; column vectors p'=M*p; active rotation; translation in target unit"));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["point"] = VisionValue.CoordinatePoint3D(result), ["x"] = VisionValue.Double(x),
                ["y"] = VisionValue.Double(y), ["z"] = VisionValue.Double(z),
                ["frame"] = VisionValue.String(transform.TargetFrame), ["unit"] = VisionValue.String(transform.Unit),
                ["transformId"] = VisionValue.String(node.Id), ["coordinateJson"] = VisionValue.String(result.ToUnified().ToJson()),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?> { ["point"] = result, ["transformId"] = node.Id, ["coordinateJson"] = result.ToUnified().ToJson(), ["diagnostics"] = diagnostics }));
    }

    private static object ValidateTransform(VisionTransform3D transform)
    {
        CoordinateValidation.RequireFrame(transform.SourceFrame, "transform.sourceFrame");
        CoordinateValidation.RequireFrame(transform.TargetFrame, "transform.targetFrame");
        CoordinateValidation.RequireUnit(transform.Unit, "transform.unit", "mm", "cm", "m");
        if (transform.Matrix is not { Length: 16 } || transform.Matrix.Any(x => !double.IsFinite(x) || Math.Abs(x) > 1e9))
            throw new InvalidOperationException("coordinate.transformPoint3D.matrixInvalid: transform.matrix must be a finite row-major 4x4 matrix.");
        var matrix = transform.Matrix;
        var violations = new List<string>();
        var residuals = new[] { matrix[12], matrix[13], matrix[14], matrix[15] - 1 };
        var homogeneousMax = residuals.Max(value => Math.Abs(value));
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
        var determinant = matrix[0] * (matrix[5] * matrix[10] - matrix[6] * matrix[9])
            - matrix[1] * (matrix[4] * matrix[10] - matrix[6] * matrix[8])
            + matrix[2] * (matrix[4] * matrix[9] - matrix[5] * matrix[8]);
        if (Math.Abs(determinant - 1) > 1e-3) violations.Add($"rotation determinant={determinant:0.####} (expected +1)");
        if (violations.Count > 0)
            throw new InvalidOperationException(
                $"coordinate.transformPoint3D.rigidTransform: matrix is not a rigid transform: {string.Join("; ", violations)}.");
        return new
        {
            homogeneousMaxResidual = Math.Round(homogeneousMax, 9),
            orthogonalityMaxResidual = Math.Round(orthogonalityMax, 9),
            determinant = Math.Round(determinant, 9)
        };
    }
}
