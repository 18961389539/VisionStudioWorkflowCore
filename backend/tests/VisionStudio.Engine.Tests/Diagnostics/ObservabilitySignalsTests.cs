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

    [Fact]
    public void RecordExtendedSignals_TracksCameraQueueTimeoutTraceFailureFalseNegativeAndAi()
    {
        var before = ObservabilitySignals.Snapshot();
        var runId = "obs-wf-" + Guid.NewGuid().ToString("N");
        ObservabilitySignals.RecordWorkflow(runId, "OK", "Complete", "TestSource", 42.5);
        ObservabilitySignals.RecordCameraAcquisition("cam-obs-test", 8.25, success: true);
        ObservabilitySignals.RecordQueueWait("test-queue", 3.5, 2);
        ObservabilitySignals.RecordDeviceTimeout("dev-obs-test", "modbus");
        ObservabilitySignals.RecordTraceWriteFailure("test-trace");
        ObservabilitySignals.RecordDispositionReview("OK", "NG");
        ObservabilitySignals.RecordFalseNegative(2);
        ObservabilitySignals.RecordAiOperation("diagnose-node", "local-rules", 15.0, success: true, detail: "ok");

        var after = ObservabilitySignals.Snapshot();
        Assert.Equal(42.5, after.WorkflowLastDurationMs!["TestSource"]);
        Assert.Equal(8.25, after.CameraAcquisitionLastDurationMs!["cam-obs-test"]);
        Assert.True(after.CameraAcquisitionCounts!["cam-obs-test"] >= 1);
        Assert.Equal(3.5, after.QueueLastWaitMs!["test-queue"]);
        Assert.Equal(2, after.QueueDepths!["test-queue"]);
        Assert.True(after.DeviceTimeouts!["dev-obs-test|modbus"] >= 1);
        Assert.True(after.TraceWriteFailures!["test-trace"] >= 1);
        Assert.Equal(before.FalseNegatives + 3, after.FalseNegatives);
        Assert.True(after.AiOperations!["diagnose-node|local-rules|ok"] >= 1);
        Assert.Equal(15.0, after.AiOperationLastDurationMs!["diagnose-node"]);
        Assert.NotEmpty(after.RecentAiOperations!);
    }
}
