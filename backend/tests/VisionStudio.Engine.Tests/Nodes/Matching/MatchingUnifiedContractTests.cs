using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 统一匹配契约（2026-12-18）：所有匹配节点统一输出 score/scoreThreshold/confidence/ambiguity/
/// candidateCount/position/angle/scale/inlierCount/overlap/occlusionRatio/algorithmBackend/
/// reason/candidatesJson/coordinateFrame/unit/diagnosticsJson，并统一支持预算、NMS 与失败原因。
/// </summary>
public sealed class MatchingUnifiedContractTests
{
    private static readonly string[] UnifiedOutputs =
    [
        "found", "score", "scoreThreshold", "confidence", "ambiguity", "candidateCount",
        "position", "angle", "scale", "inlierCount", "overlap", "occlusionRatio",
        "algorithmBackend", "reason", "candidatesJson", "coordinateFrame", "unit", "diagnosticsJson"
    ];

    [Fact]
    public void Catalog_AllPatternMatchingNodesDeclareUnifiedContract()
    {
        foreach (var type in new[] { "match.template", "match.shape", "match.feature", "contour.matchXld" })
        {
            var item = BuiltInNodeCatalog.Require(type);
            foreach (var output in UnifiedOutputs)
                Assert.Contains(item.Outputs, port => port.Name == output);
            Assert.Contains(item.Outputs, port => port.Name == "diagnostics");
        }

        foreach (var type in new[] { "match.template", "match.shape", "match.feature", "contour.matchXld" })
        {
            var item = BuiltInNodeCatalog.Require(type);
            Assert.Contains(item.Parameters, parameter => parameter.Name == "timeoutMs");
            Assert.Contains(item.Parameters, parameter => parameter.Name == "computeBudgetMs");
        }

        var feature = BuiltInNodeCatalog.Require("match.feature");
        Assert.Contains(feature.Parameters, parameter => parameter.Name == "pyramidLevels");
        Assert.Contains(feature.Parameters, parameter => parameter.Name == "minScore");
        Assert.Contains(feature.Parameters, parameter => parameter.Name == "duplicateOverlapThreshold");

        var contour = BuiltInNodeCatalog.Require("contour.matchXld");
        Assert.Contains(contour.Parameters, parameter => parameter.Name == "scaleMinPercent");
        Assert.Contains(contour.Parameters, parameter => parameter.Name == "scaleMaxPercent");
        Assert.Contains(contour.Parameters, parameter => parameter.Name == "coordinateFrame");
    }

