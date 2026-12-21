using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// match.feature 改进验证（2026-12-18）：SIFT/ORB/AKAZE 选择与描述子类型检查、Lowe ratio test、
/// 交叉验证、可配置 RANSAC、内点数量/比例、重投影误差、重复率、重复纹理警告、多候选、
/// 特征点数量上下限、低纹理失败诊断与特征点可视化。
/// </summary>
public sealed class FeatureMatchImprovementTests
{
    [Theory]
    [InlineData("sift", "float32-l2")]
    [InlineData("orb", "binary-hamming")]
    [InlineData("akaze", "binary-hamming")]
    public async Task FeatureMatch_DetectorSelectionReportsDescriptorAndKeyOutputs(string detector, string expectedDescriptor)
    {
        using var pattern = TexturedPattern();
        using var scene = WarpedScene(pattern, angleDeg: 18, scale: 1.15, centreX: 300, centreY: 260);
        var result = await Run(new FeatureMatchNode(), scene, pattern,
            $$"""{"detector":"{{detector}}","transformType":"similarity","maxFeatures":4000,"minInliers":6,"ransacMaxIterations":1500,"ransacConfidence":0.995}""");

        Assert.True(result.Outputs["found"].Require<bool>("found"), Diagnostics(result));
        Assert.Equal(expectedDescriptor, result.Outputs["descriptorType"].Require<string>("descriptorType"));
        var keypointCount = result.Outputs["keypointCount"].Require<long>("keypointCount");
        Assert.Equal(result.Outputs["sceneKeypoints"].Require<long>("sceneKeypoints")
            + result.Outputs["templateKeypoints"].Require<long>("templateKeypoints"), keypointCount);
        Assert.True(keypointCount > 0);
        var candidateMatchCount = result.Outputs["candidateMatchCount"].Require<long>("candidateMatchCount");
        Assert.True(candidateMatchCount >= result.Outputs["inlierCount"].Require<long>("inlierCount"));
        Assert.Equal(result.Outputs["matchCount"].Require<long>("matchCount"), candidateMatchCount);
        Assert.InRange(result.Outputs["inlierRatio"].Require<double>("inlierRatio"), 0, 1);
        Assert.Equal(result.Outputs["reprojErrorPx"].Require<double>("reprojErrorPx"),
            result.Outputs["reprojectionError"].Require<double>("reprojectionError"), 9);
        Assert.InRange(result.Outputs["reprojectionError"].Require<double>("reprojectionError"), 0, 4.0);
        Assert.InRange(result.Outputs["repeatability"].Require<double>("repeatability"), 0.01, 1.0);
        Assert.Equal(result.Outputs["angle"].Require<double>("angle"),
            result.Outputs["rotationDeg"].Require<double>("rotationDeg"), 9);
        Assert.InRange(result.Outputs["angle"].Require<double>("angle"), -21, -15);
        Assert.InRange(result.Outputs["scale"].Require<double>("scale"), 1.1, 1.2);
        Assert.True(result.Outputs["scaleX"].Require<double>("scaleX") > 0);
        Assert.True(result.Outputs["scaleY"].Require<double>("scaleY") > 0);
        Assert.False(result.Outputs["lowTexture"].Require<bool>("lowTexture"));
        Assert.Equal("none", result.Outputs["lowTextureReason"].Require<string>("lowTextureReason"));
        Assert.False(string.IsNullOrWhiteSpace(result.Outputs["repeatedTextureReason"].Require<string>("repeatedTextureReason")));
        Assert.True(result.Outputs.ContainsKey("repeatedTextureWarning"));

        using var keypoints = JsonDocument.Parse(result.Outputs["keypointsJson"].Require<string>("keypointsJson"));
        Assert.Equal((int)result.Outputs["sceneKeypoints"].Require<long>("sceneKeypoints"), keypoints.RootElement.GetArrayLength());
        Assert.True(result.Outputs["image"].Require<VisionImage>("image").Mat.Width > 0);
        Assert.Contains("descriptorCheck", result.Outputs["diagnostics"].Require<string>("diagnostics"));
        var diagnostics = JsonDocument.Parse(result.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.Equal("ok", diagnostics.GetProperty("extra").GetProperty("descriptorCheck").GetString());
        Assert.Equal(1500, diagnostics.GetProperty("parameters").GetProperty("ransacMaxIterations").GetInt32());
        Assert.Equal(0.995, diagnostics.GetProperty("parameters").GetProperty("ransacConfidence").GetDouble(), 9);
    }

    [Fact]
    public async Task FeatureMatch_LoweRatioAndCrossCheckFilterCandidateMatches()
    {
        using var pattern = TexturedPattern();
        using var scene = WarpedScene(pattern, angleDeg: 20, scale: 1.2, centreX: 300, centreY: 260);

        var strict = await Run(new FeatureMatchNode(), scene, pattern,
            """{"detector":"sift","matchRatio":0.6,"minInliers":6,"minMatches":6}""");
        var loose = await Run(new FeatureMatchNode(), scene, pattern,
            """{"detector":"sift","matchRatio":0.9,"minInliers":6,"minMatches":6}""");
        var strictCandidates = strict.Outputs["candidateMatchCount"].Require<long>("candidateMatchCount");
        var looseCandidates = loose.Outputs["candidateMatchCount"].Require<long>("candidateMatchCount");
        Assert.True(looseCandidates >= strictCandidates,
            $"loose={looseCandidates}, strict={strictCandidates}");

        var crossChecked = await Run(new FeatureMatchNode(), scene, pattern,
            """{"detector":"sift","matchRatio":0.85,"crossCheck":true,"minInliers":6,"minMatches":6}""");
        var uncheckedRun = await Run(new FeatureMatchNode(), scene, pattern,
            """{"detector":"sift","matchRatio":0.85,"crossCheck":false,"minInliers":6,"minMatches":6}""");
        Assert.True(crossChecked.Outputs["found"].Require<bool>("found"), Diagnostics(crossChecked));
        Assert.True(crossChecked.Outputs["candidateMatchCount"].Require<long>("candidateMatchCount")
            <= uncheckedRun.Outputs["candidateMatchCount"].Require<long>("candidateMatchCount"));
        var diagnostics = JsonDocument.Parse(crossChecked.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.True(diagnostics.GetProperty("parameters").GetProperty("crossCheck").GetBoolean());
        Assert.Equal("ok", diagnostics.GetProperty("extra").GetProperty("descriptorCheck").GetString());
    }

    [Fact]
    public async Task FeatureMatch_MultiTargetEmitsRepeatedTextureWarningAndCandidates()
    {
        using var pattern = TexturedPattern();
        using var scene = TwoInstanceScene(pattern);
        var result = await Run(new FeatureMatchNode(), scene, pattern,
            """{"detector":"sift","maxFeatures":4000,"maxTargets":2,"minInliers":6,"minMatches":8}""");

        Assert.True(result.Outputs["found"].Require<bool>("found"), Diagnostics(result));
        Assert.True(result.Outputs["targetCount"].Require<long>("targetCount") >= 2);
        Assert.True(result.Outputs["repeatedTextureWarning"].Require<bool>("repeatedTextureWarning"));
        Assert.Equal("similar-multiple-targets", result.Outputs["repeatedTextureReason"].Require<string>("repeatedTextureReason"));
        Assert.True(result.Outputs["candidateMatchCount"].Require<long>("candidateMatchCount")
            >= result.Outputs["inlierCount"].Require<long>("inlierCount"));
        using var targets = JsonDocument.Parse(result.Outputs["targetsJson"].Require<string>("targetsJson"));
        Assert.True(targets.RootElement.GetArrayLength() >= 2);
        foreach (var target in targets.RootElement.EnumerateArray())
        {
            Assert.True(target.TryGetProperty("repeatability", out _));
            Assert.True(target.TryGetProperty("candidateMatchCount", out _));
        }
        Assert.True(result.Outputs["detections"].Require<IReadOnlyList<VisionDetection>>("detections").Count >= 2);
    }

    [Fact]
    public async Task FeatureMatch_LowTextureAndMinFeaturesProduceDiagnostics()
    {
        using var pattern = TexturedPattern();
        using var blank = new Mat(320, 320, MatType.CV_8UC1, Scalar.All(128));
        var blankResult = await Run(new FeatureMatchNode(), blank, pattern, """{"detector":"sift"}""");
        Assert.False(blankResult.Outputs["found"].Require<bool>("found"));
        Assert.Equal(0d, blankResult.Outputs["score"].Require<double>("score"));
        Assert.Contains("no-scene-keypoints", blankResult.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.True(blankResult.Outputs["lowTexture"].Require<bool>("lowTexture"));
        Assert.Equal("no-scene-keypoints", blankResult.Outputs["lowTextureReason"].Require<string>("lowTextureReason"));
        Assert.Equal("float32-l2", blankResult.Outputs["descriptorType"].Require<string>("descriptorType"));
        Assert.Equal(0L, blankResult.Outputs["candidateMatchCount"].Require<long>("candidateMatchCount"));
        Assert.Equal(0d, blankResult.Outputs["repeatability"].Require<double>("repeatability"));
        Assert.False(blankResult.Outputs["repeatedTextureWarning"].Require<bool>("repeatedTextureWarning"));
        Assert.False(blankResult.Outputs.ContainsKey("x"));

        using var scene = WarpedScene(pattern, angleDeg: 10, scale: 1.0, centreX: 300, centreY: 260);
        var gated = await Run(new FeatureMatchNode(), scene, pattern,
            """{"detector":"sift","minFeatures":5000,"maxFeatures":20000}""");
        Assert.False(gated.Outputs["found"].Require<bool>("found"));
        Assert.Equal("low-texture:too-few-keypoints", gated.Outputs["reason"].Require<string>("reason"));
        Assert.True(gated.Outputs["lowTexture"].Require<bool>("lowTexture"));
        Assert.Equal("scene-keypoints-below-min", gated.Outputs["lowTextureReason"].Require<string>("lowTextureReason"));
        Assert.True(gated.Outputs["keypointCount"].Require<long>("keypointCount") > 0);
        Assert.False(gated.Outputs.ContainsKey("x"));
    }

    [Fact]
    public async Task FeatureMatch_VisualizesKeypointsAndReportsRepeatability()
    {
        using var pattern = TexturedPattern();
        using var scene = WarpedScene(pattern, angleDeg: 15, scale: 1.1, centreX: 300, centreY: 260);
        var result = await Run(new FeatureMatchNode(), scene, pattern,
            """{"detector":"sift","transformType":"similarity","minInliers":6}""");

        Assert.True(result.Outputs["found"].Require<bool>("found"), Diagnostics(result));
        Assert.InRange(result.Outputs["repeatability"].Require<double>("repeatability"), 0.05, 1.0);
        Assert.InRange(result.Outputs["reprojectionError"].Require<double>("reprojectionError"), 0, 3.0);
        var image = result.Outputs["image"].Require<VisionImage>("image");
        using var bgr = new Mat();
        if (image.Mat.Channels() == 1) Cv2.CvtColor(image.Mat, bgr, ColorConversionCodes.GRAY2BGR);
        else image.Mat.CopyTo(bgr);
        // 可视化会绘制蓝色场景关键点 / 青色投影模板关键点 / 绿色内点，必然出现非灰度彩色像素。
        var colored = false;
        for (var y = 0; y < bgr.Rows && !colored; y += 2)
            for (var x = 0; x < bgr.Cols; x += 2)
            {
                var pixel = bgr.At<Vec3b>(y, x);
                if (pixel.Item0 != pixel.Item1 || pixel.Item1 != pixel.Item2)
                {
                    colored = true;
                    break;
                }
            }
        Assert.True(colored, "annotated image should contain colored keypoint/inlier overlays");
        using var keypoints = JsonDocument.Parse(result.Outputs["keypointsJson"].Require<string>("keypointsJson"));
        Assert.True(keypoints.RootElement.GetArrayLength() > 0);
        Assert.True(result.Overlays!.Count >= 2);
    }

    // ---------------------------------------------------------------- 辅助

    private static string Diagnostics(NodeExecutorResult result)
        => result.Outputs.TryGetValue("diagnostics", out var value) && value.Value is string text ? text : "no diagnostics";

    private static async Task<NodeExecutorResult> Run(IVisionNodeExecutor executor, Mat scene, Mat template, string json)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["image"] = Image(scene),
            ["template"] = Image(template)
        };
        try
        {
            var node = new NodeDefinition("n1", executor.Type, null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
            return await executor.ExecuteAsync(new NodeExecutionContext(inputs, workflowScope: null, runId: null, modelAssets: null),
                node, CancellationToken.None);
        }
        finally
        {
            foreach (var value in inputs.Values) (value.Value as IDisposable)?.Dispose();
        }
    }

    private static VisionValue Image(Mat mat) => VisionValue.Image(VisionImage.Own(mat.Clone()));

    private static Mat TexturedPattern(int size = 240)
    {
        var mat = new Mat(size, size, MatType.CV_8UC1, Scalar.All(30));
        var random = new Random(7);
        for (var index = 0; index < 70; index++)
        {
            var x = random.Next(0, size - 12);
            var y = random.Next(0, size - 12);
            var width = Math.Min(random.Next(6, 30), size - x);
            var height = Math.Min(random.Next(6, 30), size - y);
            Cv2.Rectangle(mat, new Rect(x, y, width, height), Scalar.All(index % 2 == 0 ? 235 : 90), -1);
        }
        for (var index = 0; index < 14; index++)
        {
            var centre = new Point(random.Next(20, size - 20), random.Next(20, size - 20));
            Cv2.Circle(mat, centre, random.Next(6, 16), Scalar.All(index % 2 == 0 ? 200 : 60), -1);
        }
        return mat;
    }

    private static Mat WarpedScene(Mat pattern, double angleDeg, double scale, double centreX, double centreY)
    {
        var scene = new Mat(520, 520, MatType.CV_8UC1, Scalar.All(45));
        using var matrix = Cv2.GetRotationMatrix2D(
            new Point2f(pattern.Width / 2f, pattern.Height / 2f), angleDeg, scale);
        var mapped = Apply(matrix, new Point2d(pattern.Width / 2.0, pattern.Height / 2.0));
        matrix.Set(0, 2, matrix.At<double>(0, 2) + (centreX - mapped.X));
        matrix.Set(1, 2, matrix.At<double>(1, 2) + (centreY - mapped.Y));
        Cv2.WarpAffine(pattern, scene, matrix, scene.Size(), InterpolationFlags.Linear,
            BorderTypes.Constant, new Scalar(45));
        return scene;
    }

    private static Point2d Apply(Mat matrix, Point2d point) => new(
        matrix.At<double>(0, 0) * point.X + matrix.At<double>(0, 1) * point.Y + matrix.At<double>(0, 2),
        matrix.At<double>(1, 0) * point.X + matrix.At<double>(1, 1) * point.Y + matrix.At<double>(1, 2));

    private static void Paste(Mat scene, Mat pattern, double angleDeg, double scale, double centreX, double centreY)
    {
        using var matrix = Cv2.GetRotationMatrix2D(
            new Point2f(pattern.Width / 2f, pattern.Height / 2f), angleDeg, scale);
        var mapped = Apply(matrix, new Point2d(pattern.Width / 2.0, pattern.Height / 2.0));
        matrix.Set(0, 2, matrix.At<double>(0, 2) + (centreX - mapped.X));
        matrix.Set(1, 2, matrix.At<double>(1, 2) + (centreY - mapped.Y));
        using var warped = new Mat();
        Cv2.WarpAffine(pattern, warped, matrix, scene.Size(), InterpolationFlags.Linear,
            BorderTypes.Constant, new Scalar(45));
        using var background = new Mat();
        Cv2.InRange(warped, Scalar.All(44.5), Scalar.All(45.5), background);
        Cv2.BitwiseNot(background, background);
        warped.CopyTo(scene, background);
    }

    private static Mat TwoInstanceScene(Mat pattern)
    {
        var scene = new Mat(640, 640, MatType.CV_8UC1, Scalar.All(45));
        Paste(scene, pattern, 15, 1.1, 170, 160);
        Paste(scene, pattern, -25, 1.25, 420, 430);
        return scene;
    }
}
