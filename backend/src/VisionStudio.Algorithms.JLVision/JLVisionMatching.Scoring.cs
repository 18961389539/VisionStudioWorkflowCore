using System.Runtime.InteropServices;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Algorithms;

// 2026-11-12 从单文件 JLVisionMatching.cs（2809 行）按域拆出，纯移动、未改方法体。
// 候选打分：训练对比度参考、候选分数、重叠度、SSD，以及 JLVisionLib 算子参数的薄包装。
internal static partial class JLVisionMatching
{
    private static double Overlap(VisionRectangle2D a, VisionRectangle2D b)
    {
        var intersection = Math.Max(0, Math.Min(a.X + a.Width, b.X + b.Width) - Math.Max(a.X, b.X)) * Math.Max(0, Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y));
        return intersection / Math.Max(1e-9, a.Width * a.Height + b.Width * b.Height - intersection);
    }

    private static Mat DecodeGrayscaleImage(string encodedImage, string label)
    {
        if (string.IsNullOrWhiteSpace(encodedImage))
            throw new InvalidOperationException("Contrast fraction needs the lossless original training image. Reopen the shape node, fetch its training image, and retrain it before using this threshold.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encodedImage); }
        catch (FormatException ex) { throw new InvalidOperationException($"The {label} is invalid.", ex); }
        using var decoded = Cv2.ImDecode(bytes, ImreadModes.Unchanged);
        if (decoded.Empty()) throw new InvalidOperationException($"The {label} could not be decoded.");
        var gray = new Mat();
        try
        {
            if (decoded.Channels() == 1) decoded.CopyTo(gray);
            else if (decoded.Channels() == 3) Cv2.CvtColor(decoded, gray, ColorConversionCodes.BGR2GRAY);
            else if (decoded.Channels() == 4) Cv2.CvtColor(decoded, gray, ColorConversionCodes.BGRA2GRAY);
            else throw new InvalidOperationException($"The {label} must have 1, 3, or 4 channels.");
            return gray;
        }
        catch { gray.Dispose(); throw; }
    }

    private static ShapeContrastReference CreateContrastReference(JlShapeModel model, Mat? trainingImage,
        double trainingOriginX, double trainingOriginY)
    {
        using var contours = model.GetShapeModelContours(1);
        var points = ExtractShapeContours(contours).SelectMany(contour => contour).ToArray();
        if (points.Length == 0) throw new InvalidOperationException("The shape model contains no contour points for contrast measurement.");
        var stride = Math.Max(1, (int)Math.Ceiling(points.Length / 1024d));
        var samples = points.Where((_, index) => index % stride == 0).ToArray();
        var trainingMap = trainingImage is null ? null : GradientContrastMap.Build(trainingImage);
        var trainingMean = trainingMap is null ? 0 : MeanPointContrast(trainingMap, samples,
            point => (point.X + trainingOriginX, point.Y + trainingOriginY));
        if (trainingImage is not null && trainingMean <= 1e-6)
            throw new InvalidOperationException("The stored training image has no measurable contrast along the shape-model features.");
        return new(samples, trainingMean, trainingOriginX, trainingOriginY);
    }

    private static double MeasureCandidateContrast(GradientContrastMap contrastMap, ShapeContrastReference reference,
        double poseX, double poseY, double angle, double scaleX, double scaleY)
    {
        var cos = Math.Cos(angle);
        var sin = Math.Sin(angle);
        return MeanPointContrast(contrastMap, reference.Points, point =>
            (poseX + cos * scaleX * point.X + sin * scaleY * point.Y,
             poseY - sin * scaleX * point.X + cos * scaleY * point.Y));
    }

    private static double MeanPointContrast(GradientContrastMap contrastMap, IReadOnlyList<ShapeFeaturePoint> points,
        Func<ShapeFeaturePoint, (double X, double Y)> project)
    {
        if (points.Count == 0) return 0;
        double total = 0;
        foreach (var point in points)
        {
            var position = project(point);
            total += contrastMap.Sample(position.X, position.Y);
        }
        return total / points.Count;
    }

    /// <summary>
    /// 预计算的梯度幅值 3×3 邻域最大值表。一次 Sobel/幅值/膨胀，之后每个候选的每个采样点只做一次
    /// 托管数组查表，不再跨 native 边界读取 9 个邻域像素。边界语义与旧实现一致：越界邻域本就跳过，
    /// 这里把边界像素标记为 -1，最大滤波会自然忽略它们。
    /// </summary>
    private sealed class GradientContrastMap
    {
        private readonly double[] _values;
        private readonly int _cols;
        private readonly int _rows;

        private GradientContrastMap(double[] values, int cols, int rows)
            => (_values, _cols, _rows) = (values, cols, rows);

        public static GradientContrastMap Build(Mat gray)
        {
            var rows = gray.Rows;
            var cols = gray.Cols;
            using var gx = new Mat();
            using var gy = new Mat();
            Cv2.Sobel(gray, gx, MatType.CV_64F, 1, 0, ksize: 1);
            Cv2.Sobel(gray, gy, MatType.CV_64F, 0, 1, ksize: 1);
            using var magnitude = new Mat();
            Cv2.Magnitude(gx, gy, magnitude);
            if (rows > 2 && cols > 2)
            {
                using var border = new Mat(rows, cols, MatType.CV_8UC1, Scalar.All(255));
                Cv2.Rectangle(border, new Rect(1, 1, cols - 2, rows - 2), Scalar.All(0), -1);
                magnitude.SetTo(Scalar.All(-1), border);
            }
            else
            {
                magnitude.SetTo(Scalar.All(-1));
            }
            Cv2.Threshold(magnitude, magnitude, 255, 255, ThresholdTypes.Trunc);
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
            using var dilated = new Mat();
            Cv2.Dilate(magnitude, dilated, kernel, anchor: null, iterations: 1,
                borderType: BorderTypes.Constant, borderValue: Scalar.All(-1));
            var values = new double[checked(rows * cols)];
            Marshal.Copy(dilated.Data, values, 0, values.Length);
            return new GradientContrastMap(values, cols, rows);
        }

        public double Sample(double x, double y)
        {
            var px = (int)Math.Round(x);
            var py = (int)Math.Round(y);
            if ((uint)px >= (uint)_cols || (uint)py >= (uint)_rows) return 0;
            var value = _values[py * _cols + px];
            return value < 0 ? 0 : value;
        }
    }

    private static double CandidateScore(ShapeMatchCandidate candidate, bool scoreUsingClutter) =>
        scoreUsingClutter && candidate.ClutterScore is { } clutter
            ? candidate.Score * (1 - Math.Clamp(clutter, 0, 1))
            : candidate.Score;

    private static JlTuple CreateShapeSearchSubPixel(int maxDeformationPx, bool clutterEnabled, bool subpixel) =>
        !subpixel
            ? new JlTuple("none")
            : maxDeformationPx > 0
                ? new JlTuple(new[] { "least_squares", $"max_deformation {maxDeformationPx}" })
                : new JlTuple(clutterEnabled ? "interpolation" : "least_squares");

    private static JlTuple CreateShapeSearchMinScore(double minScore, double maxClutterScore, bool clutterEnabled) =>
        new(clutterEnabled ? new[] { minScore, maxClutterScore } : new[] { minScore });

    private static void FindShapeWithOptions(JlImage image, JlShapeModel model, double angleStart, double angleExtent,
        double minScore, double maxClutterScore, int numMatches, int numLevels, int maxDeformationPx, bool clutterEnabled,
        double maxOverlap, double greediness, bool subpixel, out JlTuple rows, out JlTuple columns, out JlTuple angles, out JlTuple scores)
    {
        using var minimumScores = CreateShapeSearchMinScore(minScore, maxClutterScore, clutterEnabled);
        using var subPixel = CreateShapeSearchSubPixel(maxDeformationPx, clutterEnabled, subpixel);
        using var levels = new JlTuple(numLevels);
        using var modelId = new JlTuple(model);
        using var start = new JlTuple(angleStart);
        using var extent = new JlTuple(angleExtent);
        using var matches = new JlTuple(numMatches);
        using var overlap = new JlTuple(maxOverlap);
        using var searchGreediness = new JlTuple(greediness);
        JlOperatorSet.FindShapeModel(image, modelId, start, extent, minimumScores, matches, overlap, subPixel,
            levels, searchGreediness, out rows, out columns, out angles, out scores);
    }

    private static void FindScaledShapeWithOptions(JlImage image, JlShapeModel model, double angleStart, double angleExtent,
        double scaleMin, double scaleMax, double minScore, double maxClutterScore, int numMatches, int numLevels,
        int maxDeformationPx, bool clutterEnabled, double maxOverlap, double greediness, bool subpixel, out JlTuple rows, out JlTuple columns, out JlTuple angles,
        out JlTuple scales, out JlTuple scores)
    {
        using var minimumScores = CreateShapeSearchMinScore(minScore, maxClutterScore, clutterEnabled);
        using var subPixel = CreateShapeSearchSubPixel(maxDeformationPx, clutterEnabled, subpixel);
        using var levels = new JlTuple(numLevels);
        using var modelId = new JlTuple(model);
        using var start = new JlTuple(angleStart);
        using var extent = new JlTuple(angleExtent);
        using var minimumScale = new JlTuple(scaleMin);
        using var maximumScale = new JlTuple(scaleMax);
        using var matches = new JlTuple(numMatches);
        using var overlap = new JlTuple(maxOverlap);
        using var searchGreediness = new JlTuple(greediness);
        JlOperatorSet.FindScaledShapeModel(image, modelId, start, extent, minimumScale, maximumScale, minimumScores,
            matches, overlap, subPixel, levels, searchGreediness, out rows, out columns, out angles, out scales, out scores);
    }

    private static void FindAnisoShapeWithOptions(JlImage image, JlShapeModel model, double angleStart, double angleExtent,
        double scaleYMin, double scaleYMax, double scaleXMin, double scaleXMax, double minScore, double maxClutterScore,
        int numMatches, int numLevels, int maxDeformationPx, bool clutterEnabled, double maxOverlap, double greediness, bool subpixel, out JlTuple rows,
        out JlTuple columns, out JlTuple angles, out JlTuple scaleY, out JlTuple scaleX, out JlTuple scores)
    {
        using var minimumScores = CreateShapeSearchMinScore(minScore, maxClutterScore, clutterEnabled);
        using var subPixel = CreateShapeSearchSubPixel(maxDeformationPx, clutterEnabled, subpixel);
        using var levels = new JlTuple(numLevels);
        using var modelId = new JlTuple(model);
        using var start = new JlTuple(angleStart);
        using var extent = new JlTuple(angleExtent);
        using var yMin = new JlTuple(scaleYMin);
        using var yMax = new JlTuple(scaleYMax);
        using var xMin = new JlTuple(scaleXMin);
        using var xMax = new JlTuple(scaleXMax);
        using var matches = new JlTuple(numMatches);
        using var overlap = new JlTuple(maxOverlap);
        using var searchGreediness = new JlTuple(greediness);
        JlOperatorSet.FindAnisoShapeModel(image, modelId, start, extent, yMin, yMax, xMin, xMax, minimumScores,
            matches, overlap, subPixel, levels, searchGreediness, out rows, out columns, out angles, out scaleY, out scaleX, out scores);
    }

    private static double Ssd(JlImage scene, JlImage template, double x, double y, double angle, double originX, double originY)
    {
        using var source = JLVisionImages.ToMat(scene); template.GetImageSize(out int width, out int height);
        using var inverse = new Mat(2, 3, MatType.CV_64FC1); var c = Math.Cos(angle); var s = Math.Sin(angle);
        inverse.Set(0, 0, c); inverse.Set(0, 1, -s); inverse.Set(0, 2, originX - c * x + s * y);
        inverse.Set(1, 0, s); inverse.Set(1, 1, c); inverse.Set(1, 2, originY - s * x - c * y);
        using var aligned = new Mat(); JLVisionOperators.WarpAffine(source, aligned, inverse, new(width, height));
        using var alignedImage = JLVisionImages.FromMat(aligned); using var ar = alignedImage.ConvertImageType("real"); using var tr = template.ConvertImageType("real");
        using var difference = ar.SubImage(tr, 1d, 0d); using var squared = difference.MultImage(difference, 1d, 0d);
        using var a2 = ar.MultImage(ar, 1d, 0d); using var t2 = tr.MultImage(tr, 1d, 0d); using var domain = tr.GetDomain();
        var energy = Math.Sqrt(a2.Intensity(domain, out double _) * t2.Intensity(domain, out double _));
        return energy > 0 ? 1 - Math.Clamp(squared.Intensity(domain, out double _) / energy, 0, 1) : 0;
    }

    /// <summary>
    /// NCC 模式（raw intensity cosine similarity）：不做去均值，只对能量归一化。
    /// 对对比度增益不敏感、对亮度偏移敏感；结果钳制到 0..1 并保持 higher-is-better 契约。
    /// </summary>
    private static double NormalizedCorrelation(JlImage scene, JlImage template, double x, double y, double angle, double originX, double originY)
    {
        using var source = JLVisionImages.ToMat(scene);
        template.GetImageSize(out int width, out int height);
        using var inverse = new Mat(2, 3, MatType.CV_64FC1);
        var c = Math.Cos(angle); var s = Math.Sin(angle);
        inverse.Set(0, 0, c); inverse.Set(0, 1, -s); inverse.Set(0, 2, originX - c * x + s * y);
        inverse.Set(1, 0, s); inverse.Set(1, 1, c); inverse.Set(1, 2, originY - s * x - c * y);
        using var aligned = new Mat();
        JLVisionOperators.WarpAffine(source, aligned, inverse, new(width, height));
        using var alignedImage = JLVisionImages.FromMat(aligned);
        using var ar = alignedImage.ConvertImageType("real");
        using var tr = template.ConvertImageType("real");
        using var product = ar.MultImage(tr, 1d, 0d);
        using var a2 = ar.MultImage(ar, 1d, 0d);
        using var t2 = tr.MultImage(tr, 1d, 0d);
        using var domain = tr.GetDomain();
        var dot = product.Intensity(domain, out double _);
        var energy = Math.Sqrt(a2.Intensity(domain, out double _) * t2.Intensity(domain, out double _));
        return energy > 1e-9 ? Math.Clamp(dot / energy, 0, 1) : 0;
    }

    /// <summary>
    /// 模板在有效掩膜区域内的方差与有效掩膜占比。纯色/低纹理模板的 NCC 响应没有定义，
    /// 提前统计出来用于 lowTexturePolicy 报错或降权，并作为统一输出 templateVariance/validMaskRatio。
    /// </summary>
    private static (double Variance, double ValidMaskRatio, int ValidPixels) TemplateMaskStatistics(
        Mat templateBuffer, VisionRoi? templateRoi, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var mask = new Mat(templateBuffer.Height, templateBuffer.Width, MatType.CV_8UC1, Scalar.All(255));
        if (templateRoi is not null)
        {
            mask.SetTo(Scalar.All(0));
            FillRoiMask(mask, templateRoi, new Rect(0, 0, templateBuffer.Width, templateBuffer.Height), token);
        }
        var validPixels = Cv2.CountNonZero(mask);
        if (validPixels < 16)
            throw new InvalidOperationException("Template mask must cover at least 16 pixels.");
        var validMaskRatio = validPixels / (double)(templateBuffer.Width * templateBuffer.Height);
        Cv2.MeanStdDev(templateBuffer, out _, out var stddev, mask);
        return (stddev.Val0 * stddev.Val0, validMaskRatio, validPixels);
    }

    /// <summary>
    /// 遮挡比例估计：把场景按最优位姿对齐回模板坐标系，用最小二乘拟合亮度/对比度
    /// (scene ≈ gain * template + offset) 后统计残差超过 occlusionThreshold 的有效像素占比。
    /// 对亮度/对比度变化鲁棒；模板方差为零或有效像素不足时返回 0。
    /// </summary>
    private static (double OcclusionRatio, double ResidualRms, int ValidPixels) EstimateTemplateOcclusion(
        Mat sceneGray, Mat templateGray, VisionRoi? templateRoi, ShapeMatchCandidate candidate,
        double sceneX, double sceneY, double residualThreshold, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var width = Math.Max(1, candidate.Width);
        var height = Math.Max(1, candidate.Height);
        if (sceneX < -width || sceneY < -height || sceneX > sceneGray.Width + width || sceneY > sceneGray.Height + height)
            return (0, 0, 0);
        using var scaledTemplate = new Mat();
        if (width == templateGray.Width && height == templateGray.Height && Math.Abs(candidate.ScaleX - 1d) < 1e-9)
            templateGray.CopyTo(scaledTemplate);
        else
            Cv2.Resize(templateGray, scaledTemplate, new Size(width, height), 0, 0,
                candidate.ScaleX < 1d ? InterpolationFlags.Area : InterpolationFlags.Linear);
        using var mask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(255));
        if (templateRoi is not null)
        {
            using var baseMask = new Mat(templateGray.Height, templateGray.Width, MatType.CV_8UC1, Scalar.All(0));
            FillRoiMask(baseMask, templateRoi, new Rect(0, 0, templateGray.Width, templateGray.Height), token);
            if (width == templateGray.Width && height == templateGray.Height) baseMask.CopyTo(mask);
            else Cv2.Resize(baseMask, mask, new Size(width, height), 0, 0, InterpolationFlags.Nearest);
        }
        using var inverse = new Mat(2, 3, MatType.CV_64FC1);
        var c = Math.Cos(candidate.Angle); var s = Math.Sin(candidate.Angle);
        inverse.Set(0, 0, c); inverse.Set(0, 1, -s);
        inverse.Set(0, 2, candidate.OriginX - c * sceneX + s * sceneY);
        inverse.Set(1, 0, s); inverse.Set(1, 1, c);
        inverse.Set(1, 2, candidate.OriginY - s * sceneX - c * sceneY);
        using var aligned = new Mat();
        JLVisionOperators.WarpAffine(sceneGray, aligned, inverse, new Size(width, height));

        double sumT = 0, sumA = 0, sumTT = 0, sumTA = 0;
        var count = 0;
        for (var y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (var x = 0; x < width; x++)
            {
                if (mask.At<byte>(y, x) == 0) continue;
                double t = scaledTemplate.At<byte>(y, x);
                double a = aligned.At<byte>(y, x);
                sumT += t; sumA += a; sumTT += t * t; sumTA += t * a;
                count++;
            }
        }
        if (count < 16) return (0, 0, count);
        var meanT = sumT / count; var meanA = sumA / count;
        var varianceT = sumTT / count - meanT * meanT;
        if (varianceT <= 1e-9) return (0, 0, count);
        var covariance = sumTA / count - meanT * meanA;
        var gain = covariance / varianceT;
        var offset = meanA - gain * meanT;
        double residualSquares = 0;
        var occluded = 0;
        for (var y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (var x = 0; x < width; x++)
            {
                if (mask.At<byte>(y, x) == 0) continue;
                double t = scaledTemplate.At<byte>(y, x);
                double a = aligned.At<byte>(y, x);
                var residual = a - (gain * t + offset);
                residualSquares += residual * residual;
                if (Math.Abs(residual) > residualThreshold) occluded++;
            }
        }
        return (Math.Clamp(occluded / (double)count, 0, 1), Math.Sqrt(residualSquares / count), count);
    }
}
