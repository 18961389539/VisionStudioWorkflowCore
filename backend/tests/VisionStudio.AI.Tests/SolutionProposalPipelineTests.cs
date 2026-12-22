using VisionStudio.Abstractions;
using VisionStudio.AI.Workflow;
using VisionStudio.Engine;
using VisionStudio.Optimization;

namespace VisionStudio.AI.Tests;

/// <summary>
/// AI 自动生成完整检测方案 P1~P2（2026-12-22）：
/// - 自然语言需求解析（旋转容忍度 10 度、节拍 < 100ms）；
/// - 生成多套算法组合候选方案（A~E）；
/// - 自动编译与检查、数据集验证、精度与节拍对比及最优方案推荐。
/// </summary>
public sealed class SolutionProposalPipelineTests
{
    [Fact]
    public async Task ProposeAsync_GeneratesFivePlans_CompilesValidatesAndRecommendsBestWithinCycleBudget()
    {
        var samples = new List<SolutionSampleInput>();
        for (var i = 0; i < 10; i++)
            samples.Add(new SolutionSampleInput($"ok-{i}", "OK", ProductSerialNumber: $"SN-OK-{i}"));
        for (var i = 0; i < 10; i++)
            samples.Add(new SolutionSampleInput($"ng-{i}", "NG", DefectTypes: ["missing-screw"], ProductSerialNumber: $"SN-NG-{i}"));

        var pipeline = new SolutionProposalPipeline(new SyntheticSolutionRunner());
        var report = await pipeline.ProposeAsync(new SolutionProposalRequest(
            Requirement: "检查这个零件是否漏装螺丝，允许产品有10度旋转，检测时间小于100ms。",
            Samples: samples,
            CameraId: "cam-screw-1"));

        Assert.Equal(10.0, report.ParsedAllowedRotationDeg);
        Assert.Equal(100.0, report.ParsedMaxCycleTimeMs);
        Assert.Equal(5, report.Candidates.Count);
        Assert.All(report.Candidates, c => Assert.True(c.Compiled));
        Assert.Equal(5, report.ComparisonTable.Count);

        // 方案 D 精度高但节拍 140ms > 100ms，不能推荐；方案 C 精度 100% 且节拍 25ms < 100ms，应胜出
        var planD = report.Candidates.Single(c => c.PlanId == "D");
        Assert.False(planD.MeetsCycleBudget);
        Assert.False(planD.EligibleForRecommendation);

        Assert.NotNull(report.Recommended);
        Assert.Equal("C", report.Recommended!.PlanId);
        Assert.True(report.Recommended.EligibleForRecommendation);
        Assert.True(report.Recommended.MeetsCycleBudget);
        Assert.Equal(1.0, report.Recommended.Accuracy!.Value, 6);
        Assert.Contains("推荐方案 C", report.Summary);
    }

    private sealed class SyntheticSolutionRunner : ISolutionCandidateSampleRunner
    {
        public Task<OptimizationSampleOutcome> RunAsync(
            string planId, WorkflowDefinition workflow, OptimizationDatasetItem item, CancellationToken ct)
        {
            // A: 80% 精度, 15ms; B: 90% 精度, 30ms; C: 100% 精度, 25ms; D: 100% 精度, 140ms (超节拍); E: 70% 精度, 20ms
            var (accuracy, durationMs) = planId switch
            {
                "A" => (0.8, 15.0),
                "B" => (0.9, 30.0),
                "C" => (1.0, 25.0),
                "D" => (1.0, 140.0),
                _ => (0.7, 20.0)
            };
            var index = int.TryParse(item.ItemId.Split('-').LastOrDefault(), out var n) ? n : 0;
            var correct = (index % 10) < (int)(accuracy * 10);
            var actual = correct ? item.ExpectedDisposition : (item.ExpectedDisposition == "NG" ? "OK" : "NG");
            return Task.FromResult(new OptimizationSampleOutcome(
                item.ItemId, item.ExpectedDisposition, actual, true, durationMs,
                DetectedDefectTypes: actual == "NG" ? item.DefectTypes : null));
        }
    }
}
