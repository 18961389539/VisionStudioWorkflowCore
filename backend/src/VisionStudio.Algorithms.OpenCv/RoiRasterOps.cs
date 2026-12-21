using System.Runtime.InteropServices;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Imaging;

namespace VisionStudio.Algorithms;

internal readonly record struct RoiInterval(double Start, double End, bool IncludeStart, bool IncludeEnd);

internal sealed class RoiRasterResult : IDisposable
{
    public Mat Mask { get; }
    public long EffectiveArea { get; }
    public long RawInsideArea { get; }
    public long RasterizedArea { get; }
    public long ClippedArea { get; }
    public double ClippedRatio => RasterizedArea > 0 ? (double)ClippedArea / RasterizedArea : 0d;
    public void Dispose() => Mask.Dispose();

    public RoiRasterResult(Mat mask, long effectiveArea, long rawInsideArea, long rasterizedArea, long clippedArea)
    {
        Mask = mask; EffectiveArea = effectiveArea; RawInsideArea = rawInsideArea;
        RasterizedArea = rasterizedArea; ClippedArea = clippedArea;
    }
}

/// <summary>
/// region.fromRoi 的栅格化内核：支持矩形、旋转矩形、圆、圆环、多边形与画笔；支持旋转角、
/// 像素中心/像素角点坐标系、包含/排除操作的画笔序列、有效区域面积与被裁剪面积统计。
/// 全部 OpenCV/像素操作留在算法层，节点只做参数与输出装配。
/// </summary>
internal static class RoiRasterOps
{
    public const string ImagePixelCenter = "imagePixelCenter";
    public const string ImagePixelCorner = "imagePixelCorner";
    public const string PixelCenterRule = "image-pixel-center-v1";
    public const string InputCornerRule = "image-pixel-corner-v1";

    public static int CountNonZero(Mat mask) => Cv2.CountNonZero(mask);

    public static RoiRasterResult Rasterize(
        VisionRoi roi, int width, int height, string coordinateSystem, double rotationOverrideDeg,
        bool invert, CancellationToken token)
    {
        if (roi is null) throw new ArgumentNullException(nameof(roi));
        if (width < 1 || height < 1) throw new InvalidOperationException("ROI canvas dimensions must be positive.");
        if (coordinateSystem is not (ImagePixelCenter or ImagePixelCorner))
            throw new InvalidOperationException("region.fromRoi roiCoordinateSystem must be imagePixelCenter or imagePixelCorner.");
        var effectiveRotation = EffectiveRotation(roi, rotationOverrideDeg);
        var offset = coordinateSystem == ImagePixelCorner ? 0.5 : 0d;

        if (roi.Type == VisionRoiType.Brush)
        {
            var mask = BuildBrushMask(roi, width, height, offset, effectiveRotation, token);
            try
            {
                var rawInside = Cv2.CountNonZero(mask);
                if (invert) Cv2.BitwiseNot(mask, mask);
                var effective = invert ? checked((long)width * height - rawInside) : rawInside;
                return new RoiRasterResult(mask, effective, rawInside, rawInside, 0);
            }
            catch { mask.Dispose(); throw; }
        }

        var total = new long[1];
        var inside = new long[1];
        var finalMask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        try
        {
            ScanGeometry(roi, width, height, offset, effectiveRotation, token, finalMask, countOnly: false, total, inside);
            var rawInside = inside[0];
            var rasterized = total[0];
            if (invert) Cv2.BitwiseNot(finalMask, finalMask);
            var effective = invert ? checked((long)width * height - rawInside) : rawInside;
            return new RoiRasterResult(finalMask, effective, rawInside, rasterized, Math.Max(0, rasterized - rawInside));
        }
        catch
        {
            finalMask.Dispose();
            throw;
        }
    }

