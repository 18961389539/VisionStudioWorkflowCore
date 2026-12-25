namespace VisionStudio.Algorithms.ThreeD;

public sealed record DeviationAnomalyRegion(
    int RegionId,
    Vec3d Center,
    Vec3d BoundsMin,
    Vec3d BoundsMax,
    int PointCount,
    double MaxSignedDeviation,
    double MeanSignedDeviation,
    string Polarity);

public sealed record HeatmapVertex3D(
    double X,
    double Y,
    double Z,
    double SignedDeviation,
    double NormalizedValue,
    byte R,
    byte G,
    byte B);

public sealed record SurfaceHeatmapPayload(
    string ColorScale,
    double MinRange,
    double MaxRange,
    double Tolerance,
    int TotalPointCount,
    int SampledPointCount,
    IReadOnlyList<HeatmapVertex3D> Points);

public sealed record CadDeviationResult(
    int SampleCount,
    double MaxDeviation,
    double MaxPositiveDeviation,
    double MaxNegativeDeviation,
    double MeanDeviation,
    double MeanAbsDeviation,
    double RmsDeviation,
    double StdDeviation,
    double MedianAbsDeviation,
    double P95AbsDeviation,
    double Tolerance,
    int WithinToleranceCount,
    int OutOfToleranceCount,
    double PassRate,
    bool Passed,
    IReadOnlyList<DeviationAnomalyRegion> AnomalyRegions,
    SurfaceHeatmapPayload Heatmap);

public static class CadDeviationAnalyzer
{
    public static CadDeviationResult CompareToMesh(
        PointCloud3D measured,
        TriangleMesh3D referenceMesh,
        double tolerance = 0.5,
        int maxHeatmapPoints = 2000,
        string colorScale = "coolwarm")
    {
        ArgumentNullException.ThrowIfNull(measured);
        ArgumentNullException.ThrowIfNull(referenceMesh);
        if (measured.IsEmpty || referenceMesh.IsEmpty)
            return EmptyResult(tolerance, colorScale);

        var bvh = new MeshBvh3D(referenceMesh);
        var pts = measured.Points;
        var signedDistances = new double[pts.Count];
        for (var i = 0; i < pts.Count; i++)
        {
            var (_, _, sd) = bvh.ClosestPointAndSignedDistance(pts[i]);
            signedDistances[i] = sd;
        }

        return BuildResult(pts, signedDistances, tolerance, maxHeatmapPoints, colorScale);
    }

    public static CadDeviationResult CompareToPointCloud(
        PointCloud3D measured,
        PointCloud3D referenceCloud,
        double tolerance = 0.5,
        int maxHeatmapPoints = 2000,
        string colorScale = "coolwarm")
    {
        ArgumentNullException.ThrowIfNull(measured);
        ArgumentNullException.ThrowIfNull(referenceCloud);
        if (measured.IsEmpty || referenceCloud.IsEmpty)
            return EmptyResult(tolerance, colorScale);

        var refWithNormals = referenceCloud.HasNormals
            ? referenceCloud
            : referenceCloud.EstimateNormals();
        var tree = new KdTree3D(refWithNormals);
        var refPts = refWithNormals.Points;
        var refNorms = refWithNormals.Normals;

        var pts = measured.Points;
        var signedDistances = new double[pts.Count];
        for (var i = 0; i < pts.Count; i++)
        {
            var (idx, d2) = tree.NearestNeighbor(pts[i]);
            var dist = Math.Sqrt(d2);
            if (idx >= 0 && refNorms is not null)
            {
                var diff = pts[i] - refPts[idx];
                var sign = Vec3d.Dot(diff, refNorms[idx]) >= 0 ? 1.0 : -1.0;
                signedDistances[i] = sign * dist;
            }
            else
            {
                signedDistances[i] = dist;
            }
        }

        return BuildResult(pts, signedDistances, tolerance, maxHeatmapPoints, colorScale);
    }

