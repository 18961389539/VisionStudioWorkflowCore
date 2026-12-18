using System.Globalization;
using System.Text.Json;
namespace VisionStudio.Engine.Nodes;
public sealed record CalibrationPair(double ImageX, double ImageY, double WorldX, double WorldY);
public static class CalibrationMath
{
    private sealed record NormalizedPoints(double[,] Values, double Scale, double MeanX, double MeanY, double NormalizationScale);

    public static VisionTransform2D SolveHomography(IReadOnlyList<CalibrationPair> pairs, string sourceFrame, string targetFrame, string unit, CancellationToken cancellationToken = default)
    {
        if (pairs.Count < 4) throw new InvalidOperationException("Planar calibration requires at least 4 point pairs.");
        foreach (var p in pairs) if (!double.IsFinite(p.ImageX) || !double.IsFinite(p.ImageY) || !double.IsFinite(p.WorldX) || !double.IsFinite(p.WorldY)) throw new InvalidOperationException("Planar calibration pairs must all be finite.");
        var image = Normalize(pairs, imageSpace: true);
        var world = Normalize(pairs, imageSpace: false);
        var rows = checked(pairs.Count * 2);
        var design = new double[rows, 8]; var right = new double[rows];
        for (var i = 0; i < pairs.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var x = image.Values[i, 0]; var y = image.Values[i, 1];
            var u = world.Values[i, 0]; var v = world.Values[i, 1]; var row = i * 2;
            design[row, 0] = x; design[row, 1] = y; design[row, 2] = 1;
            design[row, 6] = -u * x; design[row, 7] = -u * y; right[row] = u;
            design[row + 1, 3] = x; design[row + 1, 4] = y; design[row + 1, 5] = 1;
            design[row + 1, 6] = -v * x; design[row + 1, 7] = -v * y; right[row + 1] = v;
        }

        var normalized = SolveLeastSquaresQr(design, right, cancellationToken);
        var normalizedHomography = new double[3, 3]
        {
            { normalized[0], normalized[1], normalized[2] },
            { normalized[3], normalized[4], normalized[5] },
            { normalized[6], normalized[7], 1d }
        };
        var sourceNormalization = new double[3, 3]
        {
            { image.NormalizationScale / image.Scale, 0, -image.MeanX * image.NormalizationScale },
            { 0, image.NormalizationScale / image.Scale, -image.MeanY * image.NormalizationScale },
            { 0, 0, 1 }
        };
        var targetDenormalization = new double[3, 3]
        {
            { world.Scale / world.NormalizationScale, 0, world.Scale * world.MeanX },
            { 0, world.Scale / world.NormalizationScale, world.Scale * world.MeanY },
            { 0, 0, 1 }
        };
        var homography = Multiply(Multiply(targetDenormalization, normalizedHomography), sourceNormalization);
        var scale = homography[2, 2];
        if (!double.IsFinite(scale) || Math.Abs(scale) < 1e-14)
            throw new InvalidOperationException("Planar calibration produced a homography that cannot be represented with a finite H22=1 scale.");
        for (var row = 0; row < 3; row++) for (var column = 0; column < 3; column++) homography[row, column] /= scale;
        if (homography.Cast<double>().Any(value => !double.IsFinite(value)))
            throw new InvalidOperationException("Planar calibration produced non-finite transform coefficients.");
        return new VisionTransform2D(sourceFrame, targetFrame, unit,
            homography[0, 0], homography[0, 1], homography[0, 2],
            homography[1, 0], homography[1, 1], homography[1, 2],
            homography[2, 0], homography[2, 1], homography[2, 2]);
    }

    private static NormalizedPoints Normalize(IReadOnlyList<CalibrationPair> pairs, bool imageSpace)
    {
        double X(CalibrationPair point) => imageSpace ? point.ImageX : point.WorldX;
        double Y(CalibrationPair point) => imageSpace ? point.ImageY : point.WorldY;
        var scale = pairs.Max(point => Math.Max(Math.Abs(X(point)), Math.Abs(Y(point))));
        if (scale == 0) scale = 1;
        var meanX = pairs.Average(point => X(point) / scale); var meanY = pairs.Average(point => Y(point) / scale);
        var values = new double[pairs.Count, 2]; double meanDistance = 0;
        for (var i = 0; i < pairs.Count; i++)
        {
            var x = X(pairs[i]) / scale - meanX; var y = Y(pairs[i]) / scale - meanY;
            values[i, 0] = x; values[i, 1] = y;
            meanDistance += Hypot(x, y) / pairs.Count;
        }
        if (!double.IsFinite(meanDistance) || meanDistance < 1e-15)
            throw new InvalidOperationException($"Planar calibration {(imageSpace ? "image" : "world")} points have insufficient spatial spread.");
        var normalizationScale = Math.Sqrt(2) / meanDistance;
        for (var i = 0; i < pairs.Count; i++) { values[i, 0] *= normalizationScale; values[i, 1] *= normalizationScale; }
        return new(values, scale, meanX, meanY, normalizationScale);
    }

