namespace VisionStudio.Engine;

/// <summary>
/// 图像预处理专项补全（node-gap-analysis.md 第九节）。
///
/// 这一批的共同点：**都用 OpenCV 或纯托管算量实现**，不走 JLVision ——
/// CLAHE、极坐标重映射、双边滤波在 JLVision 1.0.0 里没有对应算子，
/// 强行用 `jlvision.imageOp` 的 107 个算子组合不出来（见第九节 9.2）。
///
/// 全部声明 <c>Actions: []</c>，可在 pipeline 内执行。
/// </summary>
public static class PreprocessGapCatalog
{
    private static readonly PortDescriptor Exec = new("exec", VisionDataType.Control);
    private static readonly PortDescriptor Next = new("next", VisionDataType.Control);
    private static readonly PortDescriptor Diagnostics = new("diagnostics", VisionDataType.String);
    private static readonly PortDescriptor ImageOut = new("image", VisionDataType.Image);
    private static readonly PortDescriptor ImageIn = new("image", VisionDataType.Image);
    private static readonly PortDescriptor Width = new("width", VisionDataType.Integer);
    private static readonly PortDescriptor Height = new("height", VisionDataType.Integer);
    private static readonly PortDescriptor Channels = new("channels", VisionDataType.Integer);
    private static readonly PortDescriptor RoiIn = new("roi", VisionDataType.Roi, Required: false);

