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

public sealed record HeightMapPayload(
    string GenerationMethod,
    string VoidFillMethod,
    string Unit,
    int GridWidth,
    int GridHeight,
    double GridResolution,
    double OriginX,
    double OriginY,
    double MinValue,
    double MaxValue,
    int ValidCellCount,
    int TotalCellCount,
    double ValidCellRatio,
    double?[] GridValues);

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
    SurfaceHeatmapPayload Heatmap,
    [property: System.Text.Json.Serialization.JsonIgnore] IReadOnlyList<double>? SignedDeviations = null);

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
            Heatmap: heatmap,
            SignedDeviations: signedDistances);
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

    public static HeightMapPayload BuildHeightMap(
        PointCloud3D cloud,
        string generationMethod = "cadNormalDeviation",
        double gridResolution = 0.0,
        string voidFillMethod = "none",
        string unit = "mm",
        IReadOnlyList<double>? signedDeviations = null)
    {
        var method = string.IsNullOrWhiteSpace(generationMethod) ? "cadNormalDeviation" : generationMethod.Trim();
        var fill = string.IsNullOrWhiteSpace(voidFillMethod) ? "none" : voidFillMethod.Trim();
        if (cloud is null || cloud.IsEmpty)
        {
            return new HeightMapPayload(method, fill, unit, 0, 0, gridResolution, 0, 0, 0, 0, 0, 0, 0, []);
        }

        var pts = cloud.Points;
        var n = pts.Count;
        var values = new double[n];

        if (method.Equals("orthographicZ", StringComparison.OrdinalIgnoreCase))
        {
            for (var i = 0; i < n; i++) values[i] = pts[i].Z;
        }
        else if (method.Equals("planeFitRelative", StringComparison.OrdinalIgnoreCase))
        {
            var (a, b, c) = FitPlaneZ(pts);
            for (var i = 0; i < n; i++) values[i] = pts[i].Z - (a * pts[i].X + b * pts[i].Y + c);
        }
        else
        {
            if (signedDeviations is not null && signedDeviations.Count == n)
            {
                for (var i = 0; i < n; i++) values[i] = signedDeviations[i];
            }
            else
            {
                for (var i = 0; i < n; i++) values[i] = pts[i].Z;
            }
        }

        var bounds = cloud.Bounds;
        var spanX = Math.Max(1e-6, bounds.Max.X - bounds.Min.X);
        var spanY = Math.Max(1e-6, bounds.Max.Y - bounds.Min.Y);
        var res = gridResolution > 1e-9
            ? gridResolution
            : Math.Max(spanX, spanY) / 32.0;
        if (res < 1e-6) res = 1e-6;

        var width = Math.Clamp((int)Math.Ceiling(spanX / res) + 1, 1, 128);
        var height = Math.Clamp((int)Math.Ceiling(spanY / res) + 1, 1, 128);
        res = Math.Max(res, Math.Max(spanX / 127.0, spanY / 127.0));

        var sums = new double[width * height];
        var counts = new int[width * height];
        for (var i = 0; i < n; i++)
        {
            var gx = Math.Clamp((int)Math.Floor((pts[i].X - bounds.Min.X) / res), 0, width - 1);
            var gy = Math.Clamp((int)Math.Floor((pts[i].Y - bounds.Min.Y) / res), 0, height - 1);
            var cell = gy * width + gx;
            sums[cell] += values[i];
            counts[cell]++;
        }

        var grid = new double?[width * height];
        var populated = new List<(int X, int Y, double Val)>();
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var idx = y * width + x;
                if (counts[idx] > 0)
                {
                    var v = sums[idx] / counts[idx];
                    grid[idx] = v;
                    populated.Add((x, y, v));
                }
            }
        }

        if (populated.Count > 0 && !fill.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            var useIdw = fill.Equals("idw", StringComparison.OrdinalIgnoreCase);
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var idx = y * width + x;
                    if (grid[idx].HasValue) continue;

                    if (useIdw)
                    {
                        double wSum = 0;
                        double vSum = 0;
                        foreach (var p in populated)
                        {
                            var d2 = (p.X - x) * (p.X - x) + (p.Y - y) * (p.Y - y);
                            if (d2 > 64) continue;
                            var w = 1.0 / d2;
                            wSum += w;
                            vSum += w * p.Val;
                        }
                        if (wSum > 0) grid[idx] = vSum / wSum;
                    }
                    else
                    {
                        double bestD2 = double.MaxValue;
                        double? bestVal = null;
                        foreach (var p in populated)
                        {
                            var d2 = (p.X - x) * (p.X - x) + (p.Y - y) * (p.Y - y);
                            if (d2 < bestD2)
                            {
                                bestD2 = d2;
                                bestVal = p.Val;
                            }
                        }
                        if (bestVal.HasValue && bestD2 <= 64) grid[idx] = bestVal.Value;
                    }
                }
            }
        }

        var validCells = 0;
        var minVal = double.PositiveInfinity;
        var maxVal = double.NegativeInfinity;
        for (var i = 0; i < grid.Length; i++)
        {
            if (grid[i] is { } v)
            {
                validCells++;
                if (v < minVal) minVal = v;
                if (v > maxVal) maxVal = v;
            }
        }
        if (validCells == 0)
        {
            minVal = 0;
            maxVal = 0;
        }

        return new HeightMapPayload(
            GenerationMethod: method,
            VoidFillMethod: fill,
            Unit: unit,
            GridWidth: width,
            GridHeight: height,
            GridResolution: res,
            OriginX: bounds.Min.X,
            OriginY: bounds.Min.Y,
            MinValue: minVal,
            MaxValue: maxVal,
            ValidCellCount: validCells,
            TotalCellCount: grid.Length,
            ValidCellRatio: grid.Length > 0 ? Math.Round((double)validCells / grid.Length, 4) : 0,
            GridValues: grid);
    }

    private static (double A, double B, double C) FitPlaneZ(IReadOnlyList<Vec3d> pts)
    {
        var n = pts.Count;
        if (n < 3) return (0, 0, n > 0 ? pts.Average(p => p.Z) : 0);

        double sxx = 0, sxy = 0, sx = 0, syy = 0, sy = 0, sxz = 0, syz = 0, sz = 0;
        for (var i = 0; i < n; i++)
        {
            var p = pts[i];
            sxx += p.X * p.X;
            sxy += p.X * p.Y;
            sx += p.X;
            syy += p.Y * p.Y;
            sy += p.Y;
            sxz += p.X * p.Z;
            syz += p.Y * p.Z;
            sz += p.Z;
        }

        // Solve 3x3 system via Cramer's rule
        double[,] m =
        {
            { sxx, sxy, sx },
            { sxy, syy, sy },
            { sx, sy, n }
        };
        var det = Det3(m);
        if (Math.Abs(det) < 1e-12) return (0, 0, sz / n);

        double[,] ma = { { sxz, sxy, sx }, { syz, syy, sy }, { sz, sy, n } };
        double[,] mb = { { sxx, sxz, sx }, { sxy, syz, sy }, { sx, sz, n } };
        double[,] mc = { { sxx, sxy, sxz }, { sxy, syy, syz }, { sx, sy, sz } };
        return (Det3(ma) / det, Det3(mb) / det, Det3(mc) / det);
    }

    private static double Det3(double[,] m) =>
        m[0, 0] * (m[1, 1] * m[2, 2] - m[1, 2] * m[2, 1]) -
        m[0, 1] * (m[1, 0] * m[2, 2] - m[1, 2] * m[2, 0]) +
        m[0, 2] * (m[1, 0] * m[2, 1] - m[1, 1] * m[2, 0]);
}