    private static double[] SolveLeastSquaresQr(double[,] a, double[] b, CancellationToken cancellationToken)
    {
        var rows = a.GetLength(0); const int columns = 8;
        var permutation = Enumerable.Range(0, columns).ToArray(); var firstDiagonal = 0d;
        for (var k = 0; k < columns; k++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pivotColumn = k; var largestNormSquared = -1d;
            for (var column = k; column < columns; column++)
            {
                double normSquared = 0;
                for (var row = k; row < rows; row++) normSquared += a[row, column] * a[row, column];
                if (normSquared > largestNormSquared) { largestNormSquared = normSquared; pivotColumn = column; }
            }
            if (pivotColumn != k)
            {
                for (var row = 0; row < rows; row++) (a[row, k], a[row, pivotColumn]) = (a[row, pivotColumn], a[row, k]);
                (permutation[k], permutation[pivotColumn]) = (permutation[pivotColumn], permutation[k]);
            }
            var norm = Math.Sqrt(Math.Max(0d, largestNormSquared));
            if (k == 0) firstDiagonal = norm;
            if (!double.IsFinite(norm) || norm <= Math.Max(1e-12, firstDiagonal * 1e-12))
                throw new InvalidOperationException("Calibration point geometry is rank-deficient or poorly conditioned after coordinate normalization.");
            var alpha = a[k, k] >= 0 ? -norm : norm;
            var vector = new double[rows - k]; vector[0] = a[k, k] - alpha;
            for (var row = k + 1; row < rows; row++) vector[row - k] = a[row, k];
            double vectorNormSquared = 0; foreach (var value in vector) vectorNormSquared += value * value;
            if (!double.IsFinite(vectorNormSquared) || vectorNormSquared <= 1e-30)
                throw new InvalidOperationException("Calibration point geometry is rank-deficient or poorly conditioned after coordinate normalization.");
            var beta = 2d / vectorNormSquared;
            for (var column = k + 1; column < columns; column++)
            {
                double dot = 0; for (var row = k; row < rows; row++) dot += vector[row - k] * a[row, column];
                var factor = beta * dot; for (var row = k; row < rows; row++) a[row, column] -= factor * vector[row - k];
            }
            double rhsDot = 0; for (var row = k; row < rows; row++) rhsDot += vector[row - k] * b[row];
            var rhsFactor = beta * rhsDot; for (var row = k; row < rows; row++) b[row] -= rhsFactor * vector[row - k];
            a[k, k] = alpha; for (var row = k + 1; row < rows; row++) a[row, k] = 0;
        }
        var pivotedSolution = new double[columns];
        for (var row = columns - 1; row >= 0; row--)
        {
            var value = b[row]; for (var column = row + 1; column < columns; column++) value -= a[row, column] * pivotedSolution[column];
            pivotedSolution[row] = value / a[row, row];
        }
        var result = new double[columns]; for (var i = 0; i < columns; i++) result[permutation[i]] = pivotedSolution[i];
        return result;
    }

    private static double[,] Multiply(double[,] a, double[,] b)
    {
        var result = new double[3, 3];
        for (var row = 0; row < 3; row++) for (var column = 0; column < 3; column++)
            for (var k = 0; k < 3; k++) result[row, column] += a[row, k] * b[k, column];
        return result;
    }

    private static double Hypot(double x, double y) { var max = Math.Max(Math.Abs(x), Math.Abs(y)); return max == 0 ? 0 : max * Math.Sqrt((x / max) * (x / max) + (y / max) * (y / max)); }

    public static double Distance(double dx, double dy) => Hypot(dx, dy);

