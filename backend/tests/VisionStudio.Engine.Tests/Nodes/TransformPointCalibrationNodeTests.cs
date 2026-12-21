using System.Collections.Immutable;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class TransformPointCalibrationNodeTests
{
    private static NodeDefinition Def(string json = "{}")
        => new("tp", "coordinate.transformPoint", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);
    private static async Task<NodeExecutorResult> Execute(Dictionary<string, VisionValue> inputs, string json = "{}")
        => await new TransformPointNode().ExecuteAsync(Ctx(inputs), Def(json), CancellationToken.None);
    private static Task<InvalidOperationException> Fail(Dictionary<string, VisionValue> inputs, string json = "{}")
        => Assert.ThrowsAsync<InvalidOperationException>(() => Execute(inputs, json));
    private static VisionTransform2D IdentityPlanar() => VisionTransform2DMath.Rigid("ImagePixel", "World", "mm", 0, 0, 0);
    private static void AssertClose(double expected, double actual, double tolerance = 1e-9) => Assert.InRange(Math.Abs(expected - actual), 0, tolerance);

    private static CameraCalibrationModel Pinhole(double fx, double fy, double cx, double cy, int width, int height, double[]? dist = null, double rms = 0.5, string lens = "brown_conrady")
        => new(width, height, [[fx, 0, cx], [0, fy, cy], [0, 0, 1]], dist ?? [0, 0, 0, 0, 0], rms, LensModel: lens);

    private static string ModelJson(CameraCalibrationModel model) => JsonSerializer.Serialize(model);

    private static VisionTransform3D PlaneToCamera(double tx, double ty, double tz, double rvecX = 0, double rvecY = 0, double rvecZ = 0)
    {
        var theta = Math.Sqrt(rvecX * rvecX + rvecY * rvecY + rvecZ * rvecZ);
        double[] r;
        if (theta < 1e-15) r = [1, 0, 0, 0, 1, 0, 0, 0, 1];
        else
        {
            var kx = rvecX / theta; var ky = rvecY / theta; var kz = rvecZ / theta;
            var c = Math.Cos(theta); var s = Math.Sin(theta); var v = 1 - c;
            r = [c + kx * kx * v, kx * ky * v - kz * s, kx * kz * v + ky * s, ky * kx * v + kz * s, c + ky * ky * v, ky * kz * v - kx * s, kz * kx * v - ky * s, kz * ky * v + kx * s, c + kz * kz * v];
        }
        return new VisionTransform3D("Plane", "Camera", "mm", ImmutableArray.Create(r[0], r[1], r[2], tx, r[3], r[4], r[5], ty, r[6], r[7], r[8], tz, 0d, 0, 0, 1));
    }

    [Fact]
    public async Task TransformPoint_AppliesPixelConventionRoiOffsetAndImageScale()
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["point"] = VisionValue.Point(new VisionPoint2D(10, 20)),
            ["transform"] = VisionValue.Transform(IdentityPlanar())
        };
        var result = await Execute(inputs, """{"pixelConvention":"corner","roiOffsetX":100,"roiOffsetY":50,"imageScaleX":2,"imageScaleY":2,"calibrationWidth":1000,"calibrationHeight":800}""");
        Assert.Equal("planar", result.Outputs["transformMode"].Require<string>("transformMode"));
        Assert.Equal("corner", result.Outputs["pixelConvention"].Require<string>("pixelConvention"));
        AssertClose(104.75, result.Outputs["calibrationPixelX"].Require<double>("calibrationPixelX"));
        AssertClose(59.75, result.Outputs["calibrationPixelY"].Require<double>("calibrationPixelY"));
        AssertClose(104.75, result.Outputs["x"].Require<double>("x"));
        AssertClose(59.75, result.Outputs["y"].Require<double>("y"));
        Assert.Equal("none", result.Outputs["distortionModel"].Require<string>("distortionModel"));
        Assert.False(result.Outputs["distortionApplied"].Require<bool>("distortionApplied"));
        Assert.True(result.Outputs["calibrationRegionChecked"].Require<bool>("calibrationRegionChecked"));
        Assert.True(result.Outputs["withinCalibrationRegion"].Require<bool>("withinCalibrationRegion"));
        Assert.False(result.Outputs["extrapolationWarning"].Require<bool>("extrapolationWarning"));
        Assert.False(result.Outputs["physicalErrorKnown"].Require<bool>("physicalErrorKnown"));
        Assert.Equal("unbound", result.Outputs["calibrationStatus"].Require<string>("calibrationStatus"));
        var diag = result.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.Contains("roiOffsetX", diag);
        Assert.Contains("imageScaleX", diag);
    }

    [Fact]
    public async Task TransformPoint_BrownConradyUndistortionAndPhysicalErrorEstimate()
    {
        var model = Pinhole(500, 500, 500, 400, 1000, 800, [0.1, 0, 0, 0, 0], rms: 0.5);
        var inputs = new Dictionary<string, VisionValue>
        {
            ["point"] = VisionValue.Point(new VisionPoint2D(600, 400)),
            ["transform"] = VisionValue.Transform(IdentityPlanar()),
            ["calibrationJson"] = VisionValue.String(ModelJson(model))
        };
        var result = await Execute(inputs);
        Assert.Equal("brown_conrady", result.Outputs["distortionModel"].Require<string>("distortionModel"));
        Assert.True(result.Outputs["distortionApplied"].Require<bool>("distortionApplied"));
        var calX = result.Outputs["calibrationPixelX"].Require<double>("calibrationPixelX");
        var undistX = result.Outputs["undistortedPixelX"].Require<double>("undistortedPixelX");
        AssertClose(600, calX);
        Assert.True(undistX < calX && calX - undistX < 1, $"expected undistorted X moved inward, got {undistX} vs {calX}");
        Assert.True(result.Outputs["physicalErrorKnown"].Require<bool>("physicalErrorKnown"));
        AssertClose(0.5, result.Outputs["physicalErrorPx"].Require<double>("physicalErrorPx"));
        Assert.InRange(result.Outputs["physicalErrorEstimate"].Require<double>("physicalErrorEstimate"), 0.45, 0.56);
        Assert.Equal("mm", result.Outputs["physicalErrorUnit"].Require<string>("physicalErrorUnit"));
        Assert.Contains("calibration.model.rms", result.Outputs["physicalErrorSource"].Require<string>("physicalErrorSource"));
        Assert.True(result.Outputs["withinCalibrationRegion"].Require<bool>("withinCalibrationRegion"));
        Assert.Contains("brown_conrady", result.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task TransformPoint_FisheyeZeroAndPositiveDistortionStayFinite()
    {
        var fisheye = Pinhole(500, 500, 500, 400, 1000, 800, [0.05, 0, 0, 0], rms: 0.4, lens: "opencv_fisheye");
        var result = await Execute(new()
        {
            ["point"] = VisionValue.Point(new VisionPoint2D(650, 400)),
            ["transform"] = VisionValue.Transform(IdentityPlanar()),
            ["calibrationJson"] = VisionValue.String(ModelJson(fisheye))
        });
        Assert.Equal("opencv_fisheye", result.Outputs["distortionModel"].Require<string>("distortionModel"));
        Assert.True(result.Outputs["distortionApplied"].Require<bool>("distortionApplied"));
        var calX = result.Outputs["calibrationPixelX"].Require<double>("calibrationPixelX");
        var undistX = result.Outputs["undistortedPixelX"].Require<double>("undistortedPixelX");
        Assert.True(double.IsFinite(undistX) && undistX > calX && undistX < calX + 10, $"expected fisheye r=tan(theta) correction beyond the distorted radius, got {undistX} vs {calX}");
        Assert.True(result.Outputs["physicalErrorKnown"].Require<bool>("physicalErrorKnown"));
    }

    [Fact]
    public async Task TransformPoint_IntrinsicsAndExtrinsicsRayPlaneProjection()
    {
        var model = Pinhole(1000, 1000, 640, 360, 1280, 720, [0, 0, 0, 0, 0], rms: 0.25);
        var inputs = new Dictionary<string, VisionValue>
        {
            ["point"] = VisionValue.Point(new VisionPoint2D(740, 360)),
            ["calibrationJson"] = VisionValue.String(ModelJson(model)),
            ["extrinsics"] = VisionValue.Transform3D(PlaneToCamera(0, 0, 1000))
        };
        var result = await Execute(inputs);
        Assert.Equal("intrinsicsExtrinsics", result.Outputs["transformMode"].Require<string>("transformMode"));
        Assert.True(result.Outputs["extrinsicsUsed"].Require<bool>("extrinsicsUsed"));
        AssertClose(100, result.Outputs["x"].Require<double>("x"));
        AssertClose(0, result.Outputs["y"].Require<double>("y"));
        AssertClose(1000, result.Outputs["rayScale"].Require<double>("rayScale"));
        Assert.Equal("Plane", result.Outputs["frame"].Require<string>("frame"));
        Assert.Equal("Camera", result.Outputs["sourceFrame"].Require<string>("sourceFrame"));
        Assert.Equal("Plane", result.Outputs["targetFrame"].Require<string>("targetFrame"));
        AssertClose(0.25, result.Outputs["physicalErrorEstimate"].Require<double>("physicalErrorEstimate"), 1e-6);
        Assert.True(result.Outputs["withinCalibrationRegion"].Require<bool>("withinCalibrationRegion"));
    }

    [Fact]
    public async Task TransformPoint_RayPlaneExtrinsicsJsonRvecTvecForm()
    {
        var model = Pinhole(1000, 1000, 640, 360, 1280, 720, [0, 0, 0, 0, 0], rms: 0.25);
        var parameters = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["calibrationJson"] = ModelJson(model),
            ["extrinsicsJson"] = """{"rvec":[0,0,0],"tvec":[0,0,1000],"sourceFrame":"Plane","targetFrame":"Camera","unit":"mm"}"""
        });
        var result = await Execute(new() { ["point"] = VisionValue.Point(new VisionPoint2D(740, 360)) }, parameters);
        Assert.Equal("intrinsicsExtrinsics", result.Outputs["transformMode"].Require<string>("transformMode"));
        AssertClose(100, result.Outputs["x"].Require<double>("x"));
        AssertClose(0, result.Outputs["y"].Require<double>("y"));
        Assert.Equal("Plane", result.Outputs["frame"].Require<string>("frame"));
    }

    [Fact]
    public async Task TransformPoint_ReportsExtrapolationAndCustomRegion()
    {
        var model = Pinhole(500, 500, 500, 400, 1000, 800, null, rms: 0.5);
        var outside = await Execute(new()
        {
            ["point"] = VisionValue.Point(new VisionPoint2D(2000, 100)),
            ["transform"] = VisionValue.Transform(IdentityPlanar())
        }, JsonSerializer.Serialize(new Dictionary<string, object?> { ["calibrationJson"] = ModelJson(model) }));
        Assert.False(outside.Outputs["withinCalibrationRegion"].Require<bool>("withinCalibrationRegion"));
        Assert.True(outside.Outputs["calibrationRegionChecked"].Require<bool>("calibrationRegionChecked"));
        Assert.True(outside.Outputs["extrapolationWarning"].Require<bool>("extrapolationWarning"));
        Assert.Contains("calibration-extrapolation", outside.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.True(outside.Outputs["warningCount"].Require<long>("warningCount") >= 1);

        var custom = await Execute(new()
        {
            ["point"] = VisionValue.Point(new VisionPoint2D(50, 50)),
            ["transform"] = VisionValue.Transform(IdentityPlanar())
        }, JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["calibrationJson"] = ModelJson(model),
            ["calibrationRegionJson"] = """{"minX":100,"maxX":200,"minY":100,"maxY":200}"""
        }));
        Assert.False(custom.Outputs["withinCalibrationRegion"].Require<bool>("withinCalibrationRegion"));
        Assert.True(custom.Outputs["extrapolationWarning"].Require<bool>("extrapolationWarning"));

        var polygon = await Execute(new()
        {
            ["point"] = VisionValue.Point(new VisionPoint2D(150, 150)),
            ["transform"] = VisionValue.Transform(IdentityPlanar())
        }, JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["calibrationJson"] = ModelJson(model),
            ["calibrationRegionJson"] = """{"polygon":[[100,100],[200,100],[200,200],[100,200]]}"""
        }));
        Assert.True(polygon.Outputs["withinCalibrationRegion"].Require<bool>("withinCalibrationRegion"));
        Assert.False(polygon.Outputs["extrapolationWarning"].Require<bool>("extrapolationWarning"));
    }

    [Fact]
    public async Task TransformPoint_BindsCalibrationAssetVersionAndRejectsMismatch()
    {
        var model = Pinhole(500, 500, 500, 400, 1000, 800);
        var wrapper = JsonSerializer.Serialize(new Dictionary<string, object?> { ["assetId"] = "cam-intr-01", ["version"] = "3", ["model"] = model });
        var bound = await Execute(new()
        {
            ["point"] = VisionValue.Point(new VisionPoint2D(500, 400)),
            ["transform"] = VisionValue.Transform(IdentityPlanar()),
            ["calibrationJson"] = VisionValue.String(wrapper)
        }, """{"calibrationAsset":"cam-intr-01","calibrationVersion":"3"}""");
        Assert.Equal("bound", bound.Outputs["calibrationStatus"].Require<string>("calibrationStatus"));
        Assert.Equal("cam-intr-01", bound.Outputs["calibrationAsset"].Require<string>("calibrationAsset"));
        Assert.Equal("3", bound.Outputs["calibrationVersion"].Require<string>("calibrationVersion"));
        Assert.NotEmpty(bound.Outputs["calibrationHash"].Require<string>("calibrationHash"));

        var embeddedOnly = await Execute(new()
        {
            ["point"] = VisionValue.Point(new VisionPoint2D(500, 400)),
            ["transform"] = VisionValue.Transform(IdentityPlanar()),
            ["calibrationJson"] = VisionValue.String(wrapper)
        });
        Assert.Equal("bound", embeddedOnly.Outputs["calibrationStatus"].Require<string>("calibrationStatus"));
        Assert.Equal("cam-intr-01", embeddedOnly.Outputs["calibrationAsset"].Require<string>("calibrationAsset"));

        var mismatch = await Fail(new()
        {
            ["point"] = VisionValue.Point(new VisionPoint2D(500, 400)),
            ["transform"] = VisionValue.Transform(IdentityPlanar()),
            ["calibrationJson"] = VisionValue.String(wrapper)
        }, """{"calibrationAsset":"cam-intr-01","calibrationVersion":"4"}""");
        Assert.Contains("errorCode=assetMismatch", mismatch.Message);

        var incomplete = await Fail(new()
        {
            ["point"] = VisionValue.Point(new VisionPoint2D(500, 400)),
            ["transform"] = VisionValue.Transform(IdentityPlanar()),
            ["calibrationJson"] = VisionValue.String(wrapper)
        }, """{"calibrationAsset":"cam-intr-01"}""");
        Assert.Contains("calibrationAssetIncomplete", incomplete.Message);
    }

    [Fact]
    public async Task TransformPoint_RejectsInvalidMappingsAndModes()
    {
        var transform = VisionValue.Transform(IdentityPlanar());
        var point = VisionValue.Point(new VisionPoint2D(1, 2));
        var convention = await Fail(new() { ["point"] = point, ["transform"] = transform }, """{"pixelConvention":"top-left"}""");
        Assert.Contains("errorCode=invalidParameter", convention.Message);
        var scale = await Fail(new() { ["point"] = point, ["transform"] = transform }, """{"imageScaleX":0}""");
        Assert.Contains("imageScaleInvalid", scale.Message);
        var noTransform = await Fail(new() { ["point"] = point });
        Assert.Contains("errorCode=missingInput", noTransform.Message);
        var extrinsicsNoCal = await Fail(new()
        {
            ["point"] = point,
            ["extrinsics"] = VisionValue.Transform3D(PlaneToCamera(0, 0, 1000))
        });
        Assert.Contains("calibrationRequired", extrinsicsNoCal.Message);
        var model = Pinhole(1000, 1000, 640, 360, 1280, 720);
        var badExtrinsics = await Fail(new()
        {
            ["point"] = point,
            ["transform"] = transform,
            ["calibrationJson"] = VisionValue.String(ModelJson(model))
        }, """{"extrinsicsJson":"{\"rvec\":[0,0,0],\"tvec\":[0,0,1000]}"}""");
        Assert.Contains("conflictingInputs", badExtrinsics.Message);
        var badJson = await Fail(new()
        {
            ["point"] = point,
            ["calibrationJson"] = VisionValue.String(ModelJson(model))
        }, """{"extrinsicsJson":"{\"matrix\":[2,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1]}"}""");
        Assert.Contains("extrinsicsInvalid", badJson.Message);
        var badCal = await Fail(new()
        {
            ["point"] = point,
            ["transform"] = transform
        }, """{"distortionMode":"fisheye"}""");
        Assert.Contains("calibrationRequired", badCal.Message);
        var badRegion = await Fail(new()
        {
            ["point"] = point,
            ["transform"] = transform
        }, """{"calibrationRegionJson":"{\"minX\":10,\"maxX\":5,\"minY\":0,\"maxY\":10}"}""");
        Assert.Contains("regionInvalid", badRegion.Message);
    }
}
