namespace VisionStudio.Engine.Nodes;

public sealed record PlanarScaleCheckPair(
    double ImageAx,
    double ImageAy,
    double ImageBx,
    double ImageBy,
    double KnownLength,
    int Index = 0,
    bool Enabled = true);

public sealed record PlanarScaleCheckSample(
    int Index,
    double KnownLength,
    double PredictedLength,
    double ScaleRatio,
    double LengthError,
    double RelativeError,
    bool Independent,
    string Reason);

public sealed record PlanarScaleCheckReport(
    int IndependentCount,
    int ReusedFitCount,
    double? MaxRelativeError,
    double? RmsRelativeError,
    int? WorstIndex,
    IReadOnlyList<PlanarScaleCheckSample> Samples);

public sealed record PlanarFrameSignature(
    string TargetFrame,
    string TargetUnit,
    bool OriginFinite,
    double OriginImageX,
    double OriginImageY,
    double AxisXDeg,
    double AxisYDeg,
    string Handedness);

/// <summary>
/// Preview and hold-out checks for planar calibration. Empty scale checks leave the fit unchanged.
/// </summary>
public static class CalibrationPlanarInsights
{
    public const double FitPointEpsilon = 1e-4;

    public static IReadOnlyList<PlanarScaleCheckPair> ParseScaleChecks(string json)
    {
        List<PlanarScaleCheckPair> pairs;
        try
        {
            pairs = System.Text.Json.JsonSerializer.Deserialize<List<PlanarScaleCheckPair>>(json, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new InvalidOperationException($"calibration.planar scaleCheckJson is not valid JSON: {ex.Message}");
        }
        if (pairs.Count > 1000)
            throw new InvalidOperationException("calibration.planar scaleCheckJson accepts at most 1000 held-out length pairs.");
        for (var i = 0; i < pairs.Count; i++)
        {
            var pair = pairs[i];
            if (pair is null)
                throw new InvalidOperationException($"calibration.planar scale check {i} is null; every element must contain imageAx/imageAy/imageBx/imageBy/knownLength.");
            if (!pair.Enabled) continue;
            if (!double.IsFinite(pair.ImageAx) || !double.IsFinite(pair.ImageAy) || !double.IsFinite(pair.ImageBx) || !double.IsFinite(pair.ImageBy) || !double.IsFinite(pair.KnownLength))
                throw new InvalidOperationException($"calibration.planar scale check {i} must contain only finite numbers.");
            if (Math.Abs(pair.ImageAx) > 1e9 || Math.Abs(pair.ImageAy) > 1e9 || Math.Abs(pair.ImageBx) > 1e9 || Math.Abs(pair.ImageBy) > 1e9 || pair.KnownLength > 1e9)
                throw new InvalidOperationException($"calibration.planar scale check {i} coordinates or knownLength exceed 1e9.");
            if (pair.KnownLength <= 0)
                throw new InvalidOperationException($"calibration.planar scale check {i} knownLength must be > 0 and expressed in the target unit.");
            if (double.Hypot(pair.ImageBx - pair.ImageAx, pair.ImageBy - pair.ImageAy) < 1e-9)
                throw new InvalidOperationException($"calibration.planar scale check {i} endpoints are the same image point.");
        }
        return pairs;
    }

    public static PlanarScaleCheckReport? EvaluateScale(
        VisionTransform2D transform,
        IReadOnlyList<PlanarScaleCheckPair> checks,
        IReadOnlyList<CalibrationPair> fit,
        double maxRelativeScaleError)
    {
        if (!double.IsFinite(maxRelativeScaleError) || maxRelativeScaleError < 0)
            throw new InvalidOperationException("calibration.planar maxRelativeScaleError must be finite and >= 0 (0 disables the gate).");
        var enabled = checks.Where(pair => pair.Enabled).ToArray();
        if (enabled.Length == 0)
        {
            if (maxRelativeScaleError > 0)
                throw new InvalidOperationException("calibration.planar maxRelativeScaleError requires at least one held-out length pair that does not reuse fit points.");
            return null;
        }

        var samples = new List<PlanarScaleCheckSample>(enabled.Length);
        for (var i = 0; i < enabled.Length; i++)
        {
            var pair = enabled[i];
            var index = pair.Index != 0 ? pair.Index : i;
            if (!double.IsFinite(pair.ImageAx) || !double.IsFinite(pair.ImageAy) || !double.IsFinite(pair.ImageBx) || !double.IsFinite(pair.ImageBy) || !double.IsFinite(pair.KnownLength))
                throw new InvalidOperationException($"calibration.planar scale check {index} must contain only finite numbers.");
            if (pair.KnownLength <= 0)
                throw new InvalidOperationException($"calibration.planar scale check {index} knownLength must be > 0 and expressed in the target unit.");
            if (double.Hypot(pair.ImageBx - pair.ImageAx, pair.ImageBy - pair.ImageAy) < 1e-9)
                throw new InvalidOperationException($"calibration.planar scale check {index} endpoints are the same image point.");
            VisionPoint2D a, b;
            try
            {
                a = transform.Apply(new VisionPoint2D(pair.ImageAx, pair.ImageAy));
                b = transform.Apply(new VisionPoint2D(pair.ImageBx, pair.ImageBy));
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException($"calibration.planar scale check {index} maps to infinity. {ex.Message}");
            }
            var predicted = double.Hypot(b.X - a.X, b.Y - a.Y);
            if (!double.IsFinite(predicted))
                throw new InvalidOperationException($"calibration.planar scale check {index} produced a non-finite length.");
            var independent = !ReusesFitPoint(pair.ImageAx, pair.ImageAy, fit) && !ReusesFitPoint(pair.ImageBx, pair.ImageBy, fit);
            var error = predicted - pair.KnownLength;
            samples.Add(new PlanarScaleCheckSample(
                index,
                pair.KnownLength,
                predicted,
                predicted / pair.KnownLength,
                error,
                error / pair.KnownLength,
                independent,
                independent ? "held-out" : "reuses-fit-point"));
        }

        var heldOut = samples.Where(sample => sample.Independent).ToArray();
        double? maxRelative = heldOut.Length == 0 ? null : heldOut.Max(sample => Math.Abs(sample.RelativeError));
        double? rms = heldOut.Length == 0 ? null : CalibrationMath.RootMeanSquare(heldOut.Select(sample => sample.RelativeError));
        int? worst = heldOut.Length == 0 ? null : heldOut.MaxBy(sample => Math.Abs(sample.RelativeError))!.Index;
        if (maxRelativeScaleError > 0)
        {
            if (heldOut.Length == 0)
                throw new InvalidOperationException("calibration.planar maxRelativeScaleError requires at least one held-out length pair that does not reuse fit points.");
            var worstSample = heldOut.MaxBy(sample => Math.Abs(sample.RelativeError))!;
            if (Math.Abs(worstSample.RelativeError) > maxRelativeScaleError)
                throw new InvalidOperationException($"calibration.planar held-out pair {worstSample.Index} relative scale error {worstSample.RelativeError:F6} exceeds maxRelativeScaleError {maxRelativeScaleError:F6}.");
        }
        return new PlanarScaleCheckReport(heldOut.Length, samples.Count - heldOut.Length, maxRelative, rms, worst, samples);
    }

    public static PlanarFrameSignature DescribeFrame(VisionTransform2D transform)
    {
        var inverse = VisionTransform2DMath.Inverse(transform);
        var originOk = TryApply(inverse, 0, 0, out var origin);
        var xOk = TryApply(inverse, 1, 0, out var xTip);
        var yOk = TryApply(inverse, 0, 1, out var yTip);
        var finite = originOk && xOk && yOk;
        var axisX = 0d;
        var axisY = 0d;
        var handedness = "undefined";
        if (finite)
        {
            var xx = xTip.X - origin.X;
            var xy = xTip.Y - origin.Y;
            var yx = yTip.X - origin.X;
            var yy = yTip.Y - origin.Y;
            axisX = Angle(xx, xy);
            axisY = Angle(yx, yy);
            handedness = xx * yy - xy * yx < 0 ? "mirrored" : "preserved";
        }
        return new PlanarFrameSignature(transform.TargetFrame, transform.TargetUnit, finite, origin.X, origin.Y, axisX, axisY, handedness);
    }

    public static IReadOnlyList<(double X, double Y)> ConvexHull(IReadOnlyList<(double X, double Y)> points)
    {
        var ordered = points.Distinct().OrderBy(point => point.X).ThenBy(point => point.Y).ToArray();
        if (ordered.Length < 3) return ordered;
        var lower = new List<(double X, double Y)>();
        foreach (var point in ordered)
        {
            while (lower.Count >= 2 && Cross(lower[^2], lower[^1], point) <= 0) lower.RemoveAt(lower.Count - 1);
            lower.Add(point);
        }
        var upper = new List<(double X, double Y)>();
        for (var i = ordered.Length - 1; i >= 0; i--)
        {
            var point = ordered[i];
            while (upper.Count >= 2 && Cross(upper[^2], upper[^1], point) <= 0) upper.RemoveAt(upper.Count - 1);
            upper.Add(point);
        }
        lower.RemoveAt(lower.Count - 1);
        upper.RemoveAt(upper.Count - 1);
        return lower.Concat(upper).ToArray();
    }

    public static double HullArea(IReadOnlyList<(double X, double Y)> hull)
    {
        if (hull.Count < 3) return 0;
        double area = 0;
        for (var i = 0; i < hull.Count; i++)
        {
            var next = hull[(i + 1) % hull.Count];
            area += hull[i].X * next.Y - next.X * hull[i].Y;
        }
        return Math.Abs(area) / 2;
    }

    public static bool Contains(IReadOnlyList<(double X, double Y)> hull, double x, double y)
    {
        if (hull.Count < 3) return false;
        const double eps = 1e-7;
        for (var i = 0; i < hull.Count; i++)
        {
            var a = hull[i];
            var b = hull[(i + 1) % hull.Count];
            var cross = (b.X - a.X) * (y - a.Y) - (b.Y - a.Y) * (x - a.X);
            if (cross < -eps) return false;
        }
        return true;
    }

    public static List<VisionOverlay> BuildOverlays(
        IReadOnlyList<(int Index, double ImageX, double ImageY, double Dx, double Dy)> residuals,
        VisionTransform2D transform,
        IReadOnlyList<(double X, double Y)> imageHull,
        int worstIndex)
    {
        var overlays = new List<VisionOverlay>();
        if (imageHull.Count >= 3)
        {
            overlays.Add(new VisionOverlay(
                "planar-coverage",
                VisionOverlayType.Polygon,
                Points: imageHull.Select(point => new VisionOverlayPoint(point.X, point.Y)).ToArray(),
                Stroke: "#faad14",
                StrokeWidth: 1.5,
                Fill: "rgba(250, 173, 20, 0.12)"));
            overlays.Add(new VisionOverlay(
                "planar-coverage-note",
                VisionOverlayType.Text,
                Label: "extrapolation outside coverage",
                X: imageHull[0].X,
                Y: imageHull[0].Y,
                Stroke: "#faad14"));
        }

        foreach (var residual in residuals)
        {
            var worst = residual.Index == worstIndex;
            var stroke = worst ? "#f5222d" : "#1677ff";
            if (TryImageResidual(transform, residual.ImageX, residual.ImageY, residual.Dx, residual.Dy, out var du, out var dv)
                && double.Hypot(du, dv) >= 0.05)
            {
                AddArrow(overlays, $"planar-error-{residual.Index}", residual.ImageX, residual.ImageY, du, dv, stroke, worst);
            }
            else
            {
                overlays.Add(new VisionOverlay($"planar-error-point-{residual.Index}", VisionOverlayType.Point, X: residual.ImageX, Y: residual.ImageY, Stroke: stroke, StrokeWidth: worst ? 3 : 2));
            }
        }

        var worstResidual = residuals.FirstOrDefault(residual => residual.Index == worstIndex);
        if (residuals.Count > 0)
            overlays.Add(new VisionOverlay(
                "planar-worst-index",
                VisionOverlayType.Text,
                Label: $"#{worstIndex}",
                X: worstResidual.ImageX + 6,
                Y: worstResidual.ImageY - 6,
                Stroke: "#f5222d"));
        return overlays;
    }

    public static object CoveragePayload(IReadOnlyList<(double X, double Y)> hull) => new
    {
        hull = hull.Select(point => new { x = point.X, y = point.Y }).ToArray(),
        extrapolation = "measurements outside this hull are extrapolation"
    };

    public static object FramePayload(PlanarFrameSignature signature) => new
    {
        targetFrame = signature.TargetFrame,
        targetUnit = signature.TargetUnit,
        originFinite = signature.OriginFinite,
        originImageX = signature.OriginImageX,
        originImageY = signature.OriginImageY,
        axisXDeg = signature.AxisXDeg,
        axisYDeg = signature.AxisYDeg,
        handedness = signature.Handedness
    };

    /// <summary>
    /// Build an explicit world-coordinate <see cref="VisionFrameContract"/> from a planar calibration transform.
    /// Image coordinates are +X right, +Y down (left-handed); a mirrored homography flips to right-handed world axes.
    /// </summary>
    public static VisionFrameContract ToFrameContract(VisionTransform2D transform, PlanarFrameSignature? signature = null)
    {
        var sig = signature ?? DescribeFrame(transform);
        var handedness = sig.Handedness switch
        {
            "mirrored" => VisionCoordinateHandedness.RightHanded,
            "preserved" => VisionCoordinateHandedness.LeftHanded,
            _ => VisionCoordinateHandedness.Unspecified
        };
        var origin = sig.OriginFinite
            ? $"calibrated origin at image ({sig.OriginImageX:0.##}, {sig.OriginImageY:0.##}) px"
            : "projective origin outside finite image";
        var xAxis = sig.OriginFinite ? $"+X ({sig.AxisXDeg:0.##} deg in image)" : "+X (calibrated world)";
        var yAxis = sig.OriginFinite ? $"+Y ({sig.AxisYDeg:0.##} deg in image)" : "+Y (calibrated world)";
        var det = Math.Abs(transform.H00 * transform.H11 - transform.H01 * transform.H10);
        var unitPerPixel = double.IsFinite(det) && det > 0 ? Math.Sqrt(det) : (double?)null;
        return new VisionFrameContract(
            transform.TargetFrame,
            transform.TargetUnit,
            origin,
            xAxis,
            yAxis,
            "n/a (planar z=0)",
            handedness,
            unitPerPixel).Validate();
    }

    public static VisionFrameContract ResolveWorldFrameContract(
        string? contractJson,
        VisionTransform2D transform,
        PlanarFrameSignature signature,
        string nodeType)
    {
        if (string.IsNullOrWhiteSpace(contractJson))
            return ToFrameContract(transform, signature);

        var contract = VisionFrameContract.Parse(contractJson, "worldFrameContractJson");
        if (!contract.Name.Equals(transform.TargetFrame, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"{nodeType} worldFrameContractJson describes frame '{contract.Name}', but targetFrame is '{transform.TargetFrame}'.");
        if (!contract.Unit.Equals(transform.TargetUnit, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"{nodeType} worldFrameContractJson declares unit '{contract.Unit}', but targetUnit is '{transform.TargetUnit}'.");
        if (contract.Handedness != VisionCoordinateHandedness.Unspecified && signature.Handedness != "undefined")
        {
            var solvedHandedness = signature.Handedness == "mirrored"
                ? VisionCoordinateHandedness.RightHanded
                : VisionCoordinateHandedness.LeftHanded;
            if (contract.Handedness != solvedHandedness)
                throw new InvalidOperationException(
                    $"{nodeType}.worldFrameHandednessMismatch: worldFrameContractJson declares {contract.Handedness}, " +
                    $"but the solved calibration mapping from image (+X right, +Y down) is '{signature.Handedness}' ({solvedHandedness}).");
        }
        return contract;
    }

    public static object ScalePayload(PlanarScaleCheckReport? report) => report is null
        ? new { enabled = false, independentCount = 0, reusedFitCount = 0 }
        : new
        {
            enabled = true,
            independentCount = report.IndependentCount,
            reusedFitCount = report.ReusedFitCount,
            maxRelativeError = report.MaxRelativeError,
            rmsRelativeError = report.RmsRelativeError,
            worstIndex = report.WorstIndex,
            samples = report.Samples.Select(sample => new
            {
                index = sample.Index,
                knownLength = sample.KnownLength,
                predictedLength = sample.PredictedLength,
                scaleRatio = sample.ScaleRatio,
                lengthError = sample.LengthError,
                relativeError = sample.RelativeError,
                independent = sample.Independent,
                reason = sample.Reason
            }).ToArray()
        };

    private static bool ReusesFitPoint(double imageX, double imageY, IReadOnlyList<CalibrationPair> fit)
        => fit.Any(pair => Math.Abs(pair.ImageX - imageX) <= FitPointEpsilon && Math.Abs(pair.ImageY - imageY) <= FitPointEpsilon);

    private static bool TryImageResidual(VisionTransform2D transform, double x, double y, double dx, double dy, out double du, out double dv)
    {
        du = 0;
        dv = 0;
        const double step = 1d;
        VisionPoint2D origin, px, py;
        try
        {
            origin = transform.Apply(new VisionPoint2D(x, y));
            px = transform.Apply(new VisionPoint2D(x + step, y));
            py = transform.Apply(new VisionPoint2D(x, y + step));
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        var j00 = (px.X - origin.X) / step;
        var j01 = (py.X - origin.X) / step;
        var j10 = (px.Y - origin.Y) / step;
        var j11 = (py.Y - origin.Y) / step;
        var det = j00 * j11 - j01 * j10;
        if (!double.IsFinite(det) || Math.Abs(det) < 1e-12) return false;
        du = (j11 * dx - j01 * dy) / det;
        dv = (-j10 * dx + j00 * dy) / det;
        return double.IsFinite(du) && double.IsFinite(dv);
    }

    private static void AddArrow(List<VisionOverlay> overlays, string id, double x, double y, double du, double dv, string stroke, bool worst)
    {
        var length = double.Hypot(du, dv);
        overlays.Add(new VisionOverlay($"{id}-line", VisionOverlayType.Line, X: x, Y: y, X2: x + du, Y2: y + dv, Stroke: stroke, StrokeWidth: worst ? 2.5 : 1.5));
        var ux = du / length;
        var uy = dv / length;
        var head = Math.Min(8d, length * 0.35);
        var bx = x + du - ux * head;
        var by = y + dv - uy * head;
        overlays.Add(new VisionOverlay(
            $"{id}-head",
            VisionOverlayType.Polygon,
            Points:
            [
                new VisionOverlayPoint(x + du, y + dv),
                new VisionOverlayPoint(bx + -uy * head * 0.45, by + ux * head * 0.45),
                new VisionOverlayPoint(bx - -uy * head * 0.45, by - ux * head * 0.45)
            ],
            Stroke: stroke,
            Fill: stroke,
            StrokeWidth: 1));
    }

    private static bool TryApply(VisionTransform2D transform, double x, double y, out VisionPoint2D point)
    {
        try
        {
            point = transform.Apply(new VisionPoint2D(x, y));
            return double.IsFinite(point.X) && double.IsFinite(point.Y);
        }
        catch (InvalidOperationException)
        {
            point = default;
            return false;
        }
    }

    private static double Angle(double x, double y)
        => VisionTransform2D.NormalizeAngleDeg(Math.Atan2(y, x) * 180d / Math.PI);

    private static double Cross((double X, double Y) a, (double X, double Y) b, (double X, double Y) c)
        => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
}
