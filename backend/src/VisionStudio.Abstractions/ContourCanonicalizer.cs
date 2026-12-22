using System.Text.Json;

namespace VisionStudio.Abstractions;

/// <summary>
/// Canonicalizes and validates <see cref="VisionContour"/> geometry and metadata according to
/// the unified VisionStudio contour contract:
/// - Default image frame: top-left (0,0) pixel center, +X right, +Y down.
/// - Orientation: observer CW/CCW on the image plane (Shoelace signed area adjusted for Y-down vs Y-up).
/// - External closed contours are canonicalized to CW; holes are canonicalized to CCW.
/// - Closed contours do not duplicate the closing point in <see cref="VisionContour.Points"/>.
/// - Adjacent duplicate points are disallowed and removed during canonicalization.
/// - Self-intersections invalidate closed contours; open contours retain validity with diagnostics.
/// </summary>
public static class ContourCanonicalizer
{
    public const double DuplicatePointEpsilon = 1e-9;
    public const double AreaEpsilon = 1e-9;

    public static bool IsYDownCoordinateFrame(string? coordinateFrame)
    {
        if (string.IsNullOrWhiteSpace(coordinateFrame))
            return true;

        var trimmed = coordinateFrame.Trim();
        return !trimmed.StartsWith("world", StringComparison.OrdinalIgnoreCase);
    }

    public static double ComputeSignedArea(IReadOnlyList<VisionPoint2D> points)
    {
        if (points.Count < 3)
            return 0d;

        double sum = 0d;
        for (var i = 0; i < points.Count; i++)
        {
            var a = points[i];
            var b = points[(i + 1) % points.Count];
            if (!double.IsFinite(a.X) || !double.IsFinite(a.Y) || !double.IsFinite(b.X) || !double.IsFinite(b.Y))
                return double.NaN;
            sum += a.X * b.Y - b.X * a.Y;
        }

        return sum * 0.5d;
    }

    public static string ComputeOrientation(
        IReadOnlyList<VisionPoint2D>? points,
        bool isClosed,
        bool isOrdered,
        string? coordinateFrame)
    {
        if (!isClosed || !isOrdered || points is null || points.Count < 3)
            return ContourOrientation.None;

        var signedArea = ComputeSignedArea(points);
        if (!double.IsFinite(signedArea) || Math.Abs(signedArea) <= AreaEpsilon)
            return ContourOrientation.None;

        var yDown = IsYDownCoordinateFrame(coordinateFrame);
        if (yDown)
            return signedArea > 0d ? ContourOrientation.Cw : ContourOrientation.Ccw;

        return signedArea > 0d ? ContourOrientation.Ccw : ContourOrientation.Cw;
    }

    public static string ExpectedOrientation(bool isClosed, bool isHole)
    {
        if (!isClosed)
            return ContourOrientation.None;

        return isHole ? ContourOrientation.Ccw : ContourOrientation.Cw;
    }

