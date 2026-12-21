using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;
namespace VisionStudio.Engine.Tests;
public sealed class BatchIMeasurePreprocessTests
{
    private static NodeDefinition Def(string type, string json="{}") => new("test", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string,VisionValue> inputs) => new(inputs);
    private static VisionValue Img(Mat m) => VisionValue.Image(VisionImage.Own(m.Clone()));
    [Fact] public async Task PointLineDistance_SignedAndSegment()
    {
        var line=new VisionLine2D(new(0,0),new(10,0));
        var r=await new PointLineDistanceNode().ExecuteAsync(Ctx(new(){{"point",VisionValue.Point(new(5,3))},{"line",VisionValue.Line(line)}}),Def("measure.pointLineDistance"),CancellationToken.None);
        Assert.Equal(3d,(double)r.Outputs["distance"].Value!,6); Assert.True((bool)r.Outputs["withinSegment"].Value!);
        var below=await new PointLineDistanceNode().ExecuteAsync(Ctx(new(){{"point",VisionValue.Point(new(5,-3))},{"line",VisionValue.Line(line)}}),Def("measure.pointLineDistance"),CancellationToken.None);
        Assert.True((double)below.Outputs["signedDistance"].Value! != 0);
        await Assert.ThrowsAsync<InvalidOperationException>(async()=>await new PointLineDistanceNode().ExecuteAsync(Ctx(new(){{"point",VisionValue.Point(new(5,3))},{"line",VisionValue.Line(new(new(1,1),new(1,1)))}}),Def("measure.pointLineDistance"),CancellationToken.None));
    }
    [Fact] public async Task CircleSpacing_Relations()
    {
        var a=new VisionCircle(0,0,5);
        var sep=await new CircleSpacingNode().ExecuteAsync(Ctx(new(){{"circleA",VisionValue.Circle(a)},{"circleB",VisionValue.Circle(new(20,0,5))}}),Def("measure.circleSpacing"),CancellationToken.None);
        Assert.Equal("separate",(string)sep.Outputs["relation"].Value!); Assert.Equal(10d,(double)sep.Outputs["gap"].Value!,6);
        var cont=await new CircleSpacingNode().ExecuteAsync(Ctx(new(){{"circleA",VisionValue.Circle(new(0,0,10))},{"circleB",VisionValue.Circle(new(1,0,2))}}),Def("measure.circleSpacing"),CancellationToken.None);
        Assert.Equal("contained",(string)cont.Outputs["relation"].Value!);
        await Assert.ThrowsAsync<InvalidOperationException>(async()=>await new CircleSpacingNode().ExecuteAsync(Ctx(new(){{"circleA",VisionValue.Circle(new(0,0,-1))},{"circleB",VisionValue.Circle(a)}}),Def("measure.circleSpacing"),CancellationToken.None));
    }
    [Fact] public async Task FitNodes_RmsGateAndCounts()
    {
        var inputs=new Dictionary<string,VisionValue>();
        for(var i=0;i<6;i++) inputs[$"point{i+1}"]=VisionValue.Point(new(i*10,i*10));
        var line=await new FitLineNode().ExecuteAsync(Ctx(inputs),Def("measure.fitLine"),CancellationToken.None);
        Assert.Equal(6L,(long)line.Outputs["pointCount"].Value!);
        var noisy=new Dictionary<string,VisionValue>();
        for(var i=0;i<6;i++) noisy[$"point{i+1}"]=VisionValue.Point(new(i*10,i*10+(i%2==0?2:-2)));
        // 质量不合格改为结构化结果：不再抛异常，保留直线与残差供复检。
        var gated = await new FitLineNode().ExecuteAsync(Ctx(noisy),Def("measure.fitLine","{\"maxRmsError\":0.001}"),CancellationToken.None);
        Assert.False(gated.Outputs["found"].Require<bool>("found"));
        Assert.Equal("rms-exceeded", gated.Outputs["reason"].Require<string>("reason"));
        Assert.True(gated.Outputs.ContainsKey("line"));
        var circleInputs=new Dictionary<string,VisionValue>();
        for(var i=0;i<8;i++){var ang=i*Math.PI/4; circleInputs[$"point{i+1}"]=VisionValue.Point(new(50+20*Math.Cos(ang),50+20*Math.Sin(ang)));}
        var circle=await new FitCircleNode().ExecuteAsync(Ctx(circleInputs),Def("measure.fitCircle"),CancellationToken.None);
        Assert.Equal(20d,(double)circle.Outputs["radius"].Value!,3); Assert.Equal(8L,(long)circle.Outputs["pointCount"].Value!);
    }
    [Fact] public async Task ToleranceNodes_Verdicts()
    {
        var conc=await new ConcentricityNode().ExecuteAsync(Ctx(new(){{"circleA",VisionValue.Circle(new(0,0,10))},{"circleB",VisionValue.Circle(new(3,4,10))}}),Def("measure.concentricity","{\"maxCenterDistance\":4}"),CancellationToken.None);
        Assert.Equal(5d,(double)conc.Outputs["centerDistance"].Value!,6); Assert.False((bool)conc.Outputs["withinTolerance"].Value!);
        var h=new VisionLine2D(new(0,0),new(10,0)); var v=new VisionLine2D(new(0,0),new(0,10));
        var perp=await new PerpendicularityNode().ExecuteAsync(Ctx(new(){{"a",VisionValue.Line(h)},{"b",VisionValue.Line(v)}}),Def("measure.perpendicularity","{\"maxAngleErrorDeg\":1}"),CancellationToken.None);
        Assert.True((bool)perp.Outputs["withinTolerance"].Value!); Assert.Equal(90d,(double)perp.Outputs["measuredAngleDeg"].Value!,6);
        var par=await new ParallelismNode().ExecuteAsync(Ctx(new(){{"a",VisionValue.Line(h)},{"b",VisionValue.Line(v)}}),Def("measure.parallelism"),CancellationToken.None);
        Assert.Equal(90d,(double)par.Outputs["angleError"].Value!,6);
        await Assert.ThrowsAsync<InvalidOperationException>(async()=>await new ParallelismNode().ExecuteAsync(Ctx(new(){{"a",VisionValue.Line(h)},{"b",VisionValue.Line(v)}}),Def("measure.parallelism","{\"maxAngleErrorDeg\":100}"),CancellationToken.None));
    }
    [Fact] public async Task Preprocess_StrictModesAndDiagnostics()
    {
        using var color=new Mat(10,10,MatType.CV_8UC3,new Scalar(10,100,200));
        var gray=await new GrayscaleNode().ExecuteAsync(Ctx(new(){{"image",Img(color)}}),Def("image.grayscale","{\"mode\":\"luminance\"}"),CancellationToken.None);
        Assert.Contains("image.channel",(string)gray.Outputs["diagnostics"].Value!);
        await Assert.ThrowsAsync<InvalidOperationException>(async()=>await new GrayscaleNode().ExecuteAsync(Ctx(new(){{"image",Img(color)}}),Def("image.grayscale","{\"mode\":\"bogus\"}"),CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(async()=>await new ChannelExtractNode().ExecuteAsync(Ctx(new(){{"image",Img(color)}}),Def("image.channel","{\"channel\":\"bogus\"}"),CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(async()=>await new GaussianBlurNode().ExecuteAsync(Ctx(new(){{"image",Img(color)}}),Def("image.blur.gaussian","{\"sigmaX\":-1}"),CancellationToken.None));
        var median=await new MedianBlurNode().ExecuteAsync(Ctx(new(){{"image",Img(color)}}),Def("image.blur.median","{\"kernelSize\":4}"),CancellationToken.None);
        Assert.Contains("\"kernelSize\":5",(string)median.Outputs["diagnostics"].Value!);
        await Assert.ThrowsAsync<InvalidOperationException>(async()=>await new AdaptiveThresholdNode().ExecuteAsync(Ctx(new(){{"image",Img(color)}}),Def("image.threshold.adaptive","{\"method\":\"bogus\"}"),CancellationToken.None));
    }
    [Fact] public async Task OtsuResizeRotateRotatedRect_Diagnostics()
    {
        using var half=new Mat(10,20,MatType.CV_8UC1,Scalar.All(0));
        half[new Rect(0,0,10,10)]=new Mat(10,10,MatType.CV_8UC1,Scalar.All(255));
        var otsu=await new OtsuThresholdNode().ExecuteAsync(Ctx(new(){{"image",Img(half)}}),Def("image.threshold.otsu"),CancellationToken.None);
        Assert.Equal(0.5,(double)otsu.Outputs["foregroundRatio"].Value!,3);
        var resize=await new ImageResizeNode().ExecuteAsync(Ctx(new(){{"image",Img(half)}}),Def("image.resize","{\"width\":40,\"height\":20,\"interpolation\":\"nearest\"}"),CancellationToken.None);
        Assert.Equal(40L,(long)resize.Outputs["outputWidth"].Value!);
        var rotate=await new ImageRotateNode().ExecuteAsync(Ctx(new(){{"image",Img(half)}}),Def("image.rotate","{\"angleDeg\":90,\"expand\":true}"),CancellationToken.None);
        Assert.Contains("image.rotate",(string)rotate.Outputs["diagnostics"].Value!);
        using var rectImg=new Mat(40,40,MatType.CV_8UC1,Scalar.All(0));
        Cv2.Rectangle(rectImg,new Rect(10,10,20,10),Scalar.All(255),-1);
        var rr=await new RotatedRectangleNode().ExecuteAsync(Ctx(new(){{"image",Img(rectImg)}}),Def("measure.rotatedRect","{\"minArea\":100}"),CancellationToken.None);
        Assert.True((double)rr.Outputs["width"].Value! >= 19); Assert.True((double)rr.Outputs["aspectRatio"].Value! > 1.5);
        await Assert.ThrowsAsync<InvalidOperationException>(async()=>await new RotatedRectangleNode().ExecuteAsync(Ctx(new(){{"image",Img(rectImg)}}),Def("measure.rotatedRect","{\"minArea\":0}"),CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(async()=>await new RotatedRectangleNode().ExecuteAsync(Ctx(new(){{"image",Img(rectImg)}}),Def("measure.rotatedRect","{\"minArea\":100000}"),CancellationToken.None));
    }
    [Fact] public async Task ResizeRotate_RejectInvalidSizesEmptyInputAndPixelBudget()
    {
        using var image = new Mat(20, 10, MatType.CV_8UC1, Scalar.All(0));
        foreach (var json in new[] { "{\"width\":-1}", "{\"width\":0}", "{\"width\":\"bad\"}" })
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await new ImageResizeNode().ExecuteAsync(Ctx(new() { ["image"] = Img(image) }), Def("image.resize", json), CancellationToken.None));

        var inherited = await new ImageResizeNode().ExecuteAsync(Ctx(new() { ["image"] = Img(image) }),
            Def("image.resize", "{\"interpolation\":\"nearest\"}"), CancellationToken.None);
        Assert.Equal(10L, (long)inherited.Outputs["outputWidth"].Value!);
        Assert.Equal(20L, (long)inherited.Outputs["outputHeight"].Value!);

        var resizeBudget = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ImageResizeNode().ExecuteAsync(Ctx(new() { ["image"] = Img(image) }),
                Def("image.resize", "{\"width\":100,\"height\":20,\"interpolation\":\"nearest\",\"maxOutputPixels\":1000}"), CancellationToken.None));
        Assert.Contains("pixelBudgetExceeded", resizeBudget.Message);

        using var big = new Mat(100, 100, MatType.CV_8UC1, Scalar.All(0));
        var rotateBudget = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ImageRotateNode().ExecuteAsync(Ctx(new() { ["image"] = Img(big) }),
                Def("image.rotate", "{\"angleDeg\":45,\"expand\":true,\"maxOutputPixels\":1000}"), CancellationToken.None));
        Assert.Contains("pixelBudgetExceeded", rotateBudget.Message);

        using var empty = new Mat();
        var emptyError = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ImageRotateNode().ExecuteAsync(Ctx(new() { ["image"] = Img(empty) }), Def("image.rotate"), CancellationToken.None));
        Assert.Contains("imageEmpty", emptyError.Message);

        var normalized = await new ImageRotateNode().ExecuteAsync(Ctx(new() { ["image"] = Img(big) }),
            Def("image.rotate", "{\"angleDeg\":450,\"expand\":false}"), CancellationToken.None);
        Assert.Contains("\"normalizedAngleDeg\":90", (string)normalized.Outputs["diagnostics"].Value!);
    }

    [Fact]
    public async Task Crop_RotatedRect_ZeroCopy_AndMaxCropPixels()
    {
        using var src = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(10));
        Cv2.Rectangle(src, new Rect(20, 20, 20, 20), Scalar.All(200), -1);
        using var srcImg = VisionImage.Own(src.Clone());
        srcImg.SetMetadata(new Dictionary<string, string> { ["calibrationId"] = "cal-crop" });

        // Zero-copy view shares underlying buffer with srcImg.Mat
        var zeroCopyRes = await new ImageCropNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(srcImg) }),
            Def("image.crop", """{"x":20,"y":20,"width":20,"height":20,"copyMode":"zeroCopy"}"""),
            CancellationToken.None);
        using var zeroOut = zeroCopyRes.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal("zeroCopy", zeroCopyRes.Summary["copyMode"]);
        Assert.Equal("cal-crop", zeroOut.Metadata["calibrationId"]);
        Assert.True(zeroOut.Mat.IsSubmatrix());

        // Rotated rectangle crop via rotatedRect port
        var rotRect = new VisionRectangle2D(30, 30, 16, 16, 45);
        var rotRes = await new ImageCropNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(srcImg), ["rotatedRect"] = VisionValue.Rectangle(rotRect) }),
            Def("image.crop", "{}"),
            CancellationToken.None);
        using var rotOut = rotRes.Outputs["image"].Require<VisionImage>("image");
        using var rotMask = rotRes.Outputs["roiMask"].Require<VisionImage>("roiMask");
        Assert.Equal(16, rotOut.Width);
        Assert.Equal(16, rotOut.Height);
        Assert.Equal(256, Cv2.CountNonZero(rotMask.Mat));

        // maxCropPixels budget rejects oversized crop
        var budgetEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ImageCropNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(srcImg) }),
                Def("image.crop", """{"x":0,"y":0,"width":50,"height":50,"maxCropPixels":1000}"""),
                CancellationToken.None).AsTask());
        Assert.Contains("pixelBudgetExceeded", budgetEx.Message);
    }

    [Fact]
    public async Task Resize_Lanczos_ScalesRoi_PixelSize_AndCalibrationMetadata()
    {
        using var mat = new Mat(32, 64, MatType.CV_16UC1, Scalar.All(1000));
        Cv2.Rectangle(mat, new Rect(16, 8, 32, 16), Scalar.All(40000), -1);
        using var img = VisionImage.Own(mat);
        var calJson = JsonSerializer.Serialize(new CameraCalibrationModel(
            64, 32, [[500.0, 0.0, 31.5], [0.0, 500.0, 15.5], [0.0, 0.0, 1.0]], new double[5], 0.1));
        img.SetMetadata(new Dictionary<string, string>
        {
            ["pixelSizeUm"] = "4.0",
            ["calibrationJson"] = calJson
        });
        var roi = new VisionRoi(VisionRoiType.Rectangle, X: 10, Y: 4, Width: 20, Height: 10);

        var res = await new ImageResizeNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(img), ["roi"] = VisionValue.Roi(roi) }),
            Def("image.resize", """{"width":128,"height":64,"interpolation":"lanczos","inputKind":"gray"}"""),
            CancellationToken.None);

        using var outImg = res.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(MatType.CV_16U, outImg.Mat.Depth());
        Assert.Equal(2.0, res.Outputs["scaleX"].Require<double>("scaleX"), 6);
        Assert.Equal(2.0, res.Outputs["scaleY"].Require<double>("scaleY"), 6);

        var scaledRoi = res.Outputs["scaledRoi"].Require<VisionRoi>("scaledRoi");
        Assert.Equal(20.0, scaledRoi.X!.Value, 6);
        Assert.Equal(8.0, scaledRoi.Y!.Value, 6);
        Assert.Equal(40.0, scaledRoi.Width!.Value, 6);
        Assert.Equal(20.0, scaledRoi.Height!.Value, 6);

        Assert.Equal("2", outImg.Metadata["pixelSizeUm"]);
        var updatedCal = JsonSerializer.Deserialize<CameraCalibrationModel>(
            res.Outputs["updatedCalibrationJson"].Require<string>("updatedCalibrationJson"))!;
        Assert.Equal(128, updatedCal.ImageWidth);
        Assert.Equal(64, updatedCal.ImageHeight);
        Assert.Equal(1000.0, updatedCal.CameraMatrix[0][0], 6);
        Assert.Equal(63.5, updatedCal.CameraMatrix[0][2], 6);
    }

    [Fact]
    public async Task Rotate_CustomCenter_BorderMode_ValidMask_RoiUpdate_AndMetadata()
    {
        using var mat = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(100));
        using var img = VisionImage.Own(mat);
        img.SetMetadata(new Dictionary<string, string> { ["cameraId"] = "cam-rot" });
        var roi = new VisionRoi(VisionRoiType.Circle, X: 20, Y: 16, Radius: 5);

        var res = await new ImageRotateNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(img), ["roi"] = VisionValue.Roi(roi) }),
            Def("image.rotate", """{"angleDeg":90,"expand":false,"centerMode":"custom","centerX":15.5,"centerY":15.5,"borderMode":"reflect","inputKind":"gray"}"""),
            CancellationToken.None);

        using var outImg = res.Outputs["image"].Require<VisionImage>("image");
        using var maskImg = res.Outputs["validMask"].Require<VisionImage>("validMask");
        Assert.Equal(32, outImg.Width);
        Assert.Equal(32, outImg.Height);
        Assert.Equal("cam-rot", outImg.Metadata["cameraId"]);
        Assert.True(Cv2.CountNonZero(maskImg.Mat) > 0);
        Assert.False(string.IsNullOrWhiteSpace(res.Outputs["rotationMatrixJson"].Require<string>("rotationMatrixJson")));

        var rotatedRoi = res.Outputs["rotatedRoi"].Require<VisionRoi>("rotatedRoi");
        Assert.Equal(VisionRoiType.Circle, rotatedRoi.Type);
        // 90 deg CCW around (15.5, 15.5): (20, 16) -> (16, 11)
        Assert.InRange(rotatedRoi.X!.Value, 15.5, 16.5);
        Assert.InRange(rotatedRoi.Y!.Value, 10.5, 11.5);
    }

    [Fact]
    public async Task Perspective_AutoOrder_Collinear_ReprojectionError_DistortionGuard_AndCalibrationBinding()
    {
        using var mat = new Mat(120, 120, MatType.CV_8UC1, Scalar.All(40));
        Cv2.Rectangle(mat, new Rect(20, 20, 80, 80), Scalar.All(200), -1);
        using var img = VisionImage.Own(mat);

        // Auto-order scrambled corners (BR, TL, BL, TR) + calibration version binding
        var autoRes = await new PerspectiveCorrectionNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(img) }),
            Def("image.perspective",
                """{"x1":100,"y1":100,"x2":20,"y2":20,"x3":20,"y3":100,"x4":100,"y4":20,"cornerOrderMode":"autoOrder","calibrationAssetId":"persp-1","calibrationVersion":"v2.1"}"""),
            CancellationToken.None);

        using var outImg = autoRes.Outputs["image"].Require<VisionImage>("image");
        using var maskImg = autoRes.Outputs["validMask"].Require<VisionImage>("validMask");
        Assert.InRange(autoRes.Outputs["reprojectionErrorPx"].Require<double>("reprojectionErrorPx"), 0, 1e-3);
        Assert.Equal("v2.1", autoRes.Outputs["calibrationVersion"].Require<string>("calibrationVersion"));
        Assert.Equal("v2.1", outImg.Metadata["calibrationVersion"]);
        Assert.Equal("persp-1", outImg.Metadata["calibrationAssetId"]);
        Assert.True(Cv2.CountNonZero(maskImg.Mat) > 0);

        // Collinear triplet rejected
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new PerspectiveCorrectionNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(img) }),
                Def("image.perspective", """{"x1":10,"y1":10,"x2":50,"y2":10,"x3":90,"y3":10,"x4":10,"y4":90}"""),
                CancellationToken.None).AsTask());

        // Excessive perspective skew rejected when maxPerspectiveRatio is set
        var skewEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new PerspectiveCorrectionNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(img) }),
                Def("image.perspective", """{"x1":10,"y1":10,"x2":110,"y2":10,"x3":70,"y3":100,"x4":50,"y4":100,"maxPerspectiveRatio":2.0}"""),
                CancellationToken.None).AsTask());
        Assert.Contains("excessiveDistortion", skewEx.Message);
    }
}