    public static double RootMeanSquare(IEnumerable<double> values)
    {
        var array = values.ToArray();
        if (array.Length == 0) return 0;
        var scale = array.Max(value => Math.Abs(value));
        return scale == 0 ? 0 : scale * Math.Sqrt(array.Average(value => (value / scale) * (value / scale)));
    }
}
public sealed class PlanarCalibrationNode : IVisionNodeExecutor
{
    public string Type => "calibration.planar";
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

List<CalibrationPair> pairs;
        try { pairs=JsonSerializer.Deserialize<List<CalibrationPair>>(node.GetString("pairsJson","[]"),new JsonSerializerOptions{PropertyNameCaseInsensitive=true}) ?? []; }
        catch (JsonException ex) { throw new InvalidOperationException($"calibration.planar pairsJson is not valid JSON: {ex.Message}"); }
        if (pairs.Count < 4) throw new InvalidOperationException("calibration.planar requires at least 4 point pairs in pairsJson.");
        if (pairs.Count > 10000) throw new InvalidOperationException("calibration.planar accepts at most 10000 point pairs.");
        var source=CoordinateValidation.RequireFrame(node.GetString("sourceFrame","ImagePixel"),"sourceFrame");
        var target=CoordinateValidation.RequireFrame(node.GetString("targetFrame","Workpiece"),"targetFrame");
        var unit=CoordinateValidation.RequireUnit(node.GetString("targetUnit","mm"),"targetUnit","mm","cm","m","px");
        if (!VisionCoordinateConventions.IsPixelUnit(unit) && source.Equals(target, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"calibration.planar.implicitCoordinateGuess: sourceFrame '{source}' and targetFrame '{target}' cannot share the same name when targetUnit is physical ('{unit}').");
        if (VisionCoordinateConventions.IsKnownRobotFrameName(target) && VisionCoordinateConventions.IsPixelUnit(unit))
            throw new InvalidOperationException(
                $"calibration.planar.implicitCoordinateGuess: robot target frame '{target}' requires a mechanical unit (such as 'mm'), not 'px'.");
        var assetVersion=node.GetInt("assetVersion",0);
        if (assetVersion < 0) throw new InvalidOperationException("calibration.planar assetVersion must be >= 0.");
        for (var i = 0; i < pairs.Count; i++)
        {
            var pair = pairs[i];
            // JSON 里的 null 元素会反序列化成 null；直接解引用只会得到难以定位的 NullReference。
            if (pair is null)
                throw new InvalidOperationException($"calibration.planar pair {i} is null; every element must contain imageX/imageY/worldX/worldY.");
            if (!double.IsFinite(pair.ImageX) || !double.IsFinite(pair.ImageY) || !double.IsFinite(pair.WorldX) || !double.IsFinite(pair.WorldY))
                throw new InvalidOperationException($"calibration.planar pair {i} contains NaN/Infinity; point indices are zero-based and invalid data cannot pass quality gates.");
            if (Math.Abs(pair.ImageX) > 1e9 || Math.Abs(pair.ImageY) > 1e9 || Math.Abs(pair.WorldX) > 1e9 || Math.Abs(pair.WorldY) > 1e9)
                throw new InvalidOperationException(
                    $"calibration.planar pair {i} coordinates exceed +/-1e9; check that image pixels and world units were not swapped or scaled incorrectly.");
        }
        var minHullAreaRatio = node.GetDouble("minHullAreaRatio", 0.0001);
        if (!double.IsFinite(minHullAreaRatio) || minHullAreaRatio is < 0 or > 1)
            throw new InvalidOperationException("calibration.planar minHullAreaRatio must be finite and between 0 and 1.");
        var scaleChecks = CalibrationPlanarInsights.ParseScaleChecks(node.GetString("scaleCheckJson", "[]"));
        var maxRelativeScaleError = CoordinateValidation.RequireFinite(node.GetDouble("maxRelativeScaleError", 0), "maxRelativeScaleError");
        var imageDistribution = AnalyzeDistribution(pairs.Select(p => (p.ImageX, p.ImageY)).ToArray(), minHullAreaRatio, "image");
        var worldDistribution = AnalyzeDistribution(pairs.Select(p => (p.WorldX, p.WorldY)).ToArray(), minHullAreaRatio, "world");
        var transform=CalibrationMath.SolveHomography(pairs,source,target,unit,cancellationToken);
        var det=CoordinateValidation.ValidateTransform(transform,"calibration.planar result");
        var residuals=pairs.Select((p,index)=>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var predicted=transform.Apply(new VisionPoint2D(p.ImageX,p.ImageY));
            var dx=predicted.X-p.WorldX; var dy=predicted.Y-p.WorldY;
            return new { pairIndex=index, imageX=p.ImageX, imageY=p.ImageY, worldX=p.WorldX, worldY=p.WorldY,
                predictedX=predicted.X, predictedY=predicted.Y, dx, dy, error=CalibrationMath.Distance(dx,dy) };
        }).ToArray();
        var errors=residuals.Select(residual=>residual.error).ToArray();
        if (errors.Any(e=>!double.IsFinite(e))) throw new InvalidOperationException("calibration.planar produced non-finite residuals.");
        var rmse=CalibrationMath.RootMeanSquare(errors); var max=errors.Max(); var worst=Array.IndexOf(errors,max);
        var maxRmse=CoordinateValidation.RequireFinite(node.GetDouble("maxRmse",0),"maxRmse");
        var maxPointError=CoordinateValidation.RequireFinite(node.GetDouble("maxPointError",0),"maxPointError");
        if (maxRmse < 0 || maxPointError < 0) throw new InvalidOperationException("calibration.planar maxRmse and maxPointError must be >= 0 (0 disables the gate).");
        if (maxRmse > 0 && rmse > maxRmse) throw new InvalidOperationException($"calibration.planar RMSE {rmse:F6} {unit} exceeds maxRmse {maxRmse:F6} {unit}.");
        if (maxPointError > 0 && max > maxPointError) throw new InvalidOperationException($"calibration.planar pair {worst} error {max:F6} {unit} exceeds maxPointError {maxPointError:F6} {unit}.");
        var scaleCheck = CalibrationPlanarInsights.EvaluateScale(transform, scaleChecks, pairs, maxRelativeScaleError);
        var imageHull = CalibrationPlanarInsights.ConvexHull(pairs.Select(pair => (pair.ImageX, pair.ImageY)).ToArray());
        var worldHull = CalibrationPlanarInsights.ConvexHull(pairs.Select(pair => (pair.WorldX, pair.WorldY)).ToArray());
        var frameSignature = CalibrationPlanarInsights.DescribeFrame(transform);
        var worldFrameContract = CalibrationPlanarInsights.ResolveWorldFrameContract(
            node.GetString("worldFrameContractJson", ""), transform, frameSignature, Type);
        var worldFrameContractJson = worldFrameContract.ToJson();
        var overlays = CalibrationPlanarInsights.BuildOverlays(
            residuals.Select(residual => (residual.pairIndex, residual.imageX, residual.imageY, residual.dx, residual.dy)).ToArray(),
            transform, imageHull, worst);
        var residualsJson=JsonSerializer.Serialize(residuals);
        var diag=CoordinateValidation.Diagnostics(Type,("pointCount",pairs.Count),("rmse",rmse),("maxError",max),("worstPairIndex",worst),("maxRmse",maxRmse),("maxPointError",maxPointError),("maxRelativeScaleError",maxRelativeScaleError),("determinant",det),("sourceFrame",source),("targetFrame",target),("unit",unit),("gateUnit",unit),("minHullAreaRatio",minHullAreaRatio),("imageDistribution",imageDistribution),("worldDistribution",worldDistribution),("extrapolationPolicy","outside-coverage-is-extrapolation"),("imageCoverage",CalibrationPlanarInsights.CoveragePayload(imageHull)),("worldCoverage",CalibrationPlanarInsights.CoveragePayload(worldHull)),("frameSignature",CalibrationPlanarInsights.FramePayload(frameSignature)),("worldFrameContract",worldFrameContract),("imageCoordinateConvention","X right, Y down (px)"),("angleUnit","deg"),("scaleCheck",CalibrationPlanarInsights.ScalePayload(scaleCheck)));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string,VisionValue>{{"transform",VisionValue.Transform(transform)},{"rmse",VisionValue.Double(rmse)},{"maxError",VisionValue.Double(max)},{"pointCount",VisionValue.Integer(pairs.Count)},{"worstPairIndex",VisionValue.Integer(worst)},{"residualsJson",VisionValue.String(residualsJson)},{"worldFrameContractJson",VisionValue.String(worldFrameContractJson)},{"diagnostics",VisionValue.String(diag)}},
            new Dictionary<string,object?>{{"points",pairs.Count},{"sourceFrame",source},{"targetFrame",target},{"unit",unit},{"gateUnit",unit},{"minHullAreaRatio",minHullAreaRatio},{"imageDistribution",imageDistribution},{"worldDistribution",worldDistribution},{"assetId",string.IsNullOrWhiteSpace(node.GetString("assetId",""))?null:node.GetString("assetId","")},{"assetVersion",assetVersion>0?assetVersion:null},{"rmse",Math.Round(rmse,6)},{"maxError",Math.Round(max,6)},{"worstPairIndex",worst},{"worldFrameContract",worldFrameContract},{"worldFrameContractJson",worldFrameContractJson},{"scaleCheck",scaleCheck is null ? null : new { scaleCheck.IndependentCount, scaleCheck.ReusedFitCount, scaleCheck.MaxRelativeError, scaleCheck.WorstIndex }},{"residualsJson",residualsJson},{"diagnostics",diag}},
            overlays));
    }
    private static object AnalyzeDistribution((double X, double Y)[] points, double minHullAreaRatio, string space)
    {
        var minX = points.Min(point => point.X); var maxX = points.Max(point => point.X);
        var minY = points.Min(point => point.Y); var maxY = points.Max(point => point.Y);
        var boundingBoxArea = Math.Abs((maxX - minX) * (maxY - minY));
        var hullArea = ConvexHullArea(points);
        var hullAreaRatio = boundingBoxArea <= 1e-30 ? 0 : hullArea / boundingBoxArea;
        if (minHullAreaRatio > 0 && hullAreaRatio < minHullAreaRatio)
            throw new InvalidOperationException($"calibration.planar {space} points are nearly collinear or degenerate (hull/bbox area ratio {hullAreaRatio:0.#####} < minHullAreaRatio {minHullAreaRatio:0.#####}); use points covering the image/workpiece corners.");
        var centerX = points.Average(point => point.X); var centerY = points.Average(point => point.Y);
        var radii = points.Select(point => Math.Sqrt(Math.Pow(point.X - centerX, 2) + Math.Pow(point.Y - centerY, 2))).OrderBy(value => value).ToArray();
        var medianRadius = radii.Length % 2 == 1 ? radii[radii.Length / 2] : (radii[radii.Length / 2 - 1] + radii[radii.Length / 2]) / 2;
        var outlierSensitivity = medianRadius <= 1e-15 ? 0 : radii[^1] / medianRadius;
        return new
        {
            minX, maxX, minY, maxY, boundingBoxArea, hullArea, hullAreaRatio, outlierSensitivity
        };
    }

    private static double ConvexHullArea((double X, double Y)[] points)
        => CalibrationPlanarInsights.HullArea(CalibrationPlanarInsights.ConvexHull(points));
}
public sealed class TransformPointNode : IVisionNodeExecutor
{
    public string Type => "coordinate.transformPoint";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var p=CoordinateValidation.RequireFinitePoint(context.Require<VisionPoint2D>("point"),"point");
        var t=context.Require<VisionTransform2D>("transform");
        var det=CoordinateValidation.ValidateTransform(t,"transform");
        var q=CoordinateValidation.RequireFinitePoint(t.Apply(p),"transformed point");
        CoordinateValidation.RequireMagnitude(q.X,"transformed point.x",1e12); CoordinateValidation.RequireMagnitude(q.Y,"transformed point.y",1e12);
        var timestamp = CoordinateLiteral.ReadTimestamp(node, Type);
        var world=new VisionCoordinatePoint2D(q.X,q.Y,t.TargetFrame,t.TargetUnit,0,timestamp,true,default);
        var sourceImageId=CoordinateValidation.RequireNonEmpty(context.TryGetValue("sourceImageId",out var sourceValue)?sourceValue.Require<string>("sourceImageId"):node.GetString("sourceImageId","unattributed"),"sourceImageId");
        var transformId=CoordinateValidation.RequireNonEmpty(node.Id,"transformId");
        var provenanceComplete = !sourceImageId.Equals("unattributed", StringComparison.OrdinalIgnoreCase);
        var diag=CoordinateValidation.Diagnostics(Type,("inputX",p.X),("inputY",p.Y),("outputX",q.X),("outputY",q.Y),("determinant",det),("targetFrame",t.TargetFrame),("unit",t.TargetUnit),("sourceImageId",sourceImageId),("transformId",transformId),("provenanceComplete",provenanceComplete),("timestamp",timestamp?.ToString("o") ?? ""),("conditionNumber",CoordinateValidation.ConditionNumber(t)),("transformType",CoordinateValidation.MatrixType(t)));
        var coordinateJson = world.ToUnified().ToJson();
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string,VisionValue>{{"point",VisionValue.CoordinatePoint(world)},{"x",VisionValue.Double(q.X)},{"y",VisionValue.Double(q.Y)},{"frame",VisionValue.String(t.TargetFrame)},{"unit",VisionValue.String(t.TargetUnit)},{"sourceImageId",VisionValue.String(sourceImageId)},{"sourcePixelX",VisionValue.Double(p.X)},{"sourcePixelY",VisionValue.Double(p.Y)},{"transformId",VisionValue.String(transformId)},{"provenanceComplete",VisionValue.Boolean(provenanceComplete)},{"coordinateJson",VisionValue.String(coordinateJson)},{"diagnostics",VisionValue.String(diag)}},new Dictionary<string,object?>{{"point",$"({q.X:0.###},{q.Y:0.###}) {t.TargetUnit}"},{"frame",t.TargetFrame},{"sourceImageId",sourceImageId},{"transformId",transformId},{"provenanceComplete",provenanceComplete},{"coordinateJson",coordinateJson},{"diagnostics",diag}}));
    }
}
public sealed class TransformLineNode : IVisionNodeExecutor
{
    public string Type => "coordinate.transformLine";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var line=context.Require<VisionLine2D>("line");
        var inputLength=CoordinateValidation.RequireLine(line,"line");
        var t=context.Require<VisionTransform2D>("transform");
        var det=CoordinateValidation.ValidateTransform(t,"transform");
        // 投影变换的直线像可能穿过无穷远线：端点各自有限并不代表整段都有效。
        var wStart = t.H20 * line.Start.X + t.H21 * line.Start.Y + t.H22;
        var wEnd = t.H20 * line.End.X + t.H21 * line.End.Y + t.H22;
        if (!double.IsFinite(wStart) || !double.IsFinite(wEnd) || wStart == 0 || wEnd == 0 ||
            Math.Sign(wStart) != Math.Sign(wEnd))
            throw new InvalidOperationException(
                $"coordinate.transformLine.projectivePoleCrossing: the segment crosses the line at infinity (w={wStart:0.####e0}..{wEnd:0.####e0}); endpoint interpolation cannot represent the complete image. Split the line or use an affine transform.");
        var a=CoordinateValidation.RequireFinitePoint(t.Apply(line.Start),"transformed line.start");
        var b=CoordinateValidation.RequireFinitePoint(t.Apply(line.End),"transformed line.end");
        var wl=new VisionCoordinateLine2D(new(a.X,a.Y,t.TargetFrame,t.TargetUnit),new(b.X,b.Y,t.TargetFrame,t.TargetUnit));
        if (!double.IsFinite(wl.Length) || wl.Length < 1e-9) throw new InvalidOperationException("coordinate.transformLine produced a degenerate transformed line.");
        var minLength=node.GetDouble("minLength",0);
        if (!double.IsFinite(minLength) || minLength < 0) throw new InvalidOperationException("coordinate.transformLine minLength must be finite and >= 0.");
        if (minLength > 0 && wl.Length < minLength)
            throw new InvalidOperationException($"coordinate.transformLine produced length {wl.Length:0.###} {t.TargetUnit}, below minLength {minLength:0.###}.");
        var angle=VisionTransform2D.NormalizeAngleDeg(Math.Atan2(b.Y-a.Y,b.X-a.X)*180/Math.PI);
        CoordinateValidation.RequireFinite(angle,"transformed line.angleDeg");
        var diag=CoordinateValidation.Diagnostics(Type,("inputLength",inputLength),("outputLength",wl.Length),("minLength",minLength),("minLengthStage","target"),("angleDeg",angle),("angleInterval","(-180,180]"),("endpointOrder","Start->End"),("determinant",det),("projectiveWStart",wStart),("projectiveWEnd",wEnd),("targetFrame",t.TargetFrame),("unit",t.TargetUnit));
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string,VisionValue>{{"line",VisionValue.CoordinateLine(wl)},{"length",VisionValue.Measurement(new(wl.Length,t.TargetUnit,"Distance"))},{"lengthValue",VisionValue.Double(wl.Length)},{"angleDeg",VisionValue.Double(angle)},{"frame",VisionValue.String(t.TargetFrame)},{"unit",VisionValue.String(t.TargetUnit)},{"diagnostics",VisionValue.String(diag)}},new Dictionary<string,object?>{{"length",Math.Round(wl.Length,4)},{"unit",t.TargetUnit},{"frame",t.TargetFrame},{"diagnostics",diag}}));
    }
}
public sealed class TransformPoseNode : IVisionNodeExecutor
{
    public string Type => "coordinate.transformPose";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var pose=context.Require<VisionPose2D>("pose");
        CoordinateValidation.RequireFinite(pose.X,"pose.x"); CoordinateValidation.RequireFinite(pose.Y,"pose.y"); CoordinateValidation.RequireFinite(pose.ThetaDeg,"pose.thetaDeg");
        var t=context.Require<VisionTransform2D>("transform");
        var det=CoordinateValidation.ValidateTransform(t,"transform");
        var handednessChanged = det < 0;
        if (handednessChanged && !node.GetBool("allowReflection", false))
            throw new InvalidOperationException(
                $"coordinate.transformPose.handednessChanged: determinant {det:0.####} is negative, so the transform mirrors orientation. Set allowReflection=true only when the mirror is intentional.");
        var q=CoordinateValidation.RequireFinitePoint(t.Apply(new VisionPoint2D(pose.X,pose.Y)),"transformed pose");
        var angle=CoordinateValidation.RequireFinite(t.ApplyAngleDeg(new VisionPoint2D(pose.X,pose.Y),pose.ThetaDeg),"transformed pose.thetaDeg");
        var timestamp = CoordinateLiteral.ReadTimestamp(node, Type);
        var world=new VisionCoordinatePose2D(q.X,q.Y,angle,t.TargetFrame,t.TargetUnit,0,timestamp,true,default);
        var diag=CoordinateValidation.Diagnostics(Type,("sourcePixelX",pose.X),("sourcePixelY",pose.Y),("inputThetaDeg",pose.ThetaDeg),("outputX",q.X),("outputY",q.Y),("outputThetaDeg",angle),("determinant",det),("handedness",handednessChanged?"mirrored":"preserved"),("handednessChanged",handednessChanged),("targetFrame",t.TargetFrame),("unit",t.TargetUnit),("transformId",node.Id),("timestamp",timestamp?.ToString("o") ?? ""),("transformType",CoordinateValidation.MatrixType(t)),("conditionNumber",CoordinateValidation.ConditionNumber(t)),("orientationRule","Jacobian local-X-axis mapping"),("angleInterval","(-180,180]"));
        var coordinateJson = world.ToUnified().ToJson();
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string,VisionValue>{{"pose",VisionValue.CoordinatePose(world)},{"x",VisionValue.Double(q.X)},{"y",VisionValue.Double(q.Y)},{"thetaDeg",VisionValue.Double(angle)},{"frame",VisionValue.String(t.TargetFrame)},{"unit",VisionValue.String(t.TargetUnit)},{"handednessChanged",VisionValue.Boolean(handednessChanged)},{"coordinateJson",VisionValue.String(coordinateJson)},{"diagnostics",VisionValue.String(diag)}},new Dictionary<string,object?>{{"x",Math.Round(q.X,4)},{"y",Math.Round(q.Y,4)},{"thetaDeg",Math.Round(angle,4)},{"frame",t.TargetFrame},{"unit",t.TargetUnit},{"handednessChanged",handednessChanged},{"coordinateJson",coordinateJson},{"diagnostics",diag}}));
    }
}
public sealed class CoordinatePointNode : IVisionNodeExecutor
{
    public string Type => "coordinate.point";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var literal = CoordinateLiteral.Point(context, node, 20, 10, "Workpiece");
        var metadata = CoordinateLiteral.ReadMetadata(node, literal.Frame, literal.Unit, Type);
        var p = literal with
        {
            Timestamp = metadata.Timestamp,
            Valid = metadata.Valid,
            Uncertainty = metadata.Uncertainty
        };
        CoordinateValidation.RequireFinitePoint(p, "point");
        CoordinateValidation.RequireFrame(p.Frame, "point.frame");
        CoordinateValidation.RequireUnit(p.Unit, "point.unit");
        if (Math.Abs(p.X) > 1e9 || Math.Abs(p.Y) > 1e9)
            throw new InvalidOperationException("coordinate.point coordinates must be within +/-1e9.");
        var frameValidation = CoordinateLiteral.FrameValidationState(context, p.Frame);
        if (frameValidation == "unverified" && node.GetBool("requireVerifiedFrame", false))
            throw new InvalidOperationException(
                $"coordinate.point frame '{p.Frame}' is unverified because no frame tree is connected; connect a tree or disable requireVerifiedFrame.");
        var diag = CoordinateValidation.Diagnostics(Type, ("x", p.X), ("y", p.Y), ("frame", p.Frame), ("unit", p.Unit),
            ("magnitude", double.Hypot(p.X, p.Y)), ("frameValidation", frameValidation),
            ("timestamp", p.Timestamp?.ToString("o") ?? ""), ("valid", p.Valid),
            ("sigmaX", p.Uncertainty?.SigmaX ?? 0), ("sigmaY", p.Uncertainty?.SigmaY ?? 0), ("sigmaZ", p.Uncertainty?.SigmaZ ?? 0),
            ("frameContractDefined", metadata.FrameContract is not null),
            ("unverifiedPolicy", "publish with frameValidation=unverified unless requireVerifiedFrame=true"),
            ("sources", CoordinateLiteral.Sources(context, "x", "y")));
        var coordinateJson = p.ToUnified().ToJson();
        var frameContractJson = metadata.FrameContract?.ToJson() ?? "";
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["point"] = VisionValue.CoordinatePoint(p), ["x"] = VisionValue.Double(p.X), ["y"] = VisionValue.Double(p.Y),
                ["frame"] = VisionValue.String(p.Frame), ["unit"] = VisionValue.String(p.Unit), ["frameValidation"] = VisionValue.String(frameValidation),
                ["coordinateJson"] = VisionValue.String(coordinateJson), ["frameContractJson"] = VisionValue.String(frameContractJson),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["point"] = $"({p.X:0.###},{p.Y:0.###}) {p.Unit}", ["frame"] = p.Frame, ["unit"] = p.Unit,
                ["frameValidation"] = frameValidation, ["coordinateJson"] = coordinateJson,
                ["frameContractJson"] = frameContractJson, ["diagnostics"] = diag
            }));
    }
}