    /// <summary>计算形状在未裁剪状态下的像素数（用于旧版原生路径的 clippedArea 统计）。</summary>
    public static long CountShapePixels(VisionRoi roi, string coordinateSystem, double rotationOverrideDeg, CancellationToken token)
    {
        if (roi.Type == VisionRoiType.Brush) return 0;
        if (coordinateSystem is not (ImagePixelCenter or ImagePixelCorner))
            throw new InvalidOperationException("region.fromRoi roiCoordinateSystem must be imagePixelCenter or imagePixelCorner.");
        var offset = coordinateSystem == ImagePixelCorner ? 0.5 : 0d;
        var total = new long[1];
        var inside = new long[1];
        ScanGeometry(roi, 0, 0, offset, EffectiveRotation(roi, rotationOverrideDeg), token,
            null, countOnly: true, total, inside);
        return total[0];
    }

    public static double EffectiveRotation(VisionRoi roi, double rotationOverrideDeg)
    {
        var value = Math.Abs(rotationOverrideDeg) > 1e-12 ? rotationOverrideDeg : (roi.RotationDeg == 0 ? 0 : roi.RotationDeg);
        if (!double.IsFinite(value) || value is < -3600 or > 3600)
            throw new InvalidOperationException("ROI rotationDeg must be finite within -3600..3600.");
        return value;
    }

    private static Mat BuildBrushMask(VisionRoi roi, int width, int height, double offset, double rotationDeg, CancellationToken token)
    {
        var strokes = roi.Strokes ?? [];
        if (strokes.Count == 0) return new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        IReadOnlyList<VisionRoiBrushStroke> effective = strokes;
        if (Math.Abs(rotationDeg) > 1e-12 || Math.Abs(offset) > 1e-12)
        {
            var points = strokes.Where(s => s.Points is not null).SelectMany(s => s.Points!).ToArray();
            if (points.Length > 0)
            {
                var cx = (points.Min(p => p.X) + points.Max(p => p.X)) / 2d;
                var cy = (points.Min(p => p.Y) + points.Max(p => p.Y)) / 2d;
                var transformed = new VisionRoiBrushStroke[strokes.Count];
                for (var i = 0; i < strokes.Count; i++)
                {
                    var stroke = strokes[i];
                    var rotated = new VisionRoiPoint[stroke.Points?.Count ?? 0];
                    for (var j = 0; j < rotated.Length; j++)
                    {
                        var p = stroke.Points![j];
                        var r = Rotate(p.X, p.Y, cx, cy, rotationDeg);
                        rotated[j] = new VisionRoiPoint(r.X - offset, r.Y - offset);
                    }
                    transformed[i] = new VisionRoiBrushStroke(stroke.Mode, stroke.Width, rotated);
                }
                effective = transformed;
            }
        }
        var mask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        try
        {
            VisionRoiOpenCvExtensions.DrawBrushStrokes(mask, effective, 0, 0, token);
            return mask;
        }
        catch { mask.Dispose(); throw; }
    }

