using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Algorithms;

// 形状匹配质量指标（2026-12-18）：在场景灰度上预计算梯度/边缘距离场，按候选位姿投影模型轮廓点，
// 计算 edgeCoverage / validEdgePointRatio / gradientConsistency / shapeOverlap / occludedPointRatio /
// backgroundCompetition / localScore。原生引擎与托管 chamfer 采用同一口径。
internal static partial class JLVisionMatching
{
    private sealed class ShapeSceneQualityContext
    {
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required float[] Gx { get; init; }
        public required float[] Gy { get; init; }
        public required float[] Mag { get; init; }
        public required bool[] Edges { get; init; }
        public required float[] Distance { get; init; }
        public required int[] Stamp { get; init; }
        private int _generation;

        public int NextStamp()
        {
            _generation++;
            if (_generation == int.MaxValue)
            {
                Array.Clear(Stamp);
                _generation = 1;
            }
            return _generation;
        }
    }

    private static ShapeSceneQualityContext BuildShapeSceneQualityContext(Mat gray, double minGradient, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var width = gray.Width;
        var height = gray.Height;
        using var gxMat = new Mat();
        using var gyMat = new Mat();
        using var magMat = new Mat();
        Cv2.Sobel(gray, gxMat, MatType.CV_32F, 1, 0, 3);
        Cv2.Sobel(gray, gyMat, MatType.CV_32F, 0, 1, 3);
        Cv2.Magnitude(gxMat, gyMat, magMat);
        gxMat.GetArray(out float[] gx);
        gyMat.GetArray(out float[] gy);
        magMat.GetArray(out float[] mag);
        var total = checked(width * height);
        if (gx.Length < total || gy.Length < total || mag.Length < total)
            throw new InvalidOperationException("Shape quality gradient buffers are smaller than the scene image.");
        var edges = new bool[total];
        var threshold = (float)Math.Max(1e-6, minGradient);
        for (var index = 0; index < total; index++)
            edges[index] = mag[index] >= threshold;
        var distance = new float[total];
        const float inf = 1e6f;
        for (var index = 0; index < total; index++) distance[index] = edges[index] ? 0f : inf;
        var diagonal = MathF.Sqrt(2f);
        for (var y = 0; y < height; y++)
        {
            if ((y & 0x3F) == 0) token.ThrowIfCancellationRequested();
            var row = y * width;
            for (var x = 0; x < width; x++)
            {
                var index = row + x;
                var value = distance[index];
                if (value == 0f) continue;
                if (x > 0) value = Math.Min(value, distance[index - 1] + 1f);
                if (y > 0)
                {
                    value = Math.Min(value, distance[index - width] + 1f);
                    if (x > 0) value = Math.Min(value, distance[index - width - 1] + diagonal);
                    if (x < width - 1) value = Math.Min(value, distance[index - width + 1] + diagonal);
                }
                distance[index] = value;
            }
        }
        for (var y = height - 1; y >= 0; y--)
        {
            if ((y & 0x3F) == 0) token.ThrowIfCancellationRequested();
            var row = y * width;
            for (var x = width - 1; x >= 0; x--)
            {
                var index = row + x;
                var value = distance[index];
                if (value == 0f) continue;
                if (x < width - 1) value = Math.Min(value, distance[index + 1] + 1f);
                if (y < height - 1)
                {
                    value = Math.Min(value, distance[index + width] + 1f);
                    if (x < width - 1) value = Math.Min(value, distance[index + width + 1] + diagonal);
                    if (x > 0) value = Math.Min(value, distance[index + width - 1] + diagonal);
                }
                distance[index] = value;
            }
        }
        return new ShapeSceneQualityContext
        {
            Width = width,
            Height = height,
            Gx = gx,
            Gy = gy,
            Mag = mag,
            Edges = edges,
            Distance = distance,
            Stamp = new int[total]
        };
    }