    private static CadDeviationResult BuildResult(
        IReadOnlyList<Vec3d> pts,
        double[] signedDistances,
        double tolerance,
        int maxHeatmapPoints,
        string colorScale)
    {
        var n = pts.Count;
        var absDistances = new double[n];
        double sumSigned = 0;
        double sumAbs = 0;
        double sumSq = 0;
        double maxPos = 0;
        double maxNeg = 0;
        double maxAbs = 0;
        var withinTol = 0;
        var anomalyIndices = new List<int>();

        for (var i = 0; i < n; i++)
        {
            var sd = signedDistances[i];
            var ad = Math.Abs(sd);
            absDistances[i] = ad;
            sumSigned += sd;
            sumAbs += ad;
            sumSq += sd * sd;
            if (sd > maxPos) maxPos = sd;
            if (sd < maxNeg) maxNeg = sd;
            if (ad > maxAbs) maxAbs = ad;
            if (tolerance <= 0 || ad <= tolerance) withinTol++;
            else anomalyIndices.Add(i);
        }

        var meanSigned = sumSigned / n;
        var meanAbs = sumAbs / n;
        var rms = Math.Sqrt(sumSq / n);

        double varSum = 0;
        for (var i = 0; i < n; i++)
        {
            var diff = signedDistances[i] - meanSigned;
            varSum += diff * diff;
        }
        var stdDev = Math.Sqrt(varSum / n);

        var sortedAbs = (double[])absDistances.Clone();
        Array.Sort(sortedAbs);
        var medianAbs = sortedAbs[n / 2];
        var p95Abs = sortedAbs[(int)Math.Min(n - 1, Math.Floor(n * 0.95))];

        var passRate = (double)withinTol / n;
        var passed = tolerance <= 0 || anomalyIndices.Count == 0;

        var clusterRadius = Math.Max(tolerance * 5.0, BoundingBox3D.FromPoints(pts).Diagonal * 0.10);
        var anomalyRegions = ClusterAnomalies(pts, signedDistances, anomalyIndices, clusterRadius);

        var rangeLimit = tolerance > 0 ? tolerance * 2.0 : Math.Max(maxAbs, 1e-6);
        var minRange = -rangeLimit;
        var maxRange = rangeLimit;

        var step = maxHeatmapPoints > 0 && n > maxHeatmapPoints ? (double)n / maxHeatmapPoints : 1.0;
        var heatmapCount = maxHeatmapPoints > 0 ? Math.Min(n, maxHeatmapPoints) : n;
        var heatmapPts = new List<HeatmapVertex3D>(heatmapCount);
        for (var k = 0; k < heatmapCount; k++)
        {
            var idx = Math.Min(n - 1, (int)(k * step));
            var p = pts[idx];
            var sd = signedDistances[idx];
            var norm = Math.Clamp((sd - minRange) / Math.Max(1e-12, maxRange - minRange), 0.0, 1.0);
            var (r, g, b) = MapColor(norm, colorScale);
            heatmapPts.Add(new HeatmapVertex3D(p.X, p.Y, p.Z, sd, norm, r, g, b));
        }

        var heatmap = new SurfaceHeatmapPayload(
            ColorScale: colorScale,
            MinRange: minRange,
            MaxRange: maxRange,
            Tolerance: tolerance,
            TotalPointCount: n,
            SampledPointCount: heatmapPts.Count,
            Points: heatmapPts);

        return new CadDeviationResult(
            SampleCount: n,
            MaxDeviation: maxAbs,
            MaxPositiveDeviation: maxPos,
            MaxNegativeDeviation: maxNeg,
            MeanDeviation: meanSigned,
            MeanAbsDeviation: meanAbs,
            RmsDeviation: rms,
            StdDeviation: stdDev,
            MedianAbsDeviation: medianAbs,
            P95AbsDeviation: p95Abs,
            Tolerance: tolerance,
            WithinToleranceCount: withinTol,
            OutOfToleranceCount: anomalyIndices.Count,
            PassRate: passRate,
            Passed: passed,
            AnomalyRegions: anomalyRegions,
            Heatmap: heatmap);
    }

