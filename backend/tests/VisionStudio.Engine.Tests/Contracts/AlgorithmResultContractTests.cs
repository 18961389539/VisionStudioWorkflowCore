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

    [Theory]
    [InlineData(AlgorithmOutcome.Pass, ProductionDisposition.Release)]
    [InlineData(AlgorithmOutcome.Fail, ProductionDisposition.Reject)]
    [InlineData(AlgorithmOutcome.Uncertain, ProductionDisposition.Reinspect)]
    [InlineData(AlgorithmOutcome.Invalid, ProductionDisposition.AlarmOrReinspect)]
    [InlineData(AlgorithmOutcome.Error, ProductionDisposition.ErrorHandling)]
    [InlineData(AlgorithmOutcome.Skipped, ProductionDisposition.BlockRelease)]
    public void DefaultProductionDispositionCoversSixOutcomes(AlgorithmOutcome outcome, ProductionDisposition expected)
        => Assert.Equal(expected, AlgorithmResultContract.DefaultProductionDisposition(outcome));

    [Fact]
    public void Normalize_ForbidsPassWithoutSuccessOrFound()
    {
        // 执行失败却判 Pass → Error。
        var failed = AlgorithmResultContract.Normalize(new AlgorithmResult { Success = false, Found = false, Verdict = AlgorithmOutcome.Pass });
        Assert.Equal(AlgorithmOutcome.Error, failed.Verdict);
        Assert.Equal("pass-on-failure", failed.ReasonCode);

        // 未找到目标却判 Pass → Skipped（绝不 Pass）。
        var noTarget = AlgorithmResultContract.Normalize(new AlgorithmResult { Success = true, Found = false, Verdict = AlgorithmOutcome.Pass });
        Assert.Equal(AlgorithmOutcome.Skipped, noTarget.Verdict);
        Assert.Equal("not-found-cannot-pass", noTarget.ReasonCode);

        // 成功且找到目标 → Pass 保持不变。
        var ok = AlgorithmResultContract.Normalize(new AlgorithmResult { Success = true, Found = true, Verdict = AlgorithmOutcome.Pass });
        Assert.Equal(AlgorithmOutcome.Pass, ok.Verdict);
    }

    [Fact]
    public void EvaluateGuards_FlagsEveryAntiPattern()
    {
        var pass = new AlgorithmResult { Success = true, Found = true, Verdict = AlgorithmOutcome.Pass };

        Assert.Contains(AlgorithmResultContract.EvaluateGuards(pass, new AlgorithmGuardContext(ImageEmpty: true)), f => f.Code == "empty-image");
        Assert.Contains(AlgorithmResultContract.EvaluateGuards(pass, new AlgorithmGuardContext(CalibrationValid: false)), f => f.Code == "calibration-invalid");
        Assert.Contains(AlgorithmResultContract.EvaluateGuards(pass, new AlgorithmGuardContext(ModelLoaded: false)), f => f.Code == "model-load-failed");
        Assert.Contains(AlgorithmResultContract.EvaluateGuards(pass, new AlgorithmGuardContext(UsedStaleResult: true)), f => f.Code == "stale-upstream-result");

        // 干净上下文不产生任何问题。
        Assert.Empty(AlgorithmResultContract.EvaluateGuards(pass, new AlgorithmGuardContext()));
    }

    [Fact]
    public void ApplyGuards_NeverLeavesPassWhenAGuardTrips()
    {
        var pass = new AlgorithmResult { Success = true, Found = true, Verdict = AlgorithmOutcome.Pass, Backend = "onnx" };

        var empty = AlgorithmResultContract.ApplyGuards(pass, new AlgorithmGuardContext(ImageEmpty: true));
        Assert.Equal(AlgorithmOutcome.Invalid, empty.Verdict);
        Assert.Contains("empty-image", empty.ReasonCode);

        var model = AlgorithmResultContract.ApplyGuards(pass, new AlgorithmGuardContext(ModelLoaded: false));
        Assert.Equal(AlgorithmOutcome.Error, model.Verdict);

        var stale = AlgorithmResultContract.ApplyGuards(pass, new AlgorithmGuardContext(UsedStaleResult: true));
        Assert.Equal(AlgorithmOutcome.Invalid, stale.Verdict);

        var clean = AlgorithmResultContract.ApplyGuards(pass, new AlgorithmGuardContext());
        Assert.Equal(AlgorithmOutcome.Pass, clean.Verdict);
    }
}