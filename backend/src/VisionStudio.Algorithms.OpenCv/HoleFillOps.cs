using System.Runtime.InteropServices;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Algorithms;

internal sealed record HoleFillOptions(
    string NodeType, string ProcessMode, string FillMode, int HoleLevel, long MaxHoleArea, bool PreserveLargeHoles);

internal sealed record HoleRecord(
    int ObjectIndex, int HoleIndex, string Kind, int Label, long Area, double X, double Y,
    bool Open, int Level, bool Filled, bool PreservedLarge, string Reason);

internal sealed class HoleFillResult : IDisposable
{
    public VisionRegion Region { get; }
    public Mat ChangedMask { get; }
    public IReadOnlyList<HoleRecord> Holes { get; }
    public long AreaBefore { get; }
    public long AreaAfter { get; }
    public long FilledPixels { get; }
    public int InternalHoleCount { get; }
    public int FilledHoleCount { get; }
    public int PreservedLargeHoleCount { get; }
    public int UnfilledHoleCount => InternalHoleCount - FilledHoleCount;
    public int ExternalBackgroundCount { get; }
    public long ExternalBackgroundPixels { get; }

    public HoleFillResult(VisionRegion region, Mat changedMask, IReadOnlyList<HoleRecord> holes,
        long areaBefore, long areaAfter, long filledPixels, int internalHoleCount, int filledHoleCount,
        int preservedLargeHoleCount, int externalBackgroundCount, long externalBackgroundPixels)
    {
        Region = region; ChangedMask = changedMask; Holes = holes; AreaBefore = areaBefore; AreaAfter = areaAfter;
        FilledPixels = filledPixels; InternalHoleCount = internalHoleCount; FilledHoleCount = filledHoleCount;
        PreservedLargeHoleCount = preservedLargeHoleCount; ExternalBackgroundCount = externalBackgroundCount;
        ExternalBackgroundPixels = externalBackgroundPixels;
    }

    public void Dispose() => ChangedMask.Dispose();
}

/// <summary>
/// region.fillHoles 的孔洞分析/填充内核：
/// - union：合并像素集，内部孔洞按“外部背景→表面对象→1 级孔→内部岛→2 级孔…”BFS 分层；
/// - perObject：逐个输入对象在局部包围盒（1 像素填充边）内独立填孔，保留对象顺序与身份；
/// - 边界连通背景单独计为 external-background，不当作孔洞填充；
/// - 返回填充后的区域、变化像素掩膜（仅新增像素为 255）与完整孔洞记录。
/// </summary>
internal static class HoleFillOps
{
    public static HoleFillResult Fill(VisionRegion source, HoleFillOptions options, CancellationToken cancellationToken)
        => options.ProcessMode == "perObject"
            ? FillPerObject(source, options, cancellationToken)
            : FillUnion(source, options, cancellationToken);

