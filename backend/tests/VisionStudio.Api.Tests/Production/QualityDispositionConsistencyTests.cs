using Microsoft.Extensions.Logging.Abstractions;
using VisionStudio.Abstractions;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine;

namespace VisionStudio.Api.Tests;

/// <summary>
/// 质量判定一致性 P0（2026-12-22）：
/// - REVIEW 不得计入 OK；
/// - 未知判定不得默认作为 OK；
/// - 1000 次混合判定（900 OK + 50 NG + 50 REVIEW）统计准确；
/// - 历史追溯、数据集验证使用一致的基础判定与六项指标；
/// - 人工复核前后结果均可追溯。
/// </summary>
public sealed class QualityDispositionConsistencyTests
{
    [Fact]
    public void QualityDispositions_DoesNotDefaultUnknownToOk_AndMapsReviewDistinctly()
    {
        Assert.Equal(QualityDisposition.Ok, QualityDispositions.Parse("ok"));
        Assert.Equal(QualityDisposition.Ng, QualityDispositions.Parse(" NG "));
        Assert.Equal(QualityDisposition.Review, QualityDispositions.Parse("review"));
        Assert.Equal(QualityDisposition.Error, QualityDispositions.Parse("error"));
        Assert.Equal(QualityDisposition.Skipped, QualityDispositions.Parse("skipped"));
        Assert.Equal(QualityDisposition.Cancelled, QualityDispositions.Parse("canceled"));
        Assert.Equal(QualityDisposition.Unknown, QualityDispositions.Parse(null));
        Assert.Equal(QualityDisposition.Unknown, QualityDispositions.Parse(""));
        Assert.Equal(QualityDisposition.Unknown, QualityDispositions.Parse("UNRECOGNIZED"));

        Assert.Equal(QualityDisposition.Unknown, QualityDispositions.Resolve(executionSuccess: true, rawDisposition: null));
        Assert.Equal(QualityDisposition.Review, QualityDispositions.Resolve(executionSuccess: true, rawDisposition: "REVIEW"));
        Assert.Equal(QualityDisposition.Error, QualityDispositions.Resolve(executionSuccess: false, rawDisposition: "OK"));
        Assert.Equal(QualityDisposition.Cancelled, QualityDispositions.Resolve(executionSuccess: false, rawDisposition: null, errorCode: "Cancelled"));
    }

    [Fact]
    public async Task Traceability_PreservesInitialDispositionAndReviewHistory_AndComputesAllSixMetrics()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        var store = new TraceabilityStore(db, env, new FixedOptionsMonitor<TraceRetentionOptions>(new TraceRetentionOptions()));
        var workflow = new WorkflowDefinition("wf-trace", "Trace Mixed", [
            new NodeDefinition("n1", "image.synthetic", "Source", null, new())
        ], []);

        // 900 OK + 50 NG + 50 REVIEW = 1000 条记录
        var reviewRunIds = new List<string>(50);
        for (var i = 0; i < 1000; i++)
        {
            var runId = $"run-{i:D4}";
            var disp = i < 900 ? "OK" : i < 950 ? "NG" : "REVIEW";
            if (disp == "REVIEW") reviewRunIds.Add(runId);
            await store.RecordAsync(
                new WorkflowRunResult(runId, true, 10, false, 0, 0, [], [], null, QualityDisposition: disp),
                workflow,
                new RunTraceContext("ProductionRuntime"),
                default);
        }

        // 未知判定不得默认作为 OK
        var unknownRecord = await store.RecordAsync(
            new WorkflowRunResult("run-unknown", true, 10, false, 0, 0, [], [], null, QualityDisposition: null),
            workflow,
            new RunTraceContext("ProductionRuntime"),
            default);
        Assert.Equal("UNKNOWN", unknownRecord.Disposition);
        Assert.Equal("UNKNOWN", unknownRecord.InitialDisposition);