    private static ShapeQualityReference BuildShapeQualityReference(JlShapeModel model, CancellationToken token)
    {
        var sampled = new List<ShapeModelPoint>();
        var raw = new List<List<ShapeModelPoint>>();
        var total = 0;
        using var contours = model.GetShapeModelContours(1);
        var contourCount = contours.CountObj();
        for (var contourIndex = 1; contourIndex <= contourCount; contourIndex++)
        {
            token.ThrowIfCancellationRequested();
            using var selected = contours.SelectObj(contourIndex);
            selected.GetContourXld(out var rows, out var cols);
            using (rows)
            using (cols)
            {
                var count = rows.Length;
                if (count == 0) continue;
                var xs = new double[count];
                var ys = new double[count];
                for (var index = 0; index < count; index++)
                {
                    xs[index] = cols[index].D;
                    ys[index] = rows[index].D;
                }
                var points = new List<ShapeModelPoint>(count);
                for (var index = 0; index < count; index++)
                {
                    var previous = count > 1 ? (index == 0 ? count - 1 : index - 1) : index;
                    var next = count > 1 ? (index == count - 1 ? 0 : index + 1) : index;
                    var tx = xs[next] - xs[previous];
                    var ty = ys[next] - ys[previous];
                    var length = Math.Sqrt(tx * tx + ty * ty);
                    var hasNormal = length > 1e-9;
                    var nx = hasNormal ? -ty / length : 0d;
                    var ny = hasNormal ? tx / length : 0d;
                    points.Add(new ShapeModelPoint(xs[index], ys[index], nx, ny, hasNormal));
                }
                raw.Add(points);
                total += count;
            }
        }
        if (total == 0) return new ShapeQualityReference([], 0);
        const int maxSamples = 512;
        var stride = Math.Max(1, (int)Math.Ceiling(total / (double)maxSamples));
        var globalIndex = 0;
        foreach (var contour in raw)
        {
            foreach (var point in contour)
            {
                if (globalIndex % stride == 0) sampled.Add(point);
                globalIndex++;
            }
        }
        return new ShapeQualityReference(sampled.ToArray(), sampled.Count);
    }