public sealed class CoordinateDistanceNode : IVisionNodeExecutor
{
    public string Type => "coordinate.distance";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        cancellationToken.ThrowIfCancellationRequested();
        if (context is null) throw new ArgumentNullException(nameof(context));

var a=CoordinateValidation.RequireFinitePoint(context.Require<VisionCoordinatePoint2D>("pointA"),"pointA");
        var b=CoordinateValidation.RequireFinitePoint(context.Require<VisionCoordinatePoint2D>("pointB"),"pointB");
        if(!string.Equals(a.Frame,b.Frame,StringComparison.OrdinalIgnoreCase)||!string.Equals(a.Unit,b.Unit,StringComparison.OrdinalIgnoreCase))
        {
            var mismatches = new List<string>();
            if (!string.Equals(a.Frame,b.Frame,StringComparison.OrdinalIgnoreCase)) mismatches.Add("frame");
            if (!string.Equals(a.Unit,b.Unit,StringComparison.OrdinalIgnoreCase)) mismatches.Add("unit");
            throw new InvalidOperationException($"coordinate.distance mismatch ({string.Join(",",mismatches)}): A frame='{a.Frame}' unit='{a.Unit}'; B frame='{b.Frame}' unit='{b.Unit}'. Automatic conversion is not allowed.");
        }
        var dx=CoordinateValidation.RequireFinite(b.X-a.X,"distance.dx"); var dy=CoordinateValidation.RequireFinite(b.Y-a.Y,"distance.dy");
        var metric=node.GetString("metric","euclidean").Trim().ToLowerInvariant();
        var d=metric switch { "euclidean" => double.Hypot(dx, dy), "manhattan" => Math.Abs(dx)+Math.Abs(dy), _ => throw new InvalidOperationException("coordinate.distance metric must be euclidean or manhattan.") };
        if (!double.IsFinite(d)) throw new InvalidOperationException("coordinate.distance produced a non-finite distance.");
        var coincidenceTolerance = node.GetDouble("coincidenceTolerance", 0);
        if (!double.IsFinite(coincidenceTolerance) || coincidenceTolerance < 0)
            throw new InvalidOperationException("coordinate.distance coincidenceTolerance must be finite and >= 0 (0 = coincident only when distance is exactly zero).");
        var coincident = coincidenceTolerance > 0 ? d <= coincidenceTolerance : d == 0;
        var diag=CoordinateValidation.Diagnostics(Type,("dx",dx),("dy",dy),("distance",d),("metric",metric),("frame",a.Frame),("unit",a.Unit),("coincident",coincident),("coincidenceTolerance",coincidenceTolerance),
            ("dxContract","B.x-A.x"),("dyContract","B.y-A.y"),("start",$"{a.X},{a.Y}"),("end",$"{b.X},{b.Y}"));
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string,VisionValue>{{"measurement",VisionValue.Measurement(new(d,a.Unit,"Distance") { Start=$"{a.Frame}:{a.X},{a.Y}", End=$"{b.Frame}:{b.X},{b.Y}", Metric=metric })},{"distance",VisionValue.Double(d)},{"dx",VisionValue.Double(dx)},{"dy",VisionValue.Double(dy)},{"coincident",VisionValue.Boolean(coincident)},{"diagnostics",VisionValue.String(diag)}},new Dictionary<string,object?>{{"distance",Math.Round(d,4)},{"unit",a.Unit},{"frame",a.Frame},{"coincident",coincident},{"diagnostics",diag}}));
    }
}

