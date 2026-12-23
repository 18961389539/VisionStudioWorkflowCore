using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine;

/// <summary>
/// 通用算子节点的目录条目。下拉选项直接从算子表生成，新增算子不需要再改目录，
/// 避免"表里有、UI 里没有"的漂移。
/// </summary>
internal static class JlVisionOperatorCatalog
{
    internal static readonly IReadOnlyList<NodeCatalogItem> Items =
    [
        new("jlvision.imageOp", "Image Operations", "Preprocess",
            [new("exec", VisionDataType.Control), new("image", VisionDataType.Image),
             new("image2", VisionDataType.Image, Required: false) { RequiredWhen = new("operator", ["compose3", "rgb3ToGray"]) },
             new("image3", VisionDataType.Image, Required: false) { RequiredWhen = new("operator", ["compose3", "rgb3ToGray"]) },
             new("roi", VisionDataType.Roi, Required: false),
             new("domain", VisionDataType.Region, Required: false)],
            [new("image", VisionDataType.Image), new("overlay", VisionDataType.Image), new("transform", VisionDataType.Transform2D, Required: false), new("operator", VisionDataType.String),
                new("operatorGroup", VisionDataType.String), new("preferredStandardNode", VisionDataType.String),
                new("openCvDifferenceNote", VisionDataType.String), new("nativeErrorCode", VisionDataType.Integer),
                new("algorithmBackend", VisionDataType.String),
                new("crossPlatformDiffJson", VisionDataType.String, Required: false),
                new("width", VisionDataType.Integer), new("height", VisionDataType.Integer),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)],
            [
                new("operatorGroup", "Operator Group", "select", "all", Group: "Operation", Options:
                [
                    new("All Operators", "all"),
                    new("Arithmetic & Point", "arithmetic"),
                    new("Trigonometry", "trigonometry"),
                    new("Bitwise", "bitwise"),
                    new("Filters & Edges", "filter"),
                    new("Gray Morphology", "morphology"),
                    new("Channel & Domain", "channel"),
                    new("Spatial Geometry", "spatial")
                ], Description: "Scopes jlvision.imageOp to a single functional group and validates that the selected operator belongs to it.") { Advanced = true },
                new("operator", "Operator", "select", "abs", Group: "Operation", Options:
                    [.. JlVisionCatalogMetadata.ByNode["jlvision.imageOp"].Values.OrderBy(op => op.Key, StringComparer.Ordinal)
                        .Select(op => new ParameterOption(JlVisionPreferredEntries.WithPreferredSuffix("jlvision.imageOp", $"{op.Label} ({op.Key})", op.Key), op.Key))],
                    Description: "JLVision JlImage operator to run. Spatial operations use explicit pixel-affine mappings and also emit transform; other entries map to the native operation. Parameters adapt to the selected operation."),
                new("compareWithOpenCv", "Compare With OpenCV", "boolean", false, Group: "Diagnostics",
                    Description: "When true for supported operators, runs an OpenCV reference pass and emits crossPlatformDiffJson for regression checks.") { Advanced = true },
                new("lutJson", "Gray Lookup Table", "textarea", System.Text.Json.JsonSerializer.Serialize(Enumerable.Range(0, 256)), Group: "Parameters", Description: "JSON array of 256 integers in 0..255; entry i defines the output for input gray i."),
                new("row", "Row", "number", 0, -10000000, 10000000, 1, Unit: "px", Group: "Parameters", Description: "Crop origin row or top margin for the selected operation."),
                new("column", "Column", "number", 0, -10000000, 10000000, 1, Unit: "px", Group: "Parameters", Description: "Crop origin column or left margin for the selected operation."),
                new("size", "Size", "number", 3, 1, 511, 2, Group: "Parameters", Description: "Kernel / mask size for filters and morphology (odd values; even inputs are rounded up)."),
                new("size2", "Size 2", "number", 3, 1, 511, 2, Group: "Parameters", Description: "Second kernel dimension for rectangular masks; defaults to Size."),
                new("mult", "Multiplier", "number", 1, -100000, 100000, 0.1, Group: "Parameters", Description: "Multiplicative factor: scale/add-multiply operators, gamma value, LoG sigma, noise amplitude."),
                new("offset", "Offset / Exponent", "number", 0, -100000, 100000, 0.1, Group: "Parameters", Description: "Additive constant for scale/arithmetic operators, or the exponent for pow."),
                new("threshold", "Threshold", "number", 128, 0, 1000000, 1, Group: "Parameters", Description: "Threshold used by the selected operator: sigma-filter cutoff, gamma-encode step, edge amplitude, or mean/sp filter threshold."),
                new("count", "Count / Shift", "number", 1, 0, 32, 1, Group: "Parameters", Description: "Integer argument: bit shift, bit mask, bit slice index."),
                new("mode", "Mode", "text", "byte", Group: "Parameters", Description: "Operator-specific string: pixel type for convertType, encode flag for gamma, result type for laplace, filter type for sobelAmp/smooth, base for exp/log."),
                new("maxOutputPixels", "Max Output Pixels", "number", 100000000, 1000, 500000000, 1000000, Unit: "px", Group: "Limits",
                    Description: "Output allocation budget for spatial operators (crop/rotate/zoom/border/changeFormat) and genImageProto. Rejected before the native call so a 32768-square request cannot exhaust memory.")
            ],
            "Runs one native JLVision JlImage operator selected by the Operator parameter and returns the resulting image. " +
            "This exposes the point-arithmetic, trigonometry, bitwise, filter and gray-morphology operators that previously had no node: the table covers abs/invert/sqrt/exp/log/pow/scale/gamma/convertType, sin/cos/tan/asin/acos/atan/atan2, " +
            "add/sub/mult/div/absDiff/min/max, bit and/or/xor/not/shift/mask/slice, gauss/gaussImage/mean/binomial/medianRect/sigma/laplace/laplaceOfGauss/sobelAmp/smooth, " +
            "gray erosion/dilation/opening/closing/top-hat/bottom-hat/skeleton/inside, channel compose/append/split and domain helpers, plus mean/deviation/equalisation/topographic/noise. " +
            "Gray morphology uses image2 as the structuring element image and, when image2 is absent, generates a flat size x size structuring element; operators that need a second image use the connected image2 or fall back to the image itself, and an empty connected image2 fails. " +
            "Pixel-type errors surface as a node error naming the operator and the parameters it consumes, never as a silent no-op. " +
            "Generator operators (genImageGrayRamp/genImageSurfaceFirstOrder/genImageSurfaceSecondOrder) live on jlvision.imageGen; " +
            "genImageProto is template-based and stays here because the output size follows the input image. " +
            "Options marked 'prefer <standard node>' duplicate a standard node; use the standard entry for single-step workflows (it adds ROI, pixel budgets and quality diagnostics).",
            // addNoiseWhite 会重采样噪声：按 image.synthetic 先例标 Deterministic=false（重试会得到另一张图，不进自动重试）。
            "builtin", new VisionToolCapabilities(EmitsOverlay: true, Deterministic: false), Frames: [new(NodeImageFramePolicy.NewSpatialFrame, FrameLabel: "operator spatial frame", Transform: NodeTransformFramePolicy.Spatial, WhenParameter: "operator", WhenValues: ["cropPart", "cropRectangle2", "cropDomainRel", "rotateImage", "zoomImageFactor", "addBorder", "changeFormat"]), new(NodeImageFramePolicy.PreserveInput)]),

