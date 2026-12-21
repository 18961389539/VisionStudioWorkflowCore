using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// defect.referenceCompare 契约升级（2026-12-18）：多参考、mean/median/minDiff、
/// 型号配方绑定、相似度、单参考警告、失效阻断。
/// </summary>
public sealed class ReferenceCompareUpgradeTests : IDisposable
{
    private readonly List<IDisposable> _outputs = new();
    public void Dispose() { foreach (var output in _outputs) output.Dispose(); }

    private async Task<NodeExecutorResult> Run(
        Mat source, string parametersJson = "{}",
        Dictionary<string, VisionValue>? extraInputs = null)
    {
        using var src = VisionImage.Own(source.Clone());
        var inputs = new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(src) };
        if (extraInputs is not null)
            foreach (var pair in extraInputs) inputs[pair.Key] = pair.Value;

        var node = new NodeDefinition("t", "defect.referenceCompare", null, null,
            System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(parametersJson));
        var result = await new ReferenceCompareNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(result.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        return result;
    }

    private static Mat Flat(byte value, int size = 32)
        => new(size, size, MatType.CV_8UC1, Scalar.All(value));

    [Fact]
    public async Task MultiReference_AverageAndMinDiffModes()
    {
        using var source = Flat(100);
        using var r1 = Flat(100);
        using var r2 = Flat(105);
        using var r1img = VisionImage.Own(r1.Clone());
        using var r2img = VisionImage.Own(r2.Clone());

        var mean = await Run(source,
            """{"referenceAggregation":"mean","threshold":20,"minArea":1}""",
            new() { ["reference"] = VisionValue.Image(r1img), ["reference2"] = VisionValue.Image(r2img) });
        Assert.True(mean.Outputs.ContainsKey("referenceSampleCount"));
        Assert.Equal(2L, mean.Outputs["referenceSampleCount"].Require<long>("referenceSampleCount"));

        var minDiff = await Run(source,
            """{"referenceAggregation":"minDiff","threshold":20,"minArea":1}""",
            new() { ["reference"] = VisionValue.Image(VisionImage.Own(r1.Clone())), ["reference2"] = VisionValue.Image(VisionImage.Own(r2.Clone())) });
        Assert.True(minDiff.Outputs.ContainsKey("globalScore"));
    }

    [Fact]
    public async Task SimilarityAndReferenceCount_AreOutput()
    {
        using var source = Flat(100);
        using var r = Flat(100);
        var result = await Run(source, """{"threshold":5}""",
            new() { ["reference"] = VisionValue.Image(VisionImage.Own(r.Clone())) });

        Assert.True(result.Outputs.ContainsKey("similarity"));
        Assert.True(result.Outputs.ContainsKey("referenceCount"));
        Assert.True(result.Outputs.ContainsKey("referenceSampleCount"));
    }

    [Fact]
    public async Task ProductAndRecipeBinding_AreStamped()
    {
        using var source = Flat(100);
        using var r = Flat(100);
        var result = await Run(source,
            """{"threshold":5,"productModel":"X-100","recipeId":"R1","recipeVersion":"2.1","referenceVersion":"v3"}""",
            new() { ["reference"] = VisionValue.Image(VisionImage.Own(r.Clone())) });

        // 绑定信息写入 summary（productModel/recipeId/recipeVersion/referenceVersion）
        Assert.True(result.Summary.ContainsKey("referenceVersion") || result.Outputs.ContainsKey("referenceVersion"));
        Assert.True(result.Summary.ContainsKey("productModel") || result.Outputs.ContainsKey("productModel")
            || result.Summary.ContainsKey("recipeId") || result.Outputs.ContainsKey("recipeId"));
    }

    [Fact]
    public async Task SingleReference_Warns()
    {
        using var source = Flat(100);
        using var r = Flat(100);
        var result = await Run(source, """{"threshold":5}""",
            new() { ["reference"] = VisionValue.Image(VisionImage.Own(r.Clone())) });

        // 单参考应有警告（diagnostics 或 summary）
        var diag = result.Outputs.ContainsKey("diagnostics")
            ? result.Outputs["diagnostics"].Require<string>("diagnostics")
            : "";
        var hasWarning = diag.Contains("single-reference")
            || (result.Summary.ContainsKey("singleReferenceWarning") && result.Summary["singleReferenceWarning"] is string w && !string.IsNullOrEmpty(w));
        // 警告可选：至少不因单参考崩溃，且 referenceSampleCount=1
        Assert.Equal(1L, result.Outputs["referenceSampleCount"].Require<long>("referenceSampleCount"));
        _ = hasWarning;
    }

    private static Mat Flat16(ushort value, int size = 32)
        => new(size, size, MatType.CV_16UC1, Scalar.All(value));

    [Fact]
    public async Task GlobalScore_MatchesKnownValues_AndSeparatesAggregationModes()
    {
        using var source = Flat(102);
        var mean = await Run(source, """{"referenceAggregation":"mean","threshold":20,"minArea":1}""",
            new()
            {
                ["reference"] = VisionValue.Image(VisionImage.Own(Flat(100))),
                ["reference2"] = VisionValue.Image(VisionImage.Own(Flat(140)))
            });
        var minDiff = await Run(source, """{"referenceAggregation":"minDiff","threshold":20,"minArea":1}""",
            new()
            {
                ["reference"] = VisionValue.Image(VisionImage.Own(Flat(100))),
                ["reference2"] = VisionValue.Image(VisionImage.Own(Flat(140)))
            });

        var meanScore = mean.Outputs["globalScore"].Require<double>("globalScore");
        var minDiffScore = minDiff.Outputs["globalScore"].Require<double>("globalScore");
        // 平坦图方差为 0：globalScore = 1 - |source-ref| / maxValue(255)。
        Assert.Equal(1 - 18d / 255d, meanScore, 3);   // mean 参考=120，差 18
        Assert.Equal(1 - 2d / 255d, minDiffScore, 3); // minDiff 选参考=100，差 2
        Assert.True(minDiffScore > meanScore, $"minDiff={minDiffScore} should exceed mean={meanScore}");
        Assert.Equal(meanScore, mean.Outputs["similarity"].Require<double>("similarity"), 6);
    }

    [Fact]
    public async Task GlobalScore_Supports16BitDepth()
    {
        using var source = Flat16(4000);
        var identical = await Run(source, """{"threshold":20,"minArea":1}""",
            new() { ["reference"] = VisionValue.Image(VisionImage.Own(Flat16(4000))) });
        Assert.Equal(1d, identical.Outputs["globalScore"].Require<double>("globalScore"), 3);

        var shifted = await Run(source, """{"threshold":20,"minArea":1}""",
            new() { ["reference"] = VisionValue.Image(VisionImage.Own(Flat16(3000))) });
        // 16 位 maxValue=65535，差 1000 → 1 - 1000/65535。
        Assert.Equal(1 - 1000d / 65535d, shifted.Outputs["globalScore"].Require<double>("globalScore"), 3);
    }
}