    private static ShapeQualityMetrics EvaluateShapeQuality(
        ShapeSceneQualityContext context,
        ShapeQualityReference reference,
        double poseX,
        double poseY,
        double angle,
        double scaleX,
        double scaleY,
        double tolerancePx,
        double minGradient,
        string polarityMode,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var points = reference.Points;
        if (points.Length == 0)
            return new ShapeQualityMetrics(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        var width = context.Width;
        var height = context.Height;
        var tolerance = Math.Max(0.1, tolerancePx);
        var gradientThreshold = Math.Max(1e-6, minGradient);
        var cos = Math.Cos(angle);
        var sin = Math.Sin(angle);
        var safeScaleX = Math.Max(1e-6, Math.Abs(scaleX));
        var safeScaleY = Math.Max(1e-6, Math.Abs(scaleY));
        var projectedX = new double[points.Length];
        var projectedY = new double[points.Length];
        double covered = 0, validEdge = 0, orientationSum = 0, orientationCount = 0;
        double overlap = 0, localSum = 0, distanceSum = 0, polarityOk = 0, polarityChecked = 0;
        for (var index = 0; index < points.Length; index++)
        {
            if ((index & 0x3F) == 0) token.ThrowIfCancellationRequested();
            var point = points[index];
            var px = poseX + cos * safeScaleX * point.X + sin * safeScaleY * point.Y;
            var py = poseY - sin * safeScaleX * point.X + cos * safeScaleY * point.Y;
            projectedX[index] = px;
            projectedY[index] = py;
            var xi = (int)Math.Round(px);
            var yi = (int)Math.Round(py);
            if ((uint)xi >= (uint)width || (uint)yi >= (uint)height) continue;
            var offset = yi * width + xi;
            var distance = context.Distance[offset];
            var isCovered = distance <= tolerance;
            var proximity = isCovered ? Math.Clamp(1d - distance / tolerance, 0, 1) : 0d;
            if (isCovered)
            {
                covered++;
                distanceSum += distance;
            }
            var gradientMagnitude = context.Mag[offset];
            var hasGradient = gradientMagnitude >= gradientThreshold;
            if (isCovered && hasGradient) validEdge++;
            var orientation = 0.5;
            if (isCovered && hasGradient && point.HasNormal && gradientMagnitude > 1e-6)
            {
                var nx = cos * point.Nx / safeScaleX + sin * point.Ny / safeScaleY;
                var ny = -sin * point.Nx / safeScaleX + cos * point.Ny / safeScaleY;
                var normalLength = Math.Sqrt(nx * nx + ny * ny);
                if (normalLength > 1e-9)
                {
                    nx /= normalLength;
                    ny /= normalLength;
                    var dot = (nx * context.Gx[offset] + ny * context.Gy[offset]) / gradientMagnitude;
                    var absDot = Math.Abs(dot);
                    orientation = absDot;
                    orientationSum += absDot;
                    orientationCount++;
                    if (absDot >= 0.5) overlap++;
                    polarityChecked++;
                    var polarityMatched = polarityMode switch
                    {
                        "negative" => dot <= -0.5,
                        "bidirectional" or "local" => absDot >= 0.5,
                        _ => dot >= 0.5
                    };
                    if (polarityMatched) polarityOk++;
                }
            }
            else if (isCovered && hasGradient)
            {
                overlap++;
            }
            localSum += proximity * (0.5 + 0.5 * orientation);
        }
        var count = points.Length;
        var edgeCoverage = covered / count;
        var validEdgePointRatio = validEdge / count;
        var gradientConsistency = orientationCount > 0 ? orientationSum / orientationCount : 0d;
        var shapeOverlap = overlap / count;
        var occludedPointRatio = Math.Clamp(1d - edgeCoverage, 0, 1);
        var localScore = localSum / count;
        var polarityMatchFraction = polarityChecked > 0 ? polarityOk / polarityChecked : 1d;
        var meanDistance = covered > 0 ? distanceSum / covered : tolerance * 4;
        var distanceScore = Math.Exp(-meanDistance / Math.Max(0.1, tolerance)) * edgeCoverage;

        // 背景竞争：匹配框附近（模型点外扩 1.5×容差）的场景边缘中，无法被模型轮廓解释的比例。
        var explanationTolerance = tolerance * 1.5;
        var stamp = context.NextStamp();
        var stampRadius = (int)Math.Ceiling(explanationTolerance);
        var stampRadiusSquared = explanationTolerance * explanationTolerance;
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        for (var index = 0; index < count; index++)
        {
            var px = projectedX[index];
            var py = projectedY[index];
            if (px < minX) minX = px;
            if (px > maxX) maxX = px;
            if (py < minY) minY = py;
            if (py > maxY) maxY = py;
            var cx = (int)Math.Round(px);
            var cy = (int)Math.Round(py);
            if (cx < -stampRadius || cy < -stampRadius || cx > width + stampRadius || cy > height + stampRadius) continue;
            var y0 = Math.Max(0, cy - stampRadius);
            var y1 = Math.Min(height - 1, cy + stampRadius);
            var x0 = Math.Max(0, cx - stampRadius);
            var x1 = Math.Min(width - 1, cx + stampRadius);
            for (var y = y0; y <= y1; y++)
            {
                var dy = y - cy;
                for (var x = x0; x <= x1; x++)
                {
                    var dx = x - cx;
                    if (dx * dx + dy * dy <= stampRadiusSquared)
                        context.Stamp[y * width + x] = stamp;
                }
            }
        }
        var backgroundCompetition = 0d;
        if (double.IsFinite(minX) && double.IsFinite(minY))
        {
            var boxX0 = Math.Clamp((int)Math.Floor(minX - explanationTolerance), 0, width);
            var boxY0 = Math.Clamp((int)Math.Floor(minY - explanationTolerance), 0, height);
            var boxX1 = Math.Clamp((int)Math.Ceiling(maxX + explanationTolerance) + 1, 0, width);
            var boxY1 = Math.Clamp((int)Math.Ceiling(maxY + explanationTolerance) + 1, 0, height);
            var edgeCount = 0;
            var explained = 0;
            for (var y = boxY0; y < boxY1; y++)
            {
                var row = y * width;
                for (var x = boxX0; x < boxX1; x++)
                {
                    var offset = row + x;
                    if (!context.Edges[offset]) continue;
                    edgeCount++;
                    if (context.Stamp[offset] == stamp) explained++;
                }
            }
            if (edgeCount > 0) backgroundCompetition = Math.Clamp((edgeCount - explained) / (double)edgeCount, 0, 1);
        }
        return new ShapeQualityMetrics(edgeCoverage, validEdgePointRatio, gradientConsistency, shapeOverlap,
            occludedPointRatio, backgroundCompetition, localScore, polarityMatchFraction, meanDistance,
            edgeCoverage, distanceScore);
    }
}
