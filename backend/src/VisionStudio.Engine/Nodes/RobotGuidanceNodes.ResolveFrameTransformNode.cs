using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VisionStudio.Engine.Robot;
namespace VisionStudio.Engine.Nodes;
public sealed class ResolveFrameTransformNode : IVisionNodeExecutor
{
    public string Type => "coordinate.frameResolve";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        return CoordinateNodeDiagnostics.Guard(Type, () => ExecuteCore(context, node, cancellationToken));
    }

    private ValueTask<NodeExecutorResult> ExecuteCore(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
var tree=context.Require<VisionFrameTree2D>("tree");
        var source=CoordinateValidation.RequireFrame(node.GetString("sourceFrame","Workpiece"),"sourceFrame");
        var target=CoordinateValidation.RequireFrame(node.GetString("targetFrame","RobotBase"),"targetFrame");
        var frames=tree.Transforms.SelectMany(x=>new[]{x.SourceFrame,x.TargetFrame}).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x=>x,StringComparer.OrdinalIgnoreCase).ToArray();
        var unknown=new[]{source,target}.Where(name=>!frames.Contains(name,StringComparer.OrdinalIgnoreCase)).ToArray();
        if(unknown.Length>0) throw new InvalidOperationException($"coordinate.frameResolve unknown frame(s): {string.Join(",",unknown)}. Available frames: {string.Join(",",frames)}.");
        VisionFrameResolveResult result;
        try { result=tree.Resolve(source,target); }
        catch (InvalidOperationException ex) { throw new InvalidOperationException($"coordinate.frameResolve no path from '{source}' to '{target}'. Available frames: {string.Join(",",frames)}.",ex); }
        var det=CoordinateValidation.ValidateTransform(result.Transform,"resolved transform");
        var path=string.Join(" -> ",result.Path);
        var diag=CoordinateValidation.Diagnostics(Type,("hopCount",Math.Max(0,result.Path.Count-1)),("determinant",det),("path",path),("candidatePaths",result.CandidatePaths),("selectionRule","lexicographically smallest equal-length path"),("unit",result.Transform.TargetUnit));
        var envelope = new CoordinateEnvelope
        {
            SourceFrame = source, TargetFrame = target, Unit = result.Transform.TargetUnit, TransformPath = path,
            ConditionNumber = CoordinateValidation.ConditionNumber(result.Transform),
            Warnings = CoordinateWarnings.Collect((CoordinateValidation.MatrixType(result.Transform) != "rigid", CoordinateWarnings.NonRigidTransform))
        };
        return ValueTask.FromResult(CoordinateNodeDiagnostics.Finish(Type, new NodeExecutorResult(new Dictionary<string,VisionValue>{{"transform",VisionValue.Transform(result.Transform)},{"path",VisionValue.String(path)},{"hopCount",VisionValue.Integer(Math.Max(0,result.Path.Count-1))},{"sourceFrame",VisionValue.String(source)},{"targetFrame",VisionValue.String(target)},{"diagnostics",VisionValue.String(diag)}},new Dictionary<string,object?>{{"path",path},{"sourceUnit",result.Transform.SourceUnit},{"targetUnit",result.Transform.TargetUnit},{"diagnostics",diag}}), envelope));
    }
}
