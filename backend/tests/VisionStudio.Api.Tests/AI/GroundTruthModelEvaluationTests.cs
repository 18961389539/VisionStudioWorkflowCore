using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using VisionStudio.Api.AI;
using VisionStudio.Api.Tests.Modules.AI;

namespace VisionStudio.Api.Tests.AI;

public sealed class GroundTruthModelEvaluationTests
{
    [Fact]
    public async Task EvaluateModelsAgainstGroundTruth_BlocksPromotionOnNewFalseNegative_AndRecommendsOnClearGain()
    {
        using var factory = new VisionStudioApiFactory();
        using var scope = factory.Services.CreateScope();
        var governance = scope.ServiceProvider.GetRequiredService<GovernanceAiService>();
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "qa-eng"), new Claim(ClaimTypes.Role, "Engineer")], "Test"));

        // 1. 新模型新增漏检 -> 拒绝晋升
        var blocked = await governance.EvaluateModelsAgainstGroundTruthAsync(new ModelGroundTruthEvaluateRequest(
            BaselineModelId: "model-v1",
            CandidateModelId: "model-v2",
            Samples:
            [
                new("s1", "OK", "OK", "OK", 10, 9),
                new("s2", "Scratch", "Scratch", "OK", 10, 9), // 新模型新增漏检
                new("s3", "Crack", "Crack", "Crack", 10, 9)
            ]), user, CancellationToken.None);

        Assert.False(blocked.RecommendPromote);
        Assert.Equal(["s2"], blocked.NewFalseNegativeSampleIds);
        Assert.True(blocked.FalseNegativeRateDelta > 0);

        // 2. 新模型消除旧漏检且零新增漏检 -> 推荐进入人工审批晋升
        var promoted = await governance.EvaluateModelsAgainstGroundTruthAsync(new ModelGroundTruthEvaluateRequest(
            BaselineModelId: "model-v1",
            CandidateModelId: "model-v3",
            Samples:
            [
                new("s1", "OK", "OK", "OK", 10, 9),
                new("s2", "Scratch", "OK", "Scratch", 10, 9), // 消除旧漏检
                new("s3", "Crack", "Crack", "Crack", 10, 9)
            ]), user, CancellationToken.None);

        Assert.True(promoted.RecommendPromote);
        Assert.Empty(promoted.NewFalseNegativeSampleIds);
        Assert.Equal(["s2"], promoted.ResolvedFalseNegativeSampleIds);
        Assert.Equal(1.0, promoted.CandidateMetrics.Recall);
        Assert.True(promoted.F1Delta > 0);
    }
}