    public static IReadOnlyList<NodeCatalogItem> Items { get; } =
    [
        new("image.clahe", "CLAHE (Local Contrast)", "Preprocess",
            [Exec, ImageIn, RoiIn, new("mask", VisionDataType.Image, Required: false)],
            [ImageOut, Width, Height, Channels, new("clipLimit", VisionDataType.Double),
             new("tilesX", VisionDataType.Integer), new("tilesY", VisionDataType.Integer),
             new("noiseAmplification", VisionDataType.Double),
             new("localContrastRatio", VisionDataType.Double),
             new("globalContrastRatio", VisionDataType.Double), Diagnostics, Next],
            [
                new("clipLimit", "Clip Limit (0=auto)", "number", 2, 0, 40, .1, Group: "CLAHE",
                    Description: "Contrast amplification ceiling. 0 automatically estimates a safe clipLimit from image contrast and noise. Larger values boost local contrast more aggressively."),
                new("tilesX", "Tile Columns", "number", 8, 1, 64, 1, Group: "CLAHE",
                    Description: "Horizontal tile count. Each tile is equalised independently and then bilinearly blended, so smaller tiles follow local shading more closely but cost more and can create blocky artefacts."),
                new("tilesY", "Tile Rows", "number", 8, 1, 64, 1, Group: "CLAHE",
                    Description: "Vertical tile count. Pick tiles so one tile still contains a real background patch — a tile smaller than the defect turns the defect itself into the local histogram."),
                new("colorMode", "Color Handling", "select", "luminance", Group: "CLAHE", Options:
                [
                    new("Luminance only (keep color)", "luminance"),
                    new("Grayscale output", "gray")
                ], Description: "luminance applies CLAHE to the Lab L channel and converts back, so color stays intact (what color defects need). gray collapses to single channel — use it when the next node thresholds grayscale anyway."),
                new("autoClipLimit", "Auto Estimate Clip Limit", "boolean", false, Group: "Advanced",
                    Description: "When enabled (or when clipLimit=0), estimates clipLimit automatically from local noise and global contrast to avoid amplifying noise in flat areas.")
                { Advanced = true },
                new("inputColorSpace", "Input Color Space", "text", "srgb", Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("reportQualityDelta", "Report Quality Delta", "boolean", false, Group: "Diagnostics",
                    Description: "When on, records before/after brightness, contrast, sharpness, noise sigma and saturation delta in the diagnostics. The extra passes cost roughly two qualityMetrics runs, so keep it off in production loops."),
                new("maxPixels", "Max Pixels", "number", 64000000, 1000, 500000000, 1000, Group: "Advanced",
                    Description: "Hard pixel budget checked before the CLAHE buffers are allocated. Exceeding it fails with pixelBudgetExceeded instead of risking process-level memory pressure.") { Integer = true }],
            "Contrast Limited Adaptive Histogram Equalization on 8-bit or 16-bit input with optional mask/ROI, auto clipLimit estimation, noise amplification metric, and local/global contrast comparison. algorithmBackend=opencv.", "builtin",
            new VisionToolCapabilities(SupportsRoi: true, EmitsOverlay: false), Actions: []),

        new("image.polarUnwrap", "Polar Unwrap", "Preprocess",
            [Exec, ImageIn, new("circle", VisionDataType.Circle, Required: false), new("stripPoints", VisionDataType.PointList, Required: false)],
            [ImageOut, new("validMask", VisionDataType.Image), new("validRatio", VisionDataType.Double), new("outOfBoundsSamples", VisionDataType.Integer),
             Width, Height, new("centerX", VisionDataType.Double), new("centerY", VisionDataType.Double),
             new("innerRadius", VisionDataType.Double), new("outerRadius", VisionDataType.Double),
             new("angleStartDeg", VisionDataType.Double), new("angleSweepDeg", VisionDataType.Double),
             new("radialResolutionPx", VisionDataType.Double), new("angularResolutionDeg", VisionDataType.Double),
             new("sourceAnglesJson", VisionDataType.String), new("inverseMapJson", VisionDataType.String),
             new("sourcePoints", VisionDataType.PointList, Required: false),
             new("warningCount", VisionDataType.Integer), Diagnostics, Next],
            [
                new("centerX", "Center X", "number", 0, -1000000, 1000000, .5, Group: "Center",
                    Description: "Unwrap center X when the circle input is disconnected. A connected circle overrides both center coordinates."),
                new("centerY", "Center Y", "number", 0, -1000000, 1000000, .5, Group: "Center",
                    Description: "Unwrap center Y when the circle input is disconnected."),
                new("centerOffsetX", "Center Offset X", "number", 0, -10000, 10000, 0.25, Unit: "px", Group: "Advanced",
                    Description: "Fine X offset applied to the unwrap center (after any connected circle override).")
                { Advanced = true },
                new("centerOffsetY", "Center Offset Y", "number", 0, -10000, 10000, 0.25, Unit: "px", Group: "Advanced",
                    Description: "Fine Y offset applied to the unwrap center (after any connected circle override).")
                { Advanced = true },
                new("innerRadius", "Inner Radius (0=auto)", "number", 0, 0, 1000000, .5, Unit: "px", Group: "Radial Band",
                    Description: "First radius included in the strip. 0 starts at the center; use it to skip the hub of a gear or the hole of a ring."),
                new("outerRadius", "Outer Radius (0=auto)", "number", 0, 0, 1000000, .5, Unit: "px", Group: "Radial Band",
                    Description: "Last radius included. 0 derives it from the connected circle radius, or from the distance to the nearest image border."),
                new("angleStartDeg", "Start Angle", "number", 0, -3600, 3600, .5, Unit: "deg", Group: "Angular",
                    Description: "Angle mapped to the left edge of the strip, measured CCW from +X in image coordinates."),
                new("angleSweepDeg", "Sweep Angle", "number", 360, 1, 360, .5, Unit: "deg", Group: "Angular",
                    Description: "Angular span covered by the strip. 360 wraps the full circle; a smaller sweep inspects one sector only."),
                new("angularSamples", "Angular Samples (0=auto)", "number", 0, 0, 8192, 1, Group: "Sampling",
                    Description: "Strip width in pixels. 0 derives it from the mid-band circumference, so the unwrapped image keeps roughly square pixels."),
                new("radialSamples", "Radial Samples (0=auto)", "number", 0, 0, 4096, 1, Group: "Sampling",
                    Description: "Strip height in pixels. 0 corresponds to one pixel per radius unit of the band."),
                new("interpolation", "Interpolation", "select", "linear", Group: "Sampling", Options:
                [
                    new("Nearest", "nearest"),
                    new("Linear", "linear"),
                    new("Cubic", "cubic")
                ], Description: "Resampling used by the polar remap. Linear is the usual choice; nearest is only sensible when the source is a hard-edged mask."),
                new("direction", "Direction", "select", "counterClockwise", Group: "Angular", Options:
                [
                    new("Counter-clockwise", "counterClockwise"),
                    new("Clockwise", "clockwise")
                ], Description: "Which way the angle grows across the strip. Image coordinates are y-down, so clockwise here means increasing image angle."),
            ],
            "Maps an annular or sector band onto a straight strip (X = angle, Y = radius) with center offset correction, radial/angular resolution outputs, non-circular target warning, validMask, and inverse strip-to-source coordinate mapping.", "builtin",
            new VisionToolCapabilities(EmitsOverlay: false), Actions: []),

        new("image.whiteBalance", "White Balance", "Preprocess",
            [Exec, ImageIn, RoiIn],
            [ImageOut, new("gainR", VisionDataType.Double), new("gainG", VisionDataType.Double), new("gainB", VisionDataType.Double),
             new("inputGainR", VisionDataType.Double), new("inputGainG", VisionDataType.Double), new("inputGainB", VisionDataType.Double),
             new("mode", VisionDataType.String), new("channelMeansJson", VisionDataType.String),
             new("validSamplePixels", VisionDataType.Integer), new("validSampleRatio", VisionDataType.Double),
             new("qualityPassed", VisionDataType.Boolean, Required: false),
             new("qualityViolationCount", VisionDataType.Integer, Required: false),
             new("clippedHighRatioBefore", VisionDataType.Double), new("clippedHighRatioAfter", VisionDataType.Double),
             new("clippedHighAddedRatio", VisionDataType.Double),
             new("clippedLowRatioBefore", VisionDataType.Double), new("clippedLowRatioAfter", VisionDataType.Double),
             new("colorDeviationBefore", VisionDataType.Double), new("colorDeviationAfter", VisionDataType.Double),
             new("colorDeviationDelta", VisionDataType.Double), new("cameraWbRecordJson", VisionDataType.String),
             Diagnostics, Next],
            [
                new("mode", "Estimation Mode", "select", "grayWorld", Group: "Gains", Options:
                [
                    new("Gray world (channel means)", "grayWorld"),
                    new("Gray card (neutral reference ROI)", "grayCard"),
                    new("White patch (bright reference pixels)", "whitePatch"),
                    new("Manual gains", "manual"),
                    new("Locked gains (apply fixed values as-is)", "locked")
                ], Description: "Gray world assumes the sampled reference averages to gray. Gray card samples a neutral reference card ROI and applies gains to the target scope. White patch selects the brightest percentile of valid pixels and uses that same pixel set for all three channels. Manual and locked apply the three gains below unchanged; locked is the reproducible result of a preview run (no estimation, no preserveBrightness rescaling)."),
                new("roiMode", "ROI / Apply Scope", "select", "estimateAndApply", Group: "Sampling", Options:
                [
                    new("Estimate only (do not change image)", "estimateOnly"),
                    new("Sample ROI, correct ROI only", "estimateAndApply"),
                    new("Sample ROI, correct whole image", "estimateAndApplyFullImage")
                ], Description: "Separates where gains are sampled from where they are applied. The usual gray-card workflow is 'Sample ROI, correct whole image': draw the ROI on the gray card, preview the corrected full frame, then lock the gains. Without an ROI all three scopes sample and correct the whole image."),
                new("percentile", "White Patch Percentile", "number", 99, 50, 100, .5, Unit: "%", Group: "Gains",
                    VisibleWhen: new("mode", ["whitePatch"]),
                    Description: "Percentile of pixel brightness that forms the white reference set. All three channel gains come from that same pixel set, so bright values of different objects are never mixed."),
                new("manualR", "Manual Gain R", "number", 1, .1, 10, .01, Group: "Gains",
                    VisibleWhen: new("mode", ["manual"]), Description: "Red channel multiplier applied as-is. preserveBrightness does not rescale manual gains."),
                new("manualG", "Manual Gain G", "number", 1, .1, 10, .01, Group: "Gains",
                    VisibleWhen: new("mode", ["manual"]), Description: "Green channel multiplier applied as-is. preserveBrightness does not rescale manual gains."),
                new("manualB", "Manual Gain B", "number", 1, .1, 10, .01, Group: "Gains",
                    VisibleWhen: new("mode", ["manual"]), Description: "Blue channel multiplier applied as-is. preserveBrightness does not rescale manual gains."),
                new("lockedR", "Locked Gain R", "number", 1, .01, 20, .001, Group: "Gains",
                    VisibleWhen: new("mode", ["locked"]), Description: "Red multiplier fixed from a preview run. Applied exactly as entered so preview and production reproduce the same result."),
                new("lockedG", "Locked Gain G", "number", 1, .01, 20, .001, Group: "Gains",
                    VisibleWhen: new("mode", ["locked"]), Description: "Green multiplier fixed from a preview run. Applied exactly as entered so preview and production reproduce the same result."),
                new("lockedB", "Locked Gain B", "number", 1, .01, 20, .001, Group: "Gains",
                    VisibleWhen: new("mode", ["locked"]), Description: "Blue multiplier fixed from a preview run. Applied exactly as entered so preview and production reproduce the same result."),
                new("preserveBrightness", "Preserve Brightness", "boolean", true, Group: "Gains",
                    VisibleWhen: new("mode", ["grayWorld", "whitePatch"]),
                    Description: "Rescales auto-estimated gains so the mean brightness of valid reference pixels stays unchanged. Manual and locked gains are never rescaled."),
                new("minRoiPixels", "Min ROI Pixels", "number", 16, 1, 100000000, 1, Group: "Sampling",
                    Description: "Smallest ROI area accepted for sampling. A tiny selection gives unstable gains, so execution fails before estimating.") { Integer = true },
                new("darkThreshold", "Dark Threshold", "number", 8, 0, 254, 1, Group: "Sampling",
                    Description: "A pixel whose brightest channel is at or below this level is excluded from automatic estimation (black background, shadow). 0 excludes pure black only."),
                new("saturationThreshold", "Saturation Threshold", "number", 250, 1, 255, 1, Group: "Sampling",
                    Description: "A pixel with any channel at or above this level is excluded from automatic estimation: clipped channels have lost their colour ratio."),
                new("minValidPixels", "Min Valid Pixels", "number", 64, 1, 100000000, 1, Group: "Quality Gate",
                    Description: "Smallest number of usable reference pixels (dark and saturated pixels excluded) needed for a reliable automatic estimate.") { Integer = true },
                new("minValidRatio", "Min Valid Ratio", "number", 0.05, 0, 1, 0.01, Group: "Quality Gate",
                    Description: "Smallest fraction of sampled pixels that must remain valid. 0 disables the check."),
                new("maxGain", "Max Gain", "number", 4, 1, 20, 0.1, Group: "Quality Gate",
                    Description: "Largest accepted per-channel multiplier (also limits attenuation: gain must stay within 1/maxGain..maxGain). A larger requirement usually means the reference is not neutral or the ROI is dominated by a coloured object."),
                new("qualityPolicy", "Quality Policy", "select", "report", Group: "Quality Gate", Options:
                [
                    new("Report only", "report"),
                    new("Fail the node", "fail")
                ], Description: "report emits qualityPassed/qualityViolationCount and keeps running; fail throws with the measured values and violation list so a bad calibration cannot silently enter production."),
                new("maxPixels", "Max Pixels", "number", 64000000, 1000, 500000000, 1000, Group: "Advanced",
                    Description: "Hard pixel budget checked before gain estimation buffers are allocated. Exceeding it fails with pixelBudgetExceeded.") { Integer = true }],
            "Estimates and applies per-channel gains on a 3-channel 8-bit image. ROI sampling and application are separate: estimate only, sample ROI and correct only the ROI, or sample ROI and correct the whole image (the gray-card workflow). Automatic modes (grayWorld/whitePatch) estimate all three channels from the same set of usable reference pixels after excluding too-dark and saturated pixels, and report quality warnings or fail according to qualityPolicy when samples are insufficient or a required gain is too large. Manual and locked gains are applied as-is without preserveBrightness rescaling; locked gains reproduce a previewed result. Outputs both input and applied gains, before/after high and low saturation ratios, and newly added clipping. algorithmBackend=managed.", "builtin",
            new VisionToolCapabilities(SupportsRoi: true, EmitsOverlay: false), Actions: []),

        new("image.qualityMetrics", "Image Quality Metrics", "Preprocess",
            [Exec, ImageIn, RoiIn],
            [new("found", VisionDataType.Boolean), new("brightness", VisionDataType.Double), new("contrast", VisionDataType.Double),
             new("sharpness", VisionDataType.Double), new("noiseSigma", VisionDataType.Double),
             new("snr", VisionDataType.Double), new("dynamicRange", VisionDataType.Double),
             new("saturationRatio", VisionDataType.Double), new("darkRatio", VisionDataType.Double),
             new("brightnessUniformity", VisionDataType.Double), new("edgeDensity", VisionDataType.Double),
             new("blurScore", VisionDataType.Double), new("textureStrength", VisionDataType.Double),
             new("colorDeviation", VisionDataType.Double),
             new("entropy", VisionDataType.Double), new("pixelCount", VisionDataType.Integer), new("invalidPixelCount", VisionDataType.Integer),
             new("invalidPixelCountWholeImage", VisionDataType.Integer),
             new("qualityPassed", VisionDataType.Boolean, Required: false),
             new("qualityStatus", VisionDataType.String, Required: false),
             new("qualityViolationCount", VisionDataType.Integer, Required: false), Diagnostics, Next],
            [
                new("saturationThreshold", "Saturation Threshold", "number", 254, 1, 255, 1, Group: "Thresholds",
                    Description: "Gray level at or above which a pixel counts as clipped. 254 catches pixels that are already quantisation-dead even if they are not exactly 255."),
                new("darkThreshold", "Dark Threshold", "number", 1, 0, 254, 1, Group: "Thresholds",
                    Description: "Gray level at or below which a pixel counts as crushed black."),
                new("validBits", "UInt16 Valid Bits (0=container)", "number", 0, 0, 16, 1, Group: "UInt16",
                    Description: "Meaningful bits in a 16-bit container. 12-bit cameras fill 0..4095; dividing by 257 instead of 4095/255 reports a healthy image as low contrast."),
                new("uint16Alignment", "UInt16 Alignment", "select", "low", Group: "UInt16", Options:
                [new("Low aligned (0..2^bits-1)", "low"), new("High aligned (left shifted)", "high")],
                    Description: "Where the valid bits sit inside the 16-bit word. High alignment is common for camera link/GigE packed formats and keeps the 1/257 scaling."),
                new("minContrast", "Minimum Contrast", "number", 0, 0, 255, 0.1, Group: "Quality Gate",
                    Description: "Lowest acceptable P95-P5 contrast. 0 disables the check; a violation is reported or fails according to qualityPolicy."),
                new("minSharpness", "Minimum Sharpness", "number", 0, 0, 1000000, 1, Group: "Quality Gate",
                    Description: "Lowest acceptable mean squared Sobel gradient. 0 disables the check. Use a value calibrated on known-good parts, not a guessed default."),
                new("maxNoiseSigma", "Maximum Noise Sigma", "number", 0, 0, 255, 0.1, Group: "Quality Gate",
                    Description: "Highest acceptable high-pass noise estimate. 0 disables the check."),
                new("maxSaturationRatio", "Maximum Saturation Ratio", "number", 0, 0, 1, 0.001, Group: "Quality Gate",
                    Description: "Highest acceptable fraction of clipped pixels (0..1). 0 disables the check. A steadily rising value usually means over-exposure or a lighting change."),
                new("maxDarkRatio", "Maximum Dark Ratio", "number", 0, 0, 1, 0.001, Group: "Quality Gate",
                    Description: "Highest acceptable fraction of crushed black pixels (0..1). 0 disables the check."),
                new("qualityPolicy", "Quality Policy", "select", "warn", Group: "Quality Gate", Options:
                [new("Pass (always pass, emit status)", "pass"), new("Warn (emit warnings)", "warn"), new("Fail the node", "fail")],
                    Description: "pass evaluates metrics and emits qualityPassed/qualityStatus; warn additionally records warnings on violations; fail throws with every measured value so the trace shows why the part was rejected."),
            ],
            "Comprehensive image quality evaluation for workflow branching and auto-exposure/focus loops: sharpness, contrast, SNR, dynamicRange, saturationRatio, darkRatio, brightnessUniformity, edgeDensity, blurScore, noiseSigma, textureStrength, colorDeviation, and entropy, with pass/warn/fail qualityPolicy. algorithmBackend=opencv.", "builtin",
            new VisionToolCapabilities(EmitsOverlay: false), Actions: []),

        new("image.depthScale", "Depth Scale", "Preprocess",
            [Exec, ImageIn, new("confidence", VisionDataType.Image, Required: false)],
            [ImageOut, new("inputBits", VisionDataType.Integer), new("outputBits", VisionDataType.Integer),
             new("scaleUsed", VisionDataType.Double), new("offsetUsed", VisionDataType.Double),
             new("overflowPolicy", VisionDataType.String), new("overflowPixelCount", VisionDataType.Integer),
             new("overflowRatio", VisionDataType.Double), new("maxClipAmount", VisionDataType.Double),
             new("depthUnit", VisionDataType.String), new("validDepthRatio", VisionDataType.Double),
             new("minDepth", VisionDataType.Double), new("maxDepth", VisionDataType.Double),
             new("medianDepth", VisionDataType.Double), Diagnostics, Next],
            [
                new("inputBits", "Input Bits (0=auto)", "number", 0, 0, 32, 1, Group: "Mapping",
                    Description: "Bit depth of the current sample values. 0 reads it from the Mat type (8, 16, or 32). Set it to 10/12/14 when a 16-bit container carries a narrower camera range."),
                new("outputBits", "Output Bits", "select", "8", Group: "Mapping", Options:
                [
                    new("8-bit", "8"),
                    new("16-bit", "16"),
                    new("32-bit float", "32f")
                ], Description: "Container depth written downstream: 8-bit, 16-bit, or 32-bit float for physical depth maps."),
                new("scale", "Scale (0=auto)", "number", 0, 0, 1000000, .0001, Group: "Mapping",
                    Description: "Explicit multiplier. 0 derives bit-depth or physical unit conversion scale automatically."),
                new("offset", "Offset", "number", 0, -1000000, 1000000, 1, Group: "Mapping",
                    Description: "Added after scaling. Negative offsets are useful to lift a black level that sits above zero."),
                new("overflowPolicy", "Downscale Overflow Policy", "select", "fail", Group: "Safety", Options:
                [
                    new("Fail before writing", "fail"), new("Saturate explicitly", "saturate")
                ], Description: "When outputBits < inputBits, fail reports the predicted clipped-pixel count and maximum clipping amount before producing an image. saturate acknowledges the loss and emits the same statistics."),
                new("inputUnit", "Input Depth Unit", "select", "raw", Group: "Advanced",
                    Options: [new("Raw camera units", "raw"), new("Millimeters (mm)", "mm"), new("Meters (m)", "m")],
                    Description: "Physical unit of input depth samples.")
                { Advanced = true },
                new("outputUnit", "Output Depth Unit", "select", "auto", Group: "Advanced",
                    Options: [new("Auto (keep input unit)", "auto"), new("Raw camera units", "raw"), new("Millimeters (mm)", "mm"), new("Meters (m)", "m")],
                    Description: "Target physical unit of output depth samples.")
                { Advanced = true },
                new("depthScaleToMm", "Raw-to-mm Scale", "number", 1.0, 1e-6, 100000, 0.01, Group: "Advanced",
                    Description: "Millimeters per raw camera depth unit when converting from raw to mm or m.")
                { Advanced = true },
                new("invalidDepthValue", "Invalid Depth Sentinel", "number", 0, -1000000, 1000000, 1, Group: "Advanced",
                    Description: "Sentinel value representing missing/invalid depth when ignoreInvalidDepth=true (NaN/Inf are always treated as invalid).")
                { Advanced = true },
                new("ignoreInvalidDepth", "Ignore Invalid Depth", "boolean", false, Group: "Advanced",
                    Description: "Excludes invalidDepthValue and non-finite pixels from depth statistics and overflow checks, preserving them as invalid.")
                { Advanced = true },
                new("minDepthClip", "Min Depth Clip", "number", 0, -1000000, 1000000, 1, Group: "Advanced",
                    Description: "Lower depth range bound used when maxDepthClip > minDepthClip.")
                { Advanced = true },
                new("maxDepthClip", "Max Depth Clip (0=off)", "number", 0, -1000000, 1000000, 1, Group: "Advanced",
                    Description: "Upper depth range bound; when > minDepthClip, depths outside [minDepthClip, maxDepthClip] are clamped or invalidated.")
                { Advanced = true },
                new("depthClipMode", "Depth Clip Mode", "select", "clamp", Group: "Advanced",
                    Options: [new("Clamp to range", "clamp"), new("Invalidate out-of-range", "invalidate")],
                    Description: "How depths outside [minDepthClip, maxDepthClip] are handled.")
                { Advanced = true },
                new("minConfidence", "Min Confidence (0=off)", "number", 0, 0, 65535, 1, Group: "Advanced",
                    Description: "Minimum confidence required when the optional confidence image port is connected.")
                { Advanced = true },
                new("alignment", "Alignment", "text", "low", Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("maxPixels", "Max Pixels", "number", 64000000, 1000, 500000000, 1000, Group: "Advanced",
                    Description: "Hard pixel budget checked before the conversion buffer is allocated. Exceeding it fails with pixelBudgetExceeded.") { Integer = true }],
            "Explicit, auditable bit-depth and physical depth-map scaling across 8U, 16U, and 32F with raw/mm/m unit conversion, invalid-depth handling, range clipping, confidence gating, validDepthRatio, min/max/median depth statistics, and calibration metadata preservation.", "builtin",
            new VisionToolCapabilities(EmitsOverlay: false), Actions: []),

        new("image.channelMix", "Channel Mix", "Preprocess",
            [Exec, ImageIn],
            [ImageOut, new("channels", VisionDataType.Integer), new("inputChannels", VisionDataType.Integer), new("outputChannels", VisionDataType.Integer),
             new("weightsJson", VisionDataType.String), new("mixMatrixJson", VisionDataType.String),
             new("overflowPixelCount", VisionDataType.Integer), new("clippedPixelCount", VisionDataType.Integer), Diagnostics, Next],
            [
                new("weight1", "Weight 1 (B / gray)", "number", .114, -10, 10, .001, Group: "Weights",
                    Description: "Weight of channel 1: blue for BGR input, the only channel for grayscale. Defaults follow the Rec.601 luma coefficients."),
                new("weight2", "Weight 2 (G)", "number", .587, -10, 10, .001, Group: "Weights",
                    Description: "Weight of channel 2 (green). Ignored when the input has fewer channels."),
                new("weight3", "Weight 3 (R)", "number", .299, -10, 10, .001, Group: "Weights",
                    Description: "Weight of channel 3 (red). Negative weights are allowed on purpose: red-minus-blue is a cheap way to make a chromatic defect pop."),
                new("weight4", "Weight 4 (A)", "number", 0, -10, 10, .001, Group: "Weights",
                    Description: "Weight of channel 4 (alpha). Zero unless the input is BGRA."),
                new("normalize", "Normalize Weights", "boolean", true, Group: "Weights",
                    Description: "Divides each row's weights by their sum so the result keeps the source brightness. Turn it off when the absolute scale matters (for example a difference-style mix)."),
                new("offset", "Offset", "number", 0, -1000000, 1000000, 1, Group: "Weights",
                    Description: "Added after the mix and before saturation, useful to re-center a signed mix into the target range."),
                new("matrixJson", "Mix Matrix JSON", "text", "", Group: "Advanced",
                    Description: "Optional 2D JSON mix matrix [[w11,w12,...],...] producing 1..4 output channels. Overrides weight1..4 when non-empty.")
                { Advanced = true },
                new("clipPolicy", "Clip Policy", "select", "saturate", Group: "Advanced",
                    Options:
                    [
                        new("Saturate to range", "saturate"),
                        new("Fail on overflow/underflow", "fail"),
                        new("Unbounded (float32)", "unbounded")
                    ],
                    Description: "How out-of-range mixed values are handled: saturate to output depth range, fail deterministically, or preserve unbounded float32 values.")
                { Advanced = true },
                new("normalizeEpsilon", "Normalize Epsilon", "number", 1e-9, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("maxPixels", "Max Pixels", "number", 64000000, 1000, 500000000, 1000, Group: "Advanced",
                    Description: "Hard pixel budget checked before the mixed buffer is allocated. Exceeding it fails with pixelBudgetExceeded.") { Integer = true }],
            "Weighted linear or matrix mix of 8-bit, 16-bit, or 32-bit float input channels into 1..4 output channels, preserving native bit depth by default and reporting overflow/clipped pixel counts.", "builtin",
            new VisionToolCapabilities(EmitsOverlay: false), Actions: [])
    ];
}
