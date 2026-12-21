using System.Runtime.InteropServices;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Algorithms;

internal sealed record MarkerSplitOptions(
    string Mode,
    int ForegroundThreshold,
    bool InvertForeground,
    string SeedValidation,
    int SeedBoundaryMargin,
    double MinBoundaryContrast);

internal sealed record MarkerSplitWarning(
    string Type,
    int? SeedIndex = null,
    int? Label = null,
    string? Reason = null,
    double? DistancePx = null,
    int? Margin = null,
    int? TargetIndex = null,
    int[]? SeedIndices = null,
    long? Area = null,
    int? PixelsOutsideForeground = null);

internal sealed record MarkerSplitRegionInfo(
    int SeedIndex,
    int Label,
    long Area,
    double CentroidX,
    double CentroidY,
    int BboxX,
    int BboxY,
    int Width,
    int Height,
    int SeedPixels,
    double Quality,
    bool TouchesBorder,
    int? TargetIndex,
    bool NearBoundary,
    double? BoundaryDistancePx);

internal sealed class MarkerSplitContext : IDisposable
{
    public Mat Gray { get; }
    public Mat MarkersMask { get; }
    public ComponentLabelMap SeedMap { get; }
    public Mat Elevation { get; }
    public Mat? Foreground { get; }
    public Mat? TargetLabels { get; }
    public string ForegroundSource { get; }
    public int SeedCount => SeedMap.Count;
    public int ForegroundPixels { get; }
    public int TargetCount { get; }
    public long[] TargetAreas { get; }
    public int[] SeedTarget { get; }
    public int[] SeedPixels { get; }
    public int SeedPixelsOutsideForeground { get; }
    public int SeedsOutsideForeground { get; }
    public int TargetsWithMultipleSeeds { get; }
    public int TargetsWithoutSeed { get; }
    public bool[] SeedNearBoundary { get; }
    public double?[] SeedBoundaryDistance { get; }
    public List<MarkerSplitWarning> Warnings { get; }

    public Mat SeedLabels => SeedMap.Labels
        ?? throw new InvalidOperationException("region.markerSplit seed label map is missing.");

    public MarkerSplitContext(
        Mat gray, Mat markersMask, ComponentLabelMap seedMap, Mat elevation,
        Mat? foreground, Mat? targetLabels, string foregroundSource, int foregroundPixels,
        int targetCount, long[] targetAreas, int[] seedTarget, int[] seedPixels,
        int seedPixelsOutsideForeground, int seedsOutsideForeground,
        int targetsWithMultipleSeeds, int targetsWithoutSeed,
        bool[] seedNearBoundary, double?[] seedBoundaryDistance, List<MarkerSplitWarning> warnings)
    {
        Gray = gray; MarkersMask = markersMask; SeedMap = seedMap; Elevation = elevation;
        Foreground = foreground; TargetLabels = targetLabels; ForegroundSource = foregroundSource;
        ForegroundPixels = foregroundPixels; TargetCount = targetCount; TargetAreas = targetAreas;
        SeedTarget = seedTarget; SeedPixels = seedPixels;
        SeedPixelsOutsideForeground = seedPixelsOutsideForeground;
        SeedsOutsideForeground = seedsOutsideForeground;
        TargetsWithMultipleSeeds = targetsWithMultipleSeeds;
        TargetsWithoutSeed = targetsWithoutSeed;
        SeedNearBoundary = seedNearBoundary;
        SeedBoundaryDistance = seedBoundaryDistance;
        Warnings = warnings;
    }

    public void Dispose()
    {
        SeedMap.Dispose();
        Elevation.Dispose();
        Foreground?.Dispose();
        TargetLabels?.Dispose();
    }
}

