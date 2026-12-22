using System.Diagnostics;
using System.Text.Json;
using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>
/// image.stitch 的特征拼接、外参单应拼接、重叠误差/接缝提取与曝光补偿算法层。
/// 节点执行器只负责参数校验、输入输出装配和诊断契约。
/// </summary>
internal static class ImageStitchNodeAlgorithms
{
    internal sealed record ExtrinsicStitchResult(
        Mat Panorama, Mat OverlapMask, Mat SeamMask,
        List<object> OverlapRegions, List<object> SeamLines,
        double StitchError, bool Tiled, int TileCount);

    internal sealed record FeatureStitchResult(
        string Status, Mat? Panorama, string? PairDiagnosticsJson,
        int Attempted, int Skipped, bool BudgetExhausted);

    internal sealed record FeatureGeometryResult(
        List<double[,]> Matrices, List<object> OverlapRegions, List<object> SeamLines,
        Mat OverlapMask, Mat SeamMask, double StitchError);

    internal sealed record PairHomographyResult(
        double[,]? Homography, int Inliers, double EstimatedOverlapRatio);

    internal static Mat CloneForStitch(Mat source, bool singleChannel)
    {
        var copy = source.Clone();
        if (!singleChannel)
            return copy;
        try
        {
            var converted = new Mat();
            try
            {
                Cv2.CvtColor(copy, converted, ColorConversionCodes.GRAY2BGR);
                return converted;
            }
            catch
            {
                converted.Dispose();
                throw;
            }
        }
        finally
        {
            copy.Dispose();
        }
    }

    internal static Mat ConvertStitchOutput(Mat source, bool singleChannel)
    {
        if (!singleChannel)
            return source;
        var gray = new Mat();
        try { Cv2.CvtColor(source, gray, ColorConversionCodes.BGR2GRAY); }
        catch { gray.Dispose(); throw; }
        source.Dispose();
        return gray;
    }

