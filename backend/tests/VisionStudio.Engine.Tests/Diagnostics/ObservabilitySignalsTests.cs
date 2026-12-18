using VisionStudio.Engine;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Diagnostics;

namespace VisionStudio.Engine.Tests.Diagnostics;

public sealed class ObservabilitySignalsTests
{
    [Fact]
    public void ResolveBackend_UsesDeclaredContractThenTypePrefix()
    {
        Assert.Equal("opencv", NodeContractCatalog.ResolveBackend("measure.caliper"));
        Assert.Equal("onnxruntime", NodeContractCatalog.ResolveBackend("inference.custom-detector"));
        Assert.Equal("managed", NodeContractCatalog.ResolveBackend("flow.branch"));
        Assert.Equal("unspecified", NodeContractCatalog.ResolveBackend(null));
    }

    [Fact]
    public void RecordNode_CountsDurationFailureAndBackend()
    {
        const string nodeType = "test.observability.duration";
        ObservabilitySignals.RecordNode(nodeType, 12.5, failed: false, timedOut: false);
        ObservabilitySignals.RecordNode(nodeType, 40, failed: true, timedOut: true);

        var snapshot = ObservabilitySignals.Snapshot();
        Assert.True(snapshot.NodeExecutions[nodeType] >= 2);
        Assert.True(snapshot.NodeFailures[nodeType] >= 1);
        Assert.Equal(40, snapshot.NodeLastDurationMs[nodeType]);
        Assert.True(snapshot.AlgorithmBackends["managed"] >= 2);
    }

    [Fact]
    public void RecordWorkflow_CountsOncePerRunAndTracksReview()
    {
        var runId = "obs-run-" + Guid.NewGuid().ToString("N");
        var before = ObservabilitySignals.Snapshot();
        var beforeWorkflows = before.Workflows.GetValueOrDefault("REVIEW|Complete|Production");
        ObservabilitySignals.RecordWorkflow(runId, "REVIEW", "Complete", "Production");
        ObservabilitySignals.RecordWorkflow(runId, "REVIEW", "Complete", "Production");

        var snapshot = ObservabilitySignals.Snapshot();
        Assert.Equal(beforeWorkflows + 1, snapshot.Workflows["REVIEW|Complete|Production"]);
        Assert.Equal(before.ManualReviews + 1, snapshot.ManualReviews);
    }

    [Fact]
    public void RecordDispositionReview_CountsFalsePositiveAndManualReview()
    {
        var beforeFalse = ObservabilitySignals.Snapshot().FalsePositives;
        var beforeReview = ObservabilitySignals.Snapshot().ManualReviews;
        ObservabilitySignals.RecordDispositionReview("NG", "OK");
        ObservabilitySignals.RecordDispositionReview("OK", "REVIEW");
        ObservabilitySignals.RecordDispositionReview("REVIEW", "REVIEW");

        var snapshot = ObservabilitySignals.Snapshot();
        Assert.Equal(beforeFalse + 1, snapshot.FalsePositives);
        Assert.Equal(beforeReview + 1, snapshot.ManualReviews);
    }

    [Fact]
    public async Task PlcRoundTrip_IsVisibleOnTheSignalSnapshot()
    {
        var device = "obs-plc-" + Guid.NewGuid().ToString("N");
        var counter = new ProtocolDiagnosticsCounter(device, "modbus-test");
        await counter.TrackAsync(() => Task.CompletedTask);

        var snapshot = ObservabilitySignals.Snapshot();
        Assert.Contains(snapshot.PlcTransactions.Keys, key => key.StartsWith(device + "|modbus-test|ok", StringComparison.Ordinal));
    }

    [Fact]
    public void RecordRecipePublish_SeparatesPublishAndRollback()
    {
        ObservabilitySignals.RecordRecipePublish("Publish");
        ObservabilitySignals.RecordRecipePublish("Rollback");
        var snapshot = ObservabilitySignals.Snapshot();
        Assert.True(snapshot.RecipePublishes["Publish"] >= 1);
        Assert.True(snapshot.RecipePublishes["Rollback"] >= 1);
    }
}
