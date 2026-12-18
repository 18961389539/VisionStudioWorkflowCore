using System.Globalization;
using System.Text.Json;
using VisionStudio.Engine.Robot;
namespace VisionStudio.Engine.Nodes;
public sealed class ConstantTransformNode : IVisionNodeExecutor
{
    public string Type => "coordinate.transformConstant";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var source=CoordinateValidation.RequireFrame(node.GetString("sourceFrame","Workpiece"),"sourceFrame");
        var target=CoordinateValidation.RequireFrame(node.GetString("targetFrame","RobotBase"),"targetFrame");
        var unit=CoordinateValidation.RequireUnit(node.GetString("unit","mm"),"unit","px","mm","cm","m");
        var x=CoordinateValidation.RequireFinite(node.GetDouble("x",0),"x");
        var y=CoordinateValidation.RequireFinite(node.GetDouble("y",0),"y");
        var angle=CoordinateValidation.RequireFinite(node.GetDouble("angleDeg",0),"angleDeg");
        CoordinateValidation.RequireMagnitude(x,"x",1e12);
        CoordinateValidation.RequireMagnitude(y,"y",1e12);
        CoordinateValidation.RequireMagnitude(angle,"angleDeg",1e9);
        var normalizedAngle=VisionTransform2D.NormalizeAngleDeg(angle);
        var transform=VisionTransform2DMath.Rigid(source,target,unit,x,y,normalizedAngle);
        var det=CoordinateValidation.ValidateTransform(transform,"transformConstant");
        var diag=CoordinateValidation.Diagnostics(Type,("x",x),("y",y),("angleDeg",angle),("normalizedAngleDeg",normalizedAngle),("angleInterval","(-180,180]"),("determinant",det),("sourceFrame",source),("targetFrame",target),("unit",unit),("unitContract","same source and target unit; no unit conversion"));
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string,VisionValue>{{"transform",VisionValue.Transform(transform)},{"x",VisionValue.Double(x)},{"y",VisionValue.Double(y)},{"angleDeg",VisionValue.Double(normalizedAngle)},{"sourceFrame",VisionValue.String(source)},{"targetFrame",VisionValue.String(target)},{"unit",VisionValue.String(unit)},{"diagnostics",VisionValue.String(diag)}},new Dictionary<string,object?>{{"transform",$"{source} -> {target}"},{"x",x},{"y",y},{"angleDeg",normalizedAngle},{"unit",unit},{"diagnostics",diag}}));
    }
}
public sealed class InverseTransformNode : IVisionNodeExecutor
{
    public string Type => "coordinate.transformInverse";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var input = context.Require<VisionTransform2D>("transform");
        CoordinateValidation.RequireFrame(input.SourceFrame, "transform.sourceFrame");
        CoordinateValidation.RequireFrame(input.TargetFrame, "transform.targetFrame");
        CoordinateValidation.RequireUnit(input.SourceUnit, "transform.sourceUnit");
        CoordinateValidation.RequireUnit(input.TargetUnit, "transform.targetUnit");
        var det = CoordinateValidation.ValidateTransform(input, "transform");
        var threshold = CoordinateValidation.SingularityThreshold(input);
        if (Math.Abs(det) < threshold)
            throw new InvalidOperationException($"coordinate.transformInverse rejects a singular or ill-conditioned transform: determinant={det:0.####}, threshold={threshold:0.####}, matrix=[{string.Join(",",input.Matrix)}].");
        var condition = CoordinateValidation.ConditionNumber(input);
        if (!double.IsFinite(condition) || condition > 1e12)
            throw new InvalidOperationException($"coordinate.transformInverse condition number {condition} exceeds 1e12; determinant={det:0.####}, threshold={threshold:0.####}.");
        var output = VisionTransform2DMath.Inverse(input);
        var outDet = CoordinateValidation.ValidateTransform(output, "inverse transform");
        CoordinateValidation.RequireFrame(output.SourceFrame, "inverse.sourceFrame");
        CoordinateValidation.RequireFrame(output.TargetFrame, "inverse.targetFrame");
        var roundTrip = VisionTransform2DMath.Compose(input, output);
        var roundTripResidual = Math.Max(
            Math.Max(Math.Abs(roundTrip.H00 - 1), Math.Abs(roundTrip.H01)),
            Math.Max(Math.Max(Math.Abs(roundTrip.H10), Math.Abs(roundTrip.H11 - 1)),
                Math.Max(Math.Abs(roundTrip.H02), Math.Abs(roundTrip.H12))));
        if (!double.IsFinite(roundTripResidual))
            throw new InvalidOperationException("coordinate.transformInverse round-trip closure produced a non-finite residual.");
        var diag = CoordinateValidation.Diagnostics(Type,
            ("inputDeterminant", det), ("outputDeterminant", outDet),
            ("sourceFrame", output.SourceFrame), ("targetFrame", output.TargetFrame),
            ("unit", output.TargetUnit), ("inputSourceFrame", input.SourceFrame), ("inputTargetFrame", input.TargetFrame),
            ("singularityThreshold", threshold), ("conditionNumber", condition), ("matrixType", CoordinateValidation.MatrixType(input)),
            ("roundTripResidual", roundTripResidual), ("inputMatrix", input.Matrix), ("outputMatrix", output.Matrix),
            ("convention", "column vectors; active rotation"), ("matrix", input.Matrix));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["transform"] = VisionValue.Transform(output),
                ["sourceFrame"] = VisionValue.String(output.SourceFrame),
                ["targetFrame"] = VisionValue.String(output.TargetFrame),
                ["determinant"] = VisionValue.Double(outDet),
                ["inputDeterminant"] = VisionValue.Double(det),
                ["roundTripResidual"] = VisionValue.Double(roundTripResidual),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["transform"] = $"{output.SourceFrame} -> {output.TargetFrame}",
                ["determinant"] = outDet,
                ["inputDeterminant"] = det,
                ["roundTripResidual"] = roundTripResidual,
                ["diagnostics"] = diag
            }));
    }
}
public sealed class ComposeTransformNode : IVisionNodeExecutor
{
    public string Type => "coordinate.transformCompose";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        cancellationToken.ThrowIfCancellationRequested();
        if (context is null) throw new ArgumentNullException(nameof(context));

var a=context.Require<VisionTransform2D>("transformA"); var b=context.Require<VisionTransform2D>("transformB");
        var detA=CoordinateValidation.ValidateTransform(a,"transformA"); var detB=CoordinateValidation.ValidateTransform(b,"transformB");
        var order=node.GetString("order","outerInner").Trim().ToLowerInvariant();
        if (order is not ("outerinner" or "innerouter")) throw new InvalidOperationException("coordinate.transformCompose order must be outerInner or innerOuter.");
        var expectedIntermediate=order=="outerinner"?b.SourceFrame:a.SourceFrame;
        var actualIntermediate=order=="outerinner"?a.TargetFrame:b.TargetFrame;
        try { VisionTransform2DMath.RequireFrameUnitMatch(actualIntermediate,order=="outerinner"?a.TargetUnit:b.TargetUnit,expectedIntermediate,order=="outerinner"?b.SourceUnit:a.SourceUnit,"compose intermediate"); }
        catch (InvalidOperationException ex) { throw new InvalidOperationException($"coordinate.transformCompose order={order}: A={a.SourceFrame}->{a.TargetFrame}, B={b.SourceFrame}->{b.TargetFrame}; expected intermediate='{expectedIntermediate}', actual='{actualIntermediate}'. {ex.Message}",ex); }
        var output=order switch
        {
            "outerinner" => VisionTransform2DMath.Compose(a,b),
            _ => VisionTransform2DMath.Compose(b,a)
        };
        var det=CoordinateValidation.ValidateTransform(output,"composed transform");
        var conditionA=CoordinateValidation.ConditionNumber(a); var conditionB=CoordinateValidation.ConditionNumber(b);
        var condition=CoordinateValidation.ConditionNumber(output);
        var diag=CoordinateValidation.Diagnostics(Type,("determinant",det),("inputDeterminantA",detA),("inputDeterminantB",detB),("order",order),("sourceFrame",output.SourceFrame),("viaFrame",actualIntermediate),("targetFrame",output.TargetFrame),("unit",output.TargetUnit),("conditionNumber",condition),("conditionNumberA",conditionA),("conditionNumberB",conditionB),("matrixA",a.Matrix),("matrixB",b.Matrix),("matrix",output.Matrix));
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string,VisionValue>{{"transform",VisionValue.Transform(output)},{"sourceFrame",VisionValue.String(output.SourceFrame)},{"targetFrame",VisionValue.String(output.TargetFrame)},{"viaFrame",VisionValue.String(actualIntermediate)},{"determinant",VisionValue.Double(det)},{"conditionNumber",VisionValue.Double(condition)},{"diagnostics",VisionValue.String(diag)}},new Dictionary<string,object?>{{"transform",$"{output.SourceFrame} -> {output.TargetFrame}"},{"via",actualIntermediate},{"conditionNumber",condition},{"diagnostics",diag}}));
    }
}
public sealed class FrameTreeNode : IVisionNodeExecutor
{
    public string Type => "coordinate.frameTree";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        cancellationToken.ThrowIfCancellationRequested();
        if (context is null) throw new ArgumentNullException(nameof(context));

List<FrameTransformDefinition> defs;
        var schemaVersion=1;
        try
        {
            var transformsJson=node.GetString("transformsJson","[]");
            using var document=JsonDocument.Parse(transformsJson);
            JsonElement array;
            if (document.RootElement.ValueKind==JsonValueKind.Array) array=document.RootElement;
            else if (document.RootElement.ValueKind==JsonValueKind.Object && document.RootElement.TryGetProperty("schemaVersion",out var version))
            {
                if (!version.TryGetInt32(out schemaVersion) || schemaVersion!=1 || !document.RootElement.TryGetProperty("transforms",out array) || array.ValueKind!=JsonValueKind.Array)
                    throw new InvalidOperationException("coordinate.frameTree expects schemaVersion=1 and a transforms array.");
            }
            else throw new InvalidOperationException("coordinate.frameTree expects {schemaVersion:1,transforms:[...]} (legacy bare arrays are accepted).");
            defs=[];
            for (var i=0;i<array.GetArrayLength();i++)
            {
                var edge=array[i];
                var location=GetArrayElementLocation(transformsJson,i);
                if (edge.ValueKind!=JsonValueKind.Object) throw new InvalidOperationException($"transformsJson edge {i}: expected object at line {location.Line}, position {location.Position}.");
                try { defs.Add(edge.Deserialize<FrameTransformDefinition>(new JsonSerializerOptions{PropertyNameCaseInsensitive=true}) ?? throw new InvalidOperationException("null edge")); }
                catch (JsonException ex) { throw new InvalidOperationException($"transformsJson edge {i} ({string.Join(",",edge.EnumerateObject().Select(p=>p.Name))}): {ex.Message}; JSON line {ex.LineNumber}, position {ex.BytePositionInLine}.",ex); }
                catch (InvalidOperationException ex) { throw new InvalidOperationException($"transformsJson edge {i}: {ex.Message}",ex); }
                foreach (var field in new[]{"sourceFrame","targetFrame","unit","x","y","angleDeg"})
                    if (!edge.TryGetProperty(field,out _)) throw new InvalidOperationException($"transformsJson edge {i}: missing field '{field}' at line {location.Line}, position {location.Position}.");
            }
        }
        catch (JsonException ex) { throw new InvalidOperationException($"coordinate.frameTree transformsJson syntax error at line {ex.LineNumber}, position {ex.BytePositionInLine}: {ex.Message}"); }
        if (defs.Count==0) throw new InvalidOperationException("coordinate.frameTree requires at least one transform in transformsJson.");
        if (defs.Count>256) throw new InvalidOperationException("coordinate.frameTree accepts at most 256 transforms.");
        foreach (var d in defs) { CoordinateValidation.RequireFrame(d.SourceFrame,"transformsJson.sourceFrame"); CoordinateValidation.RequireFrame(d.TargetFrame,"transformsJson.targetFrame"); CoordinateValidation.RequireUnit(d.Unit,"transformsJson.unit","px","mm","cm","m"); CoordinateValidation.RequireFinite(d.X,"transformsJson.x"); CoordinateValidation.RequireFinite(d.Y,"transformsJson.y"); CoordinateValidation.RequireFinite(d.AngleDeg,"transformsJson.angleDeg"); }
        var edges=new Dictionary<string,(FrameTransformDefinition Definition,int Index)>(StringComparer.OrdinalIgnoreCase);
        for(var i=0;i<defs.Count;i++)
        {
            var d=defs[i]; var key=$"{d.SourceFrame}->{d.TargetFrame}";
            if(edges.TryGetValue(key,out var existing))
            {
                var same=existing.Definition.Unit.Equals(d.Unit,StringComparison.OrdinalIgnoreCase)&&existing.Definition.X.Equals(d.X)&&existing.Definition.Y.Equals(d.Y)&&VisionTransform2D.NormalizeAngleDeg(existing.Definition.AngleDeg).Equals(VisionTransform2D.NormalizeAngleDeg(d.AngleDeg));
                if(!same) throw new InvalidOperationException($"coordinate.frameTree conflicting duplicate edge {d.SourceFrame}->{d.TargetFrame} at edge {i}; existing transform=({existing.Definition.X},{existing.Definition.Y},{existing.Definition.AngleDeg} {existing.Definition.Unit}), incoming=({d.X},{d.Y},{d.AngleDeg} {d.Unit}).");
                continue;
            }
            edges.Add(key,(d,i));
        }
        // 反向边必须与正向边互逆；否则解析结果会依赖 BFS 选到哪条路径。
        foreach (var (key, entry) in edges)
        {
            var d=entry.Definition;
            var reverseKey=$"{d.TargetFrame}->{d.SourceFrame}";
            if (string.Compare(key, reverseKey, StringComparison.OrdinalIgnoreCase) >= 0) continue;
            if (!edges.TryGetValue(reverseKey, out var reverseEntry)) continue;
            var reverse=reverseEntry.Definition;
            if (!d.Unit.Equals(reverse.Unit, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"coordinate.frameTree conflicting reverse edges {key} (edge {entry.Index}, unit {d.Unit}) and {reverseKey} (edge {reverseEntry.Index}, unit {reverse.Unit}); reverse edges must be inverses and share a unit.");
            var forward=VisionTransform2DMath.Rigid(d.SourceFrame,d.TargetFrame,d.Unit,d.X,d.Y,d.AngleDeg);
            var backward=VisionTransform2DMath.Rigid(reverse.SourceFrame,reverse.TargetFrame,reverse.Unit,reverse.X,reverse.Y,reverse.AngleDeg);
            var composed=VisionTransform2DMath.Compose(forward,backward);
            var scale=Math.Max(1,Math.Max(Math.Abs(d.X),Math.Abs(d.Y)));
            var tolerance=1e-9*scale;
            var identity=Math.Abs(composed.H00-1)<=1e-9 && Math.Abs(composed.H01)<=1e-9 && Math.Abs(composed.H11-1)<=1e-9
                && Math.Abs(composed.H10)<=1e-9 && Math.Abs(composed.H02)<=tolerance && Math.Abs(composed.H12)<=tolerance;
            if (!identity)
                throw new InvalidOperationException($"coordinate.frameTree conflicting reverse edges {key} (edge {entry.Index}) and {reverseKey} (edge {reverseEntry.Index}); they are not inverses (residual translation {composed.H02:0.####},{composed.H12:0.####} {d.Unit}).");
        }
        var transforms=edges.Values.Select(x=>VisionTransform2DMath.Rigid(x.Definition.SourceFrame,x.Definition.TargetFrame,x.Definition.Unit,x.Definition.X,x.Definition.Y,x.Definition.AngleDeg)).ToArray();
        foreach (var t in transforms) CoordinateValidation.ValidateTransform(t,"frameTree transform");
        var tree=new VisionFrameTree2D(transforms);
        var frames=transforms.SelectMany(x=>new[]{x.SourceFrame,x.TargetFrame}).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x=>x,StringComparer.OrdinalIgnoreCase).ToArray();
        var framesJson=JsonSerializer.Serialize(frames);
        var diag=CoordinateValidation.Diagnostics(Type,("schemaVersion",schemaVersion),("duplicateEdgesRemoved",defs.Count-transforms.Length),("transformCount",transforms.Length),("frameCount",frames.Length),("frames",frames));
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string,VisionValue>{{"tree",VisionValue.FrameTree(tree)},{"transformCount",VisionValue.Integer(transforms.Length)},{"frameCount",VisionValue.Integer(frames.Length)},{"frames",VisionValue.String(framesJson)},{"diagnostics",VisionValue.String(diag)}},new Dictionary<string,object?>{{"schemaVersion",schemaVersion},{"transforms",transforms.Length},{"frames",frames},{"diagnostics",diag}}));
    }

    private static (long Line, long Position) GetArrayElementLocation(string json, int elementIndex)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
        var reader = new Utf8JsonReader(bytes);
        var targetDepth = -1;
        var currentIndex = -1;
        var transformsProperty = false;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.PropertyName)
            {
                transformsProperty = reader.ValueTextEquals("transforms");
                continue;
            }
            if (targetDepth < 0 && reader.TokenType == JsonTokenType.StartArray && (reader.CurrentDepth == 0 || transformsProperty))
            {
                targetDepth = reader.CurrentDepth;
                continue;
            }
            if (targetDepth < 0 || reader.CurrentDepth != targetDepth || reader.TokenType is JsonTokenType.EndArray or JsonTokenType.StartArray or JsonTokenType.EndObject)
                continue;
            transformsProperty = false;
            currentIndex++;
            if (currentIndex != elementIndex) continue;
            long line = 1, position = 0;
            for (var i = 0; i < reader.BytesConsumed; i++)
            {
                if (bytes[i] == (byte)'\n') { line++; position = 0; }
                else position++;
            }
            return (line, position);
        }
        return (0, 0);
    }
}
public sealed class ResolveFrameTransformNode : IVisionNodeExecutor
{
    public string Type => "coordinate.frameResolve";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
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
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string,VisionValue>{{"transform",VisionValue.Transform(result.Transform)},{"path",VisionValue.String(path)},{"hopCount",VisionValue.Integer(Math.Max(0,result.Path.Count-1))},{"sourceFrame",VisionValue.String(source)},{"targetFrame",VisionValue.String(target)},{"diagnostics",VisionValue.String(diag)}},new Dictionary<string,object?>{{"path",path},{"sourceUnit",result.Transform.SourceUnit},{"targetUnit",result.Transform.TargetUnit},{"diagnostics",diag}}));
    }
}
public sealed class CoordinatePoseNode : IVisionNodeExecutor
{
    public string Type => "coordinate.pose";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var rawTheta = context.TryGetValue("thetaDeg", out _) ? context.RequireNumber("thetaDeg") : node.GetDouble("thetaDeg", 0);
        CoordinateValidation.RequireFinite(rawTheta, "thetaDeg");
        var literal = CoordinateLiteral.Pose(context, node, 500, 200, 0, "RobotBase");
        var metadata = CoordinateLiteral.ReadMetadata(node, literal.Frame, literal.Unit, Type);
        var pose = literal with
        {
            Timestamp = metadata.Timestamp,
            Valid = metadata.Valid,
            Uncertainty = metadata.Uncertainty
        };
        CoordinateValidation.RequireFinitePose(pose, "pose");
        if (Math.Abs(pose.X) > 1e9 || Math.Abs(pose.Y) > 1e9)
            throw new InvalidOperationException("coordinate.pose translation must be within +/-1e9.");
        var frameValidation = CoordinateLiteral.FrameValidationState(context, pose.Frame);
        if (frameValidation == "unverified" && node.GetBool("requireVerifiedFrame", false))
            throw new InvalidOperationException(
                $"coordinate.pose frame '{pose.Frame}' is unverified because no frame tree is connected; connect a tree or disable requireVerifiedFrame.");
        var diag = CoordinateValidation.Diagnostics(Type, ("x", pose.X), ("y", pose.Y), ("thetaDeg", rawTheta), ("normalizedThetaDeg", pose.ThetaDeg), ("frame", pose.Frame), ("unit", pose.Unit), ("frameValidation",frameValidation),("sources",CoordinateLiteral.Sources(context,"x","y","thetaDeg")),("angleInterval","(-180,180]"),("timestamp",pose.Timestamp?.ToString("o") ?? ""),("valid",pose.Valid),("frameContractDefined",metadata.FrameContract is not null));
        var coordinateJson = pose.ToUnified().ToJson();
        var frameContractJson = metadata.FrameContract?.ToJson() ?? "";
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue> { ["pose"] = VisionValue.CoordinatePose(pose), ["x"] = VisionValue.Double(pose.X), ["y"] = VisionValue.Double(pose.Y), ["thetaDeg"] = VisionValue.Double(pose.ThetaDeg), ["frame"] = VisionValue.String(pose.Frame), ["unit"] = VisionValue.String(pose.Unit), ["frameValidation"] = VisionValue.String(frameValidation), ["coordinateJson"] = VisionValue.String(coordinateJson), ["frameContractJson"] = VisionValue.String(frameContractJson), ["diagnostics"] = VisionValue.String(diag) },
            new Dictionary<string, object?> { ["pose"] = $"X={pose.X:0.###}, Y={pose.Y:0.###}, R={pose.ThetaDeg:0.###}", ["frame"] = pose.Frame, ["unit"] = pose.Unit, ["frameValidation"] = frameValidation, ["coordinateJson"] = coordinateJson, ["frameContractJson"] = frameContractJson, ["diagnostics"] = diag }));
    }
}

