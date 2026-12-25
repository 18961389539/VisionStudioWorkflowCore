using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed class FitGeometryNode : IVisionNodeExecutor
{
    public string Type => BuiltInNodeTypes.MeasureFitGeometry;

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var geometryType = (node.GetString("geometryType", "circle") ?? "circle").Trim().ToLowerInvariant();
        if (geometryType is not ("line" or "circle" or "ellipse"))
            throw new InvalidOperationException("measure.fitGeometry geometryType must be line, circle or ellipse.");

        var fitMethodRaw = (node.GetString("fitMethod", "auto") ?? "auto").Trim().ToLowerInvariant();
        if (fitMethodRaw is not ("auto" or "ransac" or "huber" or "tukey" or "taubin" or "tls"))
            throw new InvalidOperationException("measure.fitGeometry fitMethod must be auto, ransac, huber, tukey, taubin or tls.");

        var seedThreshold = node.GetDouble("seedInlierThreshold", 0);
        if (!double.IsFinite(seedThreshold) || seedThreshold < 0)
            throw new InvalidOperationException("measure.fitGeometry seedInlierThreshold must be finite and >= 0.");

        var maxIterations = node.GetInt("maxIterations", 60);
        if (maxIterations is < 1 or > 1000)
            throw new InvalidOperationException("measure.fitGeometry maxIterations must be within 1..1000.");

        var ransacIterations = node.GetInt("ransacIterations", 100);
        if (ransacIterations is < 1 or > 5000)
            throw new InvalidOperationException("measure.fitGeometry ransacIterations must be within 1..5000.");

        var degenerateAxisRatio = node.GetDouble("degenerateAxisRatio", 10000);
        if (!double.IsFinite(degenerateAxisRatio) || degenerateAxisRatio < 0)
            throw new InvalidOperationException("measure.fitGeometry degenerateAxisRatio must be finite and >= 0.");

        var hasPoints = context.TryGetValue("points", out var pointsVal);
        var hasContours = context.TryGetValue("contours", out var contoursVal);
        if (!hasPoints && !hasContours)
            throw new InvalidOperationException("measure.fitGeometry requires either points (PointList) or contours (Contour) input.");

        var defaultSource = hasPoints ? "points" : "contours";
        var meta = UnifiedGeometryFitHelper.ResolveMetadata(context, node, defaultSource);

        VisionPoint2D[] points;
        if (hasPoints)
        {
            var list = pointsVal.Require<IReadOnlyList<VisionPoint2D>>("points");
            points = list.ToArray();
        }
        else
        {
            var contours = contoursVal.Require<IReadOnlyList<VisionContour>>("contours");
            if (contours.Count == 0)
                return ValueTask.FromResult(UnifiedGeometryFitHelper.BuildFailureResult(
                    geometryType, fitMethodRaw, 0, "insufficient-points", false, "none", meta));
            var largest = contours.OrderByDescending(c => c.Area).ThenByDescending(c => c.Points.Count).First();
            points = largest.Points.ToArray();
        }

        double[]? weights = null;
        if (context.TryGetValue("weights", out var weightsVal))
        {
            var wList = weightsVal.Require<IReadOnlyList<double>>("weights");
            if (wList.Count != points.Length)
                throw new InvalidOperationException($"measure.fitGeometry weights length ({wList.Count}) must match point count ({points.Length}).");
            weights = new double[wList.Count];
            for (var i = 0; i < wList.Count; i++)
            {
                if (!double.IsFinite(wList[i]) || wList[i] < 0)
                    throw new InvalidOperationException("measure.fitGeometry weights must be finite and >= 0.");
                weights[i] = wList[i];
            }
        }

        for (var i = 0; i < points.Length; i++)
        {
            if (!double.IsFinite(points[i].X) || !double.IsFinite(points[i].Y))
                return ValueTask.FromResult(UnifiedGeometryFitHelper.BuildFailureResult(
                    geometryType, fitMethodRaw, points.Length, "non-finite-points", true, "non-finite-coordinates", meta));
        }

        return geometryType switch
        {
            "line" => ValueTask.FromResult(ExecuteLine(points, weights, fitMethodRaw, seedThreshold, meta, cancellationToken)),
            "circle" => ValueTask.FromResult(ExecuteCircle(points, weights, fitMethodRaw, seedThreshold, maxIterations, ransacIterations, meta, cancellationToken)),
            "ellipse" => ValueTask.FromResult(ExecuteEllipse(points, weights, fitMethodRaw, seedThreshold, maxIterations, ransacIterations, degenerateAxisRatio, meta, cancellationToken)),
            _ => throw new InvalidOperationException("Unsupported geometryType.")
        };
    }

    private static NodeExecutorResult ExecuteLine(
        VisionPoint2D[] points,
        double[]? weights,
        string fitMethodRaw,
        double seedThreshold,
        GeometryFitContextMetadata meta,
        CancellationToken cancellationToken)
    {
        var method = fitMethodRaw switch
        {
            "auto" or "taubin" => "tukey",
            "ransac" or "huber" or "tukey" or "tls" => fitMethodRaw,
            _ => "tukey"
        };
        if (points.Length < 2)
            return UnifiedGeometryFitHelper.BuildFailureResult("line", method, points.Length, "insufficient-points", false, "none", meta);

        var threshold = seedThreshold > 0 ? seedThreshold : (LineFittingMethods.EstimateResidualThreshold(points, cancellationToken) ?? 2.0);
        if (!LineFittingMethods.TryFit(points, new LineFittingMethods.Options(method, threshold, weights),
            out var fit, out var failureReason, out var isDegenerate, cancellationToken))
        {
            return UnifiedGeometryFitHelper.BuildFailureResult("line", method, points.Length, failureReason, isDegenerate,
                isDegenerate ? failureReason : "none", meta);
        }

        var r = fit!;
        var inlierRatio = points.Length > 0 ? (double)r.InlierCount / points.Length : 0d;
        var outlierCount = points.Length - r.InlierCount;
        var outlierRatio = points.Length > 0 ? (double)outlierCount / points.Length : 0d;
        var (found, reason) = EvaluateCommonGates(r.InlierCount, outlierRatio, r.RmsError, meta);

        var center = new VisionPoint2D(0.5 * (r.Line.Start.X + r.Line.End.X), 0.5 * (r.Line.Start.Y + r.Line.End.Y));
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(found),
            ["reason"] = VisionValue.String(reason),
            ["line"] = VisionValue.Line(r.Line),
            ["center"] = VisionValue.Point(center),
            ["angle"] = VisionValue.Double(r.Line.AngleDeg),
            ["length"] = VisionValue.Double(r.Line.Length),
            ["rmsError"] = VisionValue.Double(r.RmsError),
            ["maxError"] = VisionValue.Double(r.MaxError),
            ["pointCount"] = VisionValue.Integer(points.Length),
            ["inlierCount"] = VisionValue.Integer(r.InlierCount),
            ["outlierCount"] = VisionValue.Integer(outlierCount),
            ["positionStdDev"] = VisionValue.Double(r.PositionStdDev),
            ["fitMethod"] = VisionValue.String(r.Method),
            ["diagnostics"] = VisionValue.String(JsonSerializer.Serialize(new { geometryType = "line", found, reason, rms = r.RmsError, inlierRatio }))
        };
        var summary = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["found"] = found,
            ["reason"] = reason,
            ["pointCount"] = points.Length,
            ["inlierCount"] = r.InlierCount,
            ["outlierCount"] = outlierCount,
            ["fitMethod"] = r.Method
        };
        var unified = new UnifiedGeometryFitResult(
            GeometryType: "line",
            Found: found,
            Center: new UnifiedGeometryPoint(center.X, center.Y),
            Radius: null,
            SemiMajor: null,
            SemiMinor: null,
            Angle: r.Line.AngleDeg,
            Length: r.Line.Length,
            StartPoint: new UnifiedGeometryPoint(r.Line.Start.X, r.Line.Start.Y),
            EndPoint: new UnifiedGeometryPoint(r.Line.End.X, r.Line.End.Y),
            Residual: r.RmsError,
            MaxResidual: r.MaxError,
            InlierRatio: inlierRatio,
            OutlierRatio: outlierRatio,
            Confidence: r.Confidence,
            Uncertainty: new UnifiedGeometryUncertainty(r.PositionStdDev, r.PositionStdDev, Angle: r.AngleStdDevDeg, Offset: r.LineOffsetStdDev),
            PointCount: points.Length,
            InlierCount: r.InlierCount,
            OutlierCount: outlierCount,
            MinValidPoints: meta.MinValidPoints,
            MaxResidualLimit: meta.MaxResidualLimit,
            FitMethod: r.Method,
            IsDegenerate: false,
            DegenerateReason: "none",
            FailureReason: found ? "none" : reason,
            CoordinateSystem: meta.CoordinateSystem,
            CalibrationVersion: meta.CalibrationVersion,
            PointSource: meta.PointSource,
            RoiCropped: meta.RoiCropped);
        UnifiedGeometryFitHelper.ApplyToOutputsAndSummary(outputs, summary, unified);

        var overlays = new List<VisionOverlay>
        {
            new("fitgeom-line", VisionOverlayType.Line, X: r.Line.Start.X, Y: r.Line.Start.Y, X2: r.Line.End.X, Y2: r.Line.End.Y,
                Stroke: found ? "#52c41a" : "#faad14", StrokeWidth: 2, Label: $"line ({r.Line.AngleDeg:0.##}°)")
        };
        return new NodeExecutorResult(outputs, summary, overlays);
    }

    private static NodeExecutorResult ExecuteCircle(
        VisionPoint2D[] points,
        double[]? weights,
        string fitMethodRaw,
        double seedThreshold,
        int maxIterations,
        int ransacIterations,
        GeometryFitContextMetadata meta,
        CancellationToken cancellationToken)
    {
        var fitMethod = fitMethodRaw switch
        {
            "ransac" => "ransacGeometric",
            "huber" or "tukey" or "taubin" or "auto" => "taubin",
            "tls" => "geometric",
            _ => "taubin"
        };
        var outlierMethod = fitMethodRaw switch
        {
            "ransac" => "ransac",
            "huber" => "huber",
            "tukey" => "tukey",
            "tls" => "none",
            _ => "mad"
        };

        if (points.Length < 3)
            return UnifiedGeometryFitHelper.BuildFailureResult("circle", fitMethodRaw, points.Length, "insufficient-points", false, "none", meta);

        var fitPoints = new CircleFitting.CirclePoint[points.Length];
        for (var i = 0; i < points.Length; i++)
            fitPoints[i] = new CircleFitting.CirclePoint(points[i].X, points[i].Y, weights is null ? 1d : weights[i]);

        var result = CircleFitting.TryFit(fitPoints, new CircleFitting.CircleFitOptions
        {
            FitMethod = fitMethod,
            OutlierMethod = outlierMethod,
            MaxIterations = maxIterations,
            SeedInlierThresholdPx = seedThreshold > 0 ? seedThreshold : 2d,
            SeedAttempts = ransacIterations,
            MinInlierCount = Math.Max(3, meta.MinValidPoints)
        }, cancellationToken);

        if (!result.FitFound)
        {
            return UnifiedGeometryFitHelper.BuildFailureResult("circle", fitMethodRaw, points.Length,
                result.FailureReason, result.IsDegenerate, result.IsDegenerate ? result.FailureReason : "none", meta);
        }

        var outlierRatio = points.Length > 0 ? (double)result.OutlierCount / points.Length : 0d;
        var (found, reason) = EvaluateCommonGates(result.InlierCount, outlierRatio, result.RmsError, meta);
        var center = new VisionPoint2D(result.Circle.X, result.Circle.Y);
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(found),
            ["reason"] = VisionValue.String(reason),
            ["circle"] = VisionValue.Circle(result.Circle),
            ["center"] = VisionValue.Point(center),
            ["radius"] = VisionValue.Double(result.Circle.Radius),
            ["radiusUncertainty"] = VisionValue.Double(result.RadiusStdDev),
            ["rmsError"] = VisionValue.Double(result.RmsError),
            ["maxError"] = VisionValue.Double(result.MaxError),
            ["pointCount"] = VisionValue.Integer(points.Length),
            ["inlierCount"] = VisionValue.Integer(result.InlierCount),
            ["outlierCount"] = VisionValue.Integer(result.OutlierCount),
            ["fitMethod"] = VisionValue.String(fitMethodRaw),
            ["diagnostics"] = VisionValue.String(JsonSerializer.Serialize(new { geometryType = "circle", found, reason, rms = result.RmsError, inlierRatio = result.InlierRatio }))
        };
        var summary = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["found"] = found,
            ["reason"] = reason,
            ["pointCount"] = points.Length,
            ["inlierCount"] = result.InlierCount,
            ["outlierCount"] = result.OutlierCount,
            ["fitMethod"] = fitMethodRaw
        };
        var unified = new UnifiedGeometryFitResult(
            GeometryType: "circle",
            Found: found,
            Center: new UnifiedGeometryPoint(center.X, center.Y),
            Radius: result.Circle.Radius,
            SemiMajor: null,
            SemiMinor: null,
            Angle: null,
            Length: null,
            StartPoint: null,
            EndPoint: null,
            Residual: result.RmsError,
            MaxResidual: result.MaxError,
            InlierRatio: result.InlierRatio,
            OutlierRatio: outlierRatio,
            Confidence: result.RadiusConfidence,
            Uncertainty: new UnifiedGeometryUncertainty(result.CenterStdDevX, result.CenterStdDevY, Radius: result.RadiusStdDev),
            PointCount: points.Length,
            InlierCount: result.InlierCount,
            OutlierCount: result.OutlierCount,
            MinValidPoints: meta.MinValidPoints,
            MaxResidualLimit: meta.MaxResidualLimit,
            FitMethod: fitMethodRaw,
            IsDegenerate: result.IsDegenerate,
            DegenerateReason: result.IsDegenerate ? result.FailureReason : "none",
            FailureReason: found ? "none" : reason,
            CoordinateSystem: meta.CoordinateSystem,
            CalibrationVersion: meta.CalibrationVersion,
            PointSource: meta.PointSource,
            RoiCropped: meta.RoiCropped);
        UnifiedGeometryFitHelper.ApplyToOutputsAndSummary(outputs, summary, unified);

        var overlays = new List<VisionOverlay>
        {
            new("fitgeom-circle", VisionOverlayType.Circle, X: result.Circle.X, Y: result.Circle.Y, Radius: result.Circle.Radius,
                Stroke: found ? "#52c41a" : "#faad14", StrokeWidth: 2, Label: $"R={result.Circle.Radius:0.##}")
        };
        return new NodeExecutorResult(outputs, summary, overlays);
    }

    private static NodeExecutorResult ExecuteEllipse(
        VisionPoint2D[] points,
        double[]? weights,
        string fitMethodRaw,
        double seedThreshold,
        int maxIterations,
        int ransacIterations,
        double degenerateAxisRatio,
        GeometryFitContextMetadata meta,
        CancellationToken cancellationToken)
    {
        var method = fitMethodRaw switch
        {
            "ransac" => "ransac",
            "taubin" => "taubin",
            "tls" => "geometric",
            _ => "auto"
        };
        var loss = fitMethodRaw switch
        {
            "tukey" => "tukey",
            "tls" => "none",
            _ => "huber"
        };

        var fit = EllipseFitAlgorithms.Fit(points, new EllipseFitOptions(
            FitMethod: method,
            Loss: loss,
            MaxIterations: maxIterations,
            RansacIterations: ransacIterations,
            OutlierThreshold: seedThreshold,
            MinInlierCount: Math.Max(5, meta.MinValidPoints),
            Weights: weights), cancellationToken);

        var isDegenerate = !fit.Fitted && fit.Reason is "axis-degenerate" or "near-collinear" or "ill-conditioned" or "non-finite-result";
        if (!fit.Fitted || fit.Geometry is null)
        {
            return UnifiedGeometryFitHelper.BuildFailureResult("ellipse", fitMethodRaw, points.Length,
                fit.Reason, isDegenerate, isDegenerate ? fit.Reason : "none", meta);
        }

        var g = fit.Geometry;
        var axisRatio = g.SemiMinor > 0 ? g.SemiMajor / g.SemiMinor : 0d;
        var degenerateExceeded = degenerateAxisRatio > 0 && axisRatio > degenerateAxisRatio + 1e-9;
        var inlierCount = fit.InlierMask.Count(x => x);
        var outlierCount = points.Length - inlierCount;
        var inlierRatio = points.Length > 0 ? (double)inlierCount / points.Length : 0d;
        var outlierRatio = points.Length > 0 ? (double)outlierCount / points.Length : 0d;
        var (found, reason) = degenerateExceeded
            ? (false, "degenerate-ellipse")
            : EvaluateCommonGates(inlierCount, outlierRatio, fit.RmsError, meta);
        var unc = fit.Uncertainty ?? new EllipseUncertainty(0, 0, 0, 0, 90, "unavailable", "[[0,0],[0,0]]", "[[0,0],[0,0]]", 0);

        var rect = new VisionRectangle2D(g.CenterX, g.CenterY, g.SemiMajor * 2, g.SemiMinor * 2, g.AngleDeg);
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(found),
            ["reason"] = VisionValue.String(reason),
            ["rectangle"] = VisionValue.Rectangle(rect),
            ["center"] = VisionValue.Point(new VisionPoint2D(g.CenterX, g.CenterY)),
            ["semiMajor"] = VisionValue.Double(g.SemiMajor),
            ["semiMinor"] = VisionValue.Double(g.SemiMinor),
            ["majorAxisStdDev"] = VisionValue.Double(unc.MajorAxisStdDev),
            ["angle"] = VisionValue.Double(g.AngleDeg),
            ["rmsError"] = VisionValue.Double(fit.RmsError),
            ["maxError"] = VisionValue.Double(fit.MaxRadialError),
            ["pointCount"] = VisionValue.Integer(points.Length),
            ["inlierCount"] = VisionValue.Integer(inlierCount),
            ["outlierCount"] = VisionValue.Integer(outlierCount),
            ["fitMethod"] = VisionValue.String(fit.MethodUsed),
            ["diagnostics"] = VisionValue.String(JsonSerializer.Serialize(new { geometryType = "ellipse", found, reason, rms = fit.RmsError, inlierRatio }))
        };
        var summary = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["found"] = found,
            ["reason"] = reason,
            ["pointCount"] = points.Length,
            ["inlierCount"] = inlierCount,
            ["outlierCount"] = outlierCount,
            ["fitMethod"] = fit.MethodUsed
        };
        var unified = new UnifiedGeometryFitResult(
            GeometryType: "ellipse",
            Found: found,
            Center: new UnifiedGeometryPoint(g.CenterX, g.CenterY),
            Radius: null,
            SemiMajor: g.SemiMajor,
            SemiMinor: g.SemiMinor,
            Angle: g.AngleDeg,
            Length: null,
            StartPoint: null,
            EndPoint: null,
            Residual: fit.RmsError,
            MaxResidual: fit.MaxRadialError,
            InlierRatio: inlierRatio,
            OutlierRatio: outlierRatio,
            Confidence: unc.Confidence,
            Uncertainty: new UnifiedGeometryUncertainty(
                unc.CenterStdDevX,
                unc.CenterStdDevY,
                SemiMajor: unc.MajorAxisStdDev * 0.5,
                SemiMinor: unc.MinorAxisStdDev * 0.5,
                Angle: unc.AngleStdDev),
            PointCount: points.Length,
            InlierCount: inlierCount,
            OutlierCount: outlierCount,
            MinValidPoints: meta.MinValidPoints,
            MaxResidualLimit: meta.MaxResidualLimit,
            FitMethod: fit.MethodUsed,
            IsDegenerate: degenerateExceeded,
            DegenerateReason: degenerateExceeded ? "extreme-axis-ratio" : "none",
            FailureReason: found ? "none" : reason,
            CoordinateSystem: meta.CoordinateSystem,
            CalibrationVersion: meta.CalibrationVersion,
            PointSource: meta.PointSource,
            RoiCropped: meta.RoiCropped);
        UnifiedGeometryFitHelper.ApplyToOutputsAndSummary(outputs, summary, unified);

        var overlays = new List<VisionOverlay>
        {
            new("fitgeom-ellipse", VisionOverlayType.Rectangle, X: g.CenterX, Y: g.CenterY, Width: rect.Width, Height: rect.Height,
                AngleDeg: rect.AngleDeg, Stroke: found ? "#52c41a" : "#faad14", StrokeWidth: 2)
        };
        return new NodeExecutorResult(outputs, summary, overlays);
    }

    private static (bool Found, string Reason) EvaluateCommonGates(
        int inlierCount,
        double outlierRatio,
        double rmsError,
        GeometryFitContextMetadata meta)
    {
        if (meta.MinValidPoints > 0 && inlierCount < meta.MinValidPoints)
            return (false, "insufficient-inliers");
        if (meta.MaxOutlierRatio > 0 && outlierRatio > meta.MaxOutlierRatio + 1e-12)
            return (false, "outlier-ratio-exceeded");
        if (meta.MaxResidualLimit > 0 && rmsError > meta.MaxResidualLimit + 1e-12)
            return (false, "rms-exceeded");
        return (true, "ok");
    }
}
