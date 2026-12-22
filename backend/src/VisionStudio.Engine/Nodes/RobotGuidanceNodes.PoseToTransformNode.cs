using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VisionStudio.Engine.Robot;
namespace VisionStudio.Engine.Nodes;
public sealed class PoseToTransformNode : IVisionNodeExecutor
{
    public string Type => "coordinate.poseToTransform";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        return CoordinateNodeDiagnostics.Guard(Type, () => ExecuteCore(context, node, cancellationToken));
    }

    private ValueTask<NodeExecutorResult> ExecuteCore(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
var pose=CoordinateValidation.RequireFinitePose(context.Require<VisionCoordinatePose2D>("pose"),"pose");
        CoordinateValidation.RequireMagnitude(pose.X,"pose.x",1e12);
        CoordinateValidation.RequireMagnitude(pose.Y,"pose.y",1e12);
        var sourceFrame=CoordinateValidation.RequireFrame(node.GetString("sourceFrame","Tool"),"sourceFrame");
        if (sourceFrame.Equals(pose.Frame,StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("coordinate.poseToTransform sourceFrame must differ from the pose frame.");
        var frameValidation = "unverified";
        if (context.TryGetValue("tree", out var treeValue))
        {
            var tree = treeValue.Require<VisionFrameTree2D>("tree");
            var known = tree.Transforms
                .SelectMany(transform => new[] { transform.SourceFrame, transform.TargetFrame })
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var unknown = new[] { sourceFrame, pose.Frame }
                .Where(name => !known.Contains(name, StringComparer.OrdinalIgnoreCase))
                .ToArray();
            if (unknown.Length > 0)
                throw new InvalidOperationException(
                    $"coordinate.poseToTransform unknown frame(s): {string.Join(",", unknown)}. Known frames: {string.Join(",", known)}.");
            frameValidation = "verified";
        }
        var transform=VisionTransform2DMath.Rigid(sourceFrame,pose.Frame,pose.Unit,pose.X,pose.Y,pose.ThetaDeg); var det=CoordinateValidation.ValidateTransform(transform,"pose transform");
        var diag=CoordinateValidation.Diagnostics(Type,("x",pose.X),("y",pose.Y),("thetaDeg",pose.ThetaDeg),("determinant",det),("sourceFrame",sourceFrame),("targetFrame",pose.Frame),("unit",pose.Unit),("frameValidation",frameValidation),("direction",$"{sourceFrame} -> {pose.Frame}"),("semantics","pose is expressed in its parent target frame"),("unitContract","pose unit reused without conversion"));
        var envelope = new CoordinateEnvelope
        {
            Valid = pose.Valid, SourceFrame = sourceFrame, TargetFrame = pose.Frame, Unit = pose.Unit,
            TransformPath = $"{sourceFrame} -> {pose.Frame}", ConditionNumber = CoordinateValidation.ConditionNumber(transform),
            Warnings = CoordinateWarnings.Collect((frameValidation == "unverified", CoordinateWarnings.UnverifiedFrame),
                (!pose.Valid, CoordinateWarnings.InvalidCoordinate))
        };
        return ValueTask.FromResult(CoordinateNodeDiagnostics.Finish(Type, new NodeExecutorResult(new Dictionary<string,VisionValue>{{"transform",VisionValue.Transform(transform)},{"x",VisionValue.Double(pose.X)},{"y",VisionValue.Double(pose.Y)},{"thetaDeg",VisionValue.Double(pose.ThetaDeg)},{"sourceFrame",VisionValue.String(sourceFrame)},{"targetFrame",VisionValue.String(pose.Frame)},{"unit",VisionValue.String(pose.Unit)},{"frameValidation",VisionValue.String(frameValidation)},{"diagnostics",VisionValue.String(diag)}},new Dictionary<string,object?>{{"transform",$"{sourceFrame} -> {pose.Frame}"},{"x",pose.X},{"y",pose.Y},{"angleDeg",pose.ThetaDeg},{"unit",pose.Unit},{"frameValidation",frameValidation},{"diagnostics",diag}}), envelope));
    }
}
