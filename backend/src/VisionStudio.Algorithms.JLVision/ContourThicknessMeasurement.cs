using JLVisionLib;
using VisionStudio.Abstractions;

namespace VisionStudio.Algorithms;

internal static class ContourThicknessMeasurement
{
    private const double Epsilon = 1e-7;
    private const long MaximumWork = 50_000_000;
    private const int MaxInvalidIndices = 256;
    private const int MaxGapIntervals = 128;

    internal readonly record struct Query(
        VisionPoint2D Point, VisionPoint2D Normal, double Arc, double Weight, bool InGap = false);

    internal sealed record Sample(
        string Boundary, int Index, double ArcLength, double Weight,
        VisionPoint2D Inner, VisionPoint2D Outer, double Thickness,
        double AngleDeg = 0, double ContourPosition = 0, bool Valid = true,
        bool InGap = false, bool PairingInvalid = false);

    internal sealed record GapInterval(
        string Contour, int SegmentIndex, double ArcStart, double ArcEnd, double LengthPx);

    internal sealed record Result(
        string Reason,
        bool Contained,
        IReadOnlyList<Sample> Samples,
        int RequestedSamples,
        int InvalidSamples,
        double Minimum,
        VisionLine2D? MinimumLine,
        IReadOnlyList<int>? InvalidIndices = null,
        bool InnerContourValid = false,
        bool OuterContourValid = false,
        bool NestedValid = false,
        int IntersectionCount = 0,
        double CorrespondenceScore = 0,
        bool GapDetected = false,
        int GapSegmentCount = 0,
        double LargestContourGapPx = 0,
        IReadOnlyList<GapInterval>? GapIntervals = null,
        bool MinimumExact = false,
        bool GapAffectedMinimum = false,
        VisionPoint2D MinimumInner = default,
        VisionPoint2D MinimumOuter = default,
        int PairingInvalidSamples = 0,
        int GapInvalidSamples = 0,
        bool Closed = false);

    internal sealed class Options
    {
        public string Method { get; init; } = "minimumDistance";
        public double Step { get; init; } = 2;
        public int Budget { get; init; } = 4096;
        public double GapSegmentRatio { get; init; } = 0;
        public bool AllowInvalidSamples { get; init; }
        public bool InnerClosed { get; init; } = true;
        public bool OuterClosed { get; init; } = true;
    }

    private sealed class ContourInfo
    {
        public required VisionPoint2D[] Points { get; init; }
        public required string Name { get; init; }
        public required double SignedArea { get; init; }
        public required VisionPoint2D Centroid { get; init; }
        public required double[] SegmentLengths { get; init; }
        public required double[] ArcStarts { get; init; }
        public required double Perimeter { get; init; }
        public required double MedianSegmentLength { get; init; }
        public required double MaxSegmentLength { get; init; }
        public required HashSet<int> GapSegments { get; init; }
        public required List<GapInterval> Gaps { get; init; }
    }

