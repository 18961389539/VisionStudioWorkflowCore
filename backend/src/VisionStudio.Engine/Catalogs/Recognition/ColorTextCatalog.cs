namespace VisionStudio.Engine;

public static class ColorTextCatalog
{
    private static readonly PortDescriptor Exec = new("exec", VisionDataType.Control);
    private static readonly PortDescriptor Next = new("next", VisionDataType.Control);
    private static readonly PortDescriptor Image = new("image", VisionDataType.Image);
    private static readonly PortDescriptor Region = new("region", VisionDataType.Region);
    private static readonly PortDescriptor[] ScopedImage = [Exec, new("image", VisionDataType.Image, Required: false), new("domainImage", VisionDataType.DomainImage, Required: false), new("region", VisionDataType.Region, Required: false)];
    private static readonly ParameterDescriptor Space = new("space", "Color Space", "select", "hsv", Options: [new("HSV (degrees, 0-1, 0-1)", "hsv"), new("sRGB (0-1)", "rgb"), new("CIELAB (D65)", "lab")],
        Description: "Target color space for conversion or range selection. HSV uses degrees for H; Lab uses D65.");
    public static IReadOnlyList<NodeCatalogItem> Items { get; } =
    [
        new("image.colorConvert", "Convert Color Space", "Preprocess", [Exec, Image],
            [new("channel1", VisionDataType.Image), new("channel2", VisionDataType.Image, Required: false), new("channel3", VisionDataType.Image, Required: false), new("channelNames", VisionDataType.String), new("diagnostics", VisionDataType.String), Next], [Space,
                new("channelOrder", "Channel Order", "select", "bgr", Group: "Format", Options: [new("BGR", "bgr"), new("RGB", "rgb")], Description: "Assumed channel order for multi-channel inputs.")
                ,new("emptyPolicy", "Empty Policy", "text", "empty", Group: "Failure", Description: "Read by the executor; exposed for tuning and traceability."),
                new("inputColorSpace", "Input Color Space", "text", "srgb", Group: "Input", Description: "Read by the executor; exposed for tuning and traceability."),
                new("max1", "Max1", "number", 360, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("max2", "Max2", "number", 1, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("max3", "Max3", "number", 1, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("min1", "Min1", "number", 0, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("min2", "Min2", "number", 0, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("min3", "Min3", "number", .5, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),],
            "Convert 8-bit sRGB/BGR(A) or replicated grayscale into three owned float32 channel images. RGB is 0..1; HSV is H=0..360 degrees and S/V=0..1; Lab uses D65 L*=0..100. Channels are scalar images, never packed pseudo-BGR.", "builtin"),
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
        new("image.contrastNormalize", "Normalize Contrast", "Preprocess", [Exec, Image], [Image, new("inputMin", VisionDataType.Double), new("inputMax", VisionDataType.Double), new("scaleUsed", VisionDataType.Double), new("offsetUsed", VisionDataType.Double), new("saturatedPixelCount", VisionDataType.Integer), new("meanIntensity", VisionDataType.Double), new("diagnostics", VisionDataType.String), new("warningCount", VisionDataType.Integer), Next],
            [new("tailPercent", "Histogram Tail Percent", "number", 0, 0, 20, .1, Description: "Percentile tails to ignore when estimating input min/max (0 = use absolute min/max)."),
             new("outputMin", "Output Gray Minimum", "number", 0, 0, 255, 1, Description: "Lower gray of the stretched output (0..255). Must be <= outputMax."),
             new("outputMax", "Output Gray Maximum", "number", 255, 0, 255, 1, Description: "Upper gray of the stretched output (0..255)."),
                new("emptyPolicy", "Uniform Image Policy", "select", "passthrough", Options: [new("Passthrough", "passthrough"), new("Fail", "fail")], Description: "Behavior when the image has zero contrast.")],
            "Convert 8-bit input to gray and linearly stretch the native min/max or percentile bounds into the requested gray range, clipping outliers to that range. Uniform images pass through unchanged. Returns an owned 8-bit grayscale image.", "builtin"),
        new("image.illuminationNormalize", "Normalize Illumination", "Preprocess", [Exec, Image],
            [Image, new("meanIntensity", VisionDataType.Double), new("minIntensity", VisionDataType.Double), new("maxIntensity", VisionDataType.Double), new("diagnostics", VisionDataType.String), new("warningCount", VisionDataType.Integer), Next],
            [new("windowSize", "Illumination Window", "number", 51, 3, 255, 2, Description: "Odd local mean window (3..255). Should exceed the feature size being preserved."),
             new("targetMean", "Target Gray", "number", 128, 0, 255, 1, Description: "Desired mean gray after division by the local background (0..255)."),
             new("minBackground", "Minimum Background Gray", "number", 1, .001, 255, .1, Description: "Floor for the estimated background to avoid division blow-ups.")
                ,new("borderMode", "Border Mode", "text", "reflect", Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("windowPolicy", "Window Policy", "text", "clamp", Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),],
            "Estimate a local mean background on 8-bit grayscale, clamp it by minBackground, then output image/background*targetMean as clipped 8-bit gray. The window should exceed the feature size. This is local illumination normalization, not a substitute for calibrated flat-field references.", "builtin"),
        new("image.sharpen", "Sharpen Image", "Preprocess", [Exec, Image],
            [Image, new("meanIntensity", VisionDataType.Double), new("minIntensity", VisionDataType.Double), new("maxIntensity", VisionDataType.Double), new("colorConverted", VisionDataType.Boolean), new("clippedPixelCount", VisionDataType.Integer), new("diagnostics", VisionDataType.String), new("warningCount", VisionDataType.Integer), Next],
            [new("windowSize", "Sharpen Window", "number", 5, 3, 255, 2, Description: "Odd local-mean window for unsharp masking (3..255)."),
             new("amount", "Sharpen Amount", "number", 1, 0, 10, .1, Description: "Strength of image + amount*(image-localMean). 0 passes gray through; large values amplify noise.")
                ,new("maxOvershoot", "Max Overshoot", "number", 0, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),],
            "JLVision mean-based unsharp masking on 8-bit grayscale: image + amount*(image-localMean), clipped to 0..255. May amplify noise; amount=0 passes gray pixels through. Color input is converted to gray.", "builtin"),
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
