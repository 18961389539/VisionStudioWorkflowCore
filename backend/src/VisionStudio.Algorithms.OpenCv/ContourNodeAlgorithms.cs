using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal readonly record struct ContourFilterMetrics(
    double Rectangularity,
    double AspectRatio,
    double Convexity,
    double AngleDeg,
    int HoleCount,
    double CenterX,
    double CenterY);

/// <summary>
/// contour.extract / contour.filter / contour.properties 的 OpenCV 实现细节：
/// 4-连通标签图、梯度、掩膜求交、筛选几何指标与像素面积栅格化。
/// </summary>
internal static class ContourNodeAlgorithms
{
    public static int ConnectedComponents4WithStats(Mat analysis, Mat labels, Mat stats, Mat centroids)
        => Cv2.ConnectedComponentsWithStats(analysis, labels, stats, centroids, PixelConnectivity.Connectivity4, MatType.CV_32S);

    public static void ThresholdBinary(Mat source, Mat destination)
        => Cv2.Threshold(source, destination, 0, 255, ThresholdTypes.Binary);

    public static void BitwiseAnd(Mat first, Mat second, Mat destination)
        => Cv2.BitwiseAnd(first, second, destination);

    public static void ComputeGradient(Mat gray8, Mat gradX, Mat gradY, Mat gradMag)
    {
        Cv2.Sobel(gray8, gradX, MatType.CV_32F, 1, 0, 3);
        Cv2.Sobel(gray8, gradY, MatType.CV_32F, 0, 1, 3);
        Cv2.Magnitude(gradX, gradY, gradMag);
    }

    public static ContourFilterMetrics ComputeFilterMetrics(VisionContour contour, int holeCount)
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

    public static double ContourArea(Point[] contour, bool oriented = false) => Cv2.ContourArea(contour, oriented);

    public static double ArcLength(Point[] contour, bool closed = true) => Cv2.ArcLength(contour, closed);

    public static void MinEnclosingCircle(Point[] points, out Point2f center, out float radius)
        => Cv2.MinEnclosingCircle(points, out center, out radius);

    public static Rect BoundingRect(Point[] points) => Cv2.BoundingRect(points);

    public static void FindContours(
        Mat image,
        out Point[][] contours,
        out HierarchyIndex[] hierarchy,
        RetrievalModes mode,
        ContourApproximationModes method)
        => Cv2.FindContours(image, out contours, out hierarchy, mode, method);

    public static double ComputePixelArea(IReadOnlyList<VisionPoint2D> points, double minX, double minY, double maxX, double maxY, double fallbackArea)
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
}
