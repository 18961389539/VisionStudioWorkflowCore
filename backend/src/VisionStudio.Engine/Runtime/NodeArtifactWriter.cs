using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Runtime;

/// <summary>
/// Persists node outputs, overlays, captured images, and backend/diagnostic summary metadata.
/// </summary>
public sealed class NodeArtifactWriter
{
    internal IReadOnlyDictionary<string, object?> RecordExecutionArtifacts(
        VisionWorkflowData data,
        NodeDefinition node,
        (long Sequence, double StartOffsetMs) observation,
        NodeExecutorResult result,
        CaliperCircleDiagnostic? caliperDiagnostic,
        CaliperEdgeDiagnostic? caliperEdgeDiagnostic)
    {
        data.OutputsByNode[node.Id] = result.Outputs;
        data.RecordNodeExecution(node.Id);
        data.TrackOutputs(node.Id, result.Outputs);
        data.AddOverlays(node.Id, result.Overlays);
        if (data.CaptureNodeImages) data.CaptureNodeImage(node.Id, result.Outputs);

        // Prefer the executor's own algorithmBackend (e.g. managed chamfer, opencv fisheye, hybrid).
        // Only fill from BackendFor when the node left it unset. Also stamp domain backend keys when missing.
        var reportSummary = result.Summary;
        if (!reportSummary.ContainsKey(NodeSummaryKeys.AlgorithmBackend) &&
            VisionAlgorithmRuntime.BackendFor(node.Type) is { } algorithmBackend)
        {
            reportSummary = new Dictionary<string, object?>(reportSummary)
            {
                [NodeSummaryKeys.AlgorithmBackend] = algorithmBackend
            };
        }
        reportSummary = VisionAlgorithmRuntime.EnsureDomainBackendLabels(node.Type, reportSummary);

        if (caliperDiagnostic is not null)
        {
            reportSummary = new Dictionary<string, object?>(reportSummary)
            {
                [NodeSummaryKeys.CaliperDiagnosticsAvailable] = data.CaptureCaliperDiagnostic(node.Id, observation.Sequence, caliperDiagnostic)
            };
        }
        if (caliperEdgeDiagnostic is not null)
        {
            reportSummary = new Dictionary<string, object?>(reportSummary)
            {
                [NodeSummaryKeys.CaliperEdgeDiagnosticsAvailable] = data.CaptureCaliperEdgeDiagnostic(node.Id, observation.Sequence, caliperEdgeDiagnostic)
            };
        }

        return reportSummary;
    }
}
