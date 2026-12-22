using VisionStudio.Abstractions;
using VisionStudio.Optimization;

namespace VisionStudio.AI.Tests;

public sealed class ParameterOptimizationTests
{
    [Fact]
    public void CreatePlan_RespectsMaxCandidatesAndIncludesBaseline()
    {
        var plan = ParameterSearchPlanner.CreatePlan("circle-1", OptimizationObjective.MinimizeFalseNegatives,
        [
            new ParameterRange("minContrast", 1, 10, 1, 5),
            new ParameterRange("radialBand", 4, 20, 2, 8)
        ], maxCandidates: 12);

        Assert.Equal(12, plan.Candidates.Count);
        Assert.Equal(plan.Candidates.Count, plan.Candidates.Select(candidate => candidate.CandidateId).Distinct().Count());
        Assert.Contains(plan.Candidates, candidate =>
            candidate.Values["minContrast"] == 5 && candidate.Values["radialBand"] == 8);
    }

    [Fact]
    public void Rank_PrioritizesFalseNegativesAndKeepsMissingEvidenceLast()
    {
        var plan = ParameterSearchPlanner.CreatePlan("circle-1", OptimizationObjective.MinimizeFalseNegatives,
        [
            new ParameterRange("minContrast", 1, 5, 1, 3)
        ], maxCandidates: 4);
        var ids = plan.Candidates.Select(candidate => candidate.CandidateId).ToArray();
        var trials = new List<OptimizationTrial>
        {
            new(ids[0], FalseNegatives: 5, TruePositives: 5, FalsePositives: 0, TrueNegatives: 10),
            new(ids[1], FalseNegatives: 0, TruePositives: 10, FalsePositives: 5, TrueNegatives: 5),
            new(ids[2], FalseNegatives: 0, TruePositives: 10, FalsePositives: 0, TrueNegatives: 10)
        };

        var ranking = ParameterRanker.Rank(plan, trials);

        Assert.Equal(ids[2], ranking.Ranking[0].CandidateId);
        Assert.Equal(ids[1], ranking.Ranking[1].CandidateId);
        Assert.Equal(ids[0], ranking.Ranking[2].CandidateId);
        Assert.Equal(ids[3], ranking.Ranking[3].CandidateId);
        Assert.Contains("no-evidence", ranking.Ranking[3].Metrics);
    }

    [Fact]
    public void CreatePlan_RejectsInvalidRanges()
    {
        Assert.Throws<ArgumentException>(() => ParameterSearchPlanner.CreatePlan("n", OptimizationObjective.MaximizeStability,
            [new ParameterRange("sigma", 2, 1, 0.1, 1.5)]));
    }
}