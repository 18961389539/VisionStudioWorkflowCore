namespace VisionStudio.Engine;

/// <summary>
/// 行业件补全批（node-gap-analysis.md 第十节 P2）：超像素预分割 + 轮廓形状匹配。
///
/// 两项都不是"每台设备都用"，但缺了就只能整体换工具链：纹理件（织造、拉丝、皮革）
/// 没有规则预分割，低对比件（透明、印刷）没有形状匹配。都输出既有端口类型。
/// </summary>
public static class FeatureGapCatalog
{
    private static readonly PortDescriptor Exec = new("exec", VisionDataType.Control);
    private static readonly PortDescriptor Next = new("next", VisionDataType.Control);
    private static readonly PortDescriptor Diagnostics = new("diagnostics", VisionDataType.String);
    private static readonly ParameterDescriptor Index = new("index", "Zero-based Index", "number", 0, 0, 1999, 1,
        Description: "Which contour in the connected list to match (0-based). Out of range returns found=false.");

    public static IReadOnlyList<NodeCatalogItem> Items { get; } =
    [
        new("feature.superpixel", "Superpixel Segmentation", "Feature",
            [Exec, new("image", VisionDataType.Image)],
            [new("region", VisionDataType.Region), new("labels", VisionDataType.Image),
             new("boundary", VisionDataType.Image), new("count", VisionDataType.Integer),
             new("labelCount", VisionDataType.Integer), new("fragmentedLabelCount", VisionDataType.Integer),
             new("meanSize", VisionDataType.Double), Diagnostics, Next],
            [
                new("regionSize", "Region Size", "number", 10, 2, 200, 1, Unit: "px", Group: "SLIC",
                    Description: "Target superpixel edge length in pixels. Pick it a few times the texture cell size: too small fragments every grain, too large merges the defect into its background."),
                new("ruler", "Compactness", "number", 10, 1, 100, 1, Group: "SLIC",
                    Description: "Balance between color similarity and spatial compactness. High values give square-ish tiles, low values follow color edges (what texture segmentation usually wants)."),
                new("iterations", "Iterations", "number", 5, 1, 20, 1, Group: "SLIC",
                    Description: "SLIC refinement passes. 5 is the OpenCV default; more changes little and costs linearly."),
                new("enforceConnectivity", "Enforce Connectivity", "boolean", true, Group: "SLIC",
                    Description: "Merges tiny disconnected label fragments after refinement, so every emitted region is a real connected component. Turn it off only when you want the raw label map."),
                new("maxPixels", "Max Pixels", "number", 20000000, 1, 200000000, 1000, Unit: "px", Group: "Limits",
                    Description: "Reject images above this pixel count before SLIC buffers are allocated. Only 8-bit images with 1, 3 or 4 channels are accepted."),
            ],
            "SLIC/SLICO superpixel segmentation: each superpixel comes out as one Region component, plus the raw label map and the boundary mask. Wire: image -> region/count, then region.filter / region.properties / region.toDetections. This is the texture pre-segmentation that MSER (unstable-region detection) cannot give; image.partitionDynamic is a regular grid and ignores gray values entirely. Region components follow 8-connectivity and the label order, so two runs produce the same component order. algorithmBackend=opencv.", "builtin",
            new VisionToolCapabilities(EmitsOverlay: false), Actions: []),

        new("contour.matchXld", "Contour Shape Match", "Matching",
            [Exec, new("contours", VisionDataType.Contour), new("templateContours", VisionDataType.Contour, Required: false), new("modelJson", VisionDataType.String, Required: false)],
            [new("found", VisionDataType.Boolean), new("score", VisionDataType.Double),
             new("scoreThreshold", VisionDataType.Double, Required: false), new("confidence", VisionDataType.Double, Required: false),
             new("ambiguity", VisionDataType.Double, Required: false), new("candidateCount", VisionDataType.Integer, Required: false),
             new("bestScore", VisionDataType.Double, Required: false), new("secondBestScore", VisionDataType.Double, Required: false),
             new("scoreMargin", VisionDataType.Double, Required: false), new("ambiguityScore", VisionDataType.Double, Required: false),
             new("isUnique", VisionDataType.Boolean, Required: false),
             new("position", VisionDataType.Point2D, Required: false), new("angle", VisionDataType.Double, Required: false),
             new("inlierCount", VisionDataType.Integer, Required: false), new("overlap", VisionDataType.Double, Required: false),
             new("occlusionRatio", VisionDataType.Double, Required: false), new("algorithmBackend", VisionDataType.String, Required: false),
             new("reason", VisionDataType.String, Required: false), new("candidatesJson", VisionDataType.String, Required: false),
             new("coordinateFrame", VisionDataType.String, Required: false), new("unit", VisionDataType.String, Required: false),
             new("diagnosticsJson", VisionDataType.String, Required: false),
             new("rotationDeg", VisionDataType.Double),
             new("scale", VisionDataType.Double), new("center", VisionDataType.Point2D),
             new("sampleCount", VisionDataType.Integer),
             new("contourPointCount", VisionDataType.Integer, Required: false),
             new("matchedPointCount", VisionDataType.Integer, Required: false),
             new("validPointRatio", VisionDataType.Double, Required: false),
             new("contourCoverage", VisionDataType.Double, Required: false),
             new("occludedPointRatio", VisionDataType.Double, Required: false),
             new("edgePolarity", VisionDataType.String, Required: false),
             new("subpixelQuality", VisionDataType.Double, Required: false),
             new("modelJson", VisionDataType.String, Required: false),
             new("modelVersion", VisionDataType.String, Required: false),
             new("modelSchema", VisionDataType.String, Required: false),
             new("modelBackend", VisionDataType.String, Required: false),
             new("modelSource", VisionDataType.String, Required: false),
             new("modelInfoJson", VisionDataType.String, Required: false),
             new("backendInfo", VisionDataType.String, Required: false),
             Diagnostics, Next],
            [
                Index,
                new("templateIndex", "Template Contour Index", "number", 0, 0, 1999, 1,
                    Description: "Which contour in templateContours is the model (0-based)."),
                new("operation", "Operation", "select", "match", Options:
                [
                    new("Match scene contour", "match"),
                    new("Create contour model only", "createModel")
                ], Group: "Model", Description: "match runs runtime matching (inline templateContours or a loaded modelJson). createModel only consumes templateContours and emits a versioned modelJson for later runtime matching."),
                new("modelVersion", "Model Version", "text", "1.0", Group: "Model",
                    Description: "Model version tag stamped into modelJson by operation=createModel. At runtime a loaded modelJson must have the same version, otherwise found=false with reason=model-version-mismatch."),
                new("smoothIterations", "Smoothing Iterations", "number", 0, 0, 20, 1, Group: "Contour",
                    Description: "Cyclic moving-average smoothing passes applied to contour points before arc-length resampling. 0 disables smoothing. Stored in the model and reused for scene contours when a modelJson is loaded."),
                new("resampleStepPx", "Resample Step", "number", 1, 0.1, 20, 0.1, Unit: "px", Group: "Contour",
                    Description: "Arc-length resampling step for contour points before signature creation. Smaller steps resolve finer geometry at higher cost; stored in the model and reused for scene contours when a modelJson is loaded."),
                new("polarityMode", "Edge Polarity", "select", "any", Options:
                [
                    new("Any polarity", "any"),
                    new("Positive winding", "positive"),
                    new("Negative winding", "negative")
                ], Group: "Matching", Description: "Contour winding orientation filter (signed area sign in image coordinates). any ignores orientation; positive requires both model/template and scene contours to have positive signed area; negative requires negative. Mismatch returns found=false with reason=polarity-mismatch."),
                new("partialMatch", "Partial Match", "boolean", false, Group: "Robustness",
                    Description: "Enables occlusion/partial-contour matching. Search clips per-sample radius residuals at inlierTolerance and score = contourCoverage * (1 - inlierRms). When false the legacy score 1 - rms over all samples is used while contourCoverage/occludedPointRatio are still reported."),
                new("inlierTolerance", "Inlier Tolerance", "number", 0.1, 0.001, 1, 0.005, Group: "Robustness",
                    Description: "Maximum normalized radius residual for a signature sample to count as covered/inlier. Drives contourCoverage, occludedPointRatio and partialMatch scoring."),
                new("maxOcclusionRatio", "Max Occlusion Ratio", "number", 1, 0, 1, 0.01, Group: "Robustness",
                    Description: "Reject a match when occludedPointRatio (= 1 - contourCoverage) exceeds this value. 1 disables rejection; rejected matches return found=false with reason=max-occlusion-ratio."),
                new("minSubpixelQuality", "Minimum Subpixel Quality", "number", 0, 0, 1, 0.01, Group: "Quality",
                    Description: "Minimum contour subpixel quality (validPointRatio * smoothness from resampled turning angles). 0 disables rejection; below-threshold scenes return found=false with reason=subpixel-quality-below-threshold."),
                new("samples", "Signature Samples", "number", 256, 64, 2048, 32, Group: "Matching",
                    Description: "Points sampled around each contour for the radius signature. Higher resolves finer shape detail and costs linearly; 256 is enough for a polygon with tens of vertices."),
                new("minScore", "Minimum Score", "number", .7, 0, 1, .01, Group: "Limits",
                    Description: "Score floor for found. The score is 1 minus the RMS difference of the normalised radius signatures, so 0.9 means the shapes agree within about 10% of the mean radius."),
                new("allowRotation", "Allow Rotation", "boolean", true, Group: "Matching",
                    Description: "Search cyclic signature shifts inside the configured angle window. Turn it off when the part orientation is already known, which makes the match stricter and faster."),
                new("angleStartDeg", "Search Angle Start", "number", -180, -180, 180, 1, Group: "Matching",
                    Description: "Inclusive start of the rotation search window in degrees. The actual discrete search range is reported in diagnostics."),
                new("angleEndDeg", "Search Angle End", "number", 180, -180, 180, 1, Group: "Matching",
                    Description: "Inclusive end of the rotation search window in degrees. Keep the window narrow for rotationally symmetric parts."),
                new("angleStepDeg", "Search Angle Step", "number", 1.40625, 0.001, 360, 0.001, Group: "Matching",
                    Description: "Maximum angular step in degrees. The implementation snaps it to the signature sample grid and reports the actual step."),
                new("scaleMinPercent", "Minimum Scale (%)", "number", 0, 0, 1000, 1, Unit: "%", Group: "Limits",
                    Description: "Lower accepted scale bound relative to the template contour (%). 0 disables the bound; an out-of-range match returns found=false with reason=scale-out-of-range."),
                new("scaleMaxPercent", "Maximum Scale (%)", "number", 0, 0, 1000, 1, Unit: "%", Group: "Limits",
                    Description: "Upper accepted scale bound relative to the template contour (%). 0 disables the bound; must be >= Minimum Scale when both are enabled."),
                new("coordinateFrame", "Coordinate Frame Name", "text", "CurrentImage", Group: "Output",
                    Description: "Frame name propagated to coordinateFrame output and diagnosticsJson. Contour coordinates themselves are not transformed."),
                new("timeoutMs", "Timeout (ms)", "number", 0, 0, 3600000, 100, Unit: "ms", Group: "Limits",
                    Description: "Wall-clock deadline for one match call. 0 disables the explicit timeout; when exceeded the node returns found=false with reason=timeout instead of failing the run."),
                new("computeBudgetMs", "Compute Budget (ms)", "number", 0, 0, 3600000, 100, Unit: "ms", Group: "Limits",
                    Description: "Compute-time budget for one match call. 0 disables it; when exceeded the node returns found=false with reason=compute-budget-exceeded. When both budgets are set the smaller one wins."),
            ],
            "Shape matching on contours: both the scene and the template are resampled by arc length (optional cyclic smoothing and resampleStepPx), reduced to a centroid-radius signature normalised by mean radius, then correlated over cyclic shifts. Supports separated model creation (operation=createModel -> modelJson, runtime modelJson input, modelVersion/schema checks), edge polarity (contour winding), angle/scale ranges, occlusion/partial matching (partialMatch, inlierTolerance, maxOcclusionRatio) and subpixel contour quality checks. Outputs score, rotationDeg, scale, contourPointCount, matchedPointCount, validPointRatio, contourCoverage, occludedPointRatio, edgePolarity, subpixelQuality, modelInfoJson and backendInfo. The current backend is platform-independent managed C# (radius-signature-contour-v1) so thresholds behave identically on Windows and Linux; backendInfo reports xldAvailable=false and crossPlatformConsistent=true. Reflection is not distinguished from rotation. Units: pixels for center, degrees for rotation.", "builtin",
            new VisionToolCapabilities(EmitsOverlay: true), Actions: [])
    ];
}
