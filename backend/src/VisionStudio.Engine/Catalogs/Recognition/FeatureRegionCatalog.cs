namespace VisionStudio.Engine;

public static class FeatureRegionCatalog
{
    private static readonly PortDescriptor Exec = new("exec", VisionDataType.Control);
    private static readonly PortDescriptor Next = new("next", VisionDataType.Control);
    private static readonly PortDescriptor Image = new("image", VisionDataType.Image);
    private static readonly PortDescriptor Region = new("region", VisionDataType.Region);
    private static readonly PortDescriptor[] RegionOutputs = [Region, Image, new("found", VisionDataType.Boolean), new("count", VisionDataType.Integer), new("area", VisionDataType.Double),
        new("length", VisionDataType.Double, Required: false), new("endpoints", VisionDataType.Integer, Required: false),
        new("junctions", VisionDataType.Integer, Required: false), new("vertexCount", VisionDataType.Integer, Required: false),
        new("sourceMappings", VisionDataType.String, Required: false), new("warningCount", VisionDataType.Integer, Required: false),
        new("addedArea", VisionDataType.Double, Required: false), new("holeFilledArea", VisionDataType.Double, Required: false),
        new("concavityFilledArea", VisionDataType.Double, Required: false), new("geometricLength", VisionDataType.Double, Required: false),
        new("brushAudit", VisionDataType.String, Required: false), new("warningsJson", VisionDataType.String, Required: false),
        new("diagnostics", VisionDataType.String, Required: false), Next];
    private static readonly ParameterDescriptor Union = new("unionFirst", "Union Objects First", "boolean", false,
        Description: "When true, merge all region objects before the shape transform so hull/boundary/skeleton sees one connected mask; when false, process each object independently.");
    public static IReadOnlyList<NodeCatalogItem> Items { get; } =
    [
        new("measure.grayHistogram", "Gray Histogram and Percentiles", "Measurement",
            [Exec, new("image", VisionDataType.Image, Required: false), new("domainImage", VisionDataType.DomainImage, Required: false), new("region", VisionDataType.Region, Required: false)],
            [new("found", VisionDataType.Boolean), new("pixelCount", VisionDataType.Integer), new("binsJson", VisionDataType.String), new("cdfJson", VisionDataType.String),
             new("bins", VisionDataType.NumberList), new("cdf", VisionDataType.NumberList),
             new("histogramSchemaVersion", VisionDataType.Integer), new("binMin", VisionDataType.Double),
             new("binMax", VisionDataType.Double), new("cdfLast", VisionDataType.Double),
             new("percentileMethod", VisionDataType.String),
             new("sourceKind", VisionDataType.String), new("sourceBitDepth", VisionDataType.Integer),
             new("scaleMode", VisionDataType.String), new("bitDepthContract", VisionDataType.String),
             new("regionApplied", VisionDataType.Boolean),
             new("domainPixelCount", VisionDataType.Integer), new("sourcePixelCount", VisionDataType.Integer),
             new("grayConversion", VisionDataType.String),
             new("diagnostics", VisionDataType.String), .. new[] { "mean", "stdDev", "minGray", "maxGray", "median", "entropy", "percentileLow", "percentileHigh" }.Select(key => new PortDescriptor(key, VisionDataType.Double, Required: false)), Next
                ,new("percentileDefinition", VisionDataType.String, Required: false),],
            [new("lowPercent", "Lower Percentile", "number", 5, 0, 100, .1, Description: "Lower percentile (0..100) reported as percentileLow; must be <= highPercent."),
             new("highPercent", "Upper Percentile", "number", 95, 0, 100, .1, Description: "Upper percentile (0..100) reported as percentileHigh."),
             new("percentileMethod", "Percentile Method", "select", "nearestRank", Options: [new("Nearest rank", "nearestRank"), new("CDF linear interpolation", "linear")],
                 Description: "nearestRank returns the 8-bit bin that reaches the target count; linear interpolates inside the CDF and can express sub-gray percentiles. The chosen method is echoed on the result.")],
            "Native 256-bin histogram over selected pixels ∩ image domain. Connect exactly one of image or domainImage; optional region restricts further. bins/cdf are typed NumberList outputs with histogramSchemaVersion=1, fixed bin boundaries [0,255] and cdfLast=1 for a non-empty domain, so downstream code no longer has to parse or guess the JSON strings. 8-bit only: 8-bit color converts to gray with sourceBitDepth=8 and scaleMode=identity-8bit; 16-bit (or any non-8-bit) input is explicitly rejected before conversion, never truncated or implicitly scaled. sourceKind (image|domainImage), regionApplied, domainPixelCount/sourcePixelCount and grayConversion (identity-8bit|bgr-to-gray-8bit|bgra-to-gray-8bit) state what was actually counted, so an empty-domain or ROI-scope problem is visible without guessing. An empty domain emits found=false, pixelCount=0 and zero bins/CDF; scalar statistics are omitted.", "builtin"),
        new("region.fromRoi", "Rasterize ROI", "Region", [new("exec", VisionDataType.Control, Required: false), new("image", VisionDataType.Image, Required: false), new("roi", VisionDataType.Roi, Required: false)], RegionOutputs,
            [new("canvasWidth", "Region Canvas Width", "number", 512, 1, 16384, 1, Group: "Geometry", Description: "Canvas width when rasterizing a ROI to a region."), new("canvasHeight", "Region Canvas Height", "number", 384, 1, 16384, 1, Group: "Geometry", Description: "Canvas height when rasterizing a ROI to a region."),

                new("invert", "Invert Region", "boolean", false, Group: "Geometry", Description: "Invert the rasterized ROI region against the canvas."),
                
                new("boundaryMode", "Boundary Mode", "text", "inner", Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("maxBrushOperations", "Max Brush Operations", "number", 10000, 0, 100000, 1, Group: "Advanced", Description: "Maximum number of brush strokes accepted in a brush ROI; exceeding it fails with rasterizationBudgetExceeded. 0 accepts no brush strokes.") { Integer = true },
                new("maxHullPoints", "Max Hull Points", "number", 0, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability.") { Integer = true },
                new("maxRoiPoints", "Max Roi Points", "number", 100000, 1, 1000000, 1, Group: "Advanced", Description: "Maximum polygon plus brush points allowed in the ROI; exceeding it fails with rasterizationBudgetExceeded.") { Integer = true },
                new("pruneLength", "Prune Length", "number", 0, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability.") { Integer = true },
                new("unionFirst", "Union First", "boolean", false, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),],
            "Rasterize a connected or configured rectangle/circle/polygon/brush ROI into one native pixel region, clipped to the canvas. Brush strokes support ordered add and erase operations. Optional image supplies canvas dimensions only. Rectangle includes pixel centres in [x,x+width) and [y,y+height); circle and polygon use native rasterization. Missing ROI is an error. Zero rectangle size or circle radius is empty. Limits: 64 million canvas pixels, 1000 polygon points, coordinates within +/-32768.", "builtin", new VisionToolCapabilities(SupportsRoi: true, EmitsOverlay: true), RoiImageBindings: [new("roi", "image")], OutputFrames: [new(NodeOutputFrameSource.ImageInput, InputPort: "image")]),
        new("region.convexHull", "Region Convex Hull", "Region", [Exec, Region], RegionOutputs, [Union],
            "Native convex hull per region object. unionFirst=true computes a common hull, bridging gaps between objects. Fills concavities and holes; this is a pixel region, not a subpixel contour. Emits length (outer contour perimeter) and vertexCount from external contours. Empty input remains empty.", "builtin", new VisionToolCapabilities(EmitsOverlay: true)),
        new("region.boundary", "Region Boundary", "Region", [Exec, Region], RegionOutputs,
            [Union, new("boundaryMode", "Boundary Side", "select", "inner", Options: [new("Inner", "inner"), new("Outer", "outer")],
                Description: "inner: pixels belonging to the region that touch background (or holes). outer: background pixels that touch the region, clipped to the canvas.")],
            "Native inner or outer pixel boundary, including hole edges. Operates per object unless unionFirst=true removes internal overlaps first. Outer boundaries are clipped to canvas bounds. Emits length as boundary pixel count. Output objects retain grouping; use connectedComponents to split them.", "builtin", new VisionToolCapabilities(EmitsOverlay: true)),
        new("region.skeleton", "Region Skeleton", "Region", [Exec, Region], RegionOutputs, [Union,
                new("pruneLength", "Prune Endpoint Branches (px)", "number", 0, 0, 255, 1, Description: "Iteratively remove endpoint branches up to this pixel length; 0 keeps the native skeleton. Diagnostics report pixels/endpoints/junctions before and after.")],
            "Native binary skeleton per region object, or after union when unionFirst=true. Output is a pixel region mask. Emits length (skeleton pixel count), endpoints (degree-1) and junctions (degree>=3). count is nonempty region objects. Small spurs remain visible.", "builtin", new VisionToolCapabilities(EmitsOverlay: true))
    ];
}