    private static void ScanGeometry(
        VisionRoi roi, int width, int height, double offset, double rotationDeg, CancellationToken token,
        Mat? mask, bool countOnly, long[] total, long[] inside)
    {
        token.ThrowIfCancellationRequested();
        VisionRoiPoint[]? polygon = null;
        double minX, minY, maxX, maxY;
        double circleCx = 0, circleCy = 0, circleRadius = 0, innerRadius = 0;
        bool isRing = roi.Type == VisionRoiType.Ring;
        bool isCircle = roi.Type == VisionRoiType.Circle || isRing;
        bool isAxisAlignedRect = roi.Type == VisionRoiType.Rectangle && Math.Abs(rotationDeg) <= 1e-12;
        double rectX = 0, rectY = 0, rectW = 0, rectH = 0;

        if (roi.Type == VisionRoiType.Rectangle && Math.Abs(rotationDeg) > 1e-12)
        {
            var x = roi.X ?? 0; var y = roi.Y ?? 0; var w = roi.Width ?? 0; var h = roi.Height ?? 0;
            CheckRect(x, y, w, h);
            polygon = RectangleCorners(x + w / 2, y + h / 2, w, h, rotationDeg);
            minX = polygon.Min(p => p.X); maxX = polygon.Max(p => p.X);
            minY = polygon.Min(p => p.Y); maxY = polygon.Max(p => p.Y);
        }
        else if (roi.Type == VisionRoiType.RotatedRectangle)
        {
            var cx = roi.X ?? 0; var cy = roi.Y ?? 0; var w = roi.Width ?? 0; var h = roi.Height ?? 0;
            if (!double.IsFinite(cx) || !double.IsFinite(cy) || !double.IsFinite(w) || !double.IsFinite(h) || w < 0 || h < 0)
                throw new InvalidOperationException("ROI rotated rectangle requires finite center and non-negative width/height.");
            CheckCooord(cx); CheckCooord(cy); CheckCooord(w); CheckCooord(h);
            polygon = w <= 0 || h <= 0 ? [] : RectangleCorners(cx, cy, w, h, rotationDeg);
            minX = polygon.Length == 0 ? 0 : polygon.Min(p => p.X);
            maxX = polygon.Length == 0 ? 0 : polygon.Max(p => p.X);
            minY = polygon.Length == 0 ? 0 : polygon.Min(p => p.Y);
            maxY = polygon.Length == 0 ? 0 : polygon.Max(p => p.Y);
        }
        else if (roi.Type == VisionRoiType.Rectangle)
        {
            rectX = roi.X ?? 0; rectY = roi.Y ?? 0; rectW = roi.Width ?? 0; rectH = roi.Height ?? 0;
            CheckRect(rectX, rectY, rectW, rectH);
            minX = rectX; maxX = rectX + rectW; minY = rectY; maxY = rectY + rectH;
        }
        else if (roi.Type == VisionRoiType.Polygon)
        {
            var points = roi.Points ?? [];
            if (points.Count is < 3 or > 1000)
                throw new InvalidOperationException("ROI polygon requires 3..1000 points.");
            var copy = new VisionRoiPoint[points.Count];
            double sumX = 0, sumY = 0;
            for (var i = 0; i < points.Count; i++)
            {
                var p = points[i] ?? throw new InvalidOperationException("ROI polygon points must be finite.");
                CheckCooord(p.X); CheckCooord(p.Y);
                copy[i] = p; sumX += p.X; sumY += p.Y;
            }
            if (Math.Abs(rotationDeg) > 1e-12)
            {
                var cx = sumX / points.Count; var cy = sumY / points.Count;
                for (var i = 0; i < copy.Length; i++)
                    copy[i] = Rotate(copy[i].X, copy[i].Y, cx, cy, rotationDeg);
            }
            polygon = copy;
            minX = polygon.Min(p => p.X); maxX = polygon.Max(p => p.X);
            minY = polygon.Min(p => p.Y); maxY = polygon.Max(p => p.Y);
        }
        else if (isCircle)
        {
            circleCx = roi.X ?? 0; circleCy = roi.Y ?? 0; circleRadius = roi.Radius ?? 0;
            CheckCooord(circleCx); CheckCooord(circleCy); CheckCooord(circleRadius);
            if (circleRadius < 0) throw new InvalidOperationException("ROI radius must be non-negative.");
            if (isRing)
            {
                innerRadius = roi.InnerRadius ?? 0;
                CheckCooord(innerRadius);
                if (circleRadius > 0 && (innerRadius < 0 || innerRadius >= circleRadius))
                    throw new InvalidOperationException("ROI ring requires 0 <= innerRadius < radius.");
                if (circleRadius == 0 && innerRadius != 0)
                    throw new InvalidOperationException("ROI ring requires 0 <= innerRadius < radius.");
            }
            if (circleRadius <= 0) return;
            minX = circleCx - circleRadius; maxX = circleCx + circleRadius;
            minY = circleCy - circleRadius; maxY = circleCy + circleRadius;
        }
        else
        {
            throw new InvalidOperationException($"Unsupported ROI shape '{roi.Type}'.");
        }

        if (roi.Type == VisionRoiType.Rectangle && Math.Abs(rotationDeg) <= 1e-12 && (rectW <= 0 || rectH <= 0)) return;
        if (roi.Type == VisionRoiType.RotatedRectangle && polygon is { Length: 0 }) return;
        if (polygon is { Length: > 0 } && (maxX <= minX && maxY <= minY)) return;

        var rowStart = (int)Math.Floor(minY - offset) - 1;
        var rowEnd = (int)Math.Ceiling(maxY - offset) + 1;
        var rowBuffer = mask is null ? null : new byte[width];
        var intervals = new List<RoiInterval>(4);
        var canvasRowStart = mask is null ? 0 : Math.Max(0, rowStart);
        var canvasRowEnd = mask is null ? -1 : Math.Min(height - 1, rowEnd);
        for (var row = rowStart; row <= rowEnd; row++)
        {
            if ((row & 255) == 0) token.ThrowIfCancellationRequested();
            var sy = row + offset;
            intervals.Clear();
            if (isAxisAlignedRect)
            {
                if (sy >= rectY && sy < rectY + rectH)
                    intervals.Add(new RoiInterval(rectX, rectX + rectW, true, false));
            }
            else if (isCircle)
            {
                var dy = sy - circleCy;
                if (Math.Abs(dy) <= circleRadius && circleRadius > 0)
                {
                    var dx = Math.Sqrt(Math.Max(0, circleRadius * circleRadius - dy * dy));
                    intervals.Add(new RoiInterval(circleCx - dx, circleCx + dx, true, true));
                }
            }
            else if (polygon is { Length: > 0 })
            {
                PolygonIntervals(polygon, sy, intervals);
            }

            if (!isRing)
            {
                var rowTotal = 0L;
                var rowInside = 0L;
                foreach (var interval in intervals)
                {
                    var (first, last) = Columns(interval, offset);
                    if (last < first) continue;
                    rowTotal += last - first + 1L;
                    if (mask is not null && row >= 0 && row < height)
                    {
                        var clipFirst = Math.Max(0, first);
                        var clipLast = Math.Min(width - 1, last);
                        if (clipLast >= clipFirst)
                        {
                            for (var c = clipFirst; c <= clipLast; c++) rowBuffer![c] = 255;
                            rowInside += clipLast - clipFirst + 1L;
                        }
                    }
                    else if (row >= 0 && row < height)
                    {
                        var clipFirst = Math.Max(0, first);
                        var clipLast = Math.Min(width - 1, last);
                        if (clipLast >= clipFirst) rowInside += clipLast - clipFirst + 1L;
                    }
                }
                total[0] += rowTotal;
                inside[0] += rowInside;
            }
            else
            {
                var outerTotal = 0L; var outerInside = 0L;
                foreach (var interval in intervals)
                {
                    var (first, last) = Columns(interval, offset);
                    if (last < first) continue;
                    outerTotal += last - first + 1L;
                    var clipFirst = Math.Max(0, first);
                    var clipLast = Math.Min(width - 1, last);
                    if (row >= 0 && row < height && clipLast >= clipFirst)
                    {
                        if (mask is not null)
                            for (var c = clipFirst; c <= clipLast; c++) rowBuffer![c] = 255;
                        outerInside += clipLast - clipFirst + 1L;
                    }
                }
                var innerTotal = 0L; var innerInside = 0L;
                if (innerRadius > 0)
                {
                    var dy = sy - circleCy;
                    if (Math.Abs(dy) <= innerRadius)
                    {
                        var dx = Math.Sqrt(Math.Max(0, innerRadius * innerRadius - dy * dy));
                        var inner = new RoiInterval(circleCx - dx, circleCx + dx, true, true);
                        var (first, last) = Columns(inner, offset);
                        if (last >= first)
                        {
                            innerTotal = last - first + 1L;
                            var clipFirst = Math.Max(0, first);
                            var clipLast = Math.Min(width - 1, last);
                            if (row >= 0 && row < height && clipLast >= clipFirst)
                            {
                                if (mask is not null)
                                    for (var c = clipFirst; c <= clipLast; c++) rowBuffer![c] = 0;
                                innerInside = clipLast - clipFirst + 1L;
                            }
                        }
                    }
                }
                total[0] += outerTotal - innerTotal;
                inside[0] += outerInside - innerInside;
            }

            if (mask is not null && row >= canvasRowStart && row <= canvasRowEnd)
                Marshal.Copy(rowBuffer!, 0, mask.Ptr(row), width);
            if (mask is not null && rowBuffer is not null && !isRing)
                Array.Clear(rowBuffer, 0, rowBuffer.Length);
            if (mask is not null && rowBuffer is not null && isRing)
                Array.Clear(rowBuffer, 0, rowBuffer.Length);
        }
    }