    public static Result Measure(
        VisionPoint2D[] inner, VisionPoint2D[] outer, Options options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var method = NormalizeMethod(options.Method);
        var step = options.Step;
        var budget = options.Budget;
        if (inner.Length < 3 || outer.Length < 3)
            return Missing("missing-or-insufficient-contour", false, 0, 0, 0, false, false, false, 0, 0,
                options.InnerClosed, options.OuterClosed);
        if ((long)inner.Length * outer.Length > MaximumWork)
            return Missing("geometry-work-budget-exceeded", false, 0, 0, 0, false, false, false, 0, 0,
                options.InnerClosed, options.OuterClosed);

        using var innerCurve = ToleranceGeometryJl.Curve(inner, true);
        using var outerCurve = ToleranceGeometryJl.Curve(outer, true);
        using var innerSelf = innerCurve.TestSelfIntersectionXld("true");
        using var outerSelf = outerCurve.TestSelfIntersectionXld("true");
        var innerSelfIntersecting = innerSelf[0].I != 0;
        var outerSelfIntersecting = outerSelf[0].I != 0;
        var innerArea = SignedArea(inner);
        var outerArea = SignedArea(outer);
        var innerDegenerate = Math.Abs(innerArea) <= Epsilon;
        var outerDegenerate = Math.Abs(outerArea) <= Epsilon;
        var innerValid = options.InnerClosed && !innerSelfIntersecting && !innerDegenerate;
        var outerValid = options.OuterClosed && !outerSelfIntersecting && !outerDegenerate;
        if (!options.InnerClosed || !options.OuterClosed)
            return Missing("open-contour", false, 0, 0, 0, innerValid, outerValid, false, 0, 0,
                options.InnerClosed, options.OuterClosed);
        if (innerSelfIntersecting || outerSelfIntersecting)
            return Missing("self-intersecting-contour", false, 0, 0, 0, innerValid, outerValid, false, 0, 0,
                true, true);
        if (innerDegenerate || outerDegenerate)
            return Missing("degenerate-contour", false, 0, 0, 0, innerValid, outerValid, false, 0, 0,
                true, true);

        var intersectionCount = 0;
        var touching = false;
        cancellationToken.ThrowIfCancellationRequested();
        using (var intersectionMode = new JlTuple("all"))
        {
            JlOperatorSet.IntersectionContoursXld(innerCurve, outerCurve, intersectionMode, out var rows, out var columns, out var overlapping);
            using (rows)
            using (columns)
            using (overlapping)
            {
                var overlaps = overlapping.ToIArr().Any(value => value != 0);
                intersectionCount = Math.Max(rows.Length, overlaps ? 1 : 0);
                touching = rows.Length > 0 || overlaps;
            }
        }
        if (touching)
            return Missing("contours-intersect-or-touch", false, 0, 0, 0, innerValid, outerValid, false,
                intersectionCount, 0, true, true);

        var minimum = innerCurve.DistanceCcMinPoints(outerCurve, "point_to_segment",
            out double r1, out double c1, out double r2, out double c2);
        if (!double.IsFinite(minimum))
            throw new InvalidOperationException("Contour thickness produced a non-finite minimum distance.");
        if (minimum <= Epsilon)
            return Missing("contours-intersect-or-touch", false, 0, 0, 0, innerValid, outerValid, false,
                1, 0, true, true);
        if (outerCurve.TestXldPoint(inner[0].Y, inner[0].X) == 0)
            return Missing("inner-contour-not-contained", false, 0, 0, 0, innerValid, outerValid, false,
                0, 0, true, true);

        var innerInfo = AnalyzeContour(inner, "inner", options.GapSegmentRatio, cancellationToken);
        var outerInfo = AnalyzeContour(outer, "outer", options.GapSegmentRatio, cancellationToken);
        var gapIntervals = new List<GapInterval>();
        gapIntervals.AddRange(innerInfo.Gaps);
        gapIntervals.AddRange(outerInfo.Gaps);
        var gapDetected = gapIntervals.Count > 0;
        var gapSegmentCount = gapIntervals.Count;
        var largestContourGap = Math.Max(innerInfo.MaxSegmentLength, outerInfo.MaxSegmentLength);
        var minimumStart = new VisionPoint2D(c1, r1);
        var minimumEnd = new VisionPoint2D(c2, r2);

        var innerCount = method is "normal" or "radial" ? RequiredSamples(inner, step, budget) : 0;
        var outerCount = method == "minimumDistance" ? RequiredSamples(outer, step, budget) : 0;
        var adaptiveInnerCount = method == "normal" ? innerCount * 2 : 0;
        var pairedCount = 0;
        if (method == "pairedPoint")
        {
            var innerRequired = RequiredSamples(inner, step, budget);
            var outerRequired = RequiredSamples(outer, step, budget);
            if (innerRequired > budget || outerRequired > budget)
                return new("sample-budget-exceeded", true, [], Math.Max(innerRequired, outerRequired),
                    0, 0, null, null, innerValid, outerValid, true, 0, 0,
                    gapDetected, gapSegmentCount, largestContourGap, gapIntervals, false, false,
                    default, default, 0, 0, true);
            pairedCount = Math.Clamp(Math.Max(8, Math.Max(innerRequired, outerRequired)), 8, budget);
        }
        if (innerCount > budget || outerCount > budget || adaptiveInnerCount > budget)
            return new("sample-budget-exceeded", true, [], Math.Max(innerCount + outerCount, adaptiveInnerCount),
                0, 0, null, null, innerValid, outerValid, true, 0, 0,
                gapDetected, gapSegmentCount, largestContourGap, gapIntervals, false, false,
                default, default, 0, 0, true);

        var work = (long)adaptiveInnerCount * outer.Length + (long)outerCount * inner.Length;
        if (method == "minimumDistance")
            work += (long)(innerCount + outerCount) * (inner.Length + outer.Length);
        if (method == "normal")
            work += (long)adaptiveInnerCount * inner.Length;
        if (method == "radial")
            work += (long)innerCount * (inner.Length + outer.Length);
        if (method == "pairedPoint")
            work += (long)pairedCount * (inner.Length + outer.Length + 200);
        if (work > MaximumWork)
            return new("geometry-work-budget-exceeded", true, [], Math.Max(innerCount + outerCount, pairedCount),
                0, 0, null, null, innerValid, outerValid, true, 0, 0,
                gapDetected, gapSegmentCount, largestContourGap, gapIntervals, false, false,
                default, default, 0, 0, true);
        var visibilityBudget = MaximumWork - work;

        var samples = new List<Sample>(Math.Max(innerCount + outerCount, pairedCount));
        var invalid = 0;
        var pairingInvalid = 0;
        var gapInvalid = 0;
        var invalidIndices = new List<int>();

        void RecordInvalid(int index, bool pairing)
        {
            invalid++;
            if (pairing) pairingInvalid++; else gapInvalid++;
            if (invalidIndices.Count < MaxInvalidIndices) invalidIndices.Add(index);
        }

        Query[]? innerQuery = null;
        if (method == "normal")
        {
            innerQuery = SampleBoundaryAdaptive(inner, step, innerArea, innerInfo.GapSegments, cancellationToken);
            if (innerQuery.Length != adaptiveInnerCount)
                return new("sampling-coverage-incomplete", true, [], innerCount, 0, 0, null, null,
                    innerValid, outerValid, true, 0, 0, gapDetected, gapSegmentCount, largestContourGap,
                    gapIntervals, false, false, default, default, 0, 0, true);
        }

        if (method == "minimumDistance")
        {
            var queries = SampleBoundary(outer, step, outerArea, outerInfo.GapSegments, cancellationToken);
            using var queryCurve = ToleranceGeometryJl.Curve(queries.Select(query => query.Point).ToArray(), false);
            using var measured = queryCurve.DistanceContoursXld(innerCurve, "point_to_segment");
            using var distances = measured.GetContourAttribXld("distance");
            if (distances.Length != queries.Length)
                throw new InvalidOperationException("Contour thickness distance sample count mismatch.");
            for (var i = 0; i < queries.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var query = queries[i];
                var closest = ClosestPoint(query.Point, inner, cancellationToken, out var innerSegment);
                var distance = distances[i].D;
                if (!double.IsFinite(distance) || distance < 0)
                    throw new InvalidOperationException("Contour thickness distance must be finite and non-negative.");
                var gapSample = query.InGap || innerInfo.GapSegments.Contains(innerSegment);
                var staysInside = StaysInside(query.Point, closest, outer, ref visibilityBudget, cancellationToken);
                var valid = !gapSample && staysInside && visibilityBudget >= 0;
                var angle = AngleDeg(closest, innerInfo.Centroid);
                samples.Add(new Sample("outer", i, query.Arc, query.Weight, closest, query.Point,
                    valid ? distance : 0, angle, PositionOf(query.Arc, outerInfo.Perimeter),
                    valid, query.InGap || innerInfo.GapSegments.Contains(innerSegment), !valid && !gapSample));
                if (!valid)
                {
                    if (visibilityBudget < 0)
                    {
                        return new("geometry-work-budget-exceeded", true, samples, outerCount, invalid, 0, null,
                            invalidIndices.ToArray(), innerValid, outerValid, true, 0, 0,
                            gapDetected, gapSegmentCount, largestContourGap, gapIntervals, false, false,
                            default, default, pairingInvalid, gapInvalid, true);
                    }
                    RecordInvalid(i, !gapSample);
                }
            }
            if (!options.AllowInvalidSamples && pairingInvalid > 0)
                return new("shortest-pairing-failed", true, samples, outerCount, invalid, 0, null,
                    invalidIndices.ToArray(), innerValid, outerValid, true, 0, 0,
                    gapDetected, gapSegmentCount, largestContourGap, gapIntervals, false, false,
                    default, default, pairingInvalid, gapInvalid, true);
        }
        else if (method == "normal")
        {
            for (var i = 0; i < innerQuery!.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var query = innerQuery[i];
                var outerHit = FirstRayHit(query.Point, query.Normal, outer, cancellationToken, out var outerSegment);
                var innerHit = FirstRayHit(query.Point, query.Normal, inner, cancellationToken, out _);
                var gapSample = query.InGap || (outerSegment >= 0 && outerInfo.GapSegments.Contains(outerSegment));
                var valid = double.IsFinite(outerHit) && outerHit > Epsilon
                    && innerHit >= outerHit - Epsilon && !gapSample;
                var endpoint = double.IsFinite(outerHit) && outerHit > 0 && outerHit < 1e9
                    ? new VisionPoint2D(query.Point.X + query.Normal.X * outerHit, query.Point.Y + query.Normal.Y * outerHit)
                    : query.Point;
                var angle = AngleDeg(query.Point, innerInfo.Centroid);
                samples.Add(new Sample("inner", i, query.Arc, query.Weight, query.Point, endpoint,
                    valid ? outerHit : 0, angle, PositionOf(query.Arc, innerInfo.Perimeter),
                    valid, gapSample, !valid && !gapSample));
                if (!valid) RecordInvalid(i, !gapSample);
            }
            if (!options.AllowInvalidSamples && pairingInvalid > 0)
                return new("normal-pairing-failed", true, samples, innerCount, invalid, 0, null,
                    invalidIndices.ToArray(), innerValid, outerValid, true, 0, 0,
                    gapDetected, gapSegmentCount, largestContourGap, gapIntervals, false, false,
                    default, default, pairingInvalid, gapInvalid, true);
        }
        else if (method == "radial")
        {
            var queries = SampleBoundary(inner, step, innerArea, innerInfo.GapSegments, cancellationToken);
            for (var i = 0; i < queries.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var query = queries[i];
                var dx = query.Point.X - innerInfo.Centroid.X;
                var dy = query.Point.Y - innerInfo.Centroid.Y;
                var length = MeasurementMath.Hypot(dx, dy);
                if (length <= Epsilon)
                {
                    samples.Add(new Sample("inner", i, query.Arc, query.Weight, query.Point, query.Point,
                        0, 0, PositionOf(query.Arc, innerInfo.Perimeter), false, query.InGap, true));
                    RecordInvalid(i, true);
                    continue;
                }
                var direction = new VisionPoint2D(dx / length, dy / length);
                var outerHit = FirstRayHit(query.Point, direction, outer, cancellationToken, out var outerSegment);
                var innerHit = FirstRayHit(query.Point, direction, inner, cancellationToken, out _);
                var gapSample = query.InGap || (outerSegment >= 0 && outerInfo.GapSegments.Contains(outerSegment));
                var valid = double.IsFinite(outerHit) && outerHit > Epsilon
                    && innerHit >= outerHit - Epsilon && !gapSample;
                var endpoint = valid ? new VisionPoint2D(query.Point.X + direction.X * outerHit,
                    query.Point.Y + direction.Y * outerHit) : query.Point;
                var angle = AngleDeg(query.Point, innerInfo.Centroid);
                samples.Add(new Sample("inner", i, query.Arc, query.Weight, query.Point, endpoint,
                    valid ? outerHit : 0, angle, PositionOf(query.Arc, innerInfo.Perimeter),
                    valid, gapSample, !valid && !gapSample));
                if (!valid) RecordInvalid(i, !gapSample);
            }
            if (!options.AllowInvalidSamples && pairingInvalid > 0)
                return new("radial-pairing-failed", true, samples, innerCount, invalid, 0, null,
                    invalidIndices.ToArray(), innerValid, outerValid, true, 0, 0,
                    gapDetected, gapSegmentCount, largestContourGap, gapIntervals, false, false,
                    default, default, pairingInvalid, gapInvalid, true);
        }
        else
        {
            var innerSamples = Resample(innerInfo, pairedCount);
            var outerSamples = Resample(outerInfo, pairedCount);
            var reversed = Math.Sign(innerArea) != Math.Sign(outerArea);
            var orientedOuter = reversed ? outerSamples.Reverse().ToArray() : outerSamples;
            var innerPoints = innerSamples.Select(sample => sample.Point).ToArray();
            var outerPoints = orientedOuter.Select(sample => sample.Point).ToArray();
            var (shift, _) = BestShift(innerPoints, outerPoints, cancellationToken);
            for (var i = 0; i < pairedCount; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var innerSample = innerSamples[i];
                var outerSample = orientedOuter[(i + shift) % pairedCount];
                var thickness = MeasurementMath.Hypot(
                    outerSample.Point.X - innerSample.Point.X, outerSample.Point.Y - innerSample.Point.Y);
                var gapSample = innerSample.InGap || outerSample.InGap;
                var staysInside = thickness > Epsilon
                    && StaysInside(innerSample.Point, outerSample.Point, outer, ref visibilityBudget, cancellationToken);
                var valid = !gapSample && staysInside && thickness > Epsilon && visibilityBudget >= 0;
                var angle = AngleDeg(innerSample.Point, innerInfo.Centroid);
                samples.Add(new Sample("inner", i, innerSample.Arc, pairedCount > 0 ? innerInfo.Perimeter / pairedCount : 0,
                    innerSample.Point, outerSample.Point, valid ? thickness : 0, angle,
                    pairedCount > 0 ? i / (double)pairedCount : 0, valid, gapSample, !valid && !gapSample));
                if (!valid)
                {
                    if (visibilityBudget < 0)
                    {
                        return new("geometry-work-budget-exceeded", true, samples, pairedCount, invalid, 0, null,
                            invalidIndices.ToArray(), innerValid, outerValid, true, 0, 0,
                            gapDetected, gapSegmentCount, largestContourGap, gapIntervals, false, false,
                            default, default, pairingInvalid, gapInvalid, true);
                    }
                    RecordInvalid(i, !gapSample);
                }
            }
            if (!options.AllowInvalidSamples && pairingInvalid > 0)
                return new("paired-point-pairing-failed", true, samples, pairedCount, invalid, 0, null,
                    invalidIndices.ToArray(), innerValid, outerValid, true, 0, 0,
                    gapDetected, gapSegmentCount, largestContourGap, gapIntervals, false, false,
                    default, default, pairingInvalid, gapInvalid, true);
        }

        var validSamples = samples.Where(sample => sample.Valid).ToList();
        if (validSamples.Count == 0)
            return new("sampling-coverage-incomplete", true, samples, samples.Count, invalid, 0, null,
                invalidIndices.ToArray(), innerValid, outerValid, true, 0, 0,
                gapDetected, gapSegmentCount, largestContourGap, gapIntervals, false, false,
                default, default, pairingInvalid, gapInvalid, true);

        var requested = method switch
        {
            "minimumDistance" => outerCount,
            "normal" => innerCount,
            "radial" => innerCount,
            _ => pairedCount
        };

        double primaryMinimum;
        VisionLine2D? primaryLine;
        VisionPoint2D primaryInner;
        VisionPoint2D primaryOuter;
        var minimumExact = false;
        var gapAffectedMinimum = false;
        if (method is "minimumDistance" or "normal")
        {
            var visible = StaysInside(minimumStart, minimumEnd, outer, ref visibilityBudget, cancellationToken);
            if (visibilityBudget < 0)
                return new("geometry-work-budget-exceeded", true, samples, requested, invalid, 0, null,
                    invalidIndices.ToArray(), innerValid, outerValid, true, 0, 0,
                    gapDetected, gapSegmentCount, largestContourGap, gapIntervals, false, false,
                    default, default, pairingInvalid, gapInvalid, true);
            var gapAffected = TouchesGap(minimumStart, minimumEnd, innerInfo, outerInfo, gapIntervals);
            if (!visible || gapAffected)

            {
                if (!visible && !options.AllowInvalidSamples)
                {
                    RecordInvalid(-1, true);
                    return new(method == "minimumDistance" ? "shortest-pairing-failed" : "normal-pairing-failed",
                        true, samples, requested, invalid, 0, null, invalidIndices.ToArray(),
                        innerValid, outerValid, true, 0, 0, gapDetected, gapSegmentCount,
                        largestContourGap, gapIntervals, false, gapAffected, default, default,
                        pairingInvalid, gapInvalid, true);
                }
                if (!visible) RecordInvalid(-1, true);
                gapAffectedMinimum = gapAffected;
                var best = validSamples.OrderBy(sample => sample.Thickness).First();
                primaryMinimum = best.Thickness;
                primaryLine = new VisionLine2D(best.Inner, best.Outer);
                primaryInner = best.Inner;
                primaryOuter = best.Outer;
            }
            else
            {
                primaryMinimum = minimum;
                primaryLine = new VisionLine2D(minimumStart, minimumEnd);
                primaryInner = minimumStart;
                primaryOuter = minimumEnd;
                minimumExact = true;
            }
        }
        else
        {
            var best = validSamples.OrderBy(sample => sample.Thickness).First();
            primaryMinimum = best.Thickness;
            primaryLine = new VisionLine2D(best.Inner, best.Outer);
            primaryInner = best.Inner;
            primaryOuter = best.Outer;
        }
        cancellationToken.ThrowIfCancellationRequested();
        var validRatio = samples.Count > 0 ? validSamples.Count / (double)samples.Count : 0;
        var score = 0.35 * (innerValid ? 1 : 0) + 0.25 * (outerValid ? 1 : 0)
            + 0.25 + 0.15 * Math.Clamp(validRatio, 0, 1);
        return new("ok", true, samples, requested, invalid, primaryMinimum, primaryLine,
            invalidIndices.ToArray(), innerValid, outerValid, true, 0, Math.Clamp(score, 0, 1),
            gapDetected, gapSegmentCount, largestContourGap, gapIntervals, minimumExact,
            gapAffectedMinimum, primaryInner, primaryOuter, pairingInvalid, gapInvalid, true);
    }

