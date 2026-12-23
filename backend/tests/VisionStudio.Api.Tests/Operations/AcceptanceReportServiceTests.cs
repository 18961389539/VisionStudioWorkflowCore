using Microsoft.Extensions.DependencyInjection;
using VisionStudio.Abstractions;
using VisionStudio.Api.Metrology;
using VisionStudio.Api.Operations;
using VisionStudio.Engine;

namespace VisionStudio.Api.Tests;

public sealed class AcceptanceReportServiceTests : IClassFixture<VisionStudioApiFactory>
{
    private readonly VisionStudioApiFactory _factory;

    public AcceptanceReportServiceTests(VisionStudioApiFactory factory) => _factory = factory;

    [Fact]
    public async Task Generate_BlocksMismatchedEvidenceAndUnsatisfiedGates()
    {
        var seed = await SeedAsync();
        var service = _factory.Services.GetRequiredService<AcceptanceReportService>();

        var wrongStation = await service.GenerateAsync(Request(seed, stationId: "Station-2"), "tester");
        Assert.Equal("FAIL", wrongStation.SignOff.Conclusion);
        Assert.Contains(wrongStation.Evidence!.Blockers, x => x.Contains("没有追溯证据", StringComparison.Ordinal));

        var wrongVersion = await service.GenerateAsync(Request(seed, recipeVersion: 99), "tester");
        Assert.Equal("FAIL", wrongVersion.SignOff.Conclusion);
        Assert.Contains(wrongVersion.Evidence!.Blockers, x => x.Contains("不属于工单", StringComparison.Ordinal));

        var otherDataset = await seed.Datasets.CreateDatasetAsync(
            new CreateValidationDatasetRequest("Other Acceptance Dataset"), default);
        var wrongDataset = await service.GenerateAsync(
            Request(seed, datasetId: otherDataset.Dataset.Id), "tester");
        Assert.Equal("FAIL", wrongDataset.SignOff.Conclusion);
        Assert.Contains(wrongDataset.Evidence!.Blockers, x => x.Contains("不一致", StringComparison.Ordinal));

        var emptyDataset = await seed.Datasets.CreateDatasetAsync(
            new CreateValidationDatasetRequest("Empty Acceptance Dataset"), default);
        var zeroSamples = await service.GenerateAsync(
            Request(seed, datasetId: emptyDataset.Dataset.Id), "tester");
        Assert.Equal("FAIL", zeroSamples.SignOff.Conclusion);
        Assert.Contains(zeroSamples.Evidence!.Blockers, x => x.Contains("为空", StringComparison.Ordinal));

        var runningRun = await seed.Datasets.CreateRunAsync(
            seed.DatasetId, "acceptance-running", seed.Workflow, 3, default);
        var incomplete = await service.GenerateAsync(
            Request(seed, validationRunId: runningRun.RunId), "tester");
        Assert.Equal("FAIL", incomplete.SignOff.Conclusion);
        Assert.Contains(incomplete.Evidence!.Blockers, x => x.Contains("必须为 Completed", StringComparison.Ordinal));

        var missingMsa = await service.GenerateAsync(
            Request(seed, requireMetrologyStudy: true), "tester");
        Assert.Equal("FAIL", missingMsa.SignOff.Conclusion);
        Assert.Contains(missingMsa.Evidence!.Blockers, x => x.Contains("已要求 MSA", StringComparison.Ordinal));

        var mismatchedStudy = await SeedStudyAsync(seed, "msa-wrong", "Station-9");
        var wrongMsa = await service.GenerateAsync(
            Request(seed, metrologyStudyId: mismatchedStudy, requireMetrologyStudy: true), "tester");
        Assert.Equal("FAIL", wrongMsa.SignOff.Conclusion);
        Assert.False(wrongMsa.Evidence!.MetrologyMatched);
        Assert.Contains(wrongMsa.Evidence.Blockers, x => x.Contains("证据不一致", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Generate_PassesWithBoundMatrix_WhenAllEvidenceMatches()
    {
        var seed = await SeedAsync();
        var studyId = await SeedStudyAsync(seed, "msa-ok", "Station-1", seed.JobId);
        var service = _factory.Services.GetRequiredService<AcceptanceReportService>();

        var report = await service.GenerateAsync(
            Request(seed, metrologyStudyId: studyId, requireMetrologyStudy: true), "tester");

        Assert.Equal("PASS", report.SignOff.Conclusion);
        Assert.Empty(report.Evidence!.Blockers);
        Assert.True(report.Evidence.MetrologyMatched);
        Assert.Equal("ProductionRuntime:Station-1", report.Evidence.TraceSource);
        Assert.Equal(seed.WorkflowHash, report.Evidence.WorkflowHash);
        Assert.Equal(seed.JobId, report.Evidence.JobId);
        Assert.Equal(1, report.Evidence.RecipeVersion);
        Assert.Equal(3, report.Evidence.TraceCount);

        var matrix = report.QualityRates.ConfusionMatrix!;
        Assert.Equal(2, matrix.ExpectedOkTotal);
        Assert.Equal(1, matrix.ExpectedNgTotal);
        Assert.Equal(2, matrix.TrueOk);
        Assert.Equal(1, matrix.TrueNg);
        Assert.Equal(0, matrix.FalseOk);
        Assert.Equal(0, matrix.FalseNg);
        Assert.Equal(1.0, report.QualityRates.DetectionAccuracy);
        Assert.Equal(0.0, report.QualityRates.FalsePositiveRate);
        Assert.Equal(0.0, report.QualityRates.FalseNegativeRate);
        Assert.Equal(100.0, report.Stability.UptimePercent);
        Assert.Equal(3, report.Takt.SampleCount);
    }

    private static GenerateAcceptanceReportRequest Request(
        Seed seed,
        string stationId = "Station-1",
        int? recipeVersion = 1,
        string? datasetId = null,
        string? validationRunId = null,
        string? metrologyStudyId = null,
        bool requireMetrologyStudy = false)
        => new(
            ProjectName: "Acceptance Project",
            CustomerName: "Customer",
            EquipmentCode: "EQ-ACC",
            StationId: stationId,
            JobId: seed.JobId,
            DatasetId: datasetId ?? seed.DatasetId,
            ValidationRunId: validationRunId ?? seed.ValidationRunId,
            MetrologyStudyId: metrologyStudyId,
            TargetTaktMs: 500,
            CustomerRepresentative: "Customer Rep",
            SupplierRepresentative: "Supplier Rep",
            RecipeVersion: recipeVersion,
            From: seed.From,
            To: seed.To,
            RequireMetrologyStudy: requireMetrologyStudy);

    private async Task<Seed> SeedAsync()
    {
        var services = _factory.Services;
        var db = services.GetRequiredService<SqliteMetadataDatabase>();
        await db.EnsureInitializedAsync();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var jobId = $"acc-job-{suffix}";
        var workflow = new WorkflowDefinition($"acc-wf-{suffix}", "Acceptance Workflow", [], []);

        var jobs = services.GetRequiredService<JobStore>();
        await jobs.CreateAsync(new CreateJobRequest(jobId, "Acceptance Job", null, workflow, "v1"), default);
        var dependencies = services.GetRequiredService<RuntimeDependencyManifestService>();
        var manifest = await dependencies.CaptureAsync(workflow, default);
        await jobs.PublishAsync(jobId, 1, "Publish", manifest, default);
        var version = await jobs.GetVersionAsync(jobId, 1, default)
            ?? throw new InvalidOperationException("Published version snapshot missing.");

        var datasets = services.GetRequiredService<DatasetValidationStore>();
        var dataset = await datasets.CreateDatasetAsync(
            new CreateValidationDatasetRequest($"Acceptance Dataset {suffix}"), default);
        var items = new (string ItemId, string Expected)[]
        {
            ("item-ok-1", "OK"),
            ("item-ok-2", "OK"),
            ("item-ng-1", "NG")
        };
        await using (var connection = await db.OpenConnectionAsync())
        {
            var now = DateTimeOffset.UtcNow.ToString("O");
            var order = 0;
            foreach (var item in items)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = """
INSERT INTO validation_dataset_items
(dataset_id, item_id, source_kind, source_ref, expected_disposition, note, sort_order, added_at, defect_annotations_json)
VALUES($dataset, $item, 'MEDIA', $ref, $expected, NULL, $order, $added, '[]');
""";
                command.Parameters.AddWithValue("$dataset", dataset.Dataset.Id);
                command.Parameters.AddWithValue("$item", item.ItemId);
                command.Parameters.AddWithValue("$ref", $"{suffix}/{item.ItemId}.png");
                command.Parameters.AddWithValue("$expected", item.Expected);
                command.Parameters.AddWithValue("$order", order++);
                command.Parameters.AddWithValue("$added", now);
                await command.ExecuteNonQueryAsync();
            }
        }

        var run = await datasets.CreateRunAsync(dataset.Dataset.Id, "acceptance-source", workflow, items.Length, default);
        foreach (var item in items)
        {
            var actual = item.Expected;
            var classification = item.Expected == "OK" ? "TRUE_OK" : "TRUE_NG";
            await datasets.AddResultAsync(new ValidationResultRecord(
                run.RunId, item.ItemId, "MEDIA", $"{suffix}/{item.ItemId}.png",
                item.Expected, actual, classification, null, true, 100, [], null, DateTimeOffset.UtcNow), default);
        }
        await datasets.CompleteRunAsync(run.RunId, "Completed", null, default);

        var from = DateTimeOffset.UtcNow.AddHours(-1);
        var to = DateTimeOffset.UtcNow.AddMinutes(5);
        await using (var connection = await db.OpenConnectionAsync())
        {
            for (var i = 0; i < 3; i++)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = """
INSERT INTO run_traces
(run_id, started_at, source, job_id, job_version, workflow_id, workflow_name, workflow_hash,
 execution_status, disposition, total_duration_ms, node_count, overlay_count, has_preview,
 node_reports_json, overlays_json)
VALUES($run, $started, 'ProductionRuntime:Station-1', $job, 1, $workflowId, 'Acceptance Workflow', $hash,
       'Complete', 'OK', 120.0, 1, 0, 0, '[]', '[]');
""";
                command.Parameters.AddWithValue("$run", $"acc-trace-{suffix}-{i}");
                command.Parameters.AddWithValue("$started", from.AddMinutes(i + 1).ToString("O"));
                command.Parameters.AddWithValue("$job", jobId);
                command.Parameters.AddWithValue("$workflowId", workflow.Id);
                command.Parameters.AddWithValue("$hash", version.WorkflowHash);
                await command.ExecuteNonQueryAsync();
            }
        }

        return new Seed(jobId, workflow, version.WorkflowHash, dataset.Dataset.Id, run.RunId, from, to, datasets);
    }

    private async Task<string> SeedStudyAsync(
        Seed seed,
        string prefix,
        string stationId,
        string jobId = "other-job")
    {
        var store = _factory.Services.GetRequiredService<MetrologyStudyStore>();
        var id = $"{prefix}-{Guid.NewGuid():N}"[..32];
        var now = DateTimeOffset.UtcNow;
        await store.CreateAsync(new MetrologyStudy(
            Id: id,
            Name: "Acceptance GRR",
            StudyType: MetrologyStudyType.GageRr,
            AcquisitionMode: MetrologyAcquisitionMode.FixedImageRepeat,
            Status: MetrologyStudyStatus.Completed,
            QualityGrade: "Pass",
            ReasonCode: "pass",
            ReferenceValue: 10,
            Tolerance: 0.1,
            LowerLimit: null,
            UpperLimit: null,
            AccuracyRequirement: 0.01,
            AccuracyClaim: "Assessed",
            SampleCount: 10,
            Samples: [],
            Equipment: new MetrologyEquipmentContext(
                StationId: stationId,
                JobId: jobId,
                RecipeVersion: 1,
                WorkflowHash: seed.WorkflowHash),
            Statistics: new MetrologyStatistics(
                SampleCount: 10,
                Mean: 10.0,
                StandardDeviation: 0.001,
                Minimum: 9.998,
                Maximum: 10.002,
                Range: 0.004,
                Unit: "mm",
                Cpk: 2.0),
            Evidence: new MetrologyEvidence(10, 10, true, "Proven", "captured"),
            Notes: null,
            CreatedBy: "tester",
            CreatedAt: now,
            CompletedAt: now), default);
        return id;
    }

    private sealed record Seed(
        string JobId,
        WorkflowDefinition Workflow,
        string WorkflowHash,
        string DatasetId,
        string ValidationRunId,
        DateTimeOffset From,
        DateTimeOffset To,
        DatasetValidationStore Datasets);
}