    [Fact]
    public async Task TemplateMatch_EmitsUnifiedOutputsAndFailureReason()
    {
        using var template = Template();
        using var scene = new Mat(160, 160, MatType.CV_8UC1, Scalar.All(0));
        Paste(scene, template, 50, 55);

        var hit = await Run(new TemplateMatchNode(), scene, template,
            """{"minScore":0.8,"angleRangeDeg":0,"timeoutMs":5000,"computeBudgetMs":5000}""");
        Assert.True(hit.Outputs["found"].Require<bool>("found"));
        Assert.Equal(0.8d, hit.Outputs["scoreThreshold"].Require<double>("scoreThreshold"), 6);
        Assert.InRange(hit.Outputs["confidence"].Require<double>("confidence"), 0, 1);
        Assert.InRange(hit.Outputs["ambiguity"].Require<double>("ambiguity"), 0, 1);
        Assert.True(hit.Outputs["candidateCount"].Require<long>("candidateCount") >= 1);
        Assert.True(hit.Outputs.ContainsKey("position"));
        Assert.Equal("jlvision", hit.Outputs["algorithmBackend"].Require<string>("algorithmBackend"));
        Assert.Equal("none", hit.Outputs["reason"].Require<string>("reason"));
        Assert.Equal("px", hit.Outputs["unit"].Require<string>("unit"));
        Assert.False(string.IsNullOrWhiteSpace(hit.Outputs["coordinateFrame"].Require<string>("coordinateFrame")));
        Assert.True(hit.Outputs["inlierCount"].Require<long>("inlierCount") == 0);
        Assert.Equal(0d, hit.Outputs["occlusionRatio"].Require<double>("occlusionRatio"));
        var diagnostics = JsonDocument.Parse(hit.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.Equal("matching-contract-v1", diagnostics.GetProperty("schema").GetString());
        Assert.Equal("jlvision", diagnostics.GetProperty("algorithmBackend").GetString());
        Assert.True(diagnostics.GetProperty("scoreSemantics").GetString()!.Contains("correlation", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(5000d, diagnostics.GetProperty("budget").GetProperty("timeoutMs").GetDouble());
        Assert.True(diagnostics.GetProperty("capabilities").GetProperty("nms").GetBoolean());
        var candidates = JsonDocument.Parse(hit.Outputs["candidatesJson"].Require<string>("candidatesJson")).RootElement;
        Assert.True(candidates.GetArrayLength() >= 1);
        Assert.True(candidates[0].GetProperty("accepted").GetBoolean());
        var detections = hit.Outputs["detections"].Require<IReadOnlyList<VisionDetection>>("detections");
        Assert.Equal(hit.Outputs["coordinateFrame"].Require<string>("coordinateFrame"), detections[0].CoordinateFrame);

        var miss = await Run(new TemplateMatchNode(), scene, template,
            """{"minScore":0.5,"searchAngleStartDeg":-30,"searchAngleEndDeg":-5,"angleRangeDeg":0,"angleStepDeg":5}""");
        Assert.False(miss.Outputs["found"].Require<bool>("found"));
        var reason = miss.Outputs["reason"].Require<string>("reason");
        Assert.NotEqual("none", reason);
        Assert.Equal(0d, miss.Outputs["confidence"].Require<double>("confidence"));
        var missDiagnostics = JsonDocument.Parse(miss.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.Equal(reason, missDiagnostics.GetProperty("failureReason").GetString());
    }

    [Fact]
    public async Task FeatureMatch_EmitsUnifiedOutputsAndHonoursMinScore()
    {
        using var pattern = TexturedPattern();
        using var scene = WarpedScene(pattern, angleDeg: 18, scale: 1.2, centreX: 300, centreY: 260);

        var hit = await Run(new FeatureMatchNode(), scene, pattern,
            """{"detector":"sift","transformType":"similarity","minMatches":8,"minInliers":6,"minInlierRatio":0.2,"minScore":0.1,"pyramidLevels":4}""");
        Assert.True(hit.Outputs["found"].Require<bool>("found"), Diagnostics(hit));
        Assert.Equal(0.2d, hit.Outputs["scoreThreshold"].Require<double>("scoreThreshold"), 6);
        Assert.InRange(hit.Outputs["confidence"].Require<double>("confidence"), 0, 1);
        Assert.InRange(hit.Outputs["ambiguity"].Require<double>("ambiguity"), 0, 1);
        Assert.True(hit.Outputs["candidateCount"].Require<long>("candidateCount") >= hit.Outputs["inlierCount"].Require<long>("inlierCount"));
        Assert.True(hit.Outputs["inlierCount"].Require<long>("inlierCount") > 0);
        Assert.InRange(hit.Outputs["occlusionRatio"].Require<double>("occlusionRatio"), 0, 1);
        Assert.InRange(hit.Outputs["overlap"].Require<double>("overlap"), 0, 1);
        var position = hit.Outputs["position"].Require<VisionPoint2D>("position");
        Assert.Equal(hit.Outputs["x"].Require<double>("x"), position.X, 6);
        Assert.Equal(hit.Outputs["y"].Require<double>("y"), position.Y, 6);
        Assert.Equal("opencv", hit.Outputs["algorithmBackend"].Require<string>("algorithmBackend"));
        Assert.Equal("none", hit.Outputs["reason"].Require<string>("reason"));
        Assert.Equal("px", hit.Outputs["unit"].Require<string>("unit"));
        Assert.True(hit.Overlays is { Count: >= 1 });
        var diagnostics = JsonDocument.Parse(hit.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.Equal("matching-contract-v1", diagnostics.GetProperty("schema").GetString());
        Assert.Equal(4, diagnostics.GetProperty("parameters").GetProperty("pyramidLevels").GetInt32());
        Assert.Equal("image", diagnostics.GetProperty("visualization").GetProperty("annotatedImagePort").GetString());
        var candidates = JsonDocument.Parse(hit.Outputs["candidatesJson"].Require<string>("candidatesJson")).RootElement;
        Assert.True(candidates.GetArrayLength() >= 1);
        Assert.True(candidates[0].GetProperty("accepted").GetBoolean());
        var detections = hit.Outputs["detections"].Require<IReadOnlyList<VisionDetection>>("detections");
        Assert.Equal(hit.Outputs["coordinateFrame"].Require<string>("coordinateFrame"), detections[0].CoordinateFrame);

        var gated = await Run(new FeatureMatchNode(), scene, pattern,
            """{"detector":"sift","transformType":"similarity","minMatches":8,"minInliers":6,"minInlierRatio":0.2,"minScore":0.999}""");
        Assert.False(gated.Outputs["found"].Require<bool>("found"));
        Assert.Equal("score-below-threshold", gated.Outputs["reason"].Require<string>("reason"));
        Assert.Equal(0d, gated.Outputs["confidence"].Require<double>("confidence"));
        var gatedDiagnostics = JsonDocument.Parse(gated.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.Equal("score-below-threshold", gatedDiagnostics.GetProperty("failureReason").GetString());
        var gatedCandidates = JsonDocument.Parse(gated.Outputs["candidatesJson"].Require<string>("candidatesJson")).RootElement;
        Assert.True(gatedCandidates.GetArrayLength() >= 1);
        Assert.False(gatedCandidates[0].GetProperty("accepted").GetBoolean());
    }

    [Fact]
    public async Task FeatureMatch_RejectsInvalidBudgetAndUnifiedParameters()
    {
        using var pattern = TexturedPattern();
        using var scene = WarpedScene(pattern, angleDeg: 0, scale: 1.0, centreX: 300, centreY: 260);

        var pyramid = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new FeatureMatchNode(), scene, pattern, """{"pyramidLevels":9}"""));
        Assert.Contains("pyramidLevels", pyramid.Message);

        var minScore = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new FeatureMatchNode(), scene, pattern, """{"minScore":1.5}"""));
        Assert.Contains("minScore", minScore.Message);

        var nms = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new FeatureMatchNode(), scene, pattern, """{"duplicateOverlapThreshold":1.2}"""));
        Assert.Contains("duplicateOverlapThreshold", nms.Message);

        var timeout = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new FeatureMatchNode(), scene, pattern, """{"timeoutMs":-1}"""));
        Assert.Contains("timeoutMs", timeout.Message);
    }

    [Fact]
    public async Task ShapeMatch_ManagedEmitsUnifiedOutputsAndFailureReason()
    {
        using var template = MakeBrightRectOnDark(96, 96, 28, 28, 40, 28);
        using var scene = MakeBrightRectOnDark(160, 160, 60, 60, 40, 28);

        var hit = await RunShape(scene, template, new Dictionary<string, object?>
        {
            ["engine"] = "managedChamfer",
            ["minScore"] = 0.45,
            ["minContrast"] = 5,
            ["searchAngleStartDeg"] = -15,
            ["searchAngleEndDeg"] = 15,
            ["chamferAngleStepDeg"] = 5,
            ["searchScaleMinPercent"] = 100,
            ["searchScaleMaxPercent"] = 100,
            ["chamferTolerancePx"] = 3,
            ["timeoutMs"] = 60000
        });
        try
        {
            Assert.True(hit.Outputs["found"].Require<bool>("found"), Diagnostics(hit));
            Assert.Equal(0.45d, hit.Outputs["scoreThreshold"].Require<double>("scoreThreshold"), 6);
            Assert.InRange(hit.Outputs["confidence"].Require<double>("confidence"), 0, 1);
            Assert.InRange(hit.Outputs["ambiguity"].Require<double>("ambiguity"), 0, 1);
            Assert.True(hit.Outputs["candidateCount"].Require<long>("candidateCount") >= 1);
            Assert.True(hit.Outputs["inlierCount"].Require<long>("inlierCount") > 0);
            Assert.InRange(hit.Outputs["occlusionRatio"].Require<double>("occlusionRatio"), 0, 1);
            Assert.True(hit.Outputs.ContainsKey("position"));
            Assert.Equal("managed", hit.Outputs["algorithmBackend"].Require<string>("algorithmBackend"));
            Assert.Equal("none", hit.Outputs["reason"].Require<string>("reason"));
            Assert.Equal("px", hit.Outputs["unit"].Require<string>("unit"));
            var diagnostics = JsonDocument.Parse(hit.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
            Assert.Equal("matching-contract-v1", diagnostics.GetProperty("schema").GetString());
            Assert.Equal("managed", diagnostics.GetProperty("algorithmBackend").GetString());
            Assert.True(diagnostics.GetProperty("capabilities").GetProperty("occlusionRatio").GetBoolean());
            var candidates = JsonDocument.Parse(hit.Outputs["candidatesJson"].Require<string>("candidatesJson")).RootElement;
            Assert.True(candidates.GetArrayLength() >= 1);
            Assert.True(candidates[0].GetProperty("accepted").GetBoolean());
            var detections = hit.Outputs["detections"].Require<IReadOnlyList<VisionDetection>>("detections");
            Assert.Equal(hit.Outputs["coordinateFrame"].Require<string>("coordinateFrame"), detections[0].CoordinateFrame);
        }
        finally
        {
            hit.Outputs["image"].Require<VisionImage>("image").Dispose();
        }

        var miss = await RunShape(scene, template, new Dictionary<string, object?>
        {
            ["engine"] = "managedChamfer",
            ["minScore"] = 0.999,
            ["minContrast"] = 5,
            ["searchAngleStartDeg"] = -15,
            ["searchAngleEndDeg"] = 15,
            ["chamferAngleStepDeg"] = 5,
            ["searchScaleMinPercent"] = 100,
            ["searchScaleMaxPercent"] = 100,
            ["chamferTolerancePx"] = 3
        });
        try
        {
            Assert.False(miss.Outputs["found"].Require<bool>("found"));
            Assert.Equal("score-below-threshold", miss.Outputs["reason"].Require<string>("reason"));
            Assert.Equal(0d, miss.Outputs["confidence"].Require<double>("confidence"));
            var diagnostics = JsonDocument.Parse(miss.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
            Assert.Equal("score-below-threshold", diagnostics.GetProperty("failureReason").GetString());
        }
        finally
        {
            miss.Outputs["image"].Require<VisionImage>("image").Dispose();
        }
    }

    [Fact]
    public async Task ContourMatch_EmitsUnifiedOutputsAndHonoursScaleRange()
    {
        var template = Contour(House());
        var scene = Contour(Transform(House(), 30, 1.5, 300, 200));

        var hit = await new ContourMatchXldNode().ExecuteAsync(
            Ctx(new() { ["contours"] = VisionValue.Contours([scene]), ["templateContours"] = VisionValue.Contours([template]) }),
            Def("contour.matchXld", """{"samples":360,"minScore":0.8,"allowRotation":true,"scaleMinPercent":100,"scaleMaxPercent":200,"coordinateFrame":"FixtureA"}"""),
            CancellationToken.None);
        Assert.True(hit.Outputs["found"].Require<bool>("found"));
        Assert.Equal(0.8d, hit.Outputs["scoreThreshold"].Require<double>("scoreThreshold"), 6);
        Assert.InRange(hit.Outputs["confidence"].Require<double>("confidence"), 0, 1);
        Assert.Equal(0d, hit.Outputs["ambiguity"].Require<double>("ambiguity"), 6);
        Assert.Equal(1L, hit.Outputs["candidateCount"].Require<long>("candidateCount"));
        Assert.Equal(360L, hit.Outputs["inlierCount"].Require<long>("inlierCount"));
        Assert.InRange(hit.Outputs["overlap"].Require<double>("overlap"), 0, 1);
        Assert.InRange(hit.Outputs["occlusionRatio"].Require<double>("occlusionRatio"), 0, 1);
        Assert.Equal(hit.Outputs["rotationDeg"].Require<double>("rotationDeg"), hit.Outputs["angle"].Require<double>("angle"), 6);
        Assert.True(hit.Outputs.ContainsKey("position"));
        Assert.Equal("managed", hit.Outputs["algorithmBackend"].Require<string>("algorithmBackend"));
        Assert.Equal("none", hit.Outputs["reason"].Require<string>("reason"));
        Assert.Equal("FixtureA", hit.Outputs["coordinateFrame"].Require<string>("coordinateFrame"));
        Assert.Equal("px", hit.Outputs["unit"].Require<string>("unit"));
        var diagnostics = JsonDocument.Parse(hit.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.Equal("matching-contract-v1", diagnostics.GetProperty("schema").GetString());
        Assert.Equal("FixtureA", diagnostics.GetProperty("coordinateFrame").GetString());
        var candidates = JsonDocument.Parse(hit.Outputs["candidatesJson"].Require<string>("candidatesJson")).RootElement;
        Assert.Equal(1, candidates.GetArrayLength());
        Assert.True(candidates[0].GetProperty("accepted").GetBoolean());

        var gated = await new ContourMatchXldNode().ExecuteAsync(
            Ctx(new() { ["contours"] = VisionValue.Contours([scene]), ["templateContours"] = VisionValue.Contours([template]) }),
            Def("contour.matchXld", """{"samples":360,"minScore":0.8,"allowRotation":true,"scaleMaxPercent":120}"""),
            CancellationToken.None);
        Assert.False(gated.Outputs["found"].Require<bool>("found"));
        Assert.Equal("scale-out-of-range", gated.Outputs["reason"].Require<string>("reason"));
        Assert.Equal(0d, gated.Outputs["confidence"].Require<double>("confidence"));
        var gatedDiagnostics = JsonDocument.Parse(gated.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.Equal("scale-out-of-range", gatedDiagnostics.GetProperty("failureReason").GetString());
    }

    [Fact]
    public async Task MatchingBudget_DistinguishesTimeoutComputeBudgetAndCallerCancellation()
    {
        var timeoutNode = Def("match.template", """{"timeoutMs":10}""");
        using (var budget = MatchingBudget.Start(timeoutNode, CancellationToken.None))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Delay(80, budget.Token));
            Assert.Equal("timeout", budget.ResolveExceededReason());
        }

        var computeNode = Def("match.template", """{"computeBudgetMs":10}""");
        using (var budget = MatchingBudget.Start(computeNode, CancellationToken.None))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Delay(80, budget.Token));
            Assert.Equal("compute-budget-exceeded", budget.ResolveExceededReason());
        }

        using var caller = new CancellationTokenSource();
        using (var budget = MatchingBudget.Start(timeoutNode, caller.Token))
        {
            caller.Cancel();
            Assert.Null(budget.ResolveExceededReason());
        }

        var invalid = Def("match.template", """{"timeoutMs":-5}""");
        Assert.Throws<InvalidOperationException>(() => MatchingBudget.Start(invalid, CancellationToken.None));
    }

    // ---------------------------------------------------------------- 辅助

    private static string Diagnostics(NodeExecutorResult result)
        => result.Outputs["diagnostics"].Require<string>("diagnostics");

    private static NodeDefinition Def(string type, string json)
        => new("n1", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));

    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);

    private static async Task<NodeExecutorResult> Run(IVisionNodeExecutor executor, Mat scene, Mat template, string json)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(VisionImage.Own(scene.Clone())),
            ["template"] = VisionValue.Image(VisionImage.Own(template.Clone()))
        };
        try
        {
            return await executor.ExecuteAsync(Ctx(inputs), Def(executor.Type, json), CancellationToken.None);
        }
        finally
        {
            foreach (var value in inputs.Values) (value.Value as VisionImage)?.Dispose();
        }
    }

    private static async Task<NodeExecutorResult> RunShape(VisionImage scene, VisionImage template, Dictionary<string, object?> parameters)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(VisionImage.Own(scene.Mat.Clone())),
            ["template"] = VisionValue.Image(VisionImage.Own(template.Mat.Clone()))
        };
        var json = JsonSerializer.Serialize(parameters);
        try
        {
            return await new ShapeMatchNode().ExecuteAsync(Ctx(inputs), Def("match.shape", json), CancellationToken.None);
        }
        finally
        {
            foreach (var value in inputs.Values) (value.Value as VisionImage)?.Dispose();
        }
    }

    private static VisionImage MakeBrightRectOnDark(int width, int height, int x, int y, int rectWidth, int rectHeight)
    {
        var mat = new Mat(height, width, MatType.CV_8UC1, Scalar.All(30));
        using (var region = new Mat(mat, new Rect(x, y, rectWidth, rectHeight))) region.SetTo(Scalar.All(220));
        return VisionImage.Own(mat);
    }

    private static Mat Template()
    {
        var template = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(20));
        Cv2.Rectangle(template, new Rect(6, 8, 20, 8), Scalar.All(230), -1);
        Cv2.Circle(template, new Point(11, 24), 3, Scalar.All(200), -1);
        return template;
    }

    private static void Paste(Mat scene, Mat patch, int x, int y)
    {
        using var area = new Mat(scene, new Rect(x, y, patch.Width, patch.Height));
        patch.CopyTo(area);
    }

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
        var mappedX = matrix.At<double>(0, 0) * pattern.Width / 2.0 + matrix.At<double>(0, 1) * pattern.Height / 2.0 + matrix.At<double>(0, 2);
        var mappedY = matrix.At<double>(1, 0) * pattern.Width / 2.0 + matrix.At<double>(1, 1) * pattern.Height / 2.0 + matrix.At<double>(1, 2);
        matrix.Set(0, 2, matrix.At<double>(0, 2) + (centreX - mappedX));
        matrix.Set(1, 2, matrix.At<double>(1, 2) + (centreY - mappedY));
        Cv2.WarpAffine(pattern, scene, matrix, scene.Size(), InterpolationFlags.Linear,
            BorderTypes.Constant, new Scalar(45));
        return scene;
    }

    private static VisionContour Contour(params VisionPoint2D[] points)
        => new(0, points, -1, false, 0, 0, 0, new(0, 0, 1, 1), new(0, 0, 1));

    private static VisionPoint2D[] House() =>
        [new(0, 0), new(40, 0), new(40, 30), new(20, 50), new(0, 30)];

    private static VisionPoint2D[] Transform(VisionPoint2D[] points, double degrees, double scale, double cx, double cy)
    {
        var radians = degrees * Math.PI / 180;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        var centerX = points.Average(p => p.X);
        var centerY = points.Average(p => p.Y);
        return points.Select(p =>
        {
            var dx = (p.X - centerX) * scale;
            var dy = (p.Y - centerY) * scale;
            return new VisionPoint2D(cx + dx * cos - dy * sin, cy + dx * sin + dy * cos);
        }).ToArray();
    }
}
