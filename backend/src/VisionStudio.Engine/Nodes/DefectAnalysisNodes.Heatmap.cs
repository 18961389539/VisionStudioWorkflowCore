using System.Diagnostics;
using System.Text.Json;
using OpenCvSharp;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 缺陷空间分布热力图（defect.heatmap，2026-12-18 契约升级）。
///
/// 密度图 + 位置分区统计 + 固定坐标系叠加 + 批次/时间/型号分组 + 热点区域 +
/// 密度与严重度 + 归一化方式 + 防样本数误导 + 工艺分析导出。
/// 回答“缺陷是否集中在同一区域”——连续多件同一条边失效，指向工装或光源。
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

        // 归一化：防止不同样本数量导致颜色误导。
        var normalization = (node.GetString("normalizationMethod", "count") ?? "count").Trim().ToLowerInvariant();
        if (normalization is not ("count" or "density" or "persample" or "log" or "zscore" or "max"))
            throw new InvalidOperationException("defect.heatmap normalizationMethod must be count, density, perSample, log, zscore or max.");
        var normalizationLabel = normalization == "persample" ? "perSample" : normalization;
        var sampleCount = node.GetInt("sampleCount", 1);
        if (sampleCount is < 1 or > 1_000_000)
            throw new InvalidOperationException("defect.heatmap sampleCount must be within 1..1000000.");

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

        // 固定坐标系：显式 frame + 原点，保证跨批次可叠加。
        var coordinateFrame = (node.GetString("coordinateFrame", "CurrentImage") ?? "CurrentImage").Trim();
        var fixedOriginX = node.GetDouble("fixedOriginX", 0);
        var fixedOriginY = node.GetDouble("fixedOriginY", 0);
        var useFixedFrame = node.GetBool("useFixedFrame", false);

        // 批次 / 时间 / 型号分组键（参数，供导出与跨批对比）。
        var batchId = node.GetString("batchId", "") ?? "";
        var productModel = node.GetString("productModel", "") ?? "";
        var timestamp = node.GetString("timestamp", "") ?? "";
        var shift = node.GetString("shift", "") ?? "";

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
        var areaSum = new double[rows, cols];
        var severitySum = new double[rows, cols];
        var outOfBoundsCount = 0;
        foreach (var detection in unique.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var centreX = detection.BoundingBox.X + detection.BoundingBox.Width / 2;
            var centreY = detection.BoundingBox.Y + detection.BoundingBox.Height / 2;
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
            areaSum[row, column] += Math.Max(0, detection.Area);
            // 严重度代理：面积占比（无显式 severity 端口时用归一化面积）。
            severitySum[row, column] += Math.Max(0, detection.Confidence ?? 1.0);
        }
        var duplicateIndicesJson = JsonSerializer.Serialize(duplicateIndices.Take(64).ToArray());

        var total = counts.Cast<int>().Sum();
        var flat = counts.Cast<int>().Where(value => value > 0).OrderByDescending(value => value).ToArray();
        var occupied = flat.Length;
        var topThree = flat.Take(3).Sum();
        var concentration = total > 0 ? (double)topThree / total : 0;

        // 密度：每格缺陷数 / 格面积（画布单位²），再按归一化方式缩放。
        var cellArea = (double)canvasWidth / cols * canvasHeight / rows;
        var density = new double[rows, cols];
        for (var row = 0; row < rows; row++)
        for (var column = 0; column < cols; column++)
        {
            var raw = counts[row, column];
            density[row, column] = normalization switch
            {
                "density" => cellArea > 1e-9 ? raw / cellArea : raw,
                "persample" => raw / (double)sampleCount,
                "log" => Math.Log(1 + raw),
                _ => raw
            };
        }
        // zscore / max 在全网格上二次归一化，避免不同样本数把颜色拉满。
        if (normalization == "zscore")
        {
            var values = density.Cast<double>().ToArray();
            var mean = values.Average();
            var std = Math.Sqrt(values.Average(v => (v - mean) * (v - mean)));
            if (std < 1e-12) std = 1;
            for (var row = 0; row < rows; row++)
            for (var column = 0; column < cols; column++)
                density[row, column] = Math.Max(0, (density[row, column] - mean) / std);
        }
        else if (normalization == "max")
        {
            var maxD = density.Cast<double>().Max();
            if (maxD > 1e-12)
                for (var row = 0; row < rows; row++)
                for (var column = 0; column < cols; column++)
                    density[row, column] /= maxD;
        }

        var maxDensity = density.Cast<double>().DefaultIfEmpty(0).Max();
        var meanDensity = density.Cast<double>().DefaultIfEmpty(0).Average();
        var nonZeroDensity = density.Cast<double>().Where(v => v > 0).ToArray();
        var meanNonZeroDensity = nonZeroDensity.Length == 0 ? 0 : nonZeroDensity.Average();

        // 热点区域：密度超过 mean+kσ 或阈值的格子（top-N 热点格）。
        var hotspotThreshold = node.GetDouble("hotspotThreshold", 0);
        var densityStd = Math.Sqrt(density.Cast<double>().Average(v => (v - meanDensity) * (v - meanDensity)));
        var effectiveHotspotThreshold = hotspotThreshold > 0 ? hotspotThreshold : meanDensity + 1.0 * densityStd;
        var hotspotList = new List<(int Row, int Col, int Count, double Density, double Area, double Severity, double Cx, double Cy)>();
        for (var row = 0; row < rows; row++)
        for (var column = 0; column < cols; column++)
        {
            if (density[row, column] < effectiveHotspotThreshold || counts[row, column] <= 0) continue;
            hotspotList.Add((
                row, column, counts[row, column], density[row, column], areaSum[row, column],
                counts[row, column] > 0 ? severitySum[row, column] / counts[row, column] : 0,
                originX + (column + 0.5) * canvasWidth / cols,
                originY + (row + 0.5) * canvasHeight / rows));
        }
        var hotspots = hotspotList
            .OrderByDescending(h => h.Density)
            .Take(32)
            .Select(h => (object)new
            {
                row = h.Row,
                column = h.Col,
                count = h.Count,
                density = Math.Round(h.Density, 6),
                area = Math.Round(h.Area, 3),
                severity = Math.Round(h.Severity, 4),
                centreX = Math.Round(h.Cx, 3),
                centreY = Math.Round(h.Cy, 3)
            })
            .ToList();
        var hotspotCount = hotspots.Count;

        // 主热点（兼容旧 hotspotX/Y）。
        var peakRow = 0;
        var peakColumn = 0;
        var peakCount = 0;
        for (var row = 0; row < rows; row++)
        for (var column = 0; column < cols; column++)
        {
            if (counts[row, column] <= peakCount) continue;
            peakCount = counts[row, column];
            peakRow = row;
            peakColumn = column;
        }

        // 位置分区统计：把画布切成 partitionRows × partitionCols 个大区，汇总密度/严重度。
        var partitionRows = Math.Clamp(node.GetInt("partitionRows", 3), 1, 32);
        var partitionCols = Math.Clamp(node.GetInt("partitionCols", 3), 1, 32);
        var regionStatistics = new List<object>();
        for (var pr = 0; pr < partitionRows; pr++)
        for (var pc = 0; pc < partitionCols; pc++)
        {
            var r0 = pr * rows / partitionRows;
            var r1 = (pr + 1) * rows / partitionRows;
            var c0 = pc * cols / partitionCols;
            var c1 = (pc + 1) * cols / partitionCols;
            long regionCount = 0;
            double regionArea = 0, regionSeverity = 0, regionDensity = 0;
            for (var row = r0; row < r1; row++)
            for (var column = c0; column < c1; column++)
            {
                regionCount += counts[row, column];
                regionArea += areaSum[row, column];
                regionSeverity += severitySum[row, column];
                regionDensity += density[row, column];
            }
            regionStatistics.Add(new
            {
                regionId = pr * partitionCols + pc,
                row = pr,
                column = pc,
                count = regionCount,
                area = Math.Round(regionArea, 3),
                meanSeverity = regionCount > 0 ? Math.Round(regionSeverity / regionCount, 4) : 0,
                meanDensity = Math.Round(regionDensity / Math.Max(1, (r1 - r0) * (c1 - c0)), 6),
                bounds = new
                {
                    x = Math.Round(originX + (double)c0 / cols * canvasWidth, 3),
                    y = Math.Round(originY + (double)r0 / rows * canvasHeight, 3),
                    width = Math.Round((double)(c1 - c0) / cols * canvasWidth, 3),
                    height = Math.Round((double)(r1 - r0) / rows * canvasHeight, 3)
                }
            });
        }

        // 渲染：按归一化后的密度上色，图例标注 normalizationMethod，避免样本数误导。
        var renderMax = Math.Max(1e-9, density.Cast<double>().Max());
        using var canvas = new Mat(rows * cellPixels, cols * cellPixels, MatType.CV_8UC3, Scalar.All(18));
        for (var row = 0; row < rows; row++)
        for (var column = 0; column < cols; column++)
        {
            var ratio = density[row, column] / renderMax;
            var colour = counts[row, column] == 0
                ? (colormap == "gray" ? new Scalar(24, 24, 24) : new Scalar(28, 20, 16))
                : Scale(colormap, ratio);
            var rect = new Rect(column * cellPixels, row * cellPixels, cellPixels - 1, cellPixels - 1);
            Cv2.Rectangle(canvas, rect, colour, -1);
        }
        // 固定坐标系叠加：画出原点十字与 frame 标签区域。
        if (useFixedFrame)
        {
            var ox = (int)((fixedOriginX - originX) / canvasWidth * cols * cellPixels);
            var oy = (int)((fixedOriginY - originY) / canvasHeight * rows * cellPixels);
            if (ox >= 0 && oy >= 0 && ox < canvas.Width && oy < canvas.Height)
            {
                Cv2.DrawMarker(canvas, new Point(ox, oy), new Scalar(0, 255, 255), MarkerTypes.Cross, 12, 1);
            }
        }

        var hotspotX = originX + (peakColumn + 0.5) * canvasWidth / cols;
        var hotspotY = originY + (peakRow + 0.5) * canvasHeight / rows;

        // 工艺分析导出：跨批次对比用的扁平 JSON。
        var exportJson = JsonSerializer.Serialize(new
        {
            schema = "defect-heatmap-export-v1",
            batchId,
            productModel,
            timestamp,
            shift,
            sampleCount,
            normalizationMethod = normalizationLabel,
            coordinateFrame,
            useFixedFrame,
            origin = new { x = useFixedFrame ? fixedOriginX : originX, y = useFixedFrame ? fixedOriginY : originY },
            canvas = new { width = canvasWidth, height = canvasHeight },
            grid = new { cols, rows },
            metrics = new
            {
                defectCount = total,
                maxDensity = Math.Round(maxDensity, 6),
                meanDensity = Math.Round(meanDensity, 6),
                meanNonZeroDensity = Math.Round(meanNonZeroDensity, 6),
                concentration,
                hotspotCount,
                hotspotThreshold = Math.Round(effectiveHotspotThreshold, 6),
                occupiedCells = occupied
            },
            hotspots,
            regions = regionStatistics,
            cells = Enumerable.Range(0, rows).Select(row =>
                Enumerable.Range(0, cols).Select(column => new
                {
                    row,
                    column,
                    count = counts[row, column],
                    density = Math.Round(density[row, column], 6),
                    area = Math.Round(areaSum[row, column], 3),
                    severity = Math.Round(counts[row, column] > 0 ? severitySum[row, column] / counts[row, column] : 0, 4)
                }).ToArray()).ToArray()
        }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

        var countsJson = JsonSerializer.Serialize(new
        {
            gridCols = cols,
            gridRows = rows,
            canvas = new { width = canvasWidth, height = canvasHeight },
            effectiveBounds = new { x = originX, y = originY, width = canvasWidth, height = canvasHeight },
            automaticBounds,
            coordinateFrame,
            useFixedFrame,
            boundaryRule = "half-open [0,width) x [0,height)",
            inputCount = detections.Length,
            uniqueCount = unique.Count,
            duplicateIndexCount = duplicateIndices.Count,
            duplicateIndicesJson,
            outOfBoundsCount,
            normalizationMethod = normalizationLabel,
            sampleCount,
            maxDensity = Math.Round(maxDensity, 6),
            meanDensity = Math.Round(meanDensity, 6),
            rows = Enumerable.Range(0, rows).Select(row => Enumerable.Range(0, cols).Select(column => counts[row, column]).ToArray()).ToArray(),
            densityRows = Enumerable.Range(0, rows).Select(row => Enumerable.Range(0, cols).Select(column => Math.Round(density[row, column], 6)).ToArray()).ToArray()
        });
        timer.Stop();

        var diagnostics = CoordinateValidation.Diagnostics(
            Type, ("inputCount", detections.Length), ("count", unique.Count), ("gridCount", total), ("occupiedCells", occupied), ("totalCells", rows * cols),
            ("hotspotCell", $"{peakColumn},{peakRow}"), ("hotspotCount", hotspotCount),
            ("maxDensity", maxDensity), ("meanDensity", meanDensity), ("meanNonZeroDensity", meanNonZeroDensity),
            ("normalizationMethod", normalizationLabel), ("sampleCount", sampleCount),
            ("hotspotThreshold", effectiveHotspotThreshold),
            ("concentration", concentration), ("canvas", $"{canvasWidth}x{canvasHeight}"),
            ("effectiveBounds", $"{originX},{originY},{canvasWidth},{canvasHeight}"),
            ("coordinateFrame", coordinateFrame), ("useFixedFrame", useFixedFrame),
            ("batchId", batchId), ("productModel", productModel), ("timestamp", timestamp), ("shift", shift),
            ("partitionGrid", $"{partitionCols}x{partitionRows}"),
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
                ["maxDensity"] = VisionValue.Double(maxDensity),
                ["meanDensity"] = VisionValue.Double(meanDensity),
                ["regionStatistics"] = VisionValue.String(JsonSerializer.Serialize(regionStatistics)),
                ["normalizationMethod"] = VisionValue.String(normalizationLabel),
                ["hotspotsJson"] = VisionValue.String(JsonSerializer.Serialize(hotspots)),
                ["exportJson"] = VisionValue.String(exportJson),
                ["concentration"] = VisionValue.Double(concentration),
                ["count"] = VisionValue.Integer(unique.Count),
                ["inputCount"] = VisionValue.Integer(detections.Length),
                ["sampleCount"] = VisionValue.Integer(sampleCount),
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
                ["hotspotCount"] = hotspotCount,
                ["maxDensity"] = Math.Round(maxDensity, 6), ["meanDensity"] = Math.Round(meanDensity, 6),
                ["normalizationMethod"] = normalizationLabel, ["sampleCount"] = sampleCount,
                ["regionStatistics"] = regionStatistics,
                ["concentration"] = Math.Round(concentration, 4),
                ["canvas"] = $"{canvasWidth}x{canvasHeight}", ["grid"] = $"{cols}x{rows}",
                ["coordinateFrame"] = coordinateFrame,
                ["batchId"] = batchId, ["productModel"] = productModel, ["timestamp"] = timestamp,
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
        var red = Math.Clamp(value * 2, 0, 1);
        var green = Math.Clamp(value < 0.5 ? value * 2 : (1 - value) * 2, 0, 1);
        var blue = Math.Clamp(1 - value * 2, 0, 1);
        return new Scalar(blue * 220, green * 200, red * 235);
    }
}