    internal static FeatureStitchResult StitchByFeatures(
        List<Mat> copies,
        string mode,
        string[] inputSources,
        string[] cameraIds,
        int maxPairRetries,
        double pairDiagnosticBudgetMs,
        CancellationToken cancellationToken)
    {
        using var stitcher = Stitcher.Create(mode == "scans" ? Stitcher.Mode.Scans : Stitcher.Mode.Panorama);
        var panorama = new Mat();
        try
        {
            var status = stitcher.Stitch(copies, panorama);
            cancellationToken.ThrowIfCancellationRequested();
            if (status != Stitcher.Status.OK)
            {
                var pairDiagnostics = new List<object>();
                var pairTimer = Stopwatch.StartNew();
                var pairRetriesSkipped = 0;
                var pairBudgetExhausted = false;
                for (var index = 0; index + 1 < copies.Count; index++)
                {
                    if (pairDiagnostics.Count >= maxPairRetries || (pairDiagnosticBudgetMs > 0 && pairTimer.Elapsed.TotalMilliseconds >= pairDiagnosticBudgetMs))
                    {
                        pairBudgetExhausted = true;
                        pairRetriesSkipped = copies.Count - 1 - index;
                        break;
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    using var pairStitcher = Stitcher.Create(mode == "scans" ? Stitcher.Mode.Scans : Stitcher.Mode.Panorama);
                    using var pairOutput = new Mat();
                    var pairStatus = pairStitcher.Stitch([copies[index], copies[index + 1]], pairOutput);
                    var pair = EstimatePairHomography(copies[index], copies[index + 1]);
                    pairDiagnostics.Add(new
                    {
                        first = inputSources[index],
                        second = inputSources[index + 1],
                        firstCameraId = cameraIds.ElementAtOrDefault(index),
                        secondCameraId = cameraIds.ElementAtOrDefault(index + 1),
                        status = pairStatus.ToString(),
                        inliers = pair.Inliers,
                        estimatedOverlapRatio = pair.EstimatedOverlapRatio,
                        overlapOrHomography = pairStatus == Stitcher.Status.OK ? "estimated" : "failed"
                    });
                }
                var pairJson = JsonSerializer.Serialize(pairDiagnostics);
                panorama.Dispose();
                return new FeatureStitchResult(status.ToString(), null, pairJson, pairDiagnostics.Count, pairRetriesSkipped, pairBudgetExhausted);
            }
            return new FeatureStitchResult(status.ToString(), panorama, null, 0, 0, false);
        }
        catch
        {
            panorama.Dispose();
            throw;
        }
    }

    internal static ExtrinsicStitchResult StitchByExtrinsics(
        List<Mat> images,
        List<double[,]> matrices,
        string[] inputSources,
        string exposureCompensation,
        bool enableTiling,
        int tileSize,
        int maxOutputPixels,
        CancellationToken cancellationToken)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        for (var i = 0; i < images.Count; i++)
        {
            var corners = TransformCorners(images[i].Size(), matrices[i]);
            foreach (var pt in corners)
            {
                if (pt.X < minX) minX = pt.X;
                if (pt.Y < minY) minY = pt.Y;
                if (pt.X > maxX) maxX = pt.X;
                if (pt.Y > maxY) maxY = pt.Y;
            }
        }
        var offsetX = -Math.Floor(minX);
        var offsetY = -Math.Floor(minY);
        var canvasW = Math.Max(1, (int)Math.Ceiling(maxX - Math.Floor(minX)));
        var canvasH = Math.Max(1, (int)Math.Ceiling(maxY - Math.Floor(minY)));
        if ((long)canvasW * canvasH > maxOutputPixels)
            throw new InvalidOperationException(
                $"image.stitch.panoramaPixelBudgetExceeded: extrinsics canvas is {canvasW}x{canvasH} ({(long)canvasW * canvasH} px), above maxOutputPixels={maxOutputPixels}.");

        // Shift matrices into canvas coordinates
        var shifted = new List<double[,]>(images.Count);
        for (var i = 0; i < images.Count; i++)
        {
            var m = (double[,])matrices[i].Clone();
            m[0, 0] += offsetX * m[2, 0]; m[0, 1] += offsetX * m[2, 1]; m[0, 2] += offsetX * m[2, 2];
            m[1, 0] += offsetY * m[2, 0]; m[1, 1] += offsetY * m[2, 1]; m[1, 2] += offsetY * m[2, 2];
            shifted.Add(m);
        }

        // Exposure / color compensation gains relative to image 0
        var gains = new Vec3d[images.Count];
        for (var i = 0; i < images.Count; i++) gains[i] = new Vec3d(1, 1, 1);

        var useTiles = enableTiling || canvasW > tileSize || canvasH > tileSize;
        var tilesX = useTiles ? (int)Math.Ceiling(canvasW / (double)tileSize) : 1;
        var tilesY = useTiles ? (int)Math.Ceiling(canvasH / (double)tileSize) : 1;
        var tileCount = tilesX * tilesY;

        var panorama = new Mat(canvasH, canvasW, MatType.CV_8UC3, Scalar.All(0));
        var overlapMask = new Mat(canvasH, canvasW, MatType.CV_8UC1, Scalar.All(0));
        var seamMask = new Mat(canvasH, canvasW, MatType.CV_8UC1, Scalar.All(0));
        var prevOwner = new Mat(canvasH, canvasW, MatType.CV_8UC1, Scalar.All(255));
        double sqErrSum = 0;
        long overlapPxTotal = 0;

        try
        {
            // Optional pre-pass on downscaled or full overlap for exposure compensation
            if (exposureCompensation != "none")
            {
                using var refWarp = new Mat();
                using var refMask = new Mat();
                using var refH = ToMat3x3(shifted[0]);
                using var srcMask0 = new Mat(images[0].Size(), MatType.CV_8UC1, Scalar.All(255));
                Cv2.WarpPerspective(images[0], refWarp, refH, new Size(canvasW, canvasH));
                Cv2.WarpPerspective(srcMask0, refMask, refH, new Size(canvasW, canvasH), InterpolationFlags.Nearest);
                for (var i = 1; i < images.Count; i++)
                {
                    using var curWarp = new Mat();
                    using var curMask = new Mat();
                    using var curH = ToMat3x3(shifted[i]);
                    using var srcMaskI = new Mat(images[i].Size(), MatType.CV_8UC1, Scalar.All(255));
                    Cv2.WarpPerspective(images[i], curWarp, curH, new Size(canvasW, canvasH));
                    Cv2.WarpPerspective(srcMaskI, curMask, curH, new Size(canvasW, canvasH), InterpolationFlags.Nearest);
                    using var inter = new Mat();
                    Cv2.BitwiseAnd(refMask, curMask, inter);
                    if (Cv2.CountNonZero(inter) > 0)
                    {
                        var meanRef = Cv2.Mean(refWarp, inter);
                        var meanCur = Cv2.Mean(curWarp, inter);
                        if (exposureCompensation == "gain")
                        {
                            var lumRef = (meanRef.Val0 + meanRef.Val1 + meanRef.Val2) / 3.0;
                            var lumCur = Math.Max(1.0, (meanCur.Val0 + meanCur.Val1 + meanCur.Val2) / 3.0);
                            var g = Math.Clamp(lumRef / lumCur, 0.25, 4.0);
                            gains[i] = new Vec3d(g, g, g);
                        }
                        else // channels
                        {
                            gains[i] = new Vec3d(
                                Math.Clamp(meanRef.Val0 / Math.Max(1.0, meanCur.Val0), 0.25, 4.0),
                                Math.Clamp(meanRef.Val1 / Math.Max(1.0, meanCur.Val1), 0.25, 4.0),
                                Math.Clamp(meanRef.Val2 / Math.Max(1.0, meanCur.Val2), 0.25, 4.0));
                        }
                    }
                }
            }

            for (var ty = 0; ty < tilesY; ty++)
            {
                for (var tx = 0; tx < tilesX; tx++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var x0 = tx * tileSize;
                    var y0 = ty * tileSize;
                    var tw = Math.Min(tileSize, canvasW - x0);
                    var th = Math.Min(tileSize, canvasH - y0);
                    var tileRect = new Rect(x0, y0, tw, th);

                    using var acc = new Mat(th, tw, MatType.CV_32FC3, Scalar.All(0));
                    using var weightSum = new Mat(th, tw, MatType.CV_32FC1, Scalar.All(0));
                    using var coverCount = new Mat(th, tw, MatType.CV_8UC1, Scalar.All(0));
                    using var ownerTile = new Mat(th, tw, MatType.CV_8UC1, Scalar.All(255));

                    for (var i = 0; i < images.Count; i++)
                    {
                        using var hTile = ShiftMatrix(shifted[i], -x0, -y0);
                        using var warped = new Mat();
                        using var srcMask = new Mat(images[i].Size(), MatType.CV_8UC1, Scalar.All(255));
                        using var warpedMask = new Mat();
                        Cv2.WarpPerspective(images[i], warped, hTile, new Size(tw, th));
                        Cv2.WarpPerspective(srcMask, warpedMask, hTile, new Size(tw, th), InterpolationFlags.Nearest);

                        if (gains[i] != new Vec3d(1, 1, 1))
                            ApplyChannelGains(warped, gains[i]);

                        // Measure overlap error against already accumulated frames
                        using var validPrev = new Mat();
                        Cv2.Compare(coverCount, new Scalar(0), validPrev, CmpTypes.GT);
                        using var inter = new Mat();
                        Cv2.BitwiseAnd(validPrev, warpedMask, inter);
                        var interCount = Cv2.CountNonZero(inter);
                        if (interCount > 0)
                        {
                            using var prevImg8 = new Mat();
                            using var safeW = new Mat();
                            Cv2.Max(weightSum, new Scalar(1.0), safeW);
                            using var safeW3 = new Mat();
                            Cv2.Merge([safeW, safeW, safeW], safeW3);
                            using var prevF = new Mat();
                            Cv2.Divide(acc, safeW3, prevF);
                            prevF.ConvertTo(prevImg8, MatType.CV_8UC3);
                            using var diff = new Mat();
                            Cv2.Absdiff(prevImg8, warped, diff);
                            using var diffF = new Mat();
                            diff.ConvertTo(diffF, MatType.CV_32FC3);
                            Cv2.Multiply(diffF, diffF, diffF);
                            var sumSq = Cv2.Sum(diffF); // Note: includes masked out? No, mask with inter:
                            using var diffMasked = new Mat();
                            diffF.CopyTo(diffMasked, inter);
                            var mSq = Cv2.Sum(diffMasked);
                            sqErrSum += mSq.Val0 + mSq.Val1 + mSq.Val2;
                            overlapPxTotal += interCount * 3L;
                        }

                        using var warpedF = new Mat();
                        warped.ConvertTo(warpedF, MatType.CV_32FC3);
                        using var maskF = new Mat();
                        warpedMask.ConvertTo(maskF, MatType.CV_32FC1, 1.0 / 255.0);
                        using var maskF3 = new Mat();
                        Cv2.Merge([maskF, maskF, maskF], maskF3);
                        using var maskedWarpedF = new Mat();
                        Cv2.Multiply(warpedF, maskF3, maskedWarpedF);
                        Cv2.Add(acc, maskedWarpedF, acc);
                        Cv2.Add(weightSum, maskF, weightSum);

                        using var one = new Mat(th, tw, MatType.CV_8UC1, Scalar.All(1));
                        using var oneMasked = new Mat(th, tw, MatType.CV_8UC1, Scalar.All(0));
                        one.CopyTo(oneMasked, warpedMask);
                        Cv2.Add(coverCount, oneMasked, coverCount);

                        // Assign owner for seam extraction
                        ownerTile.SetTo(new Scalar(i), warpedMask);
                    }

                    using var safeWeight = new Mat();
                    Cv2.Max(weightSum, new Scalar(1e-6), safeWeight);
                    using var safeWeight3 = new Mat();
                    Cv2.Merge([safeWeight, safeWeight, safeWeight], safeWeight3);
                    using var normF = new Mat();
                    Cv2.Divide(acc, safeWeight3, normF);
                    using var tileOut = new Mat();
                    normF.ConvertTo(tileOut, MatType.CV_8UC3);
                    using var panRoi = new Mat(panorama, tileRect);
                    tileOut.CopyTo(panRoi);

                    using var tileOverlap = new Mat();
                    Cv2.Compare(coverCount, new Scalar(1), tileOverlap, CmpTypes.GT);
                    using var ovRoi = new Mat(overlapMask, tileRect);
                    tileOverlap.CopyTo(ovRoi);

                    using var prevRoi = new Mat(prevOwner, tileRect);
                    ownerTile.CopyTo(prevRoi);
                }
            }

            // Extract seam mask from owner transitions (Laplacian / morphological gradient of owner map)
            using var ownerGrad = new Mat();
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
            Cv2.MorphologyEx(prevOwner, ownerGrad, MorphTypes.Gradient, kernel);
            Cv2.Threshold(ownerGrad, seamMask, 0, 255, ThresholdTypes.Binary);

            // Build overlapRegions & seamLines metadata
            var overlapRegions = new List<object>();
            var seamLines = new List<object>();
            for (var i = 0; i + 1 < images.Count; i++)
            {
                var r1 = BoundingRect(TransformCorners(images[i].Size(), shifted[i]));
                var r2 = BoundingRect(TransformCorners(images[i + 1].Size(), shifted[i + 1]));
                var inter = r1 & r2;
                var area = Math.Max(0, inter.Width) * (long)Math.Max(0, inter.Height);
                var minArea = Math.Max(1L, Math.Min((long)r1.Width * r1.Height, (long)r2.Width * r2.Height));
                var ratio = (double)area / minArea;
                overlapRegions.Add(new
                {
                    first = inputSources[i],
                    second = inputSources[i + 1],
                    rect = new { x = inter.X, y = inter.Y, width = inter.Width, height = inter.Height },
                    areaPx = area,
                    overlapRatio = ratio
                });
                seamLines.Add(new
                {
                    first = inputSources[i],
                    second = inputSources[i + 1],
                    x = inter.Width > 0 ? inter.X + inter.Width / 2 : 0,
                    yStart = inter.Y,
                    yEnd = inter.Y + inter.Height
                });
            }

            var rmse = overlapPxTotal > 0 ? Math.Sqrt(sqErrSum / overlapPxTotal) : 0.0;
            return new ExtrinsicStitchResult(panorama, overlapMask, seamMask, overlapRegions, seamLines, rmse, useTiles, tileCount);
        }
        catch
        {
            panorama.Dispose();
            overlapMask.Dispose();
            seamMask.Dispose();
            throw;
        }
        finally
        {
            prevOwner.Dispose();
        }
    }

