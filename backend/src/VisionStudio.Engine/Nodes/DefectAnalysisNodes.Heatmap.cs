using System.Diagnostics;
using System.Text.Json;
using OpenCvSharp;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 缺陷空间分布热力图（defect.heatmap）：网格计数 + 渲染 + 集中度指标。
/// 回答"缺陷是否集中在同一区域"，这是调工艺还是修模的分水岭。
/// </summary>
public sealed class DefectHeatmapNode : IVisionNodeExecutor
{
    public string Type => "defect.heatmap";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var detections = DefectAnalysisHelpers.ReadDetections(context, "detections", Type);
        var cols = node.GetInt("gridCols", 16);
        var rows = node.GetInt("gridRows", 12);
        if (cols is < 2 or > 256 || rows is < 2 or > 256)
            throw new InvalidOperationException("defect.heatmap gridCols/gridRows must be within 2..256.");
        var cellPixels = node.GetInt("cellPixels", 24);
        if (cellPixels is < 4 or > 512) throw new InvalidOperationException("defect.heatmap cellPixels must be within 4..512.");
        var colormap = (node.GetString("colormap", "heat") ?? "heat").Trim().ToLowerInvariant();
        if (colormap is not ("heat" or "gray")) throw new InvalidOperationException("defect.heatmap colormap must be heat or gray.");

        var configuredWidth = node.GetInt("canvasWidth", 0);
        var configuredHeight = node.GetInt("canvasHeight", 0);
        if (configuredWidth < 0 || configuredHeight < 0 || configuredWidth == 0 != (configuredHeight == 0))
            throw new InvalidOperationException("defect.heatmap canvasWidth and canvasHeight must both be 0 (automatic bounds) or both positive.");
        var automaticBounds = configuredWidth == 0;
        var (canvasWidth, canvasHeight) = DefectAnalysisHelpers.ResolveCanvas(node, null, detections);
        if (canvasWidth < 1 || canvasHeight < 1)
            throw new InvalidOperationException("defect.heatmap needs a positive canvas; set canvasWidth/canvasHeight or feed at least one detection.");

