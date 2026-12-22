using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VisionStudio.Engine.Robot;
namespace VisionStudio.Engine.Nodes;
public sealed class TransformCoordinatePointNode : IVisionNodeExecutor
{
    public string Type => "coordinate.transformCoordinatePoint";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        return CoordinateNodeDiagnostics.Guard(Type, () => ExecuteCore(context, node, cancellationToken));
    }

    private ValueTask<NodeExecutorResult> ExecuteCore(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
var point = CoordinateValidation.RequireFinitePoint(context.Require<VisionCoordinatePoint2D>("point"), "point");
        CoordinateValidation.RequireFrame(point.Frame, "point.frame");
        CoordinateValidation.RequireUnit(point.Unit, "point.unit");
        var transform = context.Require<VisionTransform2D>("transform");
        var det = CoordinateValidation.ValidateTransform(transform, "transform");
        var singularityThreshold = CoordinateValidation.SingularityThreshold(transform);
        if (Math.Abs(det) < singularityThreshold)
            throw new InvalidOperationException(
                $"coordinate.transformCoordinatePoint rejects a near-degenerate transform: |det|={Math.Abs(det):0.####e0} < threshold {singularityThreshold:0.####e0}.");
        var conditionNumber = CoordinateValidation.ConditionNumber(transform);
        if (!double.IsFinite(conditionNumber) || conditionNumber > 1e12)
            throw new InvalidOperationException(
                $"coordinate.transformCoordinatePoint condition number {conditionNumber:0.####e0} exceeds 1e12; frame/unit scaling is not numerically stable.");
        CoordinateValidation.RequireFrameUnitMatch(point.Frame,point.Unit,transform.SourceFrame,transform.SourceUnit,"coordinate.transformCoordinatePoint");
        // VisionTransform2DMath.Apply preserves timestamp/valid/z and propagates uncertainty through the Jacobian.
        var transformedPoint = VisionTransform2DMath.Apply(transform, point);
        CoordinateValidation.RequireFinitePoint(transformedPoint, "transformed point");
        CoordinateValidation.RequireMagnitude(transformedPoint.X,"transformed point.x",1e12); CoordinateValidation.RequireMagnitude(transformedPoint.Y,"transformed point.y",1e12);
        CoordinateValidation.RequireFrame(transformedPoint.Frame, "transformed.frame");
        CoordinateValidation.RequireUnit(transformedPoint.Unit, "transformed.unit");
        var diag = CoordinateValidation.Diagnostics(Type,
            ("inputX", point.X), ("inputY", point.Y), ("sourceFrame", point.Frame),
            ("outputX", transformedPoint.X), ("outputY", transformedPoint.Y), ("determinant", det),
            ("singularityThreshold", singularityThreshold), ("conditionNumber", conditionNumber),
            ("targetFrame", transformedPoint.Frame), ("unit", transformedPoint.Unit),
            ("timestamp", transformedPoint.Timestamp?.ToString("o") ?? ""), ("valid", transformedPoint.Valid),
            ("uncertaintyPropagated", point.Uncertainty is not null));
        var envelope = new CoordinateEnvelope
        {
            Valid = transformedPoint.Valid, SourceFrame = point.Frame, TargetFrame = transformedPoint.Frame, Unit = transformedPoint.Unit,
            TransformPath = $"{point.Frame} -> {transformedPoint.Frame}", ConditionNumber = conditionNumber,
            Warnings = CoordinateWarnings.Collect((!transformedPoint.Valid, CoordinateWarnings.InvalidCoordinate),
                (CoordinateValidation.MatrixType(transform) != "rigid", CoordinateWarnings.NonRigidTransform))
        };
        return ValueTask.FromResult(CoordinateNodeDiagnostics.Finish(Type,
            new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["point"] = VisionValue.CoordinatePoint(transformedPoint),
                ["x"] = VisionValue.Double(transformedPoint.X),
                ["y"] = VisionValue.Double(transformedPoint.Y),
                ["frame"] = VisionValue.String(transformedPoint.Frame),
                ["unit"] = VisionValue.String(transformedPoint.Unit),
                ["sourceFrame"] = VisionValue.String(point.Frame),
                ["determinant"] = VisionValue.Double(det),
                ["conditionNumber"] = VisionValue.Double(conditionNumber),
                ["coordinateJson"] = VisionValue.String(transformedPoint.ToUnified().ToJson()),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["point"] = $"({transformedPoint.X:0.###},{transformedPoint.Y:0.###}) {transformedPoint.Unit}",
                ["frame"] = transformedPoint.Frame,
                ["sourceFrame"] = point.Frame,
                ["determinant"] = det,
                ["conditionNumber"] = conditionNumber,
                ["coordinateJson"] = transformedPoint.ToUnified().ToJson(),
                ["diagnostics"] = diag
            }), envelope));
    }
}