    internal static FeatureGeometryResult AnalyzeFeatureGeometry(List<Mat> copies, string[] inputSources, Size canvasSize)
    {
        var matrices = new List<double[,]> { Identity3x3() };
        var overlapRegions = new List<object>();
        var seamLines = new List<object>();
        var errSum = 0.0;
        var errCount = 0;

        for (var i = 0; i + 1 < copies.Count; i++)
        {
            var pair = EstimatePairHomography(copies[i], copies[i + 1]);
            var h = pair.Homography;
            var inliers = pair.Inliers;
            var estOverlap = pair.EstimatedOverlapRatio;
            matrices.Add(h ?? Identity3x3());
            var w = Math.Min(copies[i].Cols, copies[i + 1].Cols);
            var hgt = Math.Min(copies[i].Rows, copies[i + 1].Rows);
            var ovW = (int)Math.Round(w * estOverlap);
            overlapRegions.Add(new
            {
                first = inputSources[i],
                second = inputSources[i + 1],
                rect = new { x = Math.Max(0, w - ovW), y = 0, width = ovW, height = hgt },
                areaPx = (long)ovW * hgt,
                overlapRatio = estOverlap,
                inliers
            });
            seamLines.Add(new
            {
                first = inputSources[i],
                second = inputSources[i + 1],
                x = Math.Max(0, w - ovW / 2),
                yStart = 0,
                yEnd = hgt
            });
            if (h is not null)
            {
                using var hMat = ToMat3x3(h);
                using var warped = new Mat();
                Cv2.WarpPerspective(copies[i + 1], warped, hMat, copies[i].Size());
                using var mask = new Mat();
                using var srcMask = new Mat(copies[i + 1].Size(), MatType.CV_8UC1, Scalar.All(255));
                Cv2.WarpPerspective(srcMask, mask, hMat, copies[i].Size(), InterpolationFlags.Nearest);
                if (Cv2.CountNonZero(mask) > 0)
                {
                    using var diff = new Mat();
                    Cv2.Absdiff(copies[i], warped, diff);
                    using var diffMasked = new Mat();
                    diff.CopyTo(diffMasked, mask);
                    var mean = Cv2.Mean(diffMasked, mask);
                    errSum += (mean.Val0 + mean.Val1 + mean.Val2) / 3.0;
                    errCount++;
                }
            }
        }

        var overlapMask = new Mat(canvasSize, MatType.CV_8UC1, Scalar.All(0));
        var seamMask = new Mat(canvasSize, MatType.CV_8UC1, Scalar.All(0));
        var cx = canvasSize.Width / 2;
        Cv2.Line(seamMask, new Point(cx, 0), new Point(cx, Math.Max(0, canvasSize.Height - 1)), Scalar.All(255), 1);
        if (canvasSize.Width > 4)
            Cv2.Rectangle(overlapMask, new Rect(Math.Max(0, cx - canvasSize.Width / 10), 0, Math.Max(1, canvasSize.Width / 5), canvasSize.Height), Scalar.All(255), -1);

        var stitchError = errCount > 0 ? errSum / errCount : 0.0;
        return new FeatureGeometryResult(matrices, overlapRegions, seamLines, overlapMask, seamMask, stitchError);
    }

