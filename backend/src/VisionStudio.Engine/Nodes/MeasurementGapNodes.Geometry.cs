using System.Text.Json;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed class ConstructLineNode : IVisionNodeExecutor
{
    public string Type => "geometry.lineConstruct";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var operation = node.GetString("operation", "perpendicular").Trim().ToLowerInvariant();
        var offsetParam = node.GetDouble("offset", 0);
        if (!double.IsFinite(offsetParam)) throw new InvalidOperationException("geometry.lineConstruct offset must be finite.");
        var span = node.GetDouble("spanScale", 1);
        if (!double.IsFinite(span) || span is <= 0 or > 100) throw new InvalidOperationException("geometry.lineConstruct spanScale must be within 0.01..100.");

        VisionLine2D? line = context.TryGetValue("line", out var lineValue) ? lineValue.Require<VisionLine2D>("line") : null;
        VisionLine2D? line2 = context.TryGetValue("line2", out var line2Value) ? line2Value.Require<VisionLine2D>("line2") : null;
        VisionPoint2D? point = context.TryGetValue("point", out var pointValue) ? pointValue.Require<VisionPoint2D>("point") : null;
        VisionCircle? circle = context.TryGetValue("circle", out var circleValue) ? circleValue.Require<VisionCircle>("circle") : null;

        VisionLine2D result; VisionLine2D? second = null; double? reportedOffset = null; double? angle = null;
        switch (operation)
        {
            case "perpendicular":
            {
                var (source, dx, dy, length) = RequireLine(line, "perpendicular needs a line input.");
                if (point is not { } p) throw new InvalidOperationException("geometry.lineConstruct perpendicular needs a point input.");
                ToleranceGeometry.Finite(p.X, p.Y);
                var half = length * span / 2;
                // 过点的法向线段：方向取源线左法向
                result = new VisionLine2D(new VisionPoint2D(p.X + dy * half, p.Y - dx * half),
                    new VisionPoint2D(p.X - dy * half, p.Y + dx * half));
                angle = NormalizeDeg(Math.Atan2(result.End.Y - result.Start.Y, result.End.X - result.Start.X) * 180 / Math.PI);
                break;
            }
            case "parallel":
            {
                var (source, dx, dy, length) = RequireLine(line, "parallel needs a line input.");
                double signed;
                if (point is { } p)
                {
                    ToleranceGeometry.Finite(p.X, p.Y);
                    signed = (p.X - source.Start.X) * -dy + (p.Y - source.Start.Y) * dx;
                }
                else signed = offsetParam;
                // 左法向 (-dy, dx) 平移；signed 为点到源线的有符号距离，因此 point 与 offset 走同一条路径
                result = new VisionLine2D(
                    new VisionPoint2D(source.Start.X - dy * signed, source.Start.Y + dx * signed),
                    new VisionPoint2D(source.End.X - dy * signed, source.End.Y + dx * signed));
                reportedOffset = signed;
                angle = NormalizeDeg(Math.Atan2(result.End.Y - result.Start.Y, result.End.X - result.Start.X) * 180 / Math.PI);
                break;
            }
            case "midline":
            {
                var (a, ax, ay, al) = RequireLine(line, "midline needs line and line2 inputs.");
                var (b, bx, by, bl) = RequireLine(line2, "midline needs line and line2 inputs.");
                var dirX = ax + bx; var dirY = ay + by;
                var norm = MeasurementMath.Hypot(dirX, dirY);
                if (norm < 1e-9) throw new InvalidOperationException("geometry.lineConstruct midline is undefined for opposing directions (180 deg).");
                dirX /= norm; dirY /= norm;
                var mid = new VisionPoint2D((a.Start.X + a.End.X + b.Start.X + b.End.X) / 4, (a.Start.Y + a.End.Y + b.Start.Y + b.End.Y) / 4);
                var half = (al + bl) / 4 * span;
                result = new VisionLine2D(new VisionPoint2D(mid.X - dirX * half, mid.Y - dirY * half),
                    new VisionPoint2D(mid.X + dirX * half, mid.Y + dirY * half));
                angle = NormalizeDeg(Math.Atan2(dirY, dirX) * 180 / Math.PI);
                break;
            }
            case "bisector":
            {
                var (a, ax, ay, al) = RequireLine(line, "bisector needs line and line2 inputs.");
                var (b, bx, by, bl) = RequireLine(line2, "bisector needs line and line2 inputs.");
                var cross = ax * by - ay * bx;
                if (Math.Abs(cross) < 1e-9) throw new InvalidOperationException("geometry.lineConstruct bisector needs non-parallel lines.");
                var t = ((b.Start.X - a.Start.X) * by - (b.Start.Y - a.Start.Y) * bx) / cross;
                var apex = new VisionPoint2D(a.Start.X + t * ax, a.Start.Y + t * ay);
                var dirX = ax + bx; var dirY = ay + by; var norm = MeasurementMath.Hypot(dirX, dirY);
                if (norm < 1e-9) { dirX = -ay; dirY = ax; norm = 1; }
                dirX /= norm; dirY /= norm;
                var half = Math.Min(al, bl) / 2 * span;
                result = new VisionLine2D(apex, new VisionPoint2D(apex.X + dirX * 2 * half, apex.Y + dirY * 2 * half));
                angle = NormalizeDeg(Math.Atan2(dirY, dirX) * 180 / Math.PI);
                break;
            }
            case "tangent":
            {
                if (circle is not { } c) throw new InvalidOperationException("geometry.lineConstruct tangent needs a circle input.");
                if (point is not { } p) throw new InvalidOperationException("geometry.lineConstruct tangent needs a point input.");
                ToleranceGeometry.Finite(c.X, c.Y, c.Radius, p.X, p.Y);
                if (c.Radius <= 0) throw new InvalidOperationException("geometry.lineConstruct tangent requires a positive circle radius.");
                var distance = MeasurementMath.Hypot(p.X - c.X, p.Y - c.Y);
                // Scale-aware outside tolerance: a large circle should not reject a point that is
                // separated by a sub-nanometre relative epsilon.
                var outsideEpsilon = 1e-9 * Math.Max(1, Math.Max(c.Radius, distance));
                if (distance <= c.Radius + outsideEpsilon) throw new InvalidOperationException("geometry.lineConstruct tangent needs a point outside the circle.");
                var baseAngle = Math.Atan2(p.Y - c.Y, p.X - c.X);
                var spread = Math.Acos(c.Radius / distance);
                var t1 = new VisionPoint2D(c.X + c.Radius * Math.Cos(baseAngle + spread), c.Y + c.Radius * Math.Sin(baseAngle + spread));
                var t2 = new VisionPoint2D(c.X + c.Radius * Math.Cos(baseAngle - spread), c.Y + c.Radius * Math.Sin(baseAngle - spread));
                result = new VisionLine2D(p, t1); second = new VisionLine2D(p, t2);
                angle = NormalizeDeg(Math.Atan2(t1.Y - p.Y, t1.X - p.X) * 180 / Math.PI);
                break;
            }
            default:
                throw new InvalidOperationException($"geometry.lineConstruct operation '{operation}' is not supported (perpendicular | parallel | midline | bisector | tangent).");
        }

        if (!double.IsFinite(result.Length) || result.Length <= 1e-12)
            throw new InvalidOperationException(
                $"geometry.lineConstruct.degenerateResult: operation '{operation}' produced length {result.Length:0.####e0}; check the input scale/span and offset.");

        var diagnostics = CoordinateValidation.Diagnostics(Type, ("found", true), ("operation", operation),
            ("angleDeg", angle ?? 0), ("length", result.Length), ("offset", reportedOffset ?? 0),
            ("line2Valid", second is not null), ("spanScale", span));
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(true), ["line"] = VisionValue.Line(result),
            ["line2Valid"] = VisionValue.Boolean(second is not null),
            ["angleDeg"] = VisionValue.Double(angle ?? 0), ["length"] = VisionValue.Double(result.Length),
            ["offset"] = VisionValue.Double(reportedOffset ?? 0), ["diagnostics"] = VisionValue.String(diagnostics)
        };
        if (second is { } other) outputs["line2"] = VisionValue.Line(other);
        var overlays = new List<VisionOverlay> { ToleranceGeometry.Segment("constructed", result) };
        if (second is { } secondLine) overlays.Add(ToleranceGeometry.Segment("constructed-2", secondLine));
        return ValueTask.FromResult(new NodeExecutorResult(outputs,
            new Dictionary<string, object?>
            {
                ["found"] = true, ["operation"] = operation, ["angleDeg"] = angle ?? 0, ["length"] = result.Length,
                ["offset"] = reportedOffset, ["unit"] = "px", ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            }, overlays));
    }

    private static (VisionLine2D Line, double Dx, double Dy, double Length) RequireLine(VisionLine2D? line, string message)
    {
        if (line is not { } value) throw new InvalidOperationException("geometry.lineConstruct " + message);
        var (_, dx, dy, length) = ToleranceGeometry.Line(value);
        return (value, dx, dy, length);
    }

    private static double NormalizeDeg(double angle)
    {
        while (angle > 180) angle -= 360;
        while (angle <= -180) angle += 360;
        return angle;
    }
}

