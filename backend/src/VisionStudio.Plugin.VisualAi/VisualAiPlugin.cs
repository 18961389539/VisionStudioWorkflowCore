using VisionStudio.Abstractions;

namespace VisionStudio.Plugin.VisualAi;

/// <summary>
/// Out-of-process Visual AI plugin (experimental). Runs in the host's plugin worker process
/// so ONNX Runtime and OpenCvSharp dependencies remain isolated from the host.
/// </summary>
public sealed class VisualAiPlugin : IVisionPluginV2
{
    public VisionPluginDescriptor Descriptor => new(
        "visionstudio.visualai",
        "Visual AI Inspection",
        "1.0.0",
        "Experimental visual AI tools: ONNX anomaly detection and privacy-guarded VLM semantic review.");

    public VisionPluginCompatibility Compatibility => VisionPluginCompatibility.Current;

    public IEnumerable<VisionPluginNode> CreateNodes()
    {
        yield return VisionPluginNode.PerNode<AnomalyDetectionTool>(
                AnomalyDetectionTool.ToolDescriptor,
                VisionExecutorConcurrency.ThreadSafe)
            .WithToolIdentity(
                version: "1.0.0",
                vendor: "VisionStudio",
                documentationUrl: null,
                experimental: true);

        yield return VisionPluginNode.PerNode<VlmSemanticReviewTool>(
                VlmSemanticReviewTool.ToolDescriptor,
                VisionExecutorConcurrency.ThreadSafe)
            .WithToolIdentity(
                version: "1.0.0",
                vendor: "VisionStudio",
                documentationUrl: null,
                experimental: true);
    }
}
