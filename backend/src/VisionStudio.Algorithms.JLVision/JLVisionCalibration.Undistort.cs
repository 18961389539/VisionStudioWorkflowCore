using JLVisionLib;
using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>
/// Maps the calibration image frame to the source image frame:
/// source = (calibration - offset) * scale, where scale is in source pixels per calibration pixel.
/// Full-frame resizing uses offset 0 and scale = source / calibration; a crop uses scale 1 and the
/// crop origin; a camera ROI with binning uses the ROI origin and 1 / binning.
/// </summary>
internal sealed record CameraIntrinsicsMapping(double OffsetX, double OffsetY, double ScaleX, double ScaleY)
{
    public static CameraIntrinsicsMapping LegacyScale(CameraCalibrationModel model, Size source)
        => new(0, 0, source.Width / (double)model.ImageWidth, source.Height / (double)model.ImageHeight);

    public double[][] MapCameraMatrix(CameraCalibrationModel model)
    {
        var fx = model.CameraMatrix[0][0] * ScaleX;
        var fy = model.CameraMatrix[1][1] * ScaleY;
        var cx = (model.CameraMatrix[0][2] - OffsetX) * ScaleX;
        var cy = (model.CameraMatrix[1][2] - OffsetY) * ScaleY;
        var skew = model.CameraMatrix[0][1] * ScaleX;
        return [[fx, skew, cx], [0, fy, cy], [0, 0, 1]];
    }
}

internal sealed record UndistortionOutput(Mat Image, Mat Mask, double[][] OutputCameraMatrix);

internal static partial class JLVisionCalibration
{
    public static Mat Undistort(Mat source, CameraCalibrationModel model, CancellationToken token, double fisheyeBalance = 0)
    {
        var result = UndistortWithIntrinsics(source, model, CameraIntrinsicsMapping.LegacyScale(model, source.Size()), token, fisheyeBalance);
        result.Mask.Dispose();
        return result.Image;
    }

    public static (Mat Image, Mat Mask) UndistortWithMask(Mat source, CameraCalibrationModel model, CancellationToken token, double fisheyeBalance = 0)
    {
        var result = UndistortWithIntrinsics(source, model, CameraIntrinsicsMapping.LegacyScale(model, source.Size()), token, fisheyeBalance);
        return (result.Image, result.Mask);
    }

    /// <summary>
    /// Valid-region intensity statistics of an undistorted frame: the number of valid pixels plus the
    /// mean/min/max of the grayscale projection restricted to the valid mask. Pixels outside the
    /// interpolation support are excluded, so the statistics describe the geometrically usable area only.
    /// </summary>
    public static (long ValidPixelCount, double Mean, double Min, double Max) ValidRegionStats(Mat image, Mat validMask)
    {
        if (validMask is null || validMask.Empty()) return (0, 0, 0, 0);
        var validPixelCount = (long)Cv2.CountNonZero(validMask);
        if (validPixelCount <= 0) return (0, 0, 0, 0);
        using var jl = JLVisionImages.FromMat(image);
        using var channels = jl.CountChannels();
        using var grayJl = channels.I == 1 ? jl.CopyImage() : jl.Rgb1ToGray();
        using var gray = JLVisionImages.ToMat(grayJl);
        Cv2.MeanStdDev(gray, out var mean, out _, validMask);
        Cv2.MinMaxLoc(gray, out var min, out var max, out _, out _, validMask);
        return (validPixelCount, mean.Val0, min, max);
    }