    public static (int FirstEdge, int SecondEdge)? FindSelfIntersection(
        IReadOnlyList<VisionPoint2D> points,
        bool isClosed,
        CancellationToken cancellationToken = default)
    {
        // 先去掉连续重复点与闭合重复尾点，避免零长度边或重复尾边与首边被误判为自交。
        var clean = new List<VisionPoint2D>(points.Count);
        foreach (var point in points)
        {
            if (clean.Count == 0 || !IsDuplicate(clean[^1], point))
                clean.Add(point);
        }
        if (isClosed && clean.Count > 1 && IsDuplicate(clean[0], clean[^1]))
            clean.RemoveAt(clean.Count - 1);
        var poly = clean;
        var edgeCount = isClosed ? poly.Count : poly.Count - 1;
        if (edgeCount < 3 || poly.Count < 3)
            return null;

        // Bound worst-case quadratic checks on huge contours while covering all standard contours.
        if (edgeCount > 4096)
            return null;

        for (var i = 0; i < edgeCount; i++)
        {
            if ((i & 255) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            var a1 = poly[i];
            var a2 = poly[(i + 1) % poly.Count];
            var aMinX = Math.Min(a1.X, a2.X);
            var aMaxX = Math.Max(a1.X, a2.X);
            var aMinY = Math.Min(a1.Y, a2.Y);
            var aMaxY = Math.Max(a1.Y, a2.Y);

            for (var j = i + 2; j < edgeCount; j++)
            {
                if (isClosed && i == 0 && j == edgeCount - 1)
                    continue;

                var b1 = poly[j];
                var b2 = poly[(j + 1) % poly.Count];

                if (Math.Max(b1.X, b2.X) < aMinX - DuplicatePointEpsilon ||
                    Math.Min(b1.X, b2.X) > aMaxX + DuplicatePointEpsilon ||
                    Math.Max(b1.Y, b2.Y) < aMinY - DuplicatePointEpsilon ||
                    Math.Min(b1.Y, b2.Y) > aMaxY + DuplicatePointEpsilon)
                {
                    continue;
                }

                if (SegmentsIntersect(a1, a2, b1, b2))
                    return (i, j);
            }
        }

        return null;
    }

    public static VisionContour Canonicalize(
        VisionContour contour,
        string? sourceId = null,
        string? pixelOrSubpixel = null,
        VisionImageSize? sourceImageSize = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contour);
        cancellationToken.ThrowIfCancellationRequested();

        var isClosed = contour.IsClosed;
        var isHole = isClosed && contour.IsHole;
        var coordinateFrame = string.IsNullOrWhiteSpace(contour.CoordinateFrame) ? "image" : contour.CoordinateFrame!;
        var unit = string.IsNullOrWhiteSpace(contour.Unit) ? "px" : contour.Unit;
        var precision = string.IsNullOrWhiteSpace(pixelOrSubpixel)
            ? (string.IsNullOrWhiteSpace(contour.PixelOrSubpixel) ? ContourPrecision.Pixel : contour.PixelOrSubpixel)
            : pixelOrSubpixel;
        var resolvedSourceId = string.IsNullOrWhiteSpace(sourceId)
            ? (string.IsNullOrWhiteSpace(contour.SourceId) ? "unknown" : contour.SourceId)
            : sourceId;
        var resolvedImageSize = sourceImageSize ?? contour.SourceImageSize;
        var hasNativeSnapshot = contour.NativeSnapshot is not null;

        var points = contour.Points;
        var attributes = contour.Attributes;
        var deduplicatedCount = 0;
        var closingPointRemoved = false;
        var reversed = false;

        var allFinite = points is not null && points.All(p => double.IsFinite(p.X) && double.IsFinite(p.Y));

        if (!hasNativeSnapshot && points is { Count: > 0 } && allFinite)
        {
            var cleaned = new List<VisionPoint2D>(points.Count);
            var keptIndices = attributes is { Count: > 0 } ? new List<int>(points.Count) : null;

            for (var i = 0; i < points.Count; i++)
            {
                var pt = points[i];
                if (cleaned.Count > 0 && DistanceSquared(cleaned[^1], pt) <= DuplicatePointEpsilon * DuplicatePointEpsilon)
                {
                    deduplicatedCount++;
                    continue;
                }
                cleaned.Add(pt);
                keptIndices?.Add(i);
            }

            if (isClosed && cleaned.Count > 3 &&
                DistanceSquared(cleaned[0], cleaned[^1]) <= 1e-12)
            {
                cleaned.RemoveAt(cleaned.Count - 1);
                keptIndices?.RemoveAt(keptIndices.Count - 1);
                closingPointRemoved = true;
            }

            if (deduplicatedCount > 0 || closingPointRemoved)
            {
                points = cleaned.ToArray();
                if (attributes is { Count: > 0 } && keptIndices is not null)
                    attributes = RemapAttributes(attributes, keptIndices, points.Count);
            }
        }

        var orientation = ComputeOrientation(points, isClosed, contour.IsOrdered, coordinateFrame);
        if (!hasNativeSnapshot && isClosed && contour.IsOrdered && orientation != ContourOrientation.None)
        {
            var expected = ExpectedOrientation(isClosed, isHole);
            if (orientation != expected && points is { Count: >= 3 })
            {
                points = points.Reverse().ToArray();
                if (attributes is { Count: > 0 })
                    attributes = ReverseAttributes(attributes, points.Count);
                orientation = expected;
                reversed = true;
            }
        }

        var pointCount = points?.Count ?? 0;
        var invalidReasons = new List<string>();

        if (points is null)
            invalidReasons.Add("nullPoints");
        else if (!allFinite)
            invalidReasons.Add("nonFiniteCoordinates");

        if (!contour.IsOrdered && isClosed)
            invalidReasons.Add("unorderedClosedContour");

        if (isClosed && pointCount < 3)
            invalidReasons.Add("closedTooFewPoints");
        else if (!isClosed && pointCount < 2)
            invalidReasons.Add("openTooFewPoints");

        if (!double.IsFinite(contour.Quality) || contour.Quality is < 0d or > 1d)
            invalidReasons.Add("invalidQualityRange");

        if (resolvedImageSize is { } imgSize && (imgSize.Width <= 0 || imgSize.Height <= 0))
            invalidReasons.Add("invalidSourceImageSize");

        (int FirstEdge, int SecondEdge)? selfIntersection = null;
        if (allFinite && contour.IsOrdered && points is not null && pointCount >= 3)
        {
            selfIntersection = FindSelfIntersection(points, isClosed, cancellationToken);
            if (isClosed && selfIntersection is not null)
                invalidReasons.Add("selfIntersection");
        }

        var isValid = contour.IsValid && invalidReasons.Count == 0;
        var quality = double.IsFinite(contour.Quality) ? Math.Clamp(contour.Quality, 0d, 1d) : 0d;

        string? diagnosticsJson = contour.DiagnosticsJson;
        if (deduplicatedCount > 0 || closingPointRemoved || reversed || selfIntersection is not null || invalidReasons.Count > 0)
        {
            diagnosticsJson = JsonSerializer.Serialize(new
            {
                deduplicatedCount,
                closingPointRemoved,
                reversedForOrientation = reversed,
                selfIntersecting = selfIntersection is not null,
                selfIntersectionEdgePair = selfIntersection is { } pair ? new[] { pair.FirstEdge, pair.SecondEdge } : null,
                invalidReasons
            });
        }

        return contour with
        {
            Points = points ?? Array.Empty<VisionPoint2D>(),
            Attributes = attributes,
            IsHole = isHole,
            Closed = isClosed,
            IsClosed = isClosed,
            ContourId = contour.ContourId,
            SourceId = resolvedSourceId,
            ParentId = contour.ParentIndex >= 0 ? (contour.ParentId ?? $"contour-{contour.ParentIndex}") : null,
            Orientation = orientation,
            PointCount = pointCount,
            CoordinateFrame = coordinateFrame,
            Unit = unit,
            PixelOrSubpixel = precision,
            IsValid = isValid,
            Quality = quality,
            SourceImageSize = resolvedImageSize,
            DiagnosticsJson = diagnosticsJson
        };
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<double>> RemapAttributes(
        IReadOnlyDictionary<string, IReadOnlyList<double>> attributes,
        List<int> keptIndices,
        int expectedCount)
    {
        var result = new Dictionary<string, IReadOnlyList<double>>(attributes.Count, StringComparer.Ordinal);
        foreach (var (key, values) in attributes)
        {
            if (values.Count == 0 || keptIndices.Count != expectedCount || keptIndices[^1] >= values.Count)
            {
                result[key] = values;
                continue;
            }
            var mapped = new double[expectedCount];
            for (var i = 0; i < expectedCount; i++)
                mapped[i] = values[keptIndices[i]];
            result[key] = mapped;
        }
        return result;
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<double>> ReverseAttributes(
        IReadOnlyDictionary<string, IReadOnlyList<double>> attributes,
        int expectedCount)
    {
        var result = new Dictionary<string, IReadOnlyList<double>>(attributes.Count, StringComparer.Ordinal);
        foreach (var (key, values) in attributes)
        {
            result[key] = values.Count == expectedCount ? values.Reverse().ToArray() : values;
        }
        return result;
    }

    private static bool IsDuplicate(VisionPoint2D a, VisionPoint2D b)
        => DistanceSquared(a, b) <= DuplicatePointEpsilon * DuplicatePointEpsilon;

    private static double DistanceSquared(VisionPoint2D a, VisionPoint2D b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return dx * dx + dy * dy;
    }

    private static bool SegmentsIntersect(VisionPoint2D a1, VisionPoint2D a2, VisionPoint2D b1, VisionPoint2D b2)
    {
        var d1 = Cross(b2.X - b1.X, b2.Y - b1.Y, a1.X - b1.X, a1.Y - b1.Y);
        var d2 = Cross(b2.X - b1.X, b2.Y - b1.Y, a2.X - b1.X, a2.Y - b1.Y);
        var d3 = Cross(a2.X - a1.X, a2.Y - a1.Y, b1.X - a1.X, b1.Y - a1.Y);
        var d4 = Cross(a2.X - a1.X, a2.Y - a1.Y, b2.X - a1.X, b2.Y - a1.Y);

        if (((d1 > DuplicatePointEpsilon && d2 < -DuplicatePointEpsilon) || (d1 < -DuplicatePointEpsilon && d2 > DuplicatePointEpsilon)) &&
            ((d3 > DuplicatePointEpsilon && d4 < -DuplicatePointEpsilon) || (d3 < -DuplicatePointEpsilon && d4 > DuplicatePointEpsilon)))
        {
            return true;
        }

        if (Math.Abs(d1) <= DuplicatePointEpsilon && OnSegment(b1, b2, a1)) return true;
        if (Math.Abs(d2) <= DuplicatePointEpsilon && OnSegment(b1, b2, a2)) return true;
        if (Math.Abs(d3) <= DuplicatePointEpsilon && OnSegment(a1, a2, b1)) return true;
        if (Math.Abs(d4) <= DuplicatePointEpsilon && OnSegment(a1, a2, b2)) return true;

        return false;
    }

    private static double Cross(double ax, double ay, double bx, double by) => ax * by - ay * bx;

    private static bool OnSegment(VisionPoint2D p, VisionPoint2D q, VisionPoint2D r) =>
        r.X <= Math.Max(p.X, q.X) + DuplicatePointEpsilon &&
        r.X >= Math.Min(p.X, q.X) - DuplicatePointEpsilon &&
        r.Y <= Math.Max(p.Y, q.Y) + DuplicatePointEpsilon &&
        r.Y >= Math.Min(p.Y, q.Y) - DuplicatePointEpsilon;
}