public sealed class AffineTransformNode : IVisionNodeExecutor
{
    public string Type => "coordinate.transformAffine";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        return CoordinateNodeDiagnostics.Guard(Type, () => ExecuteCore(context, node, cancellationToken));
    }

    private ValueTask<NodeExecutorResult> ExecuteCore(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var matrixMode = node.GetString("matrixMode", "components").Trim().ToLowerInvariant();
        if (matrixMode is not ("components" or "matrix"))
            throw new InvalidOperationException("coordinate.transformAffine matrixMode must be components or matrix.");
        var matrixOrder = node.GetString("matrixOrder", "rowMajor").Trim().ToLowerInvariant() switch
        {
            "rowmajor" or "row-major" => "rowMajor",
            "columnmajor" or "column-major" => "columnMajor",
            _ => throw new InvalidOperationException("coordinate.transformAffine matrixOrder must be rowMajor or columnMajor.")
        };
        if (matrixMode == "components" && matrixOrder == "columnMajor")
            throw new InvalidOperationException("coordinate.transformAffine matrixOrder must be rowMajor in components mode (columnMajor applies only to matrixJson input).");
        var yAxisDirection = node.GetString("yAxisDirection", "up").Trim().ToLowerInvariant();
        if (yAxisDirection is not ("up" or "down"))
            throw new InvalidOperationException("coordinate.transformAffine yAxisDirection must be up (Cartesian +Y up, CCW positive) or down (image +Y down, clockwise positive).");
        var invert = node.GetBool("invert", false);
        var warnConditionNumber = CoordinateValidation.RequireFinite(node.GetDouble("warnConditionNumber", 1e4), "warnConditionNumber");
        if (warnConditionNumber < 0)
            throw new InvalidOperationException("coordinate.transformAffine warnConditionNumber must be >= 0 (0 disables the near-singular warning).");
        var sourceWidth = ReadDimension(node, "sourceWidth");
        var sourceHeight = ReadDimension(node, "sourceHeight");
        if ((sourceWidth == 0) != (sourceHeight == 0))
            throw new InvalidOperationException("coordinate.transformAffine sourceWidth and sourceHeight must both be > 0 or both be 0 (0 disables validRegion).");

        var sourceFrame = CoordinateValidation.RequireFrame(node.GetString("sourceFrame", "Image"), "sourceFrame");
        var targetFrame = CoordinateValidation.RequireFrame(node.GetString("targetFrame", "World"), "targetFrame");
        var sourceUnit = CoordinateValidation.RequirePixelOrMechanicalUnit(node.GetString("sourceUnit", "px"), "sourceUnit");
        var targetUnit = CoordinateValidation.RequirePixelOrMechanicalUnit(node.GetString("targetUnit", "mm"), "targetUnit");
        CoordinateValidation.RequireFrameAndUnitConsistent(sourceFrame, sourceUnit, Type + ".source");
        CoordinateValidation.RequireFrameAndUnitConsistent(targetFrame, targetUnit, Type + ".target");

        var clockwiseImage = yAxisDirection == "down";
        var rotationSense = clockwiseImage
            ? "clockwise-positive in +Y-down image coordinates"
            : "counter-clockwise-positive in +Y-up Cartesian coordinates";
        var matrixJson = (context.TryGetValue("matrixJson", out var matrixPort)
            ? matrixPort.Require<string>("matrixJson")
            : node.GetString("matrixJson", "")).Trim();

        double h00, h01, h02, h10, h11, h12;
        var matrixResidual = 0d;
        double rawScaleX = 0, rawScaleY = 0, rawRotationDeg = 0, rawTranslateX = 0, rawTranslateY = 0, rawShear = 0;
        if (matrixMode == "matrix")
        {
            if (matrixJson.Length == 0)
                throw new InvalidOperationException("coordinate.transformAffine.matrixInvalid: matrixMode=matrix requires matrixJson with 6 (2x3 row-major) or 9 (3x3 homogeneous) numbers.");
            RejectComponentMixup(context, node);
            (h00, h01, h02, h10, h11, h12, matrixResidual) = ParseAffineMatrix(matrixJson, matrixOrder);
        }
        else
        {
            if (matrixJson.Length > 0)
                throw new InvalidOperationException("coordinate.transformAffine.conflictingInputs: matrixMode=components but matrixJson is supplied; set matrixMode=matrix or clear matrixJson.");
            rawScaleX = Read(context, node, "scaleX", 1);
            rawScaleY = Read(context, node, "scaleY", 1);
            rawRotationDeg = Read(context, node, "rotationDeg", 0);
            rawTranslateX = Read(context, node, "translateX", 0);
            rawTranslateY = Read(context, node, "translateY", 0);
            rawShear = Read(context, node, "shear", 0);
            foreach (var (name, value) in new[] { ("scaleX", rawScaleX), ("scaleY", rawScaleY), ("rotationDeg", rawRotationDeg), ("translateX", rawTranslateX), ("translateY", rawTranslateY), ("shear", rawShear) })
                CoordinateValidation.RequireFinite(value, name);
            if (Math.Abs(rawScaleX) < 1e-12 || Math.Abs(rawScaleY) < 1e-12)
                throw new InvalidOperationException("coordinate.transformAffine rejects a zero scale: a collapsed axis is not an invertible transform.");
            var effectiveRotation = clockwiseImage ? -rawRotationDeg : rawRotationDeg;
            var radians = effectiveRotation * Math.PI / 180;
            var cos = Math.Cos(radians);
            var sin = Math.Sin(radians);
            h00 = cos * rawScaleX;
            h01 = cos * rawShear * rawScaleY - sin * rawScaleY;
            h02 = rawTranslateX;
            h10 = sin * rawScaleX;
            h11 = sin * rawShear * rawScaleY + cos * rawScaleY;
            h12 = rawTranslateY;
        }

        var forward = new VisionTransform2D(sourceFrame, targetFrame, targetUnit, h00, h01, h02, h10, h11, h12, 0, 0, 1, sourceUnit);
        var forwardDet = CoordinateValidation.ValidateTransform(forward, "coordinate.transformAffine forward");
        var forwardCondition = CoordinateValidation.ConditionNumber(forward);
        if (!double.IsFinite(forwardCondition) || forwardCondition > 1e12)
            throw new InvalidOperationException(
                $"coordinate.transformAffine condition number {forwardCondition:0.####e0} exceeds 1e12; scales/shear collapse one axis.");

        VisionTransform2D effective;
        if (invert)
        {
            var invA = h11 / forwardDet;
            var invB = -h01 / forwardDet;
            var invC = -h10 / forwardDet;
            var invD = h00 / forwardDet;
            var invTx = -(invA * h02 + invB * h12);
            var invTy = -(invC * h02 + invD * h12);
            effective = new VisionTransform2D(targetFrame, sourceFrame, sourceUnit, invA, invB, invTx, invC, invD, invTy, 0, 0, 1, targetUnit);
        }
        else effective = forward;
        var determinant = CoordinateValidation.ValidateTransform(effective, "coordinate.transformAffine result");
        var singularityThreshold = CoordinateValidation.SingularityThreshold(effective);
        if (Math.Abs(determinant) < singularityThreshold)
            throw new InvalidOperationException(
                $"coordinate.transformAffine rejects a near-degenerate transform: |det|={Math.Abs(determinant):0.####e0} < scale-aware threshold {singularityThreshold:0.####e0}.");
        var conditionNumber = CoordinateValidation.ConditionNumber(effective);
        if (!double.IsFinite(conditionNumber) || conditionNumber > 1e12)
            throw new InvalidOperationException(
                $"coordinate.transformAffine condition number {conditionNumber:0.####e0} exceeds 1e12; scales/shear collapse one axis.");

        double outScaleX, outScaleY, outRotationDeg, outTranslateX, outTranslateY, outShear;
        var decompositionResidual = 0d;
        if (matrixMode == "components" && !invert)
        {
            outScaleX = rawScaleX; outScaleY = rawScaleY; outRotationDeg = rawRotationDeg;
            outTranslateX = rawTranslateX; outTranslateY = rawTranslateY; outShear = rawShear;
        }
        else
        {
            (outScaleX, outScaleY, outRotationDeg, outTranslateX, outTranslateY, outShear, decompositionResidual) = Decompose(effective, yAxisDirection);
        }
        var closureResidual = invert ? ClosureResidual(forward, effective) : 0d;
        var residual = Math.Max(Math.Max(matrixResidual, decompositionResidual), closureResidual);

        IReadOnlyList<VisionPoint2D>? sourcePoints = null;
        if (context.TryGetValue("points", out var pointsValue))
        {
            sourcePoints = pointsValue.Require<IReadOnlyList<VisionPoint2D>>("points");
            for (var index = 0; index < sourcePoints.Count; index++)
                CoordinateValidation.RequireFinitePoint(sourcePoints[index], $"points[{index}]");
        }
        IReadOnlyList<VisionPoint2D>? mappedPoints = null;
        if (sourcePoints is not null)
        {
            var mapped = new VisionPoint2D[sourcePoints.Count];
            for (var index = 0; index < sourcePoints.Count; index++)
            {
                var point = effective.Apply(sourcePoints[index]);
                CoordinateValidation.RequireFinite(point.X, $"transformedPoints[{index}].x");
                CoordinateValidation.RequireFinite(point.Y, $"transformedPoints[{index}].y");
                if (Math.Abs(point.X) > 1e12 || Math.Abs(point.Y) > 1e12)
                    throw new InvalidOperationException($"coordinate.transformAffine.transformedPoints[{index}] exceeds +/-1e12; check axis order and unit scale.");
                mapped[index] = point;
            }
            mappedPoints = mapped;
        }

        VisionRectangle2D? validRegion = null;
        string? validRegionJson = null;
        double? validArea = null;
        if (sourceWidth > 0 && sourceHeight > 0)
        {
            var corners = new[]
            {
                new VisionPoint2D(0, 0), new VisionPoint2D(sourceWidth, 0),
                new VisionPoint2D(sourceWidth, sourceHeight), new VisionPoint2D(0, sourceHeight)
            };
            var quad = new VisionPoint2D[4];
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
            for (var index = 0; index < 4; index++)
            {
                var mapped = effective.Apply(corners[index]);
                if (!double.IsFinite(mapped.X) || !double.IsFinite(mapped.Y) || Math.Abs(mapped.X) > 1e12 || Math.Abs(mapped.Y) > 1e12)
                    throw new InvalidOperationException($"coordinate.transformAffine.validRegion: corner {index} is non-finite or beyond +/-1e12; check axis order and unit scale.");
                quad[index] = mapped;
                minX = Math.Min(minX, mapped.X); maxX = Math.Max(maxX, mapped.X);
                minY = Math.Min(minY, mapped.Y); maxY = Math.Max(maxY, mapped.Y);
            }
            var twiceArea = 0d;
            for (var index = 0; index < 4; index++)
            {
                var current = quad[index];
                var next = quad[(index + 1) % 4];
                twiceArea += current.X * next.Y - next.X * current.Y;
            }
            var area = Math.Abs(twiceArea) / 2;
            var width = maxX - minX;
            var height = maxY - minY;
            if (!double.IsFinite(area) || !double.IsFinite(width) || !double.IsFinite(height))
                throw new InvalidOperationException("coordinate.transformAffine.validRegion produced non-finite bounds.");
            validArea = area;
            validRegion = new VisionRectangle2D(minX, minY, width, height, 0);
            validRegionJson = JsonSerializer.Serialize(new
            {
                sourceWidth,
                sourceHeight,
                cornerOrder = "x0y0 -> x1y0 -> x1y1 -> x0y1",
                quad = quad.Select(point => new { x = point.X, y = point.Y }).ToArray(),
                boundingBox = new { x = minX, y = minY, width, height, angleDeg = 0 },
                area,
                mirrored = determinant < 0,
                direction = invert ? "inverse" : "forward",
                targetFrame = effective.TargetFrame,
                unit = effective.TargetUnit
            });
        }

        var canonicalMatrixJson = JsonSerializer.Serialize(new
        {
            order = "rowMajor",
            rows = 2,
            cols = 3,
            values = new[] { effective.H00, effective.H01, effective.H02, effective.H10, effective.H11, effective.H12 }
        });
        var decompositionConvention = clockwiseImage
            ? "p'=R(-rotationDeg)*[[scaleX,shear*scaleY],[0,scaleY]]*p+t; +Y down (image), positive rotationDeg is clockwise on screen; components describe the emitted transform"
            : "p'=R(rotationDeg)*[[scaleX,shear*scaleY],[0,scaleY]]*p+t; +Y up (Cartesian), positive rotationDeg is CCW; components describe the emitted transform";
        var diagnostics = CoordinateValidation.Diagnostics(Type,
            ("determinant", determinant), ("conditionNumber", conditionNumber), ("singularityThreshold", singularityThreshold),
            ("scaleX", outScaleX), ("scaleY", outScaleY), ("rotationDeg", outRotationDeg),
            ("translateX", outTranslateX), ("translateY", outTranslateY), ("shear", outShear),
            ("sourceFrame", effective.SourceFrame), ("targetFrame", effective.TargetFrame),
            ("sourceUnit", effective.SourceUnit), ("targetUnit", effective.TargetUnit),
            ("matrixMode", matrixMode), ("matrixOrder", matrixOrder), ("inverted", invert),
            ("yAxisDirection", yAxisDirection), ("rotationSense", rotationSense),
            ("matrix2x3", new[] { new[] { effective.H00, effective.H01, effective.H02 }, new[] { effective.H10, effective.H11, effective.H12 } }),
            ("matrixColumnMajor2x3", new[] { effective.H00, effective.H10, effective.H01, effective.H11, effective.H02, effective.H12 }),
            ("forwardDeterminant", forwardDet), ("forwardConditionNumber", forwardCondition),
            ("residual", residual), ("warnConditionNumber", warnConditionNumber),
            ("convention", decompositionConvention), ("shearConvention", "x' = x + shear*y applied before scale and rotation; y uses scaleY"),
            ("matrixLabelConvention", "row-major flat [a,b,tx,c,d,ty] => x'=a*x+b*y+tx, y'=c*x+d*y+ty; column vectors; matrixOrder only describes input layout"),
            ("validRegionComputed", validRegion is not null), ("sourceWidth", sourceWidth), ("sourceHeight", sourceHeight),
            ("transformedPointCount", mappedPoints?.Count ?? 0),
            ("sources", CoordinateLiteral.Sources(context, "scaleX", "scaleY", "rotationDeg", "translateX", "translateY", "shear", "matrixJson", "points")));
        var warnings = CoordinateWarnings.Collect(
            (determinant < 0, CoordinateWarnings.HandednessChanged),
            (CoordinateValidation.MatrixType(effective) != "rigid", CoordinateWarnings.NonRigidTransform),
            (warnConditionNumber > 0 && conditionNumber > warnConditionNumber, CoordinateWarnings.NearSingularMatrix));
        var envelope = new CoordinateEnvelope
        {
            SourceFrame = effective.SourceFrame, TargetFrame = effective.TargetFrame, Unit = effective.TargetUnit,
            TransformPath = $"{effective.SourceFrame} -> {effective.TargetFrame}", ConditionNumber = conditionNumber,
            Residual = residual, Warnings = warnings
        };
        var outputs = new Dictionary<string, VisionValue>
        {
            ["transform"] = VisionValue.Transform(effective), ["determinant"] = VisionValue.Double(determinant),
            ["conditionNumber"] = VisionValue.Double(conditionNumber),
            ["scaleX"] = VisionValue.Double(outScaleX), ["scaleY"] = VisionValue.Double(outScaleY),
            ["rotationDeg"] = VisionValue.Double(outRotationDeg), ["translateX"] = VisionValue.Double(outTranslateX),
            ["translateY"] = VisionValue.Double(outTranslateY), ["shear"] = VisionValue.Double(outShear),
            ["sourceFrame"] = VisionValue.String(effective.SourceFrame), ["targetFrame"] = VisionValue.String(effective.TargetFrame),
            ["unit"] = VisionValue.String(effective.TargetUnit),
            ["matrixJson"] = VisionValue.String(canonicalMatrixJson), ["matrixOrder"] = VisionValue.String(matrixOrder),
            ["inverted"] = VisionValue.Boolean(invert), ["yAxisDirection"] = VisionValue.String(yAxisDirection),
            ["pointCount"] = VisionValue.Integer(mappedPoints?.Count ?? 0),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        if (mappedPoints is not null) outputs["transformedPoints"] = VisionValue.PointList(mappedPoints);
        if (validRegion is { } region)
        {
            outputs["validRegion"] = VisionValue.Rectangle(region);
            outputs["validRegionJson"] = VisionValue.String(validRegionJson!);
            outputs["validArea"] = VisionValue.Double(validArea!.Value);
        }
        var summary = new Dictionary<string, object?>
        {
            ["determinant"] = determinant, ["scaleX"] = outScaleX, ["scaleY"] = outScaleY, ["rotationDeg"] = outRotationDeg,
            ["translateX"] = outTranslateX, ["translateY"] = outTranslateY, ["shear"] = outShear,
            ["sourceFrame"] = effective.SourceFrame, ["targetFrame"] = effective.TargetFrame, ["unit"] = effective.TargetUnit,
            ["matrixMode"] = matrixMode, ["matrixOrder"] = matrixOrder, ["inverted"] = invert,
            ["yAxisDirection"] = yAxisDirection, ["pointCount"] = mappedPoints?.Count ?? 0,
            ["matrixJson"] = canonicalMatrixJson,
            ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
        };
        if (validRegion is { } mappedRegion)
        {
            summary["validRegion"] = mappedRegion;
            summary["validRegionJson"] = validRegionJson;
            summary["validArea"] = validArea;
        }
        return ValueTask.FromResult(CoordinateNodeDiagnostics.Finish(Type, new NodeExecutorResult(outputs, summary), envelope));
    }

    private static double ReadDimension(NodeDefinition node, string name)
    {
        var value = node.GetDouble(name, 0);
        if (!double.IsFinite(value) || value < 0 || value > 1e9)
            throw new InvalidOperationException($"coordinate.transformAffine {name} must be finite and within 0..1e9.");
        return value;
    }

    private static void RejectComponentMixup(NodeExecutionContext context, NodeDefinition node)
    {
        string[] components = ["scaleX", "scaleY", "rotationDeg", "translateX", "translateY", "shear"];
        var explicitParameters = components.Where(name => node.Parameters is { } parameters
            && parameters.Keys.Any(key => key.Equals(name, StringComparison.OrdinalIgnoreCase))).ToArray();
        var connected = components.Where(name => context.TryGetValue(name, out _)).ToArray();
        if (explicitParameters.Length > 0 || connected.Length > 0)
            throw new InvalidOperationException(
                $"coordinate.transformAffine.conflictingInputs: matrixMode=matrix cannot be combined with component parameters or inputs ({string.Join(",", explicitParameters.Concat(connected).Distinct(StringComparer.OrdinalIgnoreCase))}); use matrixJson or the components, not both.");
    }

    private static (double A, double B, double Tx, double C, double D, double Ty, double HomogeneousResidual) ParseAffineMatrix(string json, string matrixOrder)
    {
        double[] values;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("coordinate.transformAffine.matrixInvalid: matrixJson must be a flat JSON array of 6 (2x3) or 9 (3x3 homogeneous) numbers; nested arrays are rejected to avoid row/column-major ambiguity.");
            var parsed = new List<double>(9);
            foreach (var element in root.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out var value) || !double.IsFinite(value) || Math.Abs(value) > 1e9)
                    throw new InvalidOperationException("coordinate.transformAffine.matrixInvalid: matrixJson values must be finite numbers within +/-1e9 (no strings, NaN or Infinity).");
                parsed.Add(value);
            }
            values = parsed.ToArray();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"coordinate.transformAffine.matrixInvalid: matrixJson is not valid JSON: {ex.Message}", ex);
        }
        if (values.Length is not (6 or 9))
            throw new InvalidOperationException($"coordinate.transformAffine.matrixInvalid: matrixJson has {values.Length} values; expected 6 (2x3) or 9 (3x3 homogeneous).");
        var columnMajor = matrixOrder == "columnMajor";
        if (values.Length == 9)
        {
            double Get(int row, int column) => columnMajor ? values[column * 3 + row] : values[row * 3 + column];
            var m00 = Get(0, 0); var m01 = Get(0, 1); var m02 = Get(0, 2);
            var m10 = Get(1, 0); var m11 = Get(1, 1); var m12 = Get(1, 2);
            var m20 = Get(2, 0); var m21 = Get(2, 1); var m22 = Get(2, 2);
            var bottomResidual = Math.Max(Math.Abs(m20), Math.Max(Math.Abs(m21), Math.Abs(m22 - 1)));
            if (bottomResidual > 1e-9)
            {
                double Alt(int row, int column) => columnMajor ? values[row * 3 + column] : values[column * 3 + row];
                var altBottom = Math.Max(Math.Abs(Alt(2, 0)), Math.Max(Math.Abs(Alt(2, 1)), Math.Abs(Alt(2, 2) - 1)));
                if (altBottom <= 1e-9)
                    throw new InvalidOperationException(
                        $"coordinate.transformAffine.matrixOrderMismatch: matrixOrder={matrixOrder} leaves the homogeneous row as [{m20},{m21},{m22}] (expected [0,0,1]) while the opposite order is homogeneous; set matrixOrder={(columnMajor ? "rowMajor" : "columnMajor")}. Never mix row-major and column-major matrices.");
                throw new InvalidOperationException(
                    $"coordinate.transformAffine.matrixInvalid: 3x3 matrix must end with homogeneous row [0,0,1] under matrixOrder={matrixOrder}, got [{m20},{m21},{m22}].");
            }
            return (m00, m01, m02, m10, m11, m12, bottomResidual);
        }
        // 2x3: row-major [a,b,tx,c,d,ty]; column-major stacks columns [a,c,b,d,tx,ty].
        return columnMajor
            ? (values[0], values[2], values[4], values[1], values[3], values[5], 0d)
            : (values[0], values[1], values[2], values[3], values[4], values[5], 0d);
    }

    /// <summary>
    /// Canonical decomposition of the emitted transform in the same component convention used by
    /// components mode: A = R(theta) * [[scaleX, shear*scaleY],[0, scaleY]] with scaleX >= 0 and
    /// scaleY carrying reflection sign. rotationDeg is reported in the selected axis convention.
    /// </summary>
    private static (double ScaleX, double ScaleY, double RotationDeg, double TranslateX, double TranslateY, double Shear, double Residual) Decompose(VisionTransform2D transform, string yAxisDirection)
    {
        var a = transform.H00; var b = transform.H01; var c = transform.H10; var d = transform.H11;
        var scaleX = double.Hypot(a, c);
        if (!(scaleX > 0) || !double.IsFinite(scaleX))
            throw new InvalidOperationException("coordinate.transformAffine decomposition failed: first column is degenerate.");
        var determinant = a * d - b * c;
        var scaleY = determinant / scaleX;
        if (!(Math.Abs(scaleY) > 0) || !double.IsFinite(scaleY))
            throw new InvalidOperationException("coordinate.transformAffine decomposition failed: matrix is singular.");
        var mathAngleDeg = Math.Atan2(c, a) * 180 / Math.PI;
        var cos = a / scaleX;
        var sin = c / scaleX;
        var shear = (cos * b + sin * d) / scaleY;
        if (!double.IsFinite(shear))
            throw new InvalidOperationException("coordinate.transformAffine decomposition produced a non-finite shear.");
        var reportedRotationDeg = yAxisDirection == "down"
            ? VisionTransform2D.NormalizeAngleDeg(-mathAngleDeg)
            : VisionTransform2D.NormalizeAngleDeg(mathAngleDeg);
        var radians = mathAngleDeg * Math.PI / 180;
        var rc = Math.Cos(radians);
        var rs = Math.Sin(radians);
        var ra = rc * scaleX;
        var rb = rc * shear * scaleY - rs * scaleY;
        var rc2 = rs * scaleX;
        var rd = rs * shear * scaleY + rc * scaleY;
        var residual = Math.Max(Math.Max(Math.Abs(ra - a), Math.Abs(rb - b)), Math.Max(Math.Abs(rc2 - c), Math.Abs(rd - d)));
        return (scaleX, scaleY, reportedRotationDeg, transform.H02, transform.H12, shear, residual);
    }

    /// <summary>max |effective ∘ forward - identity| over the linear block and translation.</summary>
    private static double ClosureResidual(VisionTransform2D forward, VisionTransform2D inverse)
    {
        var l00 = inverse.H00 * forward.H00 + inverse.H01 * forward.H10;
        var l01 = inverse.H00 * forward.H01 + inverse.H01 * forward.H11;
        var l10 = inverse.H10 * forward.H00 + inverse.H11 * forward.H10;
        var l11 = inverse.H10 * forward.H01 + inverse.H11 * forward.H11;
        var tx = inverse.H00 * forward.H02 + inverse.H01 * forward.H12 + inverse.H02;
        var ty = inverse.H10 * forward.H02 + inverse.H11 * forward.H12 + inverse.H12;
        return Math.Max(Math.Max(Math.Abs(l00 - 1), Math.Abs(l01)), Math.Max(Math.Abs(l10), Math.Max(Math.Abs(l11 - 1), Math.Max(Math.Abs(tx), Math.Abs(ty)))));
    }

    private static double Read(NodeExecutionContext context, NodeDefinition node, string name, double fallback)
        => context.TryGetValue(name, out _) ? context.RequireNumber(name) : node.GetDouble(name, fallback);
}