        var beforeReview = await store.StatsAsync(new TraceQuery(JobId: null, Source: "ProductionRuntime"), default);
        Assert.Equal(1001, beforeReview.Total);
        Assert.Equal(900, beforeReview.Ok);
        Assert.Equal(50, beforeReview.Ng);
        Assert.Equal(50, beforeReview.Review);
        Assert.Equal(1, beforeReview.Unknown);
        Assert.Equal(900, beforeReview.InitialOk);
        Assert.Equal(50, beforeReview.InitialReview);
        Assert.Equal(900d / 1001d, beforeReview.QualityMetrics!.FirstPassYield!.Value, 6);
        Assert.Equal(50d / 1001d, beforeReview.QualityMetrics.PendingReviewRate!.Value, 6);
        Assert.Null(beforeReview.QualityMetrics.ManualReviewPassRate);

        // 人工复核 50 条 REVIEW：40 条放行 OK，10 条判 NG
        for (var i = 0; i < reviewRunIds.Count; i++)
        {
            var next = i < 40 ? "OK" : "NG";
            var updated = await store.UpdateDispositionAsync(
                reviewRunIds[i],
                new UpdateDispositionRequest(next, $"reviewed-{i}"),
                default,
                actor: "qa-operator");
            Assert.Equal("REVIEW", updated.InitialDisposition);
            Assert.Equal(next, updated.Disposition);
            Assert.Equal(next, updated.ReviewedDisposition);
            Assert.Equal("qa-operator", updated.ReviewedBy);
            Assert.NotNull(updated.ReviewedAt);
            var entry = Assert.Single(updated.ReviewHistory!);
            Assert.Equal("REVIEW", entry.PreviousDisposition);
            Assert.Equal(next, entry.NextDisposition);
            Assert.Equal("qa-operator", entry.ReviewedBy);
        }

        var afterReview = await store.StatsAsync(new TraceQuery(JobId: null, Source: "ProductionRuntime"), default);
        Assert.Equal(1001, afterReview.Total);
        Assert.Equal(940, afterReview.Ok);
        Assert.Equal(60, afterReview.Ng);
        Assert.Equal(0, afterReview.Review);
        Assert.Equal(1, afterReview.Unknown);
        // 一次直接通过率仍基于初始 OK (900)，而非复核后的 940
        Assert.Equal(900, afterReview.InitialOk);
        Assert.Equal(50, afterReview.ManualReviewTotal);
        Assert.Equal(40, afterReview.ManualReviewPassed);
        Assert.Equal(900d / 1001d, afterReview.QualityMetrics!.FirstPassYield!.Value, 6);
        Assert.Equal(940d / 1000d, afterReview.QualityMetrics.JudgedPassRate!.Value, 6);
        Assert.Equal(0d, afterReview.QualityMetrics.PendingReviewRate!.Value, 6);
        Assert.Equal(40d / 50d, afterReview.QualityMetrics.ManualReviewPassRate!.Value, 6);
        Assert.Equal(940d / 1001d, afterReview.QualityMetrics.FinalPassRate!.Value, 6);
    }

    [Fact]
    public void DatasetValidation_BuildSummary_SeparatesReviewAndUnknownFromOkAndNg()
    {
        var now = DateTimeOffset.UtcNow;
        var results = new List<ValidationResultRecord>
        {
            new("r1", "i1", "MEDIA", "a.png", "OK", "OK", "TRUE_OK", null, true, 5, [], null, now),
            new("r1", "i2", "MEDIA", "b.png", "NG", "NG", "TRUE_NG", null, true, 5, [], null, now),
            new("r1", "i3", "MEDIA", "c.png", "OK", "REVIEW", "REVIEW", null, true, 5, [], null, now),
            new("r1", "i4", "MEDIA", "d.png", "OK", "UNKNOWN", "UNKNOWN", null, true, 5, [], null, now)
        };

        var summary = DatasetValidationStore.BuildSummary(results);
        Assert.Equal(4, summary.Total);
        Assert.Equal(1, summary.TrueOk);
        Assert.Equal(1, summary.TrueNg);
        Assert.Equal(0, summary.FalseOk);
        Assert.Equal(0, summary.FalseNg);
        Assert.Equal(1, summary.Review);
        Assert.Equal(1, summary.Unknown);
        Assert.Equal(1d / 4d, summary.QualityMetrics!.FirstPassYield!.Value, 6);
        Assert.Equal(1d / 4d, summary.QualityMetrics.PendingReviewRate!.Value, 6);
    }
}
