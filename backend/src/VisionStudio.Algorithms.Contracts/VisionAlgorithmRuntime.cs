using System.Runtime.InteropServices;

namespace VisionStudio.Algorithms;

public sealed record VisionAlgorithmDiagnostics(
    string TraditionalBackend,
    string NativeVersion,
    string InferenceBackend,
    string InferenceVersion);

internal sealed record AlgorithmBackendRule(
    string Pattern,
    string? DefaultBackend = null,
    string? DomainKey = null,
    string? DomainValue = null,
    bool DomainFollowsBackend = false)
{
    public bool Matches(string type) => Pattern.EndsWith('.')
        ? type.StartsWith(Pattern, StringComparison.OrdinalIgnoreCase)
        : type.Equals(Pattern, StringComparison.OrdinalIgnoreCase);
}

public static class VisionAlgorithmRuntime
{
    public static bool SupportsJLVision => OperatingSystem.IsWindows() &&
        RuntimeInformation.ProcessArchitecture == Architecture.X64;

    public static VisionAlgorithmDiagnostics Initialize()
    {
        var registry = AlgorithmPackageRegistry.Default;
        registry.DiscoverBuiltInAndExternal();

        var inferenceBackend = "ONNX Runtime";
        var inferenceVersion = registry.TryGetBackend<IOnnxInferenceBackend>(AlgorithmPackageIds.Onnx, out var onnx)
            ? onnx!.GetVersionString()
            : "unavailable";

        if (SupportsJLVision && registry.TryGetBackend<IJlVisionRuntimeBackend>(AlgorithmPackageIds.JlVision, out var jl))
        {
            return new VisionAlgorithmDiagnostics("JLVision", jl!.GetSystemVersion(), inferenceBackend, inferenceVersion);
        }

        if (registry.TryGetBackend<IOpenCvAlgorithmBackend>(AlgorithmPackageIds.OpenCv, out var cv))
        {
            return new VisionAlgorithmDiagnostics("OpenCV", cv!.GetVersionString(), inferenceBackend, inferenceVersion);
        }

        return new VisionAlgorithmDiagnostics("Unavailable", "unavailable", inferenceBackend, inferenceVersion);
    }

    public static void ClearModelCache()
    {
        AlgorithmModelCache.Clear();
        if (SupportsJLVision &&
            AlgorithmPackageRegistry.Default.TryGetBackend<IJlVisionRuntimeBackend>(AlgorithmPackageIds.JlVision, out var jl))
        {
            jl!.ClearModelCache();
        }
    }

    /// <summary>Determines which algorithm package ID (if any) a node type requires.</summary>
    public static string? RequiredPackageForNode(string? type)
    {
        if (string.IsNullOrWhiteSpace(type)) return null;
        if (type.StartsWith("jlvision.", StringComparison.OrdinalIgnoreCase))
            return AlgorithmPackageIds.JlVision;
        if (type.StartsWith("inference.", StringComparison.OrdinalIgnoreCase))
            return AlgorithmPackageIds.Onnx;
        if (type.Equals("recognition.ocr", StringComparison.OrdinalIgnoreCase))
            return AlgorithmPackageIds.Ocr;
        if (type.Equals("calibration.handEye3D", StringComparison.OrdinalIgnoreCase) ||
            type.Equals("calibration.dualCameraExtrinsics", StringComparison.OrdinalIgnoreCase))
            return AlgorithmPackageIds.ThreeD;
        return null;
    }

