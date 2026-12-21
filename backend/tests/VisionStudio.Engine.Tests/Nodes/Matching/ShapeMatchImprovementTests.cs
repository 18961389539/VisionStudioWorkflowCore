using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// match.shape 改进（2026-12-18）：正/负/双极性、边缘与梯度方向质量指标、遮挡与缺口、
/// 背景竞争、亚像素开关、候选排序与硬/软 NMS、参数校验。原生 JLVision 与托管 chamfer 双引擎覆盖。
/// </summary>
public sealed class ShapeMatchImprovementTests
{
    [Theory]
    [InlineData("native")]
    [InlineData("managedChamfer")]
    public async Task ShapeQualityMetrics_AreReportedAndConsistent(string engine)
    {
        using var template = BrightRectOnDark(80, 80, 20, 20, 40, 28);
        using var scene = BrightRectOnDark(180, 180, 70, 70, 40, 28);

        var result = await Run(scene, template, engine, new Dictionary<string, object?> { ["minScore"] = 0.4 });
        Assert.True(Found(result), Diagnostics(result));

        var edgeCoverage = result.Outputs["edgeCoverage"].Require<double>("edgeCoverage");
        var validEdgePointRatio = result.Outputs["validEdgePointRatio"].Require<double>("validEdgePointRatio");
        var gradientConsistency = result.Outputs["gradientConsistency"].Require<double>("gradientConsistency");
        var shapeOverlap = result.Outputs["shapeOverlap"].Require<double>("shapeOverlap");
        var occludedPointRatio = result.Outputs["occludedPointRatio"].Require<double>("occludedPointRatio");
        var backgroundCompetition = result.Outputs["backgroundCompetition"].Require<double>("backgroundCompetition");
        var localScore = result.Outputs["localScore"].Require<double>("localScore");
        var globalScore = result.Outputs["globalScore"].Require<double>("globalScore");
        var score = result.Outputs["score"].Require<double>("score");

        Assert.InRange(edgeCoverage, 0.5, 1.0);
        Assert.InRange(validEdgePointRatio, 0.4, 1.0);
        Assert.True(validEdgePointRatio <= edgeCoverage + 1e-6);
        Assert.InRange(gradientConsistency, 0.5, 1.0);
        Assert.InRange(shapeOverlap, 0.3, 1.0);
        Assert.InRange(occludedPointRatio, 0.0, 0.5);
        Assert.InRange(backgroundCompetition, 0.0, 0.5);
        Assert.InRange(localScore, 0.3, 1.0);
        Assert.Equal(score, globalScore, 6);
        Assert.Equal(occludedPointRatio, result.Outputs["occlusionRatio"].Require<double>("occlusionRatio"), 6);
        Assert.True(result.Outputs["inlierCount"].Require<long>("inlierCount") > 0);

        var diagnostics = JsonDocument.Parse(result.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.Equal("matching-contract-v1", diagnostics.GetProperty("schema").GetString());
        var extra = diagnostics.GetProperty("extra");
        Assert.True(extra.GetProperty("edgeCoverage").GetDouble() > 0.4);
        Assert.True(extra.GetProperty("gradientConsistency").GetDouble() > 0.4);
        Assert.True(extra.GetProperty("localScore").GetDouble() > 0.2);
        Assert.Contains("edgeCoverage", diagnostics.GetProperty("occlusionRatioSemantics").GetString()!);
        var capabilities = diagnostics.GetProperty("capabilities");
        Assert.True(capabilities.GetProperty("occlusionRatio").GetBoolean());
        Assert.True(capabilities.GetProperty("polarityModes").GetBoolean());
        Assert.True(capabilities.GetProperty("gradientDirection").GetBoolean());
        Assert.True(capabilities.GetProperty("subpixel").GetBoolean());
        Assert.True(capabilities.GetProperty("qualityMetrics").GetBoolean());
        Assert.True(capabilities.GetProperty("localAndGlobalScore").GetBoolean());
    }

    [Theory]
    [InlineData("native")]
    [InlineData("managedChamfer")]
    public async Task ShapePolarityModes_SupportPositiveNegativeAndBidirectional(string engine)
    {
        using var template = BrightRectOnDark(80, 80, 20, 20, 40, 28);
        using var normal = BrightRectOnDark(180, 180, 70, 70, 40, 28);
        using var inverted = Invert(normal);

        var positiveNormal = await Run(normal, template, engine, new Dictionary<string, object?>
        {
            ["minScore"] = 0.4, ["polarityMode"] = "positive"
        });
        Assert.True(Found(positiveNormal), Diagnostics(positiveNormal));
        Assert.Equal("use_polarity", positiveNormal.Outputs["polarityMode"].Require<string>("polarityMode"));

        var positiveInverted = await Run(inverted, template, engine, new Dictionary<string, object?>
        {
            ["minScore"] = 0.4, ["polarityMode"] = "positive"
        });
        Assert.False(Found(positiveInverted), $"positive polarity must reject inverted scene: {Diagnostics(positiveInverted)}");

        var negativeInverted = await Run(inverted, template, engine, new Dictionary<string, object?>
        {
            ["minScore"] = 0.4, ["polarityMode"] = "negative"
        });
        Assert.True(Found(negativeInverted), Diagnostics(negativeInverted));
        Assert.Equal("negative_polarity", negativeInverted.Outputs["polarityMode"].Require<string>("polarityMode"));
        Assert.True(negativeInverted.Outputs["edgeCoverage"].Require<double>("edgeCoverage") > 0.4);

        var negativeNormal = await Run(normal, template, engine, new Dictionary<string, object?>
        {
            ["minScore"] = 0.4, ["polarityMode"] = "negative"
        });
        Assert.False(Found(negativeNormal), $"negative polarity must reject normal scene: {Diagnostics(negativeNormal)}");

        var bidirectionalNormal = await Run(normal, template, engine, new Dictionary<string, object?>
        {
            ["minScore"] = 0.4, ["polarityMode"] = "bidirectional"
        });
        Assert.True(Found(bidirectionalNormal), Diagnostics(bidirectionalNormal));

        var bidirectionalInverted = await Run(inverted, template, engine, new Dictionary<string, object?>
        {
            ["minScore"] = 0.4, ["polarityMode"] = "bidirectional"
        });
        Assert.True(Found(bidirectionalInverted), Diagnostics(bidirectionalInverted));
        Assert.True(bidirectionalInverted.Outputs["edgeCoverage"].Require<double>("edgeCoverage") > 0.4);
    }

    [Theory]
    [InlineData("native")]
    [InlineData("managedChamfer")]
    public async Task ShapeOcclusionAndGap_AreMeasuredAndCanBeRejected(string engine)
    {
        using var template = BrightRectOnDark(80, 80, 20, 20, 40, 28);
        using var scene = BrightRectOnDark(180, 180, 70, 70, 40, 28);
        // 右侧 12 列被背景色遮挡（缺口/遮挡），模型轮廓约 30% 缺失。
        Cv2.Rectangle(scene, new Rect(70 + 40 - 12, 70, 12, 28), Scalar.All(30), -1);

        var measured = await Run(scene, template, engine, new Dictionary<string, object?> { ["minScore"] = 0.25 });
        Assert.True(Found(measured), Diagnostics(measured));
        var occluded = measured.Outputs["occludedPointRatio"].Require<double>("occludedPointRatio");
        var coverage = measured.Outputs["edgeCoverage"].Require<double>("edgeCoverage");
        Assert.InRange(occluded, 0.15, 0.5);
        Assert.InRange(coverage, 0.5, 0.85);
        Assert.Equal(occluded, measured.Outputs["occlusionRatio"].Require<double>("occlusionRatio"), 6);

        var threshold = Math.Max(0.02, occluded * 0.5);
        var rejected = await Run(scene, template, engine, new Dictionary<string, object?>
        {
            ["minScore"] = 0.25, ["maxOcclusionRatio"] = threshold
        });
        Assert.False(Found(rejected), $"maxOcclusionRatio={threshold} should reject occluded={occluded}");
        Assert.Contains("max-occlusion-ratio", rejected.Outputs["suppressionReasonsJson"].Require<string>("suppressionReasonsJson"));
    }

    [Theory]
    [InlineData("native")]
    [InlineData("managedChamfer")]
    public async Task ShapeBackgroundCompetition_IncreasesWithUnexplainedEdgesInMatchRegion(string engine)
    {
        using var template = BrightRectOnDark(80, 80, 20, 20, 40, 28);
        using var clean = BrightRectOnDark(180, 180, 70, 70, 40, 28);
        using var cluttered = BrightRectOnDark(180, 180, 70, 70, 40, 28);
        // 在匹配框内部增加与模型轮廓无关的暗色方块边缘，制造背景竞争。
        Cv2.Rectangle(cluttered, new Rect(82, 78, 10, 10), Scalar.All(30), -1);

        var cleanResult = await Run(clean, template, engine, new Dictionary<string, object?> { ["minScore"] = 0.25 });
        var clutterResult = await Run(cluttered, template, engine, new Dictionary<string, object?> { ["minScore"] = 0.25 });
        Assert.True(Found(cleanResult), Diagnostics(cleanResult));
        Assert.True(Found(clutterResult), Diagnostics(clutterResult));
        var cleanCompetition = cleanResult.Outputs["backgroundCompetition"].Require<double>("backgroundCompetition");
        var clutterCompetition = clutterResult.Outputs["backgroundCompetition"].Require<double>("backgroundCompetition");
        Assert.InRange(cleanCompetition, 0.0, 0.4);
        Assert.InRange(clutterCompetition, 0.02, 1.0);
        Assert.True(clutterCompetition > cleanCompetition + 0.02,
            $"expected background competition to rise: clean={cleanCompetition}, cluttered={clutterCompetition}");
    }

    [Theory]
    [InlineData("native")]
    [InlineData("managedChamfer")]
    public async Task ShapeSubpixelToggle_AndSoftNms_RunSuccessfully(string engine)
    {
        using var template = BrightRectOnDark(80, 80, 20, 20, 40, 28);
        using var scene = BrightRectOnDark(180, 180, 70, 70, 40, 28);

        var subpixelOn = await Run(scene, template, engine, new Dictionary<string, object?> { ["minScore"] = 0.4 });
        var subpixelOff = await Run(scene, template, engine, new Dictionary<string, object?> { ["minScore"] = 0.4, ["subpixel"] = false });
        Assert.True(Found(subpixelOn), Diagnostics(subpixelOn));
        Assert.True(Found(subpixelOff), Diagnostics(subpixelOff));
        var onMethod = subpixelOn.Outputs["subpixelMethod"].Require<string>("subpixelMethod");
        var offMethod = subpixelOff.Outputs["subpixelMethod"].Require<string>("subpixelMethod");
        Assert.NotEqual("none", onMethod);
        Assert.Equal("none", offMethod);

        var soft = await Run(scene, template, engine, new Dictionary<string, object?>
        {
            ["minScore"] = 0.4, ["nmsMode"] = "soft", ["maxTargets"] = 3
        });
        Assert.True(Found(soft), Diagnostics(soft));
        var softDiagnostics = JsonDocument.Parse(soft.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.Equal("soft", softDiagnostics.GetProperty("extra").GetProperty("nmsMode").GetString());
        var hard = await Run(scene, template, engine, new Dictionary<string, object?> { ["minScore"] = 0.4, ["nmsMode"] = "hard" });
        Assert.True(Found(hard), Diagnostics(hard));
    }

    [Fact]
    public async Task ShapeInvalidParameters_Throw()
    {
        using var template = BrightRectOnDark(80, 80, 20, 20, 40, 28);
        using var scene = BrightRectOnDark(180, 180, 70, 70, 40, 28);

        var polarity = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(scene, template, "native", new Dictionary<string, object?> { ["polarityMode"] = "both" }));
        Assert.Contains("polarityMode", polarity.Message);

        var nms = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(scene, template, "native", new Dictionary<string, object?> { ["nmsMode"] = "auto" }));
        Assert.Contains("nmsMode", nms.Message);

        var occlusion = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(scene, template, "native", new Dictionary<string, object?> { ["maxOcclusionRatio"] = 1.5 }));
        Assert.Contains("maxOcclusionRatio", occlusion.Message);

