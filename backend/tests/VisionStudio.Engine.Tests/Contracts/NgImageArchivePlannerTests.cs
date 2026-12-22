using VisionStudio.Engine.Archive;
using Xunit;

namespace VisionStudio.Engine.Tests;

public sealed class NgImageArchivePlannerTests
{
    private static readonly DateTimeOffset T1 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset T2 = new(2026, 12, 1, 11, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset T3 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void NgOnlyArchivesNgAndSkipsOk()
    {
        var candidates = new[]
        {
            new ArchiveCandidate("img-ng", Pass: false, DefectType: "scratch", StationId: "S1", ContentHash: "aaaa1111", Timestamp: T1),
            new ArchiveCandidate("img-ok", Pass: true, ContentHash: "bbbb2222", Timestamp: T1)
        };
        var plan = NgImageArchivePlanner.Plan(candidates, new NgArchivePolicy(NgOnly: true), T1);

        var entry = Assert.Single(plan.Entries);
        Assert.Equal("NG", entry.Disposition);
        Assert.Contains("NG", entry.TargetPath);
        Assert.Contains("2026-12-01", entry.TargetPath);
        Assert.EndsWith(".png", entry.TargetPath);
        Assert.Contains(plan.Skipped, skip => skip.SourceKey == "img-ok" && skip.Reason == "ok-filtered");
    }

    [Fact]
    public void DedupeByContentHashSkipsDuplicates()
    {
        var candidates = new[]
        {
            new ArchiveCandidate("a", Pass: false, ContentHash: "samehash", Timestamp: T1),
            new ArchiveCandidate("b", Pass: false, ContentHash: "samehash", Timestamp: T2)
        };
        var plan = NgImageArchivePlanner.Plan(candidates, new NgArchivePolicy(), T2);

        Assert.Single(plan.Entries);
        Assert.Contains(plan.Skipped, skip => skip.SourceKey == "b" && skip.Reason == "duplicate");
    }

    [Fact]
    public void QuotaKeepsNewestAndEvictsOldest()
    {
        var candidates = new[]
        {
            new ArchiveCandidate("old", Pass: false, ContentHash: "old00001", Timestamp: T1),
            new ArchiveCandidate("mid", Pass: false, ContentHash: "mid00002", Timestamp: T2),
            new ArchiveCandidate("new", Pass: false, ContentHash: "new00003", Timestamp: T3)
        };
        var plan = NgImageArchivePlanner.Plan(candidates, new NgArchivePolicy(MaxArchiveCount: 2), T3);

        Assert.Equal(2, plan.ArchivedNg);
        Assert.Equal(3, plan.TotalNg);
        Assert.Equal(new[] { "mid", "new" }, plan.Entries.Select(entry => entry.SourceKey).OrderBy(x => x).ToArray());
        Assert.Contains(plan.Evicted, skip => skip.SourceKey == "old" && skip.Reason == "quota-evicted");
    }

    [Fact]
    public void NotNgOnlyArchivesBothDispositions()
    {
        var candidates = new[]
        {
            new ArchiveCandidate("ok", Pass: true, ContentHash: "ok000000", Timestamp: T1),
            new ArchiveCandidate("ng", Pass: false, ContentHash: "ng000000", Timestamp: T1)
        };
        var plan = NgImageArchivePlanner.Plan(candidates, new NgArchivePolicy(NgOnly: false), T1);

        Assert.Equal(2, plan.ArchivedNg);
        Assert.Contains(plan.Entries, entry => entry.Disposition == "OK" && entry.TargetPath.Contains("OK"));
        Assert.Contains(plan.Entries, entry => entry.Disposition == "NG" && entry.TargetPath.Contains("NG"));
    }

    [Fact]
    public void ManifestRendersCountsAndTable()
    {
        var candidates = new[]
        {
            new ArchiveCandidate("img", Pass: false, DefectType: "dent", StationId: "S2", ContentHash: "cccc3333", Timestamp: T1)
        };
        var plan = NgImageArchivePlanner.Plan(candidates, new NgArchivePolicy(), T1);
        var manifest = NgImageArchivePlanner.RenderManifest(plan);

        Assert.Contains("NG 图片归档清单", manifest);
        Assert.Contains("归档张数", manifest);
        Assert.Contains("dent", manifest);
        Assert.Contains("目标路径", manifest);
    }
}