    public static string NormalizeMethod(string? value)
    {
        var normalized = (value ?? "minimumDistance").Trim().ToLowerInvariant();
        return normalized switch
        {
            "shortest" or "minimumdistance" or "minimum_distance" or "minimum-distance" or "shortestdistance" => "minimumDistance",
            "innernormal" or "inner_normal" or "normal" => "normal",
            "radial" or "radialray" => "radial",
            "pairedpoint" or "paired_point" or "paired-point" or "paired" => "pairedPoint",
            _ => normalized
        };
    }

    private static Result Missing(
        string reason, bool contained, int requested, int invalid, double minimum,
        bool innerValid, bool outerValid, bool nestedValid, int intersectionCount, double score,
        bool innerClosed, bool outerClosed)
        => new(reason, contained, [], requested, invalid, minimum, null, null,
            innerValid, outerValid, nestedValid, intersectionCount, score,
            false, 0, 0, null, false, false, default, default, 0, 0, innerClosed && outerClosed);

    private static ContourInfo AnalyzeContour(
        VisionPoint2D[] points, string name, double gapRatio, CancellationToken cancellationToken)
    {
        var count = points.Length;
        var lengths = new double[count];
        var arcStarts = new double[count];
        var perimeter = 0d;
        for (var i = 0; i < count; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var next = points[(i + 1) % count];
            arcStarts[i] = perimeter;
            lengths[i] = MeasurementMath.Hypot(next.X - points[i].X, next.Y - points[i].Y);
            perimeter += lengths[i];
        }
        var sorted = lengths.OrderBy(value => value).ToArray();
        var median = count == 0 ? 0 : count % 2 == 1
            ? sorted[count / 2]
            : (sorted[count / 2 - 1] + sorted[count / 2]) / 2;
        var max = lengths.Length == 0 ? 0 : lengths.Max();
        var gapSegments = new HashSet<int>();
        var gaps = new List<GapInterval>();
        if (gapRatio > 0 && median > Epsilon && double.IsFinite(gapRatio))
        {
            var threshold = gapRatio * median;
            for (var i = 0; i < count; i++)
            {
                if (lengths[i] <= threshold) continue;
                gapSegments.Add(i);
                if (gaps.Count < MaxGapIntervals)
                    gaps.Add(new GapInterval(name, i, arcStarts[i], arcStarts[i] + lengths[i], lengths[i]));
            }
        }
        return new ContourInfo
        {
            Points = points,
            Name = name,
            SignedArea = SignedArea(points),
            Centroid = Centroid(points),
            SegmentLengths = lengths,
            ArcStarts = arcStarts,
            Perimeter = perimeter,
            MedianSegmentLength = median,
            MaxSegmentLength = max,
            GapSegments = gapSegments,
            Gaps = gaps
        };
    }

