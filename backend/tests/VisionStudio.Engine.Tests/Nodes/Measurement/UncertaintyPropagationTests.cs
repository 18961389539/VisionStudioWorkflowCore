using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class UncertaintyPropagationTests
{
    private static NodeDefinition BuildNode(Dictionary<string, object?> parameters) =>
        new("unc1", "measure.uncertaintyPropagation", null, null,
            parameters.ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value)));

    [Fact]
    public async Task D01_IndependentSubtract_003And004_YieldsU005AndExpanded010()
    {
        var node = BuildNode(new()
        {
            ["model"] = "subtract",
            ["independent"] = true,
            ["coverageFactor"] = 2.0,
            ["unit"] = "mm",
            ["sourceIdsJson"] = """["cal_x","cal_y"]"""
        });
        var ctx = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["values"] = VisionValue.NumberList([10.0, 4.0]),
            ["standardUncertainties"] = VisionValue.NumberList([0.03, 0.04])
        });

        var res = await new UncertaintyPropagationNode().ExecuteAsync(ctx, node, CancellationToken.None);
        Assert.Equal(6.0, res.Outputs["value"].Require<double>("value"), 9);
        Assert.Equal(0.05, res.Outputs["combinedStandardUncertainty"].Require<double>("combinedStandardUncertainty"), 9);
        Assert.Equal(0.10, res.Outputs["expandedUncertainty"].Require<double>("expandedUncertainty"), 9);
    }

    [Fact]
    public async Task D02_Correlated05Subtract_MatchesAnalyticSqrt00013Within1e9()
    {
        var node = BuildNode(new()
        {
            ["model"] = "subtract",
            ["correlationJson"] = "[[1.0, 0.5], [0.5, 1.0]]",
            ["coverageFactor"] = 2.0,
            ["unit"] = "mm",
            ["sourceIdsJson"] = """["cal_x","cal_y"]"""
        });
        var ctx = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["values"] = VisionValue.NumberList([10.0, 4.0]),
            ["standardUncertainties"] = VisionValue.NumberList([0.03, 0.04])
        });

        var res = await new UncertaintyPropagationNode().ExecuteAsync(ctx, node, CancellationToken.None);
        var expected = Math.Sqrt(0.0013);
        var actual = res.Outputs["combinedStandardUncertainty"].Require<double>("combinedStandardUncertainty");
        Assert.True(Math.Abs(actual - expected) <= 1e-9, $"actual={actual}, expected={expected}");
    }

    [Fact]
    public async Task D03_FullyCorrelatedEqualSubtract_GivesZeroUncertainty()
    {
        var node = BuildNode(new()
        {
            ["model"] = "subtract",
            ["correlationJson"] = "[[1.0, 1.0], [1.0, 1.0]]",
            ["unit"] = "mm",
            ["sourceIdsJson"] = """["cal_shared","cal_shared"]"""
        });
        var ctx = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["values"] = VisionValue.NumberList([12.0, 5.0]),
            ["standardUncertainties"] = VisionValue.NumberList([0.03, 0.03])
        });

        var res = await new UncertaintyPropagationNode().ExecuteAsync(ctx, node, CancellationToken.None);
        Assert.Equal(0.0, res.Outputs["combinedStandardUncertainty"].Require<double>("combinedStandardUncertainty"), 12);
    }

    [Fact]
    public async Task D04_InvalidMatrixRejected_MissingSourceBlocksAutoPass()
    {
        var badMatrixNode = BuildNode(new()
        {
            ["model"] = "subtract",
            ["correlationJson"] = "[[1.0, 1.5], [1.5, 1.0]]",
            ["unit"] = "mm"
        });
        var ctx = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["values"] = VisionValue.NumberList([10.0, 4.0]),
            ["standardUncertainties"] = VisionValue.NumberList([0.03, 0.04])
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new UncertaintyPropagationNode().ExecuteAsync(ctx, badMatrixNode, CancellationToken.None).AsTask());

        var noSourceNode = BuildNode(new()
        {
            ["model"] = "scale",
            ["independent"] = true,
            ["enableTolerance"] = true,
            ["lowerSpec"] = 9.0,
            ["upperSpec"] = 11.0
        });
        var ctx1 = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["values"] = VisionValue.NumberList([10.0]),
            ["standardUncertainties"] = VisionValue.NumberList([0.01])
        });
        var res = await new UncertaintyPropagationNode().ExecuteAsync(ctx1, noSourceNode, CancellationToken.None);
        Assert.Equal("REVIEW", res.Outputs["decision"].Require<string>("decision"));
    }

    [Fact]
    public async Task D05_IntervalStraddlingSpec_ReturnsReview()
    {
        // 10.04 ± 0.10 mm against spec [9.90, 10.10] -> [9.94, 10.14] straddles 10.10 -> REVIEW
        var node = BuildNode(new()
        {
            ["model"] = "scale",
            ["scaleFactor"] = 1.0,
            ["independent"] = true,
            ["coverageFactor"] = 2.0,
            ["enableTolerance"] = true,
            ["lowerSpec"] = 9.90,
            ["upperSpec"] = 10.10,
            ["sourceIdsJson"] = """["cal_a"]"""
        });
        var ctx = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["values"] = VisionValue.NumberList([10.04]),
            ["standardUncertainties"] = VisionValue.NumberList([0.05])
        });

        var res = await new UncertaintyPropagationNode().ExecuteAsync(ctx, node, CancellationToken.None);
        Assert.Equal(9.94, res.Outputs["lowerBound"].Require<double>("lowerBound"), 9);
        Assert.Equal(10.14, res.Outputs["upperBound"].Require<double>("upperBound"), 9);
        Assert.Equal("REVIEW", res.Outputs["decision"].Require<string>("decision"));
    }

    [Fact]
    public async Task D06_GuardbandRules_SimpleVsIso14253_1()
    {
        var ctx = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["values"] = VisionValue.NumberList([10.015]),
            ["standardUncertainties"] = VisionValue.NumberList([0.005])
        });

        var isoNode = BuildNode(new()
        {
            ["model"] = "scale",
            ["scaleFactor"] = 1.0,
            ["independent"] = true,
            ["coverageFactor"] = 2.0,
            ["enableTolerance"] = true,
            ["lowerSpec"] = 9.98,
            ["upperSpec"] = 10.02,
            ["guardbandRule"] = "iso14253_1",
            ["sourceIdsJson"] = """["cal_a"]"""
        });
        var isoRes = await new UncertaintyPropagationNode().ExecuteAsync(ctx, isoNode, CancellationToken.None);
        Assert.Equal(9.99, isoRes.Outputs["acceptanceLower"].Require<double>("acceptanceLower"), 9);
        Assert.Equal(10.01, isoRes.Outputs["acceptanceUpper"].Require<double>("acceptanceUpper"), 9);
        Assert.Equal("REVIEW", isoRes.Outputs["decision"].Require<string>("decision"));

        var simpleNode = BuildNode(new()
        {
            ["model"] = "scale",
            ["scaleFactor"] = 1.0,
            ["independent"] = true,
            ["coverageFactor"] = 2.0,
            ["enableTolerance"] = true,
            ["lowerSpec"] = 9.98,
            ["upperSpec"] = 10.02,
            ["guardbandRule"] = "simple",
            ["sourceIdsJson"] = """["cal_a"]"""
        });
        var simpleRes = await new UncertaintyPropagationNode().ExecuteAsync(ctx, simpleNode, CancellationToken.None);
        Assert.Equal("OK", simpleRes.Outputs["decision"].Require<string>("decision"));
    }
}
