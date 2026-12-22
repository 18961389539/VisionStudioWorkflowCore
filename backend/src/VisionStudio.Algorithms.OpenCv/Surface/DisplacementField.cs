using OpenCvSharp;

namespace VisionStudio.Algorithms.OpenCv.Surface;

public sealed record DisplacementFieldResult(
    Mat DxMap,
    Mat DyMap,
    Mat ValidMask,
    Mat ConfidenceMap,
    double MaxDisplacement,
    double P95Displacement,
    int ValidGridCount,
    int TotalGridCount) : IDisposable
{
    public void Dispose()
    {
        DxMap.Dispose();
        DyMap.Dispose();
        ValidMask.Dispose();
        ConfidenceMap.Dispose();
    }
}

public static class DisplacementField
{
    public static DisplacementFieldResult Compute(
        Mat imageGrayFloat,
        Mat referenceGrayFloat,
        Mat? domainMask,
        double[]? initialTransform,
        int gridStep = 8,
        int windowSize = 21,
        int maxShift = 8,
        double minTexture = 5.0,
        double maxForwardBackwardError = 1.0,
        double minNccScore = 0.4,
        CancellationToken cancellationToken = default)
    {
        if (imageGrayFloat.Empty() || referenceGrayFloat.Empty() || imageGrayFloat.Size() != referenceGrayFloat.Size())
            throw new ArgumentException("image and reference must be non-empty and equal size.");
        if (gridStep < 1 || windowSize < 5 || (windowSize % 2) == 0 || maxShift < 1)
            throw new ArgumentException("gridStep >= 1, odd windowSize >= 5, and maxShift >= 1 are required.");

        var w = imageGrayFloat.Cols;
        var h = imageGrayFloat.Rows;

        Mat? warpedRefOwned = null;
        Mat? overlapMaskOwned = null;
        Mat refAligned = referenceGrayFloat;
        try
        {
            if (initialTransform is { Length: 6 })
            {
                using var warp = new Mat(2, 3, MatType.CV_64FC1);
                warp.Set(0, 0, initialTransform[0]);
                warp.Set(0, 1, initialTransform[1]);
                warp.Set(0, 2, initialTransform[2]);
                warp.Set(1, 0, initialTransform[3]);
                warp.Set(1, 1, initialTransform[4]);
                warp.Set(1, 2, initialTransform[5]);

                warpedRefOwned = new Mat();
                Cv2.WarpAffine(referenceGrayFloat, warpedRefOwned, warp, new Size(w, h),
                    InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(0));
                refAligned = warpedRefOwned;

                using var ones = new Mat(h, w, MatType.CV_8UC1, Scalar.All(255));
                overlapMaskOwned = new Mat();
                Cv2.WarpAffine(ones, overlapMaskOwned, warp, new Size(w, h),
                    InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
            }

            var dxMap = new Mat(h, w, MatType.CV_32FC1, Scalar.All(0));
            var dyMap = new Mat(h, w, MatType.CV_32FC1, Scalar.All(0));
            var validMask = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
            var confMap = new Mat(h, w, MatType.CV_32FC1, Scalar.All(0));

            var halfWin = windowSize / 2;
            var margin = halfWin + maxShift;
            var magnitudes = new List<double>();
            var totalGrid = 0;
            var validGrid = 0;

            using var nccResult = new Mat();
            using var nccBwd = new Mat();

            for (var gy = margin; gy < h - margin; gy += gridStep)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (var gx = margin; gx < w - margin; gx += gridStep)
                {
                    totalGrid++;

                    if (domainMask is not null && domainMask.At<byte>(gy, gx) == 0) continue;
                    if (overlapMaskOwned is not null && overlapMaskOwned.At<byte>(gy, gx) == 0) continue;

                    var tplRect = new Rect(gx - halfWin, gy - halfWin, windowSize, windowSize);
                    var searchRect = new Rect(gx - halfWin - maxShift, gy - halfWin - maxShift,
                        windowSize + 2 * maxShift, windowSize + 2 * maxShift);

                    using var refPatch = new Mat(refAligned, tplRect);
                    Cv2.MeanStdDev(refPatch, out _, out var refStd);
                    if (refStd.Val0 < minTexture) continue;

                    using var imgSearch = new Mat(imageGrayFloat, searchRect);
                    Cv2.MeanStdDev(imgSearch, out _, out var imgStd);
                    if (imgStd.Val0 < minTexture) continue;

                    // Forward NCC: find refPatch in imgSearch
                    Cv2.MatchTemplate(imgSearch, refPatch, nccResult, TemplateMatchModes.CCoeffNormed);
                    Cv2.MinMaxLoc(nccResult, out _, out double maxVal, out _, out Point maxLoc);
                    if (!double.IsFinite(maxVal) || maxVal < minNccScore) continue;

                    var (subX, subY) = RefinePeak2D(nccResult, maxLoc.X, maxLoc.Y);
                    var dx = (maxLoc.X + subX) - maxShift;
                    var dy = (maxLoc.Y + subY) - maxShift;

                    // Backward NCC consistency check
                    var bx = (int)Math.Round(gx + dx);
                    var by = (int)Math.Round(gy + dy);
                    if (bx < margin || bx >= w - margin || by < margin || by >= h - margin) continue;

                    var bwdTplRect = new Rect(bx - halfWin, by - halfWin, windowSize, windowSize);
                    var bwdSearchRect = new Rect(bx - halfWin - maxShift, by - halfWin - maxShift,
                        windowSize + 2 * maxShift, windowSize + 2 * maxShift);
                    using var imgPatch = new Mat(imageGrayFloat, bwdTplRect);
                    using var refSearch = new Mat(refAligned, bwdSearchRect);

                    Cv2.MatchTemplate(refSearch, imgPatch, nccBwd, TemplateMatchModes.CCoeffNormed);
                    Cv2.MinMaxLoc(nccBwd, out _, out double bwdMaxVal, out _, out Point bwdMaxLoc);
                    if (!double.IsFinite(bwdMaxVal) || bwdMaxVal < minNccScore) continue;

                    var (bSubX, bSubY) = RefinePeak2D(nccBwd, bwdMaxLoc.X, bwdMaxLoc.Y);
                    var bdx = (bwdMaxLoc.X + bSubX) - maxShift;
                    var bdy = (bwdMaxLoc.Y + bSubY) - maxShift;

                    // Forward + Backward should return to ~(gx, gy): |(bx + bdx) - gx| <= maxFB
                    var fbErr = Math.Sqrt(Math.Pow((bx + bdx) - gx, 2) + Math.Pow((by + bdy) - gy, 2));
                    if (fbErr > maxForwardBackwardError) continue;

                    validGrid++;
                    var mag = Math.Sqrt(dx * dx + dy * dy);
                    magnitudes.Add(mag);

                    // Fill gridStep cell around (gx, gy) without interpolating across invalid zones
                    var rHalf = gridStep / 2;
                    var y0 = Math.Max(0, gy - rHalf);
                    var y1 = Math.Min(h - 1, gy + (gridStep - rHalf - 1));
                    var x0 = Math.Max(0, gx - rHalf);
                    var x1 = Math.Min(w - 1, gx + (gridStep - rHalf - 1));
                    for (var py = y0; py <= y1; py++)
                    {
                        for (var px = x0; px <= x1; px++)
                        {
                            if (domainMask is not null && domainMask.At<byte>(py, px) == 0) continue;
                            if (overlapMaskOwned is not null && overlapMaskOwned.At<byte>(py, px) == 0) continue;
                            dxMap.Set(py, px, (float)dx);
                            dyMap.Set(py, px, (float)dy);
                            validMask.Set(py, px, (byte)255);
                            confMap.Set(py, px, (float)Math.Min(maxVal, bwdMaxVal));
                        }
                    }
                }
            }

            magnitudes.Sort();
            var maxDisp = magnitudes.Count > 0 ? magnitudes[^1] : 0.0;
            var p95Disp = magnitudes.Count > 0 ? magnitudes[(int)Math.Floor((magnitudes.Count - 1) * 0.95)] : 0.0;

            return new DisplacementFieldResult(dxMap, dyMap, validMask, confMap, maxDisp, p95Disp, validGrid, totalGrid);
        }
        finally
        {
            warpedRefOwned?.Dispose();
            overlapMaskOwned?.Dispose();
        }
    }