    /// <summary>
    /// Builds the undistorted image, a valid mask that matches the actual interpolation support, and
    /// the corrected output camera matrix. The valid mask is 255 only where every sample used by the
    /// resampling kernel lies inside the source image; partially out-of-bounds border pixels stay 0.
    /// </summary>
    public static UndistortionOutput UndistortWithIntrinsics(Mat source, CameraCalibrationModel model, CameraIntrinsicsMapping mapping, CancellationToken token, double fisheyeBalance = 0)
    {
        if (model.LensModel == "opencv_fisheye")
            return UndistortFisheye(source, model, mapping, token, fisheyeBalance);
        var mappedCamera = mapping.MapCameraMatrix(model);
        using var imageSource = JLVisionImages.FromMat(source);
        if (model.NativeCameraType is not null)
        {
            if (model.NativeCameraType is not ("area_scan_polynomial" or "area_scan_telecentric_polynomial") || model.NativeCameraParameters is not { Length: 12 } || model.NativeCameraParameters.Any(x => !double.IsFinite(x)))
                throw new InvalidOperationException("Invalid native JLVision camera model.");
            if (model.NativeCameraParameters[0] <= 0 || model.NativeCameraParameters[6] <= 0 || model.NativeCameraParameters[7] <= 0)
                throw new InvalidOperationException("Native camera focal length and pixel sizes must be positive.");
            if (model.NativeCameraParameters.Skip(1).Take(5).All(x => x == 0)) return IdentityWithMask(source, mappedCamera);
            var input = MapNativeParameters(model.NativeCameraParameters, mapping, source.Size());
            var output = (double[])input.Clone(); for (var i = 1; i <= 5; i++) output[i] = 0;
            using var map = JLVisionExtendedOperators.Image(1807, "gen_radial_distortion_map", [], CameraTuple(model.NativeCameraType, input), CameraTuple(model.NativeCameraType, output), new("bilinear"));
            using var result = imageSource.MapImage(map);
            using var white = new Mat(source.Height, source.Width, MatType.CV_8UC1, Scalar.All(255));
            using var whiteSource = JLVisionImages.FromMat(white);
            using var mappedNativeMask = whiteSource.MapImage(map);
            token.ThrowIfCancellationRequested();
            return new UndistortionOutput(JLVisionImages.ToMat(result), BinaryMask(mappedNativeMask), mappedCamera);
        }
        // Old stored Brown-Conrady calibrations remain readable. Build their coordinate field,
        // then perform the actual image resampling with the JLVision map_image operator.
        if (model.DistCoeffs.All(x => x == 0)) return IdentityWithMask(source, mappedCamera);
        var fx = mappedCamera[0][0]; var fy = mappedCamera[1][1];
        var cx = mappedCamera[0][2]; var cy = mappedCamera[1][2];
        var d = new double[14]; Array.Copy(model.DistCoeffs, d, model.DistCoeffs.Length);
        using var rowMap = new Mat(source.Height, source.Width, MatType.CV_32FC1);
        using var colMap = new Mat(source.Height, source.Width, MatType.CV_32FC1);
        var imageWidth = source.Width; var imageHeight = source.Height;
        for (var row = 0; row < imageHeight; row++)
        {
            token.ThrowIfCancellationRequested();
            for (var col = 0; col < imageWidth; col++)
            {
                var x = (col - cx) / fx; var y = (row - cy) / fy; var r2 = x * x + y * y; var r4 = r2 * r2; var r6 = r4 * r2;
                var radial = (1 + d[0] * r2 + d[1] * r4 + d[4] * r6) / (1 + d[5] * r2 + d[6] * r4 + d[7] * r6);
                var xd = x * radial + 2 * d[2] * x * y + d[3] * (r2 + 2 * x * x) + d[8] * r2 + d[9] * r4;
                var yd = y * radial + d[2] * (r2 + 2 * y * y) + 2 * d[3] * x * y + d[10] * r2 + d[11] * r4;
                if (d[12] != 0 || d[13] != 0)
                {
                    var tx = d[12]; var ty = d[13]; var cTx = Math.Cos(tx); var sTx = Math.Sin(tx); var cTy = Math.Cos(ty); var sTy = Math.Sin(ty);
                    var xx = cTy * xd + sTy * sTx * yd - sTy * cTx;
                    var yy = cTx * yd + sTx; var zz = sTy * xd - cTy * sTx * yd + cTy * cTx;
                    xd = (cTy * cTx * xx + sTy * cTx * zz) / zz;
                    yd = (cTy * cTx * yy - sTx * zz) / zz;
                }
                rowMap.Set(row, col, (float)(fy * yd + cy)); colMap.Set(row, col, (float)(fx * xd + cx));
            }
        }
        using var rows = JLVisionImages.FromMat(rowMap); using var cols = JLVisionImages.FromMat(colMap);
        using var field = JLVisionExtendedOperators.Image(1411, "real_to_vector_field", [rows, cols], new JlTuple("vector_field_absolute"));
        using var mapped = imageSource.MapImage(field);
        using var whiteImage = new Mat(source.Height, source.Width, MatType.CV_8UC1, Scalar.All(255));
        using var whiteField = JLVisionImages.FromMat(whiteImage);
        using var mappedMask = whiteField.MapImage(field);
        token.ThrowIfCancellationRequested();
        return new UndistortionOutput(JLVisionImages.ToMat(mapped), BinaryMask(mappedMask), mappedCamera);
    }

