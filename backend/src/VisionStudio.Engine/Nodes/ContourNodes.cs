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
        var area = JLVisionOperators.ContourArea(points);
        var perimeter = JLVisionOperators.ArcLength(points, closed: true);
        var circularity = perimeter > 1e-9 ? Math.Min(1.0, 4 * Math.PI * area / (perimeter * perimeter)) : 0;
        JLVisionOperators.MinEnclosingCircle(points, out var center, out var radius);
        var rect = JLVisionOperators.BoundingRect(points);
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
        if (connectivity == "8")
        {
            JLVisionOperators.FindContours(analysis, out contours, out hierarchy, retrieval, approxMode);
            return;
        }

        // 4-connectivity: partition foreground using 4-connected components, then extract contours per component
        // within a 1-px padded bounding box so diagonal foreground pixels never bridge.
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        var numLabels = Cv2.ConnectedComponentsWithStats(analysis, labels, stats, centroids, PixelConnectivity.Connectivity4, MatType.CV_32S);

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

            JLVisionOperators.FindContours(compMask, out var compContours, out var compHierarchy, retrieval, approxMode);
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

/// <summary>
/// 5A-1 · contour.extract：从图像提取轮廓（外轮廓 / 含孔洞全部 / 仅孔洞）。
/// 输出 contours（带 ParentIndex 层级）、count、found；无轮廓时 found=false。
/// </summary>
public sealed class ContourExtractNode : IVisionNodeExecutor
{
    public string Type => "contour.extract";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var sourceImage = context.RequireImage("image");
        if (sourceImage.Mat.Empty())
            throw new InvalidOperationException("Contour extraction requires a non-empty image.");

        var mode = node.GetString("mode", "external").Trim().ToLowerInvariant();
        if (mode is not ("external" or "all" or "ccomp" or "tree" or "holes" or "hole"))
            throw new InvalidOperationException("contour.extract retrieval must be external, all, tree or holes.");
        var connectivity = node.GetString("connectivity", "8").Trim();
        if (connectivity is not ("8" or "4"))
            throw new InvalidOperationException("contour.extract connectivity must be 4 or 8.");
        var approximation = node.GetString("approximation", "simple").Trim();
        var approxMode = approximation switch
        {
            "simple" => ContourApproximationModes.ApproxSimple,
            "none" => ContourApproximationModes.ApproxNone,
            "tc89L1" => ContourApproximationModes.ApproxTC89L1,
            "tc89Kcos" => ContourApproximationModes.ApproxTC89KCOS,
            _ => throw new InvalidOperationException("contour.extract approximation must be simple, none, tc89L1 or tc89Kcos.")
        };
        var binarize = node.GetString("binarize", "auto").Trim().ToLowerInvariant();
        var threshold = binarize == "fixed" ? node.GetDouble("threshold", 128) : 0;
        var adaptiveBlockSize = binarize == "adaptive" ? node.GetInt("adaptiveBlockSize", 15) : 15;
        var adaptiveC = binarize == "adaptive" ? node.GetDouble("adaptiveC", 5) : 5;
        var invert = node.GetBool("invert", false);
        var subpixel = node.GetBool("subpixel", false);
        var minArea = node.GetDouble("minArea", 0);
        if (!double.IsFinite(minArea) || minArea < 0)
            throw new InvalidOperationException("contour.extract minArea must be finite and nonnegative.");
        var maxCount = node.GetInt("maxCount", 200);
        var maxPoints = node.GetInt("maxPoints", 2000);
        if (maxCount is < 1 or > 2000 || maxPoints is < 16 or > 20000)
            throw new InvalidOperationException("contour.extract maxCount must be 1..2000 and maxPoints must be 16..20000.");
        var roi = ContourNodesHelper.ResolveRoi(context, node);
        var roiSource = context.TryGetValue("roi", out _) ? "port" : "parameter";
        var failOnTruncate = node.GetBool("failOnTruncate", false);

        VisionImage? inputMask = null;
        if (context.TryGetValue("mask", out _))
        {
            inputMask = context.RequireImage("mask");
            if (inputMask.Mat.Empty())
                throw new InvalidOperationException("contour.extract mask image must be non-empty.");
            if (inputMask.Mat.Rows != sourceImage.Mat.Rows || inputMask.Mat.Cols != sourceImage.Mat.Cols)
                throw new InvalidOperationException("contour.extract mask dimensions must match image dimensions.");
        }