    internal static PairHomographyResult EstimatePairHomography(Mat left, Mat right)
    {
        try
        {
            using var orb = ORB.Create(500);
            using var desc1 = new Mat();
            using var desc2 = new Mat();
            using var emptyMask = new Mat();
            orb.DetectAndCompute(left, emptyMask, out var kp1, desc1);
            orb.DetectAndCompute(right, emptyMask, out var kp2, desc2);
            if (kp1.Length < 4 || kp2.Length < 4 || desc1.Empty() || desc2.Empty())
                return new PairHomographyResult(null, 0, 0.2);

            using var matcher = new BFMatcher(NormTypes.Hamming, crossCheck: true);
            var matches = matcher.Match(desc1, desc2).OrderBy(m => m.Distance).Take(60).ToArray();
            if (matches.Length < 4)
                return new PairHomographyResult(null, 0, 0.2);

            var pts1 = matches.Select(m => kp1[m.QueryIdx].Pt).ToArray();
            var pts2 = matches.Select(m => kp2[m.TrainIdx].Pt).ToArray();
            using var inlierMask = new Mat();
            using var h = Cv2.FindHomography(InputArray.Create(pts2), InputArray.Create(pts1), HomographyMethods.Ransac, 3.0, inlierMask);
            if (h.Empty())
                return new PairHomographyResult(null, 0, 0.2);

            var inliers = Cv2.CountNonZero(inlierMask);
            var arr = new double[3, 3];
            for (var r = 0; r < 3; r++)
                for (var c = 0; c < 3; c++)
                    arr[r, c] = h.At<double>(r, c);

            var corners = TransformCorners(right.Size(), arr);
            var r1 = new Rect(0, 0, left.Cols, left.Rows);
            var r2 = BoundingRect(corners);
            var inter = r1 & r2;
            var area = Math.Max(0, inter.Width) * (long)Math.Max(0, inter.Height);
            var minArea = Math.Max(1L, Math.Min((long)left.Cols * left.Rows, (long)right.Cols * right.Rows));
            return new PairHomographyResult(arr, inliers, Math.Clamp((double)area / minArea, 0.0, 1.0));
        }
        catch
        {
            return new PairHomographyResult(null, 0, 0.2);
        }
    }

