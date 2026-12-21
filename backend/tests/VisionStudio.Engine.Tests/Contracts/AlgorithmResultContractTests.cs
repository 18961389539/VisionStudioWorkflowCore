using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>统一算法结果标准：success / found / verdict 必须相互独立，不能被混为一谈。</summary>
public sealed class AlgorithmResultContractTests
{
    [Theory]
    [InlineData(AlgorithmOutcome.Pass, "pass")]
    [InlineData(AlgorithmOutcome.Fail, "fail")]
    [InlineData(AlgorithmOutcome.Uncertain, "uncertain")]
    [InlineData(AlgorithmOutcome.Invalid, "invalid")]
    [InlineData(AlgorithmOutcome.Error, "error")]
    [InlineData(AlgorithmOutcome.Skipped, "skipped")]
    public void ToWireMapsEveryOutcome(AlgorithmOutcome outcome, string wire)
        => Assert.Equal(wire, AlgorithmResultContract.ToWire(outcome));

    [Theory]
    [InlineData("pass", AlgorithmOutcome.Pass)]
    [InlineData("Fail", AlgorithmOutcome.Fail)]
    [InlineData("uncertain", AlgorithmOutcome.Uncertain)]
    [InlineData("invalid", AlgorithmOutcome.Invalid)]
    [InlineData("error", AlgorithmOutcome.Error)]
    [InlineData("skipped", AlgorithmOutcome.Skipped)]
    [InlineData("something-else", AlgorithmOutcome.Uncertain)]
    public void ParseMapsLegacyVerdictsConservatively(string verdict, AlgorithmOutcome expected)
        => Assert.Equal(expected, AlgorithmResultContract.Parse(verdict));

    [Fact]
    public void NotFoundIsSkipped_NotPass_AndSuccessStaysTrue()
    {
        var result = AlgorithmResultContract.NotFound();
        Assert.True(result.Success);
        Assert.False(result.Found);
        Assert.Equal(AlgorithmOutcome.Skipped, result.Verdict);
        Assert.NotEqual(AlgorithmOutcome.Pass, result.Verdict);
    }

    [Fact]
    public void AppendWritesAllStandardFieldsAndOmitsNullOptionalMetrics()
    {
        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase);
        var summary = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var result = new AlgorithmResult
        {
            Success = true,
            Found = false,
            Verdict = AlgorithmOutcome.Skipped,
            Confidence = 0.8,
            Backend = "opencv",
            AlgorithmVersion = "v3",
            ElapsedMs = 12.5
        };

        AlgorithmResultContract.Append(result, outputs, summary);

        Assert.True((bool)outputs["success"].Value!);
        Assert.False((bool)outputs["found"].Value!);
        Assert.Equal("skipped", outputs["verdict"].Value);
        Assert.Equal("none", outputs["reasonCode"].Value);
        Assert.Equal("opencv", outputs["backend"].Value);
        Assert.False((bool)outputs["fallbackUsed"].Value!);
        Assert.Equal("v3", outputs["algorithmVersion"].Value);
        Assert.Equal(0.8, (double)outputs["confidence"].Value!, 6);
        Assert.Equal(12.5, (double)outputs["elapsedMs"].Value!, 6);
        // 未提供的可选度量为 null，不应输出为 0，避免把“未知”伪装成“零不确定度”。
        Assert.False(outputs.ContainsKey("quality"));
        Assert.False(outputs.ContainsKey("uncertainty"));
        Assert.Equal("skipped", summary["verdict"]);
    }

    [Fact]
    public void ExecutedButNoTarget_IsDistinctFromErrorAndFromPass()
    {
        // 执行成功、未找到目标：Success=true, Found=false, Verdict=Skipped。
        var noTarget = AlgorithmResultContract.NotFound("no-edge", "no edge candidates");
        Assert.True(noTarget.Success);
        Assert.Equal(AlgorithmOutcome.Skipped, noTarget.Verdict);

        // 执行失败：Success=false, Verdict=Error。
        var failed = new AlgorithmResult { Success = false, Found = false, Verdict = AlgorithmOutcome.Error, ReasonCode = "io" };
        Assert.False(failed.Success);
        Assert.Equal(AlgorithmOutcome.Error, failed.Verdict);
        Assert.NotEqual(noTarget.Verdict, failed.Verdict);
        Assert.NotEqual(AlgorithmOutcome.Pass, noTarget.Verdict);
        Assert.NotEqual(AlgorithmOutcome.Pass, failed.Verdict);
    }
}