        Mat? masked = null;
        Mat? binary = null;
        Mat? domainMask = null;
        Mat? gray8 = null;
        Mat? grayOwned = null;
        Mat? gradX = null;
        Mat? gradY = null;
        Mat? gradMag = null;
        try
        {
            binary = ContourNodesHelper.Binarize(
                sourceImage.Mat,
                binarize,
                threshold,
                invert,
                out var autoGray,
                out var effectiveBinarize,
                cancellationToken,
                adaptiveBlockSize,
                adaptiveC);

            if (roi is not null || inputMask is not null)
            {
                if (roi is not null && inputMask is not null)
                {
                    using var roiMask = roi.BuildMask(binary.Size(), cancellationToken);
                    using var maskGray = PreprocessImageHelpers.ToGray8(inputMask.Mat, out _, out var maskOwned);
                    try
                    {
                        using var maskBin = new Mat();
                        Cv2.Threshold(maskGray, maskBin, 0, 255, ThresholdTypes.Binary);
                        domainMask = new Mat();
                        Cv2.BitwiseAnd(roiMask, maskBin, domainMask);
                    }
                    finally
                    {
                        maskOwned?.Dispose();
                    }
                }
                else if (roi is not null)
                {
                    domainMask = roi.BuildMask(binary.Size(), cancellationToken);
                }
                else
                {
                    using var maskGray = PreprocessImageHelpers.ToGray8(inputMask!.Mat, out _, out var maskOwned);
                    try
                    {
                        domainMask = new Mat();
                        Cv2.Threshold(maskGray, domainMask, 0, 255, ThresholdTypes.Binary);
                    }
                    finally
                    {
                        maskOwned?.Dispose();
                    }
                }

                masked = new Mat(binary.Rows, binary.Cols, binary.Type(), Scalar.All(0));
                binary.CopyTo(masked, domainMask);
            }

            var analysis = masked ?? binary;
            var sourceRegion = ContourNodesHelper.BuildDomainRegion(
                domainMask,
                sourceImage.Mat.Cols,
                sourceImage.Mat.Rows,
                $"{node.Id}:sourceRegion",
                cancellationToken);

            // Compute grayscale gradient magnitude for per-contour quality and optional subpixel refinement.
            gray8 = PreprocessImageHelpers.ToGray8(sourceImage.Mat, out _, out grayOwned);
            gradX = new Mat();
            gradY = new Mat();
            gradMag = new Mat();
            Cv2.Sobel(gray8, gradX, MatType.CV_32F, 1, 0, 3);
            Cv2.Sobel(gray8, gradY, MatType.CV_32F, 0, 1, 3);
            Cv2.Magnitude(gradX, gradY, gradMag);

            var retrieval = mode switch
            {
                "tree" => RetrievalModes.Tree,
                "all" or "ccomp" => RetrievalModes.CComp,
                "holes" or "hole" => RetrievalModes.CComp,
                _ => RetrievalModes.External
            };
            cancellationToken.ThrowIfCancellationRequested();
            ContourNodesHelper.FindContoursWithConnectivity(
                analysis,
                retrieval,
                approxMode,
                connectivity,
                out var contours,
                out var hierarchy,
                cancellationToken);

            var candidates = new List<(int SourceIndex, int SourceParent, bool IsHole, Point[] Points)>();
            for (var i = 0; i < contours.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var parent = retrieval == RetrievalModes.External ? -1 : hierarchy?[i].Parent ?? -1;
                var isHole = false;
                if (parent >= 0 && hierarchy is not null)
                {
                    var depth = 0;
                    var cursor = parent;
                    var guard = 0;
                    while (cursor >= 0 && guard++ < contours.Length)
                    {
                        depth++;
                        cursor = hierarchy[cursor].Parent;
                    }
                    isHole = (depth & 1) == 1;
                }
                if (mode is "holes" or "hole" && !isHole) continue;
                if (JLVisionOperators.ContourArea(contours[i]) < minArea) continue;
                candidates.Add((i, parent, isHole, contours[i]));
            }

            // ParentIndex always addresses the emitted list. If its parent was filtered/truncated
            // (or holes-only omitted the external ring), retain IsHole and use -1 for no emitted parent.
            var selected = candidates.Take(maxCount).ToArray();
            // 截断必须可见：maxCount 默认 200，超过 200 条候选时下游只能看到前 200 条。
            var candidateCount = candidates.Count;
            var emittedCount = selected.Length;
            var truncated = candidateCount > emittedCount;
            if (truncated && failOnTruncate)
                throw new InvalidOperationException($"contour.extract stage=maxCount: candidateCount={candidateCount}, retainedCount={emittedCount}, maxCount={maxCount}; strict truncation policy rejected the result without emitting partial contours.");
            var outputIndexBySource = selected.Select((candidate, index) => (candidate.SourceIndex, index))
                .ToDictionary(x => x.SourceIndex, x => x.index);
            var results = new List<VisionContour>(emittedCount);
            var sampling = new List<object>(emittedCount);
            var sampledCount = 0;
            var topologyChangeCount = 0;
            var precision = subpixel ? ContourPrecision.Subpixel : ContourPrecision.Pixel;
            for (var index = 0; index < selected.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var candidate = selected[index];
                var parent = outputIndexBySource.TryGetValue(candidate.SourceParent, out var mappedParent) ? mappedParent : -1;
                var quality = ContourNodesHelper.ComputeContourQuality(candidate.Points, gradMag);
                var refined = subpixel
                    ? ContourNodesHelper.RefineSubpixel(candidate.Points, maxPoints, gradX, gradY, gradMag)
                    : null;
                var contour = ContourNodesHelper.ToContour(
                    candidate.Points,
                    index,
                    parent,
                    candidate.IsHole,
                    maxPoints,
                    sourceId: node.Id,
                    sourceImageSize: new VisionImageSize(sourceImage.Mat.Cols, sourceImage.Mat.Rows),
                    pixelOrSubpixel: precision,
                    quality: quality,
                    refinedPoints: refined,
                    cancellationToken: cancellationToken);
                var sampled = candidate.Points.Length > maxPoints;
                var selfIntersection = sampled ? RegionGapMath.FindSelfIntersection(contour.Points, cancellationToken) : null;
                if (sampled)
                {
                    sampledCount++;
                    if (selfIntersection is not null) topologyChangeCount++;
                }
                results.Add(contour);
                // 抽稀只影响 Points；Area/Perimeter/Circularity 仍由原始点计算，来源必须显式标注。
                sampling.Add(new
                {
                    sourceIndex = candidate.SourceIndex,
                    outputIndex = index,
                    sourcePointCount = candidate.Points.Length,
                    outputPointCount = contour.Points.Count,
                    sampled,
                    metricsSource = "original-points",
                    sampledSelfIntersection = selfIntersection is { } pair ? new { firstEdge = pair.First, secondEdge = pair.Second } : null
                });
            }
            var samplingJson = JsonSerializer.Serialize(sampling);
            var meanQuality = results.Count > 0 ? results.Average(x => x.Quality) : 0d;

            var diag = CoordinateValidation.Diagnostics(Type,
                ("found", results.Count > 0), ("count", emittedCount), ("emittedCount", emittedCount),
                ("inputCount", candidateCount), ("candidateCount", candidateCount), ("truncated", truncated),
                ("holes", results.Count(x => x.IsHole)),
                ("mode", mode), ("connectivity", connectivity), ("approximation", approximation),
                ("subpixel", subpixel), ("pixelOrSubpixel", precision), ("meanQuality", meanQuality),
                ("binarize", effectiveBinarize), ("minArea", minArea),
                ("hasMask", inputMask is not null),
                ("maxCount", maxCount), ("pointBudget", maxPoints), ("roi", roi?.Type.ToString() ?? "FullImage"),
                ("roiSource", roiSource), ("roiContract", "port overrides parameter; ROI and output points stay in original-image coordinates"),
                ("truncationStage", truncated ? "maxCount" : "none"), ("retainedCount", emittedCount), ("failOnTruncate", failOnTruncate),
                ("metricsSource", "original-points"), ("sampledCount", sampledCount), ("topologyChangeCount", topologyChangeCount));
            var overlays = new List<VisionOverlay>();
            for (var i = 0; i < results.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var contour = results[i];
                overlays.Add(new VisionOverlay(
                    $"contour-{i}",
                    VisionOverlayType.Contour,
                    Label: contour.IsHole ? $"hole #{i} A={contour.Area:0}" : $"#{i} A={contour.Area:0}",
                    Points: contour.Points.Select(p => new VisionOverlayPoint(p.X, p.Y)).ToArray(),
                    Stroke: contour.IsHole ? "#ff4d4f" : "#52c41a",
                    StrokeWidth: 1.5));
            }

            cancellationToken.ThrowIfCancellationRequested();
            var outputs = new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(sourceImage.CloneOwned()),
                ["contours"] = VisionValue.Contours(results),
                ["sourceRegion"] = VisionValue.Region(sourceRegion),
                ["count"] = VisionValue.Integer(emittedCount),
                ["emittedCount"] = VisionValue.Integer(emittedCount),
                ["inputCount"] = VisionValue.Integer(candidateCount),
                ["candidateCount"] = VisionValue.Integer(candidateCount),
                ["truncated"] = VisionValue.Boolean(truncated),
                ["found"] = VisionValue.Boolean(results.Count > 0),
                ["sampledCount"] = VisionValue.Integer(sampledCount),
                ["topologyChangeCount"] = VisionValue.Integer(topologyChangeCount),
                ["samplingJson"] = VisionValue.String(samplingJson),
                ["diagnostics"] = VisionValue.String(diag)
            };
            return ValueTask.FromResult(new NodeExecutorResult(
                outputs,
                new Dictionary<string, object?>
                {
                    ["found"] = results.Count > 0,
                    ["count"] = emittedCount,
                    ["emittedCount"] = emittedCount,
                    ["candidateCount"] = candidateCount,
                    ["truncated"] = truncated,
                    ["holes"] = results.Count(x => x.IsHole),
                    ["mode"] = mode,
                    ["connectivity"] = connectivity,
                    ["approximation"] = approximation,
                    ["subpixel"] = subpixel,
                    ["meanQuality"] = meanQuality,
                    ["binarize"] = effectiveBinarize,
                    ["threshold"] = binarize == "fixed" ? threshold : null,
                    ["invert"] = invert,
                    ["minArea"] = minArea,
                    ["autoGray"] = autoGray,
                    ["roi"] = roi?.Type.ToString() ?? "FullImage",
                    ["hasMask"] = inputMask is not null,
                    ["pointBudget"] = maxPoints,
                    ["sampledCount"] = sampledCount,
                    ["topologyChangeCount"] = topologyChangeCount,
                    ["samplingJson"] = samplingJson,
                    ["diagnostics"] = diag
                },
                overlays));
        }
        finally
        {
            gradMag?.Dispose();
            gradY?.Dispose();
            gradX?.Dispose();
            grayOwned?.Dispose();
            domainMask?.Dispose();
            binary?.Dispose();
            masked?.Dispose();
        }
    }
}

