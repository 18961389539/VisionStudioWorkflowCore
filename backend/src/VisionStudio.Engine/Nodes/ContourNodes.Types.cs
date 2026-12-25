using System.Text.Json;
using VisionStudio.Algorithms;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 第五批（2026-10-14 精密定位与测量）· 5A 轮廓族：提取 → 筛选 → 属性。
/// 与批次一 measure.blobs（外轮廓 + 面积/圆度筛选一步到位）分工：
///   · contour.extract  只负责"找到轮廓并带层级落地"，不内置业务筛选；
///   · contour.filter   只负责按条件筛选既有轮廓列表（可反复组合）；
///   · contour.properties 只负责计算派生几何属性并转出 DetectionList 供集合/循环节点复用。
/// 共享约定：
///   · 提取/筛选取不到轮廓是正常业务结果（count=0 / found=false），不是执行失败；
///   · contour.properties 例外：它必须选中一条轮廓才能产出几何量，空输入按配置错误显式失败；
///   · 输入图像为空、轮廓端口缺失才是参数/输入错误（InvalidOperationException）；
///   · ROI 既可来自参数也可来自 roi 输入端口（端口优先），供 roi.transform 动态驱动。
/// </summary>
internal static class ContourNodesHelper
{
    /// <summary>ROI 解析：roi 输入端口（第五批新增图形类型）优先于 roi 参数。</summary>
    public static VisionRoi? ResolveRoi(NodeExecutionContext context, NodeDefinition node)
    {
        if (context.TryGetValue("roi", out var value))
            return value.Require<VisionRoi>("roi");
        return node.GetRoi();
    }

    /// <summary>
    /// 二值化：auto=Otsu（前景=亮，invert 时取反），fixed=固定阈值，direct=非零像素即前景。
    /// 返回调用方负责释放的 Mat；converted 记录是否发生了颜色→灰度转换（供 summary）。
    /// </summary>
    public static Mat Binarize(
        Mat source,
        string mode,
        double threshold,
        bool invert,
        out bool autoGray,
        out string effectiveMode,
        CancellationToken cancellationToken = default,
        int adaptiveBlockSize = 15,
        double adaptiveC = 5)
        // 实现已下沉到算法层（BinarizationOps）：模板匹配与轮廓族共用同一份二值化语义。
        => BinarizationOps.Binarize(source, mode, threshold, invert, out autoGray, out effectiveMode, cancellationToken, adaptiveBlockSize, adaptiveC);

