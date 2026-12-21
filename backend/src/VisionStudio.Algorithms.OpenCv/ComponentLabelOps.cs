using System.Buffers;
using System.Runtime.InteropServices;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Algorithms;

/// <summary>连通域/多标签图的紧凑标签图与逐标签统计（索引 1..Count，0 为背景）。</summary>
internal sealed class ComponentLabelMap : IDisposable
{
    public Mat? Labels { get; }
    public int Count { get; }
    public long[] Areas { get; }
    public int[] MinRows { get; }
    public int[] MinCols { get; }
    public int[] MaxRows { get; }
    public int[] MaxCols { get; }
    public int[] OriginalIndices { get; }
    public string IndexBasis { get; }

    public ComponentLabelMap(Mat? labels, int count, long[] areas, int[] minRows, int[] minCols,
        int[] maxRows, int[] maxCols, int[] originalIndices, string indexBasis)
    {
        Labels = labels; Count = count; Areas = areas; MinRows = minRows; MinCols = minCols;
        MaxRows = maxRows; MaxCols = maxCols; OriginalIndices = originalIndices; IndexBasis = indexBasis;
    }

    public void Dispose() => Labels?.Dispose();
}

internal readonly record struct ComponentGraySums(long[] Sum, long[] SumSquares, long TotalSum, long TotalSquares, long TotalPixels);
internal readonly record struct ComponentHoleStats(int Count, long Area, int LargestArea);

/// <summary>
/// region.connectedComponents 的标签/统计内核：二值掩膜连通域、多标签图压缩、
/// 行程提取、灰度统计与逐区域孔洞统计。全部放在算法层，节点执行器不直接调用 Cv2。
/// </summary>
internal static class ComponentLabelOps
{
    private const int HardComponentGuard = 1_000_000;