/// <summary>
/// 5A-2 · contour.filter：按面积/圆度/位置窗口/层级筛选轮廓列表。
/// 与 measure.blobs 的内置筛选分工：本节点只筛选，不提取；输入必须是轮廓列表。
/// </summary>
public sealed class ContourFilterNode : IVisionNodeExecutor
{
    public string Type => "contour.filter";

    private sealed record ContourFilterMetrics(
        double Rectangularity,
        double AspectRatio,
        double Convexity,
        double AngleDeg,
        int HoleCount,
        double CenterX,
        double CenterY);

    private static ContourFilterMetrics ComputeMetrics(VisionContour contour, int holeCount)
    {
        var bbox = contour.BoundingBox;
        var cx = bbox.X + bbox.Width / 2d;
        var cy = bbox.Y + bbox.Height / 2d;

        double rectangularity = 0d;
        double aspectRatio = 1d;
        double convexity = 0d;
        double angleDeg = 0d;

        if (contour.Points.Count >= 3)
        {
            var pts = contour.Points.Select(p => new Point2f((float)p.X, (float)p.Y)).ToArray();
            var rotRect = Cv2.MinAreaRect(pts);
            double rw = rotRect.Size.Width;
            double rh = rotRect.Size.Height;
            var rectArea = rw * rh;
            if (rectArea > 1e-9)
                rectangularity = Math.Clamp(contour.Area / rectArea, 0d, 1d);
            var maxSide = Math.Max(rw, rh);
            var minSide = Math.Min(rw, rh);
            aspectRatio = minSide > 1e-9 ? maxSide / minSide : (maxSide > 0d ? 1e9 : 1d);
            angleDeg = rw >= rh ? rotRect.Angle : rotRect.Angle + 90d;
            while (angleDeg > 90d) angleDeg -= 180d;
            while (angleDeg <= -90d) angleDeg += 180d;

            var hull = Cv2.ConvexHull(pts);
            var hullArea = Cv2.ContourArea(hull);
            if (hullArea > 1e-9)
                convexity = Math.Clamp(contour.Area / hullArea, 0d, 1d);
        }
        else
        {
            var maxSide = Math.Max(bbox.Width, bbox.Height);
            var minSide = Math.Min(bbox.Width, bbox.Height);
            aspectRatio = minSide > 1e-9 ? maxSide / minSide : (maxSide > 0d ? 1e9 : 1d);
        }

        return new ContourFilterMetrics(rectangularity, aspectRatio, convexity, angleDeg, holeCount, cx, cy);
    }

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var contours = ContourNodesHelper.ReadContours(context, cancellationToken);

        var combineMode = node.GetString("combineMode", "and").Trim().ToLowerInvariant();
        if (combineMode is not ("and" or "or"))
            throw new InvalidOperationException("contour.filter combineMode must be and or or.");
        var negate = node.GetBool("negate", false);

        var minArea = node.GetDouble("minArea", 0);
        var maxArea = node.GetDouble("maxArea", 0);
        var minPerimeter = node.GetDouble("minPerimeter", 0);
        var maxPerimeter = node.GetDouble("maxPerimeter", 0);
        var minBboxWidth = node.GetDouble("minBboxWidth", 0);
        var maxBboxWidth = node.GetDouble("maxBboxWidth", 0);
        var minBboxHeight = node.GetDouble("minBboxHeight", 0);
        var maxBboxHeight = node.GetDouble("maxBboxHeight", 0);
        var minCircularity = node.GetDouble("minCircularity", 0);
        var maxCircularity = node.GetDouble("maxCircularity", 1);
        var minRectangularity = node.GetDouble("minRectangularity", 0);
        var maxRectangularity = node.GetDouble("maxRectangularity", 1);
        var minAspectRatio = node.GetDouble("minAspectRatio", 0);
        var maxAspectRatio = node.GetDouble("maxAspectRatio", 0);
        var minConvexity = node.GetDouble("minConvexity", 0);
        var maxConvexity = node.GetDouble("maxConvexity", 1);
        var minAngleDeg = node.GetDouble("minAngleDeg", -180);
        var maxAngleDeg = node.GetDouble("maxAngleDeg", 180);

        var hierarchy = node.GetString("hierarchy", "any").Trim().ToLowerInvariant();
        var closedFilter = node.GetString("closedFilter", "any").Trim().ToLowerInvariant();
        var minHoleCount = node.GetInt("minHoleCount", 0);
        var maxHoleCount = node.GetInt("maxHoleCount", -1);

        var windowX = node.GetDouble("windowX", -1);
        var windowY = node.GetDouble("windowY", -1);
        var windowWidth = node.GetDouble("windowWidth", 0);
        var windowHeight = node.GetDouble("windowHeight", 0);
        var windowEnabled = node.GetBool("windowEnabled", false);

        var sortBy = node.GetString("sortBy", "none").Trim();
        var sortOrder = node.GetString("sortOrder", "desc").Trim().ToLowerInvariant();
        var maxCountRaw = node.GetInt("maxCount", 200);
        var failOnTruncate = node.GetBool("failOnTruncate", false);

