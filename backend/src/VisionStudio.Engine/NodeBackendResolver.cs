using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

/// <summary>
/// Resolves algorithm backend classifications and platform variance declarations for node types.
/// </summary>
internal static class NodeBackendResolver
{
    internal static readonly NodePlatformVarianceDeclaration OpenCvNumericVariance = new(
        HasVariance: true,
        Summary: "Windows (IPP/MSVC) vs Linux (GCC/libm) OpenCV floating-point rounding may differ within subpixel tolerance.",
        MaxToleranceDelta: 1e-4);

    internal static readonly NodePlatformVarianceDeclaration JlVisionFallbackVariance = new(
        HasVariance: true,
        Summary: "Windows executes native JLVisionCore; Linux uses Linux native library or OpenCV/managed fallback.",
        MaxToleranceDelta: 5e-2);

    internal static readonly NodePlatformVarianceDeclaration HybridVariance = new(
        HasVariance: true,
        Summary: "Hybrid node combines JLVision/OpenCV or managed paths across Windows and Linux.",
        MaxToleranceDelta: 5e-2);

    internal static readonly NodePlatformVarianceDeclaration OnnxVariance = new(
        HasVariance: true,
        Summary: "ONNX Runtime execution provider and accumulation order may differ between Windows and Linux.",
        MaxToleranceDelta: 1e-3);

    internal static readonly NodePlatformVarianceDeclaration HardwareSdkVariance = new(
        HasVariance: true,
        Summary: "Vendor driver SDK and OS transport stack differ between Windows and Linux.");

    public static string ResolveBackend(string? nodeType)
    {
        if (string.IsNullOrWhiteSpace(nodeType)) return "unspecified";
        if (NodeContractRegistry.Declarations.TryGetValue(nodeType, out var declared)
            && !string.IsNullOrWhiteSpace(declared.AlgorithmBackend))
            return declared.AlgorithmBackend;
        return InferBackend(nodeType);
    }

    public static string InferBackend(string type)
    {
        if (type.StartsWith("jlvision.", StringComparison.OrdinalIgnoreCase)) return "jlvision";
        if (type.StartsWith("inference.", StringComparison.OrdinalIgnoreCase)) return "onnxruntime";
        if (type.StartsWith("flow.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("value.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("text.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("json.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("string.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("collection.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("module.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("script.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("output.", StringComparison.OrdinalIgnoreCase))
            return "managed";
        if (type.StartsWith("camera.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("device.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("robot.", StringComparison.OrdinalIgnoreCase))
            return "sdk";
        if (type.Equals("image.acquire", StringComparison.OrdinalIgnoreCase)) return "sdk";
        if (type.StartsWith("measure.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("image.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("match.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("calibration.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("defect.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("feature.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("contour.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("region.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("recognition.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("geometry.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("roi.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("alignment.", StringComparison.OrdinalIgnoreCase))
            return "opencv";
        return "managed";
    }

    public static NodePlatformVarianceDeclaration? InferPlatformVariance(NodeCatalogItem item, string backend)
    {
        var nodeType = item.Type;
        return backend switch
        {
            "opencv" => ResolveOpenCvVariance(nodeType),
            "jlvision" => ResolveJlVisionVariance(nodeType),
            "hybrid" => ResolveHybridVariance(nodeType),
            _ => ResolveDefaultVariance(nodeType, backend)
        };
    }

    private static NodePlatformVarianceDeclaration ResolveOpenCvVariance(string? nodeType) =>
        OpenCvNumericVariance;

    private static NodePlatformVarianceDeclaration ResolveJlVisionVariance(string? nodeType) =>
        JlVisionFallbackVariance;

    private static NodePlatformVarianceDeclaration ResolveHybridVariance(string? nodeType) =>
        HybridVariance;

    private static NodePlatformVarianceDeclaration? ResolveDefaultVariance(string? nodeType, string backend) =>
        backend switch
        {
            "onnxruntime" => OnnxVariance,
            "sdk" => HardwareSdkVariance,
            _ => null
        };
}
