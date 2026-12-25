using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>
/// InspectionRun（defect.glueBead / defect.scratch / match.modelQuality 等）的非绘图/非IO OpenCV 算法封装。
/// </summary>
internal static class InspectionNodeAlgorithms
{
    public static (int Components, int Ends, int Branches) BuildGlueBeadSkeletonAndTopology(
        Mat gray, double threshold, Mat beadMask, Mat skeleton, CancellationToken token)
    {
        using var mask = new Mat();
        using var labels = new Mat();
        Cv2.Threshold(gray, mask, threshold - 1, 255, ThresholdTypes.Binary);
        var components = Cv2.ConnectedComponents(mask, labels) - 1;
        mask.CopyTo(beadMask);
        Cv2.XImgProc.Thinning(mask, skeleton);
        int ends = 0, branches = 0;
        Point[] ring = [new(-1, -1), new(0, -1), new(1, -1), new(1, 0), new(1, 1), new(0, 1), new(-1, 1), new(-1, 0)];
        int cols = gray.Cols, rows = gray.Rows;
        bool On(int x, int y) => (uint)x < cols && (uint)y < rows && skeleton.At<byte>(y, x) != 0;
        for (int y = 0; y < rows; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < cols; x++)
            {
                if (!On(x, y)) continue;
                int runs = 0;
                var last = On(x - 1, y);
                foreach (var d in ring)
                {
                    var current = On(x + d.X, y + d.Y);
                    if (current && !last) runs++;
                    last = current;
                }
                if (runs == 1) ends++;
                if (runs > 2) branches++;
            }
        }
        return (components, ends, branches);
    }

    public static int CountNonZero(Mat mat) => Cv2.CountNonZero(mat);

    public static (double Mean, double Min, double Max) MeasureGlueBeadWidth(Mat beadMask, Mat skeleton)
    {
        using var dist = new Mat();
        Cv2.DistanceTransform(beadMask, dist, DistanceTypes.L2, DistanceTransformMasks.Precise);
        double widthSum = 0, widthMin = double.MaxValue, widthMax = 0;
        var widthCount = 0;
        for (int y = 0; y < skeleton.Rows; y++)
        for (int x = 0; x < skeleton.Cols; x++)
        {
            if (skeleton.At<byte>(y, x) == 0) continue;
            var w = dist.At<float>(y, x) * 2;
            if (w <= 0) continue;
            widthSum += w;
            if (w < widthMin) widthMin = w;
            if (w > widthMax) widthMax = w;
            widthCount++;
        }
        var widthMean = widthCount > 0 ? widthSum / widthCount : 0;
        if (widthCount == 0) widthMin = 0;
        return (widthMean, widthMin, widthMax);
    }

    public static int CountConnectedComponents(Mat mask)
    {
        using var labels = new Mat();
        return Cv2.ConnectedComponents(mask, labels) - 1;
    }

    public static Mat ToGray8(Mat mat)
    {
        var gray = new Mat();
        try
        {
            if (mat.Channels() == 1)
            {
                if (mat.Depth() == MatType.CV_8U) mat.CopyTo(gray);
                else mat.ConvertTo(gray, MatType.CV_8U, mat.Depth() == MatType.CV_16U ? 1.0 / 257.0 : 255.0);
            }
            else if (mat.Channels() == 3)
            {
                using var bgr = mat.Depth() == MatType.CV_8U ? mat.Clone() : new Mat();
                if (mat.Depth() != MatType.CV_8U) mat.ConvertTo(bgr, MatType.CV_8U, mat.Depth() == MatType.CV_16U ? 1.0 / 257.0 : 255.0);
                Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
            }
            else if (mat.Channels() == 4)
            {
                using var bgra = mat.Depth() == MatType.CV_8U ? mat.Clone() : new Mat();
                if (mat.Depth() != MatType.CV_8U) mat.ConvertTo(bgra, MatType.CV_8U, mat.Depth() == MatType.CV_16U ? 1.0 / 257.0 : 255.0);
                Cv2.CvtColor(bgra, gray, ColorConversionCodes.BGRA2GRAY);
            }
            else
            {
                throw new InvalidOperationException("referenceImage must have 1, 3, or 4 channels.");
            }
            return gray;
        }
        catch { gray.Dispose(); throw; }
    }

    public static Mat GrayToBgr(Mat gray)
    {
        var overlay = new Mat();
        try
        {
            Cv2.CvtColor(gray, overlay, ColorConversionCodes.GRAY2BGR);
            return overlay;
        }
        catch
        {
            overlay.Dispose();
            throw;
        }
    }

    public static void DrawArrowedLine(
        Mat image, Point pt1, Point pt2, Scalar color, int thickness = 1,
        LineTypes lineType = LineTypes.Link8, int shift = 0, double tipLength = 0.1)
        => Cv2.ArrowedLine(image, pt1, pt2, color, thickness, lineType, shift, tipLength);

    public static List<double> ComputePyramidEdgeRatios(Mat gray, int levels, double contrast, CancellationToken token)
    {
        var ratios = new List<double>(levels);
        using var edges = new Mat();
        for (int i = 0; i < levels; i++)
        {
            token.ThrowIfCancellationRequested();
            using var level = new Mat();
            Cv2.Resize(gray, level, new Size(gray.Width >> i, gray.Height >> i), 0, 0, InterpolationFlags.Area);
            Cv2.Canny(level, edges, contrast, 2 * contrast);
            ratios.Add(Cv2.CountNonZero(edges) / (double)level.Total());
        }
        return ratios;
    }
}
