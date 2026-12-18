namespace VisionStudio.Engine;

internal static class JlVisionAdvancedCatalog
{
    private static PortDescriptor In(string name, VisionDataType type, bool required = false) => new(name, type, Required: required);
    private static PortDescriptor Out(string name, VisionDataType type, bool required = true) => new(name, type, Required: required);
    private static readonly PortDescriptor Exec = new("exec", VisionDataType.Control);
    private static readonly PortDescriptor Next = new("next", VisionDataType.Control);
    private static readonly PortDescriptor Diagnostics = new("diagnostics", VisionDataType.String);
    private static ParameterDescriptor Op(string value, params (string Value, string Label)[] options) =>
        new("operator", "Operation", "select", value, Group: "Operation", Options: options.Select(o => new ParameterOption(o.Label, o.Value)).ToArray(), Description: "Selects the algorithm; the form only shows the settings used by this operation. Missing required inputs fail with an explicit error.");
    private static ParameterDescriptor N(string name, string label, double value, double min, double max, string description, params string[] operations) =>
        new(name, label, "number", value, min, max, 0.1, Group: "Parameters", Description: description, VisibleWhen: operations.Length == 0 ? null : new("operator", operations));
    private static ParameterDescriptor I(string name, string label, int value, int min, int max, string description, params string[] operations) =>
        N(name, label, value, min, max, description, operations) with { Step = 1 };
    private static ParameterDescriptor T(string name, string label, string value, string description, params string[] operations) =>
        new(name, label, "text", value, Group: "Parameters", Description: description, VisibleWhen: operations.Length == 0 ? null : new("operator", operations));
    private static ParameterDescriptor B(string name, string label, bool value, string description, params string[] operations) =>
        new(name, label, "boolean", value, Group: "Parameters", Description: description, VisibleWhen: operations.Length == 0 ? null : new("operator", operations));
    private static ParameterDescriptor S(string name, string label, string value, string description, string[] operations, params (string Value, string Label)[] options) =>
        new(name, label, "select", value, Group: "Parameters", Options: options.Select(o => new ParameterOption(o.Label, o.Value)).ToArray(), Description: description,
            VisibleWhen: operations.Length == 0 ? null : new("operator", operations));

    private static IReadOnlyList<NodeCatalogItem> WithRequirements(NodeCatalogItem[] items) => items.Select(item => item with
    {
        Inputs = item.Inputs.Select(port =>
        {
            string[] operations = (item.Type, port.Name) switch
            {
                ("jlvision.segmentation", "markers") => ["watershedsMarker"],
                ("jlvision.regionAnalysis", "region2") => ["spatialRelation", "selectRegionSpatial", "findNeighbors"],
                ("geometry.intersections", "line") => ["lineCircle", "segments", "line"],
                ("geometry.intersections", "line2") => ["segments", "line"],
                ("geometry.intersections", "circle") => ["lineCircle", "circles"],
                ("geometry.intersections", "circle2") => ["circles"],
                ("jlvision.restoration", "image") => ["harmonic", "inpaintingCt", "inpaintingMcf", "inpaintingCed", "inpaintingAniso", "wiener", "wienerNi"],
                ("jlvision.restoration", "region") => ["harmonic", "inpaintingCt", "inpaintingMcf", "inpaintingCed", "inpaintingAniso", "wienerNi"],
                ("jlvision.restoration", "psf") => ["wiener", "wienerNi"],
                ("jlvision.restoration", "filteredImage") => ["wiener"],
                ("jlvision.surface", "gradientColumns") => ["reconstructGradient"],
                _ => []
            };
            return operations.Length > 0 ? port with { RequiredWhen = new("operator", operations) } : port;
        }).ToArray()
    }).ToArray();

