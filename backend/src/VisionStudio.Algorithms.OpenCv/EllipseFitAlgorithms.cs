using VisionStudio.Abstractions;

namespace VisionStudio.Algorithms;

/// <summary>
/// Robust ellipse fitting for contours. Kept independent of the node layer so the numerics can be
/// regression-tested without the workflow runtime. All distances/axes are in the input coordinate unit.
/// </summary>
public sealed record EllipseFitOptions(
    string FitMethod = "auto",
    string Loss = "huber",
    int MaxIterations = 60,
    int RansacIterations = 100,
    double OutlierThreshold = 0,
    int MinInlierCount = 5,
    double MinInlierRatio = 0.5,
    double NearCircleMinorRatio = 0.98,
    double MinPointSpan = 0,
    IReadOnlyList<double>? Weights = null);

public sealed record EllipseGeometry(double CenterX, double CenterY, double SemiMajor, double SemiMinor, double AngleDeg);

/// <summary>Parametric support arc. Direction uses image coordinates (y down): increasing parametric angle is cw on screen.</summary>
public sealed record EllipseArcInfo(
    double StartAngleDeg, double EndAngleDeg, double CoverageDeg, double MaxAngularGapDeg,
    int SupportPointCount, string ArcDirection, double GapStartDeg, double GapEndDeg);

/// <summary>Axis standard deviations are for the FULL axes (2a / 2b), matching majorAxis/minorAxis ports.</summary>
public sealed record EllipseUncertainty(
    double CenterStdDevX, double CenterStdDevY, double MajorAxisStdDev, double MinorAxisStdDev,
    double AngleStdDev, string AngleUncertainty, string CenterCovariance, string AxisCovariance, double Confidence);

public sealed record EllipseFitResult
{
    public bool Fitted { get; init; }
    public string Reason { get; init; } = "insufficient-points";
    public string MethodUsed { get; init; } = "none";
    public EllipseGeometry? Geometry { get; init; }
    public EllipseArcInfo Arc { get; init; } = new(0, 0, 0, 0, 0, "unknown", 0, 0);
    public EllipseUncertainty? Uncertainty { get; init; }
    public IReadOnlyList<bool> InlierMask { get; init; } = [];
    public IReadOnlyList<double> Residuals { get; init; } = [];
    public double RmsError { get; init; }
    public double MaxRadialError { get; init; }
    public int RansacIterations { get; init; }
    public int RefinementIterations { get; init; }
    public int DuplicateCount { get; init; }
    public int UniquePointCount { get; init; }
    public double DataSpan { get; init; }
    public bool IsNearCircle { get; init; }
    public bool AngleValid { get; init; }
    public string Shape { get; init; } = "unknown";
    /// <summary>Actual inlier threshold in input units (parameter or auto-derived).</summary>
    public double OutlierThresholdUsed { get; init; }
}

public static partial class EllipseFitAlgorithms
{
    private const double MinimumAxis = 1e-7;