    /// <summary>
    /// Maps points from the source (distorted) image frame to the undistorted output frame using the
    /// lens model itself. Points are never approximated by a single affine transform.
    /// </summary>
    public static IReadOnlyList<VisionPoint2D> MapPoints(IReadOnlyList<VisionPoint2D> points, CameraCalibrationModel model, CameraIntrinsicsMapping mapping, Size sourceSize, double[][] outputCameraMatrix, double fisheyeBalance = 0)
    {
        if (points.Count == 0) return [];
        var inputCamera = mapping.MapCameraMatrix(model);
        if (model.LensModel == "opencv_fisheye")
        {
            using var src = PointMat(points);
            using var dst = new Mat();
            using var k = MatrixMat(inputCamera);
            using var d = new Mat(1, 4, MatType.CV_64FC1);
            for (var i = 0; i < 4; i++) d.Set(0, i, model.DistCoeffs[i]);
            using var p = MatrixMat(outputCameraMatrix);
            using var emptyRotation = new Mat();
            Cv2.FishEye.UndistortPoints(src, dst, k, d, emptyRotation, p);
            return ReadPoints(dst, points.Count);
        }
        if (model.NativeCameraType is not null)
        {
            if (model.NativeCameraParameters is not { Length: 12 })
                throw new InvalidOperationException("Invalid native JLVision camera model.");
            if (model.NativeCameraParameters.Skip(1).Take(5).All(x => x == 0)) return points;
            var input = MapNativeParameters(model.NativeCameraParameters, mapping, sourceSize);
            var output = (double[])input.Clone(); for (var i = 1; i <= 5; i++) output[i] = 0;
            var rows = new JlTuple(points.Select(point => point.Y).ToArray());
            var cols = new JlTuple(points.Select(point => point.X).ToArray());
            var result = JLVisionExtendedOperators.Tuples(1818, "change_radial_distortion_points", 2,
                rows, cols, CameraTuple(model.NativeCameraType, input), CameraTuple(model.NativeCameraType, output));
            try
            {
                if (result[0].Length != points.Count || result[1].Length != points.Count)
                    throw new InvalidOperationException("JLVision returned an unexpected mapped point count.");
                var mapped = new VisionPoint2D[points.Count];
                for (var i = 0; i < points.Count; i++) mapped[i] = new VisionPoint2D(result[1][i].D, result[0][i].D);
                return mapped;
            }
            finally
            {
                foreach (var tuple in result) tuple.Dispose();
            }
        }
        using var srcMat = PointMat(points);
        using var dstMat = new Mat();
        using var kMat = MatrixMat(inputCamera);
        using var dMat = new Mat(model.DistCoeffs.Length, 1, MatType.CV_64FC1);
        for (var i = 0; i < model.DistCoeffs.Length; i++) dMat.Set(i, 0, model.DistCoeffs[i]);
        using var outputMat = MatrixMat(outputCameraMatrix);
        using var emptyR = new Mat();
        Cv2.UndistortPoints(srcMat, dstMat, kMat, dMat, emptyR, outputMat);
        return ReadPoints(dstMat, points.Count);
    }

    private static double[] MapNativeParameters(double[] nativeParameters, CameraIntrinsicsMapping mapping, Size source)
    {
        var input = (double[])nativeParameters.Clone();
        input[6] /= mapping.ScaleX; input[7] /= mapping.ScaleY;
        input[8] = (input[8] - mapping.OffsetX) * mapping.ScaleX;
        input[9] = (input[9] - mapping.OffsetY) * mapping.ScaleY;
        input[10] = source.Width; input[11] = source.Height;
        return input;
    }