        if (!double.IsFinite(minArea) || minArea < 0 || !double.IsFinite(maxArea) || maxArea < 0)
            throw new InvalidOperationException("contour.filter area bounds must be finite and nonnegative.");
        if (minArea > maxArea && maxArea > 0)
            throw new InvalidOperationException("contour.filter minArea must be <= maxArea when maxArea is set.");
        if (!double.IsFinite(minPerimeter) || minPerimeter < 0 || !double.IsFinite(maxPerimeter) || maxPerimeter < 0)
            throw new InvalidOperationException("contour.filter perimeter bounds must be finite and nonnegative.");
        if (minPerimeter > maxPerimeter && maxPerimeter > 0)
            throw new InvalidOperationException("contour.filter minPerimeter must be <= maxPerimeter when maxPerimeter is set.");
        if (!double.IsFinite(minBboxWidth) || minBboxWidth < 0 || !double.IsFinite(maxBboxWidth) || maxBboxWidth < 0 ||
            !double.IsFinite(minBboxHeight) || minBboxHeight < 0 || !double.IsFinite(maxBboxHeight) || maxBboxHeight < 0)
            throw new InvalidOperationException("contour.filter bounding-box bounds must be finite and nonnegative.");
        if ((minBboxWidth > maxBboxWidth && maxBboxWidth > 0) || (minBboxHeight > maxBboxHeight && maxBboxHeight > 0))
            throw new InvalidOperationException("contour.filter min bounding-box size must be <= max size when max is set.");
        if (!double.IsFinite(minCircularity) || minCircularity is < 0 or > 1 || !double.IsFinite(maxCircularity) || maxCircularity is < 0 or > 1 || minCircularity > maxCircularity)
            throw new InvalidOperationException("contour.filter circularity bounds must be finite in 0..1 with min <= max.");
        if (!double.IsFinite(minRectangularity) || minRectangularity is < 0 or > 1 || !double.IsFinite(maxRectangularity) || maxRectangularity is < 0 or > 1 || minRectangularity > maxRectangularity)
            throw new InvalidOperationException("contour.filter rectangularity bounds must be finite in 0..1 with min <= max.");
        if (!double.IsFinite(minAspectRatio) || minAspectRatio < 0 || !double.IsFinite(maxAspectRatio) || maxAspectRatio < 0 || (minAspectRatio > maxAspectRatio && maxAspectRatio > 0))
            throw new InvalidOperationException("contour.filter aspectRatio bounds must be finite and nonnegative with min <= max.");
        if (!double.IsFinite(minConvexity) || minConvexity is < 0 or > 1 || !double.IsFinite(maxConvexity) || maxConvexity is < 0 or > 1 || minConvexity > maxConvexity)
            throw new InvalidOperationException("contour.filter convexity bounds must be finite in 0..1 with min <= max.");
        if (!double.IsFinite(minAngleDeg) || minAngleDeg is < -180 or > 180 || !double.IsFinite(maxAngleDeg) || maxAngleDeg is < -180 or > 180 || minAngleDeg > maxAngleDeg)
            throw new InvalidOperationException("contour.filter angle bounds must be finite in -180..180 with min <= max.");
        if (hierarchy is not ("any" or "external" or "holes"))
            throw new InvalidOperationException("contour.filter hierarchy must be any, external or holes.");
        if (closedFilter is not ("any" or "closed" or "open"))
            throw new InvalidOperationException("contour.filter closedFilter must be any, closed or open.");
        if (minHoleCount < 0 || (maxHoleCount >= 0 && minHoleCount > maxHoleCount))
            throw new InvalidOperationException("contour.filter holeCount bounds must be valid.");
        if (!double.IsFinite(windowX) || !double.IsFinite(windowY) || !double.IsFinite(windowWidth) || !double.IsFinite(windowHeight))
            throw new InvalidOperationException("contour.filter window must have finite coordinates and dimensions.");
        if (windowEnabled && (windowWidth <= 0 || windowHeight <= 0))
            throw new InvalidOperationException("contour.filter enabled window requires positive width and height; disable it explicitly for an all-zero window.");
        if (windowEnabled && (!double.IsFinite(windowX + windowWidth) || !double.IsFinite(windowY + windowHeight)))
            throw new InvalidOperationException("contour.filter window bounds must be finite.");
        if (sortBy is not ("none" or "area" or "perimeter" or "circularity" or "rectangularity" or "aspectRatio" or "convexity" or "holeCount" or "angle" or "x" or "y"))
            throw new InvalidOperationException("contour.filter sortBy is invalid.");
        if (sortOrder is not ("asc" or "desc"))
            throw new InvalidOperationException("contour.filter sortOrder must be asc or desc.");
        if (maxCountRaw is < 1 or > 2000)
            throw new InvalidOperationException("contour.filter maxCount must be between 1 and 2000.");
        var maxCount = maxCountRaw;

        var holeCountsByIndex = new Dictionary<int, int>();
        foreach (var c in contours)
        {
            if (c.IsHole && c.ParentIndex >= 0)
                holeCountsByIndex[c.ParentIndex] = holeCountsByIndex.GetValueOrDefault(c.ParentIndex) + 1;
        }

        var activeConditions = new Dictionary<string, bool>
        {
            ["area"] = minArea > 0 || maxArea > 0,
            ["perimeter"] = minPerimeter > 0 || maxPerimeter > 0,
            ["boundingBox"] = minBboxWidth > 0 || maxBboxWidth > 0 || minBboxHeight > 0 || maxBboxHeight > 0,
            ["circularity"] = minCircularity > 0 || maxCircularity < 1,
            ["rectangularity"] = minRectangularity > 0 || maxRectangularity < 1,
            ["aspectRatio"] = minAspectRatio > 0 || maxAspectRatio > 0,
            ["convexity"] = minConvexity > 0 || maxConvexity < 1,
            ["holeCount"] = minHoleCount > 0 || maxHoleCount >= 0,
            ["window"] = windowEnabled,
            ["angle"] = minAngleDeg > -180 || maxAngleDeg < 180,
            ["hierarchy"] = hierarchy != "any",
            ["closed"] = closedFilter != "any"
        };

        var conditionMatched = activeConditions.Keys.ToDictionary(k => k, _ => 0);
        var conditionRejected = activeConditions.Keys.ToDictionary(k => k, _ => 0);

        var evaluated = new List<(VisionContour Contour, ContourFilterMetrics Metrics, bool Passed, List<string> Reasons)>(contours.Count);
        foreach (var contour in contours)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var holeCount = holeCountsByIndex.GetValueOrDefault(contour.Index);
            var metrics = ComputeMetrics(contour, holeCount);

            var checks = new (string Name, bool Pass)[]
            {
                ("area", contour.Area >= minArea && (maxArea <= 0 || contour.Area <= maxArea)),
                ("perimeter", contour.Perimeter >= minPerimeter && (maxPerimeter <= 0 || contour.Perimeter <= maxPerimeter)),
                ("boundingBox", contour.BoundingBox.Width >= minBboxWidth && (maxBboxWidth <= 0 || contour.BoundingBox.Width <= maxBboxWidth) &&
                                contour.BoundingBox.Height >= minBboxHeight && (maxBboxHeight <= 0 || contour.BoundingBox.Height <= maxBboxHeight)),
                ("circularity", contour.Circularity >= minCircularity - 1e-9 && contour.Circularity <= maxCircularity + 1e-9),
                ("rectangularity", metrics.Rectangularity >= minRectangularity - 1e-9 && metrics.Rectangularity <= maxRectangularity + 1e-9),
                ("aspectRatio", metrics.AspectRatio >= minAspectRatio - 1e-9 && (maxAspectRatio <= 0 || metrics.AspectRatio <= maxAspectRatio + 1e-9)),
                ("convexity", metrics.Convexity >= minConvexity - 1e-9 && metrics.Convexity <= maxConvexity + 1e-9),
                ("holeCount", metrics.HoleCount >= minHoleCount && (maxHoleCount < 0 || metrics.HoleCount <= maxHoleCount)),
                ("window", !windowEnabled || (double.IsFinite(metrics.CenterX) && double.IsFinite(metrics.CenterY) &&
                                               metrics.CenterX >= windowX && metrics.CenterX <= windowX + windowWidth &&
                                               metrics.CenterY >= windowY && metrics.CenterY <= windowY + windowHeight)),
                ("angle", metrics.AngleDeg >= minAngleDeg - 1e-9 && metrics.AngleDeg <= maxAngleDeg + 1e-9),
                ("hierarchy", hierarchy switch { "external" => !contour.IsHole, "holes" => contour.IsHole, _ => true }),
                ("closed", closedFilter switch { "closed" => contour.IsClosed, "open" => !contour.IsClosed, _ => true })
            };

            var activeCount = 0;
            var activePassCount = 0;
            var failedNames = new List<string>();
            var passedNames = new List<string>();
            foreach (var (name, pass) in checks)
            {
                if (!activeConditions[name]) continue;
                activeCount++;
                if (pass)
                {
                    activePassCount++;
                    conditionMatched[name]++;
                    passedNames.Add(name);
                }
                else
                {
                    conditionRejected[name]++;
                    failedNames.Add(name);
                }
            }

            var combined = activeCount == 0
                ? true
                : combineMode == "and"
                    ? activePassCount == activeCount
                    : activePassCount > 0;
            var finalPass = negate ? !combined : combined;

