using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

/// <summary>Catalog entries for the OpenCV 5 colour/denoise/stitch/ArUco nodes (2026-10-27).</summary>
internal static class OpenCvExtraCatalog
{
    private static readonly PortDescriptor Exec = new("exec", VisionDataType.Control);
    private static readonly PortDescriptor Next = new("next", VisionDataType.Control);
    private static readonly PortDescriptor Image = new("image", VisionDataType.Image);
    private static readonly PortDescriptor Roi = new("roi", VisionDataType.Roi, Required: false);

    internal static readonly IReadOnlyList<NodeCatalogItem> Items =
    [
        new("color.classify", "Color Cluster / Classify", "Recognition", [Exec, Image, Roi],
            [
                new("image", VisionDataType.Image), new("found", VisionDataType.Boolean),
                new("count", VisionDataType.Integer), new("classCounts", VisionDataType.String),
                new("dominantClass", VisionDataType.Integer), new("unmatchedPixels", VisionDataType.Integer),
                new("unmatchedRatio", VisionDataType.Double), new("unmatchedThresholdExceeded", VisionDataType.Boolean),
                new("diagnostics", VisionDataType.String), Next
            ],
            [
                new("mode", "Color Mode", "select", "cluster", Group: "Mode", Options:
                [
                    new("K-means clustering", "cluster"),
                    new("Reference colors", "reference")
                ], Description: "cluster learns the dominant colours in the ROI; reference assigns every pixel to the nearest configured colour within its tolerance."),
                new("colorSpace", "Color Space", "select", "lab", Group: "Mode", Options:
                [
                    new("CIELAB (L*, a*, b*)", "lab"),
                    new("RGB (0-255)", "rgb")
                ], Description: "Working space for distances and cluster centres. Lab is perceptual, so a fixed tolerance behaves more evenly across colours; RGB is easier to copy from a colour picker."),
                new("clusterCount", "Cluster Count", "number", 4, 2, 32, 1, Group: "Clustering",
                    VisibleWhen: new("mode", ["cluster"]), Description: "Number of K-means clusters (2..32). Output labels use 1..N; 0 stays background."),
                new("sampleStride", "Sample Stride", "number", 2, 1, 32, 1, Group: "Clustering",
                    VisibleWhen: new("mode", ["cluster"]), Description: "K-means sees every Nth pixel in X and Y. 1 uses every pixel; larger values lower fit cost without changing the final per-pixel label assignment."),
                new("maxSamples", "Maximum Samples", "number", 1000000, 1000, 4000000, 1000, Group: "Clustering",
                    VisibleWhen: new("mode", ["cluster"]), Description: "Hard cap on sampled pixels. Exceeding it fails instead of silently truncating the colour distribution; raise it or increase Sample Stride."),
                new("referenceColorsJson", "Reference Colors JSON", "textarea",
                    """[{"name":"red","r":255,"g":0,"b":0,"tolerance":30},{"name":"green","r":0,"g":255,"b":0,"tolerance":30}]""",
                    Group: "Reference", VisibleWhen: new("mode", ["reference"]),
                    Description: "JSON array of reference colours. In lab mode provide {name,l,a,b,tolerance}; in rgb mode provide {name,r,g,b,tolerance}. Tolerance is the maximum distance in the selected space; omitted values use Default Tolerance."),
                new("defaultTolerance", "Default Tolerance", "number", 30, 0, 500, 0.1, Group: "Reference",
                    VisibleWhen: new("mode", ["reference"]), Description: "Tolerance used when a reference entry omits its own tolerance. Lab values are Delta E 76 distances; RGB values are Euclidean distances in 0..255."),
                new("maxUnmatchedRatio", "Maximum Unmatched Ratio", "number", 0.5, 0, 1, 0.01, Group: "Reference",
                    VisibleWhen: new("mode", ["reference"]), Description: "Reference mode fails found=false when the fraction of ROI pixels outside every tolerance exceeds this value. Unknown colors remain label 0 and are never assigned to the dominant class."),
            ],
            "Cluster or classify colours in an 8-bit 1/3/4-channel image. cluster runs deterministic K-means on ROI pixels and emits a 1..N label map, class counts and dominant class; reference assigns pixels to configured colours within their tolerance and marks the rest as 0. Output image is a single-channel label map. Use ROI to exclude background. Failures: non-8-bit image, too few samples, empty reference list, duplicate names or invalid tolerances. algorithmBackend=opencv.",
            // 执行模式由 NodeExecutionModeCatalog 归类为 Pipeline（2026-12-18 纯计算迁移，原 2026-10-27 显式 WorkflowCore 声明随迁移移除）。
            "builtin", new VisionToolCapabilities(SupportsRoi: true, EmitsOverlay: false, Deterministic: true),
            Actions: [], Frames: [new(NodeImageFramePolicy.PreserveInput)], RoiImageBindings: [new("roi", "image")]),

        new("image.denoise", "Non-Local Means Denoise", "Preprocess", [Exec, Image, Roi, new("frameSet", VisionDataType.FrameSet, Required: false)],
            [
                new("image", VisionDataType.Image), new("width", VisionDataType.Integer),
                new("height", VisionDataType.Integer), new("channels", VisionDataType.Integer),
                new("noiseBefore", VisionDataType.Double), new("noiseAfter", VisionDataType.Double),
                new("noiseDelta", VisionDataType.Double, Required: false),
                new("noiseReduction", VisionDataType.Double), new("edgeRetention", VisionDataType.Double),
                new("edgeShiftPx", VisionDataType.Double, Required: false),
                new("maxEdgeShiftPx", VisionDataType.Double, Required: false),
                new("detailLoss", VisionDataType.Double),
                new("algorithm", VisionDataType.String, Required: false),
                new("priority", VisionDataType.String, Required: false),
                new("effectiveBitDepth", VisionDataType.Integer, Required: false),
                new("diagnostics", VisionDataType.String), Next,
                new("roiMask", VisionDataType.Image, Required: false),
            ],
            [
                new("algorithm", "Algorithm", "select", "nlm", Group: "Denoising", Options:
                [
                    new("Native High-Bit-Depth NLM (weak defects)", "nlm"),
                    new("8-bit Residual NLM (fast compatibility)", "residualNlm"),
                    new("Guided Filter (edge-preserving)", "guided"),
                    new("Bilateral Filter (smooth regions)", "bilateral"),
                    new("Anisotropic Diffusion (low-contrast structure)", "anisotropic"),
                    new("Wavelet SWT (high-frequency noise)", "wavelet"),
                    new("Temporal Multi-Frame (static objects)", "temporal"),
                    new("Depth-Aware Filter (depth maps / point clouds)", "depthAware")
                ], Description: "Denoising algorithm. Native high-bit-depth algorithms operate in CV_32F without 8-bit quantization; residualNlm keeps the fast 8-bit residual compatibility path."),
                new("priority", "Priority", "select", "auto", Group: "Denoising", Options:
                [
                    new("Auto (precision for 16-bit, speed for 8-bit)", "auto"),
                    new("Precision Priority (native full bit-depth)", "precision"),
                    new("Speed Priority (fast / residual mode)", "speed")
                ], Description: "Balances full high-bit-depth precision against throughput."),
                new("inputBitDepth", "Input Bit Depth", "select", "auto", Group: "Denoising", Options:
                [
                    new("Auto (16-bit full range)", "auto"),
                    new("8-bit", "8"),
                    new("10-bit", "10"),
                    new("12-bit", "12"),
                    new("14-bit", "14"),
                    new("16-bit", "16")
                ], Description: "Effective bit depth for 16-bit unsigned inputs (10/12/14/16-bit). Output preserves the original container bit depth."),
                new("mode", "Denoise Mode", "select", "auto", Group: "Denoising", Options:
                [
                    new("Automatic (by channels)", "auto"),
                    new("Grayscale", "gray"),
                    new("Color (BGR)", "color")
                ], Description: "auto chooses grayscale for 1-channel input and colour for 3-channel input; gray and color require the matching channel count."),
                new("h", "Luminance Strength", "number", 3, 0, 100, 0.5, Group: "Denoising",
                    Description: "Luminance noise strength. Higher values remove more noise but also flatten fine texture; 3..10 is the usual range and 0 disables the filter."),
                new("hColor", "Color Strength", "number", 3, 0, 100, 0.5, Group: "Denoising",
                    VisibleWhen: new("mode", ["auto", "color"]), Description: "Colour-channel noise strength, used only when the effective mode is colour."),
                new("templateWindowSize", "Template Window Size", "number", 7, 3, 99, 2, Group: "Neighborhood",
                    Description: "Odd patch size used for similarity. 7 is the OpenCV default; larger patches are slower and smooth more."),
                new("searchWindowSize", "Search Window Size", "number", 21, 3, 255, 2, Group: "Neighborhood",
                    Description: "Odd search window for similar patches. 21 is the OpenCV default; larger windows cost more time."),
                new("strengthMode", "Strength Mode", "select", "fixed", Group: "Advanced",
                    Options: [new("Fixed (use h/hColor)", "fixed"), new("Auto (estimate from noise)", "auto")],
                    Description: "fixed uses the configured h/hColor; auto derives safe strengths from the estimated input noise sigma.")
                { Advanced = true },
                new("maxTimeMs", "Max Time Budget (ms, 0=off)", "number", 0, 0, 60000, 10, Unit: "ms", Group: "Advanced",
                    Description: "Optional processing time budget in milliseconds; 0 disables. Exceeding it fails deterministically with timeBudgetExceeded.")
                { Advanced = true },
                new("maxDetailLoss", "Max Detail Loss (0=off)", "number", 0, 0, 1, 0.05, Group: "Advanced",
                    Description: "Maximum allowed detail loss (1 - edgeRetention) before defect-protection policy triggers; 0 disables.")
                { Advanced = true },
                new("defectProtectionPolicy", "Defect Protection Policy", "select", "warn", Group: "Advanced",
                    Options: [new("Warn only", "warn"), new("Fail on excess loss", "fail")],
                    Description: "Action when detailLoss exceeds maxDetailLoss or strong smoothing risks erasing small defects.")
                { Advanced = true },
                new("maxPixels", "Max Pixels", "number", 64000000, 1000, 500000000, 1000000, Unit: "px", Group: "Limits",
                    Description: "Input pixel budget checked before denoising. With a ROI only the selection plus a search-window halo is denoised, so a small defect region stays fast on a large frame."),
                new("reportQualityDelta", "Report Quality Delta", "boolean", false, Group: "Diagnostics",
                    Description: "When on, records before/after brightness, contrast, sharpness, noise sigma and saturation delta. Costs roughly two qualityMetrics runs, so keep it off in production loops."),
            ],
            "Fast non-local means denoising for 8-bit or 16-bit 1/3-channel images with fixed/auto strength, template/search windows, time budget, defect-loss protection, and noiseReduction/edgeRetention/detailLoss metrics. algorithmBackend=opencv.",
            // 执行模式由 NodeExecutionModeCatalog 归类为 Pipeline（2026-12-18 纯计算迁移，原 2026-10-27 显式 WorkflowCore 声明随迁移移除）。
            "builtin", new VisionToolCapabilities(SupportsRoi: true, EmitsOverlay: false, Deterministic: true),
            Actions: [], Frames: [new(NodeImageFramePolicy.PreserveInput)], RoiImageBindings: [new("roi", "image")]),

        new("image.stitch", "Image Stitch", "Preprocess",
            [Exec,
                new("image1", VisionDataType.Image, Required: false) { RequiredWhen = new("sourceMode", ["images"]) },
                new("image2", VisionDataType.Image, Required: false) { RequiredWhen = new("sourceMode", ["images"]) },
                new("image3", VisionDataType.Image, Required: false), new("image4", VisionDataType.Image, Required: false),
                new("image5", VisionDataType.Image, Required: false), new("image6", VisionDataType.Image, Required: false),
                new("image7", VisionDataType.Image, Required: false), new("image8", VisionDataType.Image, Required: false),
                new("frameSet", VisionDataType.FrameSet, Required: false) { RequiredWhen = new("sourceMode", ["frameSet"]) }],
            [
                new("image", VisionDataType.Image), new("width", VisionDataType.Integer),
                new("height", VisionDataType.Integer), new("inputCount", VisionDataType.Integer),
                new("found", VisionDataType.Boolean), new("inputContractsJson", VisionDataType.String),
                new("cameraOrderJson", VisionDataType.String), new("pairDiagnosticsJson", VisionDataType.String),
                new("stitchMatricesJson", VisionDataType.String), new("overlapRegionsJson", VisionDataType.String),
                new("seamLinesJson", VisionDataType.String), new("stitchError", VisionDataType.Double),
                new("overlapMask", VisionDataType.Image, Required: false),
                new("seamMask", VisionDataType.Image, Required: false),
                new("timestampSkewUs", VisionDataType.Double, Required: false),
                new("diagnostics", VisionDataType.String), Next
            ],
            [
                new("sourceMode", "Input Source", "select", "images", Group: "Stitching", Options:
                [
                    new("Image ports (image1..image8)", "images"),
                    new("Synchronized FrameSet", "frameSet")
                ], Description: "images reads image1..image8. frameSet reads a camera.syncCapture FrameSet; use Camera Order to set the stitching order because panorama quality depends on it. The two sources are mutually exclusive."),
                new("cameraOrder", "Camera Order", "text", "", Group: "Stitching", VisibleWhen: new("sourceMode", ["frameSet"]),
                    Description: "Comma-separated camera ids in stitching order (left to right). Empty sorts by camera id. Every id must exist in the FrameSet; unknown ids fail before stitching."),
                new("mode", "Stitch Mode", "select", "panorama", Group: "Stitching", Options:
                [
                    new("Panorama", "panorama"),
                    new("Document scans", "scans")
                ], Description: "Panorama handles arbitrary overlapping views; Document scans assumes ordered, mostly translation-only scans and is usually more stable for conveyor/line-scan images."),
                new("registrationMode", "Registration Mode", "select", "feature", Group: "Stitching", Options:
                [
                    new("Feature Matching (OpenCV Stitcher)", "feature"),
                    new("Known Extrinsics (Homography JSON)", "extrinsics")
                ], Description: "feature uses automatic keypoint matching and bundle adjustment; extrinsics warps inputs using known 3x3 homographies from extrinsicsJson.") { Advanced = true },
                new("extrinsicsJson", "Extrinsics Homographies (JSON)", "text", "", Group: "Stitching",
                    Description: "JSON array of 3x3 homography matrices for extrinsics mode (one per input, or N-1 for image2..N).") { Advanced = true },
                new("exposureCompensation", "Exposure & Color Compensation", "select", "gain", Group: "Stitching", Options:
                [
                    new("None", "none"),
                    new("Luminance Gain", "gain"),
                    new("Per-Channel Color Gain", "channels")
                ], Description: "Compensates brightness and per-channel color differences across overlapping regions.") { Advanced = true },
                new("enableTiling", "Enable Large-Image Tiling", "boolean", false, Group: "Stitching",
                    Description: "Processes large extrinsics canvases in bounded tiles to cap peak intermediate memory.") { Advanced = true },
                new("tileSize", "Tile Size (px)", "number", 2048, 256, 8192, 256, Unit: "px", Group: "Stitching",
                    Description: "Tile width and height in pixels when tiling is enabled.") { Advanced = true },
                new("timestampPolicy", "Timestamp Check Policy", "select", "ignore", Group: "Diagnostics", Options:
                [
                    new("Ignore", "ignore"),
                    new("Warn in Diagnostics", "warn"),
                    new("Fail on Skew Exceeded", "fail")
                ], Description: "Controls multi-camera timestamp skew validation for FrameSet inputs.") { Advanced = true },
                new("maxTimestampSkewUs", "Max Timestamp Skew (us)", "number", 0, 0, 1000000000, 100, Unit: "us", Group: "Diagnostics",
                    Description: "Maximum allowed FrameSet trigger skew in microseconds (0 uses FrameSet.WithinTolerance only).") { Advanced = true },
                new("minOverlapRatio", "Min Overlap Ratio", "number", 0.05, 0, 1, 0.01, Group: "Diagnostics",
                    Description: "Emits a low-overlap diagnostic warning when any adjacent pair falls below this ratio.") { Advanced = true },
                new("maxStitchError", "Max Stitch Error (RMSE)", "number", 50, 0, 255, 1, Group: "Diagnostics",
                    Description: "Emits a mismatch diagnostic warning when overlap photometric RMSE exceeds this threshold.") { Advanced = true },
                new("maxInputPixels", "Maximum Input Pixels", "number", 64000000, 1, 500000000, 1000000, Group: "Stitching",
                    Description: "Total pixel budget across all connected inputs. Exceeding it fails before cloning or stitching, so a mistaken full-resolution batch cannot exhaust memory."),
                new("maxOutputPixels", "Maximum Panorama Pixels", "number", 64000000, 1000, 500000000, 1000000, Group: "Stitching",
                    Description: "Panorama budget checked after stitching and before publishing. Pathological geometry can produce an enormous canvas from modest inputs."),
                new("maxPairRetries", "Maximum Pair Diagnostics", "number", 8, 0, 64, 1, Group: "Diagnostics",
                    Description: "When the full stitch fails, at most this many adjacent pairs are re-stitched for diagnostics. Capping prevents the failure path from costing minutes."),
                new("pairDiagnosticBudgetMs", "Pair Diagnostic Budget (ms, 0=off)", "number", 2000, 0, 60000, 100, Group: "Diagnostics",
                    Description: "Wall-clock budget for the pair diagnostic retries. Remaining pairs are reported as skipped instead of silently dropping the failure detail."),
            
                new("cameraOrderMode", "Camera Order Mode", "text", "all", Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("portPolicy", "Port Policy", "text", "reject", Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),],
            "Stitch 2..8 overlapping 8-bit images into one panorama via feature matching or known extrinsics. Outputs stitch matrices, overlap regions/mask, seam lines/mask, stitch error, and low-overlap/mismatch diagnostics, with optional exposure/color compensation, large-image tiling, and FrameSet timestamp skew checks. algorithmBackend=opencv.",
            // 执行模式由 NodeExecutionModeCatalog 归类为 Pipeline（2026-12-18 纯计算迁移，原 2026-10-27 显式 WorkflowCore 声明随迁移移除）。
            // Deterministic=false 保持：pairDiagnosticBudgetMs 依赖墙钟决定诊断对内容，不进 flow.try 自动重试。
            "builtin", new VisionToolCapabilities(SupportsRoi: false, EmitsOverlay: false, Deterministic: false, SupportsParallel: false),
            Actions: [], Frames: [new(NodeImageFramePolicy.NewSpatialFrame, InputPort: "image1", FrameLabel: "stitched frame")]),

        new("recognition.aruco", "ArUco Marker", "Recognition", [Exec, Image, new("calibrationJson", VisionDataType.String, Required: false)],
            [
                new("found", VisionDataType.Boolean), new("count", VisionDataType.Integer),
                new("markerIds", VisionDataType.String), new("detections", VisionDataType.DetectionList),
                new("corners", VisionDataType.String), new("poses", VisionDataType.String, Required: false),
                new("pose", VisionDataType.Transform3D, Required: false), new("poseAvailable", VisionDataType.Boolean),
                new("duplicateMarkerIds", VisionDataType.String),
                new("rejectedCount", VisionDataType.Integer), new("rejectedReasonsJson", VisionDataType.String), new("overlay", VisionDataType.Image, Required: false),
                new("diagnostics", VisionDataType.String), Next
            
                ,new("poseFailureReasons", VisionDataType.String, Required: false),
                new("poseFailures", VisionDataType.Integer, Required: false),],
            [
                new("dictionary", "ArUco Dictionary", "select", "Dict4X4_50", Group: "Dictionary", Options:
                [
                    new("4x4, 50 markers", "Dict4X4_50"),
                    new("5x5, 100 markers", "Dict5X5_100"),
                    new("6x6, 250 markers", "Dict6X6_250"),
                    new("7x7, 50 markers", "Dict7X7_50"),
                    new("ArUco original", "DictArucoOriginal"),
                    new("AprilTag 36h10", "DictAprilTag_36h10"),
                    new("AprilTag 36h11", "DictAprilTag_36h11")
                ], Description: "Marker family used at the station. The dictionary must match the printed/engraved markers; a mismatch produces no IDs rather than wrong IDs."),
                new("maxMarkers", "Maximum Markers", "number", 100, 1, 1000, 1, Group: "Dictionary",
                    Description: "Hard cap on detected markers. Exceeding it fails instead of silently dropping markers."),
                new("cornerRefinement", "Corner Refinement", "select", "none", Group: "Detection", Options:
                [
                    new("None", "none"),
                    new("Subpixel", "subpix"),
                    new("Contour", "contour")
                ], Description: "Optional subpixel corner refinement. Subpixel improves pose stability on clean markers; contour can recover blurred edges at extra cost."),
                new("adaptiveThreshWinSizeMin", "Adaptive Threshold Min Window", "number", 3, 3, 101, 2, Group: "Detection",
                    Description: "Smallest adaptive-threshold window. Windows are compared from min to max in steps; keep min small for small markers."),
                new("adaptiveThreshWinSizeMax", "Adaptive Threshold Max Window", "number", 23, 3, 201, 2, Group: "Detection",
                    Description: "Largest adaptive-threshold window. Must be at least the minimum; larger values accept markers with broad lighting gradients."),
                new("adaptiveThreshWinSizeStep", "Adaptive Threshold Window Step", "number", 10, 1, 50, 1, Group: "Detection",
                    Description: "Step between adaptive-threshold windows. Smaller steps are slower but more tolerant of marker size changes."),
                new("adaptiveThreshConstant", "Adaptive Threshold Constant", "number", 7, -100, 100, 0.5, Group: "Detection",
                    Description: "Constant subtracted from the local threshold. Raise it for low-contrast markers; lower it for washed-out backgrounds."),
                new("minMarkerPerimeterRate", "Minimum Marker Perimeter Rate", "number", 0.03, 0, 1, 0.005, Group: "Detection",
                    Description: "Minimum marker perimeter as a fraction of the larger image dimension. Lower it for small markers; raise it to reject noise."),
                new("minDistanceToBorder", "Minimum Distance to Border", "number", 3, 0, 200, 1, Group: "Detection",
                    Description: "Markers closer than this many pixels to the image border are rejected. Keep a quiet zone around the marker."),
                new("errorCorrectionRate", "Error Correction Rate", "number", 0.6, 0, 1, 0.05, Group: "Detection",
                    Description: "Fraction of erroneous bits the decoder may correct. Higher values tolerate damaged markers but increase false IDs."),
                new("markerSize", "Marker Size", "number", 50, 0.001, 1000000, 0.1, Group: "Pose",
                    Description: "Physical marker side length used by solvePnP. Only read when calibrationJson is connected or filled."),
                new("markerSizeUnit", "Marker Size Unit", "select", "mm", Group: "Pose", Options:
                [
                    new("Millimetres", "mm"), new("Centimetres", "cm"), new("Metres", "m"),
                    new("Micrometres", "um"), new("Inches", "in")
                ], Description: "Physical unit of Marker Size and of the emitted 3D transform. Unknown or mixed unit labels are rejected before pose estimation."),
                new("calibrationJson", "Calibration JSON", "textarea", "{}", Group: "Pose",
                    Description: "Optional CameraCalibrationModel JSON from calibration.cameraIntrinsics. Connected calibrationJson takes precedence. Without calibration the node still detects markers but poseAvailable=false; fisheye and telecentric models are rejected for pose.")
                    { OverriddenByPorts = ["calibrationJson"] },
            ],
            "Detect ArUco/AprilTag markers and optionally solve their 3D pose. Outputs marker IDs, typed detections, corner JSON and, when calibrationJson is available, a marker-to-camera Transform3D plus poses JSON. Pose uses a pinhole Brown-Conrady model; fisheye and telecentric models are rejected because their Z interpretation differs. Failures: empty image, unknown dictionary, too many markers, invalid calibration JSON or pose-only parameters. algorithmBackend=opencv.",
            // 执行模式由 NodeExecutionModeCatalog 归类为 Pipeline（2026-12-18 纯计算迁移，原 2026-10-27 显式 WorkflowCore 声明随迁移移除）。
            "builtin", new VisionToolCapabilities(SupportsRoi: false, EmitsOverlay: true, Deterministic: true),
            Actions: [], Frames: [new(NodeImageFramePolicy.PreserveInput)], OutputFrames: [new(NodeOutputFrameSource.ImageInput, OutputPort: "detections", InputPort: "image")]),

        new("match.feature", "Feature Point Match", "Matching",
            [Exec, Image, new("template", VisionDataType.Image, Required: false), new("roi", VisionDataType.Roi, Required: false)],
            [
                new("image", VisionDataType.Image), new("found", VisionDataType.Boolean),
                new("score", VisionDataType.Double), new("scoreThreshold", VisionDataType.Double, Required: false),
                new("confidence", VisionDataType.Double, Required: false), new("ambiguity", VisionDataType.Double, Required: false),
                new("bestScore", VisionDataType.Double, Required: false), new("secondBestScore", VisionDataType.Double, Required: false),
                new("scoreMargin", VisionDataType.Double, Required: false), new("ambiguityScore", VisionDataType.Double, Required: false),
                new("isUnique", VisionDataType.Boolean, Required: false),
                new("candidateCount", VisionDataType.Integer, Required: false), new("position", VisionDataType.Point2D, Required: false),
                new("overlap", VisionDataType.Double, Required: false), new("occlusionRatio", VisionDataType.Double, Required: false),
                new("algorithmBackend", VisionDataType.String, Required: false), new("reason", VisionDataType.String, Required: false),
                new("candidatesJson", VisionDataType.String, Required: false), new("coordinateFrame", VisionDataType.String, Required: false),
                new("unit", VisionDataType.String, Required: false), new("diagnosticsJson", VisionDataType.String, Required: false),
                new("x", VisionDataType.Double, Required: false),
                new("y", VisionDataType.Double, Required: false), new("angle", VisionDataType.Double, Required: false),
                new("scale", VisionDataType.Double, Required: false), new("center", VisionDataType.Point2D, Required: false),
                new("pose", VisionDataType.Pose2D, Required: false), new("matchCount", VisionDataType.Integer),
                new("inlierCount", VisionDataType.Integer), new("inlierRatio", VisionDataType.Double),
                new("candidateMatchCount", VisionDataType.Integer, Required: false),
                new("keypointCount", VisionDataType.Integer, Required: false),
                new("descriptorType", VisionDataType.String, Required: false),
                new("reprojectionError", VisionDataType.Double, Required: false),
                new("repeatability", VisionDataType.Double, Required: false),
                new("repeatedTextureWarning", VisionDataType.Boolean, Required: false),
                new("repeatedTextureReason", VisionDataType.String, Required: false),
                new("lowTexture", VisionDataType.Boolean, Required: false),
                new("lowTextureReason", VisionDataType.String, Required: false),
                new("rotationDeg", VisionDataType.Double, Required: false),
                new("scaleX", VisionDataType.Double, Required: false),
                new("scaleY", VisionDataType.Double, Required: false),
                new("keypointsJson", VisionDataType.String, Required: false),
                new("reprojErrorPx", VisionDataType.Double, Required: false), new("templateKeypoints", VisionDataType.Integer),
                new("sceneKeypoints", VisionDataType.Integer),                 new("transformJson", VisionDataType.String, Required: false),
                new("inlierPoints", VisionDataType.PointList, Required: false), new("detections", VisionDataType.DetectionList, Required: false),
                new("targetCount", VisionDataType.Integer, Required: false), new("targetsJson", VisionDataType.String, Required: false),
                new("diagnostics", VisionDataType.String), Next
            ],
            [
                new("templatePath", "Template File", "text", string.Empty, Group: "Template",
                    Description: "Fallback when the image port is disconnected and the node has no template asset.")
                    { OverriddenByPorts = ["template"] },
                new("templateAssetId", "Template Image Asset", "text", "", Group: "Template",
                    Description: "Use this template image asset when the template port is disconnected.") { OverriddenByPorts = ["template"] },
                new("templateAssetVersion", "Template Image Version", "number", 0, 0, 1000000, 1, Group: "Template",
                    Description: "Select a positive immutable version when using a template image asset. The version and content fingerprint are recorded in transformJson so a refreshed template cannot reuse stale geometry.") { Integer = true, OverriddenByPorts = ["template"] },
                new("templateAssetWidth", "Expected Template Width", "number", 0, 0, 16384, 1, Group: "Template",
                    Description: "Optional pinned width of the selected template. A mismatch fails before feature extraction; 0 disables the check."),
                new("templateAssetHeight", "Expected Template Height", "number", 0, 0, 16384, 1, Group: "Template",
                    Description: "Optional pinned height of the selected template. A mismatch fails before feature extraction; 0 disables the check."),
                new("detector", "Detector", "select", "sift", Group: "Detector", Options:
                [
                    new("SIFT (rotation + scale, float descriptors)", "sift"),
                    new("ORB (fast, binary descriptors)", "orb"),
                    new("AKAZE (nonlinear scale-space, binary descriptors)", "akaze")
                ], Description: "SIFT uses float32 descriptors with L2 norm and tolerates large rotation/scale changes. ORB is fast with binary descriptors (Hamming). AKAZE uses nonlinear scale-space with MLDB binary descriptors (Hamming) and often keeps detail on low-contrast or noisy parts. Descriptor depth/channels are checked before matching; mismatches return found=false with reason=descriptor-type-mismatch."),
                new("maxFeatures", "Maximum Keypoints", "number", 2000, 100, 20000, 100, Group: "Detector",
                    Description: "Upper bound on keypoints kept per image. Higher values help on large images and repeated textures but cost time and memory."),
                new("minFeatures", "Minimum Keypoints", "number", 0, 0, 20000, 1, Group: "Detector",
                    Description: "Lower bound on keypoints required in each image (0 disables). When scene or template keypoints fall below it the node returns found=false with reason=low-texture:too-few-keypoints, lowTexture=true and a lowTextureReason such as scene-keypoints-below-min.") { Integer = true },
                new("contrastThreshold", "Contrast Threshold", "number", 0.04, 0.001, 1, 0.001, Group: "Detector",
                    VisibleWhen: new("detector", ["sift", "akaze"]),
                    Description: "SIFT contrast gate (lower it to 0.01 for low-contrast parts, raise it to 0.08 to drop noise keypoints). AKAZE scales it to its response threshold (contrastThreshold * 0.025, clamped 0.0001..0.1). ORB ignores this value."),
                new("pyramidLevels", "Pyramid Levels (0=auto)", "number", 0, 0, 8, 1, Group: "Detector",
                    Description: "0 keeps the OpenCV detector defaults (ORB 8 levels, SIFT 3 octave layers, AKAZE 4 octaves). 1-8 overrides the detector scale pyramid: ORB nlevels, SIFT nOctaveLayers or AKAZE nOctaves (clamped 1..8)."),
                new("minScore", "Minimum Score", "number", 0, 0, 1, 0.01, Group: "Gates",
                    Description: "Additional acceptance gate on score (= RANSAC inlier ratio). 0 disables it; otherwise the effective threshold is max(minInlierRatio, minScore). Failures return found=false with reason=score-below-threshold."),
                new("matchRatio", "Lowe Ratio", "number", 0.75, 0, 0.95, 0.01, Group: "Matching",
                    Description: "Nearest-neighbour ratio test: a match is kept only when its distance is below ratio times the second-best distance. 0 disables the test; lower values keep fewer but cleaner matches."),
                new("crossCheck", "Cross Check", "boolean", false, Group: "Matching",
                    Description: "When enabled, keeps only matches whose reverse nearest-neighbour search (template→scene) points back to the same scene keypoint, reducing one-way mismatches before RANSAC. candidateMatchCount reports matches after ratio test and cross-check."),
                new("ransacMaxIterations", "RANSAC Max Iterations", "number", 2000, 100, 20000, 100, Group: "Matching",
                    Description: "Maximum RANSAC iterations for similarity/affine/homography transform estimation.") { Integer = true },
                new("ransacConfidence", "RANSAC Confidence", "number", 0.99, 0.5, 0.9999, 0.001, Group: "Matching",
                    Description: "RANSAC confidence used by the robust transform estimators."),
                new("transformType", "Transform Type", "select", "similarity", Group: "Matching", Options:
                [
                    new("Similarity (rotation + uniform scale)", "similarity"),
                    new("Affine (adds anisotropic scale and shear)", "affine"),
                    new("Homography (planar perspective)", "homography")
                ], Description: "Similarity needs the fewest inliers and is the most stable for pick-and-place. Affine handles stretched parts; homography handles oblique views but amplifies noise."),
                new("ransacReprojThresholdPx", "RANSAC Reprojection Threshold", "number", 3, 0.1, 50, 0.1, Unit: "px", Group: "Matching",
                    Description: "A correspondence within this distance of the model counts as an inlier. Keep it near the expected keypoint localisation error (2-4 px typical)."),
                new("minMatches", "Minimum Matches", "number", 8, 3, 500, 1, Group: "Gates",
                    Description: "Minimum ratio-test matches required before RANSAC runs. Below it the node returns found=false with reason=ratio-test-failed."),
                new("minInliers", "Minimum Inliers", "number", 6, 3, 500, 1, Group: "Gates",
                    Description: "Minimum RANSAC inliers for a valid result. Too low a value lets accidental alignments pass; 6-10 is typical for textured parts."),
                new("minInlierRatio", "Minimum Inlier Ratio", "number", 0.2, 0, 1, 0.01, Group: "Gates",
                    Description: "Minimum inliers/matches. Low ratios mean the matches disagreed, which usually indicates a repeated texture rather than a real target."),
                new("maxReprojErrorPx", "Maximum Reprojection RMS", "number", 5, 0, 100, 0.1, Unit: "px", Group: "Gates",
                    Description: "Combined acceptance gate with minInlierRatio and minInliers. 0 disables only the RMS check; failures are reported as ransac-unreliable with the measured RMS."),
                new("angleRangeDeg", "Angle Range (±deg)", "number", 180, 0, 180, 1, Unit: "deg", Group: "Gates",
                    Description: "Reject results whose rotation exceeds this half-width. 180 disables the gate."),
                new("scaleMinPercent", "Minimum Scale", "number", 50, 10, 400, 1, Unit: "%", Group: "Gates",
                    Description: "Lower accepted scale bound relative to the template. Results below it return found=false with reason=scale-out-of-range."),
                new("scaleMaxPercent", "Maximum Scale", "number", 200, 10, 400, 1, Unit: "%", Group: "Gates",
                    Description: "Upper accepted scale bound relative to the template. Must be at least Minimum Scale."),
                new("maxTargets", "Max Targets", "number", 1, 1, 20, 1, Group: "Matching",
                    Description: "1 keeps the single-target behaviour. Above 1 a multi-hypothesis RANSAC loop extracts further consistent transforms after removing each target's inliers from the match pool. Targets are ordered by inlier count; x/y/pose/transformJson always describe the best target and targetsJson lists them all. For dense repeated textures or dozens of instances prefer match.shape.") { Integer = true },
                new("duplicateOverlapThreshold", "Duplicate Box IoU Threshold (0=off)", "number", 0, 0, 1, 0.01, Group: "Matching",
                    Description: "Post-RANSAC target NMS on axis-aligned boxes. Targets are ordered by inlier count; a later target whose box IoU with an accepted target exceeds this value is dropped and counted in nmsSuppressedCount. 0 disables NMS and preserves prior multi-target behaviour."),
                new("timeoutMs", "Timeout (ms)", "number", 0, 0, 3600000, 100, Unit: "ms", Group: "Limits",
                    Description: "Wall-clock deadline for one match call. 0 disables the explicit timeout; when exceeded the node returns found=false with reason=timeout instead of failing the run."),
                new("computeBudgetMs", "Compute Budget (ms)", "number", 0, 0, 3600000, 100, Unit: "ms", Group: "Limits",
                    Description: "Compute-time budget for one match call. 0 disables it; when exceeded the node returns found=false with reason=compute-budget-exceeded. When both budgets are set the smaller one wins."),
            ],
            "Descriptor-based alignment for the cases gray-edge shape match cannot hold: large rotation, noticeable scale change, weak edges with rich texture, or partial occlusion. Selects SIFT (float32-L2), ORB or AKAZE (binary-Hamming), validates descriptor depth/channels, matches with KNN + Lowe ratio test + optional cross-check, then RANSAC estimates the template-pixel to scene-pixel transform with configurable iterations/confidence. Outputs keypointCount (scene+template), candidateMatchCount (post ratio/cross-check), inlierCount, inlierRatio, reprojectionError, descriptorType, repeatability (template keypoints projected onto scene keypoints), repeatedTextureWarning/reason, lowTexture/reason diagnostics, mapped centre x/y/pose, rotationDeg/angle, scale/scaleX/scaleY and 3x3 transformJson. maxTargets>1 extracts multiple candidates with iterative multi-hypothesis RANSAC and reports targetCount/targetsJson and one detection per target. Success requires RANSAC inlier count/ratio and reprojection error gates, not merely match count; repeated-texture scenes rely on inlier ratio/reprojection error and emit repeatedTextureWarning. Insufficient keypoints/matches return found=false with reasons such as feature-insufficient:no-scene-keypoints, low-texture:too-few-keypoints or descriptor-type-mismatch. The annotated image visualizes scene keypoints, projected template keypoints and inliers; keypointsJson lists scene keypoints. algorithmBackend=opencv.",
            "builtin", new VisionToolCapabilities(SupportsRoi: true, EmitsOverlay: true, Deterministic: false, ExecutionMode: VisionExecutionMode.WorkflowCore),
            Actions: [], Frames: [new(NodeImageFramePolicy.PreserveInput)], RoiImageBindings: [new("roi", "image")])
    ];
}
