namespace VisionStudio.Engine;

public static partial class BuiltInNodeCatalog
{
    private static NodeCatalogItem[] ImageProcessingItems =>
    [
        // ===== 批次一（2026-10-13 节点补齐）：图像预处理族 =====
        new(
            "image.channel",
            "Channel Extract",
            "Preprocess",
            [ExecIn, new("image", VisionDataType.Image)],
            [new("image", VisionDataType.Image), new("channelName", VisionDataType.String),
             new("minValue", VisionDataType.Double), new("maxValue", VisionDataType.Double),
             new("mean", VisionDataType.Double), new("saturationRatio", VisionDataType.Double),
             new("meanIntensity", VisionDataType.Double), new("minIntensity", VisionDataType.Double), new("maxIntensity", VisionDataType.Double),
             new("diagnostics", VisionDataType.String), Next],
            [
                new("channel", "Channel", "select", "gray", Description: "Channel name or index to extract: gray, blue, green, red, alpha, hue, saturation, value, average, or max. Color/HSV channels require >= 3 channels; alpha requires 4 channels.", Options:
                [
                    new("Gray", "gray"),
                    new("Average Gray", "average"),
                    new("Maximum Gray", "max"),
                    new("Blue", "blue"),
                    new("Green", "green"),
                    new("Red", "red"),
                    new("Alpha", "alpha"),
                    new("Hue", "hue"),
                    new("Saturation", "saturation"),
                    new("Value", "value")
                ]),
                new("channelOrder", "Channel Order", "select", "auto",
                    Options:
                    [
                        new("Auto (from channels/metadata)", "auto"),
                        new("Gray (1ch)", "gray"),
                        new("BGR (3ch)", "bgr"),
                        new("RGB (3ch)", "rgb"),
                        new("BGRA (4ch)", "bgra"),
                        new("RGBA (4ch)", "rgba")
                    ],
                    Description: "Input channel color order. Auto infers gray/bgr/bgra from channel count and metadata, or honors explicit BGR/RGB/BGRA/RGBA."),
                new("weights", "Gray Weights", "select", "bt601", VisibleWhen: new("channel", ["gray", "luminance"]),
                    Options: [new("BT.601", "bt601"), new("BT.709", "bt709"), new("Average", "avg")],
                    Description: "Luma weights for RGB/BGR to gray (gray/luminance only). BT.601 uses the native conversion; BT.709 and Average use per-channel weighting.")
                ,new("borderType", "Border Type", "text", "default", Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("kernelSize", "Kernel Size", "number", 5, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability.") { Integer = true },
                new("sigmaX", "Sigma X", "number", 0, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("sigmaY", "Sigma Y", "number", 0, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("maxPixels", "Max Pixels", "number", 64000000, 1000, 500000000, 1000, Group: "Advanced",
                    Description: "Hard pixel budget checked before the channel buffer is allocated. Exceeding it fails with pixelBudgetExceeded.") { Integer = true }],
            "Extract one named channel (gray/R/G/B/A, HSV H/S/V, or average/max gray) as a single-channel 8-bit, 16-bit, or 32-bit float image with explicit BGR/RGB/BGRA/RGBA channel order and channel range/saturation statistics.",
            "builtin",
            new VisionToolCapabilities(EmitsOverlay: false)),
        new(
            "image.filter",
            "Image Filter",
            "Preprocess",
            [ExecIn, new("image", VisionDataType.Image), new("roi", VisionDataType.Roi, Required: false)],
            [new("image", VisionDataType.Image), new("meanIntensity", VisionDataType.Double), new("minIntensity", VisionDataType.Double), new("maxIntensity", VisionDataType.Double),
             new("width", VisionDataType.Integer), new("height", VisionDataType.Integer), new("channels", VisionDataType.Integer),
             new("edgeLossRatio", VisionDataType.Double, Required: false),
             new("sigmaColor", VisionDataType.Double, Required: false), new("sigmaSpace", VisionDataType.Double, Required: false),
             new("diameter", VisionDataType.Integer, Required: false),
             new("diagnostics", VisionDataType.String, Required: false), Next],
            [
                new("method", "Filter Method", "select", "gaussian", Options:
                [
                    new("Mean (Box)", "mean"),
                    new("Gaussian", "gaussian"),
                    new("Median", "median"),
                    new("Bilateral", "bilateral"),
                    new("Guided (Edge-Preserving)", "guided")
                ], Description: "Filter family: mean for fast box smoothing, gaussian for general noise, median for salt-and-pepper noise, bilateral or guided for edge-preserving smoothing."),
                new("kernelSize", "Kernel Size", "number", 5, 3, 31, 2, VisibleWhen: new("method", ["mean", "gaussian", "median", "guided"]),
                    Description: "Odd kernel size in pixels (3..31). Used by mean, gaussian, median and guided."),
                new("sigmaX", "Sigma X", "number", 0, 0, 20, 0.5,
                    Description: "0 derives sigma from the kernel size.", VisibleWhen: new("method", ["gaussian"])),
                new("sigmaY", "Sigma Y", "number", 0, 0, 20, 0.5,
                    Description: "0 mirrors sigmaX.", VisibleWhen: new("method", ["gaussian"])),
                new("guidedEps", "Guided Regularization (eps)", "number", 0.01, 1e-6, 1.0, 0.005, Group: "Kernel", VisibleWhen: new("method", ["guided"]),
                    Description: "Regularization parameter eps in normalized [0..1] intensity squared. Smaller eps preserves weaker edges; larger eps smooths more aggressively.")
                { Advanced = true },
                new("diameter", "Diameter (0=auto)", "number", 0, 0, 31, 1, Group: "Kernel", VisibleWhen: new("method", ["bilateral"]),
                    Description: "Bilateral neighbourhood diameter in pixels. 0 derives it from sigmaSpace (5 for small sigmas, up to 9), which is what OpenCV documents as the sane default."),
                new("sigmaColor", "Sigma Color", "number", 25, 1, 500, 1, Group: "Kernel", VisibleWhen: new("method", ["bilateral"]),
                    Description: "How different a neighbour's gray level may be and still be averaged. Smaller keeps edges harder and removes less texture; this is the parameter that separates 'smooth the brushed surface' from 'erase the scratch'."),
                new("sigmaSpace", "Sigma Space", "number", 25, 1, 500, 1, Group: "Kernel", VisibleWhen: new("method", ["bilateral"]),
                    Description: "Spatial extent of the bilateral kernel in pixels. Large values average far-away similar pixels, which is slow but flattens low-frequency texture.")
            ,
                new("borderType", "Border Type", "select", "reflect", VisibleWhen: new("method", ["mean", "gaussian", "median", "guided"]), Options: [new("Default", "default"), new("Reflect", "reflect"), new("Reflect101", "reflect101"), new("Replicate", "replicate"), new("Constant", "constant"), new("Wrap", "wrap")], Description: "Border extrapolation for the filter kernel."),
                new("parameterMode", "Parameter Mode", "select", "fixed", Group: "Advanced",
                    Options: [new("Fixed parameters", "fixed"), new("Adaptive (noise-driven)", "adaptive")],
                    Description: "fixed uses the configured kernel/sigma/eps values; adaptive scales smoothing strength automatically from estimated input noise.")
                { Advanced = true },
                new("maxKernelOps", "Max Kernel Ops (0=off)", "number", 0, 0, 2000000000, 1000000, Group: "Advanced",
                    Description: "Optional operation budget checking imagePixels * kernelSize^2 before filtering; 0 disables the extra kernel-op cap.")
                { Integer = true, Advanced = true },
                new("maxPixels", "Max Pixels", "number", 64000000, 1000, 500000000, 1000, Group: "Advanced",
                    Description: "Hard pixel budget checked before the filter runs. Exceeding it fails with pixelBudgetExceeded so a large image cannot allocate full-size buffers silently. With a masked ROI, bilateral filters only the ROI plus a diameter-sized halo, so a small selection stays fast on a large frame.") { Integer = true },
                new("reportQualityDelta", "Report Quality Delta", "boolean", false, Group: "Diagnostics",
                    Description: "When on, records before/after brightness, contrast, sharpness, noise sigma and saturation delta in the diagnostics. Costs roughly two qualityMetrics runs, so keep it off in production loops.")],
            "Mean, Gaussian, median, bilateral, and guided image filtering with explicit kernel size, border mode, 8/16/32-bit float support, adaptive noise-driven parameters, kernel operation budget, ROI masking, quality delta, and edgeLossRatio.",
            "builtin",
            new VisionToolCapabilities(SupportsRoi: true, EmitsOverlay: false)),
        new(
            "image.morphology",
            "Morphology",
            "Preprocess",
            [ExecIn, new("image", VisionDataType.Image), new("roi", VisionDataType.Roi, Required: false)],
            [new("image", VisionDataType.Image), new("meanIntensity", VisionDataType.Double), new("minIntensity", VisionDataType.Double), new("maxIntensity", VisionDataType.Double), new("stdIntensity", VisionDataType.Double), new("nonZeroCount", VisionDataType.Integer),
             new("foregroundRatio", VisionDataType.Double, Required: false),
             new("roiPixelCount", VisionDataType.Integer, Required: false),
             new("roiMeanIntensity", VisionDataType.Double, Required: false),
             new("roiMinIntensity", VisionDataType.Double, Required: false),
             new("roiMaxIntensity", VisionDataType.Double, Required: false),
             new("roiStdIntensity", VisionDataType.Double, Required: false),
             new("roiNonZeroCount", VisionDataType.Integer, Required: false),
             new("roiForegroundRatio", VisionDataType.Double, Required: false),
             new("foregroundAreaBefore", VisionDataType.Integer, Required: false),
             new("foregroundAreaAfter", VisionDataType.Integer, Required: false),
             new("foregroundAreaDelta", VisionDataType.Integer, Required: false),
             new("connectedComponentsBefore", VisionDataType.Integer, Required: false),
             new("connectedComponentsAfter", VisionDataType.Integer, Required: false),
             new("connectedComponentsDelta", VisionDataType.Integer, Required: false),
             new("kernelMask", VisionDataType.Image, Required: false),
             new("diagnostics", VisionDataType.String, Required: false), Next],
            [
                new("operation", "Operation", "select", "open", Group: "Operation", Options:
                [
                    new("Erode", "erode"),
                    new("Dilate", "dilate"),
                    new("Open (erode then dilate)", "open"),
                    new("Close (dilate then erode)", "close"),
                    new("White Top Hat (bright details)", "whiteTopHat"),
                    new("Black Bottom Hat (dark details)", "blackBottomHat"),
                    new("Gradient (local gray range)", "gradient")
                ], Description: "Morphology operation: open removes bright specks, thin lines and burrs; close bridges narrow gaps; white top hat extracts small bright defects; black bottom hat extracts small dark defects; gradient gives local gray range. To fill only enclosed holes without joining nearby parts, use region.fillHoles instead of growing the close kernel."),
                new("kernelWidth", "Kernel Width", "number", 3, 1, 255, 2, Group: "Structuring Element",
                    VisibleWhen: new("operation", ["erode", "dilate", "open", "close", "whiteTopHat", "blackBottomHat", "gradient"]),
                    Description: "Structuring-element width in pixels (odd 1..255, or even for erode/dilate/open/close which adjust to odd and report it in diagnostics). Use 1 with a larger height to process only vertically. White top-hat, black bottom-hat and gradient reject even widths and require an 8-bit input.")
                {
                    VariantParameter = "operation",
                    Variants = new Dictionary<string, ParameterPresentation>
                    {
                        ["erode"] = new(DefaultValue: 3d), ["dilate"] = new(DefaultValue: 3d),
                        ["open"] = new(DefaultValue: 3d), ["close"] = new(DefaultValue: 3d),
                        ["whiteTopHat"] = new(DefaultValue: 15d), ["blackBottomHat"] = new(DefaultValue: 15d),
                        ["gradient"] = new(DefaultValue: 15d)
                    }
                },
                new("kernelHeight", "Kernel Height", "number", 3, 1, 255, 2, Group: "Structuring Element",
                    VisibleWhen: new("operation", ["erode", "dilate", "open", "close", "whiteTopHat", "blackBottomHat", "gradient"]),
                    Description: "Structuring-element height in pixels (odd 1..255, or even for erode/dilate/open/close which adjust to odd and report it in diagnostics). Use 1 with a larger width to process only horizontally. White top-hat, black bottom-hat and gradient reject even heights and require an 8-bit input.")
                {
                    VariantParameter = "operation",
                    Variants = new Dictionary<string, ParameterPresentation>
                    {
                        ["erode"] = new(DefaultValue: 3d), ["dilate"] = new(DefaultValue: 3d),
                        ["open"] = new(DefaultValue: 3d), ["close"] = new(DefaultValue: 3d),
                        ["whiteTopHat"] = new(DefaultValue: 15d), ["blackBottomHat"] = new(DefaultValue: 15d),
                        ["gradient"] = new(DefaultValue: 15d)
                    }
                },
                new("iterations", "Iterations", "number", 1, 1, 10, 1, Group: "Structuring Element",
                    VisibleWhen: new("operation", ["erode", "dilate", "open", "close"]),
                    Description: "How many times erode/dilate/open/close repeats (1..10). Gray top-hat, bottom-hat and gradient always run once."),
                new("shape", "Kernel Shape", "select", "rect", Group: "Structuring Element", Options:
                [
                    new("Rectangle", "rect"),
                    new("Ellipse", "ellipse"),
                    new("Cross", "cross"),
                    new("Custom Matrix", "custom")
                ], VisibleWhen: new("operation", ["erode", "dilate", "open", "close", "whiteTopHat", "blackBottomHat", "gradient"]),
                    Description: "Structuring-element shape: rectangle, ellipse, cross, or custom (defined via customKernelJson)."),
                new("customKernelJson", "Custom Kernel JSON", "text", "", Group: "Advanced",
                    VisibleWhen: new("shape", ["custom"]),
                    Description: "2D JSON binary/integer matrix (odd dimensions, e.g. [[0,1,0],[1,1,1],[0,1,0]]) used when shape=custom.")
                { Advanced = true },
                new("channelPolicy", "Multi-Channel Policy", "select", "auto", Group: "Advanced",
                    Options:
                    [
                        new("Auto (per-channel / gray for top-hat)", "auto"),
                        new("Per-Channel (preserve color)", "perChannel"),
                        new("Convert to Grayscale", "gray"),
                        new("Reject Color Input", "rejectColor")
                    ],
                    Description: "Explicit policy for 3/4-channel inputs: auto, perChannel, convert to gray, or reject non-single-channel inputs.")
                { Advanced = true },
                new("maxSafeKernelSize", "Max Safe Kernel Size (0=off)", "number", 0, 0, 255, 2, Group: "Advanced",
                    Description: "Upper bound on kernel width/height to prevent merging adjacent objects; 0 disables.")
                { Integer = true, Advanced = true },
                new("mergePolicy", "Target Merge Policy", "select", "warn", Group: "Advanced",
                    Options: [new("Warn on merge", "warn"), new("Fail on merge", "fail")],
                    Description: "Action when dilate/close merges connected components or exceeds maxSafeKernelSize.")
                { Advanced = true },
                new("inputMode", "Input Mode", "select", "auto", Group: "Input",
                    VisibleWhen: new("operation", ["erode", "dilate", "open", "close"]), Options:
                    [
                        new("Preserve gray values", "auto"),
                        new("Strict binary (normalize to 0/255)", "binary")
                    ], Description: "How erode/dilate/open/close interprets the input. Preserve gray values (legacy value auto) keeps input intensities and does NOT auto-detect binary images; strict binary requires at most one nonzero value and normalizes pixels to 0/255 before morphology."),
                new("maskSemantics", "Mask Semantics", "select", "nonzero", Group: "Input",
                    VisibleWhen: new("operation", ["erode", "dilate", "open", "close"]), Options:
                    [
                        new("Nonzero semantics (no binary check)", "nonzero"),
                        new("Strict binary (at most one nonzero value)", "binaryOnly")
                    ], Description: "Input validation rule: nonzero accepts any gray levels; binaryOnly rejects input with more than one nonzero value and asks you to threshold first."),
                new("kernelSize", "Kernel Size (legacy)", "number", 3, 1, 31, 2, Group: "Structuring Element",
                    VisibleWhen: new("operation", ["erode", "dilate", "open", "close"]), Internal: true,
                    Description: "Legacy square kernel size kept for old workflows; when present it takes precedence over Kernel Width/Height for erode/dilate/open/close."),
                new("maxPixels", "Max Pixels", "number", 64000000, 1000, 500000000, 1000, Group: "Advanced",
                    Description: "Hard pixel budget checked before the structuring element runs. Exceeding it fails with pixelBudgetExceeded instead of allocating full-size morphology buffers.") { Integer = true }],
            "Image morphology: erode/dilate/open/close for cleanup and gap bridging; white/black top-hat and gradient for gray feature extraction (8-bit input required; color is converted to gray). Kernel width/height can be set independently (e.g. 1x7 or 7x1); erode/dilate/open/close adjust an even kernel to odd and report it, while top-hat/bottom-hat/gradient reject even dimensions. A wired roi takes precedence over the local ROI: morphology runs on the full image (outside-ROI pixels still participate in neighborhoods), then pixels outside ROI are cleared to zero. meanIntensity/minIntensity/maxIntensity/stdIntensity/nonZeroCount/foregroundRatio describe the full output image including cleared outside pixels; roi* outputs describe only the ROI (or the full image when no ROI is set). To fill only enclosed holes without connecting nearby parts, use region.fillHoles instead of a larger close kernel.",
            "builtin",
            new VisionToolCapabilities(SupportsRoi: true, EmitsOverlay: false)),
        new(
            "measure.blobs",
            "Multi Blob",
            "Measurement",
            [ExecIn, new("image", VisionDataType.Image, Required: false), new("domainImage", VisionDataType.DomainImage, Required: false), new("region", VisionDataType.Region, Required: false)],
            [
                new("image", VisionDataType.Image),
                new("count", VisionDataType.Integer),
                new("inputCount", VisionDataType.Integer),
                new("filteredOutCount", VisionDataType.Integer),
                new("truncated", VisionDataType.Boolean),
                new("resultComplete", VisionDataType.Boolean),
                new("emittedArea", VisionDataType.Double),
                new("candidateArea", VisionDataType.Double),
                new("selectedIndex", VisionDataType.Integer, Required: false),
                new("selectionRule", VisionDataType.String, Required: false),
                new("detections", VisionDataType.DetectionList),
                new("x", VisionDataType.Double, Required: false),
                new("y", VisionDataType.Double, Required: false),
                new("area", VisionDataType.Double, Required: false),
                new("radius", VisionDataType.Double, Required: false),
                new("center", VisionDataType.Point2D, Required: false),
                new("circle", VisionDataType.Circle, Required: false),
                new("found", VisionDataType.Boolean, Required: false),
                new("circularity", VisionDataType.Double, Required: false),
                new("width", VisionDataType.Double, Required: false),
                new("height", VisionDataType.Double, Required: false),
                new("blobs", VisionDataType.String, Required: false),
                new("diagnostics", VisionDataType.String), Next
            
                ,new("areaDefinition", VisionDataType.String, Required: false),
                new("circularityDefinition", VisionDataType.String, Required: false),
                new("eulerNumberAvailable", VisionDataType.Boolean, Required: false),
                new("holeCountAvailable", VisionDataType.Boolean, Required: false),
                new("perimeterDefinition", VisionDataType.String, Required: false),
                new("holeCountTotal", VisionDataType.Integer, Required: false),
                new("holeCountsJson", VisionDataType.String, Required: false),
                new("eulerNumbersJson", VisionDataType.String, Required: false),
                new("touchesDomainBoundary", VisionDataType.Boolean),
                new("boundaryTouchingCount", VisionDataType.Integer),
                new("thresholdSensitiveCount", VisionDataType.Integer),
                new("thresholdStabilityJson", VisionDataType.String),
                new("thresholdStabilityDefinition", VisionDataType.String),],
            [
                new("mode", "Blob Mode", "select", "all", Options:
                [new("All Blobs", "all"), new("Largest Blob", "largest")], Group: "Mode", Description: "all returns every filtered blob up to Max Count; largest returns the qualifying blob with the largest area. The filters and Min Area apply in both modes; Max Count, Sort By and Descending are used only by all."),
                new("threshold", "Binary Threshold (0=require binary)", "number", 0, 0, 255, 1, Group: "Input", Description: "0 requires input pixels to contain only background and one foreground value; non-binary input returns inputNotBinary. Positive values explicitly threshold 8-bit gray to 0/255 and record the conversion."),
                new("thresholdStabilityDelta", "Threshold Stability Delta", "number", 1, 0, 64, 1, Group: "Diagnostics", Description: "Probe the matched blob at threshold +/- delta; 0 disables. Reports threshold-sensitive diagnostics, not confidence."),
                new("minArea", "Min Area", "number", 100, 0, 99999999, 10, Group: "Filter", Description: "Minimum accepted area in pixels."),
                new("maxArea", "Max Area", "number", 0, 0, 99999999, 10, Group: "Filter", Description: "0 disables the upper bound."),
                new("minCircularity", "Min Circularity", "number", 0, 0, 1, 0.05, Group: "Filter", Description: "4*pi*A/P^2, 1 = perfect circle."),
                new("minWidth", "Min Width", "number", 0, 0, 99999999, 1, Unit: "px", Group: "Filter", Description: "0 disables the lower bound."),
                new("maxWidth", "Max Width", "number", 0, 0, 99999999, 1, Unit: "px", Group: "Filter", Description: "0 disables the upper bound."),
                new("minHeight", "Min Height", "number", 0, 0, 99999999, 1, Unit: "px", Group: "Filter", Description: "0 disables the lower bound."),
                new("maxHeight", "Max Height", "number", 0, 0, 99999999, 1, Unit: "px", Group: "Filter", Description: "0 disables the upper bound."),
                new("minRectangularity", "Min Rectangularity", "number", 0, 0, 1, 0.05, Group: "Filter", Description: "Area / bounding-box area, 1 = perfect rectangle."),
                new("maxCount", "Max Count", "number", 20, 1, 200, 1, Group: "Sorting", VisibleWhen: new("mode", ["all"]), Description: "Maximum blobs returned after sorting. Used only in All Blobs mode."),
                new("sortBy", "Sort By", "select", "area", Group: "Sorting", Options:
                [
                    new("Area", "area"),
                    new("X (left to right)", "x"),
                    new("Y (top to bottom)", "y"),
                    new("Circularity", "circularity")
                ], VisibleWhen: new("mode", ["all"]), Description: "Field used to rank blobs before Max Count is applied."),
                new("descending", "Descending", "boolean", true, Group: "Sorting", VisibleWhen: new("mode", ["all"]), Description: "Rank largest or highest first; turn off for ascending order.")
            ,
                ],
            "Analyze either all filtered/sorted blobs or only the largest one. The input must be binary — every non-zero pixel counts as foreground — unless threshold is explicitly enabled; non-binary input with threshold=0 returns found=false and reason=inputNotBinary. Connect exactly one of image or domainImage; an optional region or ROI restricts the analysis area without copying the image. detections.index is a post-sort ordinal, not a tracking id across frames. area counts real foreground pixels and excludes holes; circularity, rectangularity and the bounding box come from the filled outer contour, so a ring reads as round while its hole is not counted in area. Filters combine area, circularity, bounding-box width/height and rectangularity (HALCON select_shape style); sorting supports area, X, Y and circularity. Outputs a DetectionList, the selected target geometry and source image; zero blobs is a normal result (count=0). count is the emitted length and inputCount the pre-cap candidate count, so truncated=true means maxCount (default 20) cut the list and more blobs exist than the outputs show. totalArea sums the emitted blobs only — compare count with inputCount before treating it as the whole-scene area. touchesDomainBoundary/boundaryTouchingCount identify emitted blobs with a pixel adjacent to the image or scoped domain boundary; thresholdStabilityJson reports matched-blob area at threshold +/- thresholdStabilityDelta and thresholdSensitiveCount counts changes beyond 5%. These are review diagnostics, never standard confidence.",
            "builtin",
            new VisionToolCapabilities(SupportsRoi: true, EmitsOverlay: true), OutputFrames: [new(NodeOutputFrameSource.ImageInput, InputPort: "image")]),
        new(
            "match.template",
            "Template Match",
            "Matching",
            [ExecIn, new("image", VisionDataType.Image), new("template", VisionDataType.Image, Required: false), new("searchRoi", VisionDataType.Roi, Required: false), new("templateRoi", VisionDataType.Roi, Required: false), new("ignoreRoi", VisionDataType.Roi, Required: false)],
            [
                new("found", VisionDataType.Boolean),
                new("score", VisionDataType.Double),
                new("bestScore", VisionDataType.Double, Required: false),
                new("secondBestScore", VisionDataType.Double, Required: false),
                new("scoreMargin", VisionDataType.Double, Required: false),
                new("scoreThreshold", VisionDataType.Double, Required: false),
                new("confidence", VisionDataType.Double, Required: false),
                new("ambiguity", VisionDataType.Double, Required: false),
                new("ambiguityScore", VisionDataType.Double, Required: false),
                new("isUnique", VisionDataType.Boolean, Required: false),
                new("candidateCount", VisionDataType.Integer, Required: false),
                new("position", VisionDataType.Point2D, Required: false),
                new("inlierCount", VisionDataType.Integer, Required: false),
                new("overlap", VisionDataType.Double, Required: false),
                new("occlusionRatio", VisionDataType.Double, Required: false),
                new("algorithmBackend", VisionDataType.String, Required: false),
                new("reason", VisionDataType.String, Required: false),
                new("candidatesJson", VisionDataType.String, Required: false),
                new("coordinateFrame", VisionDataType.String, Required: false),
                new("unit", VisionDataType.String, Required: false),
                new("diagnosticsJson", VisionDataType.String, Required: false),
                new("angle", VisionDataType.Double, Required: false),
                new("x", VisionDataType.Double, Required: false),
                new("y", VisionDataType.Double, Required: false),
                new("center", VisionDataType.Point2D, Required: false),
                new("rectangle", VisionDataType.Rectangle2D, Required: false),
                new("scale", VisionDataType.Double, Required: false),
                new("scoreMap", VisionDataType.Image, Required: false),
                new("scoreMapStack", VisionDataType.Image, Required: false),
                new("count", VisionDataType.Integer),
                new("detections", VisionDataType.DetectionList),
                new("pyramidLevels", VisionDataType.Double, Required: false),
                new("nmsSuppressedCount", VisionDataType.Double, Required: false),
                new("nmsSoftDecayedCount", VisionDataType.Double, Required: false),
                new("nmsMode", VisionDataType.String, Required: false),
                new("ignoreMode", VisionDataType.String, Required: false),
                new("scaleSearch", VisionDataType.String, Required: false),
                new("scoreMapEmitted", VisionDataType.Boolean, Required: false),
                new("modelCacheHit", VisionDataType.Boolean, Required: false),
                new("templateSource", VisionDataType.String, Required: false),
                new("templatePriority", VisionDataType.String, Required: false),
                new("suppressedCount", VisionDataType.Integer, Required: false),
                new("suppressionReasonsJson", VisionDataType.String, Required: false),
                new("hardIgnoredCount", VisionDataType.Integer, Required: false),
                new("softIgnoredCount", VisionDataType.Integer, Required: false),
                new("softIgnoreMeanWeight", VisionDataType.Double, Required: false),
                new("polarityMode", VisionDataType.String, Required: false),
                new("angleSpanDeg", VisionDataType.Double, Required: false),
                new("subpixelMethod", VisionDataType.String, Required: false),
                new("scoringMode", VisionDataType.String, Required: false),
                new("scoreRangeMin", VisionDataType.Double, Required: false),
                new("scoreRangeMax", VisionDataType.Double, Required: false),
                new("scoreDirection", VisionDataType.String, Required: false),
                new("templateVariance", VisionDataType.Double, Required: false),
                new("validMaskRatio", VisionDataType.Double, Required: false),
                new("scoreGap", VisionDataType.Double, Required: false),
                new("peakToSecondPeakRatio", VisionDataType.Double, Required: false),
                new("degenerateResponseCount", VisionDataType.Integer, Required: false),
                new("matchRegionArea", VisionDataType.Double, Required: false),
                new("validOverlapRatio", VisionDataType.Double, Required: false),
                new("scoreMapValidMin", VisionDataType.Double, Required: false),
                new("scoreMapValidMax", VisionDataType.Double, Required: false),
                new("scoreMapValidWidth", VisionDataType.Integer, Required: false),
                new("scoreMapValidHeight", VisionDataType.Integer, Required: false),
                new("diagnostics", VisionDataType.String),
                Next
            ],
            [
                new("templatePath", "Template File", "text", string.Empty, Group: "Model", Description: "Lowest-priority source, used only when the template port is disconnected and templateAssetId is empty. Priority is input port > asset id/version > file path."),
                new("templateAssetId", "Template Asset", "text", string.Empty, Group: "Model", Description: "Optional template-image asset id (kind=template). Used when the template port is disconnected and takes precedence over Template File; a missing asset fails instead of falling back. Asset id/version are part of the NCC cache key."),
                new("templateAssetVersion", "Template Asset Version", "number", 0, 0, 1000000, 1, Group: "Model", Description: "0 loads the asset's latest version; a positive number pins an immutable version."),
                new("angleRangeDeg", "Angle Range (deg)", "number", 0, 0, 180, 1, Unit: "deg", Group: "Rotation", Description: "Legacy symmetric half-width. When Search Start and End are both 0, a positive Angle Range still opens +/- that window. Set Angle Range to 0 when using an explicit Start/End window (including a true zero-only search)."),
                new("searchAngleStartDeg", "Search Start Angle", "number", 0, -180, 180, 1, Unit: "deg", Group: "Rotation", Description: "Lower angle bound (HALCON find_ncc_model style). Default 0; with End also 0, Angle Range still applies as +/- half-width. Set both Start/End for asymmetric windows."),
                new("searchAngleEndDeg", "Search End Angle", "number", 0, -180, 180, 1, Unit: "deg", Group: "Rotation", Description: "Upper angle bound. Must be >= Search Start. Together with Start, overrides the legacy Angle Range when either bound is non-zero (or Angle Range is 0)."),
                new("angleStepDeg", "Search Angle Step", "number", 5, 0.5, 30, 0.5, Unit: "deg", Group: "Rotation", Description: "Angular search step in degrees inside the configured angle range."),
                new("pyramidLevels", "Pyramid Levels (0=auto)", "number", 0, 0, 8, 1, Group: "Rotation", Description: "0 derives a coarse-to-fine pyramid from the template size. 1 forces single-level search; models are cached by pixel content, levels, angle coverage and polarity."),
                new("parameterSource", "Parameter Source", "select", "manual", Options:
                [
                    new("Manual (engineer-set values)", "manual"),
                    new("Automatic (JLVision determine once per template)", "auto")
                ], Group: "Auto Tune", Description: "manual keeps existing NCC recipes unchanged. auto calls determine_ncc_model_params once per template (cached by templatePath+mtime, or by a sampled pixel fingerprint for port templates) and overrides Pyramid Levels and Angle Step before CreateNccModel. The find path is untouched."),
                new("autoTuneProfile", "Auto Tune Profile", "select", "balanced", Options:
                [
                    new("Balanced", "balanced"),
                    new("Speed (one level less, coarser step)", "speed"),
                    new("Accuracy (one level more, finer step)", "accuracy")
                ], Group: "Auto Tune", VisibleWhen: new("parameterSource", ["auto"]), Description: "Post-adjusts the native recommendation inside the pyramid-level budget."),
                new("autoTuneLockedParams", "Locked Parameters", "text", "", Group: "Auto Tune", VisibleWhen: new("parameterSource", ["auto"]), Description: "Comma-separated parameters the auto tune must not override: num_levels, angle_step. Locked values keep the node's current setting."),
                new("ignorePolarity", "Ignore Polarity", "boolean", false, Group: "Matching", Description: "When true, CreateNccModel uses ignore_global_polarity so light/dark inverted copies can still match. Default use_polarity requires the same contrast polarity as the template."),
                new("emitScoreMap", "Emit Score Map", "boolean", false, Group: "Diagnostics", Description: "When true, emit an 8-bit OpenCV unit-scale NCC response image on scoreMap (full scene size, template top-left convention). Angle comes from scoreMapAngleMode. Not the JLVision pyramid search surface. Default off for speed."),
                new("scoreMapAngleMode", "Score Map Angle", "select", "zero", Group: "Diagnostics", VisibleWhen: new("emitScoreMap", ["true"]), Options:
                [
                    new("0 deg (PD-5)", "zero"),
                    new("Best matched angle", "matched"),
                    new("Search window midpoint", "searchMid"),
                    new("Multi-angle stack", "stack")
                ], Description: "Rotation of the OpenCV diagnostic template. stack samples the search angle window into up to scoreMapStackMaxPlanes planes, emits scoreMap as a max projection and scoreMapStack as a vertical montage. Still discrete unit-scale planes — not a JLVision pyramid cube."),
                new("scoreMapStackMaxPlanes", "Score Map Stack Planes", "number", 9, 1, 17, 1, Group: "Diagnostics", VisibleWhen: new("emitScoreMap", ["true"]), Description: "Max planes when Score Map Angle is stack. Actual count is min(this, samples implied by angle step across the search window), at least 2 when the window has span."),
                new("scoreMapWeighting", "Score Map Weighting", "select", "canvas", Group: "Diagnostics", VisibleWhen: new("emitScoreMap", ["true"]), Options:
                [
                    new("Canvas post (PD-5/6)", "canvas"),
                    new("OpenCV template mask", "templateMask")
                ], Description: "canvas: MatchTemplate then apply scene ignoreRoi on the canvas. templateMask: true OpenCV MatchTemplate(..., mask) using templateRoi (or all-ones). Scene ignoreRoi is still applied afterward. Diagnostic only — not the JLVision FindNccModel path."),
                new("ignoreMode", "Ignore Mode", "select", "hard", Group: "Ignore Region", Options:
                [
                    new("Hard (ReduceDomain)", "hard"),
                    new("Soft (mean-lerp + score weight)", "soft")
                ], Description: "Default hard uses JLVision ReduceDomain + reject centers inside ignoreRoi. soft is explicit engine-managed mean-lerp (not JL soft-NCC): lerp ignored pixels toward scene mean by (1-ignoreSoftWeight), optional feather, and multiply candidate scores by residual weight."),
                new("ignoreSoftWeight", "Ignore Soft Weight", "number", 0, 0, 1, 0.05, Group: "Ignore Region", VisibleWhen: new("ignoreMode", ["soft"]), Description: "Residual weight inside ignoreRoi when Ignore Mode is soft (0 ≈ full mean-fill / score suppress; 1 ≈ no ignore). Ignored for hard mode."),
                new("ignoreFeatherPx", "Ignore Feather (px)", "number", 0, 0, 64, 1, Unit: "px", Group: "Ignore Region", VisibleWhen: new("ignoreMode", ["soft"]), Description: "Gaussian feather on the soft weight mask / score-map weights. 0 = sharp soft edge. Hard mode ignores this."),
                new("minScore", "Min Score", "number", 0.5, 0, 1, 0.01, Group: "Matching", Description: "Minimum match score (0..1, higher is better) for a match to be reported as found. Applies to all scoring modes (zncc, ncc, sqdiff)."),
                new("method", "Method", "select", "ccoeff-normed", Group: "Matching", Options:
                [
                    new("ZNCC (zero-mean normalized correlation)", "ccoeff-normed"),
                    new("NCC (raw-intensity normalized correlation)", "ncc"),
                    new("SQDIFF (1 - normalized SSD)", "sqdiff"),
                    new("Legacy alias: ZNCC", "zncc"),
                    new("Legacy alias: SQDIFF", "sqdiff-normed")
                ], Description: "Scoring mode. All modes output 0..1 with higher-is-better: zncc = zero-mean normalized cross-correlation (JLVision FindNccModel, invariant to linear brightness/contrast changes); ncc = raw-intensity cosine similarity dot/sqrt(sum(a^2)*sum(t^2)) (contrast-gain invariant, brightness-offset sensitive); sqdiff = 1 - sum((a-t)^2)/sqrt(sum(a^2)*sum(t^2))."),
                new("templateMode", "Template Mode", "select", "gray", Group: "Matching", Options:
                [
                    new("Gray template", "gray"),
                    new("Edge template (Canny)", "edge")
                ], Description: "gray matches grayscale intensities. edge converts both scene and template to binary Canny edge maps before scoring (more robust to illumination changes, less discriminative for textureless shapes)."),
                new("edgeLowThreshold", "Edge Low Threshold", "number", 50, 0, 255, 1, Unit: "gray", Group: "Edge", VisibleWhen: new("templateMode", ["edge"]), Description: "Canny low hysteresis threshold used when Template Mode is edge (0..255, <= high threshold)."),
                new("edgeHighThreshold", "Edge High Threshold", "number", 150, 0, 255, 1, Unit: "gray", Group: "Edge", VisibleWhen: new("templateMode", ["edge"]), Description: "Canny high hysteresis threshold used when Template Mode is edge (0..255, >= low threshold)."),
                new("subpixel", "Subpixel Refinement", "boolean", true, Group: "Matching", Description: "Enables JLVision FindNccModel subpixel pose refinement. When false the native search runs without subpixel refinement and subpixelMethod reports none."),
                new("lowTexturePolicy", "Low Texture Policy", "select", "downgrade", Group: "Robustness", Options:
                [
                    new("Downgrade (reject zero variance, penalize low texture)", "downgrade"),
                    new("Error (fail on degenerate template)", "error"),
                    new("Allow (no guard)", "allow")
                ], Description: "Behavior when the valid template mask area has zero variance (solid-color template) or variance below minTemplateVariance. downgrade rejects zero-variance templates (found=false, reason=template-variance-zero) and multiplies scores by variance/minTemplateVariance; error throws; allow runs unmodified."),
                new("minTemplateVariance", "Min Template Variance", "number", 0, 0, 65025, 1, Group: "Robustness", Description: "0 disables the low-texture penalty. A positive value penalizes or rejects templates whose valid-mask variance is below this threshold according to lowTexturePolicy."),
                new("occlusionThreshold", "Occlusion Residual Threshold", "number", 25, 0, 255, 1, Unit: "gray", Group: "Diagnostics", Description: "Residual threshold in gray levels after least-squares brightness/contrast alignment when estimating occlusionRatio. Lower values flag smaller intensity deviations as occluded."),
                new("maxTargets", "Max Targets", "number", 1, 1, 50, 1, Group: "Multi-target", Description: "Accepted matches. found/score/x/y/angle stay the best match. Default 1 keeps older single-result workflows."),
                new("minCenterDistance", "Min Center Distance", "number", 0, 0, 10000, 1, Unit: "px", Group: "Multi-target", Description: "0 keeps every accepted center. A positive distance drops a later match whose center is closer than this to a better one."),
                new("duplicateOverlapThreshold", "Duplicate Box IoU Threshold (0=off)", "number", 0.3, 0, 1, 0.01, Group: "Multi-target", Description: "IoU gate for multi-match NMS on axis-aligned boxes. hard: drop later overlaps; soft: linear Soft-NMS decay score*=(1-IoU). 0 disables overlap NMS (center distance still applies)."),
                new("minScoreMargin", "Min Score Margin (Uniqueness)", "number", 0.05, 0, 1, 0.01, Group: "Multi-target", Description: "Minimum bestScore - secondBestScore margin required for isUnique=true when a distinct runner-up candidate exists."),
                new("maxAmbiguityScore", "Max Ambiguity Score (Uniqueness)", "number", 0.92, 0, 1, 0.01, Group: "Multi-target", Description: "Maximum secondBestScore / bestScore ratio allowed for isUnique=true when a distinct runner-up candidate exists."),
                new("nmsMode", "NMS Mode", "select", "hard", Group: "Multi-target", Options:
                [
                    new("Hard (drop overlaps)", "hard"),
                    new("Soft (linear Soft-NMS)", "soft")
                ], Description: "Default hard prefers JLVision FindNccModel MaxOverlap for primary multi-match dedupe, with a light AABB fine pass. soft (advanced): raise native MaxOverlap and apply linear Soft-NMS in C#. AABB IoU only; not oriented-box NMS."),
                new("nmsSortKey", "Rank / Sort Key", "select", "score", Group: "Multi-target", Options:
                [
                    new("Score only", "score"),
                    new("Score then |angle|", "scoreThenAbsAngle"),
                    new("Score then |scale-1|", "scoreThenScale")
                ], Description: "Candidate order before NMS. scoreThenAbsAngle prefers nearer 0 deg on ties; scoreThenScale prefers nearer 100% scale. Primary key is always match score (after soft-ignore weight)."),
                new("nmsAngleToleranceDeg", "NMS Angle Tolerance (0=off)", "number", 0, 0, 180, 1, Unit: "deg", Group: "Multi-target", Description: "Angle-aware suppress: when >0, IoU NMS only applies if |delta angle| is within this tolerance (circular). Distinct orientations at the same place can both survive. 0 = classic angle-blind IoU."),
                new("scaleMinPercent", "Scale Min", "number", 100, 50, 200, 1, Unit: "%", Group: "Scale", Description: "Uniform scale is a discrete resampled NCC search, not a continuous scaled model. 100 with Scale Max 100 keeps the original single-scale search. Use match.shape for trained scale."),
                new("scaleMaxPercent", "Scale Max", "number", 100, 50, 200, 1, Unit: "%", Group: "Scale", Description: "Largest uniform scale to resample. Must be greater than or equal to Scale Min."),
                new("scaleStepPercent", "Scale Search Step", "number", 10, 1, 50, 1, Unit: "%", Group: "Scale", Description: "Ignored when min and max are both 100. At most 41 samples; widen the step or narrow the range if the search is rejected.")
            ,
                new("timeoutMs", "Timeout (ms)", "number", 0, 0, 3600000, 100, Unit: "ms", Group: "Limits", Description: "Wall-clock deadline for one match call. 0 disables the explicit timeout; when exceeded the node returns found=false with reason=timeout instead of failing the run."),
                new("computeBudgetMs", "Compute Budget (ms)", "number", 0, 0, 3600000, 100, Unit: "ms", Group: "Limits", Description: "Compute-time budget for one match call. 0 disables it; when exceeded the node returns found=false with reason=compute-budget-exceeded. When both budgets are set the smaller one wins."),
                new("diagnosticsLevel", "Diagnostics Level", "select", "standard", Group: "Diagnostics", Options: [new("Minimal", "minimal"), new("Standard", "standard"), new("Verbose", "verbose")], Description: "Controls how many fields are included in the diagnostics JSON payload."),
                ],
            "JLVision cached NCC pyramid matching (CreateNccModel / FindNccModel) with explicit ZNCC/NCC/SQDIFF scoring (all 0..1, higher-is-better), optional edge templates, subpixel refinement, template mask, discrete scale search and multi-target NMS. Wire: scene image + template port or templatePath; optional templateRoi (ReduceDomain before create), searchRoi, ignoreRoi; outputs found/score/pose/detections plus templateVariance, validMaskRatio, scoreGap, peakToSecondPeakRatio, degenerateResponseCount, matchRegionArea, validOverlapRatio, occlusionRatio and scoreMap valid range. Low-texture/solid templates are rejected or penalized by lowTexturePolicy/minTemplateVariance; occlusionRatio estimates residual coverage after brightness/contrast fit. algorithmBackend=jlvision. Explicit-only engine extras: soft ignoreMode (mean-lerp, not JL soft-NCC) and Soft-NMS; scale search is discrete resampled models; scoreMap is diagnostic OpenCV unit-scale planes, not a JLVision pyramid score cube. No clutter/deformation/continuous scaled NCC — use match.shape. angle is CCW template-to-image. found=false: low score, outside angle window, ignoreRoi blocks, degenerate template, or missing template.",
            "builtin",
            new VisionToolCapabilities(SupportsRoi: false, EmitsOverlay: true, Deterministic: false)),
        new(
            "feature.edge",
            "Edge / Canny",
            "Feature",
            [ExecIn, new("image", VisionDataType.Image)],
            [new("image", VisionDataType.Image), new("edgeCount", VisionDataType.Integer), new("found", VisionDataType.Boolean), new("chainCount", VisionDataType.Integer), new("emittedChainCount", VisionDataType.Integer, Required: false), new("truncated", VisionDataType.Boolean, Required: false), new("longestChain", VisionDataType.Integer), new("chains", VisionDataType.String), new("diagnostics", VisionDataType.String), Next],
            [
                new("lowThreshold", "Low Threshold", "number", 50, 0, 255, 1, Unit: "gray", Group: "Edge", Description: "Canny low hysteresis threshold (0..255, <= highThreshold)."),
                new("highThreshold", "High Threshold", "number", 150, 0, 255, 1, Unit: "gray", Group: "Edge", Description: "Canny high hysteresis threshold (0..255, >= lowThreshold)."),
                new("blurSize", "Blur Kernel (0=off)", "number", 0, 0, 7, 2, Unit: "px", Group: "Edge", Description: "Optional Gaussian pre-blur; must be 0, 3, 5, or 7."),
                new("subpixel", "Subpixel Chain Points", "boolean", false, Group: "Edge", Description: "Refine chain points along the local gradient (parabolic peak interpolation) and include them in the chains JSON, stride-sampled to at most 200 points per chain."),
                new("maxPixels", "Max Pixels", "number", 50000000, 1, 500000000, 1000, Unit: "px", Group: "Limits", Description: "Reject images above this pixel count before allocating Canny buffers; empty images and non-8-bit depths fail with stable diagnostics.")


                ],
            "Canny edge extraction with chain analysis and optional image ROI. Returns binary edge image plus chains JSON (optional subpixel points). Thresholds must satisfy 0≤low≤high≤255. Denoise first when noisy; no chains → count 0.",
            "builtin",
            new VisionToolCapabilities(SupportsRoi: true, EmitsOverlay: false)),
        new(
            "feature.line",
            "Line Finder",
            "Feature",
            [ExecIn, new("image", VisionDataType.Image)],
            [
                new("image", VisionDataType.Image),
                new("found", VisionDataType.Boolean),
                new("line", VisionDataType.Line2D, Required: false),
                new("length", VisionDataType.Double, Required: false),
                new("angle", VisionDataType.Double, Required: false),
                new("rmsError", VisionDataType.Double, Required: false),
                new("confidence", VisionDataType.Double, Required: false),
                new("count", VisionDataType.Integer),
                new("candidateCount", VisionDataType.Integer),
                new("truncated", VisionDataType.Boolean, Required: false), new("roiTouchCount", VisionDataType.Integer, Required: false), new("roiTouchLinesJson", VisionDataType.String, Required: false),
                new("lines", VisionDataType.String), new("diagnostics", VisionDataType.String), Next
            
                ,new("mergedCount", VisionDataType.Integer, Required: false),],
            [
                new("houghThreshold", "Minimum Edge Evidence", "number", 45, 1, 500, 1, Group: "Detection", Description: "Hough accumulator threshold for line votes."),
                new("minLength", "Min Length", "number", 60, 1, 4000, 1, Unit: "px", Group: "Detection", Description: "Minimum accepted line length in pixels."),
                new("maxGap", "Max Gap", "number", 12, 0, 1000, 1, Unit: "px", Group: "Detection", Description: "Maximum gap bridged when merging collinear segments."),
                new("cannyLow", "Canny Low Threshold", "number", 50, 0, 255, 1, Unit: "gray", Group: "Edge", Description: "Canny low hysteresis threshold."),
                new("cannyHigh", "Canny High Threshold", "number", 150, 0, 255, 1, Unit: "gray", Group: "Edge", Description: "Canny high hysteresis threshold."),
                new("maxLines", "Max Lines", "number", 10, 1, 100, 1, Group: "Detection", Description: "Maximum lines returned."),
                new("angleToleranceDeg", "Collinear Angle Tolerance", "number", 5, 0.5, 45, 0.5, Unit: "deg", Group: "Merging", Description: "Angle clustering tolerance in degrees."),
                new("distanceTolerance", "Collinear Distance Tolerance", "number", 6, 0, 1000, 1, Unit: "px", Group: "Merging", Description: "Distance clustering tolerance in pixels.")
            ,


                ],
            "Multi-line finder: edges → Hough/LSD → collinear merge → JLVision point-set line fit. Wire: image → primary line/length/angle plus lines JSON (RMS/inliers). Key params: houghThreshold, minLength, maxGap, Canny thresholds, maxLines, collinear tolerances. found=false when nothing qualifies (does not throw).",
            "builtin",
            new VisionToolCapabilities(SupportsRoi: true, EmitsOverlay: true)),
        new(
            "feature.circle",
            "Circle Finder",
            "Feature",
            [ExecIn, new("image", VisionDataType.Image)],
            [
                new("image", VisionDataType.Image),
                new("found", VisionDataType.Boolean),
                new("circle", VisionDataType.Circle, Required: false),
                new("center", VisionDataType.Point2D, Required: false),
                new("radius", VisionDataType.Double, Required: false),
                new("rmsError", VisionDataType.Double, Required: false),
                new("coverageDeg", VisionDataType.Double, Required: false),
                new("confidence", VisionDataType.Double, Required: false),
                new("count", VisionDataType.Integer),
                new("candidateCount", VisionDataType.Integer),
                new("refinedCount", VisionDataType.Integer, Required: false), new("houghFallbackCount", VisionDataType.Integer, Required: false), new("qualityRejectedCount", VisionDataType.Integer, Required: false), new("reasonCode", VisionDataType.String, Required: false),
                new("truncated", VisionDataType.Boolean, Required: false),
                new("circles", VisionDataType.String), new("diagnostics", VisionDataType.String), Next
            ],
            [
                new("minRadius", "Min Radius", "number", 15, 1, 5000, 1, Unit: "px", Group: "Geometry", Description: "Smallest circle radius to detect, in pixels."),
                new("maxRadius", "Max Radius", "number", 180, 1, 5000, 1, Unit: "px", Group: "Geometry", Description: "Largest circle radius to detect, in pixels."),
                new("minDist", "Min Center Distance", "number", 40, 1, 5000, 1, Unit: "px", Group: "Detection", Description: "Minimum distance between detected circle centers; closer candidates are suppressed."),
                new("edgeThreshold", "Edge Threshold", "number", 100, 1, 500, 1, Group: "Detection", Description: "Canny high threshold used to build the edge map for circle detection."),
                new("centerThreshold", "Center Threshold", "number", 24, 1, 500, 1, Group: "Detection", Description: "Accumulator threshold for circle centers; lower values detect more, weaker circles."),
                new("blurSize", "Blur Kernel", "number", 9, 3, 15, 2, Unit: "px", Group: "Detection", Description: "Gaussian pre-blur kernel; must be odd (3-15)."),
                new("refineBand", "Refinement Band", "number", 3, 0.5, 25, 0.5, Unit: "px", Group: "Refinement", Description: "Edge points within this radial distance of a candidate are used for the geometric circle refit."),
                new("maxCircles", "Max Circles", "number", 10, 1, 100, 1, Group: "Detection", Description: "Maximum number of circles returned after ranking by inlier support.")
            ,


                
                new("maxRmsError", "Max Rms Error", "number", 0, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("minCoverageDeg", "Min Coverage Deg", "number", 0, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("minInliers", "Min Inliers", "number", 0, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability.") { Integer = true },],
            "Detect multiple circles: candidates are refined against Canny edge points with a robust geometric circle fit and ranked by inlier support (not largest radius). Returns found=false when no circle qualifies; circles JSON lists center, radius, RMS error and inliers per circle.",
            "builtin",
            new VisionToolCapabilities(SupportsRoi: true, EmitsOverlay: true)),
        new(
            "measure.caliper",
            "Caliper Edge",
            "Measurement",
            [ExecIn, new("image", VisionDataType.Image), new("searchLine", VisionDataType.Line2D, Required: false), new("transform", VisionDataType.Transform2D, Required: false), new("roi", VisionDataType.Roi, Required: false)],
            [
                new("image", VisionDataType.Image),
                new("found", VisionDataType.Boolean),
                new("point", VisionDataType.Point2D, Required: false),
                new("strength", VisionDataType.Double, Required: false),
                new("fitError", VisionDataType.Double, Required: false),
                new("sampleCount", VisionDataType.Integer, Required: false),
                new("searchLine", VisionDataType.Line2D),
                new("requestedSearchLine", VisionDataType.Line2D),
                new("effectiveSearchLine", VisionDataType.Line2D),
                new("clippedLengthRatio", VisionDataType.Double),
                new("filterBackend", VisionDataType.String),
                new("effectiveSigma", VisionDataType.Double),
                new("fallbackReason", VisionDataType.String),
                new("candidateCount", VisionDataType.Integer),
                new("ambiguous", VisionDataType.Boolean),
                new("edgeQuality", VisionDataType.Double, Required: false),
                new("edgeSignalToNoise", VisionDataType.Double, Required: false),
                new("positionUncertainty", VisionDataType.Double, Required: false),
                new("strengthMargin", VisionDataType.Double, Required: false),
                new("runnerUpPoint", VisionDataType.Point2D, Required: false),
                new("reason", VisionDataType.String),
                new("edgeModelUsed", VisionDataType.String, Required: false),
                new("diagnostics", VisionDataType.String), Next
            
                ,new("contrastUnit", VisionDataType.String, Required: false),
                new("effectiveSampleWidth", VisionDataType.Integer, Required: false),
                new("fallbackUsed", VisionDataType.Boolean, Required: false),
                new("normalizationMode", VisionDataType.String, Required: false),
                new("searchLineSource", VisionDataType.String, Required: false),
                new("sourceBitDepth", VisionDataType.Integer, Required: false),
                new("rankedCandidatesJson", VisionDataType.String, Required: false),
                new("detectedPolarity", VisionDataType.String, Required: false),
                new("polarityConfidence", VisionDataType.Double, Required: false),
                new("glareDetected", VisionDataType.Boolean, Required: false),
                new("glareSaturatedRatio", VisionDataType.Double, Required: false),
                new("blurCompensated", VisionDataType.Boolean, Required: false),
                new("blurSigma", VisionDataType.Double, Required: false),
                new("qualityPassed", VisionDataType.Boolean, Required: false),
                new("failureCategory", VisionDataType.String, Required: false),
                new("verdict", VisionDataType.String, Required: false),],
            [
                new("startX", "Start X", "number", 120, -10000000, 10000000, 1, Unit: "px", Group: "Search Line", Description: "Search-line start X in pixels.") { OverriddenByPorts = ["searchLine"] },
                new("startY", "Start Y", "number", 240, -10000000, 10000000, 1, Unit: "px", Group: "Search Line", Description: "Search-line start Y in pixels.") { OverriddenByPorts = ["searchLine"] },
                new("endX", "End X", "number", 520, -10000000, 10000000, 1, Unit: "px", Group: "Search Line", Description: "Search-line end X in pixels.") { OverriddenByPorts = ["searchLine"] },
                new("endY", "End Y", "number", 240, -10000000, 10000000, 1, Unit: "px", Group: "Search Line", Description: "Search-line end Y in pixels.") { OverriddenByPorts = ["searchLine"] },
                new("sampleWidth", "Projection Length", "number", 5, 1, 99, 2, Unit: "px", Group: "Sampling",
                    Description: "The projection width must be odd; even values are rounded up to the next odd value (for example, 4 becomes 5)."),
                new("edgeThreshold", "Edge Threshold", "number", 12, 0, 255, 1, Unit: "gray", Group: "Sampling", Description: "Minimum edge strength to accept a caliper hit."),
                new("polarity", "Polarity", "select", "Any", Options:
                [
                    new("Any", "Any"),
                    new("Rising", "Rising"),
                    new("Falling", "Falling")
                ], Group: "Sampling", Description: "Edge polarity (dark-to-light, light-to-dark, or either)."),
                new("direction", "Direction", "select", "strongest", Options:
                [
                    new("Strongest", "strongest"),
                    new("First from start", "firstfromstart"),
                    new("First from end", "firstfromend"),
                    new("Closest to profile center", "closestcenter"),
                    new("Nearest theoretical edge", "nearesttheory"),
                    new("Historical edge", "historical"),
                    new("Continuity hint", "continuity")
                ], Group: "Sampling", Description: "Scan direction along the search geometry. closestcenter/nearesttheory/historical/continuity select the candidate nearest the supplied reference."),
                new("refine", "Refine", "select", "parabolic", Options:
                [
                    new("Parabolic (subpixel)", "parabolic"),
                    new("No parabolic refinement", "none"),
                    new("ESF (erf)", "esf"),
                    new("Centroid", "centroid"),
                    new("Gaussian gradient", "gaussian"),
                    new("Sigmoid", "sigmoid"),
                    new("Adaptive", "adaptive"),
                    new("Auto", "auto")
                ], Group: "Sampling", Description: "Subpixel edge localization model. esf/centroid/gaussian/sigmoid fit a local model; adaptive picks the best normalized-residual model; edgeModelUsed reports the actual model."),
                new("expectedEdgePosition", "Expected Edge Position", "number", 0, -10000000, 10000000, 0.1, Unit: "px", Group: "Sampling",
                    Description: "Reference distance along the search line for direction=nearesttheory or as fallback for continuity/historical."),
                new("historicalEdgePositionsJson", "Historical Edge Positions JSON", "text", "", Group: "Sampling",
                    Description: "JSON array of historical edge distances along the search line for direction=historical."),
                new("centerPosition", "Center Position Override", "number", 0, -10000000, 10000000, 0.1, Unit: "px", Group: "Sampling",
                    Description: "Optional profile coordinate treated as center for direction=closestcenter (0 uses the profile midpoint)."),
                new("continuityHint", "Continuity Hint", "number", 0, -10000000, 10000000, 0.1, Unit: "px", Group: "Sampling",
                    Description: "Expected edge distance for direction=continuity (overrides expectedEdgePosition when set). The UI default 0 means no hint; pass a real profile distance to activate."),
                new("sigma", "Sigma", "number", 1, 0.4, 100, 0.1, Group: "Sampling", Description: "Gaussian smoothing sigma of the native 1D edge filter. Larger values suppress noise but can blur closely spaced edges; profiles shorter than 8 samples use a managed gradient fallback that ignores sigma. The default 1 preserves previous behavior."),
                new("ambiguityMargin", "Ambiguity Margin (0=off)", "number", 0, 0, 255, 0.5, Group: "Sampling",
                    Description: "When the runner-up edge with the same polarity is within this strength margin, found=false with reason=ambiguous-edge and no point is emitted, so noise cannot silently switch the measured edge."),
                new("diagnosticsLevel", "Diagnostics Level", "select", "standard", Options: [new("Minimal", "minimal"), new("Standard", "standard"), new("Verbose", "verbose")], Description: "Diagnostic detail level."),
                new("inputBitDepth", "Input Bit Depth (0=auto)", "number", 0, 0, 16, 1, Group: "Sampling",
                    Description: "Declares the source bit depth when a 16-bit image has been normalized. 0 auto-detects; sourceBitDepth/normalizationMode/contrastUnit=normalized-8bit record the effective contract.") { Integer = true }
            ],
            "Single-caliper grayscale edge location along a configurable search line. Measurements use 8-bit grayscale; UInt16 input is scaled linearly from its full range to 0..255. Select edge polarity and search order, refine to subpixel, and optionally mask with ROI. No qualified edge returns found=false. Optional rigid px-to-px transform maps reference searchLine/endpoint parameters and sampling direction into the current image. filterBackend/effectiveSigma/fallbackReason state whether the profile actually used the Gaussian filter or fell back to the managed local gradient for short (<8 sample) segments, where sigma is ignored; short/long segment counts are recorded in diagnostics.",
            "builtin",
            new VisionToolCapabilities(SupportsRoi: true, EmitsOverlay: true), RoiImageBindings: [new("roi", "image")]),
        new(
            "measure.rotatedRect",
            "Rotated Rectangle",
            "Measurement",
            [ExecIn, new("image", VisionDataType.Image), new("previousAngle", VisionDataType.Double, Required: false)],
            [
                new("image", VisionDataType.Image),
                new("rectangle", VisionDataType.Rectangle2D),
                new("center", VisionDataType.Point2D),
                new("pose", VisionDataType.Pose2D),
                new("angle", VisionDataType.Double),
                new("width", VisionDataType.Double),
                new("height", VisionDataType.Double),
                new("area", VisionDataType.Double),
                new("aspectRatio", VisionDataType.Double),
                new("candidateCount", VisionDataType.Integer),
                new("filteredCount", VisionDataType.Integer),
                new("selectedIndex", VisionDataType.Integer),
                new("selectionRule", VisionDataType.String),
                new("unit", VisionDataType.String),
                new("dimensionalUseAllowed", VisionDataType.Boolean),
                new("roiApplied", VisionDataType.Boolean), new("touchesRoiBoundary", VisionDataType.Boolean),
                new("roiBoundaryDistancePx", VisionDataType.Double, Required: false),
                new("roiBoundaryBasis", VisionDataType.String), new("roiTouchReason", VisionDataType.String),
                new("diagnostics", VisionDataType.String), Next
                ,new("dimensionalUseBlockedReason", VisionDataType.String, Required: false),
                new("angleMod180", VisionDataType.Double, Required: false),
                new("angleConvention", VisionDataType.String, Required: false),
                new("continuousAngleDeg", VisionDataType.Double, Required: false),
                new("angleDeltaDeg", VisionDataType.Double, Required: false),
                new("angleReferenceUsed", VisionDataType.Boolean, Required: false),
                new("length", VisionDataType.Double, Required: false),
                new("breadth", VisionDataType.Double, Required: false),
                new("corners", VisionDataType.PointList, Required: false),
                new("cornersJson", VisionDataType.String, Required: false),
                new("cornerOrder", VisionDataType.String, Required: false),
                new("outerBox", VisionDataType.Rectangle2D, Required: false),
                new("innerBox", VisionDataType.Rectangle2D, Required: false),
                new("rectangularity", VisionDataType.Double, Required: false),
                new("deviationRms", VisionDataType.Double, Required: false),
                new("deviationMax", VisionDataType.Double, Required: false),
                new("deviationTolerancePx", VisionDataType.Double, Required: false),
                new("inlierRatio", VisionDataType.Double, Required: false),
                new("isRectangleLike", VisionDataType.Boolean, Required: false),
                new("edgeCoverageJson", VisionDataType.String, Required: false),
                new("minEdgeCoverage", VisionDataType.Double, Required: false),
                new("edgeDirectionsJson", VisionDataType.String, Required: false),
                new("edgeGeometryValid", VisionDataType.Boolean, Required: false),
                new("edgeDirectionDeviationDeg", VisionDataType.Double, Required: false),
                new("directionStability", VisionDataType.Double, Required: false),],
            [new("minArea", "Min Area", "number", 500, 1, 99999999, 10, Unit: "px²", Group: "Contour", Description: "Minimum contour area in px^2; contours below it are ignored. No accepted contour fails with distinct reasons: noContours vs allContoursBelowMinArea."),
             new("unit", "Unit Label", "text", "px", Group: "Reporting", Description: "Label only, no conversion. px sets dimensionalUseAllowed=false so downstream sizing cannot release a pixel value as a physical dimension."),
             new("deviationTolerancePx", "Deviation Tolerance (px)", "number", 1, 0, 1000000, 0.1, Unit: "px", Group: "Quality", Description: "Contour-point distance to the rectangle boundary counted as an inlier for rectangularity/deviation evaluation and isRectangleLike; 0 counts only exact-boundary points.")],
            "Minimum-area rotated rectangle around the largest accepted contour with canonical long/short semantics: width/length is always the long side, height/breadth the short side, and angle is the long-side direction normalized to [0,180) (image y-down, clockwise positive), so rotating across 90 deg no longer swaps width/height or jumps the angle. Optional previousAngle input unwraps continuousAngleDeg to the equivalent angle (mod 180) nearest the reference plus angleDeltaDeg. Outputs four ordered rotated corners (corners/cornersJson/cornerOrder), axis-aligned outerBox and maximum inscribed axis-aligned innerBox, contour deviation evaluation (rectangularity, deviationRms/deviationMax, inlierRatio, deviationTolerancePx, isRectangleLike) and per-edge direction stability diagnostics (edgeCoverageJson/minEdgeCoverage, edgeDirectionsJson, edgeGeometryValid, edgeDirectionDeviationDeg, directionStability). Emits rectangle, centre, pose, angle, width/height, contour area, aspect ratio, candidateCount/filteredCount/selectedIndex and JSON diagnostics. A ROI can clip a part, yet the minimum rectangle still returns; roiApplied/touchesRoiBoundary/roiBoundaryDistancePx flag that the contour reaches the ROI boundary. unit=px marks dimensionalUseAllowed=false; declare mm or another physical unit when the input is calibrated.",
            "builtin",
            new VisionToolCapabilities(SupportsRoi: true, EmitsOverlay: true)),
        new(
            "geometry.distance",
            "Point Distance",
            "Geometry",
            [ExecIn, new("pointA", VisionDataType.Point2D), new("pointB", VisionDataType.Point2D)],
            [new("distance", VisionDataType.Double), new("dx", VisionDataType.Double), new("dy", VisionDataType.Double), new("midX", VisionDataType.Double), new("midY", VisionDataType.Double), new("angleDeg", VisionDataType.Double), new("coincident", VisionDataType.Boolean), new("diagnostics", VisionDataType.String), Next],
            [new("metric", "Distance Metric", "select", "euclidean", Options: [new("Euclidean", "euclidean"), new("Manhattan", "manhattan")], Description: "Distance metric between the two points."),
                new("sourceFrame", "Coordinate Frame", "text", "Image", Group: "Contract", Description: "Frame recorded in diagnostics. A non-Image frame with pixel units is rejected to prevent silent pixel-to-millimeter interpretation."),
                new("sourceUnit", "Coordinate Unit", "text", "px", Group: "Contract", Description: "Unit of the input coordinates and emitted distance. Physical units must be produced by an explicit upstream conversion."),
                ],
            "Euclidean or Manhattan distance between two finite Point2D values, with signed dx/dy, midpoint, direction angle and JSON diagnostics. Coincident points return distance=0, angleDeg=0 and coincident=true. Diagnostics record coordinateFrame/unit; calibrated frames using pixel units fail instead of masquerading as physical distances.",
            "builtin",
            new VisionToolCapabilities(EmitsOverlay: true)),
        new(
            "geometry.angle",
            "Line Angle",
            "Geometry",
            [ExecIn, new("lineA", VisionDataType.Line2D), new("lineB", VisionDataType.Line2D)],
            [new("angle", VisionDataType.Double), new("signedAngleDeg", VisionDataType.Double), new("lineALength", VisionDataType.Double), new("lineBLength", VisionDataType.Double), new("parallel", VisionDataType.Boolean, Required: false), new("perpendicular", VisionDataType.Boolean, Required: false), new("diagnostics", VisionDataType.String), Next],
            [
                new("angleToleranceDeg", "Angle Tolerance", "number", 0.01, 0, 5, 0.01, Unit: "deg", Group: "Classification", Description: "Tolerance for the parallel/perpendicular flags. A fixed 1e-9 comparison is almost always false for noisy measured lines; 0.01 deg classifies near-axis lines consistently."),
                ],
            "Acute angle in [0,90] deg and signed angle in [-180,180) deg between two non-degenerate Line2D values. +180 maps to -180 for deterministic opposite-direction results. Zero-length or non-finite lines fail with stable lineA/lineB error codes; diagnostics record both conventions, line lengths, endpoint directions and tolerance-based parallel/perpendicular flags.",
            "builtin",
            new VisionToolCapabilities(EmitsOverlay: true)),
        new(
            "calibration.planar",
            "Planar Calibration",
            "Calibration",
            [ExecIn],
            [
                new("transform", VisionDataType.Transform2D),
                new("rmse", VisionDataType.Double),
                new("maxError", VisionDataType.Double),
                new("pointCount", VisionDataType.Integer),
                new("worstPairIndex", VisionDataType.Integer),
                new("residualsJson", VisionDataType.String),
                new("worldFrameContractJson", VisionDataType.String, Required: false),
                new("diagnostics", VisionDataType.String), new("warningCount", VisionDataType.Integer), new("attemptCount", VisionDataType.Integer),
                Next
            ],
            [
                new("sourceFrame", "Source Frame", "text", "ImagePixel", Group: "Frames", Description: "Name of the source image coordinate frame (+X right, +Y down, px)."),
                new("targetFrame", "Target Frame", "text", "Workpiece", Group: "Frames", Description: "Name of the calibrated world coordinate frame."),
                new("targetUnit", "Target Unit", "select", "mm", Options:
                [
                    new("mm", "mm"),
                    new("cm", "cm"),
                    new("m", "m"),
                    new("px", "px")
                ], Group: "Frames", Description: "Unit of the target frame (mechanical mm default; cm/m for scaled engineering planes, px only for pixel rectification)."),
                new("worldFrameContractJson", "World Frame Contract JSON", "textarea", "", Group: "Frames",
                    Description: "Optional {name,unit,origin,xAxis,yAxis,zAxis,handedness,unitPerPixel} contract defining the calibrated world coordinate frame. When supplied, name, unit and handedness must agree with the solved homography; when omitted, a normalized contract is derived and emitted on worldFrameContractJson."),
                new("assetId", "Calibration Asset ID", "text", "", Group: "Provenance", Description: "Optional immutable calibration asset provenance."),
                new("assetVersion", "Calibration Asset Version", "number", 0, 0, 999999, 1, Group: "Provenance", Description: "Calibration asset schema version."),
                new("maxRmse", "Maximum Calibration RMSE (0=off)", "number", 0, 0, 1000000000, 0.001, Unit: "target", Group: "Quality Gate", Description: "Fail the node when the fit RMSE exceeds this value; 0 disables the gate."),
                new("maxPointError", "Maximum Point Error (0=off)", "number", 0, 0, 1000000000, 0.001, Unit: "target", Group: "Quality Gate", Description: "Fail the node when any calibration pair residual exceeds this value; 0 disables the gate. The failing pair index remains worstPairIndex."),
                new("pairsJson", "Calibration Pairs JSON", "textarea", "[]",
                    Group: "Calibration",
                    Description: "JSON array of at least 4 objects: {imageX,imageY,worldX,worldY}. These points are the fit set. Nine well-spread pairs are recommended."),
                new("scaleCheckJson", "Held-out Scale Checks JSON", "textarea", "[]",
                    Group: "Scale Check",
                    Description: "Optional JSON array of held-out segments that are not used to fit the homography: {imageAx,imageAy,imageBx,imageBy,knownLength}. knownLength is in the target unit. Empty keeps the previous fit-only validation. Endpoints that coincide with fit points are reported as reuses-fit-point and do not count as an independent scale check."),
                new("maxRelativeScaleError", "Max Relative Scale Error (0=off)", "number", 0, 0, 10, 0.0001, Unit: "ratio", Group: "Scale Check", Description: "Fail when any independent held-out length differs from knownLength by more than this fraction. 0 disables the gate. Setting it without an independent held-out pair is an error."),
                new("minHullAreaRatio", "Min Hull Area Ratio", "number", 0.0001, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),],
            "Coordinate-normalized, rank-revealing least-squares planar homography from image coordinates to a named target frame. Requires at least four finite, spatially distributed pairs; reports per-pair residuals, keeps worstPairIndex, and draws each residual as an image-space arrow inside the valid-point hull. Measurements outside that hull are extrapolation. Optional held-out length pairs in scaleCheckJson check scale without refitting those points. Diagnostics include the hull, the extrapolation policy, and the target frame signature (unit, origin, axis angles, handedness). Singular or poorly conditioned geometry fails deterministically. An empty scaleCheckJson leaves the fit and the RMSE/max-point gates unchanged.",
            "builtin",
            new VisionToolCapabilities(EmitsOverlay: true)),
    ];
}