    public static IReadOnlyList<VisionContour> ReadContours(NodeExecutionContext context, CancellationToken cancellationToken)
    {
        var contours = context.Require<IReadOnlyList<VisionContour>>("contours");
        if (contours.Count > 10000) throw new InvalidOperationException("Contour list exceeds 10000 contours.");
        var indices = new HashSet<int>();
        long totalPoints = 0;
        foreach (var contour in contours)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (contour?.Points is null) throw new InvalidOperationException("Contour and its points must be non-null.");
            if (contour.Index < 0 || !indices.Add(contour.Index))
                throw new InvalidOperationException("Contour indices must be unique and nonnegative.");
            if (contour.ParentIndex < -1 || contour.ParentIndex == contour.Index)
                throw new InvalidOperationException("Contour parent index must be -1 or another contour's index.");
            if (!double.IsFinite(contour.Area) || contour.Area < 0 || !double.IsFinite(contour.Perimeter) || contour.Perimeter < 0
                || !double.IsFinite(contour.Circularity) || contour.Circularity is < 0 or > 1)
                throw new InvalidOperationException("Contour area/perimeter must be finite and nonnegative; circularity must be in 0..1.");
            if (contour.PointCount != contour.Points.Count)
                throw new InvalidOperationException("Contour PointCount must equal Points.Count.");
            if (!double.IsFinite(contour.Quality) || contour.Quality is < 0 or > 1)
                throw new InvalidOperationException("Contour Quality must be finite in 0..1.");
            var box = contour.BoundingBox;
            var circle = contour.MinEnclosingCircle;
            if (!double.IsFinite(box.X) || !double.IsFinite(box.Y) || !double.IsFinite(box.Width) || box.Width < 0
                || !double.IsFinite(box.Height) || box.Height < 0 || !double.IsFinite(box.AngleDeg)
                || !double.IsFinite(circle.X) || !double.IsFinite(circle.Y) || !double.IsFinite(circle.Radius) || circle.Radius < 0)
                throw new InvalidOperationException("Contour bounding box and enclosing circle must have finite coordinates and nonnegative sizes.");
            totalPoints += contour.Points.Count;
            if (totalPoints > 2_000_000) throw new InvalidOperationException("Contour list exceeds 2000000 points.");
            for (var i = 0; i < contour.Points.Count; i++)
            {
                if ((i & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                var point = contour.Points[i];
                if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
                    throw new InvalidOperationException("Contour point coordinates must be finite.");
            }
        }
        return contours;
    }

    /// <summary>点列均匀抽稀（保留首末点），把超大轮廓限制在 maxPoints 以内，避免图形数据膨胀。</summary>
    public static VisionPoint2D[] Subsample(Point[] points, int maxPoints)
    {
        if (points.Length <= maxPoints) return ToPoints(points);
        var effectiveLength = points.Length > 3 && points[0] == points[^1] ? points.Length - 1 : points.Length;
        if (effectiveLength <= maxPoints)
        {
            var unique = new VisionPoint2D[effectiveLength];
            for (var i = 0; i < effectiveLength; i++)
                unique[i] = new VisionPoint2D(points[i].X, points[i].Y);
            return unique;
        }
        var stride = (effectiveLength - 1) / (double)(maxPoints - 1);
        var result = new VisionPoint2D[maxPoints];
        for (var i = 0; i < maxPoints; i++)
        {
            var index = (int)Math.Round(i * stride);
            result[i] = new VisionPoint2D(points[index].X, points[index].Y);
        }
        return result;
    }

    public static VisionPoint2D[] ToPoints(Point[] points) =>
        Array.ConvertAll(points, p => new VisionPoint2D(p.X, p.Y));

    /// <summary>OpenCV 轮廓 → 图形契约。index 为输出序号；parent=-1 表示外轮廓。</summary>
    public static VisionContour ToContour(
        Point[] points,
        int index,
        int parent,
        bool isHole,
        int maxPoints,
        string? sourceId = null,
        VisionImageSize? sourceImageSize = null,
        string pixelOrSubpixel = ContourPrecision.Pixel,
        double quality = 1.0,
        VisionPoint2D[]? refinedPoints = null,
        CancellationToken cancellationToken = default)
    {
        var sampled = refinedPoints ?? Subsample(points, maxPoints);
        var area = ContourNodeAlgorithms.ContourArea(points, false);
        var perimeter = ContourNodeAlgorithms.ArcLength(points, true);
        var circularity = perimeter > 1e-9 ? Math.Min(1.0, 4 * Math.PI * area / (perimeter * perimeter)) : 0;
        ContourNodeAlgorithms.MinEnclosingCircle(points, out var center, out var radius);
        var rect = ContourNodeAlgorithms.BoundingRect(points);
        var raw = new VisionContour(
            index,
            sampled,
            parent,
            isHole,
            area,
            perimeter,
            circularity,
            new VisionRectangle2D(rect.X, rect.Y, rect.Width, rect.Height),
            new VisionCircle(center.X, center.Y, radius))
        {
            ContourId = string.IsNullOrWhiteSpace(sourceId) ? $"contour-{index}" : $"{sourceId}:contour-{index}",
            ParentId = parent >= 0
                ? (string.IsNullOrWhiteSpace(sourceId) ? $"contour-{parent}" : $"{sourceId}:contour-{parent}")
                : null,
            SourceId = string.IsNullOrWhiteSpace(sourceId) ? "unknown" : sourceId,
            IsClosed = true,
            CoordinateFrame = "image",
            Unit = "px",
            PixelOrSubpixel = pixelOrSubpixel,
            IsOrdered = true,
            Quality = double.IsFinite(quality) ? Math.Clamp(quality, 0d, 1d) : 0d,
            SourceImageSize = sourceImageSize
        };
        return ContourCanonicalizer.Canonicalize(raw, sourceId, pixelOrSubpixel, sourceImageSize, cancellationToken);
    }

    public static VisionRegion BuildDomainRegion(Mat? domainMask, int width, int height, string sourceRegionId, CancellationToken cancellationToken)
    {
        if (domainMask is null)
        {
            var fullRuns = new VisionRegionRun[height];
            for (var r = 0; r < height; r++)
                fullRuns[r] = new VisionRegionRun(r, 0, width - 1);
            return new VisionRegion(width, height, [new VisionRegionComponent(fullRuns)], sourceRegionId: sourceRegionId);
        }

        var runs = new List<VisionRegionRun>();
        for (var r = 0; r < height; r++)
        {
            if ((r & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
            var start = -1;
            for (var c = 0; c < width; c++)
            {
                var on = domainMask.At<byte>(r, c) > 0;
                if (on && start < 0)
                    start = c;
                else if (!on && start >= 0)
                {
                    runs.Add(new VisionRegionRun(r, start, c - 1));
                    start = -1;
                }
            }
            if (start >= 0)
                runs.Add(new VisionRegionRun(r, start, width - 1));
        }

        var components = runs.Count > 0 ? new[] { new VisionRegionComponent(runs) } : Array.Empty<VisionRegionComponent>();
        return new VisionRegion(width, height, components, sourceRegionId: sourceRegionId);
    }

    public static void FindContoursWithConnectivity(
        Mat analysis,
        RetrievalModes retrieval,
        ContourApproximationModes approxMode,
        string connectivity,
        out Point[][] contours,
        out HierarchyIndex[]? hierarchy,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (connectivity == "8")
        {
            if (VisionAlgorithmRuntime.SupportsJLVision)
                FindContoursLegacy(analysis, retrieval, approxMode, out contours, out hierarchy);
            else
                ContourNodeAlgorithms.FindContours(analysis, out contours, out hierarchy, retrieval, approxMode);
            return;
        }

        // 4-connectivity: partition foreground using 4-connected components, then extract contours per component
        // within a 1-px padded bounding box so diagonal foreground pixels never bridge.
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        var numLabels = ContourNodeAlgorithms.ConnectedComponents4WithStats(analysis, labels, stats, centroids);

        var allContours = new List<Point[]>();
        var allHierarchy = new List<HierarchyIndex>();

        for (var label = 1; label < numLabels; label++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bx = stats.At<int>(label, (int)ConnectedComponentsTypes.Left);
            var by = stats.At<int>(label, (int)ConnectedComponentsTypes.Top);
            var bw = stats.At<int>(label, (int)ConnectedComponentsTypes.Width);
            var bh = stats.At<int>(label, (int)ConnectedComponentsTypes.Height);
            if (bw <= 0 || bh <= 0) continue;

            using var compMask = new Mat(bh + 2, bw + 2, MatType.CV_8UC1, Scalar.All(0));
            for (var y = 0; y < bh; y++)
            {
                for (var x = 0; x < bw; x++)
                {
                    if (labels.At<int>(by + y, bx + x) == label)
                        compMask.Set<byte>(y + 1, x + 1, 255);
                }
            }

            Point[][] compContours;
            HierarchyIndex[]? compHierarchy;
            if (VisionAlgorithmRuntime.SupportsJLVision)
                FindContoursLegacy(compMask, retrieval, approxMode, out compContours, out compHierarchy);
            else
                ContourNodeAlgorithms.FindContours(compMask, out compContours, out compHierarchy, retrieval, approxMode);
            var baseOffset = allContours.Count;
            for (var i = 0; i < compContours.Length; i++)
            {
                var pts = compContours[i];
                var shifted = new Point[pts.Length];
                for (var k = 0; k < pts.Length; k++)
                    shifted[k] = new Point(pts[k].X + bx - 1, pts[k].Y + by - 1);
                allContours.Add(shifted);

                if (compHierarchy is not null && i < compHierarchy.Length)
                {
                    var h = compHierarchy[i];
                    allHierarchy.Add(new HierarchyIndex(
                        h.Next >= 0 ? baseOffset + h.Next : -1,
                        h.Previous >= 0 ? baseOffset + h.Previous : -1,
                        h.Child >= 0 ? baseOffset + h.Child : -1,
                        h.Parent >= 0 ? baseOffset + h.Parent : -1));
                }
            }
        }

        contours = allContours.ToArray();
        hierarchy = allHierarchy.Count == allContours.Count ? allHierarchy.ToArray() : null;
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void FindContoursLegacy(
        Mat analysis,
        RetrievalModes retrieval,
        ContourApproximationModes approxMode,
        out Point[][] contours,
        out HierarchyIndex[]? hierarchy)
    {
        JLVisionOperators.FindContours(analysis, out contours, out var legacyHierarchy, retrieval, approxMode);
        hierarchy = legacyHierarchy;
    }

    public static double ComputeContourQuality(Point[] points, Mat gradMag)
    {
        if (points.Length == 0 || gradMag.Empty())
            return 0d;

        var step = Math.Max(1, points.Length / 128);
        double sum = 0d;
        var count = 0;
        var rows = gradMag.Rows;
        var cols = gradMag.Cols;
        for (var i = 0; i < points.Length; i += step)
        {
            var x = Math.Clamp(points[i].X, 0, cols - 1);
            var y = Math.Clamp(points[i].Y, 0, rows - 1);
            sum += gradMag.At<float>(y, x);
            count++;
        }

        if (count == 0) return 0d;
        var meanGrad = sum / count;
        return Math.Clamp(meanGrad / (meanGrad + 32d), 0d, 1d);
    }

    public static VisionPoint2D[] RefineSubpixel(Point[] rawPoints, int maxPoints, Mat gradX, Mat gradY, Mat gradMag)
    {
        var sampled = Subsample(rawPoints, maxPoints);
        var rows = gradMag.Rows;
        var cols = gradMag.Cols;
        var refined = new VisionPoint2D[sampled.Length];
        for (var i = 0; i < sampled.Length; i++)
        {
            var p = sampled[i];
            var ix = Math.Clamp((int)Math.Round(p.X), 1, Math.Max(1, cols - 2));
            var iy = Math.Clamp((int)Math.Round(p.Y), 1, Math.Max(1, rows - 2));
            if (cols < 3 || rows < 3)
            {
                refined[i] = p;
                continue;
            }

            var gx = gradX.At<float>(iy, ix);
            var gy = gradY.At<float>(iy, ix);
            var norm = Math.Sqrt(gx * gx + gy * gy);
            if (norm < 1e-3)
            {
                refined[i] = p;
                continue;
            }

            var nx = gx / norm;
            var ny = gy / norm;
            var m0 = SampleBilinear(gradMag, p.X, p.Y);
            var mPlus = SampleBilinear(gradMag, p.X + nx, p.Y + ny);
            var mMinus = SampleBilinear(gradMag, p.X - nx, p.Y - ny);
            var denom = 2d * (mMinus - 2d * m0 + mPlus);
            var offset = Math.Abs(denom) > 1e-6 ? Math.Clamp((mMinus - mPlus) / denom, -0.5d, 0.5d) : 0d;
            refined[i] = new VisionPoint2D(p.X + offset * nx, p.Y + offset * ny);
        }

        return refined;
    }

    private static double SampleBilinear(Mat mat, double x, double y)
    {
        var cx = Math.Clamp(x, 0d, mat.Cols - 1d);
        var cy = Math.Clamp(y, 0d, mat.Rows - 1d);
        var x0 = (int)Math.Floor(cx);
        var y0 = (int)Math.Floor(cy);
        var x1 = Math.Min(x0 + 1, mat.Cols - 1);
        var y1 = Math.Min(y0 + 1, mat.Rows - 1);
        var fx = cx - x0;
        var fy = cy - y0;
        var v00 = mat.At<float>(y0, x0);
        var v10 = mat.At<float>(y0, x1);
        var v01 = mat.At<float>(y1, x0);
        var v11 = mat.At<float>(y1, x1);
        return (1 - fy) * ((1 - fx) * v00 + fx * v10) + fy * ((1 - fx) * v01 + fx * v11);
    }
}