public sealed class PoseToTransformNode : IVisionNodeExecutor
{
    public string Type => "coordinate.poseToTransform";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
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
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string,VisionValue>{{"transform",VisionValue.Transform(transform)},{"x",VisionValue.Double(pose.X)},{"y",VisionValue.Double(pose.Y)},{"thetaDeg",VisionValue.Double(pose.ThetaDeg)},{"sourceFrame",VisionValue.String(sourceFrame)},{"targetFrame",VisionValue.String(pose.Frame)},{"unit",VisionValue.String(pose.Unit)},{"frameValidation",VisionValue.String(frameValidation)},{"diagnostics",VisionValue.String(diag)}},new Dictionary<string,object?>{{"transform",$"{sourceFrame} -> {pose.Frame}"},{"x",pose.X},{"y",pose.Y},{"angleDeg",pose.ThetaDeg},{"unit",pose.Unit},{"frameValidation",frameValidation},{"diagnostics",diag}}));
    }
}
public sealed class TransformCoordinatePointNode : IVisionNodeExecutor
{
    public string Type => "coordinate.transformCoordinatePoint";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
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
        return ValueTask.FromResult(new NodeExecutorResult(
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
            }));
    }
}
public sealed class TransformCoordinatePoseNode : IVisionNodeExecutor
{
    public string Type => "coordinate.transformCoordinatePose";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var pose=CoordinateValidation.RequireFinitePose(context.Require<VisionCoordinatePose2D>("pose"),"pose");
        var transform=context.Require<VisionTransform2D>("transform"); var det=CoordinateValidation.ValidateTransform(transform,"transform");
        var conditionNumber=CoordinateValidation.ConditionNumber(transform);
        if (!double.IsFinite(conditionNumber) || conditionNumber > 1e12)
            throw new InvalidOperationException(
                $"coordinate.transformCoordinatePose condition number {conditionNumber:0.####e0} exceeds 1e12; the local Jacobian is too distorted to orient the pose.");
        CoordinateValidation.RequireFrameUnitMatch(pose.Frame,pose.Unit,transform.SourceFrame,transform.SourceUnit,"coordinate.transformCoordinatePose");
        // Metadata-aware apply: preserves timestamp/valid/z and propagates positional uncertainty.
        var q = CoordinateValidation.RequireFinitePose(VisionTransform2DMath.Apply(transform, pose), "transformed pose");
        CoordinateValidation.RequireMagnitude(q.X,"transformed pose.x",1e12);
        CoordinateValidation.RequireMagnitude(q.Y,"transformed pose.y",1e12);
        var jacobianX=new[]{transform.H00,transform.H10};
        var jacobianY=new[]{transform.H01,transform.H11};
        var jacobianXLength=double.Hypot(jacobianX[0],jacobianX[1]);
        var jacobianYLength=double.Hypot(jacobianY[0],jacobianY[1]);
        if (!double.IsFinite(jacobianXLength) || jacobianXLength < 1e-12)
            throw new InvalidOperationException("coordinate.transformCoordinatePose local X-axis Jacobian is degenerate; orientation is undefined.");
        var matrixType=CoordinateValidation.MatrixType(transform);
        var diag=CoordinateValidation.Diagnostics(Type,("poseFrame",pose.Frame),("transformSourceFrame",transform.SourceFrame),("poseUnit",pose.Unit),("transformSourceUnit",transform.SourceUnit),("inputThetaDeg",pose.ThetaDeg),("outputX",q.X),("outputY",q.Y),("outputThetaDeg",q.ThetaDeg),("determinant",det),("conditionNumber",conditionNumber),("jacobianX",jacobianX),("jacobianY",jacobianY),("jacobianXLength",jacobianXLength),("jacobianYLength",jacobianYLength),("targetFrame",q.Frame),("unit",q.Unit),("orientationRule","Jacobian local-X-axis mapping"),("angleInterval","(-180,180]"),("transformType",matrixType),("orientationDistorted",matrixType!="rigid"),("timestamp",q.Timestamp?.ToString("o") ?? ""),("valid",q.Valid),("uncertaintyPropagated",pose.Uncertainty is not null));
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string,VisionValue>{{"pose",VisionValue.CoordinatePose(q)},{"x",VisionValue.Double(q.X)},{"y",VisionValue.Double(q.Y)},{"thetaDeg",VisionValue.Double(q.ThetaDeg)},{"frame",VisionValue.String(q.Frame)},{"unit",VisionValue.String(q.Unit)},{"conditionNumber",VisionValue.Double(conditionNumber)},{"coordinateJson",VisionValue.String(q.ToUnified().ToJson())},{"diagnostics",VisionValue.String(diag)}},new Dictionary<string,object?>{{"pose",$"X={q.X:0.###}, Y={q.Y:0.###}, R={q.ThetaDeg:0.###}"},{"frame",q.Frame},{"unit",q.Unit},{"conditionNumber",conditionNumber},{"coordinateJson",q.ToUnified().ToJson()},{"diagnostics",diag}}));
    }
}
public sealed class RobotGuidance2DNode(RobotManager? robots = null) : IVisionNodeExecutor
{
    public string Type => "robot.guidance2d";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (context is null) throw new ArgumentNullException(nameof(context));
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        if (context is null) throw new ArgumentNullException(nameof(context));

var pose=CoordinateValidation.RequireFinitePose(context.Require<VisionCoordinatePose2D>("pose"),"pose");
        var expectedFrame=CoordinateValidation.RequireFrame(node.GetString("expectedFrame","RobotBase"),"expectedFrame");
        var configuredFrame=node.GetString("frame","").Trim();
        var outputFrame=configuredFrame.Length==0 ? expectedFrame : CoordinateValidation.RequireFrame(configuredFrame,"frame");
        if (!pose.Frame.Equals(expectedFrame, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException($"Robot guidance expected pose in '{expectedFrame}', got '{pose.Frame}'. Resolve the frame transform first.");
        if (!outputFrame.Equals(expectedFrame, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException($"Robot guidance output frame '{outputFrame}' does not match expectedFrame '{expectedFrame}'.");
        var offsetX=CoordinateValidation.RequireFinite(node.GetDouble("offsetX",0),"offsetX"); var offsetY=CoordinateValidation.RequireFinite(node.GetDouble("offsetY",0),"offsetY"); var angleOffset=CoordinateValidation.RequireFinite(node.GetDouble("angleOffsetDeg",0),"angleOffsetDeg");
        var offsetUnit=node.GetString("offsetUnit","").Trim();
        if (offsetUnit.Length>0 && !offsetUnit.Equals(pose.Unit,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"robot.guidance2d offsetUnit '{offsetUnit}' does not match pose unit '{pose.Unit}'.");
        var effectiveOffsetUnit=offsetUnit.Length==0?pose.Unit:offsetUnit;
        var robotText=CoordinateValidation.RequireNonEmpty(node.GetString("robot","ABB"),"robot");
        var robotIdParam=node.GetString("robotId","").Trim();
        var robot=robotText;
        RobotDescriptor? robotSnapshot=null;
        if (robots is not null)
        {
            // Resolve against the same registry robot.executeTarget dispatches to; a free-text label
            // that names no robot must not silently produce an unroutable target.
            if (robotIdParam.Length>0)
            {
                if (!robots.TryGet(robotIdParam, out var registered))
                    throw new InvalidOperationException($"robot.guidance2d.robotUnknown: robotId '{robotIdParam}' is not registered.");
                robotSnapshot=registered;
            }
            else
            {
                robotSnapshot=robots.List().FirstOrDefault(candidate =>
                    new[]{candidate.Id,candidate.Name,candidate.Vendor,candidate.Model}
                        .Any(value=>string.Equals(value,robotText,StringComparison.OrdinalIgnoreCase)));
                if (robotSnapshot is null)
                    throw new InvalidOperationException($"robot.guidance2d.robotUnknown: robot '{robotText}' is not registered; set robotId or use a registered id/name/vendor/model.");
            }
            robot=robotSnapshot.Id;
        }
        var mode=CoordinateValidation.RequireNonEmpty(node.GetString("guidanceMode","EyeToHand"),"guidanceMode");
        if (mode is not ("EyeToHand" or "EyeInHand" or "Manual")) throw new InvalidOperationException($"robot.guidance2d guidanceMode '{mode}' is unsupported; use EyeToHand, EyeInHand or Manual.");
        var poseSource=node.GetString("poseSource","").Trim();
        // 不能再用 guidanceMode 自动生成来源证明：两者来自同一处手填参数时，等于自证。
        if (poseSource.Length==0)
            throw new InvalidOperationException("robot.guidance2d.poseSourceRequired: poseSource must explicitly state where the input pose came from (EyeToHand, EyeInHand, Manual or RobotFrame); guidanceMode cannot attest itself.");
        if (poseSource is not ("EyeToHand" or "EyeInHand" or "Manual" or "RobotFrame"))
            throw new InvalidOperationException($"robot.guidance2d poseSource '{poseSource}' is unsupported.");
        if (!string.Equals(poseSource,mode,StringComparison.OrdinalIgnoreCase)
            && !(poseSource.Equals("RobotFrame",StringComparison.OrdinalIgnoreCase) && mode.Equals("Manual",StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"robot.guidance2d pose source '{poseSource}' does not match guidanceMode '{mode}'; refusing coordinate-system mixing.");
        // 标定/变换资产依据：相机来源的位姿进入 expectedFrame 依赖一次标定或帧变换，与
        // robot.j4TcpCompensation 同一口径——依据必须能追溯到资产，否则生成前拒绝。
        var calibrationAsset=node.GetString("calibrationAsset","").Trim();
        var calibrationVersion=node.GetString("calibrationVersion","").Trim();
        var transformAsset=node.GetString("transformAsset","").Trim();
        var calibrationValidUntilText=node.GetString("calibrationValidUntil","").Trim();
        var requiresEvidence=poseSource.Equals("EyeToHand",StringComparison.OrdinalIgnoreCase)||poseSource.Equals("EyeInHand",StringComparison.OrdinalIgnoreCase);
        var hasEvidence=transformAsset.Length>0||(calibrationAsset.Length>0&&calibrationVersion.Length>0);
        if (requiresEvidence&&!hasEvidence)
            throw new InvalidOperationException(
                $"robot.guidance2d.calibrationRequired: poseSource '{poseSource}' resolved the pose into '{expectedFrame}' through a calibration/transform; bind transformAsset or calibrationAsset+calibrationVersion so the guidance can be traced to it.");
        DateTimeOffset? calibrationValidUntil=null;
        if (calibrationValidUntilText.Length>0)
        {
            if (!DateTimeOffset.TryParse(calibrationValidUntilText,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var parsed))
                throw new InvalidOperationException("robot.guidance2d calibrationValidUntil must be an ISO-8601 timestamp.");
            if (parsed<=DateTimeOffset.UtcNow)
                throw new InvalidOperationException(
                    $"robot.guidance2d.calibrationExpired: calibration asset '{calibrationAsset}' version '{calibrationVersion}' expired at {parsed:O}.");
            calibrationValidUntil=parsed;
        }
        var calibrationStatus=!hasEvidence?"notRequired":calibrationValidUntil is null?"bound":"boundUntil";
        var rad=pose.ThetaDeg*Math.PI/180.0; var x=pose.X+Math.Cos(rad)*offsetX-Math.Sin(rad)*offsetY; var y=pose.Y+Math.Sin(rad)*offsetX+Math.Cos(rad)*offsetY;
        CoordinateValidation.RequireFinite(x,"guidance.x"); CoordinateValidation.RequireFinite(y,"guidance.y");
        var r=VisionTransform2D.NormalizeAngleDeg(pose.ThetaDeg+angleOffset); var offsetDistance=Math.Sqrt(offsetX*offsetX+offsetY*offsetY);
        var maxOffsetDistance=CoordinateValidation.RequireFinite(node.GetDouble("maxOffsetDistance",0),"maxOffsetDistance");
        if (maxOffsetDistance<0) throw new InvalidOperationException("robot.guidance2d maxOffsetDistance must be >= 0 (0 disables).");
        if (maxOffsetDistance>0 && offsetDistance>maxOffsetDistance)
            throw new InvalidOperationException($"robot.guidance2d.offsetOutOfRange: pick offset magnitude {offsetDistance:0.###} {effectiveOffsetUnit} exceeds maxOffsetDistance {maxOffsetDistance:0.###}.");
        var enforceWorkspace=node.GetBool("enforceWorkspace",false);
        var workspaceChecked=false;
        if (enforceWorkspace)
        {
            var minX=GuidanceBound(node,"workspaceMinX"); var maxX=GuidanceBound(node,"workspaceMaxX");
            var minY=GuidanceBound(node,"workspaceMinY"); var maxY=GuidanceBound(node,"workspaceMaxY");
            if (minX>=maxX || minY>=maxY)
                throw new InvalidOperationException(
                    $"robot.guidance2d.invalidWorkspace: workspaceMinX={minX}, workspaceMaxX={maxX}, workspaceMinY={minY}, workspaceMaxY={maxY}; each minimum must be strictly below its maximum.");
            if (robotSnapshot is not null)
            {
                if (robotSnapshot.BaseFrame.Length>0 && !outputFrame.Equals(robotSnapshot.BaseFrame,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"robot.guidance2d.workspaceFrameMismatch: guidance frame '{outputFrame}' does not match registered robot base frame '{robotSnapshot.BaseFrame}'.");
                if (robotSnapshot.Unit.Length>0 && !pose.Unit.Equals(robotSnapshot.Unit,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"robot.guidance2d.workspaceUnitMismatch: pose unit '{pose.Unit}' does not match registered robot unit '{robotSnapshot.Unit}'.");
            }
            if (x<minX || x>maxX || y<minY || y>maxY)
                throw new InvalidOperationException(
                    $"robot.guidance2d.workspaceOutOfBounds: final target ({x}, {y}) {pose.Unit} is outside X=[{minX},{maxX}], Y=[{minY},{maxY}].");
            workspaceChecked=true;
        }
        var target=new VisionRobotTarget2D(x,y,r,outputFrame,pose.Unit,robot,mode);
        var diag=CoordinateValidation.Diagnostics(Type,("inputX",pose.X),("inputY",pose.Y),("inputRDeg",pose.ThetaDeg),("x",x),("y",y),("rDeg",r),("offsetDistance",offsetDistance),("maxOffsetDistance",maxOffsetDistance),("offsetUnit",effectiveOffsetUnit),("rotationOrder","rotate-local-offset-by-input-angle-then-add; angleOffsetDeg-is-CCW-add"),("frame",outputFrame),("frameDefault",configuredFrame.Length==0?"expectedFrame":"configured"),("expectedFrame",expectedFrame),("poseSource",poseSource),("calibrationAsset",calibrationAsset),("calibrationVersion",calibrationVersion),("transformAsset",transformAsset),("calibrationValidUntil",calibrationValidUntil?.ToString("O")),("calibrationStatus",calibrationStatus),("unit",pose.Unit),("robot",robot),("requestedRobot",robotText),("robotId",robotSnapshot?.Id),("simulated",robotSnapshot?.Simulated),("driver",robotSnapshot?.Driver),("mode",mode),("enforceWorkspace",enforceWorkspace),("workspaceChecked",workspaceChecked),("maxOffsetDistance",maxOffsetDistance));
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string,VisionValue>{{"target",VisionValue.RobotTarget(target)},{"inputPose",VisionValue.CoordinatePose(pose)},{"inputX",VisionValue.Double(pose.X)},{"inputY",VisionValue.Double(pose.Y)},{"inputR",VisionValue.Double(pose.ThetaDeg)},{"x",VisionValue.Double(x)},{"y",VisionValue.Double(y)},{"r",VisionValue.Double(r)},{"frame",VisionValue.String(outputFrame)},{"unit",VisionValue.String(pose.Unit)},{"offsetUnit",VisionValue.String(effectiveOffsetUnit)},{"calibrationAsset",VisionValue.String(calibrationAsset)},{"calibrationVersion",VisionValue.String(calibrationVersion)},{"transformAsset",VisionValue.String(transformAsset)},{"calibrationStatus",VisionValue.String(calibrationStatus)},{"diagnostics",VisionValue.String(diag)}},new Dictionary<string,object?>{{"robot",robot},{"requestedRobot",robotText},{"robotId",robotSnapshot?.Id},{"mode",mode},{"poseSource",poseSource},{"calibrationAsset",calibrationAsset},{"calibrationVersion",calibrationVersion},{"transformAsset",transformAsset},{"calibrationStatus",calibrationStatus},{"inputPose",$"X={pose.X:0.###}, Y={pose.Y:0.###}, R={pose.ThetaDeg:0.###}"},{"target",$"X={x:0.###}, Y={y:0.###}, R={r:0.###}"},{"frame",outputFrame},{"unit",pose.Unit},{"offsetUnit",effectiveOffsetUnit},{"offsetDistance",offsetDistance},{"maxOffsetDistance",maxOffsetDistance},{"enforceWorkspace",enforceWorkspace},{"workspaceChecked",workspaceChecked},{"simulated",robotSnapshot?.Simulated},{"driver",robotSnapshot?.Driver},{"diagnostics",diag}}));
    }

    private static double GuidanceBound(NodeDefinition node, string name)
    {
        var value = node.GetDouble(name, 0);
        if (!double.IsFinite(value) || Math.Abs(value) > 1e9)
            throw new InvalidOperationException($"robot.guidance2d {name} must be finite and within +/-1e9; got {value}.");
        return value;
    }
}
public sealed class J4TcpCompensationNode : IVisionNodeExecutor
{
    public string Type => "robot.j4TcpCompensation";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (context is null) throw new ArgumentNullException(nameof(context));
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        if (context is null) throw new ArgumentNullException(nameof(context));

        cancellationToken.ThrowIfCancellationRequested();
        var target=context.Require<VisionRobotTarget2D>("target");
        CoordinateValidation.RequireFinite(target.X,"target.x"); CoordinateValidation.RequireFinite(target.Y,"target.y"); CoordinateValidation.RequireFinite(target.RDeg,"target.rDeg");
        CoordinateValidation.RequireFrame(target.Frame,"target.frame"); CoordinateValidation.RequireUnit(target.Unit,"target.unit");
        var offsetFrame=node.GetString("offsetFrame","").Trim();
        var offsetUnit=node.GetString("offsetUnit","").Trim();
        if (offsetFrame.Length>0 && !offsetFrame.Equals(target.Frame,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"robot.j4TcpCompensation offsetFrame '{offsetFrame}' does not match target frame '{target.Frame}'.");
        if (offsetUnit.Length>0 && !offsetUnit.Equals(target.Unit,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"robot.j4TcpCompensation offsetUnit '{offsetUnit}' does not match target unit '{target.Unit}'.");
        var tcpX=CoordinateValidation.RequireFinite(node.GetDouble("tcpOffsetX",0),"tcpOffsetX"); var tcpY=CoordinateValidation.RequireFinite(node.GetDouble("tcpOffsetY",0),"tcpOffsetY");
        var pivotX=CoordinateValidation.RequireFinite(node.GetDouble("j4PivotOffsetX",0),"j4PivotOffsetX"); var pivotY=CoordinateValidation.RequireFinite(node.GetDouble("j4PivotOffsetY",0),"j4PivotOffsetY");
        var zero=CoordinateValidation.RequireFinite(node.GetDouble("angleZeroOffsetDeg",0),"angleZeroOffsetDeg");
        var angleUnit = node.GetString("angleUnit", "deg").Trim().ToLowerInvariant();
        if (angleUnit != "deg")
            throw new InvalidOperationException(
                "robot.j4TcpCompensation.unifiedAngleUnit: angleUnit must be 'deg'. VisionRobotTarget2D.RDeg and angleZeroOffsetDeg always use degrees; convert radians upstream before constructing poses/targets.");
        var maxEccentricity=CoordinateValidation.RequireFinite(node.GetDouble("maxEccentricity",0),"maxEccentricity");
        if (maxEccentricity < 0) throw new InvalidOperationException("robot.j4TcpCompensation maxEccentricity must be >= 0 (0 disables).");
        var maxTranslation=CoordinateValidation.RequireFinite(node.GetDouble("maxTranslation",0),"maxTranslation");
        if (maxTranslation < 0) throw new InvalidOperationException("robot.j4TcpCompensation maxTranslation must be >= 0 (0 disables).");
        var mode = node.GetString("compensationMode", "tcpToPivot").Trim().ToLowerInvariant();
        if (mode is not ("tcptopivot" or "pivottotcp"))
            throw new InvalidOperationException("robot.j4TcpCompensation compensationMode must be tcpToPivot or pivotToTcp.");
        // Traceability: any non-zero offset must reference a calibration asset/version, optionally with an expiry.
        var calibrationAsset = node.GetString("calibrationAsset", "").Trim();
        var calibrationVersion = node.GetString("calibrationVersion", "").Trim();
        var calibrationValidUntilText = node.GetString("calibrationValidUntil", "").Trim();
        var hasOffset = tcpX != 0 || tcpY != 0 || pivotX != 0 || pivotY != 0 || zero != 0;
        if (hasOffset && (calibrationAsset.Length == 0 || calibrationVersion.Length == 0))
            throw new InvalidOperationException(
                "robot.j4TcpCompensation.calibrationRequired: non-zero TCP/J4 offsets or angle zero must reference calibrationAsset and calibrationVersion so the compensation can be traced to a calibration.");
        DateTimeOffset? calibrationValidUntil = null;
        if (calibrationValidUntilText.Length > 0)
        {
            if (!DateTimeOffset.TryParse(calibrationValidUntilText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                throw new InvalidOperationException("robot.j4TcpCompensation calibrationValidUntil must be an ISO-8601 timestamp.");
            if (parsed <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException(
                    $"robot.j4TcpCompensation.calibrationExpired: calibration asset '{calibrationAsset}' version '{calibrationVersion}' expired at {parsed:O}.");
            calibrationValidUntil = parsed;
        }
        var calibrationFingerprint = J4CalibrationFingerprint(tcpX, tcpY, pivotX, pivotY, zero);
        var calibrationStatus = !hasOffset ? "notRequired" : calibrationValidUntil is null ? "bound" : "boundUntil";
        var maxAngleDeg=CoordinateValidation.RequireFinite(node.GetDouble("maxAngleDeg",0),"maxAngleDeg");
        if (maxAngleDeg is < 0 or > 360) throw new InvalidOperationException("robot.j4TcpCompensation maxAngleDeg must be 0 (off) or 0..360.");
        // tcpToPivot: the input is the desired TCP pose, so the command angle is desiredR + zero.
        // pivotToTcp: the input is already the J4 command, so the zero offset is subtracted from the output.
        var rawCommandR=CoordinateValidation.RequireFinite(mode=="tcptopivot"?target.RDeg+zero:target.RDeg,"commandAngle");
        if (maxAngleDeg > 0 && Math.Abs(rawCommandR) > maxAngleDeg)
            throw new InvalidOperationException($"robot.j4TcpCompensation command angle {rawCommandR:0.###} deg exceeds maxAngleDeg {maxAngleDeg:0.###}.");
        var commandR=VisionTransform2D.NormalizeAngleDeg(rawCommandR);
        var tcpR=mode=="pivottotcp"?VisionTransform2D.NormalizeAngleDeg(commandR-zero):target.RDeg;
        var ex=tcpX-pivotX; var ey=tcpY-pivotY; var ecc=Math.Sqrt(ex*ex+ey*ey);
        if (!double.IsFinite(ecc)) throw new InvalidOperationException("robot.j4TcpCompensation eccentricity must be finite.");
        if (maxEccentricity > 0 && ecc > maxEccentricity)
            throw new InvalidOperationException($"robot.j4TcpCompensation eccentricity {ecc:0.###} exceeds maxEccentricity {maxEccentricity:0.###}.");
        if (maxTranslation > 0 && ecc > maxTranslation)
            throw new InvalidOperationException($"robot.j4TcpCompensation translation {ecc:0.###} exceeds maxTranslation {maxTranslation:0.###}.");
        var rad=commandR*Math.PI/180.0; var rotatedX=Math.Cos(rad)*ex-Math.Sin(rad)*ey; var rotatedY=Math.Sin(rad)*ex+Math.Cos(rad)*ey;
        double commandX, commandY, outputR;
        if (mode == "tcptopivot")
        {
            commandX = CoordinateValidation.RequireFinite(target.X - rotatedX, "command.x");
            commandY = CoordinateValidation.RequireFinite(target.Y - rotatedY, "command.y");
            outputR = commandR;
        }
        else
        {
            commandX = CoordinateValidation.RequireFinite(target.X + rotatedX, "command.x");
            commandY = CoordinateValidation.RequireFinite(target.Y + rotatedY, "command.y");
            outputR = CoordinateValidation.RequireFinite(tcpR, "command.r");
        }
        var compensated=target with { X=commandX, Y=commandY, RDeg=outputR };
        var diag=CoordinateValidation.Diagnostics(Type,("desiredX",target.X),("desiredY",target.Y),("desiredRDeg",target.RDeg),("commandX",commandX),("commandY",commandY),("commandRDeg",commandR),("outputRDeg",outputR),("eccentricity",ecc),("eccentricityX",ex),("eccentricityY",ey),("rotatedEccentricityX",rotatedX),("rotatedEccentricityY",rotatedY),("rotationDirection","CCW-positive-degrees"),("angleZeroSign",mode=="tcptopivot"?"added-before-CCW-rotation":"subtracted-from-command-to-recover-tcp"),("inputRole",mode=="tcptopivot"?"desiredTcp":"pivotCommand"),("outputRole",mode=="tcptopivot"?"pivotCommand":"desiredTcp"),("formula",mode=="tcptopivot"?"command=desired-R(angle)*(tcp-pivot)":"tcp=command+R(angle)*(tcp-pivot)"),("maxEccentricity",maxEccentricity),("maxTranslation",maxTranslation),("translation",ecc),("maxAngleDeg",maxAngleDeg),("compensationMode",mode),("angleUnit",angleUnit),("calibrationAsset",calibrationAsset),("calibrationVersion",calibrationVersion),("calibrationValidUntil",calibrationValidUntil?.ToString("O")),("calibrationFingerprint",calibrationFingerprint),("calibrationStatus",calibrationStatus),("calibrationRequired",hasOffset),("offsetFrame",offsetFrame.Length==0?target.Frame:offsetFrame),("offsetUnit",offsetUnit.Length==0?target.Unit:offsetUnit),("frame",target.Frame),("unit",target.Unit));
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string,VisionValue>{{"target",VisionValue.RobotTarget(compensated)},{"inputTarget",VisionValue.RobotTarget(target)},{"desiredX",VisionValue.Double(target.X)},{"desiredY",VisionValue.Double(target.Y)},{"desiredR",VisionValue.Double(target.RDeg)},{"x",VisionValue.Double(commandX)},{"y",VisionValue.Double(commandY)},{"r",VisionValue.Double(outputR)},{"eccentricity",VisionValue.Double(ecc)},{"eccentricityX",VisionValue.Double(ex)},{"eccentricityY",VisionValue.Double(ey)},{"rotationDirection",VisionValue.String("CCW-positive-degrees")},{"frame",VisionValue.String(target.Frame)},{"unit",VisionValue.String(target.Unit)},{"compensationMode",VisionValue.String(mode)},{"calibrationAsset",VisionValue.String(calibrationAsset)},{"calibrationVersion",VisionValue.String(calibrationVersion)},{"calibrationStatus",VisionValue.String(calibrationStatus)},{"calibrationFingerprint",VisionValue.String(calibrationFingerprint)},{"diagnostics",VisionValue.String(diag)}},new Dictionary<string,object?>{{"desiredTcp",$"X={target.X:0.###}, Y={target.Y:0.###}, R={target.RDeg:0.###}"},{"commandPivot",$"X={commandX:0.###}, Y={commandY:0.###}, R={outputR:0.###}"},{"eccentricity",$"({ex:0.###},{ey:0.###}) {target.Unit}"},{"rotationDirection","CCW-positive-degrees"},{"calibrationAsset",calibrationAsset},{"calibrationVersion",calibrationVersion},{"calibrationStatus",calibrationStatus},{"calibrationFingerprint",calibrationFingerprint},{"diagnostics",diag}}));
    }

    private static string J4CalibrationFingerprint(double tcpX, double tcpY, double pivotX, double pivotY, double zeroDeg)
    {
        var key = string.Format(CultureInfo.InvariantCulture, "{0:R}:{1:R}:{2:R}:{3:R}:{4:R}", tcpX, tcpY, pivotX, pivotY, zeroDeg);
        var hash = 14695981039346656037UL;
        foreach (var ch in key)
        {
            hash ^= ch;
            hash *= 1099511628211UL;
        }
        return $"j4cal-{hash:x16}";
    }
}
