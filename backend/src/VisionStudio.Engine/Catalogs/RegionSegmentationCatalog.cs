namespace VisionStudio.Engine;

/// <summary>
/// 区域分割标准节点：每种模式单独成节点、只暴露该模式参数，避免高级节点一次展示
/// 所有模式设置；共用 jlvision.segmentation 的同一实现与输出契约（method/backend/
/// candidateCount/foregroundRatio/quality/truncated/diagnostics）。
/// </summary>
internal static class RegionSegmentationCatalog
{
    private static readonly PortDescriptor Exec = new("exec", VisionDataType.Control);
    private static readonly PortDescriptor Next = new("next", VisionDataType.Control);
    private static readonly PortDescriptor[] Inputs =
    [
        Exec,
        new("image", VisionDataType.Image, Required: false),
        new("domainImage", VisionDataType.DomainImage, Required: false),
        new("roi", VisionDataType.Roi, Required: false)
    ];
    private static readonly PortDescriptor[] Outputs =
    [
        new("region", VisionDataType.Region),
        new("count", VisionDataType.Integer),
        new("found", VisionDataType.Boolean),
        new("method", VisionDataType.String),
        new("backend", VisionDataType.String),
        new("candidateCount", VisionDataType.Integer),
        new("foregroundRatio", VisionDataType.Double),
        new("quality", VisionDataType.Double),
        new("truncated", VisionDataType.Boolean),
        new("diagnostics", VisionDataType.String),
        Next
    ];
    private static ParameterDescriptor MinRegionArea() => new("minRegionArea", "Min Region Area (px)", "number", 0, 0, 1000000000, 1,
        Group: "Filter", Description: "Drop regions whose pixel area is below this value before maxRegions is applied; 0 keeps every region.") { Integer = true };
    private static ParameterDescriptor MaxRegions() => new("maxRegions", "Max Regions", "number", 1000, 1, 10000, 1,
        Group: "Limits", Description: "Hard cap on retained regions after minRegionArea filtering. The largest regions are kept (ties by top row, left column); truncated=true reports omitted candidates.") { Integer = true };
    private static ParameterDescriptor MaxPixels() => new("maxPixels", "Max Canvas Pixels", "number", 64000000, 1000, 500000000, 1000,
        Group: "Limits", Description: "Canvas pixel quota checked before the native segmentation call or any mask allocation.") { Integer = true, Advanced = true };