        new("jlvision.imageGen", "Image Generator", "Preprocess",
            [new("exec", VisionDataType.Control)],
            [new("image", VisionDataType.Image), new("overlay", VisionDataType.Image), new("operator", VisionDataType.String),
                new("width", VisionDataType.Integer), new("height", VisionDataType.Integer),
                new("seed", VisionDataType.Integer), new("sampleIndex", VisionDataType.Integer),
                new("isTestData", VisionDataType.Boolean), new("generationParamsJson", VisionDataType.String),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)],
            [
                new("operator", "Operator", "select", "genImageGrayRamp", Group: "Operation", Options:
                    [
                        .. JlVisionCatalogMetadata.ByNode["jlvision.imageGen"].Values.OrderBy(op => op.Key, StringComparer.Ordinal)
                            .Select(op => new ParameterOption($"{op.Label} ({op.Key})", op.Key)),
                        new("Geometric Shapes (genGeometricShapes)", "genGeometricShapes"),
                        new("Noise Pattern (genNoise)", "genNoise"),
                        new("Test Texture (genTestTexture)", "genTestTexture"),
                        new("Defect Sample (genDefectSample)", "genDefectSample")
                    ],
                    Description: "JLVision or synthetic test image generator to run without any input."),
                new("size", "Width", "number", 256, 1, 32768, 1, Unit: "px", Group: "Parameters", Description: "Output width in pixels."),
                new("size2", "Height", "number", 256, 1, 32768, 1, Unit: "px", Group: "Parameters", Description: "Output height in pixels."),
                new("seed", "Random Seed", "number", 42, -2147483648, 2147483647, 1, Group: "Parameters",
                    Description: "Fixed random seed for reproducible synthetic patterns, noise, and defect samples.") { Advanced = true },
                new("sampleIndex", "Sample Index", "number", 0, 0, 1000000, 1, Group: "Parameters",
                    Description: "Zero-based sample index combined with seed to generate distinct reproducible batch items.") { Advanced = true },
                new("patternMode", "Pattern Sub-Mode", "select", "auto", Group: "Parameters", Options:
                [
                    new("Auto", "auto"),
                    new("Circle", "circle"),
                    new("Rectangle", "rectangle"),
                    new("Grid", "grid"),
                    new("Gaussian Noise", "gaussian"),
                    new("Uniform Noise", "uniform"),
                    new("Salt & Pepper Noise", "saltPepper"),
                    new("Checkerboard", "checkerboard"),
                    new("Sinusoidal Grating", "sinusoid"),
                    new("Concentric Rings", "rings"),
                    new("Scratch Defects", "scratch"),
                    new("Spot Defects", "spot"),
                    new("Mixed Defects", "mixed")
                ], Description: "Sub-pattern for managed synthetic generators (genGeometricShapes, genNoise, genTestTexture, genDefectSample).") { Advanced = true },
                new("defectCount", "Defect Count", "number", 3, 0, 100, 1, Group: "Parameters",
                    Description: "Number of synthetic defects to inject when operator=genDefectSample.") { Advanced = true },
                new("noiseSigma", "Noise Sigma", "number", 15, 0, 255, 1, Group: "Parameters",
                    Description: "Noise standard deviation / intensity for genNoise and genDefectSample.") { Advanced = true },
                new("outputBitDepth", "Output Bit Depth", "select", "auto", Group: "Advanced",
                    Options: [new("Auto", "auto"), new("8-bit", "8"), new("16-bit", "16"), new("32-bit float", "32f")],
                    Description: "Optional output bit depth conversion applied after generation: auto keeps the generator depth, 8/16 convert to 8U/16U, 32f converts to float32.") { Advanced = true },
                new("outputColorSpace", "Output Color Space", "select", "auto", Group: "Advanced",
                    Options: [new("Auto", "auto"), new("Gray", "gray"), new("BGR", "bgr"), new("RGB", "rgb"), new("sRGB", "srgb"), new("Linear", "linear"), new("BGRA", "bgra"), new("RGBA", "rgba")],
                    Description: "Optional output color space conversion applied after generation: auto keeps the generator channel layout; gray collapses to single channel; bgr/rgb/srgb/linear convert single-channel output to 3 channels and bgra/rgba to 4 channels.") { Advanced = true },
                new("maxOutputPixels", "Max Output Pixels", "number", 100000000, 1000, 500000000, 1000000, Unit: "px", Group: "Limits",
                    Description: "Output allocation budget, rejected before generation so a 32768-square request cannot exhaust memory."),
                new("pixelBudget", "Pixel Budget", "number", 64000000, 1000, 500000000, 1000000, Unit: "px", Group: "Limits",
                    Description: "Additional pixel budget checked together with maxOutputPixels; generation fails with jlvision.imageGen.pixelBudgetExceeded when width x height exceeds the smaller limit.") { Integer = true, Advanced = true }
            ],
            "Generates a synthetic test image without any input: JLVision gray ramp/surfaces or deterministic geometric shapes, noise, test textures, and defect samples. " +
            "All generated images are tagged as synthetic test data (isTestData=true) to prevent accidental production use, and reproduce identically for the same seed and sampleIndex.",
            "builtin", new VisionToolCapabilities(EmitsOverlay: true)),

        new("jlvision.regionFeature", "Region Feature Extraction", "Measurement",
            [new("exec", VisionDataType.Control), new("region", VisionDataType.Region), new("image", VisionDataType.Image, Required: false)],
            [new("found", VisionDataType.Boolean), new("reason", VisionDataType.String),
                new("value", VisionDataType.Double), new("values", VisionDataType.String), new("region", VisionDataType.Region),
                new("valuesSchemaVersion", VisionDataType.Integer), new("unit", VisionDataType.String),
                new("imageWidth", VisionDataType.Integer), new("imageHeight", VisionDataType.Integer),
                new("overlay", VisionDataType.Image), new("feature", VisionDataType.String),
                new("requestedComponents", VisionDataType.String), new("computedComponents", VisionDataType.String),
                new("componentCount", VisionDataType.Integer),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)
                ,new("componentDetails", VisionDataType.String, Required: false),],
            [
                new("feature", "Feature", "select", "area", Group: "Operation", Options:
                    [.. JlVisionCatalogMetadata.ByNode["jlvision.regionFeature"].Values.OrderBy(f => f.Key, StringComparer.Ordinal)
                        .Select(f => new ParameterOption(JlVisionPreferredEntries.WithPreferredSuffix("jlvision.regionFeature", $"{f.Label} ({f.Key})", f.Key), f.Key))],
                    Description: "JLVision JlRegion feature to compute. Value is the primary number; Values carries every named component as JSON."),
                new("size", "Size", "number", 5, 1, 511, 1, Group: "Parameters", Description: "Secondary integer argument (cpar for fuzzy features, kernel size for noise estimation)."),
                new("count", "Count", "number", 1, 1, 10000, 1, Group: "Parameters", Description: "Integer argument: apar for fuzzy features, character height for text orientation, histogram quantisation."),
                new("row", "Row", "number", 10, -100000, 100000, 0.5, Group: "Parameters", Description: "Sample point row for shapeHistoPoint."),
                new("column", "Column", "number", 10, -100000, 100000, 0.5, Group: "Parameters", Description: "Sample point column for shapeHistoPoint."),
                new("min", "Min", "number", 0, -1e9, 1e9, 0.5, Group: "Parameters", Description: "Lower gray bound for grayHistoRange."),
                new("max", "Max", "number", 1, -1e9, 1e9, 0.5, Group: "Parameters", Description: "Upper gray bound for grayHistoRange."),
                new("mode", "Mode", "text", "", Group: "Parameters", Description: "Feature-specific string: feature name list for regionFeatures/grayFeatures/shapeHisto, or projection mode.")
            ],
            "Computes one JLVision JlRegion feature for the input region: geometry (area, circularity, compactness, convexity, rectangularity, Euler number, " +
            "eccentricity, elliptic axis, roundness, height/width ratio, smallest circle/rectangle1/rectangle2, inner circle/rectangle, diameter, holes), " +
            "moments (2nd/3rd order, central and invariant), run-length features, named regionFeatures queries, and image-driven statistics " +
            "(grayFeatures, areaCenterGray, entropy, fuzzy entropy/perimeter, plane deviation, noise distribution, gray histograms/projections, text line orientation/slant, shape histograms). " +
            "Value outputs the primary scalar; Values is schemaVersion=1 JSON with every named component plus feature, region/image dimensions and unit. " +
            "Runtime contracts are checked before the native call: image-driven features require a non-empty image, point indices must be integers inside the canvas, grayHistoRange needs min < max and a legal bin count, and unknown regionFeatures/grayFeatures/shapeHisto component names fail explicitly instead of being silently omitted. " +
            "Component names are trimmed, de-duplicated and re-ordered into the documented canonical order; requestedComponents/computedComponents/componentCount and the same arrays inside Values make the requested-versus-computed set auditable. " +
            "Features that need pixels validate the image input up front instead of failing inside the native call.",
            "builtin", new VisionToolCapabilities(EmitsOverlay: true)),

        new("jlvision.regionOp", "Region Operations", "Region",
            [new("exec", VisionDataType.Control), new("region", VisionDataType.Region), new("region2", VisionDataType.Region, Required: false), new("image", VisionDataType.Image, Required: false)],
            [new("region", VisionDataType.Region), new("overlay", VisionDataType.Image), new("operator", VisionDataType.String),
                new("components", VisionDataType.Integer), new("area", VisionDataType.Integer),
                new("parametersJson", VisionDataType.String), new("warningCount", VisionDataType.Integer),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)],
            [
                new("operator", "Operator", "select", "complement", Group: "Operation", Options:
                    [.. JlVisionCatalogMetadata.ByNode["jlvision.regionOp"].Values.OrderBy(op => op.Key, StringComparer.Ordinal)
                        .Select(op => new ParameterOption(JlVisionPreferredEntries.WithPreferredSuffix("jlvision.regionOp", $"{op.Label} ({op.Key})", op.Key), op.Key))],
                    Description: "JLVision JlRegion operator to run. The node generates a rectangular structuring element from Size for the structural morphology entries."),
                new("size", "Size", "number", 5, 1, 511, 1, Group: "Parameters", Description: "Structuring element size (square), circle diameter, or generator width depending on the operator."),
                new("count", "Count / Iterations", "number", 1, 0, 100000, 1, Group: "Parameters", Description: "Iteration count for morphology, or the integer argument of pruning/eliminateRuns/hammingChangeRegion."),
                new("row", "Row", "number", 10, -100000, 100000, 0.5, Group: "Parameters", Description: "Reference / generator row."),
                new("column", "Column", "number", 10, -100000, 100000, 0.5, Group: "Parameters", Description: "Reference / generator column."),
                new("phi", "Phi", "number", 0, -180, 180, 0.5, Unit: "deg", Group: "Parameters", Description: "Orientation for the generator operators."),
                new("length1", "Length 1", "number", 10, 0, 100000, 0.5, Group: "Parameters", Description: "Second radius / height / end coordinate depending on the operator."),
                new("length2", "Length 2", "number", 10, 0, 100000, 0.5, Group: "Parameters", Description: "Reserved second length for generators that need it."),
                new("min", "Min", "number", 0, -1e9, 1e9, 0.5, Group: "Parameters", Description: "Lower bound for the selection operators."),
                new("max", "Max", "number", 1e9, -1e9, 1e9, 0.5, Group: "Parameters", Description: "Upper bound for the selection operators."),
                new("percent", "Percent", "number", 50, 0, 100, 1, Unit: "%", Group: "Parameters", Description: "Percentage argument for selectShapeStd / partitionDynamic."),
                new("mode", "Mode", "text", "", Group: "Parameters", Description: "Operator-specific string: Golay element, mirror axis, sort mode, shape feature name, generator type.")
            ],
            "Runs one native JLVision JlRegion operator on the input region and returns the resulting region. " +
            "Covers set operations (complement/difference/backgroundSeg), structural morphology with an auto-generated rectangular structuring element " +
            "(erosion/dilation/opening/closing/top-hat/bottom-hat/Minkowski/skeleton/SKIZ/pruning/rank/eliminateRuns/fitting), Golay thinning and thickening, " +
            "geometric transforms (clip/move/zoom/mirror/transpose/partition/interjacent), selection and ordering (selectShapeStd/selectShapeProto/selectRegionPoint/sortRegion/expandRegion/removeNoiseRegion/fillUpShape/hammingChangeRegion), " +
            "gray-driven selection, and region generators (rectangle2/ellipse/circle sector/line/polygon/checker/random/struct element). " +
            "Ergonomics: no hand-drawn structuring element is required; Size drives a square SE, and reference-point operators read Row/Column. " +
            "Region2 and Image inputs are validated before execution, so a missing input fails with an actionable message instead of a native error code. " +
            "Generator operators (genRectangle2/genEllipse/genCircleSector/genRegionLine/genRegionPolygon/genCheckerRegion/genRandomRegion/genStructElements/genEmptyRegion/genEllipseSector/genGridRegion/genRandomRegions/genRegionHline/genRegionPoints) live on jlvision.regionGen. " +
            "Options marked 'prefer <standard node>' duplicate a standard node; use the standard entry for single-step workflows (it adds ROI, pixel budgets and quality diagnostics).",
            "builtin", new VisionToolCapabilities(EmitsOverlay: true)),

        new("jlvision.regionGen", "Region Generator", "Region",
            [new("exec", VisionDataType.Control)],
            [new("region", VisionDataType.Region), new("overlay", VisionDataType.Image), new("operator", VisionDataType.String),
                new("components", VisionDataType.Integer), new("area", VisionDataType.Integer),
                new("parametersJson", VisionDataType.String), new("warningCount", VisionDataType.Integer),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)],
            [
                new("operator", "Operator", "select", "genRectangle2", Group: "Operation", Options:
                    [.. JlVisionCatalogMetadata.ByNode["jlvision.regionGen"].Values.OrderBy(op => op.Key, StringComparer.Ordinal)
                        .Select(op => new ParameterOption($"{op.Label} ({op.Key})", op.Key))],
                    Description: "JLVision JlRegion generator to run. The node synthesises a region without any input."),
                new("size", "Size", "number", 5, 1, 511, 1, Group: "Parameters", Description: "Generator size: rectangle/ellipse radius, line end row, checker width, grid row step or point row depending on the operator."),
                new("count", "Count", "number", 1, 1, 100000, 1, Group: "Parameters", Description: "Integer argument: checker block size or random region count."),
                new("row", "Row", "number", 10, -100000, 100000, 0.5, Group: "Parameters", Description: "Reference / generator row."),
                new("column", "Column", "number", 10, -100000, 100000, 0.5, Group: "Parameters", Description: "Reference / generator column."),
                new("phi", "Phi", "number", 0, -180, 180, 0.5, Unit: "deg", Group: "Parameters", Description: "Orientation for the generator operators."),
                new("length1", "Length 1", "number", 10, 0, 100000, 0.5, Group: "Parameters", Description: "Second radius / height / end coordinate depending on the operator."),
                new("length2", "Length 2", "number", 10, 0, 100000, 0.5, Group: "Parameters", Description: "Second length for generators that need it (ellipse sector sweep, random range)."),
                new("mode", "Mode", "text", "", Group: "Parameters", Description: "Operator-specific string: structuring element type or grid type."),
                new("canvasWidth", "Canvas Width", "number", 1024, 1, 16384, 1, Unit: "px", Group: "Canvas",
                    Description: "Canvas width of the generated region. This node has no region input, so the canvas is explicit; jlvision.regionOp operators define the canvas from their input region."),
                new("canvasHeight", "Canvas Height", "number", 1024, 1, 16384, 1, Unit: "px", Group: "Canvas",
                    Description: "Canvas height of the generated region. This node has no region input, so the canvas is explicit; jlvision.regionOp operators define the canvas from their input region.")
            ],
            "Generates a region without any input: rectangle2, ellipse, circle sector, line, polygon, checker, random, structuring element, empty region, ellipse sector, grid, random regions, horizontal line or points. " +
            "Split from jlvision.regionOp so the generator entry carries no unused region input; the operators themselves are the same native JlRegion calls. " +
            "Canvas Width/Height define the coordinate space of the output region (generated shapes outside the canvas are clipped). genRandomRegion/genRandomRegions are non-deterministic: a retry produces a different region.",
            // genRandomRegion/genRandomRegions 随机生成：按 image.synthetic 先例标 Deterministic=false（重试会得到另一个区域）。
            "builtin", new VisionToolCapabilities(EmitsOverlay: true, Deterministic: false)),

        new("jlvision.geometry", "Geometry Operations", "Geometry",
            [new("exec", VisionDataType.Control)],
            [new("value", VisionDataType.Double), new("values", VisionDataType.String),
                new("overlay", VisionDataType.Image), new("points", VisionDataType.Contour),
                new("point", VisionDataType.Point2D, Required: false), new("inputPoints", VisionDataType.Contour),
                new("count", VisionDataType.Integer), new("found", VisionDataType.Boolean), new("componentCount", VisionDataType.Integer),
                new("componentUnits", VisionDataType.String),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)],
            [
                new("operator", "Operator", "select", "distancePp", Group: "Operation", Options:
                    [.. JlVisionCatalogMetadata.ByNode["jlvision.geometry"].Values.OrderBy(op => op.Key, StringComparer.Ordinal)
                        .Select(op => new ParameterOption(JlVisionPreferredEntries.WithPreferredSuffix("jlvision.geometry", $"{op.Label} ({op.Key})", op.Key), op.Key))],
                    Description: "JLVision JlMisc geometry operator. Required parameters are validated per operator; angle results are radians. values carries numeric components and componentUnits records each component unit."),
                new("row1", "Row 1", "number", 0, -1e9, 1e9, 0.5, Group: "Geometry", Description: "First point row / line A start row."),
                new("column1", "Column 1", "number", 0, -1e9, 1e9, 0.5, Group: "Geometry", Description: "First point column / line A start column."),
                new("row2", "Row 2", "number", 10, -1e9, 1e9, 0.5, Group: "Geometry", Description: "Second point row / line A end row."),
                new("column2", "Column 2", "number", 10, -1e9, 1e9, 0.5, Group: "Geometry", Description: "Second point column / line A end column."),
                new("row3", "Row 3", "number", 10, -1e9, 1e9, 0.5, Group: "Geometry", Description: "Line B start row."),
                new("column3", "Column 3", "number", 0, -1e9, 1e9, 0.5, Group: "Geometry", Description: "Line B start column."),
                new("row4", "Row 4", "number", 0, -1e9, 1e9, 0.5, Group: "Geometry", Description: "Line B end row."),
                new("column4", "Column 4", "number", 10, -1e9, 1e9, 0.5, Group: "Geometry", Description: "Line B end column."),
                new("radius1", "Radius 1", "number", 10, 0, 1e9, 0.5, Group: "Geometry", Description: "First ellipse radius."),
                new("radius2", "Radius 2", "number", 10, 0, 1e9, 0.5, Group: "Geometry", Description: "Second ellipse radius."),
                new("phi", "Phi", "number", 0, -6.2832, 6.2832, 0.01, Unit: "rad", Group: "Geometry", Description: "Ellipse orientation in radians."),
                new("angle", "Angle", "number", 1.5708, -6.2832, 6.2832, 0.01, Unit: "rad", Group: "Geometry", Description: "Ellipse parameter angle in radians."),
                new("size", "Size", "number", 1, 0, 1000, 0.1, Group: "Geometry", Description: "Scalar argument: sigma for the Gaussian kernel, alpha for filter info."),
                new("mode", "Mode", "text", "", Group: "Geometry", Description: "Filter name for infoEdges/infoSmooth; relative path for fileExists/listFiles."),
                new("allowedRoot", "Allowed Read Root", "text", ".", Group: "Security", Description: "Read-only root for fileExists/listFiles/getCurrentDir, relative to the working directory. Absolute paths, drive paths, '..' segments and links escaping this root are rejected.")
            ],
            "JLVision JlMisc geometry and filter-info operators, evaluated from scalar parameters (no image needed): " +
            "point/point, point/line, point/segment, segment/line and segment/segment distances (min and max), " +
            "line angle, angle between two lines, line intersection with a parallel flag, line orientation and line position (centre/length/phi), " +
            "point on ellipse, 1D Gaussian kernel, and info_edges/info_smooth filter coefficient queries. " +
            "Angle outputs are radians; Value is the primary scalar and Values holds every named component (row/column/min/max/phiDeg). " +
            "point/points/count/found describe computed 2D points only (intersection, projection, ellipse point or line centre); parallel lines have no point. inputPoints are debug inputs; componentCount counts named scalar fields. " +
            "This node covers the geometry math that used to be hand-written inside scripts when converting a located pose into robot offsets.",
            // fileExists/listFiles/getCurrentDir 读文件系统（只读、WorkspacePathSecurity 限根）：
            // 按 match.template 先例标 Deterministic=false（文件在两次尝试间可变，不进自动重试）。
            "builtin", new VisionToolCapabilities(EmitsOverlay: true, Deterministic: false)),

        new("jlvision.matrixOp", "Matrix Operations", "Geometry",
            [new("exec", VisionDataType.Control), new("matrixA", VisionDataType.String, Required: false), new("matrixB", VisionDataType.String, Required: false)],
            [new("value", VisionDataType.Double), new("matrix", VisionDataType.String), new("values", VisionDataType.String),
                new("overlay", VisionDataType.Image), new("plot", VisionDataType.Contour),
                new("rows", VisionDataType.Integer), new("columns", VisionDataType.Integer),
                new("conditioningAvailable", VisionDataType.Boolean, Required: false), new("conditioningReason", VisionDataType.String, Required: false),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)],
            [
                new("operator", "Operator", "select", "transpose", Group: "Operation", Options:
                    [.. JlVisionCatalogMetadata.ByNode["jlvision.matrixOp"].Values.OrderBy(op => op.Key, StringComparer.Ordinal)
                        .Select(op => new ParameterOption($"{op.Label} ({op.Key})", op.Key))],
                    Description: "JLVision JlMatrix linear-algebra operator. Matrices are JSON arrays of rows."),
                new("matrixA", "Matrix A", "textarea", "[[1,0],[0,1]]", Group: "Matrices", Description: "A wired matrixA takes precedence; otherwise the matrix below is used. Edit as a table or JSON.") { OverriddenByPorts = ["matrixA"] },
                new("matrixB", "Matrix B", "textarea", "[[1,0],[0,1]]", Group: "Matrices", Description: "A wired matrixB takes precedence; otherwise the matrix below is used.") { OverriddenByPorts = ["matrixB"] },
                new("scalar", "Scalar", "number", 1, -1e9, 1e9, 0.01, Group: "Matrices", Description: "Scalar argument: scale factor, power, epsilon, or the fill value for create."),
                new("row", "Row", "number", 0, 0, 100000, 1, Group: "Matrices", Description: "Row index for getValue/getSubMatrix."),
                new("column", "Column", "number", 0, 0, 100000, 1, Group: "Matrices", Description: "Column index for getValue/getSubMatrix."),
                new("rows", "Rows", "number", 2, 1, 100000, 1, Group: "Matrices", Description: "Row count for create/repeat/getSubMatrix; diagonal index for getDiagonal."),
                new("columns", "Columns", "number", 2, 1, 100000, 1, Group: "Matrices", Description: "Column count for create/repeat/getSubMatrix."),
                new("mode", "Mode", "text", "", Group: "Matrices", Description: "Operator-specific string: matrixType (general/symmetric/positive_definite), normType, sumType or decomposition type."),
                new("maxConditionDimension", "Max Condition Dimension", "number", 256, 1, 1024, 1, Group: "Limits", Description: "The condition-number estimate uses an O(n^3) augmented inverse. Matrices larger than this dimension skip the estimate and report conditioningAvailable=false with conditioningReason=dimension-exceeds-N instead of blocking the line.")
            ],
            "JLVision JlMatrix linear algebra with JSON matrix inputs and outputs: transpose, invert, determinant, add/sub/mult, element-wise multiply/divide, " +
            "abs/sqrt, scale, matrix and element-wise power, norm, sum/max/min/mean, size, single element, sub matrix, diagonal, repeat, " +
            "linear solve, symmetric/generalized symmetric eigenvalues, orthogonal decomposition and type decomposition, plus constant matrix creation. " +
            "Value is the element count (or the scalar result for determinant/norm/getValue); Matrix is the result as JSON; Values carries rows/columns. " +
            "Connect a previous matrix output to matrixA/matrixB to compose calculations; connected values override the editable parameters. Matrices are limited to one million elements; parsing and expansion operations check the output size before allocation. Ragged, non-finite, dimension-mismatched, out-of-range and divide-by-zero inputs fail before native computation. Invert/solve reject singular matrices; conditioning operators report conditionNumber/illConditioned and scalarRole in diagnostics. Heatmaps show the top-left 128x128 cells; plot shows up to 64 normalized debug samples. Full matrix output is retained.",
            "builtin", new VisionToolCapabilities(EmitsOverlay: true)),

        new("jlvision.homMat", "Homogeneous Transform", "Geometry",
            [new("exec", VisionDataType.Control)],
            [new("value", VisionDataType.Double), new("matrix", VisionDataType.String), new("values", VisionDataType.String),
                new("overlay", VisionDataType.Image), new("points", VisionDataType.Contour),
                new("transform", VisionDataType.Transform2D, Required: false),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)],
            [
                new("operator", "Operator", "select", "translate", Group: "Operation", Options:
                    [.. JlVisionCatalogMetadata.ByNode["jlvision.homMat"].Values.OrderBy(op => op.Key, StringComparer.Ordinal)
                        .Select(op => new ParameterOption($"{op.Label} ({op.Key})", op.Key))],
                    Description: "JLVision JlHomMat2D operator. Matrices are built from the parameters below and returned as 3x3 JSON plus a platform Transform2D."),
                new("tx", "Translation X", "number", 0, -1e9, 1e9, 0.1, Group: "Transform", Description: "Translation along the column axis."),
                new("ty", "Translation Y", "number", 0, -1e9, 1e9, 0.1, Group: "Transform", Description: "Translation along the row axis."),
                new("phi", "Rotation", "number", 0, -6.2832, 6.2832, 0.001, Unit: "rad", Group: "Transform", Description: "Rotation angle in radians (counter-clockwise)."),
                new("theta", "Slant angle", "number", 0, -1.5708, 1.5708, 0.001, Unit: "rad", Group: "Transform", Description: "Slant angle in radians for the slant operators."),
                new("sx", "Scale X", "number", 1, -1e6, 1e6, 0.01, Group: "Transform", Description: "Scale factor along the column axis."),
                new("sy", "Scale Y", "number", 1, -1e6, 1e6, 0.01, Group: "Transform", Description: "Scale factor along the row axis."),
                new("px", "Point X / P1 column", "number", 0, -1e9, 1e9, 0.1, Group: "Transform", Description: "Fixed point column (or first line point) for rotate/scale/slant/reflect."),
                new("py", "Point Y / P1 row", "number", 0, -1e9, 1e9, 0.1, Group: "Transform", Description: "Fixed point row (or first line point) for rotate/scale/slant/reflect."),
                new("qx", "P2 column / probe X", "number", 10, -1e9, 1e9, 0.1, Group: "Transform", Description: "Second line point column, or the probe point to transform."),
                new("qy", "P2 row / probe Y", "number", 10, -1e9, 1e9, 0.1, Group: "Transform", Description: "Second line point row, or the probe point to transform."),
                new("mode", "Mode", "text", "", Group: "Transform", Description: "Axis for slant/slantLocal: x or y.")
            ],
            "Builds a JLVision JlHomMat2D from parameters and returns it as a 3x3 matrix in JSON plus a pixel-space Transform2D (ImagePixel -> ImagePixel, px): " +
            "identity, translate/translateLocal, rotate/rotateLocal, scale/scaleLocal, slant/slantLocal, reflect/reflectLocal, transpose, invert, compose, " +
            "determinant, toAffinePar (sx/sy/phi/theta/tx/ty) and point/pixel transformation. " +
            "Because the affine parameters come straight from hom_mat2d_to_affine_par, the reported 3x3 matches exactly what the native operator applies; " +
            "no matrix JSON parsing is required. Use this node to build the offset that roi.transform or a robot guidance step consumes. " +
            "invert/compose reject singular matrices; diagnostics record determinant/conditionNumber, compose order, local fixed-point semantics and angleUnit=rad.",
            "builtin", new VisionToolCapabilities(EmitsOverlay: true)),

        new("jlvision.contourOp", "Contour Operator", "Contour",
            [new("exec", VisionDataType.Control), new("contour", VisionDataType.Contour),
                new("contour2", VisionDataType.Contour, Required: false), new("region", VisionDataType.Region, Required: false)],
            [new("contours", VisionDataType.Contour), new("overlay", VisionDataType.Image), new("count", VisionDataType.Integer),
                new("pointCount", VisionDataType.Integer), new("operator", VisionDataType.String),
                new("algorithmBackend", VisionDataType.String, Required: false),
                new("platformScope", VisionDataType.String, Required: false),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)],
            [
                new("operator", "Operator", "select", "smoothContours", Group: "Operation", Options:
                    [.. JlVisionCatalogMetadata.ByNode["jlvision.contourOp"].Values.OrderBy(op => op.Key, StringComparer.Ordinal)
                        .Select(op => new ParameterOption(JlVisionPreferredEntries.WithPreferredSuffix("jlvision.contourOp", $"{op.Label} ({op.Key})", op.Key), op.Key))],
                    Description: "JLVision XLD contour operator, applied to each input contour; set/region operators use contour2 or region."),
                new("backend", "Backend", "select", "auto", Group: "Operation",
                    Options: [new("Auto (JLVision on Windows, Managed/OpenCV on Linux)", "auto"), new("JLVision (Windows native)", "jlvision"), new("Managed / OpenCV (cross-platform)", "managed")],
                    Description: "Selects native JLVision XLD or portable Managed/OpenCV backend. Windows-only operators fail explicitly on managed/Linux."),
                new("size", "Size", "number", 5, 0, 100000, 0.5, Group: "Parameters", Description: "Distance/radius/line distance depending on the operator."),
                new("count", "Count", "number", 3, 0, 100000, 1, Group: "Parameters", Description: "Regression point count for smoothing, smooth count for segmentation."),
                new("row", "Row", "number", 0, -1e9, 1e9, 0.5, Group: "Parameters", Description: "Generator centre row / clip row1."),
                new("column", "Column", "number", 0, -1e9, 1e9, 0.5, Group: "Parameters", Description: "Generator centre column / clip column1."),
                new("phi", "Phi", "number", 0, -6.2832, 6.2832, 0.001, Unit: "rad", Group: "Parameters", Description: "Generator orientation."),
                new("length1", "Length 1", "number", 10, 0, 1e9, 0.5, Group: "Parameters", Description: "Second radius / clip height / relative distance."),
                new("length2", "Length 2", "number", 10, 0, 1e9, 0.5, Group: "Parameters", Description: "Second length for rectangle2 and crop."),
                new("min", "Min", "number", 0, -1e9, 1e9, 0.5, Group: "Parameters", Description: "Lower bound for the selection operators."),
                new("max", "Max", "number", 1e9, -1e9, 1e9, 0.5, Group: "Parameters", Description: "Upper bound for the selection operators."),
                new("mode", "Mode", "text", "", Group: "Parameters", Description: "Operator-specific string: parallel mode, crop close flag, merge mode, selection feature name."),
                new("coordinateFrame", "Coordinate Frame", "text", "ImagePixel", Group: "Coordinate", Description: "Coordinate frame stamped on generated points (ImagePixel or Workpiece)."),
                new("unit", "Unit", "text", "px", Group: "Coordinate", Description: "Physical unit of generated coordinates when the frame mapping is active.")
            ],
            "Runs a JLVision XLD contour operator on every input contour and returns the resulting contour list: " +
            "close/smooth/segment/parallel, rectangle clipping and cropping, " +
            "shape-based and point-based selection, adjacent/collinear/cocircular union, closed-contour union/difference/intersection, and region intersection. " +
            "Generator operators (genCircle/genEllipse/genRectangle2/genCross/genContourPolygonRoundedXld) live on jlvision.contourGen. " +
            "Each output XLD object becomes one platform contour with area/perimeter/circularity/bounding box recomputed, so downstream contour.properties and geometry fitting keep working. " +
            "Set operators read contour2 and region intersection reads region; a missing input fails before the native call with a readable message. Non-default parameters not used by the selected operator are rejected. Set inputs must share coordinate frame/unit. " +
            "Options marked 'prefer <standard node>' duplicate a standard node; use the standard entry for single-step workflows (it adds ROI, pixel budgets and quality diagnostics).",
            // addNoiseWhiteContourXld 随机加噪：按 image.synthetic 先例标 Deterministic=false（重试会得到另一条轮廓）。
            "builtin", new VisionToolCapabilities(EmitsOverlay: true, Deterministic: false)),

        new("contour.smooth", "Contour Smooth", "Contour",
            [new("exec", VisionDataType.Control), new("contours", VisionDataType.Contour)],
            [new("contours", VisionDataType.Contour), new("count", VisionDataType.Integer), new("pointCount", VisionDataType.Integer),
                new("algorithmBackend", VisionDataType.String), new("platformScope", VisionDataType.String),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)],
            [
                new("regressionPoints", "Regression Points", "number", 5, 1, 1001, 1, Group: "Parameters", Description: "Window size for moving-average contour smoothing (>= 1).") { Integer = true }
            ],
            "Dedicated cross-platform contour smoothing node split from jlvision.contourOp.",
            "builtin", new VisionToolCapabilities(EmitsOverlay: true)),

        new("contour.close", "Contour Close", "Contour",
            [new("exec", VisionDataType.Control), new("contours", VisionDataType.Contour)],
            [new("contours", VisionDataType.Contour), new("count", VisionDataType.Integer), new("pointCount", VisionDataType.Integer),
                new("algorithmBackend", VisionDataType.String), new("platformScope", VisionDataType.String),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)],
            [],
            "Dedicated cross-platform contour closing node split from jlvision.contourOp.",
            "builtin", new VisionToolCapabilities(EmitsOverlay: true)),

        new("contour.segment", "Contour Segment", "Contour",
            [new("exec", VisionDataType.Control), new("contours", VisionDataType.Contour)],
            [new("contours", VisionDataType.Contour), new("count", VisionDataType.Integer), new("pointCount", VisionDataType.Integer),
                new("algorithmBackend", VisionDataType.String), new("platformScope", VisionDataType.String),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)],
            [
                new("smoothCount", "Smooth Count", "number", 3, 1, 1001, 1, Group: "Parameters", Description: "Pre-smoothing regression window (>= 1).") { Integer = true },
                new("maxLineDist1", "Max Line Dist 1", "number", 4, 0, 10000, 0.5, Unit: "px", Group: "Parameters", Description: "Primary line approximation distance threshold."),
                new("maxLineDist2", "Max Line Dist 2", "number", 2, 0, 10000, 0.5, Unit: "px", Group: "Parameters", Description: "Secondary line approximation distance threshold.")
            ],
            "Dedicated cross-platform contour line-segmentation node split from jlvision.contourOp.",
            "builtin", new VisionToolCapabilities(EmitsOverlay: true)),

        new("contour.parallel", "Contour Parallel", "Contour",
            [new("exec", VisionDataType.Control), new("contours", VisionDataType.Contour)],
            [new("contours", VisionDataType.Contour), new("count", VisionDataType.Integer), new("pointCount", VisionDataType.Integer),
                new("algorithmBackend", VisionDataType.String), new("platformScope", VisionDataType.String),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)],
            [
                new("distance", "Offset Distance", "number", 5, -10000, 10000, 0.5, Unit: "px", Group: "Parameters", Description: "Signed normal offset distance in pixels.")
            ],
            "Dedicated cross-platform parallel contour offset node split from jlvision.contourOp.",
            "builtin", new VisionToolCapabilities(EmitsOverlay: true)),

        new("contour.clip", "Contour Clip", "Contour",
            [new("exec", VisionDataType.Control), new("contours", VisionDataType.Contour)],
            [new("contours", VisionDataType.Contour), new("count", VisionDataType.Integer), new("pointCount", VisionDataType.Integer),
                new("algorithmBackend", VisionDataType.String), new("platformScope", VisionDataType.String),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)],
            [
                new("x", "Rect X", "number", 0, -1e9, 1e9, 1, Unit: "px", Group: "Parameters", Description: "Clip rectangle left X."),
                new("y", "Rect Y", "number", 0, -1e9, 1e9, 1, Unit: "px", Group: "Parameters", Description: "Clip rectangle top Y."),
                new("width", "Rect Width", "number", 100, 0.01, 1e9, 1, Unit: "px", Group: "Parameters", Description: "Clip rectangle width (> 0)."),
                new("height", "Rect Height", "number", 100, 0.01, 1e9, 1, Unit: "px", Group: "Parameters", Description: "Clip rectangle height (> 0)."),
                new("closeClipped", "Close Clipped", "boolean", true, Group: "Parameters", Description: "Keep clipped contours closed when applicable.")
            ],
            "Dedicated cross-platform contour rectangle-clipping node split from jlvision.contourOp.",
            "builtin", new VisionToolCapabilities(EmitsOverlay: true)),

        new("contour.boolean", "Contour Boolean", "Contour",
            [new("exec", VisionDataType.Control), new("contour1", VisionDataType.Contour), new("contour2", VisionDataType.Contour)],
            [new("contours", VisionDataType.Contour), new("count", VisionDataType.Integer), new("pointCount", VisionDataType.Integer),
                new("algorithmBackend", VisionDataType.String), new("platformScope", VisionDataType.String),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)],
            [
                new("operation", "Operation", "select", "union", Group: "Operation",
                    Options: [new("Union", "union"), new("Difference", "difference"), new("Intersection", "intersection")],
                    Description: "Closed contour boolean operation.")
            ],
            "Dedicated cross-platform closed-contour boolean node split from jlvision.contourOp.",
            "builtin", new VisionToolCapabilities(EmitsOverlay: true)),

        new("jlvision.contourGen", "Contour Generator", "Contour",
            [new("exec", VisionDataType.Control)],
            [new("contours", VisionDataType.Contour), new("overlay", VisionDataType.Image), new("count", VisionDataType.Integer),
                new("pointCount", VisionDataType.Integer), new("operator", VisionDataType.String),
                new("startPoint", VisionDataType.Point2D, Required: false),
                new("endPoint", VisionDataType.Point2D, Required: false),
                new("isClosed", VisionDataType.Boolean, Required: false),
                new("isSelfIntersecting", VisionDataType.Boolean, Required: false),
                new("generationParamsJson", VisionDataType.String, Required: false),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)],
            [
                new("operator", "Operator", "select", "genCircle", Group: "Operation", Options:
                    [
                        .. JlVisionCatalogMetadata.ByNode["jlvision.contourGen"].Values.OrderBy(op => op.Key, StringComparer.Ordinal)
                            .Select(op => new ParameterOption($"{op.Label} ({op.Key})", op.Key)),
                        new("Line segment (genLine)", "genLine"),
                        new("Circular arc (genArc)", "genArc"),
                        new("Regular polygon (genPolygon)", "genPolygon"),
                        new("Spiral curve (genSpiral)", "genSpiral"),
                        new("Parametric curve (genParametric)", "genParametric"),
                        new("Sampled points (genSamplePoints)", "genSamplePoints"),
                        new("Structured test contour (genTestShape)", "genTestShape")
                    ],
                    Description: "Contour generator to run without any input (native XLD or unified parametric/test generators)."),
                new("size", "Size", "number", 5, 0, 100000, 0.5, Group: "Parameters", Description: "Radius (circle/arc/polygon/cross/startRadius) or half width (rectangle2)."),
                new("row", "Row", "number", 0, -1e9, 1e9, 0.5, Group: "Parameters", Description: "Generator centre row or line start row."),
                new("column", "Column", "number", 0, -1e9, 1e9, 0.5, Group: "Parameters", Description: "Generator centre column or line start column."),
                new("endRow", "End Row", "number", 0, -1e9, 1e9, 0.5, Group: "Parameters", VisibleWhen: new("operator", ["genLine"]), Description: "Line end row (Y)."),
                new("endColumn", "End Column", "number", 50, -1e9, 1e9, 0.5, Group: "Parameters", VisibleWhen: new("operator", ["genLine"]), Description: "Line end column (X)."),
                new("angleUnit", "Angle Unit", "select", "rad", Group: "Parameters", Options: [new("Radians", "rad"), new("Degrees", "deg")], Description: "Unit for phi, startAngle and endAngle."),
                new("phi", "Phi", "number", 0, -3600, 3600, 0.01, Group: "Parameters", Description: "Generator orientation in angleUnit."),
                new("startAngle", "Start Angle", "number", 0, -3600, 3600, 0.1, Group: "Parameters", VisibleWhen: new("operator", ["genArc", "genSpiral"]), Description: "Start angle in angleUnit."),
                new("endAngle", "End Angle", "number", 3.14159265, -3600, 3600, 0.1, Group: "Parameters", VisibleWhen: new("operator", ["genArc", "genSpiral"]), Description: "End angle in angleUnit."),
                new("length1", "Length 1", "number", 10, 0, 1e9, 0.5, Group: "Parameters", Description: "Second radius (ellipse/parametric), endRadius (spiral) or half height (rectangle2)."),
                new("sides", "Polygon Sides", "number", 6, 3, 1000, 1, Group: "Parameters", VisibleWhen: new("operator", ["genPolygon"]), Description: "Number of vertices for regular polygon (>= 3).") { Integer = true },
                new("turns", "Spiral Turns", "number", 3, 0.1, 100, 0.5, Group: "Parameters", VisibleWhen: new("operator", ["genSpiral"]), Description: "Number of turns for spiral."),
                new("parametricType", "Parametric Curve", "select", "lissajous", Group: "Parameters", VisibleWhen: new("operator", ["genParametric"]),
                    Options: [new("Lissajous", "lissajous"), new("Rose", "rose"), new("Sine wave", "sine")], Description: "Parametric curve family."),
                new("freqX", "Freq X / Petals", "number", 3, 0.1, 100, 0.5, Group: "Parameters", VisibleWhen: new("operator", ["genParametric"]), Description: "X frequency (Lissajous/sine) or petal factor (rose)."),
                new("freqY", "Freq Y", "number", 2, 0.1, 100, 0.5, Group: "Parameters", VisibleWhen: new("operator", ["genParametric"]), Description: "Y frequency for Lissajous."),
                new("testPattern", "Test Pattern", "select", "notchedSquare", Group: "Parameters", VisibleWhen: new("operator", ["genTestShape"]),
                    Options: [new("Notched square", "notchedSquare"), new("Chamfered rect", "chamferedRect"), new("Gear", "gear"), new("Bow-tie (self-intersecting)", "bowTie"), new("Concentric ring + hole", "concentricRing")],
                    Description: "Structured test contour pattern."),
                new("closed", "Closed Contour", "boolean", true, Group: "Sampling", Description: "Whether the generated contour is closed or open."),
                new("samplingMode", "Sampling Mode", "select", "auto", Group: "Sampling",
                    Options: [new("Auto (operator default)", "auto"), new("By arc spacing", "spacing"), new("By fixed point count", "count")],
                    Description: "How boundary points are sampled."),
                new("samplingSpacing", "Sampling Spacing", "number", 2, 0.01, 10000, 0.1, Unit: "px", Group: "Sampling", VisibleWhen: new("samplingMode", ["spacing"]), Description: "Target arc-length spacing between generated points."),
                new("sampleCount", "Sample Point Count", "number", 64, 2, 20000, 1, Group: "Sampling", VisibleWhen: new("samplingMode", ["count"]), Description: "Fixed number of generated points.") { Integer = true },
                new("seed", "Random Seed", "number", 42, -2147483648, 2147483647, 1, Group: "Noise", Description: "Deterministic random seed for sampled points or noise.") { Integer = true },
                new("noiseSigma", "Noise Sigma", "number", 0, 0, 1000, 0.05, Unit: "px", Group: "Noise", Description: "Optional radial perturbation amplitude (px) using seed."),
                new("coordinateFrame", "Generated Frame", "text", "ImagePixel", Group: "Contract",
                    Description: "Coordinate frame stamped on generated contours; must be explicit and non-empty."),
                new("unit", "Generated Unit", "text", "px", Group: "Contract",
                    Description: "Unit stamped on generated contours; downstream transforms must match it.")
            ],
            "Generates XLD contours without any input: circle, ellipse, rectangle2, cross or rounded polygon. " +
            "Split from jlvision.contourOp so the generator entry carries no unused contour input; the operators themselves are the same native XLD calls. " +
            "Every generated contour is stamped with the configured Generated Frame/Unit; downstream transforms must match that unit.",
            "builtin", new VisionToolCapabilities(EmitsOverlay: true)),

        new("jlvision.threshold", "Threshold and Region Segmentation", "Preprocess",
            [new("exec", VisionDataType.Control), new("image", VisionDataType.Image), new("image2", VisionDataType.Image, Required: false),
             new("roi", VisionDataType.Roi, Required: false), new("domain", VisionDataType.Region, Required: false)],
            [new("region", VisionDataType.Region), new("overlay", VisionDataType.Image), new("operator", VisionDataType.String),
                new("area", VisionDataType.Integer), new("components", VisionDataType.Integer),
                new("regionCount", VisionDataType.Integer), new("connectedComponentCount", VisionDataType.Integer),
                new("foregroundRatio", VisionDataType.Double), new("algorithmBackend", VisionDataType.String),
                new("crossPlatformIou", VisionDataType.Double, Required: false),
                new("crossPlatformDiffJson", VisionDataType.String, Required: false),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)],
            [
                new("operator", "Operator", "select", "threshold", Group: "Operation", Options:
                    [.. JlVisionCatalogMetadata.ByNode["jlvision.threshold"].Values.OrderBy(op => op.Key, StringComparer.Ordinal)
                        .Select(op => new ParameterOption(JlVisionPreferredEntries.WithPreferredSuffix("jlvision.threshold", $"{op.Label} ({op.Key})", op.Key), op.Key))],
                    Description: "JLVision threshold / segmentation operator. Image in, region out."),
                new("min", "Min", "number", 0, -1e9, 1e9, 1, Group: "Threshold", Description: "Lower gray value (or low hysteresis threshold)."),
                new("max", "Max", "number", 128, -1e9, 1e9, 1, Group: "Threshold", Description: "Upper gray value (or high hysteresis threshold)."),
                new("threshold", "Threshold", "number", 128, -1e9, 1e9, 1, Group: "Threshold", Description: "Absolute threshold for varThreshold."),
                new("size", "Size", "number", 3, 1, 511, 2, Group: "Threshold", Description: "Mask size / sigma / minSize depending on the operator."),
                new("size2", "Size 2", "number", 3, 1, 511, 2, Group: "Threshold", Description: "Second mask dimension for varThreshold."),
                new("mult", "Multiplier", "number", 0, -1e6, 1e6, 0.1, Group: "Threshold", Description: "stdDevScale / offset / tolerance depending on the operator."),
                new("count", "Count", "number", 5, 1, 100000, 1, Group: "Threshold", Description: "minSize / maxLength / raster size depending on the operator."),
                new("mode", "Mode", "text", "", Group: "Threshold", Description: "Method name for localThreshold (default adapted_std_deviation)."),
                new("mode2", "Light/Dark", "text", "", Group: "Threshold", Description: "dark or light for local/var/dyn threshold."),
                new("invert", "Invert Region", "boolean", false, Group: "Advanced", Description: "Complements the segmented region within the active ROI/domain.") { Advanced = true },
                new("colorMode", "Color Mode", "select", "gray", Group: "Advanced",
                    Options: [new("Grayscale", "gray"), new("Per-channel Color Range", "colorRange")],
                    Description: "gray thresholds single-channel/luminance; colorRange intersects per-channel [min1..max1, min2..max2, min3..max3] bounds on 3-channel images.")
                { Advanced = true },
                new("min1", "Channel 1 Min", "number", 0, -1e9, 1e9, 1, Group: "Advanced", Description: "Channel 1 lower bound for colorRange mode.") { Advanced = true },
                new("max1", "Channel 1 Max", "number", 255, -1e9, 1e9, 1, Group: "Advanced", Description: "Channel 1 upper bound for colorRange mode.") { Advanced = true },
                new("min2", "Channel 2 Min", "number", 0, -1e9, 1e9, 1, Group: "Advanced", Description: "Channel 2 lower bound for colorRange mode.") { Advanced = true },
                new("max2", "Channel 2 Max", "number", 255, -1e9, 1e9, 1, Group: "Advanced", Description: "Channel 2 upper bound for colorRange mode.") { Advanced = true },
                new("min3", "Channel 3 Min", "number", 0, -1e9, 1e9, 1, Group: "Advanced", Description: "Channel 3 lower bound for colorRange mode.") { Advanced = true },
                new("max3", "Channel 3 Max", "number", 255, -1e9, 1e9, 1, Group: "Advanced", Description: "Channel 3 upper bound for colorRange mode.") { Advanced = true },
                new("compareWithOpenCv", "Compare with OpenCV", "boolean", false, Group: "Advanced",
                    Description: "When enabled, runs an equivalent OpenCV reference threshold and reports crossPlatformIou and crossPlatformDiffJson.")
                { Advanced = true }
            ],
            "JLVision threshold and segmentation operators producing a platform region with ROI/domain scoping, grayscale or colorRange segmentation, regionCount/connectedComponentCount/foregroundRatio, algorithmBackend, and optional OpenCV cross-platform comparison.",
            "builtin", new VisionToolCapabilities(SupportsRoi: true, EmitsOverlay: true)),

        new("jlvision.contourFeature", "Contour Feature Extraction", "Measurement",
            [new("exec", VisionDataType.Control), new("contour", VisionDataType.Contour), new("contour2", VisionDataType.Contour, Required: false) { RequiredWhen = new("feature", JlVisionCatalogMetadata.ByNode["jlvision.contourFeature"].Where(p => p.Value.NeedsSecond).Select(p => p.Key).ToArray()) }],
            [new("found", VisionDataType.Boolean), new("reason", VisionDataType.String),
                new("value", VisionDataType.Double), new("valueKind", VisionDataType.String, Required: false), new("unit", VisionDataType.String, Required: false),
                new("areaFeature", VisionDataType.String, Required: false), new("values", VisionDataType.String),
                new("contour", VisionDataType.Contour), new("overlay", VisionDataType.Image),
                new("pointCount", VisionDataType.Integer), new("inputCount", VisionDataType.Integer), new("selectedIndex", VisionDataType.Integer), new("feature", VisionDataType.String),
                new("overlayRoles", VisionDataType.String), new("distancePairAuditJson", VisionDataType.String, Required: false),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)
                ,new("componentDetails", VisionDataType.String, Required: false),
                new("distanceDefinition", VisionDataType.String, Required: false),],
            [
                new("feature", "Feature", "select", "areaCenter", Group: "Operation", Options:
                    [.. JlVisionCatalogMetadata.ByNode["jlvision.contourFeature"].Values.OrderBy(f => f.Key, StringComparer.Ordinal)
                        .Select(f => new ParameterOption(JlVisionPreferredEntries.WithPreferredSuffix("jlvision.contourFeature", $"{f.Label} ({f.Key})", f.Key), f.Key))],
                    Description: "JLVision XLD contour feature. Value is the primary number, Values carries every named component."),
                new("selectedIndex", "Computed Contour Index", "number", 0, 0, 9999, 1, Description: "Zero-based input contour index; the numeric result, contour output, point count and overlay all refer to this contour. Out-of-range values fail explicitly."),
                new("secondIndex", "Reference Contour Index", "number", 0, 0, 9999, 1, Description: "Selects the reference contour from contour2 when a second contour is required."),
                new("row", "Row", "number", 0, -1e9, 1e9, 0.5, Group: "Geometry", Description: "Point row for distancePc, line start row for distanceLc/distanceSc."),
                new("column", "Column", "number", 0, -1e9, 1e9, 0.5, Group: "Geometry", Description: "Point column for distancePc, line start column for distanceLc/distanceSc."),
                new("row2", "Row 2", "number", 10, -1e9, 1e9, 0.5, Group: "Geometry", Description: "Line/segment end row."),
                new("column2", "Column 2", "number", 10, -1e9, 1e9, 0.5, Group: "Geometry", Description: "Line/segment end column."),
                new("mode", "Distance Mode", "select", "point_to_point", Group: "Geometry",
                    Options: [new("Point to point", "point_to_point"), new("Point to segment", "point_to_segment")],
                    Description: "distanceCc only. Unknown modes are rejected before the native call with found=false / reason=invalid-distance-mode.")
            ],
            "Computes one JLVision XLD contour feature for the explicitly selected input contour: area with centroid, circularity, compactness, convexity, rectangularity, " +
            "orientation, eccentricity with bulkiness, elliptic axis, maximum-chord diameter, height/width ratio, second-order moments, point count, closed flag, " +
            "and distances to a second contour, a point, a line or a segment. " +
            "XLD features are computed on the contour itself (no region fill), so they stay valid for open or self-touching edges where region statistics would fail. " +
            "areaCenter's primary value is a point count, not an area: valueKind/unit mark this and areaFeature names the explicit area feature to use for sizing. " +
            "values always includes row, column and pointCount. Invalid distance modes and zero-length line/segment references are rejected before the native call with reason=invalid-distance-mode / zero-length-reference. The overlay draws every participating geometry (primary yellow, second contour cyan, query point/reference line orange) and, for distanceCc on inputs up to 4M point pairs, the min/max distance pairs; distancePairAuditJson returns those pairs so values.min/max can be reviewed directly and overlayRoles lists what was drawn.",
            "builtin", new VisionToolCapabilities(EmitsOverlay: true)),

        new("jlvision.measure1d", "1D Edge Measurement", "Measurement",
            [new("exec", VisionDataType.Control), new("image", VisionDataType.Image)],
            [new("edges", VisionDataType.String), new("overlay", VisionDataType.Image), new("contours", VisionDataType.Contour),
                new("count", VisionDataType.Integer), new("found", VisionDataType.Boolean),
                new("measurementValid", VisionDataType.Boolean), new("invalidCount", VisionDataType.Integer),
                new("reason", VisionDataType.String, Required: false), new("effectiveProfileLength", VisionDataType.Double, Required: false),
                new("shape", VisionDataType.String, Required: false), new("nativeMethod", VisionDataType.String, Required: false),
                new("grayConversion", VisionDataType.String, Required: false), new("nativeCompatibility", VisionDataType.String, Required: false),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)
                ,new("partialValid", VisionDataType.Boolean, Required: false),
                new("profileCoordinateOrder", VisionDataType.String, Required: false),
                new("profileUnit", VisionDataType.String, Required: false),
                new("validCount", VisionDataType.Integer, Required: false),
                new("valueKind", VisionDataType.String, Required: false),],
            [
                new("shape", "Measure Shape", "select", "rectangle", Options:
                [
                    new("Rectangle2", "rectangle"), new("Arc", "arc")
                ], Description: "Rectangle2 uses row/column/phi/measureLength1/measureLength2; arc uses row/column/radius/angleStart/angleExtent/annulusRadius."),
                new("method", "Method", "select", "measurePos", Options:
                [
                    new("MeasurePos (single edges)", "measurePos"), new("MeasurePairs (edge pairs)", "measurePairs"),
                    new("MeasureThresh", "measureThresh"), new("MeasureProjection", "measureProjection")
                ], Description: "Native measure method; edges output adapts per method."),
                new("row", "Row", "number", null, -1e9, 1e9, 0.5, Group: "Geometry", Description: "Center row; empty uses the image centre.") { Optional = true },
                new("column", "Column", "number", null, -1e9, 1e9, 0.5, Group: "Geometry", Description: "Center column; empty uses the image centre.") { Optional = true },
                new("phi", "Phi", "number", 0, -180, 180, 0.5, Unit: "deg", Group: "Geometry", VisibleWhen: new("shape", ["rectangle"]), Description: "Rectangle orientation in degrees."),
                new("measureLength1", "Measure Length 1", "number", 40, 1, 100000, 0.5, Unit: "px", Group: "Geometry", VisibleWhen: new("shape", ["rectangle"]), Description: "Half length along the profile direction."),
                new("measureLength2", "Measure Length 2", "number", 2, 0.1, 100000, 0.5, Unit: "px", Group: "Geometry", VisibleWhen: new("shape", ["rectangle"]), Description: "Half width across the profile."),
                new("radius", "Radius", "number", 40, 1, 1e9, 0.5, Unit: "px", Group: "Geometry", VisibleWhen: new("shape", ["arc"]), Description: "Arc mean radius."),
                new("angleStart", "Angle Start", "number", -180, -360, 360, 1, Unit: "deg", Group: "Geometry", VisibleWhen: new("shape", ["arc"]), Description: "Arc start angle in degrees."),
                new("angleExtent", "Angle Extent", "number", 360, 0, 720, 1, Unit: "deg", Group: "Geometry", VisibleWhen: new("shape", ["arc"]), Description: "Arc sweep angle in degrees."),
                new("annulusRadius", "Annulus Radius", "number", 10, 0.1, 1e9, 0.5, Unit: "px", Group: "Geometry", VisibleWhen: new("shape", ["arc"]), Description: "Half width of the annulus."),
                new("sigma", "Sigma", "number", 1, 0.4, 100, 0.1, Group: "Measure", VisibleWhen: new("method", ["measurePos", "measurePairs", "measureThresh"]), Description: "Gaussian smoothing of the 1D profile."),
                new("threshold", "Threshold", "number", 30, 0.5, 255, 1, Group: "Measure", VisibleWhen: new("method", ["measurePos", "measurePairs", "measureThresh"]), Description: "Minimum edge amplitude."),
                new("transition", "Transition", "select", "all", Options:
                [
                    new("All", "all"), new("Dark to light", "positive"), new("Light to dark", "negative")
                ], Group: "Measure", VisibleWhen: new("method", ["measurePos", "measurePairs"]), Description: "Edge polarity filter."),
                new("select", "Select", "select", "all", Options:
                [
                    new("All", "all"), new("First", "first"), new("Last", "last")
                ], Group: "Measure", VisibleWhen: new("method", ["measurePos", "measurePairs", "measureThresh"]), Description: "Which edges inside the profile participate.")
            ],
            "JLVision native 1D measure object: builds a rectangle2 or arc measure, then runs MeasurePos, MeasurePairs, MeasureThresh or MeasureProjection. " +
            "Geometry is validated before the native call: measure lengths, radius/annulus, arc sweep and the profile-image intersection; degenerate or short profiles return found=false with a stable reason (invalid-measure-length, invalid-annulus-radius, zero-arc-extent, center-outside-image, profile-outside-image, insufficient-profile-samples) instead of relying on a non-empty row list. " +
            "Edges use schemaVersion=1 with method-specific payloads: {schemaVersion,method,shape,unit,coordinateOrder,edges,invalidCount,invalidReasons,measurementValid}. " +
            "Position/threshold edges contain position:{x,y}, amplitude and distance; pair edges contain first/second points, amplitudes, width and widthValid; projection edges contain a native-order gray projection sample. " +
            "Coordinates are x=column,y=row in pixels. Missing pair endpoints or invalid width invalidate the measurement instead of silently dropping columns. " +
            "Unlike measure.caliper this node goes through the native measure object, which is what enables arc profiles and gray projection. " +
            "Native quirks of JLVisionLib 1.0.0 honored here: output tuples have inconsistent lengths; pair width falls back to endpoint distance and is always emitted with widthValid, " +
            "and TranslateMeasure / GetMeasureParam / ResetFuzzyMeasure corrupt or fail the measure handle, so no translate parameters are exposed (nativeCompatibility reports this downgrade). diagnostics also records the actual shape/method, effective profile length and gray conversion so a seemingly ignored setting is visible.",
            "builtin", new VisionToolCapabilities(EmitsOverlay: true))
    ];
}
