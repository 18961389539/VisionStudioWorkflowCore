namespace VisionStudio.Algorithms.ThreeD;

public sealed record OcclusionRegion3D(
    int RegionId,
    Vec3d Center,
    Vec3d BoundsMin,
    Vec3d BoundsMax,
    int MissingPointCount,
    double EstimatedArea,
    string Severity);

public sealed record PointCloudDensityReport(
    int PointCount,
    double MeanNearestNeighborSpacing,
    double MedianNearestNeighborSpacing,
    double P95NearestNeighborSpacing,
    double MeanLocalDensity,
    double MinLocalDensity,
    double LowDensityRatio,
    bool IsDensityAdequate,
    double OcclusionCoverageRatio,
    IReadOnlyList<OcclusionRegion3D> OcclusionRegions);

public static class PointCloudQualityAnalyzer
{
    public static PointCloudDensityReport Analyze(
        PointCloud3D measured,
        PointCloud3D? reference = null,
        double occlusionRadius = 2.0,
        double minDensityRatio = 0.5,
        int kNeighbors = 6)
    {
        if (measured is null || measured.IsEmpty)
        {
            return new PointCloudDensityReport(
                PointCount: 0,
                MeanNearestNeighborSpacing: 0,
                MedianNearestNeighborSpacing: 0,
                P95NearestNeighborSpacing: 0,
                MeanLocalDensity: 0,
                MinLocalDensity: 0,
                LowDensityRatio: 1.0,
                IsDensityAdequate: false,
                OcclusionCoverageRatio: 1.0,
                OcclusionRegions: []);
        }

        var tree = new KdTree3D(measured);
        var pts = measured.Points;
        var k = Math.Clamp(kNeighbors + 1, 2, Math.Min(16, pts.Count));
        var spacings = new double[pts.Count];
        var localDensities = new double[pts.Count];

        for (var i = 0; i < pts.Count; i++)
        {
            var knn = tree.KNearestNeighbors(pts[i], k);
            double nnDist = 0;
            double maxKDist = 0;
            var validNeighbors = 0;
            for (var j = 0; j < knn.Count; j++)
            {
                if (knn[j].Index == i && knn[j].DistanceSquared < 1e-18) continue;
                var d = Math.Sqrt(knn[j].DistanceSquared);
                if (validNeighbors == 0) nnDist = d;
                if (d > maxKDist) maxKDist = d;
                validNeighbors++;
            }

            spacings[i] = nnDist;
            // Surface density estimate: k / (pi * r_k^2)
            localDensities[i] = maxKDist > 1e-9
                ? validNeighbors / (Math.PI * maxKDist * maxKDist)
                : 0;
        }

        var sortedSpacings = (double[])spacings.Clone();
        Array.Sort(sortedSpacings);
        var meanSpacing = spacings.Average();
        var medianSpacing = sortedSpacings[sortedSpacings.Length / 2];
        var p95Spacing = sortedSpacings[(int)Math.Min(sortedSpacings.Length - 1, Math.Floor(sortedSpacings.Length * 0.95))];

        var meanDensity = localDensities.Average();
        var minDensity = localDensities.Min();
        var sparseThreshold = Math.Max(1e-9, medianSpacing * 2.5);
        var lowDensityCount = spacings.Count(s => s > sparseThreshold);
        var lowDensityRatio = (double)lowDensityCount / pts.Count;

        var occlusionRegions = new List<OcclusionRegion3D>();
        double occlusionCoverageRatio = 0;

        if (reference is not null && !reference.IsEmpty)
        {
            var refPts = reference.Points;
            var occThreshSq = occlusionRadius * occlusionRadius;
            var missingPts = new List<Vec3d>();

            for (var i = 0; i < refPts.Count; i++)
            {
                var (_, d2) = tree.NearestNeighbor(refPts[i]);
                if (d2 > occThreshSq)
                    missingPts.Add(refPts[i]);
            }

            occlusionCoverageRatio = (double)missingPts.Count / refPts.Count;
            if (missingPts.Count > 0)
            {
                occlusionRegions = ClusterOcclusionPoints(missingPts, occlusionRadius * 2.5, medianSpacing > 0 ? medianSpacing : occlusionRadius * 0.5);
            }
        }
        else if (lowDensityCount > 0)
        {
            var sparsePts = new List<Vec3d>(lowDensityCount);
            for (var i = 0; i < pts.Count; i++)
            {
                if (spacings[i] > sparseThreshold)
                    sparsePts.Add(pts[i]);
            }
            occlusionCoverageRatio = lowDensityRatio;
            occlusionRegions = ClusterOcclusionPoints(sparsePts, sparseThreshold * 2.0, medianSpacing > 0 ? medianSpacing : occlusionRadius * 0.5);
        }

        var adequate = (1.0 - occlusionCoverageRatio) >= minDensityRatio && lowDensityRatio <= (1.0 - minDensityRatio);

        return new PointCloudDensityReport(
            PointCount: pts.Count,
            MeanNearestNeighborSpacing: meanSpacing,
            MedianNearestNeighborSpacing: medianSpacing,
            P95NearestNeighborSpacing: p95Spacing,
            MeanLocalDensity: meanDensity,
            MinLocalDensity: minDensity,
            LowDensityRatio: lowDensityRatio,
            IsDensityAdequate: adequate,
            OcclusionCoverageRatio: occlusionCoverageRatio,
            OcclusionRegions: occlusionRegions);
    }

    private static List<OcclusionRegion3D> ClusterOcclusionPoints(
        List<Vec3d> points,
        double clusterRadius,
        double nominalSpacing)
    {
        var regions = new List<OcclusionRegion3D>();
        if (points.Count == 0) return regions;

        var tree = new KdTree3D(points);
        var visited = new bool[points.Count];
        var queue = new Queue<int>();
        var regionId = 1;

        for (var i = 0; i < points.Count; i++)
        {
            if (visited[i]) continue;
            visited[i] = true;
            queue.Enqueue(i);

            var cluster = new List<Vec3d>();
            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                cluster.Add(points[cur]);
                var neighbors = tree.RadiusSearch(points[cur], clusterRadius);
                for (var n = 0; n < neighbors.Count; n++)
                {
                    var idx = neighbors[n].Index;
                    if (!visited[idx])
                    {
                        visited[idx] = true;
                        queue.Enqueue(idx);
                    }
                }
            }

            if (cluster.Count < 2 && points.Count > 4) continue;

            var bounds = BoundingBox3D.FromPoints(cluster);
            var sum = Vec3d.Zero;
            for (var k = 0; k < cluster.Count; k++) sum += cluster[k];
            var center = sum / cluster.Count;
            var area = cluster.Count * nominalSpacing * nominalSpacing;
            var severity = cluster.Count >= 20 ? "high" : cluster.Count >= 6 ? "medium" : "low";

            regions.Add(new OcclusionRegion3D(
                RegionId: regionId++,
                Center: center,
                BoundsMin: bounds.Min,
                BoundsMax: bounds.Max,
                MissingPointCount: cluster.Count,
                EstimatedArea: area,
                Severity: severity));
        }

        return regions.OrderByDescending(r => r.MissingPointCount).ToList();
    }
}
