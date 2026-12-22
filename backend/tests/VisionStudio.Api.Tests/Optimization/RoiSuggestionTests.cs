using VisionStudio.Api.Optimization;

namespace VisionStudio.Api.Tests.Optimization;

public sealed class RoiSuggestionTests
{
    [Fact]
    public void C01_100TranslatedRotatedSamples_CoverageAtLeast95Pct_ZeroExcludeIntersection()
    {
        var rng = new Random(2026);
        var samples = new List<RoiSampleInput>();
        for (var i = 0; i < 100; i++)
        {
            var dx = (rng.NextDouble() * 2 - 1) * 15.0;
            var dy = (rng.NextDouble() * 2 - 1) * 15.0;
            var ang = (rng.NextDouble() * 2 - 1) * 5.0;
            samples.Add(new RoiSampleInput(
                SampleId: $"S{i:D3}",
                PartId: $"PART-{i / 5:D2}",
                BatchId: "B1",
                IsPositive: true,
                TargetBoxInSample: new RoiRect(100 + dx, 100 + dy, 40, 40),
                Dx: dx,
                Dy: dy,
                AngleDeg: ang));
        }

        var svc = new RoiSuggestionService();
        var res = svc.Suggest(new RoiSuggestionRequest(
            WorkflowId: "wf1",
            NodeId: "n1",
            ReferenceVersion: "v1",
            TaskKind: "template",
            SearchBounds: new RoiRect(0, 0, 300, 300),
            ExcludeZones: [new RoiRect(0, 0, 60, 60)],
            Samples: samples));

        Assert.True(res.HasUsableCandidates);
        Assert.InRange(res.Candidates.Count, 1, 3);
        Assert.True(res.Candidates[0].ScoreBreakdown.TargetCoverage >= 0.95);
        Assert.DoesNotContain(res.Candidates, c => c.Rect.Intersects(new RoiRect(0, 0, 60, 60)));
    }

    [Fact]
    public void C02_FullOcclusion_ReturnsNoUsableCandidates()
    {
        var samples = Enumerable.Range(0, 10)
            .Select(i => new RoiSampleInput($"S{i}", $"P{i}", "B1", true, null, 0, 0, 0, Occluded: true))
            .ToArray();

        var res = new RoiSuggestionService().Suggest(new RoiSuggestionRequest(
            "wf1", "n1", "v1", "defect", new RoiRect(0, 0, 200, 200), [], samples));

        Assert.False(res.HasUsableCandidates);
        Assert.Empty(res.Candidates);
    }

    [Fact]
    public void C03_SamePartCrossSetCountIsZero()
    {
        var samples = Enumerable.Range(0, 20)
            .Select(i => new RoiSampleInput($"S{i}", $"PART-{i / 2}", $"B{i % 2}", true, new RoiRect(50, 50, 20, 20), 0, 0, 0))
            .ToArray();

        var res = new RoiSuggestionService().Suggest(new RoiSuggestionRequest(
            "wf1", "n1", "v1", "caliper", new RoiRect(0, 0, 200, 200), [], samples, ValidationFraction: 0.3));

        Assert.Equal(0, res.CrossSetPartLeakCount);
        Assert.True(res.ValSampleCount > 0);
        Assert.True(res.DevSampleCount > 0);
    }

    [Fact]
    public void C04_ManualEditBlocksOverwrite_ReferenceChangeInvalidates()
    {
        var svc = new RoiSuggestionService();
        var cand = new RoiCandidateSuggestion("c1", new RoiRect(10, 10, 30, 30),
            new RoiCandidateScoreBreakdown(1, 0, 1, 1, 1), [], "v1");
        var manualRoi = new RoiRect(12, 12, 25, 25);

        var blocked = svc.ApplySuggestion(new RoiApplyRequest("v1", "v1", ManuallyModifiedAfterSuggestion: true, manualRoi, cand));
        Assert.False(blocked.Applied);
        Assert.Equal(manualRoi, blocked.ResultingRoi);

        var invalidated = svc.ApplySuggestion(new RoiApplyRequest("v1", "v2", ManuallyModifiedAfterSuggestion: false, manualRoi, cand));
        Assert.False(invalidated.Applied);
        Assert.True(invalidated.Invalidated);
    }
}