    public static Mat RenderOverlay(Mat gray8, Mat validMask, Mat dxMap, Mat dyMap, int gridStep, double defThresh)
    {
        var overlayMat = new Mat();
        Cv2.CvtColor(gray8, overlayMat, ColorConversionCodes.GRAY2BGR);
        var h = gray8.Rows;
        var w = gray8.Cols;
        for (var y = gridStep; y < h - gridStep; y += gridStep)
        {
            for (var x = gridStep; x < w - gridStep; x += gridStep)
            {
                if (validMask.At<byte>(y, x) == 0) continue;
                var dx = dxMap.At<float>(y, x);
                var dy = dyMap.At<float>(y, x);
                var mag = Math.Sqrt(dx * dx + dy * dy);
                var color = mag > defThresh ? new Scalar(0, 0, 255) : new Scalar(0, 255, 0);
                Cv2.ArrowedLine(overlayMat, new Point(x, y), new Point((int)Math.Round(x + dx * 2), (int)Math.Round(y + dy * 2)), color, 1);
            }
        }
        return overlayMat;
    }

    private static (double SubX, double SubY) RefinePeak2D(Mat score, int px, int py)
    {
        double sx = 0, sy = 0;
        if (px > 0 && px < score.Cols - 1)
        {
            var l = score.At<float>(py, px - 1);
            var c = score.At<float>(py, px);
            var r = score.At<float>(py, px + 1);
            var d = l - 2.0 * c + r;
            if (Math.Abs(d) > 1e-9) sx = Math.Clamp(0.5 * (l - r) / d, -0.5, 0.5);
        }
        if (py > 0 && py < score.Rows - 1)
        {
            var u = score.At<float>(py - 1, px);
            var c = score.At<float>(py, px);
            var b = score.At<float>(py + 1, px);
            var d = u - 2.0 * c + b;
            if (Math.Abs(d) > 1e-9) sy = Math.Clamp(0.5 * (u - b) / d, -0.5, 0.5);
        }
        return (sx, sy);
    }
}