            var reasons = new List<string>();
            if (!finalPass)
            {
                if (negate)
                    reasons.Add(passedNames.Count > 0 ? $"negated({string.Join(",", passedNames)})" : "negated");
                else if (combineMode == "or")
                    reasons.Add(failedNames.Count > 0 ? $"noneMatched({string.Join(",", failedNames)})" : "noneMatched");
                else
                    reasons.AddRange(failedNames);
            }

            evaluated.Add((contour, metrics, finalPass, reasons));
        }

        var matchedItems = evaluated.Where(x => x.Passed).ToList();
        var matchedCount = matchedItems.Count;

        if (sortBy != "none")
        {
            double KeySelector((VisionContour Contour, ContourFilterMetrics Metrics, bool Passed, List<string> Reasons) item) => sortBy switch
            {
                "area" => item.Contour.Area,
                "perimeter" => item.Contour.Perimeter,
                "circularity" => item.Contour.Circularity,
                "rectangularity" => item.Metrics.Rectangularity,
                "aspectRatio" => item.Metrics.AspectRatio,
                "convexity" => item.Metrics.Convexity,
                "holeCount" => item.Metrics.HoleCount,
                "angle" => item.Metrics.AngleDeg,
                "x" => item.Metrics.CenterX,
                "y" => item.Metrics.CenterY,
                _ => 0d
            };

            matchedItems = sortOrder == "asc"
                ? matchedItems.OrderBy(KeySelector).ThenBy(x => x.Contour.Index).ToList()
                : matchedItems.OrderByDescending(KeySelector).ThenBy(x => x.Contour.Index).ToList();
        }

        var keptItems = matchedItems.Take(maxCount).ToList();
        var keptIndicesSet = keptItems.Select(x => x.Contour.Index).ToHashSet();
        var limitDropped = matchedCount - keptItems.Count;
        var truncated = limitDropped > 0;
        var filteredOutCount = contours.Count - matchedCount;
        var dropped = contours.Count - keptItems.Count;

        // 严格模式：需要完整集合时超 maxCount 原子失败，不输出部分轮廓。
        if (truncated && failOnTruncate)
            throw new InvalidOperationException($"contour.filter stage=maxCount: candidateCount={matchedCount}, retainedCount={keptItems.Count}, maxCount={maxCount}; strict truncation policy rejected the result without emitting partial contours.");

        var kept = keptItems.Select(x => x.Contour).ToList();
        // Resolve parents against the final filtered/truncated set, then assign contiguous output indices.
        var outputIndexBySource = kept.Select((contour, index) => (contour.Index, index))
            .ToDictionary(x => x.Index, x => x.index);
        var keptBySourceIndex = kept.ToDictionary(contour => contour.Index);
        var reindexed = kept.Select((contour, index) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hasParent = outputIndexBySource.TryGetValue(contour.ParentIndex, out var parentIndex) &&
                            keptBySourceIndex.TryGetValue(contour.ParentIndex, out var parentContour);
            return contour with
            {
                Index = index,
                ParentIndex = hasParent ? parentIndex : -1,
                ParentId = hasParent ? keptBySourceIndex[contour.ParentIndex].ContourId : null
            };
        }).ToArray();

        var sourceIndicesJson = JsonSerializer.Serialize(kept.Select(contour => contour.Index));
        var rejectionReasonsJson = JsonSerializer.Serialize(evaluated.Select(item =>
        {
            var isKept = keptIndicesSet.Contains(item.Contour.Index);
            var reasons = item.Reasons.ToList();
            if (item.Passed && !isKept)
                reasons.Add("maxCount");
            return new
            {
                index = item.Contour.Index,
                contourId = item.Contour.ContourId,
                kept = isKept,
                reasons
            };
        }));
        var conditionHitsJson = JsonSerializer.Serialize(activeConditions.Keys.ToDictionary(
            k => k,
            k => new
            {
                active = activeConditions[k],
                matchedCount = conditionMatched[k],
                rejectedCount = conditionRejected[k]
            }));

        var diag = CoordinateValidation.Diagnostics(Type,
            ("inputCount", contours.Count), ("matchedCount", matchedCount), ("count", reindexed.Length),
            ("dropped", dropped), ("filteredCount", filteredOutCount), ("limitDroppedCount", limitDropped), ("truncated", truncated),
            ("failOnTruncate", failOnTruncate), ("combineMode", combineMode), ("negate", negate),
            ("sortBy", sortBy), ("sortOrder", sortOrder),
            ("windowEnabled", windowEnabled),
            ("areaRejected", conditionRejected["area"]), ("circularityRejected", conditionRejected["circularity"]),
            ("hierarchyRejected", conditionRejected["hierarchy"]), ("windowRejected", conditionRejected["window"]),
            ("minArea", minArea), ("maxArea", maxArea), ("hierarchy", hierarchy), ("maxCount", maxCount));

        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["contours"] = VisionValue.Contours(reindexed),
                ["count"] = VisionValue.Integer(reindexed.Length),
                ["inputCount"] = VisionValue.Integer(contours.Count),
                ["matchedCount"] = VisionValue.Integer(matchedCount),
                ["droppedCount"] = VisionValue.Integer(dropped),
                ["truncated"] = VisionValue.Boolean(truncated),
                ["sourceIndicesJson"] = VisionValue.String(sourceIndicesJson),
                ["rejectionReasonsJson"] = VisionValue.String(rejectionReasonsJson),
                ["conditionHitsJson"] = VisionValue.String(conditionHitsJson),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["inputCount"] = contours.Count,
                ["matchedCount"] = matchedCount,
                ["count"] = reindexed.Length,
                ["dropped"] = dropped,
                ["filteredCount"] = filteredOutCount,
                ["limitDroppedCount"] = limitDropped,
                ["truncated"] = truncated,
                ["failOnTruncate"] = failOnTruncate,
                ["combineMode"] = combineMode,
                ["negate"] = negate,
                ["sortBy"] = sortBy,
                ["sortOrder"] = sortOrder,
                ["diagnostics"] = diag,
                ["minArea"] = minArea,
                ["maxArea"] = maxArea <= 0 ? "unlimited" : maxArea,
                ["minCircularity"] = minCircularity,
                ["maxCircularity"] = maxCircularity,
                ["hierarchy"] = hierarchy,
                ["closedFilter"] = closedFilter,
                ["positionWindow"] = windowEnabled ? $"{windowX},{windowY} {windowWidth}x{windowHeight}" : "disabled"
            }));
    }
}

/// <summary>
/// 5A-3 · contour.properties：计算轮廓派生几何属性，输出结构化属性列表 +
/// DetectionList（复用集合/循环节点）+ 选中轮廓的快捷几何输出。
/// </summary>
public sealed class ContourPropertiesNode : IVisionNodeExecutor
{
    public string Type => "contour.properties";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var contours = ContourNodesHelper.ReadContours(context, cancellationToken);
        var selectBy = node.GetString("selectBy", "largest").Trim().ToLowerInvariant();
        var indexRaw = selectBy == "index" ? node.GetDouble("index", 0) : 0;
        if (selectBy is not ("largest" or "smallest" or "first" or "last" or "index"))
            throw new InvalidOperationException("contour.properties selectBy must be largest, smallest, first, last or index.");
        if (selectBy == "index" && (!double.IsFinite(indexRaw) || indexRaw < 0 || indexRaw != Math.Truncate(indexRaw)))
            throw new InvalidOperationException($"contour.properties error=invalid-index: requestedIndex={indexRaw}; expected a nonnegative integer.");
        if (selectBy == "index" && indexRaw > int.MaxValue)
            throw new InvalidOperationException($"contour.properties error=invalid-index: requestedIndex={indexRaw}; expected a nonnegative Int32.");
        var index=(int)indexRaw;