    public static ComponentLabelMap FromBinaryMask(Mat mask, PixelConnectivity connectivity, CancellationToken cancellationToken)
    {
        if (mask.Empty() || mask.Type() != MatType.CV_8UC1)
            throw new InvalidOperationException($"connectedComponents requires a non-empty 8-bit single-channel mask; got {(mask.Empty() ? "empty" : mask.Type().ToString())}.");
        cancellationToken.ThrowIfCancellationRequested();
        int probeCount;
        using (var probe = new Mat())
            probeCount = Cv2.ConnectedComponents(mask, probe, connectivity, MatType.CV_32S);
        if (probeCount - 1 > HardComponentGuard)
            throw new InvalidOperationException($"connectedComponents found {probeCount - 1} components, above the hard guard {HardComponentGuard}; simplify the input before splitting.");
        if (probeCount <= 1)
            return EmptyMap("component-index");

        var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        try
        {
            var count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids, connectivity, MatType.CV_32S) - 1;
            var areas = new long[count + 1];
            var minRows = new int[count + 1]; var minCols = new int[count + 1];
            var maxRows = new int[count + 1]; var maxCols = new int[count + 1];
            var originals = new int[count + 1];
            for (var id = 1; id <= count; id++)
            {
                var left = stats.At<int>(id, (int)ConnectedComponentsTypes.Left);
                var top = stats.At<int>(id, (int)ConnectedComponentsTypes.Top);
                var width = stats.At<int>(id, (int)ConnectedComponentsTypes.Width);
                var height = stats.At<int>(id, (int)ConnectedComponentsTypes.Height);
                areas[id] = stats.At<int>(id, (int)ConnectedComponentsTypes.Area);
                minRows[id] = top; minCols[id] = left;
                maxRows[id] = top + height - 1; maxCols[id] = left + width - 1;
                originals[id] = id - 1;
            }
            return new ComponentLabelMap(labels, count, areas, minRows, minCols, maxRows, maxCols, originals, "component-index");
        }
        catch
        {
            labels.Dispose();
            throw;
        }
    }

    public static ComponentLabelMap FromLabelImage(Mat labelImage, CancellationToken cancellationToken)
    {
        if (labelImage.Empty())
            throw new InvalidOperationException("connectedComponents labelImage must be non-empty.");
        if (labelImage.Channels() != 1 || labelImage.Depth() is not (MatType.CV_8U or MatType.CV_16U or MatType.CV_32S))
            throw new InvalidOperationException($"connectedComponents labelImage must be a single-channel 8U/16U/32S integer image; got channels={labelImage.Channels()}, depth={labelImage.Depth()}.");

        using var source = new Mat();
        labelImage.ConvertTo(source, MatType.CV_32S);
        var width = source.Width; var height = source.Height;
        var row = ArrayPool<int>.Shared.Rent(width);
        var distinct = new HashSet<int>();
        try
        {
            for (var y = 0; y < height; y++)
            {
                if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                Marshal.Copy(source.Ptr(y), row, 0, width);
                for (var x = 0; x < width; x++)
                {
                    var value = row[x];
                    if (value < 0)
                        throw new InvalidOperationException($"connectedComponents labelImage contains negative label {value} at (x={x}, y={y}); labels must be non-negative with 0 as background.");
                    if (value > 0) distinct.Add(value);
                }
            }
        }
        finally { ArrayPool<int>.Shared.Return(row); }
        if (distinct.Count == 0) return EmptyMap("label-value");
        if (distinct.Count > HardComponentGuard)
            throw new InvalidOperationException($"connectedComponents labelImage has {distinct.Count} distinct labels, above the hard guard {HardComponentGuard}.");

        var sortedLabels = distinct.OrderBy(value => value).ToArray();
        var map = new Dictionary<int, int>(sortedLabels.Length);
        for (var i = 0; i < sortedLabels.Length; i++) map[sortedLabels[i]] = i + 1;
        var count = sortedLabels.Length;
        var areas = new long[count + 1];
        var minRows = new int[count + 1]; var minCols = new int[count + 1];
        var maxRows = new int[count + 1]; var maxCols = new int[count + 1];
        var originals = new int[count + 1];
        for (var id = 1; id <= count; id++)
        {
            minRows[id] = int.MaxValue; minCols[id] = int.MaxValue;
            maxRows[id] = -1; maxCols[id] = -1;
            originals[id] = sortedLabels[id - 1];
        }

        var labels = new Mat(height, width, MatType.CV_32S, Scalar.All(0));
        var outRow = ArrayPool<int>.Shared.Rent(width);
        try
        {
            for (var y = 0; y < height; y++)
            {
                if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                Marshal.Copy(source.Ptr(y), row, 0, width);
                var current = 0; var start = 0;
                for (var x = 0; x < width; x++)
                {
                    var raw = row[x];
                    var id = raw == 0 ? 0 : map[raw];
                    outRow[x] = id;
                    if (id != current)
                    {
                        CloseRun(current, start, x - 1, y);
                        current = id; start = x;
                    }
                }
                CloseRun(current, start, width - 1, y);
                Marshal.Copy(outRow, 0, labels.Ptr(y), width);

                void CloseRun(int id, int begin, int end, int rowIndex)
                {
                    if (id <= 0 || end < begin) return;
                    areas[id] += end - begin + 1L;
                    if (minRows[id] == int.MaxValue) minRows[id] = rowIndex;
                    maxRows[id] = rowIndex;
                    if (begin < minCols[id]) minCols[id] = begin;
                    if (end > maxCols[id]) maxCols[id] = end;
                }
            }
        }
        catch
        {
            labels.Dispose();
            throw;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(row);
            ArrayPool<int>.Shared.Return(outRow);
        }
        return new ComponentLabelMap(labels, count, areas, minRows, minCols, maxRows, maxCols, originals, "label-value");
    }

    public static List<VisionRegionComponent> ExtractComponents(Mat? labels, IReadOnlyList<int> ids, int width, int height, CancellationToken cancellationToken)
    {
        if (ids.Count == 0) return [];
        if (labels is null) throw new InvalidOperationException("connectedComponents label map is missing while extracting components.");
        var order = new Dictionary<int, int>(ids.Count);
        for (var i = 0; i < ids.Count; i++) order[ids[i]] = i;
        var runs = new List<VisionRegionRun>[ids.Count];
        for (var i = 0; i < runs.Length; i++) runs[i] = [];
        var row = ArrayPool<int>.Shared.Rent(width);
        try
        {
            for (var y = 0; y < height; y++)
            {
                if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                Marshal.Copy(labels.Ptr(y), row, 0, width);
                var x = 0;
                while (x < width)
                {
                    var id = row[x];
                    if (id <= 0 || !order.TryGetValue(id, out var target)) { x++; continue; }
                    var start = x;
                    while (x + 1 < width && row[x + 1] == id) x++;
                    runs[target].Add(new VisionRegionRun(y, start, x));
                    x++;
                }
            }
        }
        finally { ArrayPool<int>.Shared.Return(row); }
        var components = new List<VisionRegionComponent>(ids.Count);
        foreach (var list in runs)
            if (list.Count > 0) components.Add(new VisionRegionComponent(list));
        return components;
    }

    public static ComponentGraySums MeasureGray(Mat gray8, Mat labels, int labelCount, CancellationToken cancellationToken)
    {
        if (gray8.Empty() || gray8.Type() != MatType.CV_8UC1)
            throw new InvalidOperationException("connectedComponents gray statistics require an 8-bit single-channel image.");
        if (labels.Type() != MatType.CV_32SC1 || labels.Size() != gray8.Size())
            throw new InvalidOperationException("connectedComponents label map and gray image must have the same size and 32S/8U types.");
        var width = gray8.Width; var height = gray8.Height;
        var sums = new long[labelCount + 1]; var squares = new long[labelCount + 1];
        long totalSum = 0; long totalSquares = 0;
        var grayRow = ArrayPool<byte>.Shared.Rent(width);
        var labelRow = ArrayPool<int>.Shared.Rent(width);
        try
        {
            for (var y = 0; y < height; y++)
            {
                if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                Marshal.Copy(gray8.Ptr(y), grayRow, 0, width);
                Marshal.Copy(labels.Ptr(y), labelRow, 0, width);
                for (var x = 0; x < width; x++)
                {
                    var value = grayRow[x];
                    totalSum += value; totalSquares += (long)value * value;
                    var id = labelRow[x];
                    if (id > 0 && id <= labelCount) { sums[id] += value; squares[id] += (long)value * value; }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(grayRow);
            ArrayPool<int>.Shared.Return(labelRow);
        }
        return new ComponentGraySums(sums, squares, totalSum, totalSquares, (long)width * height);
    }

    public static ComponentHoleStats MeasureHoles(VisionRegionComponent component, CancellationToken cancellationToken)
    {
        if (component.Runs.Count == 0) return default;
        var minRow = int.MaxValue; var maxRow = -1; var minCol = int.MaxValue; var maxCol = -1;
        foreach (var run in component.Runs)
        {
            if (run.Row < minRow) minRow = run.Row;
            if (run.Row > maxRow) maxRow = run.Row;
            if (run.StartColumn < minCol) minCol = run.StartColumn;
            if (run.EndColumn > maxCol) maxCol = run.EndColumn;
        }
        // One-pixel padding around the component bbox: background touching the padded border is open,
        // remaining background components are holes enclosed by this component.
        var localWidth = maxCol - minCol + 3; var localHeight = maxRow - minRow + 3;
        using var mask = new Mat(localHeight, localWidth, MatType.CV_8UC1, Scalar.All(0));
        foreach (var run in component.Runs)
        {
            using var span = new Mat(mask, new Rect(run.StartColumn - minCol + 1, run.Row - minRow + 1,
                run.EndColumn - run.StartColumn + 1, 1));
            span.SetTo(Scalar.All(255));
        }
        using var background = new Mat();
        Cv2.BitwiseNot(mask, background);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        var labelCount = Cv2.ConnectedComponentsWithStats(background, labels, stats, centroids, PixelConnectivity.Connectivity8, MatType.CV_32S);
        var border = new HashSet<int>();
        for (var x = 0; x < localWidth; x++) { border.Add(labels.At<int>(0, x)); border.Add(labels.At<int>(localHeight - 1, x)); }
        for (var y = 0; y < localHeight; y++) { border.Add(labels.At<int>(y, 0)); border.Add(labels.At<int>(y, localWidth - 1)); }
        var count = 0; long area = 0; var largest = 0;
        for (var label = 1; label < labelCount; label++)
        {
            if (border.Contains(label)) continue;
            var labelArea = stats.At<int>(label, (int)ConnectedComponentsTypes.Area);
            count++; area += labelArea; if (labelArea > largest) largest = labelArea;
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new ComponentHoleStats(count, area, largest);
    }

    private static ComponentLabelMap EmptyMap(string indexBasis) =>
        new(null, 0, new long[1], new int[1], new int[1], new int[1], new int[1], new int[1], indexBasis);
}