    private readonly record struct ResampledSample(VisionPoint2D Point, double Arc, bool InGap);

    private static ResampledSample[] Resample(ContourInfo info, int count)
    {
        var result = new ResampledSample[count];
        if (count <= 0 || info.Perimeter <= Epsilon) return result;
        var segment = 0;
        for (var i = 0; i < count; i++)
        {
            var arc = info.Perimeter * i / count;
            while (segment < info.Points.Length - 1
                && arc >= info.ArcStarts[segment] + info.SegmentLengths[segment])
                segment++;
            var length = info.SegmentLengths[segment];
            var fraction = length > Epsilon
                ? Math.Clamp((arc - info.ArcStarts[segment]) / length, 0, 1)
                : 0;
            var a = info.Points[segment];
            var b = info.Points[(segment + 1) % info.Points.Length];
            result[i] = new ResampledSample(
                new VisionPoint2D(a.X + (b.X - a.X) * fraction, a.Y + (b.Y - a.Y) * fraction),
                arc, IsInGap(info, arc));
        }
        return result;
    }

    private static bool IsInGap(ContourInfo info, double arc)
        => info.Gaps.Any(gap => arc >= gap.ArcStart - 1e-9 && arc <= gap.ArcEnd + 1e-9);

    private static (int Shift, double Cost) BestShift(
        VisionPoint2D[] inner, VisionPoint2D[] outer, CancellationToken cancellationToken)
    {
        var count = inner.Length;
        if (count == 0) return (0, 0);
        double Cost(int shift)
        {
            var sum = 0d;
            for (var i = 0; i < count; i++)
            {
                if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                var a = inner[i];
                var b = outer[(i + shift) % count];
                var dx = a.X - b.X;
                var dy = a.Y - b.Y;
                sum += dx * dx + dy * dy;
            }
            return sum;
        }
        var coarse = Math.Max(1, count / 64);
        var bestShift = 0;
        var bestCost = double.PositiveInfinity;
        for (var shift = 0; shift < count; shift += coarse)
        {
            var cost = Cost(shift);
            if (cost < bestCost) { bestCost = cost; bestShift = shift; }
        }
        if (coarse > 1)
        {
            var from = bestShift - coarse;
            var to = bestShift + coarse;
            for (var shift = from; shift <= to; shift++)
            {
                var normalized = ((shift % count) + count) % count;
                if (normalized % coarse == 0) continue;
                var cost = Cost(normalized);
                if (cost < bestCost) { bestCost = cost; bestShift = normalized; }
            }
        }
        return (bestShift, bestCost);
    }