    private static HoleFillResult FillUnion(VisionRegion source, HoleFillOptions options, CancellationToken cancellationToken)
    {
        var width = source.Width; var height = source.Height;
        using var mask = BuildUnionMask(source, cancellationToken);
        using var background = new Mat();
        Cv2.BitwiseNot(mask, background);
        using var fgLabels = new Mat(); using var fgStats = new Mat(); using var fgCentroids = new Mat();
        var fgCount = Cv2.ConnectedComponentsWithStats(mask, fgLabels, fgStats, fgCentroids, PixelConnectivity.Connectivity8, MatType.CV_32S);
        using var bgLabels = new Mat(); using var bgStats = new Mat(); using var bgCentroids = new Mat();
        var bgCount = Cv2.ConnectedComponentsWithStats(background, bgLabels, bgStats, bgCentroids, PixelConnectivity.Connectivity8, MatType.CV_32S);

        var border = new bool[bgCount];
        void MarkBorder(int y, int x) { var label = bgLabels.At<int>(y, x); if (label > 0) border[label] = true; }
        for (var x = 0; x < width; x++) { MarkBorder(0, x); MarkBorder(height - 1, x); }
        for (var y = 0; y < height; y++) { MarkBorder(y, 0); MarkBorder(y, width - 1); }

        var sumX = new long[bgCount]; var sumY = new long[bgCount];
        var fgToBg = new Dictionary<int, HashSet<int>>();
        var bgToFg = new Dictionary<int, HashSet<int>>();
        var bgRow = new int[width];
        var fgUp = new int[width];
        var fgRow = new int[width];
        var fgDown = new int[width];
        try
        {
            Array.Clear(fgUp, 0, width);
            for (var y = 0; y < height; y++)
            {
                if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (y > 0) Array.Copy(fgRow, fgUp, width);
                Marshal.Copy(bgLabels.Ptr(y), bgRow, 0, width);
                Marshal.Copy(fgLabels.Ptr(y), fgRow, 0, width);
                if (y + 1 < height) Marshal.Copy(fgLabels.Ptr(y + 1), fgDown, 0, width);
                else Array.Clear(fgDown, 0, width);
                for (var x = 0; x < width; x++)
                {
                    var bg = bgRow[x];
                    if (bg <= 0) continue;
                    sumX[bg] += x; sumY[bg] += y;
                    if (x > 0) AddEdge(fgRow[x - 1], bg);
                    if (x + 1 < width) AddEdge(fgRow[x + 1], bg);
                    if (y > 0) AddEdge(fgUp[x], bg);
                    if (y + 1 < height) AddEdge(fgDown[x], bg);
                }
            }

            void AddEdge(int fg, int bg)
            {
                if (fg <= 0) return;
                if (!fgToBg.TryGetValue(fg, out var fgSet)) fgToBg[fg] = fgSet = [];
                fgSet.Add(bg);
                if (!bgToFg.TryGetValue(bg, out var bgSet)) bgToFg[bg] = bgSet = [];
                bgSet.Add(fg);
            }
        }
        finally
        {
            }

        // BFS layers: border background depth 0 -> surface foreground 1 -> level-1 hole 1 ->
        // foreground island 2 -> level-2 hole 2 ...
        var bgDepth = new int[bgCount]; Array.Fill(bgDepth, -1);
        var fgDepth = new int[fgCount]; Array.Fill(fgDepth, -1);
        var queue = new Queue<(bool IsBackground, int Label)>();
        for (var label = 1; label < bgCount; label++)
            if (border[label]) { bgDepth[label] = 0; queue.Enqueue((true, label)); }
        while (queue.Count > 0)
        {
            var (isBackground, label) = queue.Dequeue();
            if (isBackground)
            {
                if (!bgToFg.TryGetValue(label, out var fgSet)) continue;
                foreach (var fg in fgSet)
                    if (fgDepth[fg] < 0) { fgDepth[fg] = bgDepth[label] + 1; queue.Enqueue((false, fg)); }
            }
            else
            {
                if (!fgToBg.TryGetValue(label, out var bgSet)) continue;
                foreach (var bg in bgSet)
                    if (bgDepth[bg] < 0) { bgDepth[bg] = fgDepth[label]; queue.Enqueue((true, bg)); }
            }
        }

        var records = new List<HoleRecord>();
        var filledLabels = new HashSet<int>();
        long areaBefore = 0;
        foreach (var component in source.Components)
            foreach (var run in component.Runs) areaBefore += run.EndColumn - run.StartColumn + 1L;
        long filledPixels = 0; long externalPixels = 0;
        var internalCount = 0; var filledCount = 0; var preservedLarge = 0; var externalCount = 0;
        for (var label = 1; label < bgCount; label++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var area = bgStats.At<int>(label, (int)ConnectedComponentsTypes.Area);
            if (area <= 0) continue;
            var cx = sumX[label] / (double)area; var cy = sumY[label] / (double)area;
            if (border[label])
            {
                externalCount++; externalPixels += area;
                records.Add(new HoleRecord(-1, -1, "external-background", label, area, cx, cy, true, 0, false, false, "open-to-canvas"));
                continue;
            }
            var holeIndex = internalCount++;
            var level = bgDepth[label] > 0 ? bgDepth[label] : 1;
            var selectedByLevel = options.FillMode != "level" || level <= options.HoleLevel;
            if (!selectedByLevel)
            {
                records.Add(new HoleRecord(-1, holeIndex, "internal-hole", label, area, cx, cy, false, level, false, false, "level-out-of-range"));
                continue;
            }
            if (options.MaxHoleArea > 0 && area > options.MaxHoleArea)
            {
                if (options.PreserveLargeHoles)
                {
                    preservedLarge++;
                    records.Add(new HoleRecord(-1, holeIndex, "internal-hole", label, area, cx, cy, false, level, false, true, "above-max-hole-area"));
                    continue;
                }
                throw new InvalidOperationException(
                    $"{options.NodeType} stage=large-hole-area: internal hole area={area} exceeds maxHoleArea={options.MaxHoleArea}; set preserveLargeHoles=true to keep it open.");
            }
            filledLabels.Add(label); filledCount++; filledPixels += area;
            records.Add(new HoleRecord(-1, holeIndex, "internal-hole", label, area, cx, cy, false, level, true, false, "filled"));
        }

        var filledMask = mask.Clone();
        var changedMask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        try
        {
            if (filledLabels.Count > 0)
            {
                var row = new int[width];
                var fillRow = new byte[width];
                var changedRow = new byte[width];
                try
                {
                    for (var y = 0; y < height; y++)
                    {
                        if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                        Marshal.Copy(bgLabels.Ptr(y), row, 0, width);
                        Marshal.Copy(mask.Ptr(y), fillRow, 0, width);
                        Array.Clear(changedRow, 0, width);
                        var changed = false;
                        for (var x = 0; x < width; x++)
                        {
                            var label = row[x];
                            if (label <= 0 || !filledLabels.Contains(label)) continue;
                            fillRow[x] = 255; changedRow[x] = 255; changed = true;
                        }
                        if (!changed) continue;
                        Marshal.Copy(fillRow, 0, filledMask.Ptr(y), width);
                        Marshal.Copy(changedRow, 0, changedMask.Ptr(y), width);
                    }
                }
                finally
                {
                    }
            }

            var labelMap = ComponentLabelOps.FromBinaryMask(filledMask, PixelConnectivity.Connectivity8, cancellationToken);
            List<VisionRegionComponent> components;
            try
            {
                var ids = Enumerable.Range(1, labelMap.Count).ToList();
                components = ComponentLabelOps.ExtractComponents(labelMap.Labels, ids, width, height, cancellationToken);
            }
            finally { labelMap.Dispose(); }
            var region = new VisionRegion(width, height, components, source.CoordinateSystem, source.SchemaVersion, source.SourceRegionId);
            return new HoleFillResult(region, changedMask, records, areaBefore, areaBefore + filledPixels, filledPixels,
                internalCount, filledCount, preservedLarge, externalCount, externalPixels);
        }
        catch
        {
            filledMask.Dispose(); changedMask.Dispose(); throw;
        }
        finally { filledMask.Dispose(); }
    }

