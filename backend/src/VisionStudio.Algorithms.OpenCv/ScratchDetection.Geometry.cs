using VisionStudio.Abstractions;

namespace VisionStudio.Algorithms;

public static partial class ScratchDetection
{
    private readonly record struct SkeletonEdge(int A, int B, List<(int X, int Y)> Points);

    private static void AnalyzeComponent(List<int> componentPixels, int[] labels, int label,
        byte[] originalPixels, int width, int height, float[] response, byte[] polarityMap,
        float[] darkResidual, float[] brightResidual, byte[] skeleton, bool[] saturated, bool[] saturatedDilated,
        bool[]? criticalMask, Options options, List<Measurement> output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var area = componentPixels.Count;
        int minX = width, minY = height, maxX = 0, maxY = 0;
        var darkCount = 0; var brightCount = 0;
        double darkScore = 0; var brightScore = 0.0;
        var saturatedHits = 0;
        foreach (var index in componentPixels)
        {
            var x = index % width; var y = index / width;
            if (x < minX) minX = x; if (x > maxX) maxX = x;
            if (y < minY) minY = y; if (y > maxY) maxY = y;
            if (polarityMap[index] == 1) { darkCount++; darkScore += response[index]; }
            else if (polarityMap[index] == 2) { brightCount++; brightScore += response[index]; }
            if (saturatedDilated[index]) saturatedHits++;
        }
        var bboxWidth = maxX - minX + 1;
        var bboxHeight = maxY - minY + 1;
        var bboxArea = bboxWidth * bboxHeight;
        var touchesBorder = minX <= 0 || minY <= 0 || maxX >= width - 1 || maxY >= height - 1;
        var edgeDistance = Math.Min(Math.Min(minX, minY), Math.Min(width - 1 - maxX, height - 1 - maxY));
        var saturatedInBbox = 0;
        for (var y = minY; y <= maxY; y++)
        for (var x = minX; x <= maxX; x++)
            if (saturated[y * width + x]) saturatedInBbox++;
        var hitReflection = options.SaturationThreshold > 0 &&
            (saturatedHits >= area * 0.5 || saturatedInBbox >= bboxArea * 0.3);

        var skeletonPixels = new List<(int X, int Y)>();
        for (var y = minY; y <= maxY; y++)
        for (var x = minX; x <= maxX; x++)
        {
            var index = y * width + x;
            if (labels[index] == label && skeleton[index] != 0) skeletonPixels.Add((x, y));
        }
        var paths = skeletonPixels.Count >= 2
            ? BuildSkeletonPaths(skeletonPixels, skeleton, labels, label, width, height, options, token)
            : [];
        if (paths.Count == 0) paths = [BuildFallbackPath(componentPixels, width)];
        var branchCount = CountSkeletonBranches(skeletonPixels, skeleton, labels, label, width, height);

        var polarity = darkScore > brightScore || darkScore == brightScore && darkCount >= brightCount ? "dark" : "bright";
        var residual = polarity == "dark" ? darkResidual : brightResidual;
        var totalLength = paths.Sum(PolylineLength);
        var measurements = new List<Measurement>();
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (path.Count < 2 || PolylineLength(path) < 0.5) continue;
            var measurement = MeasurePath(path, residual, response, width, height, options, token);
            if (measurement is null) continue;
            measurement.BranchCount = branchCount;
            measurement.StepEdgeRatio = MeasureStepEdgeRatio(measurement.Centerline, originalPixels, width, height, measurement.MeanWidth);
            measurement.Area = totalLength > 1e-9 ? Math.Max(1, area * measurement.Length / totalLength) : area;
            // 线性度使用等效直径归一化，避免滞后阈值掩膜宽度大于半高宽时误伤细划痕。
            var equivalentDiameter = 2 * Math.Sqrt(measurement.Area / Math.PI);
            measurement.Linearity = Math.Clamp(measurement.Length / Math.Max(1, 2 * equivalentDiameter), 0, 1);
            measurement.FillRatio = bboxArea > 0 ? Math.Min(1, area / (double)bboxArea) : 0;
            measurement.Polarity = polarity;
            var inTextureDirection = options.TextureDirectionDeg >= 0 &&
                Math.Abs(AngleDiff180(measurement.OrientationDeg, options.TextureDirectionDeg)) <= options.TextureDirectionToleranceDeg;
            var inCritical = false;
            if (criticalMask is not null)
            {
                var hits = 0; var count = 0;
                foreach (var point in measurement.Centerline)
                {
                    count++;
                    var x = (int)Math.Round(point.X); var y = (int)Math.Round(point.Y);
                    if ((uint)x < (uint)width && (uint)y < (uint)height && criticalMask[y * width + x]) hits++;
                }
                inCritical = count > 0 && hits >= count * 0.5;
            }
            measurement.InCriticalRegion = inCritical;
            measurement.SourceRegion = inCritical ? "critical" : "normal";
            measurement.Classification = Classify(measurement, options, touchesBorder, edgeDistance, hitReflection, inTextureDirection);
            measurement.LengthUncertainty = Math.Max(1.0, 0.01 * measurement.Length + 0.5);
            measurement.WidthUncertainty = Math.Max(0.25, 0.1 * measurement.MeanWidth);
            measurement.PositionUncertainty = 0.5;
            measurement.ContrastUncertainty = Math.Max(0.5, 0.05 * measurement.Contrast);
            measurements.Add(measurement);
        }
        output.AddRange(measurements);
    }

    private static int CountSkeletonBranches(List<(int X, int Y)> skeletonPixels, byte[] skeleton,
        int[] labels, int label, int width, int height)
    {
        if (skeletonPixels.Count < 3) return 0;
        var junctions = new HashSet<int>();
        foreach (var (x, y) in skeletonPixels)
        {
            var degree = 0;
            foreach (var neighbor in SkeletonNeighbors(skeleton, width, height, x, y))
            {
                if (labels[neighbor.Y * width + neighbor.X] == label) degree++;
            }
            if (degree > 2) junctions.Add(y * width + x);
        }
        if (junctions.Count == 0) return 0;

        // 骨架交叉通常占相邻的 2~4 个像素；应按交点簇计数，不能把每个 junction 像素都当成独立分支。
        var visited = new HashSet<int>();
        var branches = 0;
        foreach (var start in junctions)
        {
            if (!visited.Add(start)) continue;
            branches++;
            var queue = new Queue<int>();
            queue.Enqueue(start);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                var cx = current % width; var cy = current / width;
                for (var dy = -1; dy <= 1; dy++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    var nx = cx + dx; var ny = cy + dy;
                    if ((uint)nx >= (uint)width || (uint)ny >= (uint)height) continue;
                    var neighbor = ny * width + nx;
                    if (junctions.Contains(neighbor) && visited.Add(neighbor)) queue.Enqueue(neighbor);
                }
            }
        }
        return branches;
    }

    private static double MeasureStepEdgeRatio(IReadOnlyList<Point> centerline, byte[] originalPixels,
        int width, int height, double meanWidth)
    {
        if (centerline.Count < 2) return 0d;
        var offset = Math.Clamp(meanWidth * 0.75 + 2.0, 2.0, 16.0);
        double sideDiffSum = 0d, ridgeHeightSum = 0d;
        var count = 0;
        var stride = Math.Max(1, centerline.Count / 32);
        for (var i = 0; i < centerline.Count; i += stride)
        {
            var p0 = centerline[Math.Max(0, i - 1)];
            var p1 = centerline[Math.Min(centerline.Count - 1, i + 1)];
            var tx = p1.X - p0.X;
            var ty = p1.Y - p0.Y;
            var len = Math.Sqrt(tx * tx + ty * ty);
            if (len < 1e-6) continue;
            var nx = -ty / len;
            var ny = tx / len;
            var cx = centerline[i].X;
            var cy = centerline[i].Y;
            var lx = (int)Math.Round(cx + nx * offset);
            var ly = (int)Math.Round(cy + ny * offset);
            var rx = (int)Math.Round(cx - nx * offset);
            var ry = (int)Math.Round(cy - ny * offset);
            var mx = (int)Math.Round(cx);
            var my = (int)Math.Round(cy);
            if ((uint)lx >= (uint)width || (uint)ly >= (uint)height ||
                (uint)rx >= (uint)width || (uint)ry >= (uint)height ||
                (uint)mx >= (uint)width || (uint)my >= (uint)height)
                continue;

            double left = originalPixels[ly * width + lx];
            double right = originalPixels[ry * width + rx];
            double center = originalPixels[my * width + mx];
            sideDiffSum += Math.Abs(left - right);
            ridgeHeightSum += Math.Abs(center - 0.5 * (left + right));
            count++;
        }
        if (count == 0) return 0d;
        return (sideDiffSum / count) / Math.Max(1.0, ridgeHeightSum / count);
    }

    private static List<List<(double X, double Y)>> BuildSkeletonPaths(List<(int X, int Y)> pixels, byte[] skeleton,
        int[] labels, int label, int width, int height, Options options, CancellationToken token)
    {
        var pixelSet = new HashSet<int>();
        foreach (var pixel in pixels) pixelSet.Add(pixel.Y * width + pixel.X);
        var adjacency = new Dictionary<int, List<int>>(pixels.Count);
        foreach (var pixel in pixels)
        {
            var index = pixel.Y * width + pixel.X;
            var list = new List<int>(4);
            foreach (var neighbor in SkeletonNeighbors(skeleton, width, height, pixel.X, pixel.Y))
            {
                var neighborIndex = neighbor.Y * width + neighbor.X;
                if (pixelSet.Contains(neighborIndex) && labels[neighborIndex] == label) list.Add(neighborIndex);
            }
            adjacency[index] = list;
        }

        var edges = new List<SkeletonEdge>();
        var visited = new HashSet<long>();
        foreach (var pair in adjacency)
        {
            if (pair.Value.Count == 2) continue;
            foreach (var neighbor in pair.Value)
            {
                if (!visited.Add(EdgeKey(pair.Key, neighbor))) continue;
                var points = new List<(int X, int Y)> { (pair.Key % width, pair.Key / width) };
                var previous = pair.Key; var current = neighbor;
                var safety = 0;
                while (safety++ < adjacency.Count + 2)
                {
                    token.ThrowIfCancellationRequested();
                    points.Add((current % width, current / width));
                    if (adjacency[current].Count != 2) break;
                    var next = adjacency[current][0] == previous ? adjacency[current][1] : adjacency[current][0];
                    if (!visited.Add(EdgeKey(current, next)))
                    {
                        points.Add((next % width, next / width));
                        current = next;
                        break;
                    }
                    previous = current; current = next;
                }
                edges.Add(new SkeletonEdge(pair.Key, current, points));
            }
        }
        // 纯闭环（所有像素度均为 2）
        foreach (var pair in adjacency)
        {
            if (pair.Value.Count != 2) continue;
            if (pair.Value.Any(n => visited.Contains(EdgeKey(pair.Key, n)))) continue;
            var points = new List<(int X, int Y)>();
            var start = pair.Key; var previous = -1; var current = start;
            var safety = 0;
            while (safety++ < adjacency.Count + 2)
            {
                points.Add((current % width, current / width));
                var neighbors = adjacency[current];
                var next = neighbors[0] == previous ? neighbors[1] : neighbors[0];
                if (next == start)
                {
                    visited.Add(EdgeKey(current, next));
                    break;
                }
                if (!visited.Add(EdgeKey(current, next))) break;
                previous = current; current = next;
            }
            if (points.Count >= 2) edges.Add(new SkeletonEdge(start, start, points));
        }
        if (edges.Count == 0) return [];

        // 剪除短毛刺（端点为度 1 且长度不足 MinSpurLengthPx）。
        for (var pass = 0; pass < 4; pass++)
        {
            var degrees = EdgeDegrees(edges);
            var removed = edges.RemoveAll(edge =>
            {
                if (edge.A == edge.B) return false;
                var length = PolylineLengthInt(edge.Points);
                return length < options.MinSpurLengthPx && (degrees.GetValueOrDefault(edge.A) == 1 || degrees.GetValueOrDefault(edge.B) == 1);
            });
            if (removed == 0) break;
        }
        if (edges.Count == 0) return [];

        // 合并度为 2 的节点，拼成连续链。
        for (var pass = 0; pass < edges.Count + 2; pass++)
        {
            var incident = new Dictionary<int, List<int>>();
            for (var i = 0; i < edges.Count; i++)
            {
                AddIncident(incident, edges[i].A, i);
                AddIncident(incident, edges[i].B, i);
            }
            var merged = false;
            foreach (var pair in incident)
            {
                if (pair.Value.Count != 2) continue;
                var first = edges[pair.Value[0]];
                var second = edges[pair.Value[1]];
                if (pair.Value[0] == pair.Value[1] || first.A == first.B || second.A == second.B) continue;
                if (first.B != pair.Key) first = ReverseEdge(first);
                if (second.A != pair.Key) second = ReverseEdge(second);
                if (first.B != pair.Key || second.A != pair.Key) continue;
                var combined = new List<(int X, int Y)>(first.Points);
                combined.AddRange(second.Points.Skip(1));
                edges[pair.Value[0]] = new SkeletonEdge(first.A, second.B, combined);
                edges.RemoveAt(pair.Value[1]);
                merged = true;
                break;
            }
            if (!merged) break;
        }

        // 交叉点（度 >= 3）按方向最接近 180° 的两端配对直通，交叉划痕各自编号。
        var incidentEnds = new Dictionary<int, List<(int Edge, int End)>>();
        for (var i = 0; i < edges.Count; i++)
        {
            AddEnd(incidentEnds, edges[i].A, i, 0);
            AddEnd(incidentEnds, edges[i].B, i, 1);
        }
        var pairedEnds = new Dictionary<(int Edge, int End), (int Edge, int End)>();
        var threshold = Math.Cos(Math.Clamp(180 - options.DirectionToleranceDeg, 0, 180) * Math.PI / 180.0);
        foreach (var pair in incidentEnds)
        {
            if (pair.Value.Count < 3) continue;
            var list = pair.Value.ToList();
            while (list.Count >= 2)
            {
                var bestI = -1; var bestJ = -1; var bestCos = 1.0;
                for (var i = 0; i < list.Count; i++)
                for (var j = i + 1; j < list.Count; j++)
                {
                    var dir1 = EndDirection(edges[list[i].Edge], list[i].End);
                    var dir2 = EndDirection(edges[list[j].Edge], list[j].End);
                    var cos = dir1.X * dir2.X + dir1.Y * dir2.Y;
                    if (cos < bestCos) { bestCos = cos; bestI = i; bestJ = j; }
                }
                if (bestI < 0 || bestCos > threshold) break;
                pairedEnds[list[bestI]] = list[bestJ];
                pairedEnds[list[bestJ]] = list[bestI];
                list.RemoveAt(Math.Max(bestI, bestJ));
                list.RemoveAt(Math.Min(bestI, bestJ));
            }
        }

        // 从每条未配对边出发，沿配对端拼接成完整路径。
        var usedEdges = new HashSet<int>();
        var paths = new List<List<(double X, double Y)>>();
        for (var i = 0; i < edges.Count; i++)
        {
            if (!usedEdges.Add(i)) continue;
            var chain = ToDoublePoints(edges[i].Points, reverse: false);
            // 向 A 端反向延伸：寻找从 A 端接续的边。
            var current = (Edge: i, End: 0);
            var safety = 0;
            while (pairedEnds.TryGetValue(current, out var other) && safety++ < edges.Count)
            {
                if (!usedEdges.Add(other.Edge)) break;
                SegmentForPrepend(chain, edges[other.Edge], other.End);
                current = (other.Edge, other.End == 0 ? 1 : 0);
            }
            // 向 B 端正向延伸
            current = (Edge: i, End: 1);
            safety = 0;
            while (pairedEnds.TryGetValue(current, out var other) && safety++ < edges.Count)
            {
                if (!usedEdges.Add(other.Edge)) break;
                AppendForChain(chain, edges[other.Edge], other.End);
                current = (other.Edge, other.End == 0 ? 1 : 0);
            }
            if (chain.Count >= 2) paths.Add(chain);
        }
        return paths;
    }

    private static void SegmentForPrepend(List<(double X, double Y)> chain, SkeletonEdge edge, int connectedEnd)
    {
        // connectedEnd 是与 current 相接的端点；拼接后链应从远端走向相接端，并跳过重复的相接点。
        var segment = ToDoublePoints(edge.Points, reverse: connectedEnd == 0);
        if (segment.Count <= 1) return;
        chain.InsertRange(0, segment.Take(segment.Count - 1));
    }

    private static void AppendForChain(List<(double X, double Y)> chain, SkeletonEdge edge, int connectedEnd)
    {
        // connectedEnd 是接续上一条链的端点；从相接端走向远端。
        var segment = ToDoublePoints(edge.Points, reverse: connectedEnd == 1);
        if (segment.Count == 0) return;
        chain.AddRange(segment.Skip(1));
    }

    private static long EdgeKey(int a, int b) => a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;

    private static Dictionary<int, int> EdgeDegrees(List<SkeletonEdge> edges)
    {
        var degrees = new Dictionary<int, int>();
        foreach (var edge in edges)
        {
            degrees[edge.A] = degrees.GetValueOrDefault(edge.A) + 1;
            degrees[edge.B] = degrees.GetValueOrDefault(edge.B) + 1;
        }
        return degrees;
    }

    private static void AddIncident(Dictionary<int, List<int>> map, int node, int edge)
    {
        if (!map.TryGetValue(node, out var list)) { list = []; map[node] = list; }
        list.Add(edge);
    }

    private static void AddEnd(Dictionary<int, List<(int Edge, int End)>> map, int node, int edge, int end)
    {
        if (!map.TryGetValue(node, out var list)) { list = []; map[node] = list; }
        list.Add((edge, end));
    }

    private static SkeletonEdge ReverseEdge(SkeletonEdge edge)
    {
        var reversed = new List<(int X, int Y)>(edge.Points);
        reversed.Reverse();
        return new SkeletonEdge(edge.B, edge.A, reversed);
    }

    private static (double X, double Y) EndDirection(SkeletonEdge edge, int end)
    {
        var points = edge.Points;
        var count = points.Count;
        if (count == 0) return (1, 0);
        var index = end == 0 ? 0 : count - 1;
        var step = end == 0 ? 1 : -1;
        var far = index;
        for (var k = 0; k < Math.Min(5, count - 1); k++) far += step;
        var dx = points[far].X - points[index].X;
        var dy = points[far].Y - points[index].Y;
        var norm = Math.Sqrt(dx * dx + dy * dy);
        return norm > 1e-9 ? (dx / norm, dy / norm) : (1, 0);
    }

    private static List<(double X, double Y)> ToDoublePoints(List<(int X, int Y)> points, bool reverse)
    {
        var result = new List<(double X, double Y)>(points.Count);
        if (reverse) for (var i = points.Count - 1; i >= 0; i--) result.Add((points[i].X, points[i].Y));
        else for (var i = 0; i < points.Count; i++) result.Add((points[i].X, points[i].Y));
        return result;
    }

    private static double PolylineLengthInt(List<(int X, int Y)> points)
    {
        double length = 0;
        for (var i = 1; i < points.Count; i++)
        {
            var dx = points[i].X - points[i - 1].X; var dy = points[i].Y - points[i - 1].Y;
            length += Math.Sqrt(dx * dx + dy * dy);
        }
        return length;
    }

    private static double PolylineLength(List<(double X, double Y)> points)
    {
        double length = 0;
        for (var i = 1; i < points.Count; i++)
        {
            var dx = points[i].X - points[i - 1].X; var dy = points[i].Y - points[i - 1].Y;
            length += Math.Sqrt(dx * dx + dy * dy);
        }
        return length;
    }

    private static List<(double X, double Y)> BuildFallbackPath(List<int> pixels, int width)
    {
        double minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        foreach (var index in pixels)
        {
            var x = index % width; var y = index / width;
            minX = Math.Min(minX, x); minY = Math.Min(minY, y); maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y);
        }
        var horizontal = maxX - minX >= maxY - minY;
        return horizontal ? [(minX, (minY + maxY) / 2), (maxX, (minY + maxY) / 2)]
            : [((minX + maxX) / 2, minY), ((minX + maxX) / 2, maxY)];
    }

    private static Measurement? MeasurePath(List<(double X, double Y)> path, float[] residual, float[] response,
        int width, int height, Options options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // 子像素中心线细化：沿法向在响应图上取加权质心，把骨架像素中心拉回峰值位置。
        var refined = new List<(double X, double Y)>(path.Count);
        for (var i = 0; i < path.Count; i++)
        {
            var point = path[i];
            var previous = path[Math.Max(0, i - 1)];
            var next = path[Math.Min(path.Count - 1, i + 1)];
            var tx = next.X - previous.X; var ty = next.Y - previous.Y;
            var norm = Math.Sqrt(tx * tx + ty * ty);
            if (norm < 1e-6) { refined.Add(point); continue; }
            var nx = -ty / norm; var ny = tx / norm;
            var shift = Math.Clamp(WeightedCentroidShift(response, width, height, point.X, point.Y, nx, ny, 1.0), -1.0, 1.0);
            refined.Add((point.X + nx * shift, point.Y + ny * shift));
        }
        var resampled = Resample(refined, 1.0);
        if (resampled.Count < 2) return null;

        var profileWidths = new List<double>(resampled.Count);
        var profileContrast = new List<double>(resampled.Count);
        var maxRadius = Math.Max(4.0, options.MaxScratchWidth * 0.75 + 2.0);
        for (var i = 0; i < resampled.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var point = resampled[i];
            var previous = resampled[Math.Max(0, i - 1)];
            var next = resampled[Math.Min(resampled.Count - 1, i + 1)];
            var tx = next.X - previous.X; var ty = next.Y - previous.Y;
            var norm = Math.Sqrt(tx * tx + ty * ty);
            if (norm < 1e-9) { profileWidths.Add(1); profileContrast.Add(0); continue; }
            var nx = -ty / norm; var ny = tx / norm;
            var (lineWidth, peak) = MeasureNormalWidth(residual, width, height, point.X, point.Y, nx, ny, maxRadius, options);
            profileWidths.Add(lineWidth);
            profileContrast.Add(peak);
        }
        if (profileWidths.Count == 0) return null;

        double length = 0;
        for (var i = 1; i < resampled.Count; i++)
        {
            var dx = resampled[i].X - resampled[i - 1].X; var dy = resampled[i].Y - resampled[i - 1].Y;
            length += Math.Sqrt(dx * dx + dy * dy);
        }
        if (length < 1e-6) return null;
        var meanWidth = profileWidths.Average();
        var maxWidth = profileWidths.Max();
        var widthStd = Math.Sqrt(profileWidths.Sum(w => (w - meanWidth) * (w - meanWidth)) / profileWidths.Count);
        var contrast = profileContrast.Average();

        // 方向：按弧长加权的双角平均，避免 179° 与 1° 相互抵消。
        double cosSum = 0, sinSum = 0, totalWeight = 0;
        var turnTotal = 0.0; var prevAngle = double.NaN;
        for (var i = 1; i < resampled.Count; i++)
        {
            var dx = resampled[i].X - resampled[i - 1].X; var dy = resampled[i].Y - resampled[i - 1].Y;
            var segment = Math.Sqrt(dx * dx + dy * dy);
            if (segment < 1e-9) continue;
            var angle = Math.Atan2(dy, dx);
            cosSum += Math.Cos(2 * angle) * segment;
            sinSum += Math.Sin(2 * angle) * segment;
            totalWeight += segment;
            if (!double.IsNaN(prevAngle))
                turnTotal += Math.Abs(Math.Atan2(Math.Sin(angle - prevAngle), Math.Cos(angle - prevAngle)));
            prevAngle = angle;
        }
        var resultant = totalWeight > 0 ? Math.Sqrt(cosSum * cosSum + sinSum * sinSum) / totalWeight : 0;
        var orientation = totalWeight > 0 ? 0.5 * Math.Atan2(sinSum, cosSum) * 180.0 / Math.PI : 0;
        orientation = ((orientation % 180) + 180) % 180;
        var spread = totalWeight > 0 ? EstimateSpread(resampled, orientation) : 0;
        var directionConfidence = Math.Clamp(resultant, 0, 1);
        var curvature = length > 1e-6 ? turnTotal * 180.0 / Math.PI / length : 0;
        var start = resampled[0]; var end = resampled[^1];
        var center = resampled[resampled.Count / 2];
        var widths = profileWidths.Where(double.IsFinite).ToArray();
        return new Measurement
        {
            StartPoint = new Point(start.X, start.Y),
            EndPoint = new Point(end.X, end.Y),
            CenterPoint = new Point(center.X, center.Y),
            Length = length,
            MeanWidth = meanWidth,
            MaxWidth = maxWidth,
            DepthProxy = contrast,
            OrientationDeg = orientation,
            OrientationSpreadDeg = spread,
            DirectionConfidence = directionConfidence,
            Contrast = contrast,
            Elongation = meanWidth > 1e-9 ? length / meanWidth : length,
            WidthStability = meanWidth > 1e-9 ? Math.Clamp(1 - widthStd / meanWidth, 0, 1) : 0,
            Curvature = curvature,
            WidthProfile = widths,
            Centerline = resampled.Select(p => new Point(p.X, p.Y)).ToArray()
        };
    }

    private static double EstimateSpread(List<(double X, double Y)> points, double orientationDeg)
    {
        double sum = 0; double weight = 0;
        for (var i = 1; i < points.Count; i++)
        {
            var dx = points[i].X - points[i - 1].X; var dy = points[i].Y - points[i - 1].Y;
            var segment = Math.Sqrt(dx * dx + dy * dy);
            if (segment < 1e-9) continue;
            var diff = AngleDiff180(Math.Atan2(dy, dx) * 180.0 / Math.PI, orientationDeg);
            sum += diff * diff * segment;
            weight += segment;
        }
        return weight > 0 ? Math.Sqrt(sum / weight) : 0;
    }

    private static double WeightedCentroidShift(float[] map, int width, int height, double x, double y, double nx, double ny, double radius)
    {
        double weighted = 0, total = 0;
        for (var t = -radius; t <= radius + 1e-9; t += 0.5)
        {
            if (!TrySample(map, width, height, x + nx * t, y + ny * t, out var value) || value <= 0) continue;
            weighted += t * value; total += value;
        }
        return total > 1e-9 ? weighted / total : 0;
    }

    private static (double Width, double Peak) MeasureNormalWidth(float[] residual, int width, int height,
        double x, double y, double nx, double ny, double maxRadius, Options options)
    {
        const double step = 0.5;
        var samples = new List<(double T, double Value)>();
        for (var t = -maxRadius; t <= maxRadius + 1e-9; t += step)
            samples.Add((t, TrySample(residual, width, height, x + nx * t, y + ny * t, out var value) ? value : 0));
        if (samples.Count == 0) return (0.5, 0);
        // 峰值限定在中心附近，避免把邻近平行划痕的响应当成自身宽度。
        var searchRadius = Math.Max(1.5, options.MaxScratchWidth * 0.3);
        var peakIndex = 0; var peakValue = -1.0;
        for (var i = 0; i < samples.Count; i++)
        {
            if (Math.Abs(samples[i].T) > searchRadius) continue;
            if (samples[i].Value > peakValue) { peakValue = samples[i].Value; peakIndex = i; }
        }
        if (peakValue <= 0) return (0.5, 0);
        var half = peakValue * 0.5;
        var left = samples[0].T; var right = samples[^1].T;
        for (var i = peakIndex; i > 0; i--)
        {
            if (samples[i - 1].Value >= half) continue;
            var v0 = samples[i - 1].Value; var v1 = samples[i].Value;
            var frac = Math.Abs(v1 - v0) > 1e-9 ? (half - v0) / (v1 - v0) : 0;
            left = samples[i - 1].T + frac * (samples[i].T - samples[i - 1].T);
            break;
        }
        for (var i = peakIndex; i < samples.Count - 1; i++)
        {
            if (samples[i + 1].Value >= half) continue;
            var v0 = samples[i].Value; var v1 = samples[i + 1].Value;
            var frac = Math.Abs(v1 - v0) > 1e-9 ? (half - v1) / (v0 - v1) : 0;
            right = samples[i + 1].T - (1 - frac) * (samples[i + 1].T - samples[i].T);
            break;
        }
        if (!options.SubpixelWidth)
        {
            var threshold = Math.Max(options.LowThreshold * 0.5, half);
            var count = samples.Count(sample => sample.Value >= threshold);
            return (Math.Min(Math.Max(1.0, count * step), options.MaxScratchWidth * 2), peakValue);
        }
        var measured = right - left;
        if (!double.IsFinite(measured) || measured <= 0) measured = step;
        measured = Math.Clamp(measured, 0.5, Math.Max(1.0, options.MaxScratchWidth * 2));
        return (measured, peakValue);
    }

    private static List<(double X, double Y)> Resample(List<(double X, double Y)> points, double step)
    {
        if (points.Count < 2) return points;
        var cumulative = new double[points.Count];
        for (var i = 1; i < points.Count; i++)
        {
            var dx = points[i].X - points[i - 1].X; var dy = points[i].Y - points[i - 1].Y;
            cumulative[i] = cumulative[i - 1] + Math.Sqrt(dx * dx + dy * dy);
        }
        var total = cumulative[^1];
        if (total < 1e-9) return points;
        var result = new List<(double X, double Y)>();
        var index = 0;
        for (var distance = 0.0; distance <= total + 1e-9; distance += step)
        {
            while (index < points.Count - 2 && cumulative[index + 1] < distance) index++;
            var segment = cumulative[index + 1] - cumulative[index];
            var t = segment > 1e-9 ? Math.Clamp((distance - cumulative[index]) / segment, 0, 1) : 0;
            result.Add((points[index].X + (points[index + 1].X - points[index].X) * t,
                points[index].Y + (points[index + 1].Y - points[index].Y) * t));
        }
        if (result.Count == 0 || result[^1] != points[^1]) result.Add(points[^1]);
        return result;
    }

    private static bool TrySample(float[] map, int width, int height, double x, double y, out double value)
    {
        value = 0;
        if (!double.IsFinite(x) || !double.IsFinite(y)) return false;
        if (x < 0 || y < 0 || x > width - 1 || y > height - 1) return false;
        var x0 = (int)Math.Floor(x); var y0 = (int)Math.Floor(y);
        var x1 = Math.Min(width - 1, x0 + 1); var y1 = Math.Min(height - 1, y0 + 1);
        var fx = x - x0; var fy = y - y0;
        var top = map[y0 * width + x0] * (1 - fx) + map[y0 * width + x1] * fx;
        var bottom = map[y1 * width + x0] * (1 - fx) + map[y1 * width + x1] * fx;
        value = top * (1 - fy) + bottom * fy;
        return true;
    }
}