    private static UndistortionOutput UndistortFisheye(Mat source, CameraCalibrationModel model, CameraIntrinsicsMapping mapping, CancellationToken token, double fisheyeBalance)
    {
        var mappedCamera = mapping.MapCameraMatrix(model);
        using var cameraMatrix = MatrixMat(mappedCamera);
        using var distortion = new Mat(1, 4, MatType.CV_64FC1);
        for (var i = 0; i < 4; i++) distortion.Set(0, i, model.DistCoeffs[i]);
        using var rectification = new Mat();
        using var outputCameraMatrix = new Mat();
        Cv2.FishEye.EstimateNewCameraMatrixForUndistortRectify(cameraMatrix, distortion, source.Size(), rectification, outputCameraMatrix, fisheyeBalance, source.Size(), 1d);
        using var map1 = new Mat();
        using var map2 = new Mat();
        Cv2.FishEye.InitUndistortRectifyMap(cameraMatrix, distortion, rectification, outputCameraMatrix, source.Size(), (int)MatType.CV_16SC2, map1, map2);
        var image = new Mat();
        var mask = new Mat();
        Mat? maskRaw = null;
        try
        {
            Cv2.Remap(source, image, map1, map2, InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(0));
            using var white = new Mat(source.Size(), MatType.CV_8UC1, Scalar.All(255));
            maskRaw = new Mat();
            Cv2.Remap(white, maskRaw, map1, map2, InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(0));
            Cv2.Threshold(maskRaw, mask, 254, 255, ThresholdTypes.Binary);
            token.ThrowIfCancellationRequested();
            return new UndistortionOutput(image, mask, ReadMatrix(outputCameraMatrix));
        }
        catch
        {
            image.Dispose();
            mask.Dispose();
            throw;
        }
        finally
        {
            maskRaw?.Dispose();
        }
    }

    private static UndistortionOutput IdentityWithMask(Mat source, double[][] outputCameraMatrix)
    {
        var image = source.Clone();
        var mask = new Mat(source.Height, source.Width, MatType.CV_8UC1, Scalar.All(255));
        return new UndistortionOutput(image, mask, outputCameraMatrix);
    }

    private static Mat BinaryMask(JlImage mappedMask)
    {
        using var mask = JLVisionImages.ToMat(mappedMask);
        var binary = new Mat();
        try
        {
            // White (255) convolved with border 0 stays 255 only where the whole interpolation
            // support lies inside the source image; partially blended border pixels fall below 254.
            Cv2.Threshold(mask, binary, 254, 255, ThresholdTypes.Binary);
            return binary;
        }
        catch { binary.Dispose(); throw; }
    }

    private static Mat MatrixMat(double[][] values)
    {
        var mat = new Mat(3, 3, MatType.CV_64FC1);
        for (var row = 0; row < 3; row++)
        for (var col = 0; col < 3; col++)
            mat.Set(row, col, values[row][col]);
        return mat;
    }

    private static double[][] ReadMatrix(Mat matrix)
    {
        if (matrix.Rows != 3 || matrix.Cols != 3 || matrix.Channels() != 1)
            throw new InvalidOperationException("OpenCV returned an unexpected camera matrix shape.");
        var result = new double[3][];
        for (var row = 0; row < 3; row++)
        {
            result[row] = new double[3];
            for (var col = 0; col < 3; col++) result[row][col] = matrix.At<double>(row, col);
        }
        return result;
    }

    private static Mat PointMat(IReadOnlyList<VisionPoint2D> points)
    {
        var mat = new Mat(points.Count, 1, MatType.CV_64FC2);
        for (var i = 0; i < points.Count; i++) mat.Set(i, 0, new Vec2d(points[i].X, points[i].Y));
        return mat;
    }

    private static IReadOnlyList<VisionPoint2D> ReadPoints(Mat mapped, int count)
    {
        if (mapped.Total() != count)
            throw new InvalidOperationException("OpenCV returned an unexpected point count after undistortion.");
        var result = new VisionPoint2D[count];
        for (var i = 0; i < count; i++)
        {
            var point = mapped.At<Vec2d>(i, 0);
            result[i] = new VisionPoint2D(point.Item0, point.Item1);
        }
        return result;
    }
}
