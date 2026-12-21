using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

/// <summary>
/// 第五批（2026-10-14 精密定位与测量）：轮廓（5A）→ 亚像素测量（5B）→ 形状定位与动态 ROI（5C）。
/// 命名实施前已核对无重复：既有 measure.caliper 为整数像素单点卡尺、measure.blobs 为
/// 外轮廓一步筛选、feature.circle 为霍夫整圆、match.template 为灰度模板匹配；
/// 本批分别为轮廓层级化、亚像素边缘/卡尺线/卡尺圆/椭圆拟合、签名式形状匹配与 ROI 刚体修正。
/// </summary>
public static class Batch5PrecisionCatalog
{
    /// <summary>
    /// match.shape 的宿主协议字段：训练请求（调优工作区临时注入、不落盘）与训练结果元数据（随节点保存）。
    ///
    /// 为什么声明在目录里：这些键的读取发生在 <c>Algorithms/JLVisionMatching*.cs</c>，不在 <c>Nodes/</c> 下，
    /// 而"执行器读取的键必须在目录中声明"的自动闸门（scripts/static-audit.py）按 Nodes/ 的类块扫描，
    /// 过去完全漏掉了它们——一个 16 MB 的隐藏参数没有任何契约约束。声明为 Internal 后：不进配置面板、
    /// 不写新节点默认值、但进入目录契约与生成快照。
    ///
    /// 模型以 base64 存在 <c>trainedModelData</c>（上限 16 MB），<c>trainedModelConfig</c> 是训练参数指纹；
    /// 指纹变化时执行器拒绝使用旧模型并要求重训。
    /// </summary>
    private static readonly ParameterDescriptor[] ShapeMatchHostProtocolParameters =
    [
        HostKey("trainingMode", "boolean", "Workspace request to run one training pass; the result goes to the run summary and is never stored as a workflow parameter."),
        HostKey("trainingPreviewOnly", "boolean", "Return only the training preview image, without producing model data."),
        HostKey("searchPreviewOnly", "boolean", "Return only the search scene image for tuning previews."),
        HostKey("trainingImageData", "text", "Base64 training image supplied by the workspace; takes precedence over the template port."),
        HostKey("trainingCombineModelData", "text", "Multi-view training: JSON array of already trained model blobs (base64)."),
        HostKey("trainingCombineSourceImages", "text", "Multi-view training: JSON array of source images (base64)."),
        HostKey("trainingReferenceModelData", "text", "Reference model blob (base64) used when combining multi-view training samples."),
        HostKey("trainingReferenceOriginImageX", "number", "Reference model origin X in the source image, in pixels."),
        HostKey("trainingReferenceOriginImageY", "number", "Reference model origin Y in the source image, in pixels."),
        HostKey("trainingOriginOverrideX", "number", "Forced origin X for this training pass; NaN follows trainingOriginMode."),
        HostKey("trainingOriginOverrideY", "number", "Forced origin Y for this training pass; NaN follows trainingOriginMode."),
        HostKey("trainedModelData", "text", "Trained shape model blob (base64, 16 MB limit) stored with the node together with trainedModelConfig."),
        HostKey("trainedModelHash", "text", "SHA-256 of the decoded trainedModelData bytes. When present, the executor rejects a model blob whose bytes no longer match the training-time hash."),
        HostKey("trainedModelConfig", "text", "Fingerprint of the training parameters; the executor refuses to reuse a model trained with different settings."),
        HostKey("trainedSourceImage", "text", "Base64 training source image used to echo the model contour in the dialog."),
        HostKey("trainedWidth", "number", "Training source image width in pixels."),
        HostKey("trainedHeight", "number", "Training source image height in pixels."),
        HostKey("trainedOriginX", "number", "Model origin X in image coordinates at training time."),
        HostKey("trainedOriginY", "number", "Model origin Y in image coordinates at training time."),
        HostKey("trainedOriginImageX", "number", "Model origin X inside the training source image (display only)."),
        HostKey("trainedOriginImageY", "number", "Model origin Y inside the training source image (display only)."),
        HostKey("trainedPoseOffsetX", "number", "Pose offset X recorded during multi-view training."),
        HostKey("trainedPoseOffsetY", "number", "Pose offset Y recorded during multi-view training."),
    ];

    private static ParameterDescriptor HostKey(string name, string type, string description)
        => new(name, name, type, Group: "Host Protocol", Internal: true, Description: description);

