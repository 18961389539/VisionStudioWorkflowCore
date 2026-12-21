using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// coordinate.transformCompose 扩展契约（2026-12-18）：
/// 顺序链（A→B→C）、相邻坐标系/单位校验、可选 C/D 自动合并连续变换、组合缓存、
/// transformPath 与组合前后矩阵对比、探针残差。
/// </summary>
public sealed class TransformComposeChainTests
{
    private static NodeDefinition Def(string json = "{}")
        => new("test", "coordinate.transformCompose", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);

    private static VisionTransform2D T(string from, string to, double x, double y, string unit = "mm", double angleDeg = 0)
        => VisionTransform2DMath.Rigid(from, to, unit, x, y, angleDeg);

    private static async Task<NodeExecutorResult> Run(ComposeTransformNode node, Dictionary<string, VisionValue> inputs, string parameters = "{}")
        => await node.ExecuteAsync(Ctx(inputs), Def(parameters), CancellationToken.None);

    private static async Task<InvalidOperationException> Fail(Dictionary<string, VisionValue> inputs, string expectedCode, string parameters = "{}")
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ComposeTransformNode().ExecuteAsync(Ctx(inputs), Def(parameters), CancellationToken.None));
        Assert.StartsWith($"coordinate.transformCompose errorCode={expectedCode}:", error.Message);
        return error;
    }

    [Fact]
    public async Task MultiSegmentChain_MergesConsecutiveTransformsAndReportsFullPath()
    {
        var result = await Run(new ComposeTransformNode(), new()
        {
            ["transformA"] = VisionValue.Transform(T("camera", "fixture", 10, 0)),
            ["transformB"] = VisionValue.Transform(T("fixture", "robot", 0, 20)),
            ["transformC"] = VisionValue.Transform(T("robot", "base", 5, 0))
        });

        var composed = result.Outputs["transform"].Require<VisionTransform2D>("transform");
        Assert.Equal("camera", composed.SourceFrame);
        Assert.Equal("base", composed.TargetFrame);
        var mapped = composed.Apply(new VisionPoint2D(1, 1));
        Assert.Equal(16d, mapped.X, 9);
        Assert.Equal(21d, mapped.Y, 9);

        Assert.Equal("camera", result.Outputs["sourceFrame"].Require<string>("sourceFrame"));
        Assert.Equal("base", result.Outputs["targetFrame"].Require<string>("targetFrame"));
        Assert.Equal("camera -> fixture -> robot -> base", result.Outputs["transformPath"].Require<string>("transformPath"));
        Assert.Equal("fixture -> robot", result.Outputs["viaFrame"].Require<string>("viaFrame"));
        Assert.Equal("outerInner", result.Outputs["order"].Require<string>("order"));
        Assert.Equal(3L, result.Outputs["stepCount"].Require<long>("stepCount"));
        Assert.True(result.Outputs["residual"].Require<double>("residual") < 1e-12);

        using var chain = JsonDocument.Parse(result.Outputs["chainJson"].Require<string>("chainJson"));
        Assert.Equal("outerInner", chain.RootElement.GetProperty("order").GetString());
        Assert.Equal(3, chain.RootElement.GetProperty("stepCount").GetInt32());
        Assert.Equal(new[] { "transformA", "transformB", "transformC" },
            chain.RootElement.GetProperty("orderedInputs").EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToArray());
        Assert.Equal(new[] { "camera", "fixture", "robot", "base" },
            chain.RootElement.GetProperty("frames").EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToArray());
        Assert.Equal("camera -> fixture -> robot -> base", chain.RootElement.GetProperty("transformPath").GetString());
        Assert.Equal("fixture -> robot", chain.RootElement.GetProperty("viaFrames").GetString());
        Assert.Equal(3, chain.RootElement.GetProperty("segments").GetArrayLength());
        Assert.Equal("robot", chain.RootElement.GetProperty("segments")[2].GetProperty("sourceFrame").GetString());
    }

    [Fact]
    public async Task InnerOuterOrder_AppliesConnectedInputsInReverse()
    {
        // 连接：A: B→C, B: A→B；innerOuter 先执行 B 再执行 A，结果 A→C。
        var result = await Run(new ComposeTransformNode(), new()
        {
            ["transformA"] = VisionValue.Transform(T("B", "C", 10, 0)),
            ["transformB"] = VisionValue.Transform(T("A", "B", 0, 20))
        }, """{"order":"innerOuter"}""");

        var composed = result.Outputs["transform"].Require<VisionTransform2D>("transform");
        Assert.Equal("A", composed.SourceFrame);
        Assert.Equal("C", composed.TargetFrame);
        var mapped = composed.Apply(new VisionPoint2D(0, 0));
        Assert.Equal(10d, mapped.X, 9);
        Assert.Equal(20d, mapped.Y, 9);
        Assert.Equal("innerOuter", result.Outputs["order"].Require<string>("order"));
        Assert.Equal("A -> B -> C", result.Outputs["transformPath"].Require<string>("transformPath"));
        Assert.Equal("B", result.Outputs["viaFrame"].Require<string>("viaFrame"));

        using var chain = JsonDocument.Parse(result.Outputs["chainJson"].Require<string>("chainJson"));
        Assert.Equal(new[] { "transformB", "transformA" },
            chain.RootElement.GetProperty("orderedInputs").EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToArray());

        // 三段链 innerOuter：C(D→A), B(A→B), A(B→C) 逆序先 C→B→A，结果 D→C。
        var three = await Run(new ComposeTransformNode(), new()
        {
            ["transformA"] = VisionValue.Transform(T("B", "C", 1, 0)),
            ["transformB"] = VisionValue.Transform(T("A", "B", 2, 0)),
            ["transformC"] = VisionValue.Transform(T("D", "A", 3, 0))
        }, """{"order":"innerOuter"}""");
        var threeMapped = three.Outputs["transform"].Require<VisionTransform2D>("transform");
        Assert.Equal("D", threeMapped.SourceFrame);
        Assert.Equal("C", threeMapped.TargetFrame);
        Assert.Equal("D -> A -> B -> C", three.Outputs["transformPath"].Require<string>("transformPath"));
        Assert.Equal(6d, threeMapped.Apply(new VisionPoint2D(0, 0)).X, 9);
    }

    [Fact]
    public async Task AdjacentFrameOrUnitMismatch_RejectedPerStepWithoutConversion()
    {
        var frameError = await Fail(new()
        {
            ["transformA"] = VisionValue.Transform(T("A", "B", 0, 0)),
            ["transformB"] = VisionValue.Transform(T("C", "D", 0, 0))
        }, "frameMismatch");
        Assert.Contains("step 1 (transformA -> transformB)", frameError.Message);
        Assert.Contains("frameMatch=False", frameError.Message);

        var unitError = await Fail(new()
        {
            ["transformA"] = VisionValue.Transform(T("A", "B", 10, 0, "mm")),
            ["transformB"] = VisionValue.Transform(T("B", "C", 20, 0, "cm"))
        }, "unitMismatch");
        Assert.Contains("unitMatch=False", unitError.Message);
        Assert.Contains("never auto-converted", unitError.Message);

        var bothError = await Fail(new()
        {
            ["transformA"] = VisionValue.Transform(T("A", "B", 0, 0, "mm")),
            ["transformB"] = VisionValue.Transform(T("B", "C", 0, 0, "mm")),
            ["transformC"] = VisionValue.Transform(T("X", "Y", 0, 0, "cm"))
        }, "frameUnitMismatch");
        Assert.Contains("step 2 (transformB -> transformC)", bothError.Message);
    }

    [Fact]
    public async Task Cache_ReusesIdenticalOrderedInputsAndReportsHit()
    {
        var node = new ComposeTransformNode();
        var inputs = new Dictionary<string, VisionValue>
        {
            ["transformA"] = VisionValue.Transform(T("A", "B", 10, 0)),
            ["transformB"] = VisionValue.Transform(T("B", "C", 0, 20))
        };
        var first = await Run(node, inputs);
        Assert.False(first.Outputs["cacheHit"].Require<bool>("cacheHit"));
        var second = await Run(node, inputs);
        Assert.True(second.Outputs["cacheHit"].Require<bool>("cacheHit"));
        Assert.Equal(first.Outputs["matrixJson"].Require<string>("matrixJson"), second.Outputs["matrixJson"].Require<string>("matrixJson"));

        var changed = await Run(node, new()
        {
            ["transformA"] = VisionValue.Transform(T("A", "B", 11, 0)),
            ["transformB"] = VisionValue.Transform(T("B", "C", 0, 20))
        });
        Assert.False(changed.Outputs["cacheHit"].Require<bool>("cacheHit"));

        var noCacheNode = new ComposeTransformNode();
        var noCacheFirst = await Run(noCacheNode, inputs, """{"useCache":false}""");
        var noCacheSecond = await Run(noCacheNode, inputs, """{"useCache":false}""");
        Assert.False(noCacheFirst.Outputs["cacheHit"].Require<bool>("cacheHit"));
        Assert.False(noCacheSecond.Outputs["cacheHit"].Require<bool>("cacheHit"));
    }

    [Fact]
    public async Task MatrixComparison_ReportsBeforeAfterDeterminantsAndResidual()
    {
        var result = await Run(new ComposeTransformNode(), new()
        {
            ["transformA"] = VisionValue.Transform(T("A", "B", 10, 0)),
            ["transformB"] = VisionValue.Transform(new VisionTransform2D("B", "C", "mm", 2, 0, 0, 0, 3, 0, 0, 0, 1, "mm"))
        });
        using var comparison = JsonDocument.Parse(result.Outputs["matrixComparisonJson"].Require<string>("matrixComparisonJson"));
        var root = comparison.RootElement;
        Assert.Equal(2, root.GetProperty("before").GetArrayLength());
        Assert.Equal("transformA", root.GetProperty("before")[0].GetProperty("inputPort").GetString());
        Assert.Equal(6d, root.GetProperty("before")[1].GetProperty("determinant").GetDouble(), 9);
        const string afterKey = "after";
        Assert.Equal("A", root.GetProperty(afterKey).GetProperty("sourceFrame").GetString());
        Assert.Equal("C", root.GetProperty(afterKey).GetProperty("targetFrame").GetString());
        Assert.Equal(6d, root.GetProperty(afterKey).GetProperty("determinant").GetDouble(), 9);
        Assert.Equal(6d, root.GetProperty("inputDeterminantProduct").GetDouble(), 9);
        Assert.Equal(1d, root.GetProperty("determinantRatio").GetDouble(), 9);
        Assert.True(root.GetProperty("determinantConsistencyError").GetDouble() < 1e-9);
        Assert.True(root.GetProperty("probeResidual").GetDouble() < 1e-12);

        using var inputMatrices = JsonDocument.Parse(result.Outputs["inputMatricesJson"].Require<string>("inputMatricesJson"));
        Assert.Equal(2, inputMatrices.RootElement.GetArrayLength());
        using var matrixJson = JsonDocument.Parse(result.Outputs["matrixJson"].Require<string>("matrixJson"));
        Assert.Equal("rowMajor", matrixJson.RootElement.GetProperty("order").GetString());
        Assert.Equal(6, matrixJson.RootElement.GetProperty("values").GetArrayLength());
        Assert.Equal(6d, result.Outputs["determinant"].Require<double>("determinant"), 9);
    }

    [Fact]
    public async Task IllConditionedComposition_Rejected()
    {
        // 每个输入都通过单变换行列式门限，但组合后条件数超过 1e12。
        var shear = new VisionTransform2D("A", "B", "mm", 1, 1e6, 0, 0, 1, 0, 0, 0, 1, "mm");
        var identity = VisionTransform2DMath.Rigid("B", "C", "mm", 0, 0, 0);
        var error = await Fail(new()
        {
            ["transformA"] = VisionValue.Transform(shear),
            ["transformB"] = VisionValue.Transform(identity)
        }, "illConditioned");
        Assert.Contains("exceeds 1e12", error.Message);
    }
}
