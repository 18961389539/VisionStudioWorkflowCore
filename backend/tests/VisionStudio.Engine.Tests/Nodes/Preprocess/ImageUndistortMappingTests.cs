using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine;
using VisionStudio.Engine.Nodes;
using VisionStudio.Imaging;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// image.undistort: explicit calibration-to-source intrinsics mapping (resize / crop / camera ROI),
/// interpolation-aware valid mask, valid-only intensity statistics, corrected output intrinsics and
/// model-based point mapping.
/// </summary>
[CollectionDefinition("NativeImageUndistortIsolation", DisableParallelization = true)]
public sealed class NativeImageUndistortIsolationCollection { }

[Collection("NativeImageUndistortIsolation")]
public sealed class ImageUndistortMappingTests
{
    private static NodeDefinition Def(string json) => new("n", "image.undistort", null, null,
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));

    private static NodeExecutionContext Ctx(Mat image, string calibrationJson, IReadOnlyList<VisionPoint2D>? points = null)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(VisionImage.Own(image)),
            ["calibrationJson"] = VisionValue.String(calibrationJson)
        };
        if (points is not null) inputs["points"] = VisionValue.PointList(points);
        return new(inputs);
    }

    private static CameraCalibrationModel Brown(int width = 640, int height = 480, double fx = 500, double cx = 320, double cy = 240, double[]? dist = null)
        => new(width, height, [[fx, 0, cx], [0, fx, cy], [0, 0, 1]], dist ?? [0.15, -0.08, 0.001, 0.001, 0.0], 0.2, LensModel: "brown_conrady");

    private static CameraCalibrationModel Fisheye(double fx = 300, double cx = 320, double cy = 240, double[]? dist = null)
        => new(640, 480, [[fx, 0, cx], [0, fx, cy], [0, 0, 1]], dist ?? [-0.15, 0.03, 0.001, -0.001], 0.2, LensModel: "opencv_fisheye");

    [Fact]
    public async Task StrictMappingRejectsMismatchedSizeAndAcceptsIdenticalSize()
    {
        var json = JsonSerializer.Serialize(Brown());
        using var mismatched = new Mat(240, 320, MatType.CV_8UC1, Scalar.All(128));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ImageUndistortNode().ExecuteAsync(Ctx(mismatched.Clone(), json), Def("""{"sizeMapping":"strict"}"""), default));
        Assert.Contains("image.undistort.sizeMismatch", error.Message);

        using var matching = new Mat(480, 640, MatType.CV_8UC1, Scalar.All(128));
        var result = await new ImageUndistortNode().ExecuteAsync(Ctx(matching.Clone(), json), Def("""{"sizeMapping":"strict"}"""), default);
        Assert.Equal("strict", result.Summary["sizeMapping"]);
        Assert.Equal(1d, (double)result.Summary["mappingScaleX"]!);
        var intrinsics = (dynamic)result.Summary["scaledIntrinsics"]!;
        Assert.Equal(500d, (double)intrinsics.fx);
    }

    [Fact]
    public async Task MissingSizeMappingKeepsLegacyProportionalScaling()
    {
        var json = JsonSerializer.Serialize(Brown());
        using var input = new Mat(240, 320, MatType.CV_8UC1, Scalar.All(128));
        var legacy = await new ImageUndistortNode().ExecuteAsync(Ctx(input.Clone(), json), Def("{}"), default);
        Assert.Equal("scale", legacy.Summary["sizeMapping"]);
        Assert.Equal(0.5d, (double)legacy.Summary["mappingScaleX"]!);
        Assert.Equal(0.5d, (double)legacy.Summary["mappingScaleY"]!);
        var legacyIntrinsics = (dynamic)legacy.Summary["scaledIntrinsics"]!;
        Assert.Equal(250d, (double)legacyIntrinsics.fx);
        Assert.Equal(160d, (double)legacyIntrinsics.cx);

        var explicitScale = await new ImageUndistortNode().ExecuteAsync(Ctx(input.Clone(), json), Def("""{"sizeMapping":"scale"}"""), default);
        var explicitIntrinsics = (dynamic)explicitScale.Summary["scaledIntrinsics"]!;
        Assert.Equal((double)legacyIntrinsics.fx, (double)explicitIntrinsics.fx);
        Assert.Equal((double)legacyIntrinsics.cx, (double)explicitIntrinsics.cx);
    }

    [Fact]
    public async Task CropAndCameraRoiUseExplicitOffsetAndScaleForIntrinsics()
    {
        var json = JsonSerializer.Serialize(Brown());
        using var input = new Mat(240, 320, MatType.CV_8UC1, Scalar.All(128));
        var crop = await new ImageUndistortNode().ExecuteAsync(Ctx(input.Clone(), json),
            Def("""{"sizeMapping":"crop","roiOffsetX":160,"roiOffsetY":120,"roiScaleX":1,"roiScaleY":1}"""), default);
        Assert.Equal("crop", crop.Summary["sizeMapping"]);
        var cropIntrinsics = (dynamic)crop.Summary["scaledIntrinsics"]!;
        Assert.Equal(500d, (double)cropIntrinsics.fx);
        Assert.Equal(160d, (double)cropIntrinsics.cx);
        Assert.Equal(120d, (double)cropIntrinsics.cy);

        // 2x2 binning camera ROI: 320x240 source covers (160..800?) no — 320 / 0.5 = 640 calibration px.
        var roi = await new ImageUndistortNode().ExecuteAsync(Ctx(input.Clone(), json),
            Def("""{"sizeMapping":"cameraRoi","roiOffsetX":0,"roiOffsetY":0,"roiScaleX":0.5,"roiScaleY":0.5}"""), default);
        Assert.Equal("cameraRoi", roi.Summary["sizeMapping"]);
        var roiIntrinsics = (dynamic)roi.Summary["scaledIntrinsics"]!;
        Assert.Equal(250d, (double)roiIntrinsics.fx);
        Assert.Equal(160d, (double)roiIntrinsics.cx);
        Assert.Equal(120d, (double)roiIntrinsics.cy);
    }

    [Fact]
    public async Task ExplicitMappingRejectsOutOfBoundsAndInvalidValues()
    {
        var json = JsonSerializer.Serialize(Brown());
        using var input = new Mat(240, 320, MatType.CV_8UC1, Scalar.All(128));
        var outOfBounds = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ImageUndistortNode().ExecuteAsync(Ctx(input.Clone(), json),
                Def("""{"sizeMapping":"crop","roiOffsetX":400,"roiOffsetY":0,"roiScaleX":1,"roiScaleY":1}"""), default));
        Assert.Contains("image.undistort.mappingOutOfBounds", outOfBounds.Message);

        var invalidScale = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ImageUndistortNode().ExecuteAsync(Ctx(input.Clone(), json),
                Def("""{"sizeMapping":"crop","roiScaleX":0}"""), default));
        Assert.Contains("image.undistort.invalidMapping", invalidScale.Message);

        var invalidMode = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ImageUndistortNode().ExecuteAsync(Ctx(input.Clone(), json), Def("""{"sizeMapping":"stretch"}"""), default));
        Assert.Contains("image.undistort.invalidSizeMapping", invalidMode.Message);
    }

    [Fact]
    public async Task ValidMaskMatchesInterpolationSupportAndValidStatsIgnoreBlackBorder()
    {
        var json = JsonSerializer.Serialize(Fisheye());
        using var input = new Mat(480, 640, MatType.CV_8UC1, Scalar.All(255));
        var result = await new ImageUndistortNode().ExecuteAsync(Ctx(input.Clone(), json),
            Def("""{"sizeMapping":"strict","fisheyeBalance":1}"""), default);
        var output = (VisionImage)result.Outputs["image"].Require<IVisionImage>("image");
        var mask = (VisionImage)result.Outputs["validMask"].Require<IVisionImage>("validMask");
        try
        {
            var valid = 0;
            for (var y = 0; y < mask.Height; y++)
            for (var x = 0; x < mask.Width; x++)
            {
                var maskValue = mask.Mat.At<byte>(y, x);
                Assert.True(maskValue is 0 or 255);
                if (maskValue == 0) continue;
                valid++;
                // A pixel marked valid must be fully supported by in-bounds samples: an all-white
                // source cannot darken it. Partially out-of-bounds pixels stay invalid even when
                // their blended value is not pure black.
                Assert.Equal(255, output.Mat.At<byte>(y, x));
            }
            var validRatio = result.Outputs["validRatio"].Require<double>("validRatio");
            var validCount = result.Outputs["validPixelCount"].Require<long>("validPixelCount");
            Assert.Equal(valid, validCount);
            Assert.Equal(valid / (double)(mask.Width * mask.Height), validRatio, 12);
            Assert.InRange(validRatio, 0d, 1d);
            Assert.True(validRatio < 0.99, $"fisheye balance=1 should expose invalid border pixels, got {validRatio}");
            Assert.Equal(255d, result.Outputs["validMinIntensity"].Require<double>("validMinIntensity"));
            Assert.Equal(255d, result.Outputs["validMeanIntensity"].Require<double>("validMeanIntensity"), 6);
            // Old whole-image statistics stay unchanged and include the dark border.
            Assert.True(result.Outputs["meanIntensity"].Require<double>("meanIntensity") < 255d);
            Assert.True(result.Outputs["minIntensity"].Require<double>("minIntensity") < 255d);
        }
        finally
        {
            output.Dispose();
            mask.Dispose();
        }
    }

    [Fact]
    public async Task ValidMaskDependsOnSamplingNotPixelBrightness()
    {
        var json = JsonSerializer.Serialize(Brown());
        using var input = new Mat(480, 640, MatType.CV_8UC1, Scalar.All(0));
        var result = await new ImageUndistortNode().ExecuteAsync(Ctx(input.Clone(), json), Def("""{"sizeMapping":"strict"}"""), default);
        var mask = (VisionImage)result.Outputs["validMask"].Require<IVisionImage>("validMask");
        try
        {
            // A genuinely black source pixel is still inside the valid region: the mask is not a
            // non-black threshold. Center pixel must be valid and valid stats report 0.
            Assert.Equal(255, mask.Mat.At<byte>(240, 320));
            Assert.True(result.Outputs["validRatio"].Require<double>("validRatio") > 0.9);
            Assert.Equal(0d, result.Outputs["validMeanIntensity"].Require<double>("validMeanIntensity"));
        }
        finally { mask.Dispose(); }
    }

    [Fact]
    public async Task OutputIntrinsicsReportActualCorrectedCameraAndChangeWithFisheyeBalance()
    {
        var json = JsonSerializer.Serialize(Fisheye());
        using var input = new Mat(480, 640, MatType.CV_8UC1, Scalar.All(200));
        var balanced = await new ImageUndistortNode().ExecuteAsync(Ctx(input.Clone(), json),
            Def("""{"sizeMapping":"strict","fisheyeBalance":1}"""), default);
        var outputModel = JsonSerializer.Deserialize<CameraCalibrationModel>(balanced.Outputs["outputIntrinsics"].Require<string>("outputIntrinsics"))!;
        var outputSummary = (dynamic)balanced.Summary["outputIntrinsics"]!;
        var scaled = (dynamic)balanced.Summary["scaledIntrinsics"]!;
        Assert.Equal("brown_conrady", outputModel.LensModel);
        Assert.Equal(640, outputModel.ImageWidth);
        Assert.Equal(480, outputModel.ImageHeight);
        Assert.All(outputModel.DistCoeffs, coefficient => Assert.Equal(0d, coefficient));
        Assert.Equal((double)outputSummary.fx, outputModel.CameraMatrix[0][0], 9);
        Assert.Equal((double)outputSummary.cx, outputModel.CameraMatrix[0][2], 9);
        // Fisheye balance produces a new output camera matrix, not the scaled input intrinsics.
        Assert.True(Math.Abs(outputModel.CameraMatrix[0][0] - (double)scaled.fx) > 1d);

        var zeroBalance = await new ImageUndistortNode().ExecuteAsync(Ctx(input.Clone(), json),
            Def("""{"sizeMapping":"strict","fisheyeBalance":0}"""), default);
        var zeroSummary = (dynamic)zeroBalance.Summary["outputIntrinsics"]!;
        Assert.NotEqual((double)outputSummary.fx, (double)zeroSummary.fx, 3);

        // Non-fisheye models keep mapped input intrinsics as their output camera.
        var brown = await new ImageUndistortNode().ExecuteAsync(Ctx(input.Clone(), JsonSerializer.Serialize(Brown())),
            Def("""{"sizeMapping":"strict"}"""), default);
        var brownSummary = (dynamic)brown.Summary["outputIntrinsics"]!;
        Assert.Equal(500d, (double)brownSummary.fx);
        Assert.Equal(320d, (double)brownSummary.cx);
    }

    [Fact]
    public async Task PointsAreMappedThroughTheLensModelIntoTheCorrectedOutputFrame()
    {
        // Fisheye: project a known normalized point into the distorted source frame, then verify
        // the node maps it back to the corrected output camera (including the balance-scaled K).
        var fisheye = Fisheye();
        var fisheyeJson = JsonSerializer.Serialize(fisheye);
        const double normalizedX = 0.35, normalizedY = -0.22;
        using var objectPoints = new Mat(1, 1, MatType.CV_32FC3);
        objectPoints.Set(0, 0, new Point3f((float)normalizedX, (float)normalizedY, 1f));
        using var k = new Mat(3, 3, MatType.CV_64FC1);
        for (var r = 0; r < 3; r++) for (var c = 0; c < 3; c++) k.Set(r, c, fisheye.CameraMatrix[r][c]);
        using var d = new Mat(1, 4, MatType.CV_64FC1);
        for (var i = 0; i < 4; i++) d.Set(0, i, fisheye.DistCoeffs[i]);
        using var distorted = new Mat();
        using var jacobian = new Mat();
        using var rotation = new Mat(3, 1, MatType.CV_64FC1, Scalar.All(0));
        using var translation = new Mat(3, 1, MatType.CV_64FC1, Scalar.All(0));
        Cv2.FishEye.ProjectPoints(objectPoints, distorted, rotation, translation, k, d, 0, jacobian);
        var sourcePoint = distorted.At<Point2f>(0, 0);
        using var input = new Mat(480, 640, MatType.CV_8UC1, Scalar.All(200));
        var result = await new ImageUndistortNode().ExecuteAsync(
            Ctx(input.Clone(), fisheyeJson, [new VisionPoint2D(sourcePoint.X, sourcePoint.Y)]),
            Def("""{"sizeMapping":"strict","fisheyeBalance":0.5}"""), default);
        var mapped = result.Outputs["mappedPoints"].Require<IReadOnlyList<VisionPoint2D>>("mappedPoints");
        Assert.Single(mapped);
        var outputModel = JsonSerializer.Deserialize<CameraCalibrationModel>(result.Outputs["outputIntrinsics"].Require<string>("outputIntrinsics"))!;
        var expectedX = outputModel.CameraMatrix[0][0] * normalizedX + outputModel.CameraMatrix[0][2];
        var expectedY = outputModel.CameraMatrix[1][1] * normalizedY + outputModel.CameraMatrix[1][2];
        Assert.Equal(expectedX, mapped[0].X, 1);
        Assert.Equal(expectedY, mapped[0].Y, 1);
        // The mapping is not expressible as constant x/y scale around the principal point.
        var center = await new ImageUndistortNode().ExecuteAsync(
            Ctx(input.Clone(), fisheyeJson, [new VisionPoint2D(320, 240)]),
            Def("""{"sizeMapping":"strict","fisheyeBalance":0.5}"""), default);
        var mappedCenter = center.Outputs["mappedPoints"].Require<IReadOnlyList<VisionPoint2D>>("mappedPoints")[0];
        Assert.Equal(320d, mappedCenter.X, 1);
        Assert.Equal(240d, mappedCenter.Y, 1);
        Assert.NotEqual(320d + (sourcePoint.X - 320d) * outputModel.CameraMatrix[0][0] / 300d, mapped[0].X, 1);
    }

    [Fact]
    public async Task BrownConradyPointsFollowUndistortPointsAndFlagInvalidOutput()
    {
        var brown = Brown();
        const double normalizedX = 0.4, normalizedY = 0.25;
        using var objectPoints = new Mat(1, 1, MatType.CV_32FC3);
        objectPoints.Set(0, 0, new Point3f((float)normalizedX, (float)normalizedY, 1f));
        using var k = new Mat(3, 3, MatType.CV_64FC1);
        for (var r = 0; r < 3; r++) for (var c = 0; c < 3; c++) k.Set(r, c, brown.CameraMatrix[r][c]);
        using var d = new Mat(brown.DistCoeffs.Length, 1, MatType.CV_64FC1);
        for (var i = 0; i < brown.DistCoeffs.Length; i++) d.Set(i, 0, brown.DistCoeffs[i]);
        using var brownObjectPoints = new Mat(1, 1, MatType.CV_64FC3);
        brownObjectPoints.Set(0, 0, new Point3d(normalizedX, normalizedY, 1d));
        using var rotation = new Mat(3, 1, MatType.CV_64FC1, Scalar.All(0));
        using var translation = new Mat(3, 1, MatType.CV_64FC1, Scalar.All(0));
        using var projected = new Mat();
        Cv2.ProjectPoints(brownObjectPoints, rotation, translation, k, d, projected);
        var source = projected.At<Point2d>(0, 0);
        using var input = new Mat(480, 640, MatType.CV_8UC1, Scalar.All(180));
        var result = await new ImageUndistortNode().ExecuteAsync(
            Ctx(input.Clone(), JsonSerializer.Serialize(brown), [new VisionPoint2D(source.X, source.Y), new VisionPoint2D(-1000, -1000)]),
            Def("""{"sizeMapping":"strict"}"""), default);
        var mapped = result.Outputs["mappedPoints"].Require<IReadOnlyList<VisionPoint2D>>("mappedPoints");
        Assert.Equal(2, mapped.Count);
        Assert.Equal(500d * normalizedX + 320d, mapped[0].X, 1);
        Assert.Equal(500d * normalizedY + 240d, mapped[0].Y, 1);
        Assert.Equal(2L, result.Summary["mappedPointCount"]);
        Assert.Equal(1L, result.Summary["mappedPointsInvalidCount"]);
    }

    [Fact]
    public async Task NativePolynomialPointsUseLensModelAndStayDistinctFromAffine()
    {
        var native = new CameraCalibrationModel(640, 480, [[640, 0, 320], [0, 640, 240], [0, 0, 1]], new double[8], 0.1,
            NativeCameraType: "area_scan_polynomial",
            NativeCameraParameters: [0.006, 0.0, 0.0, 0.0, 20.0, 0.0, 0.006 / 640, 0.006 / 640, 320, 240, 640, 480],
            LensModel: "area_scan_polynomial");
        using var input = new Mat(480, 640, MatType.CV_8UC1, Scalar.All(255));
        var result = await new ImageUndistortNode().ExecuteAsync(
            Ctx(input.Clone(), JsonSerializer.Serialize(native), [new VisionPoint2D(450, 330), new VisionPoint2D(320, 240)]),
            Def("""{"sizeMapping":"strict"}"""), default);
        var mapped = result.Outputs["mappedPoints"].Require<IReadOnlyList<VisionPoint2D>>("mappedPoints");
        Assert.Equal(2, mapped.Count);
        Assert.InRange(Math.Sqrt(Math.Pow(mapped[0].X - 450, 2) + Math.Pow(mapped[0].Y - 330, 2)), 1, 100);
        Assert.Equal(320d, mapped[1].X, 2);
        Assert.Equal(240d, mapped[1].Y, 2);
        Assert.True(result.Outputs.ContainsKey("validMask"));
        Assert.True(result.Summary.ContainsKey("outputIntrinsics"));
    }

    [Fact]
    public void CatalogDeclaresMappingParametersValidOutputsAndPointMappingPorts()
    {
        var item = BuiltInNodeCatalog.Require("image.undistort");
        Assert.Contains(item.Parameters, parameter => parameter.Name == "sizeMapping" && parameter.DefaultValue?.ToString() == "strict");
        foreach (var name in new[] { "roiOffsetX", "roiOffsetY", "roiScaleX", "roiScaleY" })
            Assert.Contains(item.Parameters, parameter => parameter.Name == name);
        foreach (var name in new[] { "validPixelCount", "validRatio", "validMeanIntensity", "validMinIntensity", "validMaxIntensity", "outputIntrinsics", "mappedPoints" })
            Assert.Contains(item.Outputs, port => port.Name == name);
        Assert.Contains(item.Inputs, port => port.Name == "points" && port.DataType == VisionDataType.PointList);
    }

    [Fact]
    public async Task CropValidFov_MapCache_ReprojectionRms_PointComparison_AndPointsOnlyMode()
    {
        var brownJson = JsonSerializer.Serialize(Brown());
        using var input = new Mat(480, 640, MatType.CV_8UC1, Scalar.All(200));

        // First call populates map cache; cropValid crops to valid bounding box
        var first = await new ImageUndistortNode().ExecuteAsync(
            Ctx(input.Clone(), brownJson, [new VisionPoint2D(450, 330), new VisionPoint2D(320, 240)]),
            Def("""{"sizeMapping":"strict","fovMode":"cropValid","useMapCache":true}"""), default);
        using var firstOut = first.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(Brown().Rms, first.Outputs["reprojectionRms"].Require<double>("reprojectionRms"), 6);
        Assert.True(first.Outputs.ContainsKey("pointComparisonJson"));
        using var compDoc = JsonDocument.Parse(first.Outputs["pointComparisonJson"].Require<string>("pointComparisonJson"));
        Assert.Equal(2, compDoc.RootElement.GetArrayLength());
        Assert.True(compDoc.RootElement[0].GetProperty("shiftPx").GetDouble() > 0);

        // Second call hits map cache
        var second = await new ImageUndistortNode().ExecuteAsync(
            Ctx(input.Clone(), brownJson, [new VisionPoint2D(450, 330)]),
            Def("""{"sizeMapping":"strict","fovMode":"keepOriginal","useMapCache":true}"""), default);
        Assert.True((bool)second.Summary["mapCacheHit"]!);

        // pointsOnly mode maps batch points without warping full image
        var ptsOnly = await new ImageUndistortNode().ExecuteAsync(
            Ctx(input.Clone(), brownJson, [new VisionPoint2D(450, 330)]),
            Def("""{"sizeMapping":"strict","executionMode":"pointsOnly"}"""), default);
        Assert.Equal("pointsonly", ptsOnly.Summary["executionMode"]);
        Assert.Single(ptsOnly.Outputs["mappedPoints"].Require<IReadOnlyList<VisionPoint2D>>("mappedPoints"));
    }
}