    public static IReadOnlyList<NodeCatalogItem> Items { get; } =
    [
        // ===== 5A 轮廓族 =====
        new(
            "contour.extract",
            "Contour Extract",
            "Contour",
            [
                new("exec", VisionDataType.Control),
                new("image", VisionDataType.Image),
                new("roi", VisionDataType.Roi, Required: false),
                new("mask", VisionDataType.Image, Required: false)
            ],
            [
                new("image", VisionDataType.Image),
                new("contours", VisionDataType.Contour),
                new("sourceRegion", VisionDataType.Region),
                new("count", VisionDataType.Integer),
                new("emittedCount", VisionDataType.Integer),
                new("inputCount", VisionDataType.Integer),
                new("candidateCount", VisionDataType.Integer),
                new("truncated", VisionDataType.Boolean),
                new("found", VisionDataType.Boolean),
                new("sampledCount", VisionDataType.Integer),
                new("topologyChangeCount", VisionDataType.Integer),
                new("samplingJson", VisionDataType.String),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)
            ],
            [
                new("mode", "Retrieval", "select", "external", Options:
                [
                    new("External only", "external"),
                    new("External + holes", "all"),
                    new("Full hierarchy (tree)", "tree"),
                    new("Holes only", "holes")
                ], Group: "Retrieval", Description: "Retrieve external contours, external+holes (ccomp), full nested hierarchy (tree), or holes only. Unknown modes fail."),
                new("connectivity", "Connectivity", "select", "8", Options:
                [
                    new("8-connected", "8"),
                    new("4-connected", "4")
                ], Group: "Retrieval", Description: "Pixel connectivity for foreground contour extraction: 8-connected or 4-connected."),
                new("approximation", "Chain Approximation", "select", "simple", Options:
                [
                    new("Simple (compress segments)", "simple"),
                    new("None (all boundary points)", "none"),
                    new("Teh-Chin L1", "tc89L1"),
                    new("Teh-Chin Kcos", "tc89Kcos")
                ], Group: "Retrieval", Description: "Chain-code contour point compression mode."),
                new("binarize", "Binarize", "select", "auto", Options:
                [
                    new("Otsu (auto)", "auto"),
                    new("Fixed threshold", "fixed"),
                    new("Adaptive threshold", "adaptive"),
                    new("Non-zero pixels", "direct")
                ], Group: "Binarize",
                    Description: "auto=Otsu; fixed uses Threshold; adaptive uses Gaussian local threshold; direct treats every non-zero pixel as foreground."),
                new("threshold", "Threshold", "number", 128, 0, 255, 1, Group: "Binarize", VisibleWhen: new("binarize", ["fixed"]), Description: "Used only when Binarize = fixed threshold; must be finite in 0..255."),
                new("adaptiveBlockSize", "Adaptive Block Size", "number", 15, 3, 255, 2, Group: "Binarize", VisibleWhen: new("binarize", ["adaptive"]), Description: "Odd neighborhood size in 3..255 used when Binarize = adaptive."),
                new("adaptiveC", "Adaptive Offset C", "number", 5, -255, 255, 1, Group: "Binarize", VisibleWhen: new("binarize", ["adaptive"]), Description: "Constant subtracted from local weighted mean when Binarize = adaptive."),
                new("invert", "Dark Objects", "boolean", false, Group: "Binarize", Description: "Treat dark-on-light as foreground."),
                new("subpixel", "Subpixel Refinement", "boolean", false, Group: "Precision", Description: "Refine contour boundary points to subpixel edge positions using local image gradient."),
                new("minArea", "Min Area", "number", 0, 0, 99999999, 1, Unit: "px²", Group: "Filter", Description: "Minimum contour area in pixels."),
                new("maxCount", "Max Contours", "number", 200, 1, 2000, 1, Group: "Filter", Description: "Keep the first 1..2000 contours that pass the area filter; additional qualifying contours are truncated."),
                new("failOnTruncate", "Fail On Truncation", "boolean", false, Group: "Filter", Description: "When enabled, candidateCount > maxCount fails atomically instead of emitting a truncated list."),
                new("maxPoints", "Point Budget", "number", 2000, 16, 20000, 1, Group: "Filter",
                    Description: "Contours are evenly subsampled to this budget so graph data stays bounded.")
            ],
            "Extract contours with hierarchy (external/holes). Wire: binary or Otsu-capable image → Contour list; empty → found=false (not a hard fail). Key params: hierarchy mode. count is the emitted length and inputCount the pre-cap candidate count, so truncated=true means maxCount (default 200) cut the list and more contours exist than the outputs show. Chain to contour.filter, thickness, roundness/straightness. Binarize first or rely on built-in Otsu.",
            "builtin",
            new VisionToolCapabilities(SupportsRoi: true, EmitsOverlay: true)),
        new(
            "contour.filter",
            "Contour Filter",
            "Contour",
            [new("exec", VisionDataType.Control), new("contours", VisionDataType.Contour)],
            [
                new("contours", VisionDataType.Contour),
                new("count", VisionDataType.Integer),
                new("inputCount", VisionDataType.Integer),
                new("matchedCount", VisionDataType.Integer),
                new("droppedCount", VisionDataType.Integer),
                new("truncated", VisionDataType.Boolean),
                new("sourceIndicesJson", VisionDataType.String),
                new("rejectionReasonsJson", VisionDataType.String),
                new("conditionHitsJson", VisionDataType.String),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)
            ],
            [
                new("combineMode", "Combine Mode", "select", "and", Options:
                [
                    new("AND (all active)", "and"),
                    new("OR (any active)", "or")
                ], Group: "Logic", Description: "How multiple active filter conditions are combined."),
                new("negate", "Negate (NOT)", "boolean", false, Group: "Logic", Description: "Invert the combined condition result (NOT)."),
                new("minArea", "Min Area", "number", 0, 0, 99999999, 1, Unit: "px²", Group: "Geometry", Description: "Keep contours whose area is at least this value (px²)."),
                new("maxArea", "Max Area (0=unlimited)", "number", 0, 0, 99999999, 1, Unit: "px²", Group: "Geometry", Description: "Keep contours whose area is at most this value; 0 disables the upper bound."),
                new("minPerimeter", "Min Perimeter", "number", 0, 0, 99999999, 1, Unit: "px", Group: "Geometry", Description: "Keep contours whose perimeter is at least this value (px)."),
                new("maxPerimeter", "Max Perimeter (0=unlimited)", "number", 0, 0, 99999999, 1, Unit: "px", Group: "Geometry", Description: "Keep contours whose perimeter is at most this value; 0 disables the upper bound."),
                new("minBboxWidth", "Min BBox Width", "number", 0, 0, 100000, 1, Unit: "px", Group: "Geometry", Description: "Minimum bounding-box width in pixels."),
                new("maxBboxWidth", "Max BBox Width (0=unlimited)", "number", 0, 0, 100000, 1, Unit: "px", Group: "Geometry", Description: "Maximum bounding-box width in pixels; 0 disables upper bound."),
                new("minBboxHeight", "Min BBox Height", "number", 0, 0, 100000, 1, Unit: "px", Group: "Geometry", Description: "Minimum bounding-box height in pixels."),
                new("maxBboxHeight", "Max BBox Height (0=unlimited)", "number", 0, 0, 100000, 1, Unit: "px", Group: "Geometry", Description: "Maximum bounding-box height in pixels; 0 disables upper bound."),
                new("minCircularity", "Min Circularity", "number", 0, 0, 1, 0.01, Group: "Geometry", Description: "Lower circularity bound in [0,1]; must be <= maxCircularity."),
                new("maxCircularity", "Max Circularity", "number", 1, 0, 1, 0.01, Group: "Geometry", Description: "Upper circularity bound in [0,1]; must be >= minCircularity."),
                new("minRectangularity", "Min Rectangularity", "number", 0, 0, 1, 0.01, Group: "Geometry", Description: "Minimum area / minAreaRectArea ratio in [0,1]."),
                new("maxRectangularity", "Max Rectangularity", "number", 1, 0, 1, 0.01, Group: "Geometry", Description: "Maximum area / minAreaRectArea ratio in [0,1]."),
                new("minAspectRatio", "Min Aspect Ratio", "number", 0, 0, 10000, 0.1, Group: "Geometry", Description: "Minimum major/minor axis ratio (>= 1 for non-degenerate contours); 0 disables."),
                new("maxAspectRatio", "Max Aspect Ratio (0=unlimited)", "number", 0, 0, 10000, 0.1, Group: "Geometry", Description: "Maximum major/minor axis ratio; 0 disables upper bound."),
                new("minConvexity", "Min Convexity", "number", 0, 0, 1, 0.01, Group: "Geometry", Description: "Minimum solidity/convexity (area / convexHullArea) in [0,1]."),
                new("maxConvexity", "Max Convexity", "number", 1, 0, 1, 0.01, Group: "Geometry", Description: "Maximum solidity/convexity (area / convexHullArea) in [0,1]."),
                new("minAngleDeg", "Min Angle (deg)", "number", -180, -180, 180, 1, Unit: "°", Group: "Geometry", Description: "Minimum principal-axis angle in degrees [-180, 180]."),
                new("maxAngleDeg", "Max Angle (deg)", "number", 180, -180, 180, 1, Unit: "°", Group: "Geometry", Description: "Maximum principal-axis angle in degrees [-180, 180]."),
                new("hierarchy", "Hierarchy", "select", "any", Options:
                [
                    new("Any", "any"),
                    new("External only", "external"),
                    new("Holes only", "holes")
                ], Group: "Hierarchy", Description: "Retain any, external-only, or hole-only contours."),
                new("closedFilter", "Closure", "select", "any", Options:
                [
                    new("Any", "any"),
                    new("Closed only", "closed"),
                    new("Open only", "open")
                ], Group: "Hierarchy", Description: "Filter by whether the contour is closed or open."),
                new("minHoleCount", "Min Hole Count", "number", 0, 0, 10000, 1, Group: "Hierarchy", Description: "Minimum number of direct child hole contours."),
                new("maxHoleCount", "Max Hole Count (-1=unlimited)", "number", -1, -1, 10000, 1, Group: "Hierarchy", Description: "Maximum number of direct child hole contours; -1 disables upper bound."),
                new("windowEnabled", "Enable Position Window", "boolean", false, Group: "Position", Description: "Explicit enable switch. Disabled windows (including all-zero values) do not filter; enabled windows require positive finite dimensions."),
                new("windowX", "Window X", "number", -1, -1000000, 1000000, 1, Unit: "px", Group: "Position", Description: "Position-window origin X in the original image coordinate system."),
                new("windowY", "Window Y (-1=off)", "number", -1, -1, 100000, 1, Unit: "px", Group: "Position", Description: "Position-window origin Y; bounding-box center must fall inside the window."),
                new("windowWidth", "Window Width", "number", 0, 0, 100000, 1, Unit: "px", Group: "Position", Description: "Position-window width in pixels; 0 disables the window."),
                new("windowHeight", "Window Height", "number", 0, 0, 100000, 1, Unit: "px", Group: "Position", Description: "Position-window height in pixels; 0 disables the window."),
                new("sortBy", "Sort By", "select", "none", Options:
                [
                    new("None (input order)", "none"),
                    new("Area", "area"),
                    new("Perimeter", "perimeter"),
                    new("Circularity", "circularity"),
                    new("Rectangularity", "rectangularity"),
                    new("Aspect Ratio", "aspectRatio"),
                    new("Convexity", "convexity"),
                    new("Hole Count", "holeCount"),
                    new("Angle", "angle"),
                    new("Center X", "x"),
                    new("Center Y", "y")
                ], Group: "Limit", Description: "Optional sort key applied to matched contours before maxCount truncation."),
                new("sortOrder", "Sort Order", "select", "desc", Options:
                [
                    new("Descending", "desc"),
                    new("Ascending", "asc")
                ], Group: "Limit", Description: "Sort direction when Sort By is not none."),
                new("maxCount", "Max Contours", "number", 200, 1, 2000, 1, Group: "Limit", Description: "Hard cap on kept contours (1..2000). truncated is true only when qualifying contours exceed this cap; ordinary filtering does not count as truncation."),
                new("failOnTruncate", "Fail On Truncation", "boolean", false, Group: "Limit", Description: "When enabled, exceeding maxCount fails atomically instead of emitting a partial contour list.")
            ],
            "Filter an existing Contour list by area, circularity, hierarchy and a position window (bbox center inside the window). Wire: contours → filtered contours; compose after contour.extract (no re-extraction). Over-strict gates clear the list; window must share the image coordinate frame.",
            "builtin",
            new VisionToolCapabilities(EmitsOverlay: false)),
        new(
            "contour.properties",
            "Contour Properties",
            "Contour",
            [new("exec", VisionDataType.Control), new("contours", VisionDataType.Contour)],
            [
                new("properties", VisionDataType.ContourProperties),
                new("detections", VisionDataType.DetectionList),
                new("count", VisionDataType.Integer),
                new("selected", VisionDataType.Integer),
                new("center", VisionDataType.Point2D),
                new("circle", VisionDataType.Circle),
                new("rectangle", VisionDataType.Rectangle2D),
                new("pose", VisionDataType.Pose2D),
                new("area", VisionDataType.Double),
                new("circularity", VisionDataType.Double),
                new("perimeter", VisionDataType.Double),
                new("solidity", VisionDataType.Double),
                new("extent", VisionDataType.Double),
                new("aspectRatio", VisionDataType.Double),
                new("equivalentDiameter", VisionDataType.Double),
                new("rectangularity", VisionDataType.Double, Required: false),
                new("majorAxisLength", VisionDataType.Double, Required: false),
                new("minorAxisLength", VisionDataType.Double, Required: false),
                new("principalAngleDeg", VisionDataType.Double, Required: false),
                new("maxCurvature", VisionDataType.Double, Required: false),
                new("holeCount", VisionDataType.Integer, Required: false),
                new("startPoint", VisionDataType.Point2D, Required: false),
                new("endPoint", VisionDataType.Point2D, Required: false),
                new("isClosed", VisionDataType.Boolean, Required: false),
                new("isSelfIntersecting", VisionDataType.Boolean, Required: false),
                new("orientation", VisionDataType.String, Required: false),
                new("pixelArea", VisionDataType.Double, Required: false),
                new("geometricArea", VisionDataType.Double, Required: false),
                new("subpixelArea", VisionDataType.Double, Required: false),
                new("externalArea", VisionDataType.Double, Required: false),
                new("netArea", VisionDataType.Double, Required: false),
                new("geometryValid", VisionDataType.Boolean), new("invalidFields", VisionDataType.String),
                new("metadataConsistent", VisionDataType.Boolean), new("metadataMismatchedCount", VisionDataType.Integer),
                new("geometrySource", VisionDataType.String),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)
            ],
            [
                new("selectBy", "Select", "select", "largest", Options:
                [
                    new("Largest area", "largest"),
                    new("Smallest area", "smallest"),
                    new("First", "first"),
                    new("Last", "last"),
                    new("By index", "index")
                ], Group: "Selection", Description: "Which contour the scalar outputs describe: largest/smallest area, first/last in the list, or an explicit index."),
                new("index", "Index", "number", 0, 0, 100000, 1, Group: "Selection", VisibleWhen: new("selectBy", ["index"]), Description: "Zero-based position in the input list, used only when Select = by index; out of range fails."),
                new("metadataPolicy", "Metadata Consistency", "select", "report",
                    Options: [new("Report mismatches", "report"), new("Reject mismatches", "reject")],
                    Group: "Validation",
                    Description: "Compares declared Area/Perimeter/BoundingBox with the current point list. report flags metadataConsistent=false (expected after point subsampling); reject fails explicitly.")
            ],
            "Compute derived contour geometry (centroid, min-area rotated rectangle, solidity, extent, aspect ratio, equivalent diameter) with strict selectBy/index checks, scalar ports for the selected contour, overlays and diagnostics. Area is geometric contour area, not the foreground pixel count returned by region.fromMask. Empty input or contours with fewer than 3 points fail.",
            "builtin",
            new VisionToolCapabilities(EmitsOverlay: true)),

        // ===== 5B 亚像素测量族 =====
        new(
            "feature.edgeSubpixel",
            "Subpixel Edge",
            "Feature",
            [
                new("exec", VisionDataType.Control),
                new("image", VisionDataType.Image),
                new("searchLine", VisionDataType.Line2D, Required: false),
                new("transform", VisionDataType.Transform2D, Required: false),
                new("roi", VisionDataType.Roi, Required: false)
            ],
            [
                new("image", VisionDataType.Image),
                new("found", VisionDataType.Boolean),
                new("point", VisionDataType.Point2D, Required: false),
                new("strength", VisionDataType.Double, Required: false),
                // 亚像素边缘与 measure.caliper 共用同一套边缘质量评估（GeometryNodes.Caliper.cs 107-110），
                // 输出必须在这里声明为可选端口，否则运行期会报 undeclared output。
                new("edgeQuality", VisionDataType.Double, Required: false),
                new("edgeSignalToNoise", VisionDataType.Double, Required: false),
                new("positionUncertainty", VisionDataType.Double, Required: false),
                new("fitError", VisionDataType.Double, Required: false),
                new("sampleCount", VisionDataType.Integer, Required: false),
                new("searchLineSource", VisionDataType.String),
                new("effectiveSampleWidth", VisionDataType.Integer),
                new("fallbackUsed", VisionDataType.Boolean),
                new("fallbackReason", VisionDataType.String),
                new("filterBackend", VisionDataType.String, Required: false), new("effectiveSigma", VisionDataType.Double, Required: false),
                new("contrastUnit", VisionDataType.String, Required: false),
                new("normalizationMode", VisionDataType.String, Required: false),
                new("sourceBitDepth", VisionDataType.Integer, Required: false),
                new("searchLine", VisionDataType.Line2D),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)
            ],
            [
                new("startX", "Start X", "number", 120, -10000000, 10000000, 1, Unit: "px", Group: "Search Line", Description: "Search-line start X in pixels.") { OverriddenByPorts = ["searchLine"] },
                new("startY", "Start Y", "number", 240, -10000000, 10000000, 1, Unit: "px", Group: "Search Line", Description: "Search-line start Y in pixels.") { OverriddenByPorts = ["searchLine"] },
                new("endX", "End X", "number", 520, -10000000, 10000000, 1, Unit: "px", Group: "Search Line", Description: "Search-line end X in pixels.") { OverriddenByPorts = ["searchLine"] },
                new("endY", "End Y", "number", 240, -10000000, 10000000, 1, Unit: "px", Group: "Search Line", Description: "Search-line end Y in pixels.") { OverriddenByPorts = ["searchLine"] },
                new("sampleWidth", "Projection Length", "number", 5, 1, 99, 2, Unit: "px", Group: "Sampling",
                    Description: "The projection width must be odd; even values are rounded up to the next odd value (for example, 4 becomes 5). Length is averaged along the expected edge; larger values smooth local noise but may merge nearby features."),
                new("minContrast", "Min Contrast", "number", 8, 0, 255, 1, Unit: "gray", Group: "Sampling", Description: "Minimum contrast required for an edge."),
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
                    new("First from end", "firstfromend")
                ], Group: "Sampling", Description: "Scan direction along the search geometry."),
                new("refine", "Refine", "select", "parabolic", Options:
                [
                    new("Parabolic (subpixel)", "parabolic"),
                    new("No parabolic refinement", "none")
                ], Group: "Sampling", Description: "Enable subpixel refinement of the edge location."),
                new("sigma", "Sigma", "number", 1, 0.4, 100, 0.1, Group: "Sampling", Description: "Gaussian smoothing sigma of the native 1D edge filter. Larger values suppress noise but can blur closely spaced edges; profiles shorter than 8 samples use a managed gradient fallback that ignores sigma. The default 1 preserves previous behavior.")
            ,

                ],
            "Subpixel edge location along a search line. Measurements use 8-bit grayscale; UInt16 input is scaled linearly from its full range to 0..255. Optional rigid px-to-px transform maps reference searchLine/endpoint parameters to the current image, including sampling direction. ROI inputs are already in current image coordinates. No edge above the contrast threshold returns found=false.",
            "builtin",
            new VisionToolCapabilities(SupportsRoi: true, EmitsOverlay: true), RoiImageBindings: [new("roi", "image")]),
        new(
            "measure.caliperLine",
            "Caliper Line",
            "Measurement",
            [
                new("exec", VisionDataType.Control),
                new("image", VisionDataType.Image),
                new("searchLine", VisionDataType.Line2D, Required: false),
                new("transform", VisionDataType.Transform2D, Required: false),
                new("roi", VisionDataType.Roi, Required: false)
            ],
            [
                new("image", VisionDataType.Image),
                new("found", VisionDataType.Boolean),
                new("point", VisionDataType.Point2D, Required: false),
                new("line", VisionDataType.Line2D, Required: false),
                new("strength", VisionDataType.Double, Required: false),
                new("fitError", VisionDataType.Double, Required: false),
                new("allRms", VisionDataType.Double, Required: false), new("allMaxResidual", VisionDataType.Double, Required: false),
                new("robustRms", VisionDataType.Double, Required: false), new("robustMaxResidual", VisionDataType.Double, Required: false),
                new("ignoredStationsJson", VisionDataType.String, Required: false), new("acceptanceMetric", VisionDataType.String),
                new("axialSpanUsed", VisionDataType.Double), new("axialCoverageRatio", VisionDataType.Double),
                new("minAxialCoverageRatio", VisionDataType.Double),
                new("requestedSpan", VisionDataType.Double), new("fitSpan", VisionDataType.Double), new("lineSpan", VisionDataType.Double),
                new("extrapolatePx", VisionDataType.Double), new("extrapolatedLine", VisionDataType.Line2D, Required: false),
                new("angleUncertaintyDeg", VisionDataType.Double, Required: false),
                new("sampleCount", VisionDataType.Integer, Required: false),
                new("ignoredCount", VisionDataType.Integer, Required: false),
                new("searchLine", VisionDataType.Line2D),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)
            
                ,new("angleUncertaintyAvailable", VisionDataType.Boolean, Required: false),
                new("angleUncertaintyKind", VisionDataType.String, Required: false),
                new("caliperDiagnosticsJson", VisionDataType.String, Required: false),
                new("caliperDiagnosticsTruncated", VisionDataType.Boolean, Required: false),],
            [
                new("startX", "Start X", "number", 120, -10000000, 10000000, 1, Unit: "px", Group: "Search Line", Description: "Search-line start X in image pixels before the optional rigid transform.") { OverriddenByPorts = ["searchLine"] },
                new("startY", "Start Y", "number", 240, -10000000, 10000000, 1, Unit: "px", Group: "Search Line", Description: "Search-line start Y in image pixels before the optional rigid transform.") { OverriddenByPorts = ["searchLine"] },
                new("endX", "End X", "number", 520, -10000000, 10000000, 1, Unit: "px", Group: "Search Line", Description: "Search-line end X in image pixels before the optional rigid transform.") { OverriddenByPorts = ["searchLine"] },
                new("endY", "End Y", "number", 240, -10000000, 10000000, 1, Unit: "px", Group: "Search Line", Description: "Search-line end Y in image pixels before the optional rigid transform.") { OverriddenByPorts = ["searchLine"] },
                new("sampleWidth", "Sample Width", "number", 5, 1, 99, 2, Unit: "px", Group: "Sampling",
                    Description: "The projection width must be odd; even values are rounded up to the next odd value (for example, 4 becomes 5)."),
                new("minContrast", "Min Contrast", "number", 8, 0, 255, 1, Unit: "gray", Group: "Sampling", Description: "Minimum gray-level step along each profile for an edge to be accepted."),
                new("polarity", "Polarity", "select", "Any", Options:
                [
                    new("Any", "Any"),
                    new("Rising", "Rising"),
                    new("Falling", "Falling")
                ], Group: "Sampling", Description: "Accept only rising (dark-to-light), falling (light-to-dark), or any edge along each profile."),
                new("direction", "Direction", "select", "strongest", Options:
                [
                    new("Strongest", "strongest"),
                    new("First from start", "firstfromstart"),
                    new("First from end", "firstfromend")
                ], Group: "Sampling", Description: "Which accepted edge to keep when a profile contains several: strongest, first from the start, or first from the end."),
                new("refine", "Refine", "select", "parabolic", Options:
                [
                    new("Parabolic (subpixel)", "parabolic"),
                    new("No parabolic refinement", "none")
                ], Group: "Sampling", Description: "Parabolic interpolation around the strongest profile sample for subpixel edge position, or whole-pixel only."),
                new("sigma", "Sigma", "number", 1, 0.4, 100, 0.1, Group: "Sampling", Description: "Gaussian smoothing sigma of the native 1D edge filter. Larger values suppress noise but can blur closely spaced edges; profiles shorter than 8 samples use a managed gradient fallback that ignores sigma. The default 1 preserves previous behavior."),
                new("edgeLength", "Caliper Span (0=auto)", "number", 0, 0, 10000, 1, Unit: "px", Group: "Sampling", Description: "Spread of parallel profiles along the expected edge; zero uses the search-line length."),
                new("caliperCount", "Caliper Count", "number", 9, 3, 101, 1, Group: "Sampling", Description: "Number of parallel search profiles along the edge span."),
                new("minValidCalipers", "Minimum Valid Calipers", "number", 3, 3, 101, 1, Group: "Fit",
                    Description: "Require at least this many edge points to remain after outlier rejection; the default preserves the three-point fit minimum."),
                new("maxFitOutliers", "Max Fit Outliers", "number", 1, 0, 16, 1, Group: "Fit",
                    Description: "Ignore up to this many edge points when their orthogonal residual exceeds the threshold."),
                new("fitOutlierThreshold", "Fit Outlier Threshold", "number", 2, 0, 100, 0.1, Unit: "px", Group: "Fit",
                    Description: "A point can be excluded when its distance from the fitted line exceeds this value."),
                new("maxFitError", "Max Fit Error (0=off)", "number", 0, 0, 100, 0.1, Unit: "px", Group: "Fit",
                    Description: "Return found=false when the selected acceptance residual exceeds this value; zero disables this quality gate."),
                new("acceptanceMetric", "Acceptance Metric", "select", "all", Group: "Fit", Options:
                    [new("All points (maximum residual)", "all"), new("Robust inliers (RMS)", "robust")],
                    Description: "Default all prevents outlier rejection from hiding defects. robust explicitly accepts the post-rejection RMS."),
                new("minAxialCoverageRatio", "Min Axial Coverage (0=off)", "number", 0, 0, 1, 0.05, Group: "Fit",
                    Description: "Require the used edge points to span at least this fraction of the caliper span. Count alone is not enough: three clustered points can fit a numerically stable line that says nothing about the measured edge."),
                new("extrapolatePx", "Extrapolate Line (0=off)", "number", 0, 0, 100000, 0.5, Unit: "px", Group: "Fit",
                    Description: "Extend the fitted line this far on both ends into extrapolatedLine without changing line. fitSpan/requestedSpan/lineSpan make the measured versus extrapolated extent explicit so downstream position checks cannot mistake an extrapolated segment for measured support.")
            ,
                ],
            "Caliper line measurement with orthogonal RMS fit error, bounded outlier rejection, and an optional maximum fit-error quality gate. Measurements use 8-bit grayscale; UInt16 input is scaled linearly from its full range to 0..255. Out-of-image profiles are clipped without changing their direction and the visible profile lines are shown in the result. Green points were used for the fit; orange points were ignored. requestedSpan is the requested caliper span, fitSpan is the extent of the returned fitted line from retained points, lineSpan adds extrapolatePx on both ends, and angleUncertaintyDeg is the slope standard error from the retained residuals and axial spread (omitted when not estimable). Optional rigid px-to-px transform maps reference searchLine/endpoint parameters and the parallel sampling layout into the current image. ROI inputs are already in current image coordinates. The minimum valid caliper gate is checked after outlier rejection.",
            "builtin",
            new VisionToolCapabilities(SupportsRoi: true, EmitsOverlay: true), RoiImageBindings: [new("roi", "image")]),
        new(
            "measure.caliperCircle",
            "Caliper Circle",
            "Measurement",
            [
                new("exec", VisionDataType.Control),
                new("image", VisionDataType.Image),
                new("circle", VisionDataType.Circle, Required: false),
                new("transform", VisionDataType.Transform2D, Required: false),
                new("roi", VisionDataType.Roi, Required: false)
            ],
            [
                new("image", VisionDataType.Image),
                new("found", VisionDataType.Boolean),
                new("sourceBitDepth", VisionDataType.Integer),
                new("normalizationMode", VisionDataType.String),
                new("grayScale", VisionDataType.Double),
                new("contrastUnit", VisionDataType.String),
                new("circle", VisionDataType.Circle, Required: false),
                new("center", VisionDataType.Point2D, Required: false),
                new("radius", VisionDataType.Double, Required: false),
                new("radiusMin", VisionDataType.Double, Required: false),
                new("radiusMax", VisionDataType.Double, Required: false),
                new("radiusSpread", VisionDataType.Double, Required: false),
                new("fitError", VisionDataType.Double, Required: false),
                new("allRms", VisionDataType.Double, Required: false), new("allMaxResidual", VisionDataType.Double, Required: false),
                new("robustRms", VisionDataType.Double, Required: false), new("robustMaxResidual", VisionDataType.Double, Required: false),
                new("ignoredSamplesJson", VisionDataType.String, Required: false), new("acceptanceMetric", VisionDataType.String),
                new("coverageDeg", VisionDataType.Double), new("maxGapDeg", VisionDataType.Double),
                new("minCoverageDeg", VisionDataType.Double), new("maxAngularGapDeg", VisionDataType.Double),
                new("angularCoverageOk", VisionDataType.Boolean),
                new("sampleCount", VisionDataType.Integer, Required: false),
                new("ignoredCount", VisionDataType.Integer, Required: false),
                new("diagnostics", VisionDataType.String),
                new("next", VisionDataType.Control)
            
                ,new("angleDirection", VisionDataType.String, Required: false),
                new("coverageDefinition", VisionDataType.String, Required: false),
                new("deviationFilterStage", VisionDataType.String, Required: false),
                new("physicalCoverageDeg", VisionDataType.Double, Required: false),
                new("postfitDeviationExceeded", VisionDataType.Boolean, Required: false),],
            [
                new("centerX", "Center X", "number", 320, -10000000, 10000000, 1, Unit: "px", Group: "Nominal Circle", Description: "Nominal circle center X in image pixels before optional rigid transform.") { OverriddenByPorts = ["circle"] },
                new("centerY", "Center Y", "number", 240, -10000000, 10000000, 1, Unit: "px", Group: "Nominal Circle", Description: "Nominal circle center Y in image pixels before optional rigid transform.") { OverriddenByPorts = ["circle"] },
                new("radius", "Nominal Radius", "number", 100, 1, 10000000, 1, Unit: "px", Group: "Nominal Circle", Description: "Expected circle radius in pixels used as the radial search mid-line.") { OverriddenByPorts = ["circle"] },
                new("angleStartDeg", "Angle Start", "number", -180, -360, 360, 1, Unit: "deg", Group: "Arc", Description: "Arc start angle in degrees; full circles typically use -180..180."),
                new("angleEndDeg", "Angle End", "number", 180, -360, 360, 1, Unit: "deg", Group: "Arc", Description: "Arc end angle in degrees; must differ from angleStartDeg for a measurable arc."),
                new("samplingMode", "Sampling Mode", "select", "count", Options:
                [
                    new("Caliper Count", "count"),
                    new("Angle Step (Legacy)", "step")
                ], Group: "Arc", Description: "Distribute radial calipers by count or by fixed angular step."),
                new("caliperCount", "Caliper Count", "number", 72, 3, 361, 1, Unit: "", Group: "Arc",
                    Description: "Number of radial calipers. Full circles distribute them without duplicating the end angle; partial arcs include both ends.",
                    VisibleWhen: new("samplingMode", ["count"])),
                new("angleStepDeg", "Angle Step (Legacy)", "number", 5, 0.5, 45, 0.5, Unit: "deg", Group: "Arc",
                    Description: "Fixed angular interval. Full circles omit the duplicate end ray; partial arcs sample from the start by this interval and may stop before the end.",
                    VisibleWhen: new("samplingMode", ["step"])),
                new("radialBand", "Radial Search Half-Width", "number", 8, 1, 500, 1, Unit: "px", Group: "Sampling",
                    Description: "Searches from max(0, nominal radius minus this value) to nominal radius plus this value; the radial search never crosses the center."),
                new("minContrast", "Min Contrast", "number", 8, 0, 255, 1, Unit: "gray", Group: "Sampling", Description: "Minimum edge contrast in 8-bit gray levels required to accept a spoke sample."),
                new("inputBitDepth", "Input Bit Depth", "select", "auto", Group: "Sampling", Options:
                [
                    new("Auto (UInt16 full range)", "auto"),
                    new("8 bit", "8"),
                    new("10 bit", "10"),
                    new("12 bit", "12"),
                    new("14 bit", "14"),
                    new("16 bit", "16")
                ], Description: "Effective bit depth of a UInt16 source. Auto keeps the legacy full-range 1/257 mapping; 10/12/14/16 maps 0..(2^bits-1) to 0..255 so minContrast keeps its physical meaning. Ignored for 8-bit images. sourceBitDepth/normalizationMode/grayScale record what actually happened."),
                new("polarity", "Polarity", "select", "Any", Options:
                [
                    new("Any", "Any"),
                    new("Rising", "Rising"),
                    new("Falling", "Falling")
                ], Group: "Sampling", Description: "Edge polarity filter applied along each radial profile."),
                new("searchDirection", "Search Direction", "select", "strongest", Options:
                [
                    new("Strongest Edge", "strongest"),
                    new("First from Start", "firstfromstart"),
                    new("First from End", "firstfromend")
                ], Group: "Sampling", Description: "Which edge along the radial band is retained for the fit."),
                new("sampleWidth", "Projection Length", "number", 3, 1, 99, 2, Unit: "px", Group: "Sampling",
                    Description: "The projection width must be odd; even values are rounded up to the next odd value (for example, 4 becomes 5). Length is averaged along the circle tangent; larger values smooth local noise but may merge nearby edges."),
                new("sigma", "Sigma", "number", 1, 0.4, 100, 0.1, Group: "Sampling", Description: "Gaussian smoothing sigma of the native 1D edge filter. Larger values suppress noise but can blur closely spaced edges; profiles shorter than 8 samples use a managed gradient fallback that ignores sigma. The default 1 preserves previous behavior."),
                new("maxRadiusDeviation", "Max Radius Deviation (0=off)", "number", 0, 0, 5000, 1, Unit: "px", Group: "Sampling",
                    Description: "Reject each spoke before fitting when its edge radius is farther than this from the nominal radius."),
                new("minValidCalipers", "Minimum Valid Calipers", "number", 3, 3, 361, 1, Group: "Fit",
                    Description: "Require at least this many edge points to remain after outlier rejection; increase it to prevent sparse arcs from producing a measurement."),
                new("maxFitOutliers", "Max Fit Outliers", "number", 2, 0, 16, 1, Group: "Fit",
                    Description: "After an initial fit, discard up to this many points whose radial residual exceeds the threshold."),
                new("fitOutlierThreshold", "Fit Outlier Threshold", "number", 2, 0, 100, 0.1, Unit: "px", Group: "Fit",
                    Description: "Maximum allowed point-to-circle residual before a point can be excluded from the refit."),
                new("fitRadiusTolerance", "Fit Radius Tolerance (0=off)", "number", 0, 0, 5000, 0.1, Unit: "px", Group: "Fit",
                    Description: "Reject the fitted circle when its radius differs from the nominal radius by more than this amount."),
                new("maxFitError", "Max Fit Error (0=off)", "number", 0, 0, 100, 0.1, Unit: "px", Group: "Fit",
                    Description: "Return found=false when the selected acceptance residual exceeds this value; zero disables this quality gate."),
                new("acceptanceMetric", "Acceptance Metric", "select", "all", Group: "Fit", Options:
                    [new("All points (maximum residual)", "all"), new("Robust inliers (RMS)", "robust")],
                    Description: "Default all keeps real local defects in the quality gate even when robust fitting excludes them."),
                new("minCoverageDeg", "Minimum Angular Coverage (0=off)", "number", 0, 0, 360, 1, Unit: "deg", Group: "Arc",
                    Description: "Require the used spokes to cover this angular span (360 minus the largest gap). Count alone lets a few spokes bunched on a short arc drive the fit."),
                new("maxAngularGapDeg", "Max Angular Gap (0=off)", "number", 0, 0, 360, 1, Unit: "deg", Group: "Arc",
                    Description: "Reject the fit when the largest angular hole between used spokes exceeds this, even if total coverage passes.")
            ],
            "Caliper circle measurement with selectable radial sampling, edge direction, bounded outlier rejection, and an optional maximum fit-error quality gate. Measurements use 8-bit grayscale. For UInt16 sources inputBitDepth selects the normalization: auto keeps the legacy full-range 1/257 mapping, while 10/12/14/16 maps 0..(2^bits-1) to 0..255 so minContrast is physically comparable. sourceBitDepth/normalizationMode/grayScale/contrastUnit (8-bit-gray-levels) record the actual conversion; the 8-bit path is unchanged. Each radial segment is clipped to the image while preserving its direction. Optional rigid px-to-px transform maps the reference circle input/nominal center and arc angles into the current image; do not also supply an already corrected circle. ROI inputs are already in current image coordinates. Without transform the optional circle input is used directly in the current image. The minimum valid caliper gate is checked after outlier rejection.",
            "builtin",
            new VisionToolCapabilities(SupportsRoi: true, EmitsOverlay: true), RoiImageBindings: [new("roi", "image")]),
        new(
            "measure.fitEllipse",
            "Ellipse Fit",
            "Measurement",
            [new("exec", VisionDataType.Control), new("contours", VisionDataType.Contour)],
            [
                new("contours", VisionDataType.Contour),
                new("rectangle", VisionDataType.Rectangle2D),
                new("center", VisionDataType.Point2D),
                new("pose", VisionDataType.Pose2D),
                new("width", VisionDataType.Double),
                new("height", VisionDataType.Double),
                new("angle", VisionDataType.Double),
                new("angleMod180", VisionDataType.Double),
                new("semiMajor", VisionDataType.Double),
                new("semiMinor", VisionDataType.Double),
                new("axisPolarityKnown", VisionDataType.Boolean),
                new("axisRatio", VisionDataType.Double),
                new("rmsError", VisionDataType.Double),
                new("maxRadialError", VisionDataType.Double),
                new("selectedIndex", VisionDataType.Integer),
                new("candidateCount", VisionDataType.Integer),
                new("selectionMetric", VisionDataType.String),
                new("found", VisionDataType.Boolean),
                new("reason", VisionDataType.String),
                new("evaluationState", VisionDataType.String),
                new("count", VisionDataType.Integer),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control),
                new("angleCoverageDeg", VisionDataType.Double, Required: false),
                new("coverageDeg", VisionDataType.Double, Required: false),
                new("startAngleDeg", VisionDataType.Double, Required: false),
                new("endAngleDeg", VisionDataType.Double, Required: false),
                new("maxAngularGapDeg", VisionDataType.Double, Required: false),
                new("arcDirection", VisionDataType.String, Required: false),
                new("gapStartDeg", VisionDataType.Double, Required: false),
                new("gapEndDeg", VisionDataType.Double, Required: false),
                new("supportPointCount", VisionDataType.Integer, Required: false), new("inlierCount", VisionDataType.Integer, Required: false),
                new("outlierCount", VisionDataType.Integer, Required: false), new("inlierPointIndicesJson", VisionDataType.String, Required: false),
                new("outlierPointIndicesJson", VisionDataType.String, Required: false), new("isNearCircle", VisionDataType.Boolean, Required: false),
                new("angleValid", VisionDataType.Boolean, Required: false), new("shape", VisionDataType.String, Required: false),
                new("angleUncertainty", VisionDataType.String, Required: false), new("centerStdDevX", VisionDataType.Double, Required: false),
                new("centerStdDevY", VisionDataType.Double, Required: false), new("majorAxisStdDev", VisionDataType.Double, Required: false),
                new("minorAxisStdDev", VisionDataType.Double, Required: false), new("angleStdDev", VisionDataType.Double, Required: false),
                new("centerCovariance", VisionDataType.String, Required: false), new("axisCovariance", VisionDataType.String, Required: false),
                new("confidence", VisionDataType.Double, Required: false), new("coveragePassed", VisionDataType.Boolean, Required: false),
                new("gapPassed", VisionDataType.Boolean, Required: false),
                new("eccentricity", VisionDataType.Double, Required: false),
                new("eccentricityPassed", VisionDataType.Boolean, Required: false),
                new("rejectedPointCount", VisionDataType.Integer, Required: false),
                new("rejectedPointIndicesJson", VisionDataType.String, Required: false),
                new("fitMethod", VisionDataType.String, Required: false),
                new("fitIterations", VisionDataType.Integer, Required: false),
                new("duplicateCount", VisionDataType.Integer, Required: false),
                new("centerX", VisionDataType.Double, Required: false),
                new("centerY", VisionDataType.Double, Required: false),
                new("majorAxis", VisionDataType.Double, Required: false),
                new("minorAxis", VisionDataType.Double, Required: false),
                new("angleConvention", VisionDataType.String, Required: false),
                new("angleDirection", VisionDataType.String, Required: false),
                new("majorAxisUnitX", VisionDataType.Double, Required: false),
                new("majorAxisUnitY", VisionDataType.Double, Required: false),
                new("majorAxisStart", VisionDataType.Point2D, Required: false),
                new("majorAxisEnd", VisionDataType.Point2D, Required: false),
                new("minorMajorRatio", VisionDataType.Double, Required: false),
                new("axisRatioPassed", VisionDataType.Boolean, Required: false),
                new("isDegenerate", VisionDataType.Boolean, Required: false),
                new("degenerateReason", VisionDataType.String, Required: false),
                new("centerUncertaintyPx", VisionDataType.Double, Required: false),
                new("meanResidual", VisionDataType.Double, Required: false),
                new("inlierResidualRms", VisionDataType.Double, Required: false),
                new("inlierResidualMax", VisionDataType.Double, Required: false),
                new("residualsJson", VisionDataType.String, Required: false),
                new("outlierThresholdUsed", VisionDataType.Double, Required: false),
                new("outlierThresholdSource", VisionDataType.String, Required: false),
                new("coverageSufficient", VisionDataType.Boolean, Required: false),
                new("coverageReason", VisionDataType.String, Required: false),
                new("estimatedTiltDeg", VisionDataType.Double, Required: false),
                new("perspectiveDistortionRatio", VisionDataType.Double, Required: false),
                new("perspectiveSeverity", VisionDataType.String, Required: false),
                new("perspectiveDistortionSuspected", VisionDataType.Boolean, Required: false),
                new("tiltAnglePassed", VisionDataType.Boolean, Required: false),
                new("perspectiveDiagnosticsJson", VisionDataType.String, Required: false)],
            [
                new("selectBy", "Select", "select", "largest", Options:
                [
                    new("Largest area", "largest"),
                    new("Smallest area", "smallest"),
                    new("First", "first"),
                    new("Last", "last"),
                    new("By index", "index")
                ], Group: "Selection", Description: "Which contour the ellipse outputs describe: largest/smallest area, first/last in the list, or an explicit index."),
                new("index", "Index", "number", 0, 0, 100000, 1, Group: "Selection", Description: "Used when Select = by index; out of range fails."),
                new("fitMethod", "Fit Method", "select", "auto", Group: "Fit", Options:
                [
                    new("Auto (RANSAC + geometric)", "auto"),
                    new("RANSAC + geometric", "ransac"),
                    new("Taubin algebraic + geometric", "taubin"),
                    new("AMS algebraic + geometric", "ams"),
                    new("Fitzgibbon algebraic + geometric", "fitzgibbon"),
                    new("Geometric only", "geometric"),
                    new("Legacy native fit", "legacy")
                ], Description: "auto/ransac seed with deterministic RANSAC, then Taubin algebraic fit and geometric-distance IRLS refinement. legacy reproduces the previous single native fit."),
                new("loss", "Robust Loss", "select", "huber", Group: "Fit", Options:
                [new("Huber", "huber"), new("Tukey", "tukey"), new("Least squares", "none")],
                    Description: "Robust loss applied during geometric refinement; Tukey fully rejects points beyond the outlier threshold."),
                new("maxIterations", "Max Refinement Iterations", "number", 60, 1, 1000, 1, Group: "Fit",
                    Description: "Maximum Levenberg-Marquardt iterations for geometric refinement."),
                new("ransacIterations", "Max RANSAC Iterations", "number", 100, 1, 2000, 1, Group: "Fit",
                    Description: "Sampling budget for the deterministic RANSAC seed. Point sets of 12 or fewer are exhaustively enumerated."),
                new("outlierThreshold", "Outlier Threshold (0=auto)", "number", 0, 0, 100000, 0.05, Unit: "px", Group: "Fit",
                    Description: "Point-to-ellipse distance defining an inlier. 0 selects a scale-adaptive threshold from the data span."),
                new("minInlierCount", "Min Inlier Count", "number", 5, 5, 100000, 1, Group: "Fit",
                    Description: "Reject the fit when fewer inliers remain."),
                new("minInlierRatio", "Min Inlier Ratio", "number", 0.5, 0.001, 1, 0.05, Group: "Fit",
                    Description: "Minimum fraction of contour points that must survive as inliers."),
                new("weightSource", "Weight Source", "string", "", Group: "Fit",
                    Description: "Optional contour point attribute name used as per-point weights (edge strength, caliper quality, ...). Empty uses uniform weights."),
                new("nearCircleMinorRatio", "Near-circle Minor/Major Ratio", "number", 0.98, 0.5, 1, 0.01, Group: "Semantics",
                    Description: "When minor/major reaches this ratio the ellipse is circle-like: angleValid=false, shape=circle-like and angle uncertainty is undefined."),
                new("maxRmsError", "Max RMS Radial Error (0=off)", "number", 0, 0, 100000, 0.05, Unit: "px", Group: "Quality",
                    Description: "Optional gate on the RMS true nearest-ellipse residual of all selected contour points. 0 disables."),
                new("maxRadialError", "Max Single Radial Error (0=off)", "number", 0, 0, 100000, 0.05, Unit: "px", Group: "Quality",
                    Description: "Optional gate on the worst single true nearest-ellipse residual. 0 disables."),
                new("minCoverageDeg", "Min Coverage (0=off)", "number", 0, 0, 359, 1, Unit: "deg", Group: "Quality",
                    Description: "Require the inliers to cover this parametric arc span (360 minus the largest gap). Supersedes minAngleCoverageDeg."),
                new("minAngleCoverageDeg", "Min Angle Coverage (legacy)", "number", 0, 0, 359, 1, Unit: "deg", Group: "Quality",
                    Description: "Legacy alias of minCoverageDeg, used only when minCoverageDeg is 0."),
                new("maxAngularGapDeg", "Max Angular Gap (0=off)", "number", 0, 0, 359, 1, Unit: "deg", Group: "Quality",
                    Description: "Reject when a single continuous angular hole exceeds this value, even if total coverage passes."),
                new("minMajorAxis", "Min Major Axis (0=off)", "number", 0, 0, 100000, 0.1, Unit: "px", Group: "Quality",
                    Description: "Minimum full major axis length; 0 disables."),
                new("minMinorAxis", "Min Minor Axis (0=off)", "number", 0, 0, 100000, 0.1, Unit: "px", Group: "Quality",
                    Description: "Minimum full minor axis length; 0 disables."),
                new("minAxisRatio", "Min Axis Ratio (0=off)", "number", 0, 0, 100000, 0.1, Group: "Quality",
                    Description: "Minimum major/minor ratio; 0 disables."),
                new("maxAxisRatio", "Max Axis Ratio (0=off)", "number", 0, 0, 100000, 0.1, Group: "Quality",
                    Description: "Maximum major/minor ratio; 0 disables."),
                new("minPointSpan", "Min Point Span (0=off)", "number", 0, 0, 100000, 0.1, Unit: "px", Group: "Quality",
                    Description: "Reject inputs concentrated in an area smaller than this RMS span; 0 applies only an absolute floor."),
                new("degenerateAxisRatio", "Degenerate Axis Ratio (0=off)", "number", 10000, 0, 10000000, 100, Group: "Quality",
                    Description: "Reject a fitted near-degenerate ellipse when major/minor exceeds this ratio (0 disables). Default 10000 only catches extreme collapsed ellipses; the fitted geometry is retained for review and reason=degenerate-ellipse."),
                new("maxEstimatedTiltDeg", "Max Estimated Tilt (deg, 0=off)", "number", 0, 0, 90, 1, Unit: "deg", Group: "Perspective",
                    Description: "Optional gate on the orthographic tilt estimate acos(minor/major) of a projected circle; exceeding it fails with reason=tilt-angle-exceeded. 0 disables. A single ellipse cannot separate a true ellipse from a tilted circle."),
                new("showPointOverlays", "Show Inlier/Outlier Points", "boolean", true, Group: "Debug",
                    Description: "Draw each inlier (green) and outlier (red) in the preview; capped at 256 points."),
                new("robustFit", "Robust Fit (legacy)", "boolean", false, Group: "Obsolete",
                    Description: "Deprecated. Robust fitting is always enabled by fitMethod; kept so saved workflows still open."),
                new("maxEccentricity", "Max Eccentricity (legacy)", "number", 0, 0, 1, 0.01, Group: "Obsolete",
                    Description: "Deprecated alias of maxAxisRatio: maxAxisRatio = 1/sqrt(1-e^2). Ignored when maxAxisRatio is set.")
            ],
            "Robust ellipse fit to one selected contour (>= 5 distinct non-collinear points). Deterministic RANSAC seed -> Taubin algebraic fit -> geometric-distance Levenberg-Marquardt refinement with Huber/Tukey loss. Outputs majorAxis/minorAxis (= width/height, full axes), semiMajor/semiMinor, centerX/centerY, angle/angleMod180 plus explicit angleConvention/angleDirection, majorAxisUnitX/Y and majorAxisStart/End endpoints (image y-down: degrees from +X toward +Y, clockwise on screen, major axis normalized to [0,180)). axisRatio=major/minor with minAxisRatio/maxAxisRatio gates (axisRatioPassed). Near circles (minor/major >= nearCircleMinorRatio) report shape=circle-like, angleValid=false and angleStdDev=90 (undefined). Degenerate-ellipse detection surfaces isDegenerate/degenerateReason (near-collinear, ill-conditioned, axis-degenerate, duplicate-points, insufficient-points, extreme-axis-ratio via degenerateAxisRatio). Arc diagnostics give startAngleDeg/endAngleDeg, coverageDeg and maxAngularGapDeg in the ellipse parametric frame plus coverageSufficient/coverageReason; arcDirection=cw means increasing parametric angle in image coordinates. Uncertainty reports full-axis standard deviations, centerUncertaintyPx/centerStdDevX/Y and JSON 2x2 center/axis covariances; confidence blends inlier ratio, coverage and angle quality. Fit residuals are exposed as residualsJson, meanResidual, inlierResidualRms/Max alongside rmsError/maxRadialError; outlierThresholdUsed/Source expose the robust threshold. Perspective/oblique distortion diagnostics report minorMajorRatio, estimatedTiltDeg=acos(minor/major), perspectiveDistortionRatio, perspectiveSeverity (none/mild/moderate/strong), perspectiveDistortionSuspected and perspectiveDiagnosticsJson with the explicit orthographic-assumption caveat; optional maxEstimatedTiltDeg gates extreme tilt. Quality gates keep the fitted geometry and return found=false with reason=rms-exceeded|radial-error-exceeded|insufficient-coverage|max-angular-gap-exceeded|axis-*-out-of-range|degenerate-ellipse|tilt-angle-exceeded; degenerate inputs return found=false with reason=insufficient-points|duplicate-points|near-collinear|ill-conditioned|non-finite-result|axis-degenerate. Lens distortion must be corrected upstream with image.undistort; multiple candidates are provided by feature.ellipse.",
            "builtin",
            new VisionToolCapabilities(EmitsOverlay: true)),

        // ===== 5C 形状定位与动态 ROI =====
        new(
            "match.shape",
            "Shape Match",
            "Matching",
            [
                new("exec", VisionDataType.Control),
                new("image", VisionDataType.Image),
                new("template", VisionDataType.Image, Required: false)
            ],
            [
                new("image", VisionDataType.Image),
                new("found", VisionDataType.Boolean),
                new("score", VisionDataType.Double),
                new("scoreThreshold", VisionDataType.Double, Required: false),
                new("confidence", VisionDataType.Double, Required: false),
                new("ambiguity", VisionDataType.Double, Required: false),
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
                new("x", VisionDataType.Double, Required: false),
                new("y", VisionDataType.Double, Required: false),
                new("angle", VisionDataType.Double, Required: false),
                new("scale", VisionDataType.Double, Required: false),
                new("scaleX", VisionDataType.Double, Required: false),
                new("scaleY", VisionDataType.Double, Required: false),
                new("clutterScore", VisionDataType.Double, Required: false),
                new("modelPointCount", VisionDataType.Integer, Required: false),
                new("orientedModelPointCount", VisionDataType.Integer, Required: false),
                new("polarityMode", VisionDataType.String, Required: false),
                new("polarityModeResolved", VisionDataType.String, Required: false),
                new("polarityMatchFraction", VisionDataType.Double, Required: false),
                new("edgeCoverage", VisionDataType.Double, Required: false),
                new("validEdgePointRatio", VisionDataType.Double, Required: false),
                new("gradientConsistency", VisionDataType.Double, Required: false),
                new("shapeOverlap", VisionDataType.Double, Required: false),
                new("occludedPointRatio", VisionDataType.Double, Required: false),
                new("backgroundCompetition", VisionDataType.Double, Required: false),
                new("localScore", VisionDataType.Double, Required: false),
                new("globalScore", VisionDataType.Double, Required: false),
                new("coverageScore", VisionDataType.Double, Required: false),
                new("distanceScore", VisionDataType.Double, Required: false),
                new("nativeScore", VisionDataType.Double, Required: false),
                new("contrast", VisionDataType.Double, Required: false),
                new("contrastFraction", VisionDataType.Double, Required: false),
                new("center", VisionDataType.Point2D, Required: false),
                new("pose", VisionDataType.Pose2D, Required: false),
                new("rectangle", VisionDataType.Rectangle2D, Required: false),
                new("detections", VisionDataType.DetectionList, Required: false),
                new("suppressedCount", VisionDataType.Integer, Required: false),
                new("hardIgnoredCount", VisionDataType.Integer, Required: false),
                new("softIgnoredCount", VisionDataType.Integer, Required: false),
                new("softIgnoreMeanWeight", VisionDataType.Double, Required: false),
                new("suppressionReasonsJson", VisionDataType.String, Required: false),
                new("count", VisionDataType.Integer, Required: false),
                new("pyramidLevels", VisionDataType.Double, Required: false),
                new("maxDeformationPx", VisionDataType.Double, Required: false),
                new("angleRefineDeltaDeg", VisionDataType.Double, Required: false),
                new("scaleRefineDelta", VisionDataType.Double, Required: false),
                new("xldSnapDeltaPx", VisionDataType.Double, Required: false),
                new("modelMeanRadiusPx", VisionDataType.Double, Required: false),
                new("modelMeanNormalMagnitude", VisionDataType.Double, Required: false),
                new("anisotropicScale", VisionDataType.Boolean, Required: false),
                new("subpixelMethod", VisionDataType.String, Required: false),
                new("clutterEnabled", VisionDataType.Boolean, Required: false),
                new("modelCacheHit", VisionDataType.Boolean, Required: false),
                new("diagnostics", VisionDataType.String),
                new("next", VisionDataType.Control)
            ],
            [
                new("templatePath", "Template Path", "text", "", Group: "Model", Description: "Used only when the template port is not connected."),
                new("modelAssetId", "Model Asset", "text", "", Group: "Model", Description: "Optional shape-model asset id from /api/model-assets. When set, the node loads that asset version instead of the inline trained model; a missing asset or hash mismatch fails the run instead of silently falling back."),
                new("modelAssetVersion", "Model Asset Version", "number", 0, 0, 1000000, 1, Group: "Model", Description: "0 loads the asset's latest version; a positive number pins an immutable version (recommended for production)."),
                new("modelAssetSha256", "Model Asset SHA-256", "text", "", Group: "Model", Description: "Optional pin: when set, the loaded asset bytes must match this SHA-256 or the run fails. Use the value reported by the asset API."),
                new("modelMode", "Model Lifecycle", "select", "trained", Options:
                [
                    new("Trained model (recommended)", "trained"),
                    new("Legacy image template", "legacy")
                ], Group: "Training", Description: "New nodes require an explicitly trained model. Legacy workflows without this setting keep their previous template-image behavior."),
                new("binarize", "Origin Estimation", "select", "auto", Options:
                [
                    new("Otsu (auto)", "auto"),
                    new("Fixed threshold", "fixed"),
                    new("Non-zero pixels", "direct")
                ], Group: "Origin Estimation", Description: "Estimates the default origin only. Model features are trained from the original gray image."),
                new("threshold", "Origin Threshold", "number", 128, 0, 255, 1, Group: "Origin Estimation", Description: "Used when origin estimation uses a fixed threshold; this does not binarize the shape model."),
                new("invert", "Dark Foreground", "boolean", false, Group: "Origin Estimation", Description: "Invert only the automatic foreground used to estimate the origin."),
                new("minArea", "Min Area", "number", 200, 0, 99999999, 1, Unit: "px²", Group: "Candidates", Description: "Minimum candidate area (px²) for shape-match candidates."),
                new("angleRangeDeg", "Legacy Angle Range", "number", 180, 0, 180, 1, Unit: "deg", Group: "Search", Description: "Compatibility setting for older shape workflows that use an image template directly. Template Match defaults the same key to 0 (no rotation search); here the default is the full 180° coverage."),
                new("trainingAngleRangeDeg", "Training Angle Coverage", "number", 180, 0, 180, 1, Unit: "deg", Group: "Training", Description: "Maximum symmetric angle range represented by the trained model. Changing this requires retraining."),
                new("searchAngleStartDeg", "Search Start Angle", "number", -180, -180, 180, 1, Unit: "deg", Group: "Search", Description: "Lower angle bound for this search run. It is clipped to the trained model coverage and does not require retraining."),
                new("searchAngleEndDeg", "Search End Angle", "number", 180, -180, 180, 1, Unit: "deg", Group: "Search", Description: "Upper angle bound for this search run. It is clipped to the trained model coverage and does not require retraining."),
                new("searchScaleMinPercent", "Search Minimum Scale", "number", 50, 50, 150, 1, Unit: "%", Group: "Search", Description: "Minimum scale for this search run, as a percentage of the trained object size. It is clipped to the trained model coverage."),
                new("searchScaleMaxPercent", "Search Maximum Scale", "number", 150, 50, 150, 1, Unit: "%", Group: "Search", Description: "Maximum scale for this search run, as a percentage of the trained object size. It is clipped to the trained model coverage."),
                new("angleStepDeg", "Training Angle Step", "number", 1, 0.1, 30, 0.1, Unit: "deg", Group: "Training", Description: "Model training angle step. Smaller steps improve angular coverage at additional model size. Note: Template Match's same-named key is a search step (default 5°), not a training step."),
                new("pyramidLevels", "Pyramid Levels", "number", 0, 0, 8, 1, Group: "Training", Description: "0 selects automatic pyramid depth; 1–8 fixes the coarse-to-fine levels used for training and search. More levels can speed up large-image search but may miss small features."),
                new("parameterSource", "Parameter Source", "select", "manual", Options:
                [
                    new("Manual (engineer-set values)", "manual"),
                    new("Automatic (JLVision determine at training)", "auto")
                ], Group: "Auto Tune", Description: "manual keeps every existing recipe bit-identical. auto calls JLVision determine_shape_model_params on the training ROI and overrides Pyramid Levels, Angle Step and Minimum Feature Contrast at training time; the resolved values are reported in the training summary. The run-time search never calls determine."),
                new("autoTuneProfile", "Auto Tune Profile", "select", "balanced", Options:
                [
                    new("Balanced", "balanced"),
                    new("Speed (one level less, coarser step)", "speed"),
                    new("Accuracy (one level more, finer step)", "accuracy")
                ], Group: "Auto Tune", VisibleWhen: new("parameterSource", ["auto"]), Description: "Post-adjusts the native recommendation inside the pyramid-level budget. Balanced applies the recommendation unchanged."),
                new("autoTuneLockedParams", "Locked Parameters", "text", "", Group: "Auto Tune", VisibleWhen: new("parameterSource", ["auto"]), Description: "Comma-separated parameter names the auto tune must not override: num_levels, angle_step, min_contrast. Locked values keep the node's current setting."),
                new("scaleTolerancePercent", "Scale Tolerance", "number", 0, 0, 50, 1, Unit: "%", Group: "Training", Description: "Train and search a symmetric scale range around 100%. Zero keeps fixed-scale matching."),
                new("scaleToleranceXPercent", "X Scale Tolerance", "number", 0, 0, 50, 1, Unit: "%", Group: "Training", Description: "Independent horizontal scale tolerance for anisotropic shape matching. If either X/Y tolerance is non-zero, these axis values take precedence over uniform Scale Tolerance."),
                new("scaleToleranceYPercent", "Y Scale Tolerance", "number", 0, 0, 50, 1, Unit: "%", Group: "Training", Description: "Independent vertical scale tolerance for anisotropic shape matching. If either X/Y tolerance is non-zero, these axis values take precedence over uniform Scale Tolerance."),
                new("scaleStepPercent", "Training Scale Step", "number", 1, 0.1, 10, 0.1, Unit: "%", Group: "Training", Description: "Scale sampling step used when scale tolerance is enabled. Note: Template Match's same-named key is a search resampling step (default 10%)."),
                new("trainingMinSampleFraction", "Minimum Sample Fraction", "number", 0.75, 0.5, 1, 0.05, Group: "Training", Description: "Minimum fraction of aligned samples that must contain a contour feature for it to enter the composite model."),
                new("trainingFeatureTolerancePx", "Feature Alignment Tolerance", "number", 2, 0.5, 10, 0.5, Unit: "px", Group: "Training", Description: "Maximum point distance used to treat contour features from different samples as the same feature."),
                new("ignorePolarity", "Ignore Polarity", "boolean", false, Group: "Training", Description: "Match the same contour when its light/dark polarity is reversed. Kept for legacy workflows: when polarityMode=auto it selects positive (false) or bidirectional (true); explicit polarityMode takes precedence."),
                new("polarityMode", "Polarity Mode", "select", "auto", Options:
                [
                    new("Auto (follow Ignore Polarity)", "auto"),
                    new("Positive (template bright/dark polarity)", "positive"),
                    new("Negative (inverted template polarity)", "negative"),
                    new("Bidirectional (match both polarities)", "bidirectional")
                ], Group: "Training", Description: "Contour gradient direction polarity. positive uses template gradients as trained; negative inverts the template image before model creation/training so dark/bright polarity is reversed (requires retraining); bidirectional ignores global polarity so either side matches. Changes to polarityMode require retraining a trained model."),
                new("minContrast", "Minimum Feature Contrast", "number", 5, 1, 255, 1, Group: "Training", Description: "Reject weak boundaries while training the shape model; also the scene gradient magnitude threshold for shape quality metrics."),
                new("clutterContrast", "Clutter Contrast", "number", 5, 1, 255, 1, Group: "Training", Description: "Minimum edge contrast counted inside the optional Clutter ROI; must be at least Minimum Feature Contrast."),
                new("trainingOriginMode", "Training Origin", "select", "centroid", Options:
                [
                    new("Automatic object centroid", "centroid"),
                    new("Manual image coordinates", "manual")
                ], Group: "Training", Description: "Use the dominant thresholded component centroid when available; fall back to the selected model region centroid. Model features still use the original grayscale image."),
                new("trainingOriginX", "Origin X", "number", 0, 0, 99999, 0.1, Unit: "px", Group: "Training", VisibleWhen: new("trainingOriginMode", ["manual"]), Description: "Used when Training Origin = manual; coordinates are relative to the full training image."),
                new("trainingOriginY", "Origin Y", "number", 0, 0, 99999, 0.1, Unit: "px", Group: "Training", VisibleWhen: new("trainingOriginMode", ["manual"]), Description: "Used when Training Origin = manual; coordinates are relative to the full training image."),
                new("minScore", "Min Score", "number", 0.6, 0, 1, 0.01, Group: "Matching", Description: "Acceptance threshold for a candidate pose. Template Match defaults the same key to 0.5, so switching node types changes the effective threshold unless it is set explicitly."),
                new("subpixel", "Subpixel Refinement", "boolean", true, Group: "Matching", Description: "Native engine: true requests JLVision least_squares pose refinement, false passes none. Managed chamfer: false disables parabolic X/Y, continuous angle/scale refine and XLD-ish normal snap (subpixelMethod reports none)."),
                new("maxOcclusionRatio", "Max Occlusion Ratio", "number", 1, 0, 1, 0.01, Group: "Matching", Description: "Reject candidates whose occludedPointRatio (= 1 - edgeCoverage, model contour points without a scene edge within qualityTolerancePx) exceeds this value. 1 disables rejection; rejected candidates appear in suppressionReasonsJson with reason=max-occlusion-ratio."),
                new("qualityTolerancePx", "Quality Tolerance", "number", 2.5, 0.5, 20, 0.5, Unit: "px", Group: "Diagnostics", Description: "Edge distance tolerance used by shape quality metrics (edgeCoverage, validEdgePointRatio, shapeOverlap, occludedPointRatio, localScore) and as the base radius for backgroundCompetition explanation (1.5x)."),
                new("maxDeformationPx", "Maximum Local Deformation", "number", 0, 0, 32, 1, Unit: "px", Group: "Matching", Description: "Allow each model point to move locally by up to this many pixels during pose refinement. Uses least-squares adjustment and does not require retraining; 0 disables deformation tolerance."),
                new("maxClutterScore", "Maximum Clutter Score", "number", 0.2, 0, 1, 0.01, Group: "Matching", Description: "When a Clutter ROI is trained, reject candidates whose clutter-region edge score exceeds this value."),
                new("scoreUsingClutter", "Score Using Clutter", "boolean", false, Group: "Matching", Description: "When a Clutter ROI is trained, multiply the native match score by (1 - clutter score). The unadjusted score is also available as nativeScore."),
                new("greediness", "Greediness", "number", 0.8, 0, 1, 0.05, Group: "Matching", VisibleWhen: new("engine", ["native", "auto"]), Description: "Native search greediness: 0 evaluates every pyramid candidate completely (safest, slowest); 1 prunes candidates aggressively (fastest, may miss weak matches). The default 0.8 preserves previous behavior."),
                new("maxOverlap", "Max Overlap", "number", 0.5, 0, 1, 0.05, Group: "Matching", VisibleWhen: new("engine", ["native", "auto"]), Description: "Axis-aligned IoU limit handed to the native search, controlling whether overlapping candidates may be returned at all. This is the search-stage gate; the post-search dedupe that drops repeated hits of one target uses Duplicate Overlap instead."),
                new("duplicateOverlap", "Duplicate Overlap", "number", 0.3, 0, 1, 0.05, Group: "Multi-target", Description: "Axis-aligned IoU applied after the native search to reject (hard) or decay (soft, nmsMode=soft) a candidate whose box overlaps an already accepted match by more than this value. Distinct from Max Overlap, which gates the native search itself: this value removes repeated hits of the same target. 0 suppresses any later box that overlaps an accepted match; lower is stricter."),
                new("nmsMode", "NMS Mode", "select", "hard", Options:
                [
                    new("Hard suppression", "hard"),
                    new("Soft decay (score x (1 - IoU))", "soft")
                ], Group: "Multi-target", Description: "Post-search non-maximum suppression for candidates whose duplicateOverlap IoU exceeds the threshold: hard drops the candidate (reason=max-overlap); soft multiplies its score by (1 - IoU) and re-applies minScore (reason=nms-soft-decayed when dropped)."),
                new("runtimeContrastThreshold", "Runtime Contrast Threshold", "number", 0, 0, 255, 1, Group: "Matching", Description: "Minimum average gradient strength (0–255) at matched model features. Zero disables this run-time filter; it does not require retraining."),
                new("contrastFractionThreshold", "Contrast Fraction Threshold", "number", 0, 0, 1, 0.01, Group: "Matching", Description: "Minimum run-time feature contrast divided by the trained-image feature contrast, capped at 1. Zero disables this check; it needs the lossless original training image."),
                new("maxTargets", "Max Targets", "number", 5, 1, 100, 1, Group: "Multi-target", Description: "Accepted matches per run. Template Match defaults the same key to 1 (single result), so a switched-in shape node returns up to 5 unless this is set explicitly."),
                new("minCenterDistance", "Min Center Distance", "number", 20, 0, 10000, 1, Unit: "px", Group: "Multi-target", Description: "Minimum Euclidean center distance in scene pixels. Candidates closer than this to a deterministically better match are dropped and reported in suppressionReasonsJson. Template Match defaults the same key to 0 (keep every accepted center)."),
                new("engine", "Shape Engine", "select", "native", Options:
                [
                    new("Native JLVision shape model", "native"),
                    new("Managed chamfer (cross-platform)", "managedChamfer"),
                    new("Auto (= native JLVision only)", "auto")
                ], Group: "Managed Chamfer", Description: "Default/product path is native JLVision. managedChamfer builds a contour model from the template image (templateRoi crop, centre origin) and searches a chamfer distance transform; it ignores trained native models. auto is an alias of native and never silently falls back to chamfer — set managedChamfer explicitly for the lab path."),
                new("chamferPolarityCosine", "Chamfer Polarity Cosine", "number", 0, -1, 1, 0.05, Group: "Managed Chamfer", VisibleWhen: new("engine", ["managedChamfer"]), Description: "Managed engine only. When Ignore Polarity is off, require scene Sobel direction · rotated model normal >= this cosine (0 ≈ hemisphere agreement)."),
                new("chamferTolerancePx", "Chamfer Tolerance", "number", 2.5, 0.5, 10, 0.5, Unit: "px", Group: "Managed Chamfer", VisibleWhen: new("engine", ["managedChamfer"]), Description: "Edge distance (px) that still counts as covered model contour. Higher tolerates more occlusion/blur but admits more clutter."),
                new("chamferAngleStepDeg", "Chamfer Angle Step", "number", 5, 0.5, 30, 0.5, Unit: "deg", Group: "Managed Chamfer", VisibleWhen: new("engine", ["managedChamfer"]), Description: "Coarse angular sampling for the managed engine; refinement halves the step locally. Angle remains discrete, not continuous."),
                new("chamferScaleStepPercent", "Chamfer Scale Step", "number", 10, 1, 50, 1, Unit: "%", Group: "Managed Chamfer", VisibleWhen: new("engine", ["managedChamfer"]), Description: "Scale sampling between Search Minimum/Maximum Scale for the managed engine."),
                new("chamferCannyLow", "Chamfer Canny Low", "number", 50, 0, 255, 1, Group: "Managed Chamfer", VisibleWhen: new("engine", ["managedChamfer"]), Description: "Canny low threshold for managed chamfer edge extraction."),
                new("chamferCannyHigh", "Chamfer Canny High", "number", 150, 0, 255, 1, Group: "Managed Chamfer", VisibleWhen: new("engine", ["managedChamfer"]), Description: "Canny high threshold for managed chamfer edge extraction; should be >= low."),
                new("chamferMaxModelPoints", "Chamfer Max Model Points", "number", 240, 16, 2000, 1, Group: "Managed Chamfer", VisibleWhen: new("engine", ["managedChamfer"]), Description: "Contour points kept after subsampling the template edges; more points are slower but describe finer shape detail.")
            ,
                new("chamferContinuousRefine", "Chamfer Continuous Pose Refine", "boolean", true, Group: "Managed Chamfer", VisibleWhen: new("engine", ["managedChamfer"]), Description: "Managed engine: parabolic continuous angle+scale refine after discrete search (not full HALCON XLD least-squares)."),
                new("chamferXldSnap", "Chamfer XLD-ish Contour Snap", "boolean", true, Group: "Managed Chamfer", VisibleWhen: new("engine", ["managedChamfer"]), Description: "Managed engine: snap pose along model normals toward the chamfer zero-set (+/-1 px). Approximate XLD refine, not PatMax."),
                new("timeoutMs", "Timeout (ms)", "number", 0, 0, 3600000, 100, Unit: "ms", Group: "Limits", Description: "Wall-clock deadline for one match call. 0 disables the explicit timeout; when exceeded the node returns found=false with reason=timeout instead of failing the run. Training and preview calls ignore the budget."),
                new("computeBudgetMs", "Compute Budget (ms)", "number", 0, 0, 3600000, 100, Unit: "ms", Group: "Limits", Description: "Compute-time budget for one match call. 0 disables it; when exceeded the node returns found=false with reason=compute-budget-exceeded. When both budgets are set the smaller one wins."),
                new("diagnosticsLevel", "Diagnostics Level", "select", "standard", Group: "Diagnostics", Options: [new("Minimal", "minimal"), new("Standard", "standard"), new("Verbose", "verbose")], Description: "Controls how many fields are included in the diagnostics JSON payload."),
                .. ShapeMatchHostProtocolParameters,
                ],
            "JLVision gray-edge shape matching with explicit model/search regions, train-up-to-four equal-size samples, rotation, uniform or aniso scale, polarity, multi-target and clutter ROI. Wire: train first on new nodes, then run on scene image; pose/scale outputs feed roi.transform. Key params: model/search regions, minScore, train/search angle and scale ranges, pyramidLevels, contrast gates, clutterRoi. Default matchingBackend=jlvision; engine=auto is native only and never silently switches to managedChamfer (explicit engine=managedChamfer required for the managed distance matcher). Remaining gap vs PatMax/full HALCON: no PatMax feature vectors, no trained clutter model, no full XLD least-squares deformation. The trained model is stored inside the node as base64 (16 MB limit) together with a training-parameter fingerprint; changing training parameters requires retraining, and modelMode=trained refuses to run before the first training. found=false: not trained, weak contrast, outside angle/scale window, or clutter reject.",
            "builtin",
            new VisionToolCapabilities(Deterministic: false, EmitsOverlay: true, SupportsRoi: true), OutputFrames: [new(NodeOutputFrameSource.ImageInput, InputPort: "image")]),
        new(
            "roi.transform",
            "ROI Transform",
            "Measurement",
            [
                new("exec", VisionDataType.Control),
                new("roi", VisionDataType.Roi, Required: false),
                new("currentPose", VisionDataType.Pose2D, Required: false),
                new("poseQuality", VisionDataType.Double, Required: false),
                new("debugImage", VisionDataType.Image, Required: false)
            ],
            [
                new("roi", VisionDataType.Roi, Required: false),
                new("image", VisionDataType.Image, Required: false),
                new("rectangle", VisionDataType.Rectangle2D, Required: false),
                new("circle", VisionDataType.Circle, Required: false),
                new("center", VisionDataType.Point2D, Required: false),
                new("pose", VisionDataType.Pose2D, Required: false),
                new("transform", VisionDataType.Transform2D, Required: false),
                new("poseSource", VisionDataType.String, Required: false), new("poseValid", VisionDataType.Boolean, Required: false),
                new("poseQuality", VisionDataType.Double, Required: false),
                new("poseThetaDeg", VisionDataType.Double, Required: false), new("deltaThetaDeg", VisionDataType.Double, Required: false),
                new("anglePeriodDeg", VisionDataType.Double, Required: false), new("normalizedAngleDifferenceDeg", VisionDataType.Double, Required: false),
                new("basePose", VisionDataType.Pose2D, Required: false),
                new("referenceIntegrity", VisionDataType.String, Required: false),
                new("referenceHash", VisionDataType.String, Required: false),
                new("referenceBasePose", VisionDataType.Pose2D, Required: false),
                new("referenceRoiVersion", VisionDataType.String, Required: false),
                new("capturedAtUtc", VisionDataType.String, Required: false),
                new("referenceComplete", VisionDataType.Boolean, Required: false),
                new("diagnostics", VisionDataType.String),
                new("next", VisionDataType.Control)
            
                ,new("imageCoverage", VisionDataType.Double, Required: false),
                new("poseValidityReason", VisionDataType.String, Required: false),
                new("roiPixelCount", VisionDataType.Integer, Required: false),
                new("roiVersion", VisionDataType.String, Required: false),
                new("referenceHashVerified", VisionDataType.Boolean, Required: false),
                new("referenceHashStatus", VisionDataType.String, Required: false),
                new("referenceRoiVersionMatch", VisionDataType.Boolean, Required: false),
                new("referenceRoiVersionStatus", VisionDataType.String, Required: false),],
            [
                new("baseX", "Base X", "number", 0, -10000000, 10000000, 0.01, Unit: "px", Group: "Base Pose",
                    Description: "Baseline pose X in pixels when the ROI parameter was authored (frozen with reference capture)."),
                new("baseY", "Base Y", "number", 0, -10000000, 10000000, 0.01, Unit: "px", Group: "Base Pose",
                    Description: "Baseline pose Y in pixels when the ROI parameter was authored (frozen with reference capture)."),
                new("baseThetaDeg", "Base Theta", "number", 0, -3600, 3600, 0.01, Unit: "deg", Group: "Base Pose",
                    Description: "Baseline pose angle in degrees when the ROI was authored; interpreted with Angle Period for orientation symmetry."),
                new("anglePeriodDeg", "Angle Period", "number", 360, 1, 360, 1, Unit: "deg", Group: "Base Pose",
                    Description: "Use 180 degrees for half-turn-symmetric locator models; use 360 degrees when orientation has a unique direction."),
                new("currentX", "Current X", "number", 0, -10000000, 10000000, 0.01, Unit: "px", Group: "Current Pose",
                    Description: "Used only when the currentPose port is not connected."),
                new("currentY", "Current Y", "number", 0, -10000000, 10000000, 0.01, Unit: "px", Group: "Current Pose",
                    Description: "Used only when the currentPose port is not connected."),
                new("currentThetaDeg", "Current Theta", "number", 0, -3600, 3600, 0.01, Unit: "deg", Group: "Current Pose",
                    Description: "Used only when the currentPose port is not connected."),
                new("maxPoseAngleDeg", "Max Pose Angle (0=off)", "number", 0, 0, 1000000, 10, Unit: "deg", Group: "Current Pose",
                    Description: "Optional cap on |theta| for a corrupted locator. Finite large angles are still normalized with AnglePeriod before subtraction; 0 keeps that behavior."),
                new("minPoseQuality", "Min Pose Quality (0=off)", "number", 0, 0, 1, 0.05, Group: "Current Pose",
                    Description: "When poseQuality is wired, reject a pose below this quality (0..1). No silent fallback to the parameter pose is allowed."),
                // 基准图像资产与一次性动作由画布/宿主写入，不是可编辑表单字段；必须在目录中声明。
                new("captureReference", "Capture Reference", "boolean", false, Group: "Reference Capture", Internal: true,
                    Description: "One-shot action written by the reference-capture command: freeze the connected debugImage and the current pose as the new baseline."),
                new("referenceImage", "Reference Image (base64 PNG)", "textarea", null, Group: "Reference Capture", Internal: true,
                    Description: "Captured baseline image asset. Kept on the node so the ROI can be re-anchored after the scene changes."),
                new("referenceWidth", "Reference Width", "number", null, Group: "Reference Capture", Internal: true,
                    Description: "Width in pixels of the captured reference image asset; written by reference capture, not edited by hand."),
                new("referenceHeight", "Reference Height", "number", null, Group: "Reference Capture", Internal: true,
                    Description: "Height in pixels of the captured reference image asset; written by reference capture, not edited by hand."),
                new("referenceHash", "Reference SHA-256", "text", null, Group: "Reference Capture", Internal: true,
                    Description: "SHA-256 of the captured PNG bytes; written together with image/size/pose/ROI version/time in one atomic capture result."),
                new("referenceRoiVersion", "Reference ROI Version", "text", null, Group: "Reference Capture", Internal: true,
                    Description: "Stable short hash of the ROI used at capture. Correction compares it with the current ROI and reports referenceRoiVersionMatch."),
                new("debugImagePreviewOnly", "Debug Preview Only", "boolean", false, Group: "Reference Capture", Internal: true,
                    Description: "Validation-mode flag: return the debug image without requiring a ROI yet.")
            ,

                ],
            "Rigid ROI follow after locate: p' = R(dTheta)(p − base) + current. Reference capture is atomic: image bytes, dimensions, SHA-256 hash, base/current pose, ROI version and UTC time are emitted together; a validation failure leaves the previous complete reference untouched. currentPose port wins over currentX/Y/Theta parameters and a bad port fails explicitly (poseSource reports which was used); poseQuality can gate on locator confidence. Wire: currentPose from matching; roi → measurement ROI ports; transform → measurement transform. Output transform maps ReferenceImage→CurrentImage. deltaThetaDeg/normalizedAngleDifferenceDeg are folded into ±anglePeriodDeg/2 and anglePeriodDeg is echoed, so a 180° symmetry cannot be mistaken for a unique orientation. Overlays draw both the reference and transformed ROI (even without debugImage) so an asymmetric feature on the wrong side is visible. Rotated rectangles become polygons. Do not transform already-corrected geometry twice.",
            "builtin",
            new VisionToolCapabilities(SupportsRoi: true, EmitsOverlay: true), Frames: [new(NodeImageFramePolicy.InputFrame, InputPort: "debugImage", FallbackFrame: "CurrentImage", Transform: NodeTransformFramePolicy.RoiReference)], OutputFrames: [new(NodeOutputFrameSource.ImageInput, OutputPort: "roi", InputPort: "debugImage")], RoiImageBindings: [new("roi", "debugImage")]),
        new("contour.fromMask", "Contour From Mask", "Contour", [new("exec", VisionDataType.Control), new("image", VisionDataType.Image)],
            [
                new("contours", VisionDataType.Contour),
                new("count", VisionDataType.Integer),
                new("found", VisionDataType.Boolean),
                new("isEmpty", VisionDataType.Boolean, Required: false),
                new("regionArea", VisionDataType.Double, Required: false),
                new("contourAreaSum", VisionDataType.Double, Required: false),
                new("areaConsistent", VisionDataType.Boolean, Required: false),
                new("areaConsistencyJson", VisionDataType.String, Required: false),
                new("orientationsJson", VisionDataType.String, Required: false),
                new("truncated", VisionDataType.Boolean, Required: false),
                new("droppedContours", VisionDataType.Integer, Required: false),
                new("decimatedContours", VisionDataType.Integer, Required: false),
                new("diagnostics", VisionDataType.String),
                new("next", VisionDataType.Control)
            ],
            [.. RegionCatalog.MaskParameters,
             new("strictMask", "Strict 8-bit Mask", "boolean", false, Group: "Mask", Description: "When enabled in byte mode, require a single-channel 8-bit (CV_8UC1) mask instead of auto-converting."),
             new("retrieval", "Retrieval", "select", "external", Group: "Contour", Options: [new("External only", "external"), new("With holes", "all")], Description: "External keeps outer contours only (usual for measurement); With holes keeps nesting so ParentIndex points at the retained parent contour."),
             new("connectivity", "Connectivity", "select", "8", Group: "Contour", Options: [new("8-connected", "8"), new("4-connected", "4")], Description: "Foreground pixel connectivity for contour extraction."),
             new("approximation", "Approximation", "select", "simple", Group: "Contour", Options: [new("Simple", "simple"), new("None", "none")], Description: "Simple compresses collinear points, None keeps every boundary pixel."),
             new("minArea", "Minimum Area", "number", 0, 0, 1000000000, 1, Group: "Filter", Description: "Drop contours whose area is below this value; filters segmentation speckle."),
             new("maxContours", "Max Contours", "number", 512, 1, 4096, 1, Group: "Limits", Description: "Contour budget; exceeding it follows overflowPolicy.") { Integer = true },
             new("maxPoints", "Max Points Per Contour", "number", 5000, 3, 200000, 1, Group: "Limits", Description: "Point budget per contour; exceeding it follows overflowPolicy so a noisy mask cannot blow up downstream measurement.") { Integer = true },
             new("maxTotalPoints", "Max Total Points", "number", 2000000, 1000, 50000000, 1, Group: "Limits", Description: "Total point budget across contours that pass minArea; exceeding it follows overflowPolicy.") { Integer = true },
             new("overflowPolicy", "Overflow Policy", "select", "fail", Group: "Limits", Options: [new("Fail (atomic)", "fail"), new("Keep largest (by area)", "keepLargest"), new("Decimate points", "decimate")], Description: "Budget overflow handling. fail (default) rejects atomically without partial contours. keepLargest drops the smallest-area contours until the budgets fit and also drops single contours above maxPoints. decimate uniformly subsamples (keeping first/last point) contours above maxPoints and only drops by area when the contour or total point budgets still do not fit. droppedContours and decimatedContours report the loss.")],
            "Extract contours from an 8-bit mask or a float probability map. Threshold and inversion use the same rules as region.fromMask. Contour area is geometric and differs from the foreground pixel count reported by region.fromMask. External retrieval drops holes. With holes keeps parent links between retained contours; odd hierarchy depths are holes, and foreground islands inside holes are not. minArea removes speckle. Budgets (maxContours/maxPoints/maxTotalPoints) follow overflowPolicy: fail (default) fails atomically instead of silently truncating, keepLargest truncates by area, decimate subsamples oversized contours then truncates by area; truncated/droppedContours/decimatedContours report any loss, and a dropped parent leaves retained holes unparented.", Capabilities: new VisionToolCapabilities(SupportsParallel: false, ExecutionMode: VisionExecutionMode.WorkflowCore), Actions: [])
    ];
}