    private static bool TouchesGap(
        VisionPoint2D start, VisionPoint2D end,
        ContourInfo inner, ContourInfo outer, IReadOnlyList<GapInterval> gaps)
    {
        foreach (var gap in gaps)
        {
            var info = gap.Contour == inner.Name ? inner : outer;
            var a = info.Points[gap.SegmentIndex];
            var b = info.Points[(gap.SegmentIndex + 1) % info.Points.Length];
            if (DistanceToSegment(start, a, b) <= 1e-6 || DistanceToSegment(end, a, b) <= 1e-6)
                return true;
            if (SegmentsProperlyIntersect(start, end, a, b))
                return true;
        }
        return false;
    }

    private static double DistanceToSegment(VisionPoint2D point, VisionPoint2D a, VisionPoint2D b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var denominator = dx * dx + dy * dy;
        if (denominator <= Epsilon) return MeasurementMath.Hypot(point.X - a.X, point.Y - a.Y);
        var fraction = Math.Clamp(((point.X - a.X) * dx + (point.Y - a.Y) * dy) / denominator, 0, 1);
        return MeasurementMath.Hypot(point.X - (a.X + dx * fraction), point.Y - (a.Y + dy * fraction));
    }

    private static bool SegmentsProperlyIntersect(VisionPoint2D a, VisionPoint2D b, VisionPoint2D c, VisionPoint2D d)
    {
        double Cross(VisionPoint2D o, VisionPoint2D p, VisionPoint2D q)
            => (p.X - o.X) * (q.Y - o.Y) - (p.Y - o.Y) * (q.X - o.X);
        var d1 = Cross(c, d, a);
        var d2 = Cross(c, d, b);
        var d3 = Cross(a, b, c);
        var d4 = Cross(a, b, d);
        return ((d1 > Epsilon && d2 < -Epsilon) || (d1 < -Epsilon && d2 > Epsilon))
            && ((d3 > Epsilon && d4 < -Epsilon) || (d3 < -Epsilon && d4 > Epsilon));
    }