    private static VisionRoiPoint[] RectangleCorners(double cx, double cy, double width, double height, double rotationDeg)
    {
        var hw = width / 2d; var hh = height / 2d;
        var corners = new[]
        {
            new VisionRoiPoint(cx - hw, cy - hh), new VisionRoiPoint(cx + hw, cy - hh),
            new VisionRoiPoint(cx + hw, cy + hh), new VisionRoiPoint(cx - hw, cy + hh)
        };
        if (Math.Abs(rotationDeg) <= 1e-12) return corners;
        for (var i = 0; i < corners.Length; i++)
            corners[i] = Rotate(corners[i].X, corners[i].Y, cx, cy, rotationDeg);
        return corners;
    }

    private static void PolygonIntervals(VisionRoiPoint[] points, double sy, List<RoiInterval> intervals)
    {
        var xs = new List<double>(4);
        for (var i = 0; i < points.Length; i++)
        {
            var a = points[i]; var b = points[(i + 1) % points.Length];
            if ((a.Y <= sy && b.Y > sy) || (b.Y <= sy && a.Y > sy))
            {
                var t = (sy - a.Y) / (b.Y - a.Y);
                xs.Add(a.X + t * (b.X - a.X));
            }
        }
        xs.Sort();
        for (var i = 0; i + 1 < xs.Count; i += 2)
            intervals.Add(new RoiInterval(xs[i], xs[i + 1], true, true));
    }