internal static class CoordinateLiteral
{
    /// <summary>Metadata authored on a literal coordinate node, shared by point/point3D/pose.</summary>
    public readonly record struct Metadata(
        DateTimeOffset? Timestamp, bool Valid, VisionCoordinateUncertainty Uncertainty, VisionFrameContract? FrameContract);

    /// <summary>
    /// Read the unified-coordinate metadata fields from node parameters. Empty timestamp means "not stamped";
    /// a supplied timestamp must be ISO-8601 UTC. A frame contract, when supplied, must describe this frame/unit.
    /// </summary>
    /// <summary>Parse the optional ISO-8601 UTC timestamp parameter; empty means not stamped.</summary>
    public static DateTimeOffset? ReadTimestamp(NodeDefinition node, string nodeType)
    {
        var timestampText = node.GetString("timestamp", "").Trim();
        if (timestampText.Length == 0) return null;
        if (!DateTimeOffset.TryParse(timestampText, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeUniversal, out var parsed))
            throw new InvalidOperationException($"{nodeType} timestamp '{timestampText}' is not a valid ISO-8601 timestamp.");
        if (parsed.Offset != TimeSpan.Zero)
            throw new InvalidOperationException($"{nodeType} timestamp must be UTC (Z or +00:00); got '{timestampText}'.");
        return parsed.ToUniversalTime();
    }