        if (contours.Count == 0)
            throw new InvalidOperationException("contour.properties error=empty-contours: at least one contour is required (requestedIndex=0; candidateCount=0).");
        if (selectBy == "index" && index >= contours.Count)
            throw new InvalidOperationException($"contour.properties error=index-out-of-range: requestedIndex={index}; candidateCount={contours.Count}.");
        foreach (var c in contours)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (c.Points.Count < 3) throw new InvalidOperationException("contour.properties requires every contour to have at least 3 points.");
        }

        var metadataPolicy = node.GetString("metadataPolicy", "report").Trim().ToLowerInvariant();
        if (metadataPolicy is not ("report" or "reject"))
            throw new InvalidOperationException("contour.properties metadataPolicy must be report or reject.");

        var holeCountsByParent = new Dictionary<int, int>();
        var holeAreaSumByParent = new Dictionary<int, double>();
        var contoursByIndex = contours.ToDictionary(c => c.Index);
        foreach (var c in contours)
        {
            if (c.IsHole && c.ParentIndex >= 0)
            {
                holeCountsByParent[c.ParentIndex] = holeCountsByParent.GetValueOrDefault(c.ParentIndex) + 1;
                holeAreaSumByParent[c.ParentIndex] = holeAreaSumByParent.GetValueOrDefault(c.ParentIndex) + c.Area;
            }
        }

        var properties = contours.Select((c, i) => Compute(
            i,
            c,
            holeCountsByParent.GetValueOrDefault(c.Index),
            holeAreaSumByParent.GetValueOrDefault(c.Index),
            c.IsHole && c.ParentIndex >= 0 && contoursByIndex.TryGetValue(c.ParentIndex, out var parentContour) ? parentContour.Area : 0d,
            cancellationToken)).ToArray();
        var mismatched = properties.Where(property => !property.MetadataConsistent).ToArray();
        if (metadataPolicy == "reject" && mismatched.Length > 0)
            throw new InvalidOperationException(
                $"contour.properties stage=metadata-consistency: {mismatched.Length} contour(s) have Area/Perimeter/BoundingBox that disagree with their current points; " +
                $"first contradicted fields: {string.Join(",", mismatched[0].MetadataMismatches)} (contour {mismatched[0].Index}). Recompute the contour metadata or set metadataPolicy=report.");

        var selectedIndex = selectBy switch
        {
            "smallest" => IndexOfExtreme(contours, x => x.Area, ascending: true, cancellationToken),
            "first" => 0,
            "last" => contours.Count - 1,
            "index" => index,
            _ => IndexOfExtreme(contours, x => x.Area, ascending: false, cancellationToken)
        };
        var selectedProperties = properties[selectedIndex];

        var detections = properties.Select((p, i) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new VisionDetection(
                Index: i,
                X: p.BoundingBox.X,
                Y: p.BoundingBox.Y,
                Width: p.BoundingBox.Width,
                Height: p.BoundingBox.Height,
                Area: p.Area,
                Perimeter: p.Perimeter,
                Circularity: p.Circularity,
                Circle: p.MinEnclosingCircle,
                BoundingBox: p.BoundingBox);
        }).ToArray();

        var outputs = new Dictionary<string, VisionValue>
        {
            ["properties"] = VisionValue.ContourProperties(properties),
            ["detections"] = VisionValue.Detections(detections),
            ["count"] = VisionValue.Integer(properties.Length),
            ["selected"] = VisionValue.Integer(selectedProperties.Index),
            ["center"] = VisionValue.Point(selectedProperties.Centroid),
            ["circle"] = VisionValue.Circle(selectedProperties.MinEnclosingCircle),
            ["rectangle"] = VisionValue.Rectangle(selectedProperties.MinAreaRect),
            ["pose"] = VisionValue.Pose(new VisionPose2D(selectedProperties.Centroid.X, selectedProperties.Centroid.Y, selectedProperties.MinAreaRect.AngleDeg)),
            ["area"] = VisionValue.Double(selectedProperties.Area),
            ["circularity"] = VisionValue.Double(selectedProperties.Circularity),
            ["perimeter"] = VisionValue.Double(selectedProperties.Perimeter),
            ["solidity"] = VisionValue.Double(selectedProperties.Solidity),
            ["extent"] = VisionValue.Double(selectedProperties.Extent),
            ["aspectRatio"] = VisionValue.Double(selectedProperties.AspectRatio),
            ["equivalentDiameter"] = VisionValue.Double(selectedProperties.EquivalentDiameter),
            ["rectangularity"] = VisionValue.Double(selectedProperties.Rectangularity),
            ["majorAxisLength"] = VisionValue.Double(selectedProperties.MajorAxisLength),
            ["minorAxisLength"] = VisionValue.Double(selectedProperties.MinorAxisLength),
            ["principalAngleDeg"] = VisionValue.Double(selectedProperties.PrincipalAngleDeg),
            ["maxCurvature"] = VisionValue.Double(selectedProperties.MaxCurvature),
            ["holeCount"] = VisionValue.Integer(selectedProperties.HoleCount),
            ["startPoint"] = VisionValue.Point(selectedProperties.StartPoint),
            ["endPoint"] = VisionValue.Point(selectedProperties.EndPoint),
            ["isClosed"] = VisionValue.Boolean(selectedProperties.IsClosed),
            ["isSelfIntersecting"] = VisionValue.Boolean(selectedProperties.IsSelfIntersecting),
            ["orientation"] = VisionValue.String(selectedProperties.Orientation),
            ["pixelArea"] = VisionValue.Double(selectedProperties.PixelArea),
            ["geometricArea"] = VisionValue.Double(selectedProperties.GeometricArea),
            ["subpixelArea"] = VisionValue.Double(selectedProperties.SubpixelArea ?? 0d),
            ["externalArea"] = VisionValue.Double(selectedProperties.ExternalArea),
            ["netArea"] = VisionValue.Double(selectedProperties.NetArea),
            ["geometryValid"] = VisionValue.Boolean(selectedProperties.IsValid),
            ["invalidFields"] = VisionValue.String(JsonSerializer.Serialize(selectedProperties.InvalidFields)),
            ["metadataConsistent"] = VisionValue.Boolean(selectedProperties.MetadataConsistent),
            ["metadataMismatchedCount"] = VisionValue.Integer(mismatched.Length),
            ["geometrySource"] = VisionValue.String(selectedProperties.GeometrySource)
        };
        var diag = CoordinateValidation.Diagnostics(Type,
            ("count", properties.Length), ("selectBy", selectBy), ("selectedIndex", selectedProperties.Index),
            ("area", selectedProperties.Area), ("perimeter", selectedProperties.Perimeter),
            ("circularity", selectedProperties.Circularity), ("solidity", selectedProperties.Solidity),
            ("extent", selectedProperties.Extent), ("aspectRatio", selectedProperties.AspectRatio),
            ("equivalentDiameter", selectedProperties.EquivalentDiameter),
            ("geometryValid",selectedProperties.IsValid),("invalidFields",selectedProperties.InvalidFields),
            ("pointCount", selectedProperties.PointCount),
            ("metadataPolicy",metadataPolicy),("metadataConsistent",selectedProperties.MetadataConsistent),
            ("metadataConsistentCount",properties.Length-mismatched.Length),("metadataMismatchedCount",mismatched.Length),
            ("geometrySource",selectedProperties.GeometrySource),("metadataMismatches",selectedProperties.MetadataMismatches));
        outputs["diagnostics"] = VisionValue.String(diag);
        var overlays = new[]
        {
            new VisionOverlay("properties-center", VisionOverlayType.Point, X: selectedProperties.Centroid.X, Y: selectedProperties.Centroid.Y, Stroke: "#faad14", StrokeWidth: 3),
            new VisionOverlay("properties-rect", VisionOverlayType.Rectangle,
                Label: $"A={selectedProperties.Area:0} C={selectedProperties.Circularity:0.###} S={selectedProperties.Solidity:0.##}",
                X: selectedProperties.MinAreaRect.X, Y: selectedProperties.MinAreaRect.Y,
                Width: selectedProperties.MinAreaRect.Width, Height: selectedProperties.MinAreaRect.Height,
                AngleDeg: selectedProperties.MinAreaRect.AngleDeg, Stroke: "#faad14", StrokeWidth: 1.5),
            new VisionOverlay("properties-circle", VisionOverlayType.Circle,
                X: selectedProperties.MinEnclosingCircle.X, Y: selectedProperties.MinEnclosingCircle.Y,
                Radius: selectedProperties.MinEnclosingCircle.Radius, Stroke: "#13c2c2", StrokeWidth: 1)
        };

        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new NodeExecutorResult(
            outputs,
            new Dictionary<string, object?>
            {
                ["count"] = properties.Length,
                ["selectBy"] = selectBy,
                ["selectedIndex"] = selectedProperties.Index,
                ["selectedArea"] = Math.Round(selectedProperties.Area, 2),
                ["selectedCircularity"] = Math.Round(selectedProperties.Circularity, 4),
                ["selectedCentroid"] = $"{selectedProperties.Centroid.X:0.##},{selectedProperties.Centroid.Y:0.##}",
                ["selectedSolidity"] = Math.Round(selectedProperties.Solidity, 4),
                ["selectedAspectRatio"] = Math.Round(selectedProperties.AspectRatio, 4),
                ["selectedExtent"] = Math.Round(selectedProperties.Extent, 4),
                ["selectedEquivalentDiameter"] = Math.Round(selectedProperties.EquivalentDiameter, 4),
                ["metadataPolicy"] = metadataPolicy,
                ["metadataMismatchedCount"] = mismatched.Length,
                ["diagnostics"] = diag
            },
            overlays));
    }

    private static int IndexOfExtreme(IReadOnlyList<VisionContour> contours, Func<VisionContour, double> key, bool ascending, CancellationToken cancellationToken)
    {
        var best = 0;
        for (var i = 1; i < contours.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var compare = key(contours[i]).CompareTo(key(contours[best]));
            if (ascending ? compare < 0 : compare > 0) best = i;
        }
        return best;
    }

    private static VisionContourProperties Compute(
        int index,
        VisionContour contour,
        int holeCount,
        double childHoleAreaSum,
        double parentExternalArea,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var native = JlContourCodec.ToNative([contour]);
        var centroid = Centroid(contour, cancellationToken);
        native.SmallestRectangle2Xld(out double row, out double column, out double phi, out double length1, out double length2);
        var rotated = new VisionRectangle2D(column, row, length1 * 2, length2 * 2, -phi * 180 / Math.PI);
        using var hull = native.ShapeTransXld("convex");
        hull.GetContourXld(out var hullRows, out var hullColumns);
        double hullArea = 0;
        using (hullRows) using (hullColumns)
        {
            var originX = hullColumns.Length > 0 ? hullColumns[0].D : 0;
            var originY = hullRows.Length > 0 ? hullRows[0].D : 0;
            var compensation = 0d;
            for (var i = 0; i < hullRows.Length; i++)
            {
                if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                var j = (i + 1) % hullRows.Length;
                var x = hullColumns[i].D - originX; var y = hullRows[i].D - originY;
                var nextX = hullColumns[j].D - originX; var nextY = hullRows[j].D - originY;
                Add(ref hullArea, ref compensation, Math.FusedMultiplyAdd(x, nextY, -nextX * y));
            }
            hullArea = Math.Abs(hullArea) / 2;
        }
        // 元数据一致性：Area/Perimeter/BoundingBox 必须能由当前 Points 复现；抽稀后的轮廓会在此被标记。
        var mismatches = new List<string>();
        var recomputedArea = contour.Closed ? ClosedArea(contour.Points, cancellationToken) : contour.Area;
        var recomputedPerimeter = PolylineLength(contour.Points, contour.Closed, cancellationToken);
        var minX = double.MaxValue; var minY = double.MaxValue; var maxX = double.MinValue; var maxY = double.MinValue;
        for (var i = 0; i < contour.Points.Count; i++)
        {
            if ((i & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            var point = contour.Points[i];
            minX = Math.Min(minX, point.X); minY = Math.Min(minY, point.Y);
            maxX = Math.Max(maxX, point.X); maxY = Math.Max(maxY, point.Y);
        }
        if (contour.Closed && !Agrees(contour.Area, recomputedArea)) mismatches.Add("area");
        if (!Agrees(contour.Perimeter, recomputedPerimeter)) mismatches.Add("perimeter");
        if (!Agrees(contour.BoundingBox.X, minX) || !Agrees(contour.BoundingBox.Y, minY)
            || !Agrees(contour.BoundingBox.Width, maxX - minX) || !Agrees(contour.BoundingBox.Height, maxY - minY))
            mismatches.Add("boundingBox");
        var solidity = hullArea > 1e-9 ? Math.Min(1.0, contour.Area / hullArea) : 0;
        var boxArea = Math.Max(1e-9, contour.BoundingBox.Width * contour.BoundingBox.Height);
        var extent = Math.Min(1.0, contour.Area / boxArea);
        var longSide = Math.Max(rotated.Width, rotated.Height);
        var shortSide = Math.Max(1e-9, Math.Min(rotated.Width, rotated.Height));
        var equivalentDiameter = 2 * Math.Sqrt(contour.Area / Math.PI);
        var aspectRatio = longSide / shortSide;
        var rectArea = Math.Max(1e-9, rotated.Width * rotated.Height);
        var rectangularity = Math.Clamp(contour.Area / rectArea, 0d, 1d);
        var principalAngleDeg = rotated.AngleDeg;
        while (principalAngleDeg > 90d) principalAngleDeg -= 180d;
        while (principalAngleDeg <= -90d) principalAngleDeg += 180d;

        var maxCurvature = ComputeMaxCurvature(contour.Points, contour.IsClosed);
        var isSelfIntersecting = ContourCanonicalizer.FindSelfIntersection(contour.Points, contour.IsClosed, cancellationToken) is not null;
        var orientation = ContourCanonicalizer.ComputeOrientation(contour.Points, contour.IsClosed, contour.IsOrdered, contour.CoordinateFrame);
        var pixelArea = contour.IsClosed ? ComputePixelArea(contour.Points, minX, minY, maxX, maxY, recomputedArea) : 0d;
        var geometricArea = contour.IsClosed ? recomputedArea : 0d;
        double? subpixelArea = contour.PixelOrSubpixel == ContourPrecision.Subpixel && contour.IsClosed ? recomputedArea : null;
        var externalArea = contour.IsHole ? parentExternalArea : contour.Area;
        var netArea = contour.IsHole ? 0d : Math.Max(0d, contour.Area - childHoleAreaSum);

        var invalid = new List<string>();
        if (contour.Area <= 1e-12) invalid.AddRange(["area","circularity","solidity","extent","equivalentDiameter"]);
        if (contour.Perimeter <= 1e-12) invalid.Add("circularity");
        if (hullArea <= 1e-9) invalid.Add("solidity");
        if (rotated.Width <= 1e-12 || rotated.Height <= 1e-12) invalid.Add("aspectRatio");
        if (contour.IsClosed && isSelfIntersecting) invalid.Add("selfIntersection");
        invalid=invalid.Distinct().ToList();
        if (new[] { centroid.X, centroid.Y, rotated.X, rotated.Y, rotated.Width, rotated.Height, rotated.AngleDeg,
            hullArea, solidity, extent, aspectRatio, equivalentDiameter }.Any(value => !double.IsFinite(value)))
            throw new InvalidOperationException("contour.properties geometry exceeds the finite numeric range; adjust coordinates or units.");
        cancellationToken.ThrowIfCancellationRequested();

        return new VisionContourProperties(
            index,
            contour.Points.Count,
            contour.Area,
            contour.Perimeter,
            contour.Circularity,
            centroid,
            contour.BoundingBox,
            contour.MinEnclosingCircle,
            rotated,
            solidity,
            extent,
            aspectRatio,
            equivalentDiameter)
        {
            IsValid = invalid.Count == 0,
            InvalidFields = invalid,
            MetadataConsistent = mismatches.Count == 0,
            MetadataMismatches = mismatches,
            GeometrySource = "declared-metadata+computed-from-points",
            Rectangularity = rectangularity,
            MajorAxisLength = longSide,
            MinorAxisLength = Math.Min(rotated.Width, rotated.Height),
            PrincipalAngleDeg = principalAngleDeg,
            MaxCurvature = maxCurvature,
            HoleCount = holeCount,
            StartPoint = contour.Points[0],
            EndPoint = contour.Points[^1],
            IsClosed = contour.IsClosed,
            IsSelfIntersecting = isSelfIntersecting,
            Orientation = orientation,
            PixelArea = pixelArea,
            GeometricArea = geometricArea,
            SubpixelArea = subpixelArea,
            ExternalArea = externalArea,
            NetArea = netArea
        };
    }

    private static double ComputeMaxCurvature(IReadOnlyList<VisionPoint2D> points, bool closed)
    {
        var n = points.Count;
        if (n < 3) return 0d;
        var maxK = 0d;
        for (var i = 0; i < n; i++)
        {
            if (!closed && (i == 0 || i == n - 1)) continue;
            var p0 = points[(i - 1 + n) % n];
            var p1 = points[i];
            var p2 = points[(i + 1) % n];
            var a = Math.Sqrt((p1.X - p0.X) * (p1.X - p0.X) + (p1.Y - p0.Y) * (p1.Y - p0.Y));
            var b = Math.Sqrt((p2.X - p1.X) * (p2.X - p1.X) + (p2.Y - p1.Y) * (p2.Y - p1.Y));
            var c = Math.Sqrt((p2.X - p0.X) * (p2.X - p0.X) + (p2.Y - p0.Y) * (p2.Y - p0.Y));
            var denom = a * b * c;
            if (denom <= 1e-12) continue;
            var twiceArea = Math.Abs((p1.X - p0.X) * (p2.Y - p0.Y) - (p1.Y - p0.Y) * (p2.X - p0.X));
            var k = (2d * twiceArea) / denom;
            if (k > maxK) maxK = k;
        }
        return maxK;
    }

    private static double ComputePixelArea(IReadOnlyList<VisionPoint2D> points, double minX, double minY, double maxX, double maxY, double fallbackArea)
    {
        var w = (int)Math.Ceiling(maxX - minX) + 3;
        var h = (int)Math.Ceiling(maxY - minY) + 3;
        if (w <= 0 || h <= 0 || w > 8192 || h > 8192 || (long)w * h > 16_777_216)
            return Math.Round(fallbackArea);

        var ox = (int)Math.Floor(minX) - 1;
        var oy = (int)Math.Floor(minY) - 1;
        using var raster = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
        var poly = points.Select(p => new Point((int)Math.Round(p.X) - ox, (int)Math.Round(p.Y) - oy)).ToArray();
        Cv2.FillPoly(raster, [poly], Scalar.All(255));
        return Cv2.CountNonZero(raster);
    }

    private static bool Agrees(double declared, double recomputed)
    {
        if (!double.IsFinite(declared) || !double.IsFinite(recomputed)) return false;
        var scale = Math.Max(1, Math.Max(Math.Abs(declared), Math.Abs(recomputed)));
        return Math.Abs(declared - recomputed) <= Math.Max(1e-6, 1e-4 * scale);
    }

    private static double ClosedArea(IReadOnlyList<VisionPoint2D> points, CancellationToken cancellationToken)
    {
        if (points.Count < 3) return 0;
        var sum = 0d; var compensation = 0d;
        var origin = points[0];
        for (var i = 0; i < points.Count; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var p = points[i]; var q = points[(i + 1) % points.Count];
            Add(ref sum, ref compensation, (p.X - origin.X) * (q.Y - origin.Y) - (q.X - origin.X) * (p.Y - origin.Y));
        }
        return Math.Abs(sum) / 2;
    }

    private static double PolylineLength(IReadOnlyList<VisionPoint2D> points, bool closed, CancellationToken cancellationToken)
    {
        var length = 0d; var compensation = 0d;
        for (var i = 1; i < points.Count; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            Add(ref length, ref compensation, MeasurementMath.Hypot(points[i].X - points[i - 1].X, points[i].Y - points[i - 1].Y));
        }
        if (closed && points.Count > 1)
            Add(ref length, ref compensation, MeasurementMath.Hypot(points[0].X - points[^1].X, points[0].Y - points[^1].Y));
        return length;
    }

    private static VisionPoint2D Centroid(VisionContour contour, CancellationToken cancellationToken)
    {
        // Translation removes the large common coordinate offset from products.
        // Compensated sums preserve small edges when a contour has many vertices.
        var origin = contour.Points[0];
        var twiceArea = 0d; var areaError = 0d;
        var momentX = 0d; var momentXError = 0d;
        var momentY = 0d; var momentYError = 0d;
        var meanX = 0d; var meanXError = 0d;
        var meanY = 0d; var meanYError = 0d;
        for (var i = 0; i < contour.Points.Count; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var p = contour.Points[i];
            var x = p.X - origin.X; var y = p.Y - origin.Y;
            Add(ref meanX, ref meanXError, x / contour.Points.Count);
            Add(ref meanY, ref meanYError, y / contour.Points.Count);
            if (!contour.Closed) continue;
            var q = contour.Points[(i + 1) % contour.Points.Count];
            var nextX = q.X - origin.X; var nextY = q.Y - origin.Y;
            var cross = Math.FusedMultiplyAdd(x, nextY, -nextX * y);
            Add(ref twiceArea, ref areaError, cross);
            Add(ref momentX, ref momentXError, (x + nextX) * cross);
            Add(ref momentY, ref momentYError, (y + nextY) * cross);
        }
        return contour.Closed && Math.Abs(twiceArea) > 1e-12
            ? new VisionPoint2D(origin.X + momentX / twiceArea / 3, origin.Y + momentY / twiceArea / 3)
            : new VisionPoint2D(origin.X + meanX, origin.Y + meanY);
    }

    private static void Add(ref double sum, ref double compensation, double value)
    {
        var corrected = value - compensation;
        var next = sum + corrected;
        compensation = (next - sum) - corrected;
        sum = next;
    }
}