    private static (int First, int Last) Columns(RoiInterval interval, double offset)
    {
        const double eps = 1e-9;
        var first = interval.IncludeStart
            ? (int)Math.Ceiling(interval.Start - offset - eps)
            : (int)Math.Floor(interval.Start - offset + eps) + 1;
        var last = interval.IncludeEnd
            ? (int)Math.Floor(interval.End - offset + eps)
            : (int)Math.Ceiling(interval.End - offset - eps) - 1;
        return (first, last);
    }

    private static VisionRoiPoint Rotate(double x, double y, double cx, double cy, double rotationDeg)
    {
        var rad = rotationDeg * Math.PI / 180d;
        var cos = Math.Cos(rad); var sin = Math.Sin(rad);
        var dx = x - cx; var dy = y - cy;
        return new VisionRoiPoint(cx + dx * cos - dy * sin, cy + dx * sin + dy * cos);
    }

    private static void CheckCooord(double value)
    {
        if (!double.IsFinite(value) || Math.Abs(value) > 32768)
            throw new InvalidOperationException("ROI coordinates and sizes must be finite within +/-32768.");
    }

    private static void CheckRect(double x, double y, double w, double h)
    {
        CheckCooord(x); CheckCooord(y); CheckCooord(w); CheckCooord(h);
        if (w < 0 || h < 0) throw new InvalidOperationException("ROI rectangle dimensions must be non-negative.");
    }
}