    /// <summary>
    /// Stable failure reasons: insufficient-points, duplicate-points, near-collinear, ill-conditioned,
    /// non-finite-result, axis-degenerate. A successful fit always has Reason="ok"; quality gates are
    /// evaluated by the node and use their own reasons.
    /// </summary>
    public static EllipseFitResult Fit(IReadOnlyList<VisionPoint2D> points, EllipseFitOptions options, CancellationToken cancellationToken)
    {
        if (points is null || points.Count < 5)
            return Failed("insufficient-points", points?.Count ?? 0);
        var weights = NormalizeWeights(options.Weights, points.Count);
        if (points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y)))
            return Failed("non-finite-result", points.Count);
        if (weights is null)
            return Failed("ill-conditioned", points.Count);

        var unique = new HashSet<(long, long)>();
        foreach (var p in points) unique.Add((Quantize(p.X), Quantize(p.Y)));
        var duplicateCount = points.Count - unique.Count;
        if (unique.Count < 5 || duplicateCount > points.Count / 2)
            return Failed("duplicate-points", points.Count, duplicateCount);

        var meanX = points.Average(p => p.X);
        var meanY = points.Average(p => p.Y);
        var sxx = 0d; var syy = 0d; var sxy = 0d;
        for (var i = 0; i < points.Count; i++)
        {
            var dx = points[i].X - meanX; var dy = points[i].Y - meanY;
            sxx += weights[i] * dx * dx; syy += weights[i] * dy * dy; sxy += weights[i] * dx * dy;
        }
        var span = Math.Sqrt(sxx + syy);
        if (!double.IsFinite(span) || span < Math.Max(options.MinPointSpan, MinimumAxis) ||
            (options.MinPointSpan <= 0 && span / points.Count < 1e-6))
            return Failed("ill-conditioned", points.Count, duplicateCount, span);
        var halfTrace = (sxx + syy) / 2;
        var eigenvalueGap = Math.Sqrt((sxx - syy) * (sxx - syy) / 4 + sxy * sxy);
        var smaller = Math.Max(0, halfTrace - eigenvalueGap);
        if (Math.Sqrt(smaller / Math.Max(1e-300, halfTrace + eigenvalueGap)) < 1e-5)
            return Failed("near-collinear", points.Count, duplicateCount, span);

        var scale = Math.Sqrt((sxx + syy) / points.Count);
        if (!double.IsFinite(scale) || scale < MinimumAxis)
            return Failed("ill-conditioned", points.Count, duplicateCount, span);
        var normalized = points.Select(p => new VisionPoint2D((p.X - meanX) / scale, (p.Y - meanY) / scale)).ToArray();
        var threshold = options.OutlierThreshold > 0 ? options.OutlierThreshold : AutoThreshold(points.Count, scale);
        var method = NormalizeMethod(options.FitMethod);
        var loss = NormalizeLoss(options.Loss);

        EllipseGeometry? seed = null;
        EllipseGeometry? initial;
        EllipseGeometry? converged;
        var iterations = 0;
        var ransacUsed = 0;
        if (method == "legacy")
        {
            try
            {
                if (AlgorithmPackageRegistry.Default.TryGetBackend<IJlVisionImageOps>(AlgorithmPackageIds.JlVision, out var jl))
                {
                    var native = jl!.FitEllipse(points.Select(p => ((float)p.X, (float)p.Y)).ToArray());
                    initial = Canonicalize(new EllipseGeometry((native.CenterX - meanX) / scale, (native.CenterY - meanY) / scale,
                        native.Width / 2 / scale, native.Height / 2 / scale, native.AngleDeg));
                }
                else
                {
                    var rect = OpenCvSharp.Cv2.FitEllipse(points.Select(p => new OpenCvSharp.Point2f((float)p.X, (float)p.Y)));
                    initial = Canonicalize(new EllipseGeometry((rect.Center.X - meanX) / scale, (rect.Center.Y - meanY) / scale,
                        rect.Size.Width / 2 / scale, rect.Size.Height / 2 / scale, rect.Angle));
                }
                if (!IsFinite(initial) || initial.SemiMinor <= 0)
                    return Failed("axis-degenerate", points.Count, duplicateCount, span);
                converged = initial;
            }
            catch (Exception)
            {
                return Failed("ill-conditioned", points.Count, duplicateCount, span);
            }
        }
        else
        {
            if (method is "auto" or "ransac")
            {
                (seed, ransacUsed) = Ransac(normalized, weights, threshold / scale, options, cancellationToken);
            }
            var algebraicMethod = method switch
            {
                "fitzgibbon" => "fitzgibbon",
                _ => "taubin"
            };
            initial = seed ?? FitAlgebraic(normalized, weights, algebraicMethod) ?? FitAlgebraic(normalized, weights, "fitzgibbon");
            if (initial is null)
                return Failed("axis-degenerate", points.Count, duplicateCount, span);
            converged = method == "algebraic" ? initial
                : Refine(normalized, weights, initial, threshold / scale, loss, options.MaxIterations, out iterations);
            converged ??= initial;
        }
        if (!IsFinite(converged))
            return Failed("non-finite-result", points.Count, duplicateCount, span);

        converged = Canonicalize(converged);
        var geometry = Denormalize(converged, meanX, meanY, scale);
        if (geometry.SemiMajor < MinimumAxis || geometry.SemiMinor < MinimumAxis ||
            geometry.SemiMajor / geometry.SemiMinor > 1e7)
            return Failed("axis-degenerate", points.Count, duplicateCount, span);

        var residuals = new double[points.Count];
        var mask = new bool[points.Count];
        var sumSquared = 0d; var maxResidual = 0d;
        for (var i = 0; i < points.Count; i++)
        {
            residuals[i] = ExactDistance(points[i], geometry) * weights[i];
            mask[i] = residuals[i] <= threshold;
            sumSquared += residuals[i] * residuals[i];
            if (residuals[i] > maxResidual) maxResidual = residuals[i];
        }
        var inlierCount = mask.Count(value => value);
        if (inlierCount < Math.Max(options.MinInlierCount, 5))
            return Failed("insufficient-points", points.Count, duplicateCount, span, inlierCount);
        if (inlierCount / (double)points.Count + 1e-9 < options.MinInlierRatio)
            return Failed("insufficient-points", points.Count, duplicateCount, span, inlierCount);

        var arc = AnalyzeArc(points, mask, geometry);
        var nearCircle = geometry.SemiMinor / geometry.SemiMajor >= options.NearCircleMinorRatio;
        var uncertainty = EstimateUncertainty(normalized, weights, converged, mask, scale, nearCircle, inlierCount, arc);
        var rms = Math.Sqrt(sumSquared / points.Count);
        return new EllipseFitResult
        {
            Fitted = true,
            Reason = "ok",
            MethodUsed = method + (ransacUsed > 0 ? "+ransac" : ""),
            Geometry = geometry,
            Arc = arc,
            Uncertainty = uncertainty,
            InlierMask = mask,
            Residuals = residuals,
            RmsError = rms,
            MaxRadialError = maxResidual,
            RansacIterations = ransacUsed,
            RefinementIterations = iterations,
            DuplicateCount = duplicateCount,
            UniquePointCount = unique.Count,
            DataSpan = span,
            IsNearCircle = nearCircle,
            AngleValid = !nearCircle,
            Shape = nearCircle ? "circle-like" : "ellipse",
            OutlierThresholdUsed = threshold
        };
    }

    private static EllipseFitResult Failed(string reason, int pointCount, int duplicates = 0, double span = 0, int inliers = 0)
        => new()
        {
            Fitted = false,
            Reason = reason,
            MethodUsed = "none",
            InlierMask = Enumerable.Repeat(false, pointCount).ToArray(),
            Residuals = Enumerable.Repeat(double.PositiveInfinity, pointCount).ToArray(),
            DuplicateCount = duplicates,
            UniquePointCount = pointCount - duplicates,
            DataSpan = span,
            Arc = new(0, 0, 0, 0, inliers, "unknown", 0, 0)
        };

    private static long Quantize(double value) => (long)Math.Round(value * 1e6, MidpointRounding.AwayFromZero);

    private static double AutoThreshold(int count, double scale)
        => Math.Max(0.75, 0.01 * scale * Math.Sqrt(Math.Max(1, count)));

    private static string NormalizeMethod(string value) => value.Trim().ToLowerInvariant() switch
    {
        "ransac" => "ransac",
        "taubin" or "ams" => "taubin",
        "fitzgibbon" or "algebraic" => "fitzgibbon",
        "geometric" => "geometric",
        "legacy" or "native" => "legacy",
        _ => "auto"
    };

    private static string NormalizeLoss(string value) => value.Trim().ToLowerInvariant() switch
    {
        "tukey" => "tukey",
        "none" or "lsq" => "none",
        _ => "huber"
    };

    private static double[]? NormalizeWeights(IReadOnlyList<double>? source, int count)
    {
        if (source is null) return Enumerable.Repeat(1d, count).ToArray();
        if (source.Count != count || source.Any(value => !double.IsFinite(value) || value < 0)) return null;
        var mean = source.Average();
        if (mean <= 0) return null;
        return source.Select(value => Math.Clamp(value / mean, 1e-6, 1e6)).ToArray();
    }

    private static bool IsFinite(EllipseGeometry value)
        => double.IsFinite(value.CenterX) && double.IsFinite(value.CenterY) &&
           double.IsFinite(value.SemiMajor) && double.IsFinite(value.SemiMinor) && double.IsFinite(value.AngleDeg);

    private static EllipseGeometry Canonicalize(EllipseGeometry value)
    {
        var major = Math.Max(value.SemiMajor, value.SemiMinor);
        var minor = Math.Min(value.SemiMajor, value.SemiMinor);
        var angle = value.SemiMajor >= value.SemiMinor ? value.AngleDeg : value.AngleDeg + 90;
        angle %= 180;
        if (angle < 0) angle += 180;
        return new(value.CenterX, value.CenterY, major, minor, angle);
    }

    private static EllipseGeometry Denormalize(EllipseGeometry value, double meanX, double meanY, double scale)
        => new(meanX + value.CenterX * scale, meanY + value.CenterY * scale,
            value.SemiMajor * scale, value.SemiMinor * scale, value.AngleDeg);

    private static EllipseArcInfo AnalyzeArc(IReadOnlyList<VisionPoint2D> points, IReadOnlyList<bool> mask, EllipseGeometry ellipse)
    {
        var relevant = Enumerable.Range(0, points.Count).Where(i => mask[i]).ToArray();
        if (relevant.Length == 0) relevant = Enumerable.Range(0, points.Count).ToArray();
        var radians = ellipse.AngleDeg * Math.PI / 180;
        var cos = Math.Cos(radians); var sin = Math.Sin(radians);
        var angles = relevant.Select(i =>
        {
            var dx = points[i].X - ellipse.CenterX; var dy = points[i].Y - ellipse.CenterY;
            var localX = dx * cos + dy * sin; var localY = -dx * sin + dy * cos;
            return Math.Atan2(localY / Math.Max(MinimumAxis, ellipse.SemiMinor), localX / Math.Max(MinimumAxis, ellipse.SemiMajor)) * 180 / Math.PI;
        }).ToArray();
        var sorted = angles.OrderBy(value => value).ToArray();
        var startIndex = 0; var largestGap = sorted[0] + 360 - sorted[^1];
        for (var i = 1; i < sorted.Length; i++)
        {
            var gap = sorted[i] - sorted[i - 1];
            if (gap > largestGap) { largestGap = gap; startIndex = i; }
        }
        var endIndex = startIndex == 0 ? sorted.Length - 1 : startIndex - 1;
        var signedTurn = 0d;
        // angles[] follows relevant[] which is already in contour order; unwrap consecutive deltas.
        for (var i = 1; i < angles.Length; i++)
        {
            var delta = angles[i] - angles[i - 1];
            while (delta > 180) delta -= 360;
            while (delta < -180) delta += 360;
            signedTurn += delta;
        }
        var direction = signedTurn > 90 ? "cw" : signedTurn < -90 ? "ccw" : "unknown";
        var coverage = Math.Max(0, 360 - largestGap);
        return new(sorted[startIndex], sorted[endIndex], coverage, largestGap, relevant.Length,
            direction, sorted[endIndex], sorted[startIndex]);
    }

    private static EllipseUncertainty EstimateUncertainty(
        IReadOnlyList<VisionPoint2D> normalized, double[] weights, EllipseGeometry ellipse,
        IReadOnlyList<bool> mask, double scale, bool nearCircle, int inlierCount, EllipseArcInfo arc)
    {
        var radians = ellipse.AngleDeg * Math.PI / 180;
        var cos = Math.Cos(radians); var sin = Math.Sin(radians);
        var rows = new double[inlierCount, 5];
        var observed = new double[inlierCount];
        var row = 0;
        for (var i = 0; i < normalized.Count; i++)
        {
            if (!mask[i]) continue;
            var dx = normalized[i].X - ellipse.CenterX; var dy = normalized[i].Y - ellipse.CenterY;
            var x = dx * cos + dy * sin; var y = -dx * sin + dy * cos;
            var a = Math.Max(MinimumAxis, ellipse.SemiMajor); var b = Math.Max(MinimumAxis, ellipse.SemiMinor);
            var ux = x * cos / (a * a) - y * sin / (b * b);
            var uy = x * sin / (a * a) + y * cos / (b * b);
            var g = Math.Max(1e-9, Math.Sqrt(ux * ux + uy * uy));
            rows[row, 0] = -ux / g;
            rows[row, 1] = -uy / g;
            rows[row, 2] = -x * x / (a * a) / g;
            rows[row, 3] = -y * y / (b * b) / g;
            rows[row, 4] = x * y * (1 / (a * a) - 1 / (b * b)) / g;
            observed[row] = (x * x / (a * a) + y * y / (b * b) - 1) / (2 * g) * Math.Sqrt(weights[i]);
            for (var column = 0; column < 5; column++) rows[row, column] *= Math.Sqrt(weights[i]);
            row++;
        }
        var normal = new double[5, 5];
        for (var i = 0; i < inlierCount; i++)
            for (var a = 0; a < 5; a++)
                for (var b = 0; b < 5; b++) normal[a, b] += rows[i, a] * rows[i, b];
        var inv = InvertMatrix(normal);
        var rss = observed.Sum(value => value * value);
        var sigmaSquared = rss / Math.Max(1, inlierCount - 5);
        double Std(int index) => inv is null ? 0 : Math.Sqrt(Math.Max(0, inv[index, index] * sigmaSquared));
        var centerX = Std(0) * scale; var centerY = Std(1) * scale;
        var major = 2 * ellipse.SemiMajor * Std(2) * scale;
        var minor = 2 * ellipse.SemiMinor * Std(3) * scale;
        var angle = nearCircle ? 90 : Math.Min(180, Std(4) * 180 / Math.PI);
        var inlierRatio = inlierCount / (double)normalized.Count;
        var angleTerm = nearCircle ? 0.1 : Math.Clamp(1 - angle / 30, 0, 1);
        var confidence = Math.Clamp(0.45 * inlierRatio + 0.35 * arc.CoverageDeg / 360 + 0.20 * angleTerm, 0, 1);
        var centerCov = inv is null ? "[[0,0],[0,0]]" : FormatCovariance(inv, 0, 1, scale * scale, sigmaSquared);
        var axisCov = inv is null ? "[[0,0],[0,0]]" : FormatAxisCovariance(inv, ellipse, scale, sigmaSquared);
        return new(centerX, centerY, major, minor, angle,
            nearCircle ? "undefined-near-circle" : angle < 1 ? "low" : angle < 5 ? "moderate" : "high",
            centerCov, axisCov, confidence);
    }

    private static string FormatCovariance(double[,] inv, int first, int second, double unitScale, double sigmaSquared)
        => $"[[{F(inv[first, first] * unitScale * sigmaSquared)},{F(inv[first, second] * unitScale * sigmaSquared)}]," +
           $"[{F(inv[second, first] * unitScale * sigmaSquared)},{F(inv[second, second] * unitScale * sigmaSquared)}]]";

    private static string FormatAxisCovariance(double[,] inv, EllipseGeometry ellipse, double scale, double sigmaSquared)
    {
        var majorScale = 2 * ellipse.SemiMajor * scale;
        var minorScale = 2 * ellipse.SemiMinor * scale;
        return $"[[{F(inv[2, 2] * majorScale * majorScale * sigmaSquared)},{F(inv[2, 3] * majorScale * minorScale * sigmaSquared)}]," +
               $"[{F(inv[3, 2] * minorScale * majorScale * sigmaSquared)},{F(inv[3, 3] * minorScale * minorScale * sigmaSquared)}]]";
    }

    private static string F(double value) => (double.IsFinite(value) ? value : 0).ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture);
}