    private static double PositionOf(double arc, double perimeter)
        => perimeter > Epsilon ? Math.Clamp(arc / perimeter, 0, 1) : 0;

    private static double AngleDeg(VisionPoint2D point, VisionPoint2D center)
    {
        var angle = Math.Atan2(point.Y - center.Y, point.X - center.X) * 180d / Math.PI;
        return angle < 0 ? angle + 360 : angle;
    }

    private static VisionPoint2D Centroid(VisionPoint2D[] points)
    {
        var count = points.Length;
        if (count == 0) return default;
        var crossSum = 0d;
        var xSum = 0d;
        var ySum = 0d;
        for (var i = 0; i < count; i++)
        {
            var a = points[i];
            var b = points[(i + 1) % count];
            var cross = a.X * b.Y - b.X * a.Y;
            crossSum += cross;
            xSum += (a.X + b.X) * cross;
            ySum += (a.Y + b.Y) * cross;
        }
        if (Math.Abs(crossSum) <= Epsilon)
        {
            var meanX = 0d;
            var meanY = 0d;
            foreach (var p in points) { meanX += p.X; meanY += p.Y; }
            return new VisionPoint2D(meanX / count, meanY / count);
        }
        return new VisionPoint2D(xSum / (3 * crossSum), ySum / (3 * crossSum));
    }

