using System.Globalization;
using VisionStudio.Abstractions;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Api.AI;
using VisionStudio.Api.Spc;

namespace VisionStudio.Api.Tests.AI;

public sealed class SpcAiAnalysisTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private static async Task<(SqliteResultRecordStore Store, SpcAiAnalysisService Service, AiInvocationAuditStore AuditStore)> CreateAsync(TempWebHostEnvironment env)
    {
        var db = new SqliteMetadataDatabase(env);
        await db.EnsureInitializedAsync();
        var store = new SqliteResultRecordStore(db);
        var reader = new SpcSeriesReader(db);
        var providers = new AiProviderRegistry(new AiProviderOptions { Enabled = false });
        var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "spc-ai-audit.json"));
        var service = new SpcAiAnalysisService(reader, providers, auditStore);
        return (store, service, auditStore);
    }

    private static async Task SeedValuesAsync(SqliteResultRecordStore store, string dataset, IReadOnlyList<double> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            var payload = $$$"""{"type":"Double","value":{{{values[i].ToString(CultureInfo.InvariantCulture)}}}}""";
            await store.AppendAsync(new ResultRecord(
                Id: $"{dataset}-{i}",
                Dataset: dataset,
                RecordKey: $"SN-{i + 1:000}",
                PayloadJson: payload,
                RunId: $"run-{i + 1:000}",
                WorkflowScope: "measure",
                NodeId: "circle-1",
                CreatedAt: Start.AddSeconds(i * 10)));
        }
    }

    [Fact]
    public async Task ExplainAsync_InControlSeries_ReturnsInControlAndRecordsAudit()
    {
        using var env = new TempWebHostEnvironment();
        var (store, service, auditStore) = await CreateAsync(env);

        // 20 points tightly centered around 10.0, alternating so no Nelson Rule 2/3 triggers, well within [9.0, 11.0]
        double[] values =
        [
            10.01, 9.99, 10.02, 9.98, 10.01, 9.99, 10.02, 9.98, 10.01, 9.99,
            10.02, 9.98, 10.01, 9.99, 10.02, 9.98, 10.01, 9.99, 10.02, 9.98
        ];
        await SeedValuesAsync(store, "hole_diameter", values);

        var response = await service.ExplainAsync(
            new SpcAiExplainRequest(
                Dataset: "hole_diameter",
                LowerSpecificationLimit: 9.0,
                UpperSpecificationLimit: 11.0,
                JobId: "job-plate-01",
                UseAiNarrative: false),
            actor: "engineer-a");

        Assert.Equal("InControl", response.Status);
        Assert.Equal("hole_diameter", response.Dataset);
        Assert.Empty(response.DetectedAnomalies);
        Assert.Empty(response.Hypotheses);
        Assert.Equal("local-rules", response.ProviderId);
        Assert.False(response.AiUsed);
        Assert.Contains("hole_diameter", response.SuggestedInvestigationQuestion);
        Assert.Contains("job-plate-01", response.SuggestedInvestigationQuestion);

        var trace = await auditStore.GetAsync(response.AuditTraceId);
        Assert.NotNull(trace);
        Assert.Equal("spc-anomaly-attribution", trace.Purpose);
        Assert.Equal("engineer-a", trace.Actor);
        Assert.Equal("Completed", trace.FinalStatus);
        Assert.Equal(2, trace.ToolCalls.Count);
    }

    [Fact]
    public async Task ExplainAsync_MeanShiftAndOutOfLimits_DetectsAnomaliesAndGeneratesHypotheses()
    {
        using var env = new TempWebHostEnvironment();
        var (store, service, auditStore) = await CreateAsync(env);

        // First 10 points around 10.0, next 10 points shifted above mean (~10.5) plus one extreme spike at 12.2 (beyond UCL & USL)
        double[] values =
        [
            9.95, 10.02, 9.98, 10.01, 9.97, 10.03, 9.96, 10.00, 9.99, 10.01,
            10.45, 10.48, 10.42, 10.50, 10.47, 10.44, 10.49, 10.46, 10.43, 12.20
        ];
        await SeedValuesAsync(store, "gap_width", values);

        var response = await service.ExplainAsync(
            new SpcAiExplainRequest(
                Dataset: "gap_width",
                LowerSpecificationLimit: 9.5,
                UpperSpecificationLimit: 10.8,
                StationId: "ST-02",
                UseAiNarrative: false),
            actor: "qa-lead");

        Assert.Equal("OutOfControl", response.Status);
        Assert.Contains(response.DetectedAnomalies, m => m.Contains("Nelson Rule 2", StringComparison.Ordinal));
        Assert.Contains(response.DetectedAnomalies, m => m.Contains("超限", StringComparison.Ordinal));
        Assert.Contains(response.DetectedAnomalies, m => m.Contains("CPK", StringComparison.OrdinalIgnoreCase));

        Assert.Contains(response.Hypotheses, h => h.Category == "MechanicalDrift");
        Assert.Contains(response.Hypotheses, h => h.Category == "TransientDisturbance");
        Assert.Contains(response.Hypotheses, h => h.Category == "ThresholdCalibration");

        Assert.Contains("gap_width", response.SuggestedInvestigationQuestion);
        Assert.Contains("ST-02", response.SuggestedInvestigationQuestion);
        Assert.Contains("OutOfControl", response.SuggestedInvestigationQuestion);

        var trace = await auditStore.GetAsync(response.AuditTraceId);
        Assert.NotNull(trace);
        Assert.Equal("qa-lead", trace.Actor);
    }

    [Fact]
    public async Task ExplainAsync_MonotonicTrend_DetectsNelsonRule3AndOpticalHypothesis()
    {
        using var env = new TempWebHostEnvironment();
        var (store, service, _) = await CreateAsync(env);

        // 12 baseline points + 8 strictly increasing points (Nelson Rule 3)
        double[] values =
        [
            10.00, 10.02, 9.98, 10.01, 9.99, 10.02, 9.98, 10.01, 9.99, 10.00,
            10.01, 10.02, 10.04, 10.06, 10.08, 10.10, 10.12, 10.14, 10.16, 10.18
        ];
        await SeedValuesAsync(store, "edge_contrast", values);

        var response = await service.ExplainAsync(
            new SpcAiExplainRequest(Dataset: "edge_contrast", UseAiNarrative: false),
            actor: null);

        Assert.NotEqual("InControl", response.Status);
        Assert.Contains(response.DetectedAnomalies, m => m.Contains("Nelson Rule 3", StringComparison.Ordinal));
        Assert.Contains(response.Hypotheses, h => h.Category == "OpticalIllumination");
        Assert.False(string.IsNullOrWhiteSpace(response.SuggestedInvestigationQuestion));
    }
}