    internal static readonly IReadOnlyList<NodeCatalogItem> Items = WithRequirements(
    [
        new("jlvision.featureExtract", "Subpixel Feature Extraction", "Contour", [Exec, In("image", VisionDataType.Image, true)],
            [Out("contours", VisionDataType.Contour), Out("detections", VisionDataType.DetectionList), Out("points", VisionDataType.String), Out("point", VisionDataType.Point2D, false), Out("details", VisionDataType.String), Out("count", VisionDataType.Integer), Out("found", VisionDataType.Boolean), Diagnostics, Next],
            [Op("linesGauss", ("linesGauss", "Gaussian Lines"), ("linesFacet", "Surface Lines"), ("linesColor", "Color Lines"), ("edgesSubPix", "Subpixel Edges"), ("edgesColorSubPix", "Color Subpixel Edges"), ("pointsHarris", "Harris Corners"), ("pointsFoerstner", "Förstner Corners"), ("detectEdgeSegments", "Edge Segments")),
                N("sigma", "Smoothing Scale", 1, .1, 100, "Gaussian scale; used as the gradient scale for Harris/Förstner.", "linesGauss", "linesColor", "edgesSubPix", "edgesColorSubPix", "pointsHarris", "pointsFoerstner"),
                N("low", "Low Threshold", 5, 0, 1e9, "Low response threshold for lines or edges; the minimum magnitude for line-segment detection must be an integer and is never truncated.", "linesGauss", "linesFacet", "linesColor", "edgesSubPix", "edgesColorSubPix", "detectEdgeSegments")
                    with { VariantParameter = "operator", Variants = new Dictionary<string, ParameterPresentation> { ["detectEdgeSegments"] = new(Label: "最小幅值", Step: 1) } },
                N("high", "High Threshold", 10, 0, 1e9, "Must not be smaller than the low threshold.", "linesGauss", "linesFacet", "linesColor", "edgesSubPix", "edgesColorSubPix"),
                I("maskSize", "Window Size", 5, 3, 39, "The filter window must be odd; even values fail with an explicit error.", "linesFacet") with { Step = 2 },
                I("sobelSize", "Gradient Window", 3, 3, 31, "The gradient window must be odd; even values fail with an explicit error.", "detectEdgeSegments") with { Step = 2 },
                S("polarity", "Line Polarity", "light", "Extract bright or dark lines.", ["linesGauss", "linesFacet"], ("light", "Bright Lines"), ("dark", "Dark Lines")),
                B("extractWidth", "Compute Width", true, "Lets the native line operator compute the width on both sides.", "linesGauss", "linesColor"),
                B("completeJunctions", "Complete Junctions", true, "Completes line junctions.", "linesGauss", "linesColor"),
                S("lineModel", "Line Model", "bar-shaped", "Cross-section model for Gaussian lines.", ["linesGauss"], ("bar-shaped", "Bar"), ("parabolic", "Parabolic"), ("gaussian", "Gaussian"), ("none", "No Correction")),
                T("filter", "Edge Filter", "canny", "Name of the native subpixel edge filter, for example canny.", "edgesSubPix", "edgesColorSubPix"),
                N("sigmaSmooth", "Integration Scale", 2, .1, 100, "Integration smoothing scale for the gradient response.", "pointsHarris", "pointsFoerstner"),
                N("sigmaPoints", "Corner Localization Scale", 2, .1, 100, "Förstner feature-point localization scale.", "pointsFoerstner"),
                N("threshold", "Corner Threshold", 100, 0, 1e9, "Minimum corner response or inhomogeneity threshold.", "pointsHarris", "pointsFoerstner"),
                N("alpha", "Harris Coefficient", .04, .001, .25, "Harris response coefficient.", "pointsHarris"),
                N("shapeThreshold", "Shape Threshold", .3, 0, 1, "Förstner feature shape-selection threshold.", "pointsFoerstner"),
                I("maxDistance", "Max Link Distance", 2, 0, 1000, "Maximum link distance for edge segments, in pixels.", "detectEdgeSegments"),
                I("minLength", "Min Segment Length", 10, 1, 100000, "Shortest output segment length, in pixels.", "detectEdgeSegments"),
                I("selectedIndex", "Output Corner Index", 0, 0, 100000, "Zero-based corner index exposed on the point port; an empty corner list or out-of-range value fails without emitting a pseudo point.", "pointsHarris", "pointsFoerstner")],
            "Extracts native subpixel edges, lines and corners; contours keep floating-point coordinates. Line/edge operators output contours; corner operators output a points JSON array and the selected point, and detections can feed collection or loop nodes. Förstner also outputs covariance details with schemaVersion=1, covarianceOrder=[rr,rc,cc], parallel-arrays and point order junctions-then-areas. Gray operators require one channel; color operators require exactly three. points is a versioned JSON object (schemaVersion=1, image-pixels, px, subpixel). selectedIndex is consumed only by Harris/Förstner (corner-selection); other operators explicitly ignore its default zero (ignored-default) and reject non-default values (rejected-non-default). Empty corner lists throw jlvision.featureExtract.emptyCorners without emitting a pseudo point. Non-default parameters irrelevant to the selected operator are rejected.",
            "builtin", OutputFrames: [new(NodeOutputFrameSource.ImageInput, InputPort: "image")]),

        new("jlvision.segmentation", "Advanced Region Segmentation", "Region", [Exec, In("image", VisionDataType.Image, true), In("markers", VisionDataType.Region)],
            [Out("region", VisionDataType.Region), Out("secondaryRegion", VisionDataType.Region, false), Out("darkRegion", VisionDataType.Region, false), Out("lightRegion", VisionDataType.Region, false),
                Out("primaryCount", VisionDataType.Integer), Out("secondaryCount", VisionDataType.Integer, false), Out("darkCount", VisionDataType.Integer, false), Out("lightCount", VisionDataType.Integer, false), Out("count", VisionDataType.Integer), Out("found", VisionDataType.Boolean), Diagnostics, Next],
            [Op("watersheds", ("watersheds", "Watershed"), ("watershedsMarker", "Marker Watershed"), ("watershedsThreshold", "Threshold Watershed"), ("mser", "Maximally Stable Extremal Regions")),
                I("threshold", "Watershed Threshold", 10, 0, 65535, "Gray threshold for merging shallow basins.", "watershedsThreshold"),
                I("minArea", "Min Area", 10, 1, 100000000, "Minimum MSER region area, in pixels.", "mser"),
                I("maxArea", "Max Area", 10000, 1, 100000000, "Maximum MSER region area; must be >= the minimum area.", "mser"),
                I("delta", "Gray Step", 5, 1, 255, "Gray-level step for MSER stability.", "mser"),
                I("maxPixels", "Max Canvas Pixels", 64000000, 1000, 500000000, "Canvas pixel quota checked before any native segmentation call."),
                I("maxMarkerObjects", "Max Marker Objects", 5000, 1, 10000, "Marker object quota for watershedsMarker; rejected before the native label image is allocated.", "watershedsMarker"),
                I("maxMarkerRuns", "Max Marker Runs", 200000, 1, 1000000, "Marker run quota for watershedsMarker.", "watershedsMarker"),
                S("polarity", "Region Polarity", "both", "MSER detection polarity. Dark regions output region; bright regions output secondaryRegion.", ["mser"], ("both", "Both Polarities"), ("dark", "Dark Regions"), ("light", "Bright Regions"))],
            "Watershed outputs basin regions and secondaryRegion holds the watershed boundary; count/found only count basin regions. For MSER, darkRegion/lightRegion hold dark/bright regions and remain available as region/secondaryRegion; darkCount/lightCount count each group and count/found count both. primaryCount/secondaryCount always refer to the two original ports.",
            "builtin"),

        new("jlvision.regionAnalysis", "Region Relations and Distance Analysis", "Region", [Exec, In("region", VisionDataType.Region, true), In("region2", VisionDataType.Region)],
            [Out("image", VisionDataType.Image, false), Out("closestRows", VisionDataType.Image, false), Out("closestColumns", VisionDataType.Image, false), Out("contours", VisionDataType.Contour, false), Out("relations", VisionDataType.String, false), Out("count", VisionDataType.Integer), Out("found", VisionDataType.Boolean), Diagnostics, Next],
            [Op("distanceTransform", ("distanceTransform", "Distance Transform"), ("closestPointTransform", "Nearest-Point Transform"), ("spatialRelation", "Spatial Relations"), ("selectRegionSpatial", "Directional Relations"), ("findNeighbors", "Find Neighbors"), ("splitSkeletonLines", "Split Skeleton into Segments")),
                S("metric", "Distance Metric", "euclidean", "Pixel distance used by the distance map.", ["distanceTransform", "closestPointTransform"], ("euclidean", "Euclidean"), ("city-block", "Manhattan"), ("chessboard", "Chessboard")),
                S("foreground", "Distance Domain", "true", "true measures distance to background inside the foreground; false measures distance to foreground inside the background.", ["distanceTransform", "closestPointTransform"], ("true", "Foreground"), ("false", "Background")),
                I("maxDistance", "Max Distance", 2, 0, 100000, "Neighbor threshold or approximate skeleton-segment distance, in pixels.", "findNeighbors", "splitSkeletonLines"),
                I("percent", "Min Overlap Ratio", 50, 0, 100, "Overlap ratio used for spatial relation decisions.", "spatialRelation"),
                S("direction", "Relative Direction", "left", "Direction of region2 relative to region.", ["selectRegionSpatial"], ("left", "Left"), ("right", "Right"), ("above", "Above"), ("below", "Below"))],
            "Relation operators require a same-size region2; relations JSON uses zero-based region object indices. Nearest-point transform also outputs distance and nearest row/column maps. Skeleton splitting requires a region already thinned to a skeleton and outputs open segment contours.",
            "builtin"),

        new("measure.fitRectangle", "Rectangle Contour Fit", "Measurement", [Exec, In("contours", VisionDataType.Contour, true)],
            [Out("rectangle", VisionDataType.Rectangle2D, false), Out("center", VisionDataType.Point2D, false), Out("pose", VisionDataType.Pose2D, false), Out("rectangles", VisionDataType.String), Out("rectanglesJson", VisionDataType.String), Out("count", VisionDataType.Integer), Out("found", VisionDataType.Boolean),
             Out("requestedIndex", VisionDataType.Integer), Out("selectedIndex", VisionDataType.Integer),
             Out("requestedContourId", VisionDataType.Integer), Out("selectedContourId", VisionDataType.Integer),
             Out("requestedMaxPoints", VisionDataType.Integer), Out("minRequiredPoints", VisionDataType.Integer),
             Out("inputContourCount", VisionDataType.Integer), Out("usableContourCount", VisionDataType.Integer),
             Out("edgeCoverageJson", VisionDataType.String), Out("minEdgeCoverage", VisionDataType.Double),
             Out("residualRms", VisionDataType.Double), Out("residualMax", VisionDataType.Double),
             Out("inlierRatio", VisionDataType.Double), Out("residualTolerancePx", VisionDataType.Double),
             Out("evaluatedPointCount", VisionDataType.Integer), Out("usableForDimension", VisionDataType.Boolean),
             Diagnostics, Next
                ,new("bindingPolicy", VisionDataType.String, Required: false),
                new("bindingReason", VisionDataType.String, Required: false),
                new("edgeCoverageRule", VisionDataType.String, Required: false),
                new("edgeSupportJson", VisionDataType.String, Required: false),
                new("nativeRectangleCount", VisionDataType.Integer, Required: false),
                new("partialOutput", VisionDataType.Boolean, Required: false),],
            [S("algorithm", "Fit Method", "tukey", "Fits a rectangle to the contour edges.", [], ("tukey", "Tukey Robust Fit"), ("huber", "Huber Robust Fit"), ("regression", "Regression Fit")) with { Group = "Fit" },
                I("maxPoints", "Max Sample Points", -1, -1, 1000000, "-1 uses every contour point. Values 1..4 are rejected before the native call because the rectangle fit needs at least 5 points.") with { Group = "Sampling" },
                N("maxClosureDistance", "Closure Tolerance", 0, 0, 100000, "Maximum allowed distance between the first and last contour points, in pixels.") with { Group = "Sampling" },
                I("clipEndPoints", "Clipped End Points", 0, 0, 100000, "Number of points excluded from each end before fitting.") with { Group = "Sampling" }, I("iterations", "Iterations", 5, 1, 1000, "Number of robust-fit iterations.") with { Group = "Fit" },
                N("clippingFactor", "Outlier Clipping Factor", 2, .01, 100, "Outlier clipping factor for the robust fit.") with { Group = "Fit" },
                N("minEdgeCoverage", "Min Edge Coverage", .5, 0, 1, "Each of the four rectangle edges must be covered by this fraction of its length before the result is usable for dimension.") with { Group = "Quality" },
                N("minInlierRatio", "Min Inlier Ratio", .5, 0, 1, "Fraction of contour points that must lie within residualTolerance of an edge.") with { Group = "Quality" },
                N("residualTolerance", "Residual Tolerance", 2, 0, 1000000, "Point-to-edge distance counted as an inlier, in pixels.") with { Group = "Quality" },
                I("index", "Result Index", 0, 0, 9999, "Zero-based list position selecting the primary rectangle; rectangles always contains every result. Prefer contourId for released recipes, because reordering the upstream contour list changes this position.") with { Group = "Output" },
                I("contourId", "Contour ID (-1=off)", -1, -1, 9999, "Select the primary rectangle by the upstream VisionContour.Index instead of list position. Fails with contourIdNotFound when no contour carries that Index; requestedIndex/selectedIndex/requestedContourId/selectedContourId make the resolution explicit.") with { Group = "Output" }],
            "Fits each input contour with FitRectangle2ContourXld. Unlike the minimum-area rectangle, this fits edge geometry rather than bounding extent; the output position is the center, sizes are full width/height, and the angle follows the image coordinate system. Robust success does not prove the four edges were supported, so edgeCoverageJson/minEdgeCoverage/residualRms/residualMax/inlierRatio are reported and usableForDimension turns false when any edge is under-covered or too few points are inliers. A successful robust fit on an arc or a heavily damaged contour can still be geometrically valid but meaningless for sizing. rectanglesJson carries per-result provenance (listIndex, contourIndex, pointCount, fitted, rectangle geometry, algorithm, requestedMaxPoints, clipping setup), and contourId selects the primary result by stable contour Index instead of list position. Empty input returns found=false without error.",
            "builtin", OutputFrames: [new(NodeOutputFrameSource.ContourInput, InputPort: "contours")]),

        new("geometry.intersections", "Geometry Intersections", "Geometry", [Exec, In("line", VisionDataType.Line2D), In("line2", VisionDataType.Line2D), In("circle", VisionDataType.Circle), In("circle2", VisionDataType.Circle)],
            [Out("point", VisionDataType.Point2D, false), Out("points", VisionDataType.String), Out("count", VisionDataType.Integer), Out("found", VisionDataType.Boolean), Out("overlapping", VisionDataType.Boolean), Out("intersectionType", VisionDataType.String),
                Out("x", VisionDataType.Double, false), Out("y", VisionDataType.Double, false), Out("tA", VisionDataType.Double, false), Out("tB", VisionDataType.Double, false),
                Out("withinSegments", VisionDataType.Boolean, false), Out("endpointDistanceA", VisionDataType.Double, false), Out("endpointDistanceB", VisionDataType.Double, false),
                Out("endpointDistance", VisionDataType.Double, false), Out("angleDeg", VisionDataType.Double, false), Diagnostics, Next],
            [Op("lineCircle", ("lineCircle", "Line and Circle"), ("circles", "Circle and Circle"), ("segments", "Segment and Segment"), ("line", "Line and Line")),
                I("index", "Intersection Index", 0, 0, 100000, "Zero-based index of the intersection exposed on the point port. An index outside the returned count fails explicitly."),
                N("parallelTolerance", "Parallel Angle Tolerance (deg)", 0.000001, 0, 0.1, "Maximum angular separation in degrees treated as parallel in line mode. The decision is scale-invariant because it compares normalized direction vectors.", "line") with { Step = 0.000001, Group = "Validation" },
                N("endpointTolerance", "Endpoint Tolerance", 0.000001, 0, 1000000, "Distance tolerance in input coordinate units used for finite-segment acceptance and endpoint classification in line mode.", "line") with { Step = 0.000001, Group = "Validation" },
                B("requireWithinSegments", "Require Within Segments", false, "When true in line mode, reject intersections outside either finite segment beyond endpointTolerance; when false, intersect the infinite lines.", "line") with { Group = "Validation" }],
            "Line-circle uses line/circle (the line extends infinitely); circle-circle uses circle/circle2; segment intersection uses line/line2 (limited to the endpoints); line mode intersects line/line2 as infinite lines with scale-invariant angular parallel detection. points is sorted by x then y for deterministic selection; found=false when there are none. intersectionType distinguishes tangent, intersecting, separated, parallel, coincident and collinear-overlap results; line mode reports endpoint/withinSegments/infiniteLines and exposes x/y/tA/tB/withinSegments/endpointDistance*/angleDeg. In line mode coincident or parallel lines (and intersections outside the segments when requireWithinSegments=true) fail explicitly with stable error codes.",
            "builtin", OutputFrames: [new(NodeOutputFrameSource.GeometryInput, InputPort: "circle", WhenParameter: "operator", WhenValues: ["circles"]), new(NodeOutputFrameSource.GeometryInput, InputPort: "line")]),

        new("jlvision.dxfImport", "Import DXF Contours", "Contour", [Exec],
            [Out("contours", VisionDataType.Contour), Out("count", VisionDataType.Integer), Out("found", VisionDataType.Boolean), Out("path", VisionDataType.String), Out("status", VisionDataType.String), Out("unit", VisionDataType.String), Out("importSummary", VisionDataType.String, false), Diagnostics, Next],
            [T("path", "DXF File Path", "", "Must be a .dxf file; imports are limited to 100 MB. File coordinates are preserved as-is, so confirm the CAD and image units and orientation first."),
                S("unit", "Import Coordinate Unit", "unspecified", "Unit of the scaled coordinates; unspecified is reported as unknown, never assumed to be pixels.", [], ("unspecified", "Unspecified (Confirm)"), ("px", "Pixel"), ("mm", "Millimeter"), ("cm", "Centimeter"), ("m", "Meter"), ("um", "Micrometer")),
                N("scale", "Coordinate Scale", 1, 1e-9, 1e9, "Coordinates are scaled by this factor, then Y is flipped and offsets are added. For example, meters to millimeters uses 1000."),
                B("flipY", "Flip Y Axis", false, "Enable when CAD Y points up and the target frame points down."),
                N("offsetX", "X Offset", 0, -1e9, 1e9, "Added after scaling and flipping, in the import coordinate unit."), N("offsetY", "Y Offset", 0, -1e9, 1e9, "Added after scaling and flipping, in the import coordinate unit.")],
            "Imports floating-point contours from a DXF file with the native DXF reader. The import explicitly sets the coordinate unit, scale, Y direction and origin offset; an unspecified unit stays unknown. Diagnostics record the import scale/flip/offset chain. status keeps the native read report; importSummary is a separate schemaVersion=1 JSON result (empty-file imports return count=0, found=false and status=empty-file). Empty/whitespace files are valid empty imports. Malformed group pairs or missing EOF throw InvalidDataException with code jlvision.dxf.corruptFile before native parsing.",
            "builtin"),

        new("jlvision.dxfExport", "Export DXF Contours", "Contour", [Exec, In("contours", VisionDataType.Contour, true)],
            [Out("contours", VisionDataType.Contour), Out("count", VisionDataType.Integer), Out("found", VisionDataType.Boolean), Out("path", VisionDataType.String), Out("status", VisionDataType.String), Out("unit", VisionDataType.String), Diagnostics, Next],
            [T("path", "DXF File Path", "", "Must be a .dxf file; existing files are rejected unless overwrite is enabled. Export writes a temporary file and replaces atomically."),
                B("overwrite", "Overwrite Existing File", false, "When disabled, existing files are rejected; export writes a temporary file and replaces atomically.")],
            "Exports floating-point contours to a DXF file with the native DXF writer. Export preserves coordinate values verbatim and requires a known unit and coordinate frame on every contour; unspecified/unknown contracts are rejected and no CAD unit header is written. Diagnostics record the export frame. Export accepts only px/mm/cm/m/um; unknown units throw jlvision.dxf.unknownUnit and differing unit/frame contracts throw jlvision.dxf.mixedUnits before writing. Existing files are rejected unless overwrite is enabled; export writes a temporary file and replaces atomically.",
            "builtin"),

        new("jlvision.worldPlaneDirect", "Map Image to Calibrated Plane", "Calibration", [Exec, In("image", VisionDataType.Image, true), In("calibration", VisionDataType.String), In("worldPose", VisionDataType.String)],
            [Out("image", VisionDataType.Image), Out("validMask", VisionDataType.Image, false), Out("validPixelCount", VisionDataType.Integer, false), Out("invalidPixelCount", VisionDataType.Integer, false), Out("validRatio", VisionDataType.Double, false), Out("unit", VisionDataType.String, false), Diagnostics, Next],
            [T("cameraParameters", "Camera Calibration", "", "Used when the calibration input is unconnected: an intrinsics calibration model JSON, or a native parameter JSON array that includes the camera type.", []) with { Type = "textarea", Group = "Calibration" },
                T("worldPoseJson", "Plane Pose", "", "Used when the worldPose input is unconnected; a 7-element JLVision pose JSON array with translation in meters, angles in degrees and the pose type last.", []) with { Type = "textarea", Group = "Calibration" },
                T("calibrationVersion", "Calibration Version", "", "Optional calibration asset version recorded in the plane map contract so a stale intrinsics file is detectable.", []) with { Group = "Calibration" },
                S("unit", "Plane Unit", "mm", "Physical unit of the plane grid: pixelSize is expressed in this unit and the mapped image keeps this unit on its unit output.", [], ("m", "Meter"), ("cm", "Centimeter"), ("mm", "Millimeter"), ("um", "Micrometer")) with { Group = "Plane Grid" },
                N("pixelSize", "Plane Size per Pixel", .1, 1e-9, 1e6, "Image sampling pitch: plane length represented by each output pixel, expressed in the selected plane unit. It is not a contour coordinate; contours report physical plane coordinates in the selected unit.", []) with { Group = "Plane Grid" },
                I("width", "Output Width", 512, 1, 16384, "Width of the mapped image in output pixels; width x height must not exceed 100 MP.", []) with { Group = "Plane Grid" },
                I("height", "Output Height", 512, 1, 16384, "Height of the mapped image in output pixels; width x height must not exceed 100 MP.", []) with { Group = "Plane Grid" }],
            "Generates the plane map and immediately maps the connected image in one node. The mapped image is plane-sampled pixels: pixelSize is the sampling pitch per output pixel in the selected plane unit, while contour projection reports physical plane coordinates. validMask marks pixels whose source coordinate falls inside the input image; invalidPixelCount counts the remaining black-border pixels. Output size is limited to 100 MP.",
            "builtin", Frames: [new(NodeImageFramePolicy.NewFixedFrame, FrameSuffix: "worldPlane", FrameLabel: "calibrated plane")]),

        new("jlvision.worldPlaneMap", "Generate Plane Map", "Calibration", [Exec, In("image", VisionDataType.Image, true), In("calibration", VisionDataType.String), In("worldPose", VisionDataType.String)],
            [Out("mapRef", VisionDataType.PlaneMap), Out("mapRows", VisionDataType.Image, false), Out("mapColumns", VisionDataType.Image, false), Out("mapInfo", VisionDataType.String, false), Out("unit", VisionDataType.String, false), Diagnostics, Next],
            [T("cameraParameters", "Camera Calibration", "", "Used when the calibration input is unconnected: an intrinsics calibration model JSON, or a native parameter JSON array that includes the camera type.", []) with { Type = "textarea", Group = "Calibration" },
                T("worldPoseJson", "Plane Pose", "", "Used when the worldPose input is unconnected; a 7-element JLVision pose JSON array with translation in meters, angles in degrees and the pose type last.", []) with { Type = "textarea", Group = "Calibration" },
                T("calibrationVersion", "Calibration Version", "", "Optional calibration asset version recorded in the plane map contract so a stale intrinsics file is detectable.", []) with { Group = "Calibration" },
                S("unit", "Plane Unit", "mm", "Physical unit of the plane grid: pixelSize is expressed in this unit and recorded in the map contract.", [], ("m", "Meter"), ("cm", "Centimeter"), ("mm", "Millimeter"), ("um", "Micrometer")) with { Group = "Plane Grid" },
                N("pixelSize", "Plane Size per Pixel", .1, 1e-9, 1e6, "Image sampling pitch: plane length represented by each output pixel, expressed in the selected plane unit. It is not a contour coordinate; contours report physical plane coordinates in the selected unit.", []) with { Group = "Plane Grid" },
                I("width", "Output Width", 512, 1, 16384, "Width of the mapped image in output pixels; width x height must not exceed 100 MP.", []) with { Group = "Plane Grid" },
                I("height", "Output Height", 512, 1, 16384, "Height of the mapped image in output pixels; width x height must not exceed 100 MP.", []) with { Group = "Plane Grid" }],
            "Generates the source row/column coordinate maps and seals them with their contract (source size, grid, unit, pixel size, calibration and row/column fingerprints) into the single mapRef reference. Connect mapRef to Apply Plane Map: the reference carries rows, columns and metadata together, so the three cannot be miswired. mapRows/mapColumns/mapInfo remain optional inspection outputs only. pixelSize is the sampling pitch per output pixel in the selected plane unit; output size is limited to 100 MP.",
            "builtin"),

        new("jlvision.worldPlaneApply", "Apply Plane Map", "Calibration", [Exec, In("image", VisionDataType.Image, true), In("mapRef", VisionDataType.PlaneMap, true), In("calibration", VisionDataType.String)],
            [Out("image", VisionDataType.Image), Out("validMask", VisionDataType.Image, false), Out("validPixelCount", VisionDataType.Integer, false), Out("invalidPixelCount", VisionDataType.Integer, false), Out("validRatio", VisionDataType.Double, false), Out("unit", VisionDataType.String, false), Out("mapInfo", VisionDataType.String, false), Diagnostics, Next],
            [T("cameraParameters", "Camera Calibration", "", "Used when the calibration input is unconnected: an intrinsics calibration model JSON, or a native parameter JSON array that includes the camera type. Its fingerprint is compared with the calibration recorded in mapRef.", []) with { Type = "textarea", Group = "Calibration" },
                T("calibrationVersion", "Calibration Version", "", "Optional calibration asset version; when both mapRef and this node carry a version they must match.", []) with { Group = "Calibration" }],
            "Maps the connected image through the single mapRef reference produced by Generate Plane Map. The reference carries the source row/column maps and metadata together; at runtime the source size, map size/type, source frame, calibration version and row/column content fingerprints are verified, so mixed or modified maps are rejected. The mapped image is plane-sampled pixels in the unit recorded in mapRef; validMask marks pixels that fall inside the source image.",
            "builtin", Frames: [new(NodeImageFramePolicy.NewFixedFrame, FrameSuffix: "worldPlane", FrameLabel: "calibrated plane")]),

        new("jlvision.worldPlaneContour", "Project Contours to Plane", "Calibration", [Exec, In("contours", VisionDataType.Contour, true), In("calibration", VisionDataType.String), In("worldPose", VisionDataType.String)],
            [Out("contours", VisionDataType.Contour), Out("unit", VisionDataType.String, false), Diagnostics, Next],
            [T("cameraParameters", "Camera Calibration", "", "Used when the calibration input is unconnected: an intrinsics calibration model JSON, or a native parameter JSON array that includes the camera type.", []) with { Type = "textarea", Group = "Calibration" },
                T("worldPoseJson", "Plane Pose", "", "Used when the worldPose input is unconnected; a 7-element JLVision pose JSON array with translation in meters, angles in degrees and the pose type last.", []) with { Type = "textarea", Group = "Calibration" },
                T("calibrationVersion", "Calibration Version", "", "Optional calibration asset version recorded with the projected contours for traceability.", []) with { Group = "Calibration" },
                S("unit", "Plane Unit", "mm", "Physical unit of the projected contour coordinates. Contours are real world-plane coordinates in this unit; they are not sampled by pixelSize.", [], ("m", "Meter"), ("cm", "Centimeter"), ("mm", "Millimeter"), ("um", "Micrometer")) with { Group = "Output" }],
            "Projects image contours onto the calibrated world plane. Output contours carry physical plane coordinates in the selected unit and a world-plane coordinate frame; pixelSize is not used here because contour coordinates are not image samples.",
            "builtin"),

        new("jlvision.restoration", "Image Restoration", "Preprocess", [Exec, In("image", VisionDataType.Image), In("region", VisionDataType.Region), In("psf", VisionDataType.Image), In("filteredImage", VisionDataType.Image)],
            [Out("image", VisionDataType.Image), Out("width", VisionDataType.Integer), Out("height", VisionDataType.Integer), Out("elapsedMs", VisionDataType.Double), Out("iterationBudget", VisionDataType.Integer), Diagnostics, Next],
            [Op("harmonic", ("harmonic", "Harmonic Inpainting"), ("inpaintingCt", "Coherence Transport Inpainting"), ("inpaintingMcf", "Mean Curvature Inpainting"), ("inpaintingCed", "Coherence Diffusion Inpainting"), ("inpaintingAniso", "Anisotropic Inpainting"), ("wiener", "Wiener Restoration"), ("wienerNi", "Noise-Estimated Wiener Restoration"), ("psfMotion", "Motion Blur Kernel"), ("psfDefocus", "Defocus Blur Kernel")),
                N("precision", "Convergence Precision", .01, 1e-9, 100, "Stopping precision for harmonic inpainting.", "harmonic"),
                N("sigma", "Smoothing Scale", 1, 0, 100, "Smoothing scale for the diffusion or transport process.", "inpaintingCt", "inpaintingMcf", "inpaintingCed"),
                N("rho", "Integration Scale", 2, .01, 100, "Structure-tensor or diffusion integration scale.", "inpaintingCt", "inpaintingCed", "inpaintingAniso"),
                N("theta", "Time Step", .5, .001, 1, "Iteration step size for diffusion.", "inpaintingMcf", "inpaintingCed", "inpaintingAniso"),
                I("iterations", "Iterations", 10, 1, 10000, "Number of inpainting iterations.", "inpaintingMcf", "inpaintingCed", "inpaintingAniso"),
                N("epsilon", "Transport Neighborhood Radius", 5, 1, 20, "Pixel radius of the coherence-transport neighborhood.", "inpaintingCt"), N("kappa", "Direction Sensitivity", 25, 0, 100, "Direction sensitivity of coherence transport.", "inpaintingCt"),
                N("channelCoefficient", "Channel Coefficient", 1, 1e-9, 100000, "Channel weight for coherence transport.", "inpaintingCt"),
                T("mode", "Diffusion Mode", "perona-malik", "Native anisotropic diffusion mode.", "inpaintingAniso"), N("contrast", "Contrast", 5, .01, 65535, "Contrast for anisotropic diffusion.", "inpaintingAniso"),
                I("maskWidth", "Noise Window Width", 5, 1, 511, "Width of the noise-estimation window.", "wienerNi"), I("maskHeight", "Noise Window Height", 5, 1, 511, "Height of the noise-estimation window.", "wienerNi"),
                I("width", "Kernel Width", 31, 1, 4095, "Used when no reference image is connected; a connected image supplies its width.", "psfMotion", "psfDefocus") with { OverriddenByPorts = ["image"] }, I("height", "Kernel Height", 31, 1, 4095, "Used when no reference image is connected; a connected image supplies its height.", "psfMotion", "psfDefocus") with { OverriddenByPorts = ["image"] },
                N("blur", "Blur Amount", 3, .01, 1000, "Motion length or defocus radius, in pixels.", "psfMotion", "psfDefocus"), I("angle", "Motion Angle", 0, -180, 180, "Motion direction angle in degrees.", "psfMotion") with { Unit = "deg" }, I("psfType", "Motion Kernel Type", 3, 1, 5, "1=accelerating, 2=fast accelerating, 3=constant, 4=decelerating, 5=fast decelerating.", "psfMotion"),
                I("maxIterations", "Iteration Budget (0=operator)", 0, 0, 100000, "Rejects iterations above this budget before the native call. 0 keeps the operator-specific value."),
                N("timeBudgetMs", "Time Budget (ms, 0=off)", 0, 0, 3600000, "Wall-clock budget checked before and after the native call. The native loop cannot be interrupted mid-call, so this reports or rejects a slow configuration instead of hiding it.")],
            "Inpainting requires image and the region to restore; Wiener restoration requires a single-channel real PSF with the same size as the source. Blur-kernel generation may connect image to match its size automatically; otherwise the manual width/height are used. filteredImage must match the source size, channels and type. The output PSF is energy-normalized to 1 and width/height report the actual output size.",
            "builtin", Frames: [new(NodeImageFramePolicy.NewFixedFrame, FrameSuffix: "psf", FrameLabel: "PSF kernel", WhenParameter: "operator", WhenValues: ["psfMotion", "psfDefocus"]), new(NodeImageFramePolicy.PreserveInput)]),

        new("jlvision.surface", "Intensity Surface Reconstruction", "Preprocess", [Exec, In("image", VisionDataType.Image, true), In("gradientColumns", VisionDataType.Image)],
            [Out("image", VisionDataType.Image), Out("heightField", VisionDataType.Image, false), Out("shadingImage", VisionDataType.Image, false), Out("resultKind", VisionDataType.String), Out("unit", VisionDataType.String),
             Out("heightMin", VisionDataType.Double, false), Out("heightMax", VisionDataType.Double, false), Out("heightRange", VisionDataType.Double, false), Out("zeroHeightRatio", VisionDataType.Double, false), Diagnostics, Next],
            [Op("sfsPentland", ("sfsPentland", "Pentland Shape from Shading"), ("sfsOrigLr", "Original Local Reconstruction"), ("sfsModLr", "Improved Local Reconstruction"), ("shadeHeightField", "Height Field Rendering"), ("reconstructGradient", "Gradient Integration")),
                N("slant", "Light Slant Angle", .5, 0, Math.PI / 2, "Angle between the light and viewing directions, in radians.", "sfsPentland", "sfsOrigLr", "sfsModLr", "shadeHeightField"),
                N("tilt", "Light Tilt Angle", 0, -Math.PI * 2, Math.PI * 2, "Light direction in the image plane, in radians.", "sfsPentland", "sfsOrigLr", "sfsModLr", "shadeHeightField"),
                N("albedo", "Albedo", 1, .000001, 1e9, "Diffuse reflectance of the surface.", "sfsPentland", "sfsOrigLr", "sfsModLr", "shadeHeightField"),
                N("ambient", "Ambient Light", 0, 0, 1e9, "Ambient light intensity.", "sfsPentland", "sfsOrigLr", "sfsModLr", "shadeHeightField"),
                B("shadows", "Compute Shadows", false, "Computes occlusion shadows during height-field rendering.", "shadeHeightField"),
                T("method", "Gradient Integration Method", "poisson", "Native gradient reconstruction method; both inputs must be same-size single-channel real gradient images.", "reconstructGradient")],
            "Estimates relative height from a gray image or renders a real-valued height field. Reconstruction outputs heightField (resultKind=relativeHeight, unit=relative); rendering outputs shadingImage (resultKind=shading, unit=intensity); image remains a compatibility output. Gradient reconstruction requires same-size single-channel real row/column gradients. Height output is not an absolute 3D measurement in millimeters.",
            "builtin")
    ]);
}