    internal static readonly IReadOnlyList<NodeCatalogItem> Items =
    [
        new("region.segmentThreshold", "Threshold Segmentation", "Region", Inputs, Outputs,
            [
                new("thresholdMin", "Min Gray", "number", 128, 0, 255, 1, Group: "Threshold",
                    Description: "Inclusive lower gray bound on a 0..255 scale (8-bit exact; 16-bit scaled by 257)."),
                new("thresholdMax", "Max Gray", "number", 255, 0, 255, 1, Group: "Threshold",
                    Description: "Inclusive upper gray bound on a 0..255 scale; must be >= Min Gray."),
                MinRegionArea(), MaxRegions(), MaxPixels()
            ],
            "Threshold a single image into connected regions with one inclusive gray band. Wire image or domainImage (exactly one); optional roi restricts the analysis area. Pixels outside the effective domain never enter the region. Emits region, count, found, method, backend, candidateCount (before minRegionArea/maxRegions), foregroundRatio (retained foreground / canvas pixels), quality (Otsu eta-squared class separation, 0..1) and diagnostics. Rejects reversed bounds, unsupported pixel depths, empty inputs and budget overruns before the native call. For multi-mode segmentation use jlvision.segmentation.",
            "builtin", new VisionToolCapabilities(SupportsRoi: true), RoiImageBindings: [new("roi", "image")]),

        new("region.segmentRegionGrowing", "Region Growing Segmentation", "Region", Inputs, Outputs,
            [
                new("seedRow", "Seed Row (-1=center)", "number", -1, -1, 1000000, 1, Group: "Seed",
                    Description: "Zero-based row of the growing seed; -1 uses the image center row.") { Integer = true },
                new("seedColumn", "Seed Column (-1=center)", "number", -1, -1, 1000000, 1, Group: "Seed",
                    Description: "Zero-based column of the growing seed; -1 uses the image center column.") { Integer = true },
                new("growTolerance", "Growing Tolerance", "number", 5, 0, 1000000, 0.1, Group: "Growing",
                    Description: "Gray tolerance for region growing; neighbors within tolerance of the seed are added."),
                MinRegionArea(), MaxRegions(), MaxPixels()
            ],
            "Grow one region from a seed pixel (default: image center) with a gray tolerance. Wire image or domainImage (exactly one); optional roi restricts the analysis area. Emits region, count, found, method, backend, candidateCount, foregroundRatio, quality (Otsu eta-squared) and diagnostics. Out-of-bounds seeds, empty inputs and budget overruns fail before the native call. For multi-seed growing use jlvision.segmentation operator=regionGrowing.",
            "builtin", new VisionToolCapabilities(SupportsRoi: true), RoiImageBindings: [new("roi", "image")]),

        new("region.segmentEdge", "Edge Segmentation", "Region", Inputs, Outputs,
            [
                new("edgeLow", "Edge Low Threshold", "number", 20, 0, 255, 1, Group: "Edge",
                    Description: "Lower Canny hysteresis threshold (8-bit images only).") { Integer = true },
                new("edgeHigh", "Edge High Threshold", "number", 60, 0, 255, 1, Group: "Edge",
                    Description: "Upper Canny hysteresis threshold; must be >= Edge Low Threshold.") { Integer = true },
                new("edgeAlpha", "Edge Smoothing Sigma", "number", 1, 0.1, 100, 0.1, Group: "Edge",
                    Description: "Gaussian smoothing sigma used by the native edge detector."),
                new("edgeCloseSize", "Edge Gap Close Size", "number", 3, 1, 31, 2, Group: "Edge",
                    Description: "Odd morphological close kernel (1..31) that bridges small edge gaps; 1 disables closing.") { Integer = true },
                MinRegionArea(), MaxRegions(), MaxPixels()
            ],
            "Segment regions enclosed by edges: the native JLVision Canny/NMS detector produces the edge map, OpenCV closes small gaps and extracts components not connected to the canvas border. Requires an 8-bit image. Wire image or domainImage (exactly one); optional roi restricts the analysis area. Emits region, count, found, method=edgeSegmentation, backend=jlvision+opencv, candidateCount, foregroundRatio, quality (Otsu eta-squared) and diagnostics. Rejects invalid thresholds, even close sizes, non-8-bit inputs and budget overruns up front.",
            "builtin", new VisionToolCapabilities(SupportsRoi: true), RoiImageBindings: [new("roi", "image")]),

        new("region.segmentWatershed", "Watershed Segmentation", "Region", Inputs, Outputs,
            [
                new("threshold", "Watershed Threshold", "number", 10, 0, 65535, 1, Group: "Watershed",
                    Description: "Gray threshold for merging shallow basins (0..255 scale for 8-bit; scaled to 0..65535 for 16-bit).") { Integer = true },
                MinRegionArea(), MaxRegions(), MaxPixels()
            ],
            "Threshold-based watershed segmentation returning basin regions. Wire image or domainImage (exactly one); optional roi restricts the analysis area. Emits region, count, found, method=watershedsThreshold, backend=jlvision, candidateCount, foregroundRatio, quality (Otsu eta-squared) and diagnostics. Deep multi-mode workflows (markers, MSER) use jlvision.segmentation.",
            "builtin", new VisionToolCapabilities(SupportsRoi: true), RoiImageBindings: [new("roi", "image")])
    ];
}