    private static readonly AlgorithmBackendRule[] Rules =
    [
        // ---- 有域标签的类型：缺省后端 + 域键 ----
        new("inference.", "onnx", NodeSummaryKeys.InferenceBackend),
        new("recognition.barcode", "zxing", NodeSummaryKeys.RecognitionBackend),
        new("recognition.ocr", "tesseract", NodeSummaryKeys.RecognitionBackend),
        new("recognition.aruco", "opencv", NodeSummaryKeys.RecognitionBackend),
        new("script.csharp", "roslyn", NodeSummaryKeys.ScriptBackend, "csharp"),
        new("calibration.charuco", "opencv", NodeSummaryKeys.CalibrationBackend),
        new("calibration.handEye3D", "opencv", NodeSummaryKeys.CalibrationBackend),
        new("calibration.dualCameraExtrinsics", "opencv", NodeSummaryKeys.CalibrationBackend),
        new("calibration.handEye2D", "managed", NodeSummaryKeys.CalibrationBackend),
        new("match.feature", "opencv", NodeSummaryKeys.MatchingBackend, null, DomainFollowsBackend: true),
        new("match.", "jlvision", NodeSummaryKeys.MatchingBackend, null, DomainFollowsBackend: true),

        // ---- 只有 algorithmBackend、没有域标签 ----
        new("color.classify", "opencv"),
        new("image.denoise", "opencv"),
        new("image.stitch", "opencv"),
        new("surface.photometricStereo", "opencv"),
        new("defect.referenceCompare", "hybrid"),

        // JLVision 传统算子（精确登记）
        new("measure.grayHistogram", "jlvision"),
        new("measure.caliperWidth", "jlvision"),
        new("measure.caliperArray", "jlvision"),
        new("measure.contourThickness", "jlvision"),
        new("measure.metrology", "jlvision"),
        new("measure.metrologyModel", "managed"),
        new("measure.roundness", "jlvision"),
        new("measure.straightness", "jlvision"),
        new("measure.contourDeviation", "jlvision"),
        new("measure.regionIntensity", "jlvision"),
        new("measure.colorDifference", "jlvision"),
        new("measure.blob", "jlvision"),
        new("measure.blobs", "jlvision"),
        new("measure.caliper", "jlvision"),
        new("measure.caliperLine", "jlvision"),
        new("measure.caliperCircle", "jlvision"),
        new("measure.fitLine", "jlvision"),
        new("measure.fitCircle", "jlvision"),
        new("measure.fitEllipse", "jlvision"),
        new("measure.rotatedRect", "jlvision"),
        new("calibration.detectBoard", "jlvision"),
        new("jlvision.imageOp", "jlvision"),
        new("jlvision.regionOp", "jlvision"),
        new("jlvision.regionFeature", "jlvision"),
        new("jlvision.geometry", "jlvision"),
        new("jlvision.matrixOp", "jlvision"),
        new("jlvision.homMat", "jlvision"),
        new("jlvision.contourOp", "jlvision"),
        new("jlvision.threshold", "jlvision"),
        new("jlvision.contourFeature", "jlvision"),
        new("jlvision.measure1d", "jlvision"),

        // 按前缀归属 JLVision 的算子族
        new("defect.", "jlvision"),
        new("region.", "jlvision"),
        new("contour.", "jlvision"),
        new("feature.", "jlvision"),

        // 图像处理的例外必须排在前缀之前：采集与合成图没有算法后端。
        new("image.acquire"),
        new("image.synthetic"),
        new("image.", "jlvision"),
    ];

    internal static AlgorithmBackendRule? Match(string? type)
    {
        if (string.IsNullOrWhiteSpace(type)) return null;
        foreach (var rule in Rules)
            if (rule.Matches(type)) return rule;
        return null;
    }

    internal static string? BackendFor(string type) => Match(type)?.DefaultBackend;

    internal static IReadOnlyDictionary<string, object?> EnsureDomainBackendLabels(string type, IReadOnlyDictionary<string, object?> summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        if (Match(type) is not { DomainKey: { } domainKey } rule) return summary;
        if (summary.ContainsKey(domainKey)) return summary;

        var domainValue = rule.DomainFollowsBackend
            ? MatchingBackendOf(summary)
            : rule.DomainValue ?? rule.DefaultBackend;
        if (domainValue is null) return summary;

        return new Dictionary<string, object?>(summary) { [domainKey] = domainValue };
    }

    private static string MatchingBackendOf(IReadOnlyDictionary<string, object?> summary)
    {
        if (summary.TryGetValue(NodeSummaryKeys.AlgorithmBackend, out var raw) && raw is string backend)
        {
            if (backend.Equals("managed", StringComparison.OrdinalIgnoreCase)) return "managed";
            if (backend.Equals("opencv", StringComparison.OrdinalIgnoreCase)) return "opencv";
        }
        return "jlvision";
    }
}
