using OpenCvSharp;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// Direct unit tests for OpenCV algorithm methods migrated out of VisionStudio.Engine/Nodes
/// (no workflow node or NodeExecutionContext involved).
/// </summary>
public sealed class OpenCvMigratedAlgorithmsTests
{
    [Fact]
    public void PreprocessNodeAlgorithms_IsBinary_DistinguishesBinaryAndGray()
    {
        using var binary = new Mat(10, 10, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(binary, new Rect(2, 2, 4, 4), Scalar.All(255), -1);
        Assert.True(PreprocessNodeAlgorithms.IsBinary(binary));

        using var gray = new Mat(10, 10, MatType.CV_8UC1, Scalar.All(0));
        gray.Set(0, 0, (byte)128);
        gray.Set(0, 1, (byte)255);
        Assert.False(PreprocessNodeAlgorithms.IsBinary(gray));
    }

    [Fact]
    public void PreprocessNodeAlgorithms_ThresholdAndAdaptiveThreshold_ProduceExpectedForeground()
    {
        using var gray = new Mat(16, 16, MatType.CV_8UC1, Scalar.All(40));
        Cv2.Rectangle(gray, new Rect(4, 4, 8, 8), Scalar.All(220), -1);

        using var fixedOut = new Mat();
        PreprocessNodeAlgorithms.Threshold(gray, fixedOut, 128, 255, ThresholdTypes.Binary);
        Assert.Equal(64L, OpenCvNodeAlgorithms.CountNonZero(fixedOut));

        using var adaptiveOut = new Mat();
        PreprocessNodeAlgorithms.AdaptiveThreshold(
            gray, adaptiveOut, 255, AdaptiveThresholdTypes.MeanC, ThresholdTypes.Binary, 5, 0);
        Assert.InRange(OpenCvNodeAlgorithms.CountNonZero(adaptiveOut), 1, 256);
    }

    [Fact]
    public void PreprocessNodeAlgorithms_ComputeDetectionQualityAndEnhance_WorkStandalone()
    {
        using var bgr = new Mat(32, 32, MatType.CV_8UC3, new Scalar(60, 100, 140));
        Cv2.Rectangle(bgr, new Rect(8, 8, 16, 16), new Scalar(255, 255, 255), -1);

        var (brightness, min, max, contrast, satRatio, darkRatio, sharpness) =
            PreprocessNodeAlgorithms.ComputeDetectionQuality(bgr);

        Assert.True(brightness > 0);
        Assert.True(max >= min);
        Assert.True(contrast > 0);
        Assert.True(satRatio > 0);
        Assert.Equal(0, darkRatio, 6);
        Assert.True(sharpness > 0);

        using var clahe = PreprocessNodeAlgorithms.EnhanceDetectionImage(bgr, "clahe", 1.0);
        Assert.Equal(bgr.Size(), clahe.Size());
        Assert.Equal(3, clahe.Channels());
    }

    [Fact]
    public void ImageIoNodeAlgorithms_ApplyExifOrientation_RotatesDimensions()
    {
        var source = new Mat(10, 20, MatType.CV_8UC1, Scalar.All(100));
        using var rotated = ImageIoNodeAlgorithms.ApplyExifOrientation(source, 6);
        Assert.Equal(20, rotated.Rows);
        Assert.Equal(10, rotated.Cols);
    }

    [Fact]
    public void ImageTransformNodeAlgorithms_RemapLinear_CopiesWithIdentityMaps()
    {
        using var src = new Mat(8, 8, MatType.CV_8UC1, Scalar.All(77));
        using var mx = new Mat(8, 8, MatType.CV_32FC1);
        using var my = new Mat(8, 8, MatType.CV_32FC1);
        for (var y = 0; y < 8; y++)
            for (var x = 0; x < 8; x++)
            {
                mx.Set(y, x, (float)x);
                my.Set(y, x, (float)y);
            }

        using var dst = new Mat();
        ImageTransformNodeAlgorithms.RemapLinear(src, dst, mx, my);
        Assert.Equal(77, dst.At<byte>(3, 4));
    }

    [Fact]
    public void ContourAndSurfaceAlgorithms_ExtractAndMeasure_WorkStandalone()
    {
        using var mask = new Mat(20, 20, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(mask, new Rect(5, 5, 10, 10), Scalar.All(255), -1);

        ContourNodeAlgorithms.FindContours(
            mask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        Assert.Single(contours);
        Assert.True(ContourNodeAlgorithms.ArcLength(contours[0], true) > 30);
        var rect = ContourNodeAlgorithms.BoundingRect(contours[0]);
        Assert.Equal(10, rect.Width);
        Assert.Equal(10, rect.Height);

        using var thresh = new Mat();
        SurfaceDetectionAlgorithms.ThresholdBinary(mask, thresh, 128, 255);
        Assert.Equal(100L, OpenCvNodeAlgorithms.CountNonZero(thresh));
        Assert.True(SurfaceDetectionAlgorithms.MeanVal0(thresh) > 0);
    }

    [Fact]
    public void DefectAndInspectionAlgorithms_ComputeStatsAndGeometry_WorkStandalone()
    {
        using var bgr = new Mat(24, 24, MatType.CV_8UC3, new Scalar(20, 40, 60));
        Cv2.Rectangle(bgr, new Rect(6, 6, 12, 12), new Scalar(200, 200, 200), -1);

        var (mean, std, min, max, nonZero) = DefectNodeAlgorithms.ComputeGrayStats(bgr, "defect.test");
        Assert.True(max > min);
        Assert.True(mean > 0);
        Assert.True(std > 0);
        Assert.Equal(24L * 24, nonZero);

        var mask = new byte[16 * 16];
        mask[8 * 16 + 8] = 255;
        var dilated = ReferenceCompareOperations.DilateEllipse(mask, 16, 16, 1);
        Assert.True(dilated.Count(b => b > 0) > 1);

        var ratios = InspectionNodeAlgorithms.ComputePyramidEdgeRatios(bgr, 2, 30, CancellationToken.None);
        Assert.Equal(2, ratios.Count);
        Assert.All(ratios, r => Assert.InRange(r, 0, 1));
    }

    [Fact]
    public void InferenceMatchingAndJlVisionAlgorithms_WorkStandalone()
    {
        using var src = new Mat(12, 12, MatType.CV_8UC3, new Scalar(51, 102, 153));
        var buffer = new float[3 * 8 * 8];
        InferenceImageAlgorithms.NormalizeBgrTensorInto(
            buffer,
            0,
            src,
            8,
            8,
            1.0 / 255.0,
            new[] { 0.0, 0.0, 0.0 },
            114.0,
            useCrop: false,
            useLetterbox: false,
            swapRB: true,
            channelsLast: false);
        Assert.True(buffer.All(v => v > 0f && v <= 1f));

        using var gray = new Mat(16, 16, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(gray, new Rect(4, 4, 8, 8), Scalar.All(255), -1);
        using var gx = new Mat();
        using var gy = new Mat();
        MatchingGeometryAlgorithms.ComputeSobelGradients32F(gray, gx, gy);
        Assert.Equal(MatType.CV_32FC1, gx.Type());
        Assert.Equal(MatType.CV_32FC1, gy.Type());

        using var preview = JlVisionOperatorNodeAlgorithms.NormalizePreview8U(gx);
        Assert.Equal(MatType.CV_8UC1, preview.Type());
    }
}