    public static Metadata ReadMetadata(NodeDefinition node, string frame, string unit, string nodeType)
    {
        var timestamp = ReadTimestamp(node, nodeType);
        var valid = node.GetBool("valid", true);
        var uncertainty = new VisionCoordinateUncertainty(
            CoordinateValidation.RequireFinite(node.GetDouble("sigmaX", 0), "sigmaX"),
            CoordinateValidation.RequireFinite(node.GetDouble("sigmaY", 0), "sigmaY"),
            CoordinateValidation.RequireFinite(node.GetDouble("sigmaZ", 0), "sigmaZ"));
        VisionCoordinateUncertainty.RequireWellFormed(uncertainty, nodeType);

        VisionFrameContract? contract = null;
        var contractJson = node.GetString("frameContractJson", "").Trim();
        if (contractJson.Length > 0)
        {
            contract = VisionFrameContract.Parse(contractJson, "frameContractJson");
            if (!contract.Name.Equals(frame, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"{nodeType} frameContractJson describes frame '{contract.Name}' but the point uses '{frame}'.");
            if (!contract.Unit.Equals(unit, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"{nodeType} frameContractJson declares unit '{contract.Unit}' but the point uses '{unit}'.");
            if (VisionCoordinateConventions.IsKnownRobotFrameName(frame)
                && contract.Handedness == VisionCoordinateHandedness.LeftHanded)
                throw new InvalidOperationException(
                    $"{nodeType}.robotHandednessConflict: robot frame '{frame}' uses a right-handed coordinate system, cannot declare LeftHanded.");
        }
        return new Metadata(timestamp, valid, uncertainty, contract);
    }

    public static VisionCoordinatePoint2D Point(NodeExecutionContext context, NodeDefinition node, double defaultX, double defaultY, string defaultFrame)
    {
        var (x, y, frame, unit) = Read(context, node, defaultX, defaultY, defaultFrame, "coordinate.point");
        return new VisionCoordinatePoint2D(x, y, frame, unit);
    }

    public static VisionCoordinatePose2D Pose(NodeExecutionContext context, NodeDefinition node, double defaultX, double defaultY, double defaultTheta, string defaultFrame)
    {
        var (x, y, frame, unit) = Read(context, node, defaultX, defaultY, defaultFrame, "coordinate.pose");
        var theta = Number(context, node, "thetaDeg", defaultTheta, "coordinate.pose");
        return new VisionCoordinatePose2D(x, y, VisionTransform2D.NormalizeAngleDeg(theta), frame, unit);
    }

    private static (double X, double Y, string Frame, string Unit) Read(NodeExecutionContext context, NodeDefinition node, double defaultX, double defaultY, string defaultFrame, string nodeType)
    {
        var x = Number(context, node, "x", defaultX, nodeType);
        var y = Number(context, node, "y", defaultY, nodeType);
        var frame = node.GetString("frame", defaultFrame).Trim();
        if (frame.Length == 0)
            throw new InvalidOperationException($"{nodeType} frame must be non-empty. Connect a frame tree to check the name against known frames.");
        var unitText = node.GetString("unit", "mm");
        var unit = unitText.Trim().ToLowerInvariant();
        if (unit is not ("mm" or "cm" or "m"))
            throw new InvalidOperationException($"{nodeType} unit '{unitText}' is not supported. Allowed units: mm, cm, m.");
        CoordinateValidation.RequireFrameAndUnitConsistent(frame, unit, nodeType);
        if (context.TryGetValue("tree", out var treeValue))
        {
            var tree = treeValue.Require<VisionFrameTree2D>("tree");
            var known = tree.Transforms
                .SelectMany(transform => new[] { transform.SourceFrame, transform.TargetFrame })
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (!known.Any(name => name.Equals(frame, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"{nodeType} frame '{frame}' is not in the connected frame tree. Known frames: {string.Join(", ", known)}.");
        }
        return (x, y, frame, unit);
    }

    public static string FrameValidationState(NodeExecutionContext context, string frame)
        => context.TryGetValue("tree", out _) ? "verified" : "unverified";

    public static object Sources(NodeExecutionContext context, params string[] names)
        => names.ToDictionary(name => name, name => context.TryGetValue(name, out _) ? "port" : "parameter");

    private static double Number(NodeExecutionContext context, NodeDefinition node, string name, double fallback, string nodeType)
    {
        var value = context.TryGetValue(name, out _) ? context.RequireNumber(name) : node.GetDouble(name, fallback);
        if (!double.IsFinite(value))
            throw new InvalidOperationException($"{nodeType} {name} must be a finite number.");
        return value;
    }
}