        var tolerance = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(scene, template, "managedChamfer", new Dictionary<string, object?> { ["qualityTolerancePx"] = 0.1 }));
        Assert.Contains("qualityTolerancePx", tolerance.Message);
    }

    // ---------------------------------------------------------------- 辅助

    private static bool Found(NodeExecutorResult result) => result.Outputs["found"].Require<bool>("found");

    private static string Diagnostics(NodeExecutorResult result) =>
        result.Outputs.TryGetValue("diagnostics", out var diagnostics) ? diagnostics.Require<string>("diagnostics") : "no diagnostics";

    private static Mat BrightRectOnDark(int width, int height, int x, int y, int rectWidth, int rectHeight)
    {
        var mat = new Mat(height, width, MatType.CV_8UC1, Scalar.All(30));
        using var region = new Mat(mat, new Rect(x, y, rectWidth, rectHeight));
        region.SetTo(Scalar.All(220));
        return mat;
    }

    private static Mat Invert(Mat source)
    {
        var inverted = new Mat();
        Cv2.BitwiseNot(source, inverted);
        return inverted;
    }

    private static async Task<NodeExecutorResult> Run(Mat scene, Mat template, string engine, Dictionary<string, object?> parameters)
    {
        var settings = new Dictionary<string, object?>
        {
            ["engine"] = engine,
            ["minScore"] = 0.4,
            ["maxTargets"] = 1,
            ["minArea"] = 100,
            ["qualityTolerancePx"] = 2.5
        };
        if (engine == "native")
        {
            settings["angleRangeDeg"] = 10;
            settings["angleStepDeg"] = 2;
            settings["minContrast"] = 5;
        }
        else
        {
            settings["searchAngleStartDeg"] = -10;
            settings["searchAngleEndDeg"] = 10;
            settings["chamferAngleStepDeg"] = 5;
            settings["searchScaleMinPercent"] = 100;
            settings["searchScaleMaxPercent"] = 100;
            settings["chamferTolerancePx"] = 3;
            settings["chamferCannyLow"] = 40;
            settings["chamferCannyHigh"] = 120;
            settings["minContrast"] = 5;
        }
        foreach (var pair in parameters) settings[pair.Key] = pair.Value;

        var inputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(VisionImage.Own(scene.Clone())),
            ["template"] = VisionValue.Image(VisionImage.Own(template.Clone()))
        };
        NodeExecutorResult result;
        try
        {
            var node = new NodeDefinition("s", "match.shape", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(settings)));
            result = await new ShapeMatchNode().ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
        }
        finally
        {
            foreach (var value in inputs.Values) (value.Value as VisionImage)?.Dispose();
        }
        if (result.Outputs.TryGetValue("image", out var outputImage) && outputImage.Value is VisionImage image)
            image.Dispose();
        return result;
    }
}