    private static int RequiredSamples(VisionPoint2D[] points, double step, int budget)
    {
        var count = 0d;
        for (var i = 0; i < points.Length; i++)
        {
            var next = points[(i + 1) % points.Length];
            count += Math.Max(1, Math.Ceiling(MeasurementMath.Hypot(next.X - points[i].X, next.Y - points[i].Y) / step));
            if (count > budget) return budget + 1;
        }
        return (int)count;
    }

    private static Query[] SampleBoundaryAdaptive(
        VisionPoint2D[] points, double step, double area, HashSet<int> gapSegments, CancellationToken cancellationToken)
    {
        var coarse = SampleBoundary(points, step, area, gapSegments, cancellationToken);
        var refined = new List<Query>(checked(coarse.Length * 2));
        var sign = Math.Sign(area);
        for (var i = 0; i < coarse.Length; i++)
        {
            var query = coarse[i];
            var next = coarse[(i + 1) % coarse.Length];
            var dx = next.Point.X - query.Point.X;
            var dy = next.Point.Y - query.Point.Y;
            var length = MeasurementMath.Hypot(dx, dy);
            if (length <= Epsilon) return [];
            // The midpoint belongs to the outgoing edge. At a corner the vertex
            // bisector is only valid at the vertex itself; translating along that
            // bisector would move the probe off the boundary and corrupt thickness.
            var midpoint = new VisionPoint2D(query.Point.X + dx / 2, query.Point.Y + dy / 2);
            var midpointNormal = new VisionPoint2D(sign * dy / length, -sign * dx / length);
            var half = query.Weight / 2;
            refined.Add(query with { Weight = half });
            refined.Add(new Query(midpoint, midpointNormal, query.Arc + half, half, query.InGap));
        }
        return refined.ToArray();
    }