internal sealed class MarkerSplitResult : IDisposable
{
    public Mat Labels { get; }
    public Mat BoundaryMask { get; }
    public VisionRegion Region { get; }
    public int SeedCount { get; }
    public int SplitCount { get; }
    public bool UnderSegmentationRisk { get; }
    public bool OverSegmentationRisk { get; }
    public double Quality { get; }
    public string Backend { get; }
    public string Mode { get; }
    public string ForegroundSource { get; }
    public int ForegroundPixels { get; }
    public int TargetCount { get; }
    public int TargetsWithMultipleSeeds { get; }
    public int TargetsWithoutSeed { get; }
    public int BasinsSpanningMultipleTargets { get; }
    public int SeedsOutsideForeground { get; }
    public int SeedPixelsOutsideForeground { get; }
    public int WeakBoundaryBasins { get; }
    public double MeanBoundaryStrength { get; }
    public int BoundaryPixels { get; }
    public int UnassignedPixels { get; }
    public IReadOnlyList<MarkerSplitRegionInfo> Regions { get; }
    public IReadOnlyList<MarkerSplitWarning> Warnings { get; }

    public MarkerSplitResult(
        Mat labels, Mat boundaryMask, VisionRegion region, int seedCount, int splitCount,
        bool underSegmentationRisk, bool overSegmentationRisk, double quality, string backend,
        string mode, string foregroundSource, int foregroundPixels, int targetCount,
        int targetsWithMultipleSeeds, int targetsWithoutSeed, int basinsSpanningMultipleTargets,
        int seedsOutsideForeground, int seedPixelsOutsideForeground, int weakBoundaryBasins,
        double meanBoundaryStrength, int boundaryPixels, int unassignedPixels,
        IReadOnlyList<MarkerSplitRegionInfo> regions, IReadOnlyList<MarkerSplitWarning> warnings)
    {
        Labels = labels; BoundaryMask = boundaryMask; Region = region; SeedCount = seedCount;
        SplitCount = splitCount; UnderSegmentationRisk = underSegmentationRisk;
        OverSegmentationRisk = overSegmentationRisk; Quality = quality; Backend = backend;
        Mode = mode; ForegroundSource = foregroundSource; ForegroundPixels = foregroundPixels;
        TargetCount = targetCount; TargetsWithMultipleSeeds = targetsWithMultipleSeeds;
        TargetsWithoutSeed = targetsWithoutSeed;
        BasinsSpanningMultipleTargets = basinsSpanningMultipleTargets;
        SeedsOutsideForeground = seedsOutsideForeground;
        SeedPixelsOutsideForeground = seedPixelsOutsideForeground;
        WeakBoundaryBasins = weakBoundaryBasins;
        MeanBoundaryStrength = meanBoundaryStrength;
        BoundaryPixels = boundaryPixels; UnassignedPixels = unassignedPixels;
        Regions = regions; Warnings = warnings;
    }

    public void Dispose()
    {
        Labels.Dispose();
        BoundaryMask.Dispose();
    }
}

/// <summary>
/// region.markerSplit 的标记分水岭内核：种子校验、前景/目标种子检查、距离变换/梯度模式、
/// 每种子区域/边界/质量/面积中心统计以及过分割/欠分割诊断。所有像素操作放在算法层，
/// 节点执行器只负责参数解析、原生/OpenCV 后端选择和输出装配。
/// </summary>
internal static class MarkerSplitOps
{
    private static InvalidOperationException LostSeed() =>
        new("Watershed lost a seed. Move markers inside the image.");

