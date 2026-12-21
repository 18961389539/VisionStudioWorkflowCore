namespace VisionStudio.Engine;

public static class ColorTextCatalog
{
    private static readonly PortDescriptor Exec = new("exec", VisionDataType.Control);
    private static readonly PortDescriptor Next = new("next", VisionDataType.Control);
    private static readonly PortDescriptor Image = new("image", VisionDataType.Image);
    private static readonly PortDescriptor Region = new("region", VisionDataType.Region);
    private static readonly PortDescriptor[] ScopedImage = [Exec, new("image", VisionDataType.Image, Required: false), new("domainImage", VisionDataType.DomainImage, Required: false), new("region", VisionDataType.Region, Required: false)];
    private static readonly ParameterDescriptor Space = new("space", "Color Space", "select", "hsv",
        Options:
        [
            new("HSV (degrees, 0-1, 0-1)", "hsv"),
            new("sRGB (0-1)", "rgb"),
            new("BGR (0-1)", "bgr"),
            new("HLS (degrees, 0-1, 0-1)", "hls"),
            new("CIELAB", "lab"),
            new("CIELUV", "luv"),
            new("YUV", "yuv"),
            new("Grayscale (0-1)", "gray")
        ],
        Description: "Target color space for conversion: rgb, bgr, hsv, hls, lab, luv, yuv, or gray.");
    public static IReadOnlyList<NodeCatalogItem> Items { get; } =
    [
        new("image.colorConvert", "Convert Color Space", "Preprocess", [Exec, Image],
            [new("channel1", VisionDataType.Image), new("channel2", VisionDataType.Image, Required: false), new("channel3", VisionDataType.Image, Required: false),
             new("channelNames", VisionDataType.String), new("colorSpace", VisionDataType.String),
             new("colorRangeMode", VisionDataType.String), new("whitePoint", VisionDataType.String),
             new("diagnostics", VisionDataType.String), Next], [Space,
                new("channelOrder", "Channel Order", "select", "bgr", Group: "Format",
                    Options: [new("BGR", "bgr"), new("RGB", "rgb"), new("BGRA", "bgra"), new("RGBA", "rgba")],
                    Description: "Assumed channel order for multi-channel inputs."),
                new("whitePoint", "White Point", "select", "D65", Group: "Advanced",
                    Options: [new("D65 (sRGB standard)", "D65"), new("D50 (ICC profile)", "D50")],
                    Description: "Reference illuminant white point for Lab/Luv conversions.")
                { Advanced = true },
                new("floatScale", "Float Input Scale (0=auto)", "number", 0, 0, 1000000, 0.001, Group: "Advanced",
                    Description: "Scale factor applied to 32-bit float inputs to normalize to 0..1 (0 uses 1.0 when inputBitDepth=32f).")
                { Advanced = true },
                new("emptyPolicy", "Empty Policy", "text", "empty", Group: "Failure", Description: "Read by the executor; exposed for tuning and traceability."),
                new("inputColorSpace", "Input Color Space", "text", "srgb", Group: "Input", Description: "Read by the executor; exposed for tuning and traceability."),
                new("max1", "Max1", "number", 360, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("max2", "Max2", "number", 1, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("max3", "Max3", "number", 1, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("min1", "Min1", "number", 0, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("min2", "Min2", "number", 0, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("min3", "Min3", "number", .5, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),],
            "Convert 8-bit, 16-bit, or explicitly scaled 32-bit float BGR/RGB/BGRA/RGBA/gray images into owned float32 channel images across RGB, BGR, HSV, HLS, Lab, Luv, YUV, or Gray with explicit white point and color range semantics.", "builtin"),
        new("measure.colorDifference", "Color Difference (Delta E)", "Measurement", [.. ScopedImage, new("reference", VisionDataType.Image, Required: false), new("registrationTransform", VisionDataType.Transform2D, Required: false)],
            [new("found", VisionDataType.Boolean), new("alignmentValid", VisionDataType.Boolean), new("area", VisionDataType.Double, Required: false), Image, new("domainImage", VisionDataType.DomainImage, Required: false), new("region", VisionDataType.Region, Required: false),
             new("differenceRegion", VisionDataType.Region), new("differenceArea", VisionDataType.Double),
             new("defectRegion", VisionDataType.Region, Required: false), new("defectArea", VisionDataType.Double, Required: false),
             new("thresholdEnabled", VisionDataType.Boolean), new("deltaEThreshold", VisionDataType.Double),
             new("withinTolerance", VisionDataType.Boolean), new("evaluationState", VisionDataType.String), new("reason", VisionDataType.String),
             new("metric", VisionDataType.String), new("whitePoint", VisionDataType.String), new("observer", VisionDataType.String),
             new("srgbConversion", VisionDataType.String), new("referenceSource", VisionDataType.String),
             new("p50DeltaE", VisionDataType.Double), new("p90DeltaE", VisionDataType.Double),
             new("p95DeltaE", VisionDataType.Double), new("p99DeltaE", VisionDataType.Double),
             new("deltaE", VisionDataType.Double, Required: false), new("maxDeltaE", VisionDataType.Double, Required: false), new("stdDev", VisionDataType.Double, Required: false), new("diagnostics", VisionDataType.String), Next
                ,new("allZeroDifference", VisionDataType.Boolean, Required: false),
                new("differenceState", VisionDataType.String, Required: false),
                new("histogramSampleCount", VisionDataType.Integer, Required: false),
                new("nonFiniteSampleCount", VisionDataType.Integer, Required: false),
                new("percentileDefinition", VisionDataType.String, Required: false),
                new("percentileOverflowSaturatedCount", VisionDataType.Integer, Required: false),],
            [new("metric", "Delta E Metric", "select", "CIE76", Group: "Color", Options: [new("CIE76 (Lab Euclidean, legacy)", "CIE76"), new("CIEDE2000 (perceptual)", "CIEDE2000")],
                Description: "Color-difference formula. CIE76 keeps the legacy per-pixel Lab Euclidean distance; CIEDE2000 applies perceptual weighting (kL=kC=kH=1) to the same D65 Lab pairs."),
                new("referenceRed", "Reference Red (0-255)", "number", 255, 0, 255, 1, Description: "Constant reference sRGB red channel (integer 0..255) used when no reference image is connected."), new("referenceGreen", "Reference Green (0-255)", "number", 255, 0, 255, 1, Description: "Constant reference sRGB green channel (integer 0..255) used when no reference image is connected."), new("referenceBlue", "Reference Blue (0-255)", "number", 255, 0, 255, 1, Description: "Constant reference sRGB blue channel (integer 0..255) used when no reference image is connected."),
                new("referenceRegistered", "Reference Registered", "boolean", false, Description: "Explicit attestation that the reference image is registered to the current image coordinate frame. The attestation alone is not evidence: registration also needs either matching declared coordinate frames or a wired registrationTransform homography; otherwise the run is rejected with reason=registration-evidence-required."),
                new("registrationResidualPx", "Registration Residual", "number", 0, 0, 1000000, .001, Unit: "px", Description: "Measured reference-to-current registration residual; must not exceed maxRegistrationResidualPx."),
                new("maxRegistrationResidualPx", "Max Registration Residual", "number", .5, 0, 1000000, .001, Unit: "px", Description: "Maximum accepted registration residual for a reference image."),
                new("deltaEThreshold", "Delta E Threshold (0=off)", "number", 0, 0, 1000, .1, Group: "Quality", Description: "Defect threshold. 0 keeps the legacy full-difference region; > 0 splits the result into differenceRegion (every nonzero delta) and defectRegion (>= threshold), and withinTolerance means no pixel exceeds it.")],
            "Pixelwise Delta E in sRGB/D65 Lab with D65 white point and 2-degree observer. metric selects CIE76 (legacy Lab Euclidean distance) or CIEDE2000 (perceptual weighting, kL=kC=kH=1); the constant reference color or reference image is converted through the same sRGB EOTF -> linear RGB -> XYZ(D65) -> CIELAB path, reported by srgbConversion/referenceSource. A reference image must be explicitly registered, carry a residual within the configured gate, and have real registration evidence: either matching declared coordinate frames (registrationEvidence=same-coordinate-frame) or a wired registrationTransform homography (registrationEvidence=transform-evidence) that is actually applied to warp the reference into the current frame - a bare referenceRegistered attestation with hand-filled residual is not evidence and is rejected with reason=registration-evidence-required. Wire: aligned same-size reference image or a constant sRGB color; optional domain. deltaE is the mean of per-pixel distances, not the distance between mean colors. With deltaEThreshold the node separates the full difference region from the above-threshold defect region: region/area follow the active gate (defect when the threshold is on), while differenceRegion/differenceArea always describe the complete difference and defectRegion/defectArea the exceedance. p50/p90/p95/p99 delta E and clippedDeltaECount make the distribution auditable, so a tiny number of bad pixels cannot hide behind a mean. Empty regions omit scalars. For patch consistency, not semantic segmentation.", "builtin"),
        new("image.contrastNormalize", "Normalize Contrast", "Preprocess", [Exec, Image, new("roi", VisionDataType.Roi, Required: false), new("mask", VisionDataType.Image, Required: false)],
            [Image, new("inputMin", VisionDataType.Double), new("inputMax", VisionDataType.Double), new("scaleUsed", VisionDataType.Double), new("offsetUsed", VisionDataType.Double),
             new("saturatedPixelCount", VisionDataType.Integer), new("clippedRatio", VisionDataType.Double),
             new("dynamicRangeBefore", VisionDataType.Double), new("dynamicRangeAfter", VisionDataType.Double), new("dynamicRangeRatio", VisionDataType.Double),
             new("meanIntensity", VisionDataType.Double), new("diagnostics", VisionDataType.String), new("warningCount", VisionDataType.Integer), Next],
            [new("tailPercent", "Histogram Tail Percent", "number", 0, 0, 20, .1, Description: "Percentile tails to ignore when estimating input min/max (0 = use absolute min/max)."),
             new("outputMin", "Output Gray Minimum", "number", 0, 0, 65535, 1, Description: "Lower bound of the stretched output (0..255 for 8-bit). Must be <= outputMax."),
             new("outputMax", "Output Gray Maximum", "number", 255, 0, 65535, 1, Description: "Upper bound of the stretched output (0..255 for 8-bit)."),
                new("emptyPolicy", "Uniform Image Policy", "select", "passthrough", Options: [new("Passthrough", "passthrough"), new("Fail", "fail")], Description: "Behavior when the image has zero contrast."),
                new("method", "Normalization Method", "select", "auto", Group: "Advanced",
                    Options:
                    [
                        new("Auto (Min-Max / Percentile)", "auto"),
                        new("Min-Max Stretch", "minmax"),
                        new("Percentile Stretch", "percentile"),
                        new("Standard Deviation (Z-Score)", "zscore")
                    ],
                    Description: "Contrast normalization method: minmax, percentile (uses tailPercent), or zscore (standard deviation normalization).")
                { Advanced = true },
                new("referenceMode", "Reference Mode", "select", "auto", Group: "Advanced",
                    Options:
                    [
                        new("Auto (per-frame estimate)", "auto"),
                        new("Fixed Reference Range", "fixed"),
                        new("Locked Production Parameters", "locked")
                    ],
                    Description: "auto estimates bounds per frame; fixed/locked applies lockedMin/lockedMax (or lockedMean/lockedStd) to eliminate frame-to-frame drift in production.")
                { Advanced = true },
                new("lockedMin", "Locked Reference Min", "number", 0, -1000000, 1000000, 1, Group: "Advanced",
                    Description: "Fixed/locked input minimum for minmax/percentile normalization.")
                { Advanced = true },
                new("lockedMax", "Locked Reference Max", "number", 255, -1000000, 1000000, 1, Group: "Advanced",
                    Description: "Fixed/locked input maximum for minmax/percentile normalization.")
                { Advanced = true },
                new("lockedMean", "Locked Reference Mean", "number", 128, -1000000, 1000000, 1, Group: "Advanced",
                    Description: "Fixed/locked input mean for zscore normalization.")
                { Advanced = true },
                new("lockedStd", "Locked Reference Std", "number", 32, 0.0001, 1000000, 0.1, Group: "Advanced",
                    Description: "Fixed/locked input standard deviation for zscore normalization.")
                { Advanced = true },
                new("zscoreSigma", "Z-Score Half-Range Sigma", "number", 3.0, 0.5, 10.0, 0.1, Group: "Advanced",
                    Description: "Number of standard deviations mapped to half the output range in zscore mode.")
                { Advanced = true },
                new("channelMode", "Channel Mode", "select", "gray", Group: "Advanced",
                    Options:
                    [
                        new("Grayscale (collapse color)", "gray"),
                        new("Per-Channel (preserve color)", "perChannel"),
                        new("Luminance only (Lab L*)", "luminance")
                    ],
                    Description: "How multi-channel inputs are normalized: collapse to grayscale, normalize each channel independently, or normalize Lab luminance.")
                { Advanced = true },
                new("ignoreZeroBackground", "Ignore Zero Background", "boolean", false, Group: "Advanced",
                    Description: "Exclude zero-valued background pixels when estimating normalization statistics.")
                { Advanced = true },
                new("reportQualityDelta", "Report Quality Delta", "boolean", false, Group: "Diagnostics",
                    Description: "When on, records before/after brightness, contrast, sharpness, noise sigma and saturation delta in the diagnostics. Costs roughly two qualityMetrics runs."),
                new("maxPixels", "Max Pixels", "number", 64000000, 1000, 500000000, 1000, Group: "Advanced",
                    Description: "Hard pixel budget checked before the stretch buffers are allocated. Exceeding it fails with pixelBudgetExceeded.") { Integer = true }],
            "Normalize contrast on 8-bit, 16-bit, or float images using Min-Max, percentile stretch, or Z-score normalization, with optional mask/ROI, background exclusion, fixed/locked production parameters, and clipping/dynamic-range diagnostics.", "builtin",
            new VisionToolCapabilities(SupportsRoi: true, EmitsOverlay: false)),
        new("image.illuminationNormalize", "Normalize Illumination", "Preprocess", [Exec, Image, new("flatField", VisionDataType.Image, Required: false)],
            [Image, new("meanIntensity", VisionDataType.Double), new("minIntensity", VisionDataType.Double), new("maxIntensity", VisionDataType.Double),
             new("nonUniformityBefore", VisionDataType.Double), new("nonUniformityAfter", VisionDataType.Double),
             new("illuminationDrift", VisionDataType.Double), new("flatFieldVersion", VisionDataType.String),
             new("distributionBeforeJson", VisionDataType.String), new("distributionAfterJson", VisionDataType.String),
             new("diagnostics", VisionDataType.String), new("warningCount", VisionDataType.Integer), Next],
            [new("windowSize", "Illumination Window", "number", 51, 3, 255, 2, Description: "Odd local mean window (3..255). Should exceed the feature size being preserved."),
             new("targetMean", "Target Gray", "number", 128, 0, 255, 1, Description: "Desired mean gray after division or subtraction by the local background (0..255)."),
             new("minBackground", "Minimum Background Gray", "number", 1, .001, 255, .1, Description: "Floor for the estimated background to avoid division blow-ups."),
                new("operation", "Correction Operation", "select", "divide", Group: "Advanced",
                    Options: [new("Low-frequency Division", "divide"), new("Low-frequency Subtraction", "subtract")],
                    Description: "divide computes image / background * targetMean; subtract computes image - background + targetMean.")
                { Advanced = true },
                new("backgroundEstimator", "Background Estimator", "select", "auto", Group: "Advanced",
                    Options: [new("Auto (flatField if wired, else box)", "auto"), new("Box Filter", "box"), new("Gaussian Blur", "gaussian"), new("Morphological Opening", "morphological")],
                    Description: "How the low-frequency illumination background is estimated when no flatField image is wired.")
                { Advanced = true },
                new("flatFieldVersion", "Flat-Field Version", "text", "", Group: "Advanced",
                    Description: "Version identifier recorded for the flat-field reference image (falls back to flatField metadata if empty).")
                { Advanced = true },
                new("referenceMean", "Reference Mean (0=off)", "number", 0, 0, 255, 1, Group: "Advanced",
                    Description: "Baseline input mean gray for dynamic illumination drift monitoring (0 disables drift warning).")
                { Advanced = true },
                new("maxDriftRatio", "Max Drift Ratio", "number", 0.25, 0.01, 5.0, 0.01, Group: "Advanced",
                    Description: "Maximum allowed relative illumination drift |mean - referenceMean| / referenceMean before emitting a warning.")
                { Advanced = true },
                new("overexposureWarningThreshold", "Overexposure Warning Ratio", "number", 0.02, 0, 1, 0.005, Group: "Advanced",
                    Description: "Fraction of saturated high pixels above which an overexposure warning is emitted.")
                { Advanced = true },
                new("borderMode", "Border Mode", "select", "reflect", Group: "Advanced",
                    Options: [new("Reflect", "reflect"), new("Reflect101", "reflect101"), new("Replicate", "replicate"), new("Constant", "constant"), new("Isolated", "isolated")],
                    Description: "Border extrapolation mode for local background estimation.")
                { Advanced = true },
                new("windowPolicy", "Window Policy", "text", "clamp", Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("reportQualityDelta", "Report Quality Delta", "boolean", false, Group: "Diagnostics",
                    Description: "When on, records before/after brightness, contrast, sharpness, noise sigma and saturation delta in the diagnostics. Costs roughly two qualityMetrics runs."),
                new("maxPixels", "Max Pixels", "number", 64000000, 1000, 500000000, 1000, Group: "Advanced",
                    Description: "Hard pixel budget checked before the background estimate is allocated. Exceeding it fails with pixelBudgetExceeded.") { Integer = true }],
            "Estimate a local illumination background (or apply a wired flat-field reference) and correct via low-frequency division or subtraction, reporting non-uniformity, dynamic illumination drift, before/after gray distributions, flat-field version, and overexposure warnings.", "builtin"),
        new("image.sharpen", "Sharpen Image", "Preprocess", [Exec, Image],
            [Image, new("meanIntensity", VisionDataType.Double), new("minIntensity", VisionDataType.Double), new("maxIntensity", VisionDataType.Double),
             new("amountUsed", VisionDataType.Double), new("overshootRatio", VisionDataType.Double),
             new("ringingRatio", VisionDataType.Double), new("noiseAmplification", VisionDataType.Double),
             new("usageScope", VisionDataType.String),
             new("colorConverted", VisionDataType.Boolean), new("clippedPixelCount", VisionDataType.Integer), new("diagnostics", VisionDataType.String), new("warningCount", VisionDataType.Integer), Next],
            [new("windowSize", "Sharpen Window", "number", 5, 3, 255, 2, Description: "Odd local-mean/Gaussian window for unsharp/high-boost masking (3..255)."),
             new("amount", "Sharpen Amount", "number", 1, 0, 10, .1, Description: "Sharpening gain. 0 passes gray through; large values amplify noise and overshoot."),
             new("method", "Sharpen Method", "select", "unsharp", Group: "Advanced",
                 Options:
                 [
                     new("Unsharp Mask", "unsharp"),
                     new("Laplacian", "laplacian"),
                     new("High-Boost Filter", "highBoost")
                 ],
                 Description: "Sharpening kernel family: unsharp (box-mean residual), laplacian (2nd-derivative), or highBoost (Gaussian high-boost).")
             { Advanced = true },
             new("threshold", "Detail Threshold", "number", 0, 0, 255, 1, Group: "Advanced",
                 Description: "Minimum absolute detail magnitude required before sharpening is applied (0 disables; suppresses flat-area noise amplification).")
             { Advanced = true },
             new("edgeProtection", "Edge Protection", "boolean", false, Group: "Advanced",
                 Description: "Clamps sharpened pixels to the local 3x3 neighborhood range to suppress halo and ringing artifacts.")
             { Advanced = true },
             new("usageScope", "Usage Scope", "select", "displayOnly", Group: "Advanced",
                 Options:
                 [
                     new("Display / Visualization only", "displayOnly"),
                     new("Measurement / Metrology (capped)", "measurement")
                 ],
                 Description: "Clarifies whether sharpened output is for display only or feeds downstream measurement (caps effective gain to metrologyMaxAmount and emits a trace warning).")
             { Advanced = true },
             new("metrologyMaxAmount", "Metrology Max Amount", "number", 1.0, 0, 10, 0.1, Group: "Advanced",
                 Description: "Maximum effective sharpening gain allowed when usageScope=measurement.")
             { Advanced = true },
                new("maxOvershoot", "Max Overshoot", "number", 0, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("reportQualityDelta", "Report Quality Delta", "boolean", false, Group: "Diagnostics",
                    Description: "When on, records before/after brightness, contrast, sharpness, noise sigma and saturation delta. Costs roughly two qualityMetrics runs."),
                new("maxPixels", "Max Pixels", "number", 64000000, 1000, 500000000, 1000, Group: "Advanced",
                    Description: "Hard pixel budget checked before unsharp-mask buffers are allocated. Exceeding it fails with pixelBudgetExceeded.") { Integer = true }],
            "Unsharp Mask, Laplacian, or High-Boost sharpening on 8-bit grayscale with detail thresholding, edge protection, metrology gain capping, usageScope declaration, and overshoot/ringing/noiseAmplification metrics.", "builtin"),
        new("text.validate", "Validate Text", "Recognition", [new("exec", VisionDataType.Control, Required: false), new("text", VisionDataType.String, Required: false), new("expected", VisionDataType.String, Required: false)],
            [new("pass", VisionDataType.Boolean), new("text", VisionDataType.String), new("expected", VisionDataType.String),
             new("mode", VisionDataType.String, Required: false), new("matchLength", VisionDataType.Integer, Required: false),
             new("matchedLength", VisionDataType.Integer, Required: false), new("matchIndex", VisionDataType.Integer, Required: false),
             new("matchCount", VisionDataType.Integer, Required: false), new("groupCount", VisionDataType.Integer, Required: false),
             new("matchedText", VisionDataType.String, Required: false), new("groupsJson", VisionDataType.String, Required: false), new("diagnostics", VisionDataType.String), new("warningCount", VisionDataType.Integer), new("attemptCount", VisionDataType.Integer), Next],
            [new("text", "Text (fallback)", "text", "", Group: "Comparison", Description: "Fallback actual text used when the text input is disconnected.") { OverriddenByPorts = ["text"] },
             new("expected", "Expected Text", "text", "", Group: "Comparison", VisibleWhen: new("mode", ["equals", "contains", "startsWith", "endsWith"]), Description: "Expected text for equality/contains modes.") { OverriddenByPorts = ["expected"] },
             new("mode", "Validation Mode", "select", "equals", Group: "Comparison", Options:
             [new("Equals", "equals"), new("Contains", "contains"), new("Starts With", "startsWith"), new("Ends With", "endsWith"), new("Regular Expression", "regex")], Description: "Text comparison mode; regex mode uses the pattern, fullMatch, and timeout controls instead of expected text."),
             new("pattern", "Regular Expression", "text", "[A-Z0-9]+", Group: "Regex", VisibleWhen: new("mode", ["regex"]), Description: "Regular expression pattern when mode=regex."),
             new("fullMatch", "Match Entire Text", "boolean", true, Group: "Regex", VisibleWhen: new("mode", ["regex"]), Description: "Require the regex to match the entire string."),
             new("singleline", "Singleline Mode", "boolean", false, Group: "Regex", VisibleWhen: new("mode", ["regex"]), Description: "Enable RegexOptions.Singleline so '.' also matches newlines."),
             new("countMatches", "Count Every Match", "boolean", false, Group: "Regex", VisibleWhen: new("mode", ["regex"]),
                 Description: "Also scan for further matches so matchCount is exact. Costs extra regex work and can hit the timeout on backtracking patterns."),
             new("ignoreCase", "Ignore Case", "boolean", false, Group: "Comparison", Description: "Compare text case-insensitively when true."), new("trim", "Trim Outer Whitespace", "boolean", true, Group: "Comparison", Description: "Trim leading/trailing whitespace before compare."),
             new("allowEmpty", "Allow Empty Text", "boolean", false, Group: "Comparison", Description: "Allow empty actual text to pass when true."),
             new("timeoutMs", "Regex Timeout (ms)", "number", 100, 1, 1000, 1, Group: "Regex", VisibleWhen: new("mode", ["regex"]), Description: "Regex timeout in milliseconds; used only in Regular Expression mode."),
             new("minMatchedLength", "Minimum Matched Length (0=off)", "number", 0, 0, 100000, 1, Group: "Regex", VisibleWhen: new("mode", ["regex"]),
                 Description: "Pass only when the matched text is at least this many characters; 0 disables the gate."),
             new("emptyInputPolicy", "Empty Input Policy", "select", "allow", Group: "Regex", VisibleWhen: new("mode", ["regex"]), Options:
             [new("Allow (validate as-is)", "allow"), new("Fail the node", "fail"), new("No match", "nomatch")],
                 Description: "Regex mode only: allow keeps the allowEmpty semantics, fail stops the graph on empty text, nomatch returns pass=false."),
                ],
            "Compare text literally or validate it with a culture-invariant .NET regular expression. Connected values override their fallback parameters. Regex mode exposes matchedText and groupsJson; a bounded timeout prevents a slow pattern from blocking the workflow.",
            "builtin"),
    ];
}
