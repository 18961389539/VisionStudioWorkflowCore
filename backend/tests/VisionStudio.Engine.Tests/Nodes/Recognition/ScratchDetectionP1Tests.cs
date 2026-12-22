using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// Section 11 P1 划痕检测（defect.scratch）验收测试：
/// 1. 五种检测模式：多方向线滤波(tophat)、Hessian脊线(hessian)、Gabor方向滤波(gabor)、多尺度形态学(morphological)、正常样本差异建模(referenceDiff)；
/// 2. 划痕特征：length, meanWidth, maxWidth, orientation, curvature, contrast, continuity, branchCount, depthProxy, scratchScore + centerline + widthProfile；
/// 3. 误检排除：接缝/结构线（stepEdgeRatio + referenceDiff）、指纹/字符边缘、拉丝纹、镜面反光、灰尘/污渍。
/// </summary>
public sealed class ScratchDetectionP1Tests
{
    [Fact]
    public void Catalog_ScratchDeclaresFiveModesAndAllRequestedOutputs()
    {
        var item = BuiltInNodeCatalog.Require("defect.scratch");
        Assert.Contains(item.Inputs, i => i.Name == "referenceImage");
        Assert.Contains(item.Outputs, o => o.Name == "scratchScore");
        Assert.Contains(item.Outputs, o => o.Name == "branchCount");

        var enhanceParam = Assert.Single(item.Parameters, p => p.Name == "enhanceMethod");
        var values = enhanceParam.Options!.Select(o => o.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("tophat", values);
        Assert.Contains("hessian", values);
        Assert.Contains("gabor", values);
        Assert.Contains("morphological", values);
        Assert.Contains("referenceDiff", values);
        Assert.Contains(item.Parameters, p => p.Name == "maxStepEdgeRatio");
    }

    [Theory]
    [InlineData("tophat")]
    [InlineData("hessian")]
    [InlineData("gabor")]
    [InlineData("morphological")]
    public async Task FourSingleImageModes_DetectScratchAndEmitAllTenFeatures(string mode)
    {
        using var image = new Mat(140, 140, MatType.CV_8UC1, Scalar.All(135));
        Cv2.Line(image, new Point(25, 40), new Point(115, 95), Scalar.All(70), 2);

        var result = await RunScratch(image, $$"""{"enhanceMethod":"{{mode}}","polarity":"dark","low":2,"high":5,"minLength":15}""");
        Assert.True(result.Outputs["found"].Require<bool>("found"), $"mode={mode}");
        Assert.True(result.Outputs["scratchScore"].Require<double>("scratchScore") > 0);
        Assert.True(result.Outputs["branchCount"].Require<long>("branchCount") >= 0);

        var scratches = JsonDocument.Parse(result.Outputs["scratches"].Require<string>("scratches")).RootElement;
        Assert.True(scratches.GetArrayLength() >= 1);
        var s = scratches[0];
        foreach (var prop in new[]
        {
            "length", "meanWidth", "maxWidth", "orientation", "curvature",
            "contrast", "continuity", "branchCount", "depthProxy", "scratchScore",
            "centerline", "widthProfile"
        })
        {
            Assert.True(s.TryGetProperty(prop, out _), $"Missing '{prop}' in scratch JSON for mode={mode}");
        }
        Assert.True(s.GetProperty("length").GetDouble() > 20);
        Assert.True(s.GetProperty("centerline").GetArrayLength() >= 2);
        Assert.True(s.GetProperty("widthProfile").GetArrayLength() >= 2);
    }

    [Fact]
    public async Task ReferenceDiffMode_CancelsFixedStructuralLinesAndDetectsNewScratch()
    {
        // Normal golden sample with fixed product structural line + character-like mark
        using var reference = new Mat(160, 160, MatType.CV_8UC1, Scalar.All(140));
        Cv2.Line(reference, new Point(15, 30), new Point(145, 30), Scalar.All(70), 2);
        Cv2.PutText(reference, "A1", new Point(20, 130), HersheyFonts.HersheySimplex, 0.7, Scalar.All(70), 2);

        // Test sample = normal sample + one new diagonal scratch
        using var test = reference.Clone();
        Cv2.Line(test, new Point(35, 65), new Point(125, 110), Scalar.All(75), 2);

        var result = await RunScratch(test, """{"enhanceMethod":"referenceDiff","polarity":"dark","low":3,"high":8,"minLength":15}""", reference);
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal(1L, result.Outputs["count"].Require<long>("count"));

        var scratches = JsonDocument.Parse(result.Outputs["scratches"].Require<string>("scratches")).RootElement;
        var centerY = scratches[0].GetProperty("centerPoint").GetProperty("y").GetDouble();
        Assert.InRange(centerY, 60, 115);
    }

    [Fact]
    public async Task SeamAndStructuralStepEdge_RejectedByMaxStepEdgeRatio_WhileTrueScratchSurvives()
    {
        using var image = new Mat(160, 160, MatType.CV_8UC1, Scalar.All(120));
        // Left-right step edge (seam): top half = 160, bottom half = 80
        Cv2.Rectangle(image, new Rect(0, 0, 160, 50), Scalar.All(170), -1);
        Cv2.Rectangle(image, new Rect(0, 50, 160, 40), Scalar.All(90), -1);
        // True dark scratch at y=120 on uniform 120 background
        Cv2.Line(image, new Point(25, 120), new Point(135, 120), Scalar.All(55), 2);

        var result = await RunScratch(image, """{"enhanceMethod":"hessian","polarity":"dark","low":3,"high":8,"minLength":20,"maxStepEdgeRatio":1.2,"suppressNonScratch":true}""");
        Assert.True(result.Outputs["found"].Require<bool>("found"));

        var scratches = JsonDocument.Parse(result.Outputs["scratches"].Require<string>("scratches")).RootElement;
        foreach (var item in scratches.EnumerateArray())
        {
            var cy = item.GetProperty("centerPoint").GetProperty("y").GetDouble();
            Assert.True(cy > 95, $"Step-edge seam at y=50 should be rejected, got y={cy:F1}");
        }
    }

    [Fact]
    public async Task BranchedCluster_ReportsBranchCountAndCanBeClassifiedAsNonScratch()
    {
        using var image = new Mat(140, 140, MatType.CV_8UC1, Scalar.All(150));
        // Dense crossed/branched pattern simulating fingerprint/character clutter
        Cv2.Line(image, new Point(40, 50), new Point(90, 50), Scalar.All(70), 2);
        Cv2.Line(image, new Point(65, 30), new Point(65, 90), Scalar.All(70), 2);
        Cv2.Line(image, new Point(45, 75), new Point(85, 35), Scalar.All(70), 2);

        var result = await RunScratch(image, """{"enhanceMethod":"hessian","polarity":"dark","low":2,"high":5,"minLength":10,"suppressNonScratch":false}""");
        var candidates = JsonDocument.Parse(result.Outputs["candidates"].Require<string>("candidates")).RootElement;
        Assert.True(candidates.GetArrayLength() >= 1);
        Assert.Contains(candidates.EnumerateArray(), c => c.GetProperty("branchCount").GetInt32() >= 1);
    }

    private static async Task<NodeExecutorResult> RunScratch(Mat image, string parametersJson, Mat? referenceImage = null)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(VisionImage.Own(image.Clone()))
        };
        if (referenceImage is not null)
            inputs["referenceImage"] = VisionValue.Image(VisionImage.Own(referenceImage.Clone()));
        try
        {
            var parameters = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson)!;
            var node = new NodeDefinition("s1", "defect.scratch", null, null, parameters);
            return await new ScratchInspectionNode().ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
        }
        finally
        {
            foreach (var v in inputs.Values) (v.Value as VisionImage)?.Dispose();
        }
    }
}