    public static MarkerSplitContext Prepare(
        Mat gray, Mat markersMask, Mat? foregroundInput, MarkerSplitOptions options, CancellationToken token)
    {
        if (gray.Empty() || gray.Type() != MatType.CV_8UC1)
            throw new InvalidOperationException("region.markerSplit image must be a non-empty 8-bit single-channel image.");
        if (markersMask.Empty() || markersMask.Type() != MatType.CV_8UC1 || markersMask.Size() != gray.Size())
            throw new ArgumentException("Provide a matching single-channel byte mask.");
        if (foregroundInput is not null &&
            (foregroundInput.Empty() || foregroundInput.Type() != MatType.CV_8UC1 || foregroundInput.Size() != gray.Size()))
            throw new ArgumentException("Provide a matching single-channel byte foreground mask.");

        token.ThrowIfCancellationRequested();
        var seedMap = ComponentLabelOps.FromBinaryMask(markersMask, PixelConnectivity.Connectivity8, token);
        if (seedMap.Count is < 2 or > 255)
        {
            seedMap.Dispose();
            throw new ArgumentException("Supply 2 to 255 disconnected seed regions.");
        }

        Mat? foreground = null;
        Mat? targetLabels = null;
        Mat? elevation = null;
        Mat? foregroundDistance = null;
        try
        {
            var w = gray.Width;
            var h = gray.Height;
            var n = seedMap.Count;
            var source = "none";
            var foregroundPixels = 0;

            if (foregroundInput is not null)
            {
                source = "input";
                foreground = new Mat();
                Cv2.Threshold(foregroundInput, foreground, 0, 255, ThresholdTypes.Binary);
                if (options.InvertForeground) Cv2.BitwiseNot(foreground, foreground);
                foregroundPixels = Cv2.CountNonZero(foreground);
            }
            else if (options.ForegroundThreshold > 0)
            {
                source = "threshold";
                foreground = new Mat(gray.Size(), MatType.CV_8UC1);
                if (options.InvertForeground)
                    Cv2.Threshold(gray, foreground, options.ForegroundThreshold, 255, ThresholdTypes.BinaryInv);
                else
                    Cv2.Threshold(gray, foreground, options.ForegroundThreshold - 1, 255, ThresholdTypes.Binary);
                foregroundPixels = Cv2.CountNonZero(foreground);
            }
            else if (options.Mode == "distanceTransform")
            {
                source = "otsu";
                foreground = new Mat();
                Cv2.Threshold(gray, foreground, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
                if (options.InvertForeground) Cv2.BitwiseNot(foreground, foreground);
                foregroundPixels = Cv2.CountNonZero(foreground);
            }

            if (options.Mode == "distanceTransform" && (foreground is null || foregroundPixels == 0))
                throw new InvalidOperationException(
                    "region.markerSplit distanceTransform requires a non-empty foreground mask; connect foreground or set foregroundThreshold.");

            var targetCount = 0;
            var targetAreas = Array.Empty<long>();
            if (foreground is not null && foregroundPixels > 0)
            {
                targetLabels = new Mat();
                using var stats = new Mat();
                using var centroids = new Mat();
                targetCount = Cv2.ConnectedComponentsWithStats(foreground, targetLabels, stats, centroids,
                    PixelConnectivity.Connectivity8, MatType.CV_32S) - 1;
                targetAreas = new long[targetCount + 1];
                for (var t = 1; t <= targetCount; t++)
                    targetAreas[t] = stats.At<int>(t, (int)ConnectedComponentsTypes.Area);
            }

            var seedPixels = new int[n + 1];
            var outsidePixels = new int[n + 1];
            var seedTarget = new int[n + 1];
            var seedRow = new int[w];
            var fgRow = new byte[w];
            var targetRow = new int[w];
            var seedLabels = seedMap.Labels!;

            for (var y = 0; y < h; y++)
            {
                if ((y & 31) == 0) token.ThrowIfCancellationRequested();
                Marshal.Copy(seedLabels.Ptr(y), seedRow, 0, w);
                var hasFg = foreground is not null;
                if (hasFg) Marshal.Copy(foreground!.Ptr(y), fgRow, 0, w);
                var hasTargets = targetLabels is not null;
                if (hasTargets) Marshal.Copy(targetLabels!.Ptr(y), targetRow, 0, w);
                for (var x = 0; x < w; x++)
                {
                    var s = seedRow[x];
                    if (s <= 0) continue;
                    seedPixels[s]++;
                    if (!hasFg) continue;
                    if (fgRow[x] == 0)
                    {
                        outsidePixels[s]++;
                    }
                    else if (hasTargets)
                    {
                        var t = targetRow[x];
                        if (t > 0 && seedTarget[s] == 0) seedTarget[s] = t;
                    }
                }
            }

            var seedsOutside = 0;
            var totalOutside = 0;
            var firstOutside = 0;
            for (var s = 1; s <= n; s++)
            {
                if (outsidePixels[s] <= 0) continue;
                if (firstOutside == 0) firstOutside = s;
                seedsOutside++;
                totalOutside += outsidePixels[s];
            }
            if (options.SeedValidation == "reject" && seedsOutside > 0)
                throw new InvalidOperationException(
                    $"region.markerSplit seedOutsideForeground: {seedsOutside} seed(s) have {totalOutside} pixel(s) outside foreground " +
                    $"(first seed index {firstOutside - 1}, label {firstOutside}). Move markers inside the foreground or set seedValidation=warn.");

            var warnings = new List<MarkerSplitWarning>();
            if (seedsOutside > 0)
            {
                for (var s = 1; s <= n; s++)
                {
                    if (outsidePixels[s] > 0)
                        warnings.Add(new MarkerSplitWarning("seedOutsideForeground",
                            SeedIndex: s - 1, Label: s, Reason: "outside-foreground",
                            PixelsOutsideForeground: outsidePixels[s]));
                }
            }

            var seedsPerTarget = new int[targetCount + 1];
            var targetSeedLists = new List<int>[targetCount + 1];
            for (var t = 1; t <= targetCount; t++) targetSeedLists[t] = [];
            for (var s = 1; s <= n; s++)
            {
                var t = seedTarget[s];
                if (t <= 0 || t > targetCount) continue;
                seedsPerTarget[t]++;
                targetSeedLists[t].Add(s - 1);
            }
            var multiSeedTargets = 0;
            var unseededTargets = 0;
            for (var t = 1; t <= targetCount; t++)
            {
                if (seedsPerTarget[t] > 1)
                {
                    multiSeedTargets++;
                    warnings.Add(new MarkerSplitWarning("targetMultipleSeeds",
                        TargetIndex: t - 1, SeedIndices: targetSeedLists[t].ToArray()));
                }
                else if (seedsPerTarget[t] == 0)
                {
                    unseededTargets++;
                    warnings.Add(new MarkerSplitWarning("targetWithoutSeed",
                        TargetIndex: t - 1, Area: targetAreas[t]));
                }
            }

            var nearBoundary = new bool[n + 1];
            var boundaryDistance = new double?[n + 1];
            var margin = options.SeedBoundaryMargin;
            if (margin > 0)
            {
                if (foreground is not null && foregroundPixels > 0)
                {
                    foregroundDistance = new Mat();
                    Cv2.DistanceTransform(foreground, foregroundDistance, DistanceTypes.L2, DistanceTransformMasks.Precise);
                }
                var minBorder = new double[n + 1];
                var minForeground = new double[n + 1];
                Array.Fill(minBorder, double.MaxValue);
                Array.Fill(minForeground, double.MaxValue);
                var distRow = new float[w];
                for (var y = 0; y < h; y++)
                {
                    if ((y & 31) == 0) token.ThrowIfCancellationRequested();
                    Marshal.Copy(seedLabels.Ptr(y), seedRow, 0, w);
                    var hasFg = foreground is not null;
                    if (hasFg) Marshal.Copy(foreground!.Ptr(y), fgRow, 0, w);
                    var hasDist = foregroundDistance is not null;
                    if (hasDist) Marshal.Copy(foregroundDistance!.Ptr(y), distRow, 0, w);
                    for (var x = 0; x < w; x++)
                    {
                        var s = seedRow[x];
                        if (s <= 0) continue;
                        var border = Math.Min(Math.Min(x + 1, y + 1), Math.Min(w - x, h - y));
                        if (border < minBorder[s]) minBorder[s] = border;
                        if (hasDist && hasFg && fgRow[x] != 0 && distRow[x] < minForeground[s])
                            minForeground[s] = distRow[x];
                    }
                }
                for (var s = 1; s <= n; s++)
                {
                    if (minBorder[s] <= margin)
                    {
                        nearBoundary[s] = true;
                        boundaryDistance[s] = minBorder[s];
                        warnings.Add(new MarkerSplitWarning("seedNearBoundary",
                            SeedIndex: s - 1, Label: s, Reason: "image-border",
                            DistancePx: minBorder[s], Margin: margin));
                    }
                    if (foreground is not null && outsidePixels[s] == 0 && minForeground[s] <= margin)
                    {
                        nearBoundary[s] = true;
                        var d = Math.Round(minForeground[s], 2);
                        if (boundaryDistance[s] is null || d < boundaryDistance[s]) boundaryDistance[s] = d;
                        warnings.Add(new MarkerSplitWarning("seedNearBoundary",
                            SeedIndex: s - 1, Label: s, Reason: "foreground-boundary",
                            DistancePx: d, Margin: margin));
                    }
                }
            }
            foregroundDistance?.Dispose();
            foregroundDistance = null;

            if (options.Mode == "distanceTransform")
            {
                elevation = new Mat(h, w, MatType.CV_8UC1);
                using var dist = new Mat();
                Cv2.DistanceTransform(foreground!, dist, DistanceTypes.L2, DistanceTransformMasks.Precise);
                double minDist = 0, maxDist = 0;
                Cv2.MinMaxLoc(dist, out minDist, out maxDist);
                var fRow = new float[w];
                var outRow = new byte[w];
                for (var y = 0; y < h; y++)
                {
                    if ((y & 31) == 0) token.ThrowIfCancellationRequested();
                    Marshal.Copy(dist.Ptr(y), fRow, 0, w);
                    for (var x = 0; x < w; x++)
                    {
                        var norm = maxDist > 0 ? Math.Min(1.0, fRow[x] / maxDist) : 0.0;
                        outRow[x] = maxDist > 0
                            ? (byte)Math.Round(255.0 * (1.0 - Math.Sqrt(norm)))
                            : (byte)255;
                    }
                    Marshal.Copy(outRow, 0, elevation.Ptr(y), w);
                }
            }
            else
            {
                elevation = gray.Clone();
            }

            return new MarkerSplitContext(gray, markersMask, seedMap, elevation, foreground, targetLabels,
                source, foregroundPixels, targetCount, targetAreas, seedTarget, seedPixels, totalOutside,
                seedsOutside, multiSeedTargets, unseededTargets, nearBoundary, boundaryDistance, warnings);
        }
        catch
        {
            foregroundDistance?.Dispose();
            foreground?.Dispose();
            targetLabels?.Dispose();
            elevation?.Dispose();
            seedMap.Dispose();
            throw;
        }
    }

    public static Mat RasterizeRegion(VisionRegion region, CancellationToken token)
    {
        if (region.Components.Count > 255)
            throw new InvalidOperationException("region.markerSplit cannot rasterize more than 255 basins into a byte label map.");
        var labels = new Mat(region.Height, region.Width, MatType.CV_8UC1, Scalar.All(0));
        try
        {
            var byRow = new List<(int Start, int End, byte Label)>?[region.Height];
            for (var componentIndex = 0; componentIndex < region.Components.Count; componentIndex++)
            {
                var label = (byte)(componentIndex + 1);
                var runs = region.Components[componentIndex].Runs;
                for (var i = 0; i < runs.Count; i++)
                {
                    if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                    var run = runs[i];
                    byRow[run.Row] ??= [];
                    byRow[run.Row]!.Add((run.StartColumn, run.EndColumn, label));
                }
            }
            var row = new byte[region.Width];
            for (var y = 0; y < region.Height; y++)
            {
                if ((y & 31) == 0) token.ThrowIfCancellationRequested();
                var segments = byRow[y];
                if (segments is null) continue;
                Array.Clear(row, 0, row.Length);
                foreach (var (start, end, label) in segments)
                    for (var x = start; x <= end; x++) row[x] = label;
                Marshal.Copy(row, 0, labels.Ptr(y), region.Width);
            }
            return labels;
        }
        catch
        {
            labels.Dispose();
            throw;
        }
    }

    public static Mat WatershedOpenCv(MarkerSplitContext ctx, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var raw = new Mat(ctx.Gray.Height, ctx.Gray.Width, MatType.CV_8UC1, Scalar.All(0));
        try
        {
            using var labels = ctx.SeedLabels.Clone();
            using var color = new Mat();
            Cv2.CvtColor(ctx.Elevation, color, ColorConversionCodes.GRAY2BGR);
            Cv2.Watershed(color, labels);
            labels.ConvertTo(raw, MatType.CV_8UC1);
            return raw;
        }
        catch
        {
            raw.Dispose();
            throw;
        }
    }

    public static MarkerSplitResult Analyze(
        MarkerSplitContext ctx, Mat rawLabels, string backend, MarkerSplitOptions options, CancellationToken token)
    {
        if (rawLabels.Empty() || rawLabels.Type() != MatType.CV_8UC1 || rawLabels.Size() != ctx.Gray.Size())
            throw new InvalidOperationException("region.markerSplit watershed output must be a matching single-channel byte label map.");

        var w = ctx.Gray.Width;
        var h = ctx.Gray.Height;
        var n = ctx.SeedCount;
        var rawRow = new byte[w];
        var seedRow = new int[w];
        var freq = new int[n + 1][];
        for (var s = 0; s <= n; s++) freq[s] = new int[256];
        var seenRaw = new bool[256];
        var seedLabels = ctx.SeedLabels;

        for (var y = 0; y < h; y++)
        {
            if ((y & 31) == 0) token.ThrowIfCancellationRequested();
            Marshal.Copy(seedLabels.Ptr(y), seedRow, 0, w);
            Marshal.Copy(rawLabels.Ptr(y), rawRow, 0, w);
            for (var x = 0; x < w; x++)
            {
                var s = seedRow[x];
                if (s <= 0) continue;
                var r = rawRow[x];
                if (r <= 0) continue;
                freq[s][r]++;
                seenRaw[r] = true;
            }
        }

        var rawToSeed = new int[256];
        for (var s = 1; s <= n; s++)
        {
            var best = 0;
            var bestCount = 0;
            for (var r = 1; r < 256; r++)
            {
                if (freq[s][r] <= bestCount) continue;
                bestCount = freq[s][r];
                best = r;
            }
            if (best == 0 || rawToSeed[best] != 0) throw LostSeed();
            rawToSeed[best] = s;
        }
        var distinctRaw = 0;
        for (var r = 1; r < 256; r++) if (seenRaw[r]) distinctRaw++;
        if (distinctRaw != n) throw LostSeed();

        Mat? normalized = null;
        Mat? boundary = null;
        try
        {
            normalized = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
            var normRow = new byte[w];
            for (var y = 0; y < h; y++)
            {
                if ((y & 31) == 0) token.ThrowIfCancellationRequested();
                Marshal.Copy(rawLabels.Ptr(y), rawRow, 0, w);
                for (var x = 0; x < w; x++)
                {
                    var r = rawRow[x];
                    normRow[x] = r > 0 ? (byte)rawToSeed[r] : (byte)0;
                }
                Marshal.Copy(normRow, 0, normalized.Ptr(y), w);
            }

            var area = new long[n + 1];
            var sumX = new double[n + 1];
            var sumY = new double[n + 1];
            var minX = new int[n + 1];
            var minY = new int[n + 1];
            var maxX = new int[n + 1];
            var maxY = new int[n + 1];
            Array.Fill(minX, int.MaxValue);
            Array.Fill(minY, int.MaxValue);
            Array.Fill(maxX, -1);
            Array.Fill(maxY, -1);
            var touchesBorder = new bool[n + 1];
            var basinTarget = new int[n + 1];
            Array.Fill(basinTarget, -1);
            var basinMultiTarget = new bool[n + 1];
            var actualSeedPixels = new int[n + 1];
            var unassignedPixels = 0;
            var fgRow = new byte[w];
            var targetRow = new int[w];
            var hasFg = ctx.Foreground is not null;
            var hasTargets = ctx.TargetLabels is not null;

            for (var y = 0; y < h; y++)
            {
                if ((y & 31) == 0) token.ThrowIfCancellationRequested();
                Marshal.Copy(normalized.Ptr(y), normRow, 0, w);
                if (hasFg) Marshal.Copy(ctx.Foreground!.Ptr(y), fgRow, 0, w);
                if (hasTargets) Marshal.Copy(ctx.TargetLabels!.Ptr(y), targetRow, 0, w);
                for (var x = 0; x < w; x++)
                {
                    var l = normRow[x];
                    if (l == 0)
                    {
                        unassignedPixels++;
                        continue;
                    }
                    area[l]++;
                    sumX[l] += x;
                    sumY[l] += y;
                    if (x < minX[l]) minX[l] = x;
                    if (x > maxX[l]) maxX[l] = x;
                    if (y < minY[l]) minY[l] = y;
                    if (y > maxY[l]) maxY[l] = y;
                    if (x == 0 || y == 0 || x == w - 1 || y == h - 1) touchesBorder[l] = true;
                    if (hasFg && hasTargets && fgRow[x] != 0)
                    {
                        var t = targetRow[x];
                        if (t > 0)
                        {
                            if (basinTarget[l] == -1) basinTarget[l] = t;
                            else if (basinTarget[l] != t) basinMultiTarget[l] = true;
                        }
                    }
                }
            }

            for (var y = 0; y < h; y++)
            {
                if ((y & 31) == 0) token.ThrowIfCancellationRequested();
                Marshal.Copy(seedLabels.Ptr(y), seedRow, 0, w);
                Marshal.Copy(normalized.Ptr(y), normRow, 0, w);
                for (var x = 0; x < w; x++)
                {
                    var s = seedRow[x];
                    if (s > 0 && normRow[x] == s) actualSeedPixels[s]++;
                }
            }

            var splitCount = 0;
            for (var l = 1; l <= n; l++) if (area[l] > 0) splitCount++;
            if (splitCount != n) throw LostSeed();

            var basinsSpanningMultipleTargets = 0;
            for (var l = 1; l <= n; l++) if (basinMultiTarget[l]) basinsSpanningMultipleTargets++;

            boundary = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
            var strengthSum = new double[n + 1];
            var boundaryCount = new long[n + 1];
            double totalStrength = 0;
            long totalBoundary = 0;
            long boundaryPixels = 0;
            var up = new byte[w];
            var down = new byte[w];
            var eCur = new byte[w];
            var eUp = new byte[w];
            var eDown = new byte[w];
            var outRow = new byte[w];

            for (var y = 0; y < h; y++)
            {
                if ((y & 31) == 0) token.ThrowIfCancellationRequested();
                Marshal.Copy(normalized.Ptr(y), normRow, 0, w);
                Marshal.Copy(ctx.Elevation.Ptr(y), eCur, 0, w);
                if (y > 0)
                {
                    Marshal.Copy(normalized.Ptr(y - 1), up, 0, w);
                    Marshal.Copy(ctx.Elevation.Ptr(y - 1), eUp, 0, w);
                }
                if (y + 1 < h)
                {
                    Marshal.Copy(normalized.Ptr(y + 1), down, 0, w);
                    Marshal.Copy(ctx.Elevation.Ptr(y + 1), eDown, 0, w);
                }
                for (var x = 0; x < w; x++)
                {
                    var l = normRow[x];
                    var isBoundary = false;
                    var maxDiff = 0;
                    var e = eCur[x];
                    if (x > 0)
                    {
                        if (normRow[x - 1] != l) isBoundary = true;
                        var d = Math.Abs(e - eCur[x - 1]);
                        if (d > maxDiff) maxDiff = d;
                    }
                    if (x + 1 < w)
                    {
                        if (normRow[x + 1] != l) isBoundary = true;
                        var d = Math.Abs(e - eCur[x + 1]);
                        if (d > maxDiff) maxDiff = d;
                    }
                    if (y > 0)
                    {
                        if (up[x] != l) isBoundary = true;
                        var d = Math.Abs(e - eUp[x]);
                        if (d > maxDiff) maxDiff = d;
                    }
                    if (y + 1 < h)
                    {
                        if (down[x] != l) isBoundary = true;
                        var d = Math.Abs(e - eDown[x]);
                        if (d > maxDiff) maxDiff = d;
                    }
                    if (!isBoundary)
                    {
                        outRow[x] = 0;
                        continue;
                    }
                    outRow[x] = 255;
                    boundaryPixels++;
                    if (l <= 0) continue;
                    var strength = Math.Min(1.0, maxDiff / 255.0);
                    strengthSum[l] += strength;
                    boundaryCount[l]++;
                    totalStrength += strength;
                    totalBoundary++;
                }
                Marshal.Copy(outRow, 0, boundary.Ptr(y), w);
            }

            var weakBoundaryBasins = 0;
            for (var l = 1; l <= n; l++)
            {
                if (boundaryCount[l] == 0) continue;
                var meanGrayContrast = strengthSum[l] / boundaryCount[l] * 255.0;
                if (meanGrayContrast < options.MinBoundaryContrast) weakBoundaryBasins++;
            }
            var meanBoundaryStrength = totalBoundary > 0 ? totalStrength / totalBoundary * 255.0 : 0;
            var quality = totalBoundary > 0 ? Math.Clamp(totalStrength / totalBoundary, 0.0, 1.0) : 0.0;

            var regions = new List<MarkerSplitRegionInfo>(n);
            for (var l = 1; l <= n; l++)
            {
                var regionQuality = boundaryCount[l] > 0
                    ? Math.Clamp(strengthSum[l] / boundaryCount[l], 0.0, 1.0)
                    : 0.0;
                regions.Add(new MarkerSplitRegionInfo(
                    SeedIndex: l - 1,
                    Label: l,
                    Area: area[l],
                    CentroidX: Math.Round(sumX[l] / area[l], 4),
                    CentroidY: Math.Round(sumY[l] / area[l], 4),
                    BboxX: minX[l],
                    BboxY: minY[l],
                    Width: maxX[l] - minX[l] + 1,
                    Height: maxY[l] - minY[l] + 1,
                    SeedPixels: actualSeedPixels[l],
                    Quality: Math.Round(regionQuality, 4),
                    TouchesBorder: touchesBorder[l],
                    TargetIndex: basinTarget[l] > 0 ? basinTarget[l] - 1 : null,
                    NearBoundary: ctx.SeedNearBoundary[l],
                    BoundaryDistancePx: ctx.SeedBoundaryDistance[l]));
            }

            using var labelMap = ComponentLabelOps.FromLabelImage(normalized, token);
            if (labelMap.Count != n) throw LostSeed();
            var ids = Enumerable.Range(1, n).ToArray();
            var components = ComponentLabelOps.ExtractComponents(labelMap.Labels, ids, w, h, token);
            var region = new VisionRegion(w, h, components);

            var hasForeground = ctx.Foreground is not null;
            var overSegmentationRisk = hasForeground
                ? ctx.TargetsWithMultipleSeeds > 0
                : weakBoundaryBasins > 0;
            var underSegmentationRisk = hasForeground &&
                (ctx.TargetsWithoutSeed > 0 || basinsSpanningMultipleTargets > 0 || ctx.ForegroundPixels == 0);

            var result = new MarkerSplitResult(
                labels: normalized,
                boundaryMask: boundary,
                region: region,
                seedCount: n,
                splitCount: splitCount,
                underSegmentationRisk: underSegmentationRisk,
                overSegmentationRisk: overSegmentationRisk,
                quality: Math.Round(quality, 4),
                backend: backend,
                mode: options.Mode,
                foregroundSource: ctx.ForegroundSource,
                foregroundPixels: ctx.ForegroundPixels,
                targetCount: ctx.TargetCount,
                targetsWithMultipleSeeds: ctx.TargetsWithMultipleSeeds,
                targetsWithoutSeed: ctx.TargetsWithoutSeed,
                basinsSpanningMultipleTargets: basinsSpanningMultipleTargets,
                seedsOutsideForeground: ctx.SeedsOutsideForeground,
                seedPixelsOutsideForeground: ctx.SeedPixelsOutsideForeground,
                weakBoundaryBasins: weakBoundaryBasins,
                meanBoundaryStrength: Math.Round(meanBoundaryStrength, 4),
                boundaryPixels: checked((int)boundaryPixels),
                unassignedPixels: unassignedPixels,
                regions: regions,
                warnings: ctx.Warnings);
            normalized = null;
            boundary = null;
            return result;
        }
        catch
        {
            normalized?.Dispose();
            boundary?.Dispose();
            throw;
        }
    }
}
