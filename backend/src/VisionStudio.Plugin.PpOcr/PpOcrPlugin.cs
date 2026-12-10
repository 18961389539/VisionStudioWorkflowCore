using VisionStudio.Abstractions;

namespace VisionStudio.Plugin.PpOcr;

/// <summary>
/// PP-OCRv3 mobile text recognition plugin. Runs in the host's plugin worker process, so the
/// ONNX Runtime and OpenCvSharp versions are private to this package and never collide with
/// the host. The engine is cached per node instance (PerNode) because each node may point at
/// a different model directory or thread budget.
/// </summary>
public sealed class PpOcrPlugin : IVisionPluginV2
{
    public VisionPluginDescriptor Descriptor => new(
        "visionstudio.ppocr",
        "PP-OCR Text Recognition",
        "1.0.0",
        "PaddleOCR PP-OCRv3 mobile detection + recognition on ONNX Runtime (CPU).");

    public VisionPluginCompatibility Compatibility => VisionPluginCompatibility.Current;

    public IEnumerable<VisionPluginNode> CreateNodes()
    {
        yield return VisionPluginNode.PerNode<PpOcrTool>(
                PpOcrTool.ToolDescriptor,
                VisionExecutorConcurrency.ThreadSafe)
            .WithToolIdentity(
                version: "1.0.0",
                vendor: "VisionStudio",
                documentationUrl: "PLUGIN_PPOCR.md",
                experimental: false);
    }
}