    private static List<DeviationAnomalyRegion> ClusterAnomalies(
        IReadOnlyList<Vec3d> allPoints,
        double[] signedDistances,
        List<int> anomalyIndices,
        double clusterRadius)
    {
        var regions = new List<DeviationAnomalyRegion>();
        if (anomalyIndices.Count == 0) return regions;

        var anomalyPts = new Vec3d[anomalyIndices.Count];
        for (var i = 0; i < anomalyIndices.Count; i++)
            anomalyPts[i] = allPoints[anomalyIndices[i]];

        var tree = new KdTree3D(anomalyPts);
        var visited = new bool[anomalyIndices.Count];
        var queue = new Queue<int>();
        var regionId = 1;

        for (var i = 0; i < anomalyIndices.Count; i++)
        {
            if (visited[i]) continue;
            visited[i] = true;
            queue.Enqueue(i);

            var clusterPts = new List<Vec3d>();
            var clusterDevs = new List<double>();
            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                var origIdx = anomalyIndices[cur];
                clusterPts.Add(allPoints[origIdx]);
                clusterDevs.Add(signedDistances[origIdx]);

                var neighbors = tree.RadiusSearch(anomalyPts[cur], clusterRadius);
                for (var n = 0; n < neighbors.Count; n++)
                {
                    var ni = neighbors[n].Index;
                    if (!visited[ni])
                    {
                        visited[ni] = true;
                        queue.Enqueue(ni);
                    }
                }
            }

            var bounds = BoundingBox3D.FromPoints(clusterPts);
            var sum = Vec3d.Zero;
            for (var k = 0; k < clusterPts.Count; k++) sum += clusterPts[k];
            var center = sum / clusterPts.Count;

            double maxSigned = 0;
            double sumSigned = 0;
            var hasPos = false;
            var hasNeg = false;
            for (var k = 0; k < clusterDevs.Count; k++)
            {
                var d = clusterDevs[k];
                sumSigned += d;
                if (Math.Abs(d) > Math.Abs(maxSigned)) maxSigned = d;
                if (d > 0) hasPos = true;
                else if (d < 0) hasNeg = true;
            }

            var polarity = hasPos && hasNeg ? "mixed" : hasPos ? "positive_excess" : "negative_undercut";
            regions.Add(new DeviationAnomalyRegion(
                RegionId: regionId++,
                Center: center,
                BoundsMin: bounds.Min,
                BoundsMax: bounds.Max,
                PointCount: clusterPts.Count,
                MaxSignedDeviation: maxSigned,
                MeanSignedDeviation: sumSigned / clusterDevs.Count,
                Polarity: polarity));
        }

        return regions.OrderByDescending(r => Math.Abs(r.MaxSignedDeviation)).ToList();
    }

    private static (byte R, byte G, byte B) MapColor(double t, string colorScale)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        if (colorScale.Equals("jet", StringComparison.OrdinalIgnoreCase))
        {
            var r = Math.Clamp(1.5 - Math.Abs(4.0 * t - 3.0), 0.0, 1.0);
            var g = Math.Clamp(1.5 - Math.Abs(4.0 * t - 2.0), 0.0, 1.0);
            var b = Math.Clamp(1.5 - Math.Abs(4.0 * t - 1.0), 0.0, 1.0);
            return ((byte)(r * 255), (byte)(g * 255), (byte)(b * 255));
        }

        // Default coolwarm: 0.0=blue (0,80,255) -> 0.5=white/neutral (240,240,240) -> 1.0=red (255,40,30)
        if (t < 0.5)
        {
            var u = t * 2.0;
            return ((byte)(240 * u), (byte)(80 + 160 * u), (byte)(255 - 15 * u));
        }
        else
        {
            var u = (t - 0.5) * 2.0;
            return ((byte)(240 + 15 * u), (byte)(240 - 200 * u), (byte)(240 - 210 * u));
        }
    }

    private static CadDeviationResult EmptyResult(double tolerance, string colorScale) =>
        new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, tolerance, 0, 0, 0, false, [],
            new SurfaceHeatmapPayload(colorScale, -tolerance, tolerance, tolerance, 0, 0, []));
}
