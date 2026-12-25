using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

public static partial class Batch5PrecisionCatalog
{
    private static NodeCatalogItem[] PartA() =>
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
                new("roi", VisionDataType.Roi, Required: false),
                new("calibration", VisionDataType.Transform2D, Required: false)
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
                new("rankedCandidatesJson", VisionDataType.String, Required: false),
                new("detectedPolarity", VisionDataType.String, Required: false),
                new("polarityConfidence", VisionDataType.Double, Required: false),
                new("glareDetected", VisionDataType.Boolean, Required: false),
                new("glareSaturatedRatio", VisionDataType.Double, Required: false),
                new("exposureAnomalyDetected", VisionDataType.Boolean, Required: false),
                new("underexposedRatio", VisionDataType.Double, Required: false),
                new("overexposedRatio", VisionDataType.Double, Required: false),
                new("localDynamicRange", VisionDataType.Double, Required: false),
                new("exposureAnomalyReason", VisionDataType.String, Required: false),
                new("isCalibrated", VisionDataType.Boolean, Required: false),
                new("calibrationSource", VisionDataType.String, Required: false),
                new("scaleToUnit", VisionDataType.Double, Required: false),
                new("unit", VisionDataType.String, Required: false),
                new("calibrationId", VisionDataType.String, Required: false),
                new("calibrationVersion", VisionDataType.String, Required: false),
                new("value", VisionDataType.Double, Required: false),
                new("edgeStrength", VisionDataType.Double, Required: false),
                new("candidateCount", VisionDataType.Integer, Required: false),
                new("selectedCandidate", VisionDataType.Integer, Required: false),
                new("blurCompensated", VisionDataType.Boolean, Required: false),
                new("blurSigma", VisionDataType.Double, Required: false),
                new("qualityScore", VisionDataType.Double, Required: false),
                new("confidence", VisionDataType.Double, Required: false),
                new("uncertainty", VisionDataType.Double, Required: false),
                new("confidenceIntervalLower", VisionDataType.Double, Required: false),
                new("confidenceIntervalUpper", VisionDataType.Double, Required: false),
                new("confidenceLevel", VisionDataType.Double, Required: false),
                new("qualityPassed", VisionDataType.Boolean, Required: false),
                new("requiresManualReview", VisionDataType.Boolean, Required: false),
                new("failureCategory", VisionDataType.String, Required: false),
                new("failureReason", VisionDataType.String, Required: false),
                new("verdict", VisionDataType.String, Required: false),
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
                new("roi", VisionDataType.Roi, Required: false),
                new("calibration", VisionDataType.Transform2D, Required: false)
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
                new("caliperDiagnosticsTruncated", VisionDataType.Boolean, Required: false),
                new("edgeQuality", VisionDataType.Double, Required: false),
                new("qualityPassed", VisionDataType.Boolean, Required: false),
                new("failureCategory", VisionDataType.String, Required: false),
                new("verdict", VisionDataType.String, Required: false),
                new("detectedPolarity", VisionDataType.String, Required: false),
                new("polarityConfidence", VisionDataType.Double, Required: false),
                new("glareDetected", VisionDataType.Boolean, Required: false),
                new("exposureAnomalyDetected", VisionDataType.Boolean, Required: false),
                new("exposureAnomalyStations", VisionDataType.Integer, Required: false),
                new("exposureAnomalyReason", VisionDataType.String, Required: false),
                new("isCalibrated", VisionDataType.Boolean, Required: false),
                new("calibrationSource", VisionDataType.String, Required: false),
                new("scaleToUnit", VisionDataType.Double, Required: false),
                new("candidateCount", VisionDataType.Integer, Required: false),
                new("selectedCandidate", VisionDataType.Integer, Required: false),
                new("blurCompensated", VisionDataType.Boolean, Required: false),
                new("blurSigma", VisionDataType.Double, Required: false),],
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
                    Description: "Extend the fitted line this far on both ends into extrapolatedLine without changing line. fitSpan/requestedSpan/lineSpan make the measured versus extrapolated extent explicit so downstream position checks cannot mistake an extrapolated segment for measured support."),
                new("suppressGlare", "Suppress Glare", "boolean", true, Group: "Sampling",
                    Description: "Suppresses localized specular glare spikes in each 1D grayscale profile before edge detection.") { SinceVersion = "v0.63" },
                new("blurCompensation", "Blur Compensation", "boolean", true, Group: "Sampling",
                    Description: "Applies subpixel blur compensation to reduce bias on defocused edges.") { SinceVersion = "v0.63" }
                ],
            "Caliper line measurement with orthogonal RMS fit error, bounded outlier rejection, and an optional maximum fit-error quality gate. Measurements use 8-bit grayscale; UInt16 input is scaled linearly from its full range to 0..255. Out-of-image profiles are clipped without changing their direction and the visible profile lines are shown in the result. Green points were used for the fit; orange points were ignored. requestedSpan is the requested caliper span, fitSpan is the extent of the returned fitted line from retained points, lineSpan adds extrapolatePx on both ends, and angleUncertaintyDeg is the slope standard error from the retained residuals and axial spread (omitted when not estimable). Optional rigid px-to-px transform maps reference searchLine/endpoint parameters and the parallel sampling layout into the current image. ROI inputs are already in current image coordinates. The minimum valid caliper gate is checked after outlier rejection.",
            "builtin",
            new VisionToolCapabilities(SupportsRoi: true, EmitsOverlay: true), RoiImageBindings: [new("roi", "image")]),
    ];
}
