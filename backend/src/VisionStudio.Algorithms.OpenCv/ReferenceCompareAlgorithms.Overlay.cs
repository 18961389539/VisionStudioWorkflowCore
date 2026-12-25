using OpenCvSharp;

namespace VisionStudio.Algorithms;

public static partial class ReferenceCompareOperations
{
    public static List<VisionPoint2D> ExtractExternalContour(
        VisionRegionComponent component, int x, int y, int width, int height, int canvasWidth, int canvasHeight)
    {
        using var cell = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        foreach (var run in component.Runs)
        {
            var row = run.Row - y;
            if ((uint)row >= (uint)height) continue;
            for (var column = run.StartColumn; column <= run.EndColumn; column++)
            {
                var col = column - x;
                if ((uint)col < (uint)width) cell.Set(row, col, (byte)255);
            }
        }
        Cv2.FindContours(cell, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        if (contours.Length == 0) return [];
        var best = contours.OrderByDescending(contour => contour.Length).First();
        var stride = Math.Max(1, (int)Math.Ceiling(best.Length / 256.0));
        var result = new List<VisionPoint2D>();
        for (var i = 0; i < best.Length; i += stride)
        {
            var pointX = Math.Clamp(best[i].X + x, 0, canvasWidth - 1);
            var pointY = Math.Clamp(best[i].Y + y, 0, canvasHeight - 1);
            result.Add(new VisionPoint2D(pointX, pointY));
        }
        return result;
    }

    public static Mat EnsureBgr(Mat source8)
    {
        var overlay = new Mat();
        try
        {
            if (source8.Channels() == 1) Cv2.CvtColor(source8, overlay, ColorConversionCodes.GRAY2BGR);
            else if (source8.Channels() == 4) Cv2.CvtColor(source8, overlay, ColorConversionCodes.BGRA2BGR);
            else source8.CopyTo(overlay);
            return overlay;
        }
        catch
        {
            overlay.Dispose();
            throw;
        }
    }

    public static void DrawMaskContours(Mat target, byte[] mask, int width, int height, Scalar color, int thickness = 1)
    {
        using var maskMat = new Mat(height, width, MatType.CV_8UC1);
        maskMat.SetArray(mask);
        Cv2.FindContours(maskMat, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (var contour in contours)
            Cv2.DrawContours(target, new[] { contour }, -1, color, thickness);
    }
}
