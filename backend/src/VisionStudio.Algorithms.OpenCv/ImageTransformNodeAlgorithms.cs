using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>
/// image.crop / image.rotate 的 OpenCV 重采样与有效掩膜算法层。
/// 节点执行器只负责参数校验、ROI 语义与输出装配。
/// </summary>
internal static class ImageTransformNodeAlgorithms
{
    internal sealed record RotatedCropResult(Mat Image, Mat Mask, Mat Matrix, long SelectedPixels);

    internal static RotatedCropResult CropRotatedRect(
        Mat source, VisionRectangle2D rect2D, int outW, int outH, CancellationToken cancellationToken)
    {
        var matrix = Cv2.GetRotationMatrix2D(new Point2f((float)rect2D.X, (float)rect2D.Y), rect2D.AngleDeg, 1.0);
        var croppedImage = new Mat();
        var maskImage = new Mat();
        try
        {
            matrix.Set(0, 2, matrix.At<double>(0, 2) + (outW - 1) / 2.0 - rect2D.X);
            matrix.Set(1, 2, matrix.At<double>(1, 2) + (outH - 1) / 2.0 - rect2D.Y);
            Cv2.WarpAffine(source, croppedImage, matrix, new Size(outW, outH), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(0));
            using var ones = new Mat(source.Rows, source.Cols, MatType.CV_8UC1, Scalar.All(255));
            Cv2.WarpAffine(ones, maskImage, matrix, new Size(outW, outH), InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
            cancellationToken.ThrowIfCancellationRequested();

            var selectedPixels = (long)Cv2.CountNonZero(maskImage);
            return new RotatedCropResult(croppedImage, maskImage, matrix, selectedPixels);
        }
        catch
        {
            croppedImage.Dispose();
            maskImage.Dispose();
            matrix.Dispose();
            throw;
        }
    }

    internal static Mat GetRotationMatrix2D(Point2f center, double angle, double scale)
        => Cv2.GetRotationMatrix2D(center, angle, scale);

    internal static void WarpAffine(Mat source, Mat destination, Mat matrix, Size size, InterpolationFlags interpolation, BorderTypes borderType, Scalar borderValue)
        => Cv2.WarpAffine(source, destination, matrix, size, interpolation, borderType, borderValue);

    internal static Mat CreateRotatedValidMask(Mat source, Mat matrix, Size size)
    {
        return ImageTransformOutput.Create(mat =>
        {
            using var ones = new Mat(source.Rows, source.Cols, MatType.CV_8UC1, Scalar.All(255));
            Cv2.WarpAffine(ones, mat, matrix, size, InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
        });
    }

    internal static void RemapLinear(Mat source, Mat destination, Mat mapX, Mat mapY)
        => Cv2.Remap(source, destination, mapX, mapY, InterpolationFlags.Linear);
}