        var originX = 0d;
        var originY = 0d;
        if (automaticBounds && detections.Length > 0)
        {
            originX = Math.Floor(detections.Min(d => d.BoundingBox.X));
            originY = Math.Floor(detections.Min(d => d.BoundingBox.Y));
            canvasWidth = Math.Max(1, (int)Math.Ceiling(detections.Max(d => d.BoundingBox.X + d.BoundingBox.Width) - originX));
            canvasHeight = Math.Max(1, (int)Math.Ceiling(detections.Max(d => d.BoundingBox.Y + d.BoundingBox.Height) - originY));
        }
        // Detection.Index 重复时不再静默丢弃：收集重复索引并显式报告（或按策略拒绝）。
        var duplicateIndexPolicy = (node.GetString("duplicateIndexPolicy", "report") ?? "report").Trim().ToLowerInvariant();
        if (duplicateIndexPolicy is not ("report" or "reject"))
            throw new InvalidOperationException("defect.heatmap duplicateIndexPolicy must be report or reject.");
        var unique = new Dictionary<int, VisionDetection>();
        var duplicateIndices = new List<int>();
        foreach (var detection in detections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!unique.TryAdd(detection.Index, detection)) duplicateIndices.Add(detection.Index);
        }
        if (duplicateIndices.Count > 0 && duplicateIndexPolicy == "reject")
            throw new InvalidOperationException($"defect.heatmap stage=duplicate-index: inputCount={detections.Length}, uniqueCount={unique.Count}, duplicateIndexCount={duplicateIndices.Count}; clear or reindex detections before building a heatmap.");

        var counts = new int[rows, cols];
        var outOfBoundsCount = 0;
        foreach (var detection in unique.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var centreX = detection.BoundingBox.X + detection.BoundingBox.Width / 2;
            var centreY = detection.BoundingBox.Y + detection.BoundingBox.Height / 2;
            // 半开边界 [0,width)×[0,height)：恰在右下边缘的中心不归属任何像素格。
            if (!automaticBounds && (centreX < 0 || centreY < 0 || centreX >= canvasWidth || centreY >= canvasHeight))
            {
                outOfBoundsCount++;
                continue;
            }
            var column = (int)((centreX - originX) / canvasWidth * cols);
            var row = (int)((centreY - originY) / canvasHeight * rows);
            column = Math.Clamp(column, 0, cols - 1);
            row = Math.Clamp(row, 0, rows - 1);
            counts[row, column]++;
        }
        var duplicateIndicesJson = JsonSerializer.Serialize(duplicateIndices.Take(64).ToArray());

        var total = counts.Cast<int>().Sum();
        var flat = counts.Cast<int>().Where(value => value > 0).OrderByDescending(value => value).ToArray();
        var occupied = flat.Length;
        var topThree = flat.Take(3).Sum();
        var concentration = total > 0 ? (double)topThree / total : 0;

        var hotspotRow = 0;
        var hotspotColumn = 0;
        var hotspotCount = 0;
        for (var row = 0; row < rows; row++)
        for (var column = 0; column < cols; column++)
        {
            if (counts[row, column] <= hotspotCount) continue;
            hotspotCount = counts[row, column];
            hotspotRow = row;
            hotspotColumn = column;
        }

        var maxCell = Math.Max(1, hotspotCount);
        using var canvas = new Mat(rows * cellPixels, cols * cellPixels, MatType.CV_8UC3, Scalar.All(18));
        for (var row = 0; row < rows; row++)
        for (var column = 0; column < cols; column++)
        {
            var count = counts[row, column];
            var colour = count == 0
                ? (colormap == "gray" ? new Scalar(24, 24, 24) : new Scalar(28, 20, 16))
                : Scale(colormap, (double)count / maxCell);
            var rect = new Rect(column * cellPixels, row * cellPixels, cellPixels - 1, cellPixels - 1);
            Cv2.Rectangle(canvas, rect, colour, -1);
        }

        var hotspotX = originX + (hotspotColumn + 0.5) * canvasWidth / cols;
        var hotspotY = originY + (hotspotRow + 0.5) * canvasHeight / rows;
        var countsJson = JsonSerializer.Serialize(new
        {
            gridCols = cols,
            gridRows = rows,
            canvas = new { width = canvasWidth, height = canvasHeight },
            effectiveBounds = new { x = originX, y = originY, width = canvasWidth, height = canvasHeight },
            automaticBounds,
            boundaryRule = "half-open [0,width) x [0,height)",
            inputCount = detections.Length,
            uniqueCount = unique.Count,
            duplicateIndexCount = duplicateIndices.Count,
            duplicateIndicesJson,
            outOfBoundsCount,
            rows = Enumerable.Range(0, rows).Select(row => Enumerable.Range(0, cols).Select(column => counts[row, column]).ToArray()).ToArray()
        });
        timer.Stop();

        var diagnostics = CoordinateValidation.Diagnostics(
            Type, ("inputCount", detections.Length), ("count", unique.Count), ("gridCount", total), ("occupiedCells", occupied), ("totalCells", rows * cols),
            ("hotspotCell", $"{hotspotColumn},{hotspotRow}"), ("hotspotCount", hotspotCount),
            ("concentration", concentration), ("canvas", $"{canvasWidth}x{canvasHeight}"),
            ("effectiveBounds", $"{originX},{originY},{canvasWidth},{canvasHeight}"),
            ("automaticBounds", automaticBounds), ("boundaryRule", "half-open [0,width) x [0,height)"),
            ("outOfBoundsCount", outOfBoundsCount), ("duplicateIndexPolicy", duplicateIndexPolicy),
            ("duplicateIndexCount", duplicateIndices.Count), ("duplicateIndicesJson", duplicateIndicesJson),
            ("grid", $"{cols}x{rows}"), ("elapsedMs", timer.Elapsed.TotalMilliseconds));

        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["image"] = VisionValue.Image(VisionImage.Own(canvas.Clone())),
                ["countsJson"] = VisionValue.String(countsJson),
                ["hotspotX"] = VisionValue.Double(hotspotX),
                ["hotspotY"] = VisionValue.Double(hotspotY),
                ["hotspotCount"] = VisionValue.Integer(hotspotCount),
                ["concentration"] = VisionValue.Double(concentration),
                ["count"] = VisionValue.Integer(unique.Count),
                ["inputCount"] = VisionValue.Integer(detections.Length),
                ["duplicateIndexCount"] = VisionValue.Integer(duplicateIndices.Count),
                ["duplicateIndicesJson"] = VisionValue.String(duplicateIndicesJson),
                ["occupiedCells"] = VisionValue.Integer(occupied),
                ["found"] = VisionValue.Boolean(total > 0),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["count"] = unique.Count, ["inputCount"] = detections.Length,
                ["duplicateIndexCount"] = duplicateIndices.Count, ["duplicateIndicesJson"] = duplicateIndicesJson,
                ["gridCount"] = total, ["occupiedCells"] = occupied, ["totalCells"] = rows * cols,
                ["hotspotX"] = Math.Round(hotspotX, 2), ["hotspotY"] = Math.Round(hotspotY, 2),
                ["hotspotCount"] = hotspotCount, ["concentration"] = Math.Round(concentration, 4),
                ["canvas"] = $"{canvasWidth}x{canvasHeight}", ["grid"] = $"{cols}x{rows}",
                ["automaticBounds"] = automaticBounds, ["outOfBoundsCount"] = outOfBoundsCount,
                ["effectiveBounds"] = new { x = originX, y = originY, width = canvasWidth, height = canvasHeight },
                ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
                ["algorithmBackend"] = "opencv", ["diagnostics"] = diagnostics
            }));
    }

    private static Scalar Scale(string colormap, double ratio)
    {
        var value = Math.Clamp(ratio, 0, 1);
        if (colormap == "gray")
        {
            var level = (byte)Math.Clamp(40 + 215 * value, 0, 255);
            return new Scalar(level, level, level);
        }
        // 蓝 → 青 → 黄 → 红，按 BGR 分量线性插值。
        var red = Math.Clamp(value * 2, 0, 1);
        var green = Math.Clamp(value < 0.5 ? value * 2 : (1 - value) * 2, 0, 1);
        var blue = Math.Clamp(1 - value * 2, 0, 1);
        return new Scalar(blue * 220, green * 200, red * 235);
    }
}