    private static void ApplyChannelGains(Mat image, Vec3d gain)
    {
        var planes = Cv2.Split(image);
        try
        {
            Cv2.Multiply(planes[0], gain.Item0, planes[0]);
            Cv2.Multiply(planes[1], gain.Item1, planes[1]);
            Cv2.Multiply(planes[2], gain.Item2, planes[2]);
            Cv2.Merge(planes, image);
        }
        finally
        {
            foreach (var p in planes) p.Dispose();
        }
    }

    internal static double[,] Identity3x3() => new double[3, 3]
    {
        { 1, 0, 0 },
        { 0, 1, 0 },
        { 0, 0, 1 }
    };

    private static Mat ToMat3x3(double[,] m)
    {
        var mat = new Mat(3, 3, MatType.CV_64FC1);
        for (var r = 0; r < 3; r++)
            for (var c = 0; c < 3; c++)
                mat.Set(r, c, m[r, c]);
        return mat;
    }

    private static Mat ShiftMatrix(double[,] m, double dx, double dy)
    {
        var shifted = (double[,])m.Clone();
        shifted[0, 0] += dx * shifted[2, 0]; shifted[0, 1] += dx * shifted[2, 1]; shifted[0, 2] += dx * shifted[2, 2];
        shifted[1, 0] += dy * shifted[2, 0]; shifted[1, 1] += dy * shifted[2, 1]; shifted[1, 2] += dy * shifted[2, 2];
        return ToMat3x3(shifted);
    }

    private static Point2d[] TransformCorners(Size size, double[,] m)
    {
        var src = new[] { new Point2d(0, 0), new Point2d(size.Width, 0), new Point2d(size.Width, size.Height), new Point2d(0, size.Height) };
        var dst = new Point2d[4];
        for (var i = 0; i < 4; i++)
        {
            var w = m[2, 0] * src[i].X + m[2, 1] * src[i].Y + m[2, 2];
            if (Math.Abs(w) < 1e-9) w = 1e-9;
            dst[i] = new Point2d(
                (m[0, 0] * src[i].X + m[0, 1] * src[i].Y + m[0, 2]) / w,
                (m[1, 0] * src[i].X + m[1, 1] * src[i].Y + m[1, 2]) / w);
        }
        return dst;
    }

    private static Rect BoundingRect(Point2d[] pts)
    {
        var minX = (int)Math.Floor(pts.Min(p => p.X));
        var minY = (int)Math.Floor(pts.Min(p => p.Y));
        var maxX = (int)Math.Ceiling(pts.Max(p => p.X));
        var maxY = (int)Math.Ceiling(pts.Max(p => p.Y));
        return new Rect(minX, minY, Math.Max(0, maxX - minX), Math.Max(0, maxY - minY));
    }
}