    private static Query[] SampleBoundary(
        VisionPoint2D[] points, double step, double area, HashSet<int> gapSegments, CancellationToken cancellationToken)
    {
        var queries = new List<Query>();
        var arc = 0d;
        for (var i = 0; i < points.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var point = points[i]; var next = points[(i + 1) % points.Length];
            var previous = points[(i + points.Length - 1) % points.Length];
            var dx = next.X - point.X; var dy = next.Y - point.Y;
            var length = MeasurementMath.Hypot(dx, dy);
            var previousLength = MeasurementMath.Hypot(point.X - previous.X, point.Y - previous.Y);
            var sign = Math.Sign(area);
            var normal = new VisionPoint2D(sign * dy / length, -sign * dx / length);
            var bisector = new VisionPoint2D(normal.X + sign * (point.Y - previous.Y) / previousLength,
                normal.Y - sign * (point.X - previous.X) / previousLength);
            var magnitude = MeasurementMath.Hypot(bisector.X, bisector.Y);
            var vertexNormal = magnitude > 1e-12 ? new VisionPoint2D(bisector.X / magnitude, bisector.Y / magnitude) : new(0, 0);
            var parts = Math.Max(1, (int)Math.Ceiling(length / step));
            var inGap = gapSegments.Contains(i);
            for (var part = 0; part < parts; part++)
            {
                if ((part & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                var fraction = part / (double)parts;
                queries.Add(new(new(point.X + dx * fraction, point.Y + dy * fraction),
                    part == 0 ? vertexNormal : normal,
                    arc + length * fraction, length / parts, inGap));
            }
            arc += length;
        }
        return queries.ToArray();
    }

    private static double SignedArea(VisionPoint2D[] points)
    {
        var origin = points[0]; var area = 0d;
        for (var i = 1; i + 1 < points.Length; i++)
            area += (points[i].X - origin.X) * (points[i + 1].Y - origin.Y) - (points[i].Y - origin.Y) * (points[i + 1].X - origin.X);
        return area / 2;
    }

    private static VisionPoint2D ClosestPoint(
        VisionPoint2D point, VisionPoint2D[] target, CancellationToken cancellationToken, out int segmentIndex)
    {
        var closest = target[0]; var best = double.PositiveInfinity;
        segmentIndex = 0;
        for (var i = 0; i < target.Length; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var a = target[i]; var b = target[(i + 1) % target.Length];
            var dx = b.X - a.X; var dy = b.Y - a.Y;
            var denominator = dx * dx + dy * dy;
            var fraction = denominator <= Epsilon ? 0
                : Math.Clamp(((point.X - a.X) * dx + (point.Y - a.Y) * dy) / denominator, 0, 1);
            var candidate = new VisionPoint2D(a.X + dx * fraction, a.Y + dy * fraction);
            var distance = MeasurementMath.Hypot(candidate.X - point.X, candidate.Y - point.Y);
            if (distance < best) { best = distance; closest = candidate; segmentIndex = i; }
        }
        return closest;
    }

    private static double FirstRayHit(
        VisionPoint2D point, VisionPoint2D normal, VisionPoint2D[] target,
        CancellationToken cancellationToken, out int segmentIndex)
    {
        var first = double.PositiveInfinity;
        segmentIndex = -1;
        for (var i = 0; i < target.Length; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var a = target[i]; var b = target[(i + 1) % target.Length];
            var dx = b.X - a.X; var dy = b.Y - a.Y;
            var denominator = normal.X * dy - normal.Y * dx;
            if (Math.Abs(denominator) < 1e-12) continue;
            var wx = a.X - point.X; var wy = a.Y - point.Y;
            var distance = (wx * dy - wy * dx) / denominator;
            var fraction = (wx * normal.Y - wy * normal.X) / denominator;
            if (distance > Epsilon && fraction >= -1e-10 && fraction <= 1 + 1e-10 && distance < first)
            {
                first = distance;
                segmentIndex = i;
            }
        }
        return first;
    }

    private static bool StaysInside(VisionPoint2D start, VisionPoint2D end, VisionPoint2D[] boundary,
        ref long remainingWork, CancellationToken cancellationToken)
    {
        var dx = end.X - start.X; var dy = end.Y - start.Y;
        var cuts = new List<double> { 0, 1 };
        for (var i = 0; i < boundary.Length; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var a = boundary[i]; var b = boundary[(i + 1) % boundary.Length];
            var sx = b.X - a.X; var sy = b.Y - a.Y;
            var denominator = dx * sy - dy * sx;
            if (Math.Abs(denominator) < 1e-12) continue;
            var wx = a.X - start.X; var wy = a.Y - start.Y;
            var t = (wx * sy - wy * sx) / denominator;
            var u = (wx * dy - wy * dx) / denominator;
            if (t > 0 && t < 1 && u >= -1e-10 && u <= 1 + 1e-10) cuts.Add(t);
        }
        cuts.Sort();
        for (var i = 1; i < cuts.Count; i++)
        {
            if (cuts[i] - cuts[i - 1] <= 1e-10) continue;
            remainingWork -= boundary.Length;
            if (remainingWork < 0) return false;
            var fraction = (cuts[i] + cuts[i - 1]) / 2;
            var point = new VisionPoint2D(start.X + dx * fraction, start.Y + dy * fraction);
            var inside = false; var onBoundary = false;
            // JLVision 的最近点/交点坐标为单精度回传，数值误差可达 1e-5 px；
            // 贴边判定必须覆盖该误差，否则端点附近的微小缝隙会被误判为离开轮廓。
            const double boundaryTolerance = 1e-5;
            for (var j = 0; j < boundary.Length; j++)
            {
                if ((j & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                var a = boundary[j]; var b = boundary[(j + 1) % boundary.Length];
                var sx = b.X - a.X; var sy = b.Y - a.Y;
                if (Math.Abs((point.X - a.X) * sy - (point.Y - a.Y) * sx) <= boundaryTolerance * MeasurementMath.Hypot(sx, sy)
                    && point.X >= Math.Min(a.X, b.X) - boundaryTolerance && point.X <= Math.Max(a.X, b.X) + boundaryTolerance
                    && point.Y >= Math.Min(a.Y, b.Y) - boundaryTolerance && point.Y <= Math.Max(a.Y, b.Y) + boundaryTolerance)
                { onBoundary = true; break; }
                if ((a.Y > point.Y) != (b.Y > point.Y) && point.X < a.X + (point.Y - a.Y) * sx / sy) inside = !inside;
            }
            // A grazing contact or a pixel staircase along the boundary is not an exit.
            if (!inside && !onBoundary) return false;
        }
        return true;
    }
}