    private static HoleFillResult FillPerObject(VisionRegion source, HoleFillOptions options, CancellationToken cancellationToken)
    {
        var width = source.Width; var height = source.Height;
        var changedMask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        try
        {
            var records = new List<HoleRecord>();
            var outputComponents = new List<VisionRegionComponent>(source.Components.Count);
            long areaBefore = 0; long filledPixels = 0; long externalPixels = 0;
            var internalCount = 0; var filledCount = 0; var preservedLarge = 0; var externalCount = 0;

            for (var objectIndex = 0; objectIndex < source.Components.Count; objectIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var component = source.Components[objectIndex];
                var minRow = int.MaxValue; var maxRow = -1; var minCol = int.MaxValue; var maxCol = -1;
                foreach (var run in component.Runs)
                {
                    if (run.Row < minRow) minRow = run.Row;
                    if (run.Row > maxRow) maxRow = run.Row;
                    if (run.StartColumn < minCol) minCol = run.StartColumn;
                    if (run.EndColumn > maxCol) maxCol = run.EndColumn;
                    areaBefore += run.EndColumn - run.StartColumn + 1L;
                }
                var bboxWidth = maxCol - minCol + 1; var bboxHeight = maxRow - minRow + 1;
                var localWidth = bboxWidth + 2; var localHeight = bboxHeight + 2;
                using var localMask = new Mat(localHeight, localWidth, MatType.CV_8UC1, Scalar.All(0));
                foreach (var run in component.Runs)
                {
                    using var span = new Mat(localMask, new Rect(run.StartColumn - minCol + 1, run.Row - minRow + 1,
                        run.EndColumn - run.StartColumn + 1, 1));
                    span.SetTo(Scalar.All(255));
                }
                using var background = new Mat();
                Cv2.BitwiseNot(localMask, background);
                using var bgLabels = new Mat(); using var bgStats = new Mat(); using var bgCentroids = new Mat();
                var bgCount = Cv2.ConnectedComponentsWithStats(background, bgLabels, bgStats, bgCentroids, PixelConnectivity.Connectivity8, MatType.CV_32S);
                var border = new bool[bgCount];
                void MarkBorder(int y, int x) { var label = bgLabels.At<int>(y, x); if (label > 0) border[label] = true; }
                for (var x = 0; x < localWidth; x++) { MarkBorder(0, x); MarkBorder(localHeight - 1, x); }
                for (var y = 0; y < localHeight; y++) { MarkBorder(y, 0); MarkBorder(y, localWidth - 1); }

                var sumX = new long[bgCount]; var sumY = new long[bgCount];
                var row = new int[localWidth];
                try
                {
                    for (var y = 0; y < localHeight; y++)
                    {
                        Marshal.Copy(bgLabels.Ptr(y), row, 0, localWidth);
                        for (var x = 0; x < localWidth; x++)
                        {
                            var label = row[x];
                            if (label <= 0) continue;
                            sumX[label] += x; sumY[label] += y;
                        }
                    }
                }
                finally { }

                var filledLabels = new HashSet<int>();
                for (var label = 1; label < bgCount; label++)
                {
                    var area = bgStats.At<int>(label, (int)ConnectedComponentsTypes.Area);
                    if (area <= 0) continue;
                    var cx = sumX[label] / (double)area - 1 + minCol; var cy = sumY[label] / (double)area - 1 + minRow;
                    if (border[label])
                    {
                        externalCount++; externalPixels += area;
                        records.Add(new HoleRecord(objectIndex, -1, "external-background", label, area, cx, cy, true, 0, false, false, "open-to-canvas"));
                        continue;
                    }
                    var holeIndex = internalCount++;
                    const int level = 1;
                    var selectedByLevel = options.FillMode != "level" || level <= options.HoleLevel;
                    if (!selectedByLevel)
                    {
                        records.Add(new HoleRecord(objectIndex, holeIndex, "internal-hole", label, area, cx, cy, false, level, false, false, "level-out-of-range"));
                        continue;
                    }
                    if (options.MaxHoleArea > 0 && area > options.MaxHoleArea)
                    {
                        if (options.PreserveLargeHoles)
                        {
                            preservedLarge++;
                            records.Add(new HoleRecord(objectIndex, holeIndex, "internal-hole", label, area, cx, cy, false, level, false, true, "above-max-hole-area"));
                            continue;
                        }
                        throw new InvalidOperationException(
                            $"{options.NodeType} stage=large-hole-area: internal hole area={area} on object {objectIndex} exceeds maxHoleArea={options.MaxHoleArea}; set preserveLargeHoles=true to keep it open.");
                    }
                    filledLabels.Add(label); filledCount++; filledPixels += area;
                    records.Add(new HoleRecord(objectIndex, holeIndex, "internal-hole", label, area, cx, cy, false, level, true, false, "filled"));
                }

                var localFilled = localMask.Clone();
                try
                {
                    if (filledLabels.Count > 0)
                    {
                        using var localChanged = new Mat(localHeight, localWidth, MatType.CV_8UC1, Scalar.All(0));
                        var bgRow = new int[localWidth];
                        var fillRow = new byte[localWidth];
                        var changedRow = new byte[localWidth];
                        try
                        {
                            for (var y = 0; y < localHeight; y++)
                            {
                                Marshal.Copy(bgLabels.Ptr(y), bgRow, 0, localWidth);
                                Marshal.Copy(localMask.Ptr(y), fillRow, 0, localWidth);
                                Array.Clear(changedRow, 0, localWidth);
                                var changed = false;
                                for (var x = 0; x < localWidth; x++)
                                {
                                    var label = bgRow[x];
                                    if (label <= 0 || !filledLabels.Contains(label)) continue;
                                    fillRow[x] = 255; changedRow[x] = 255; changed = true;
                                }
                                if (!changed) continue;
                                Marshal.Copy(fillRow, 0, localFilled.Ptr(y), localWidth);
                                Marshal.Copy(changedRow, 0, localChanged.Ptr(y), localWidth);
                            }
                        }
                        finally
                        {
                            }
                        using var inner = new Mat(localChanged, new Rect(1, 1, bboxWidth, bboxHeight));
                        using var destination = new Mat(changedMask, new Rect(minCol, minRow, bboxWidth, bboxHeight));
                        inner.CopyTo(destination);
                    }

                    var runs = new List<VisionRegionRun>();
                    var rowBytes = new byte[localWidth];
                    try
                    {
                        for (var y = 1; y <= bboxHeight; y++)
                        {
                            Marshal.Copy(localFilled.Ptr(y), rowBytes, 0, localWidth);
                            var x = 1;
                            while (x <= bboxWidth)
                            {
                                if (rowBytes[x] == 0) { x++; continue; }
                                var start = x;
                                while (x + 1 <= bboxWidth && rowBytes[x + 1] != 0) x++;
                                runs.Add(new VisionRegionRun(minRow + y - 1, minCol + start - 1, minCol + x - 1));
                                x++;
                            }
                        }
                    }
                    finally { }
                    outputComponents.Add(new VisionRegionComponent(runs.ToArray()));
                }
                finally { localFilled.Dispose(); }
            }

            var region = new VisionRegion(width, height, outputComponents, source.CoordinateSystem, source.SchemaVersion, source.SourceRegionId);
            return new HoleFillResult(region, changedMask, records, areaBefore, areaBefore + filledPixels, filledPixels,
                internalCount, filledCount, preservedLarge, externalCount, externalPixels);
        }
        catch
        {
            changedMask.Dispose();
            throw;
        }
    }

    private static Mat BuildUnionMask(VisionRegion source, CancellationToken cancellationToken)
    {
        var mask = new Mat(source.Height, source.Width, MatType.CV_8UC1, Scalar.All(0));
        foreach (var component in source.Components)
        {
            foreach (var run in component.Runs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var span = new Mat(mask, new Rect(run.StartColumn, run.Row, run.EndColumn - run.StartColumn + 1, 1));
                span.SetTo(Scalar.All(255));
            }
        }
        return mask;
    }
}
