using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

/// <summary>
/// Applies the unified Preprocess node contract (ports and advanced parameters) to all built-in
/// image.* nodes in the "Preprocess" category at catalog construction time.
/// </summary>
internal static class PreprocessCatalogContract
{
    private static readonly PortDescriptor[] UnifiedOutputs =
    [
        new("validMask", VisionDataType.Image, Required: false),
        new("inputBitDepth", VisionDataType.Integer),
        new("outputBitDepth", VisionDataType.Integer),
        new("inputColorSpace", VisionDataType.String),
        new("outputColorSpace", VisionDataType.String),
        new("inputFrame", VisionDataType.String),
        new("outputFrame", VisionDataType.String),
        new("qualityBefore", VisionDataType.String, Required: false),
        new("qualityAfter", VisionDataType.String, Required: false),
        new("qualityDelta", VisionDataType.String, Required: false),
        new("algorithmBackend", VisionDataType.String),
        new("diagnosticsJson", VisionDataType.String)
    ];

    private static readonly ParameterDescriptor[] UnifiedParameters =
    [
        new("inputBitDepth", "Input Bit Depth", "select", "auto", Group: "Advanced",
            Options:
            [
                new("Auto (from image)", "auto"),
                new("8-bit", "8"),
                new("10-bit", "10"),
                new("12-bit", "12"),
                new("14-bit", "14"),
                new("16-bit", "16"),
                new("32-bit float", "32f")
            ],
            Description: "Declared sensor bit depth for integer scaling or diagnostics. Auto preserves the container bit depth without implicit downscaling.")
        { Advanced = true },
        new("outputBitDepth", "Output Bit Depth", "select", "auto", Group: "Advanced",
            Options:
            [
                new("Auto (preserve input)", "auto"),
                new("8-bit", "8"),
                new("16-bit", "16"),
                new("32-bit float", "32f")
            ],
            Description: "Target output bit depth. Auto preserves native precision and avoids implicit 16-to-8 compression or float truncation.")
        { Advanced = true },
        new("inputColorSpace", "Input Color Space", "select", "auto", Group: "Advanced",
            Options:
            [
                new("Auto (from image)", "auto"),
                new("sRGB", "srgb"),
                new("Linear RGB", "linear"),
                new("Grayscale", "gray"),
                new("BGRA", "bgra")
            ],
            Description: "Input color space semantics. Auto infers from image metadata and channel count.")
        { Advanced = true },
        new("outputColorSpace", "Output Color Space", "select", "auto", Group: "Advanced",
            Options:
            [
                new("Auto (from operation)", "auto"),
                new("sRGB", "srgb"),
                new("Linear RGB", "linear"),
                new("Grayscale", "gray"),
                new("BGRA", "bgra"),
                new("HSV", "hsv"),
                new("Lab", "lab")
            ],
            Description: "Output color space semantics. Auto infers from the node operation and output channels.")
        { Advanced = true },
        new("pixelBudget", "Pixel Budget", "number", 64000000, 1000, 500000000, 1000, Group: "Advanced",
            Description: "Hard pixel memory budget checked before allocating processing buffers. Exceeding it fails deterministically with pixelBudgetExceeded.")
        { Integer = true, Advanced = true },
        new("reportQualityDelta", "Report Quality Delta", "boolean", false, Group: "Diagnostics",
            Description: "When enabled, measures qualityBefore, qualityAfter, and qualityDelta snapshots in diagnosticsJson.")
        { Advanced = true },
        new("nonFinitePolicy", "Non-Finite Pixel Policy", "select", "report", Group: "Advanced",
            Options:
            [
                new("Report count", "report"),
                new("Fail on NaN/Inf", "fail"),
                new("Replace with 0", "zero")
            ],
            Description: "How floating-point NaN and Infinity pixels are handled: report in diagnostics, fail deterministically, or sanitize to 0.")
        { Advanced = true }
    ];

    public static NodeCatalogItem Apply(NodeCatalogItem item)
    {
        if (!string.Equals(item.Category, "Preprocess", StringComparison.OrdinalIgnoreCase))
            return item;
        if (!item.Type.StartsWith("image.", StringComparison.OrdinalIgnoreCase)
            || item.Type.Equals("image.acquire", StringComparison.OrdinalIgnoreCase))
            return item;

        var existingOutputs = item.Outputs.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var addedOutputs = UnifiedOutputs.Where(p => !existingOutputs.Contains(p.Name)).ToArray();

        // Keep control port 'next' as the last output port if present.
        IReadOnlyList<PortDescriptor> outputs = item.Outputs;
        if (addedOutputs.Length > 0)
        {
            var nonControl = item.Outputs.Where(p => p.DataType != VisionDataType.Control).ToList();
            var control = item.Outputs.Where(p => p.DataType == VisionDataType.Control).ToList();
            nonControl.AddRange(addedOutputs);
            nonControl.AddRange(control);
            outputs = nonControl.ToArray();
        }

        var existingParams = item.Parameters.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var addedParams = UnifiedParameters.Where(p => !existingParams.Contains(p.Name)).ToArray();
        var parameters = addedParams.Length == 0
            ? item.Parameters
            : [.. item.Parameters, .. addedParams];

        return item with { Outputs = outputs, Parameters = parameters };
    }
}
