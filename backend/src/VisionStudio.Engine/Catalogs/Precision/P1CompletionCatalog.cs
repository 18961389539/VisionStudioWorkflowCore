using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

/// <summary>
/// P1 补全批次的目录条目（2026-10-27）：缺陷聚类/分级、多帧融合、传动标定、轮廓度。
/// </summary>
internal static class P1CompletionCatalog
{
    private static readonly PortDescriptor Exec = new("exec", VisionDataType.Control);
    private static readonly PortDescriptor Next = new("next", VisionDataType.Control);

    internal static readonly IReadOnlyList<NodeCatalogItem> Items =
    [
        new("defect.cluster", "Cluster Defects", "Defect",
            [
                Exec,
                new("detections", VisionDataType.DetectionList),
                new("featuresJson", VisionDataType.String, Required: false)
            ],
            [
                new("detections", VisionDataType.DetectionList), new("count", VisionDataType.Integer),
                new("inputCount", VisionDataType.Integer), new("outputCount", VisionDataType.Integer),
                new("mergedCount", VisionDataType.Integer), new("countReduction", VisionDataType.Integer),
                new("countChanged", VisionDataType.Boolean),
                new("memberCount", VisionDataType.Integer), new("meanMemberCount", VisionDataType.Double),
                new("maxMemberCount", VisionDataType.Integer),
                new("largestArea", VisionDataType.Double),
                new("minInterClusterDistance", VisionDataType.Double),
                new("maxInterClusterDistance", VisionDataType.Double),
                new("meanInterClusterDistance", VisionDataType.Double),
                new("clustersJson", VisionDataType.String), new("memberCountsJson", VisionDataType.String),
                new("clusterBoundsJson", VisionDataType.String), new("interClusterDistancesJson", VisionDataType.String),
                new("diagnostics", VisionDataType.String), Next
            ],
            [
                new("clusterMode", "Cluster Mode", "select", "connected", Group: "Clustering",
                    Options: [new("Connected components", "connected"), new("DBSCAN", "dbscan"), new("Hierarchical", "hierarchical")],
                    Description: "connected keeps the historical union-find over an x-sweep. dbscan groups density-connected points with minPts. hierarchical merges closest clusters first and cuts at mergeDistance."),
                new("distanceMetric", "Distance Metric", "select", "boundingBoxGap", Group: "Clustering",
                    Options: [new("Bounding-box gap", "boundingBoxGap"), new("Centroid distance", "centroid"), new("Hybrid", "hybrid")],
                    Description: "boundingBoxGap keeps one long scratch from being split (historical). centroid uses centre distance. hybrid averages both."),
                new("linkDistancePx", "Link Distance", "number", 5, 0, 10000, 0.5, Unit: "px", Group: "Clustering",
                    Description: "Historical merge radius. Two boxes join when the gap between them is at most this distance. 0 only merges overlapping boxes."),
                new("mergeDistancePx", "Merge Distance", "number", 5, 0, 10000, 0.5, Unit: "px", Group: "Clustering",
                    Description: "Alias of linkDistancePx used by the new algorithms. Prefer this name in new recipes."),
                new("minClusterSize", "Min Cluster Size", "number", 1, 1, 10000, 1, Group: "Clustering",
                    Description: "Clusters with fewer members are split back into singletons instead of being dropped. 1 keeps historical behaviour."),
                new("minClusterArea", "Min Cluster Area (0=off)", "number", 0, 0, 1e9, 1, Unit: "px²", Group: "Clustering",
                    Description: "Clusters whose total area is below this are split back into singletons; 0 disables."),
                new("positionWeight", "Position Weight", "number", 1, 0, 10, 0.1, Group: "Features",
                    Description: "Weight of the position term in multi-feature distance. 1 with the other weights at 0 reproduces pure geometric clustering."),
                new("areaWeight", "Area Weight", "number", 0, 0, 10, 0.1, Group: "Features",
                    Description: "Weight of relative area difference. Raise it to stop large and tiny blobs from merging."),
                new("colorWeight", "Color Weight", "number", 0, 0, 10, 0.1, Group: "Features",
                    Description: "Weight of color distance. Requires featuresJson color vectors."),
                new("textureWeight", "Texture Weight", "number", 0, 0, 10, 0.1, Group: "Features",
                    Description: "Weight of texture distance. Requires featuresJson texture vectors."),
                new("shapeWeight", "Shape Weight", "number", 0, 0, 10, 0.1, Group: "Features",
                    Description: "Weight of shape distance (aspect + circularity). Derived from detection geometry; no extra input needed."),
                new("maxAreaRatio", "Max Area Ratio (0=off)", "number", 0, 0, 1000, 0.1, Group: "Guard",
                    Description: "Reject a merge when larger/smaller area exceeds this ratio. Prevents adjacent independent defects of very different size from being glued together. 0 disables."),
                new("requireSameClass", "Require Same Class", "boolean", false, Group: "Guard",
                    Description: "Only merge detections that share the same ClassId. Use it after classify when different defect types must stay separate."),
                new("colorTolerance", "Color Tolerance (0=off)", "number", 0, 0, 10, 0.01, Group: "Guard",
                    Description: "Hard gate on color distance; pairs above it never merge even if geometry is close. Requires featuresJson."),
                new("textureTolerance", "Texture Tolerance (0=off)", "number", 0, 0, 10, 0.01, Group: "Guard",
                    Description: "Hard gate on texture distance. Requires featuresJson."),
                new("shapeTolerance", "Shape Tolerance (0=off)", "number", 0, 0, 10, 0.01, Group: "Guard",
                    Description: "Hard gate on shape distance (aspect + circularity). Stops elongated scratches from merging with round pits."),
                new("minPts", "DBSCAN minPts", "number", 2, 1, 100, 1, Group: "Algorithm",
                    Description: "Minimum neighbours for a core point in dbscan mode. Points below it become noise and are emitted as singleton clusters."),
                new("linkage", "Hierarchical Linkage", "select", "single", Group: "Algorithm",
                    Options: [new("Single (min)", "single"), new("Complete (max)", "complete"), new("Average", "average")],
                    Description: "Inter-cluster distance used by hierarchical mode before cutting at mergeDistance."),
                new("featuresJson", "Features JSON", "textarea", "", Group: "Features",
                    Description: "Optional per-detection features: [{detectionIndex, color:[...], texture:[...]}]. Used by color/texture weights and tolerances.")
                { OverriddenByPorts = ["featuresJson"] },
                new("maxDetections", "Maximum Input Detections", "number", 5000, 1, 50000, 100, Group: "Limits",
                    Description: "Refuse oversized input lists instead of spending minutes in the pairwise pass. Cluster or filter upstream when a noisy threshold produces thousands of specks."),
                new("maxMembers", "Max Members per Cluster (0=off)", "number", 0, 0, 50000, 1, Group: "Limits", Description: "Bound transitive chain growth; oversized clusters fail or split according to limitPolicy."),
                new("maxSpanPx", "Max Cluster Span (0=off)", "number", 0, 0, 1e9, 1, Unit: "px", Group: "Limits", Description: "Maximum bounding-box width or height of a cluster; 0 disables."),
                new("limitPolicy", "Cluster Limit Policy", "select", "fail", Options: [new("Fail", "fail"), new("Split oversized clusters", "split")], Group: "Limits", Description: "fail refuses unbounded clusters; split emits bounded chunks and reports splitClusterCount."),
                new("maxCandidatePairs", "Max Candidate Pairs", "number", 1000000, 1000, 100000000, 1000, Group: "Limits", Description: "Budget for bounding-box gap evaluations in the x-sweep. Dense overlapping inputs fail explicitly instead of running unbounded."),
            ],
            "Merge nearby detections into one defect each with optional multi-feature guards. clusterMode selects connected (historical union-find over an x-sweep), dbscan or hierarchical. distanceMetric chooses bounding-box gap (keeps one long scratch from being split), centroid or hybrid. Feature weights (position/area/color/texture/shape) and hard tolerances stop adjacent independent defects from being wrongly merged - a close pair with very different area, color, texture or shape is rejected and counted in rejectedByFeatureGuard. minClusterSize/minClusterArea split undersized clusters back into singletons instead of dropping them. Wire: detections (+ optional featuresJson) -> detections/count/inputCount/outputCount/mergedCount/countChanged + memberCountsJson/clusterBoundsJson/interClusterDistancesJson/clustersJson. The merged area is the sum of member areas and the merged perimeter is the sum of member perimeters, so circularity of a cluster is a coarse filter only. A cluster keeps its class id only when every member shares it. Deterministic and order-independent.",
            "builtin", new VisionToolCapabilities(SupportsRoi: false, EmitsOverlay: false, Deterministic: true),
            Actions: []),

        new("defect.classify", "Classify Defects", "Defect",
            [
                Exec,
                new("detections", VisionDataType.DetectionList),
                new("classScoresJson", VisionDataType.String, Required: false),
                new("humanReviewJson", VisionDataType.String, Required: false)
            ],
            [
                new("detections", VisionDataType.DetectionList), new("count", VisionDataType.Integer),
                new("classId", VisionDataType.Integer), new("className", VisionDataType.String),
                new("classConfidence", VisionDataType.Double), new("unknownScore", VisionDataType.Double),
                new("modelVersion", VisionDataType.String), new("trainingDataVersion", VisionDataType.String),
                new("unknownCount", VisionDataType.Integer), new("unclassifiedCount", VisionDataType.Integer),
                new("multiLabelCount", VisionDataType.Integer), new("reviewAppliedCount", VisionDataType.Integer),
                new("rejectedByThreshold", VisionDataType.Integer),
                new("ngCount", VisionDataType.Integer), new("ok", VisionDataType.Boolean),
                new("classCountsJson", VisionDataType.String), new("classConfidencesJson", VisionDataType.String),
                new("rationaleJson", VisionDataType.String), new("classBalanceJson", VisionDataType.String),
                new("detectionDiagnosticsJson", VisionDataType.String), new("diagnostics", VisionDataType.String), Next
            ],
            [
                new("classificationMode", "Classification Mode", "select", "rules", Group: "Rules",
                    Options: [new("Rule table", "rules"), new("Model scores", "scores"), new("Hybrid (model then rules)", "hybrid")],
                    Description: "rules uses the ordered geometry rule table. scores reads classScoresJson from the input port or parameter. hybrid prefers accepted model scores and falls back to rules."),
                new("rulesJson", "Rules JSON", "textarea",
                    """[{"name":"scratch","classId":1,"className":"scratch","classLevel":"major","minAspect":3,"minArea":50},{"name":"pit","classId":2,"className":"pit","classLevel":"minor","maxArea":500,"minCircularity":0.6},{"name":"stain","classId":3,"className":"stain","classLevel":"minor","minArea":500}]""",
                    Group: "Rules",
                    Description: "Ordered rule list; the first matching rule wins. Fields: name, classId, className, classLevel (minor/major/critical), weight, minArea, maxArea, minAspect, maxAspect, minCircularity, maxCircularity. 0 or an omitted field disables that bound. Aspect is long side over short side. Business classId must be 1..10000; 0 is reserved for unknown."),
                new("rejectThreshold", "Reject Threshold", "number", 0.5, 0, 1, 0.01, Group: "Grading",
                    Description: "Hard gate: classConfidence below this value is forced to the unknown class (classId=0). Low-confidence results are NEVER stamped as a specific defect type."),
                new("multiLabel", "Multi-Label", "boolean", false, Group: "Grading",
                    Description: "When on, detections can carry several labels whose scores reach multiLabelThreshold. The primary classId/className still report the highest-scoring label."),
                new("multiLabelThreshold", "Multi-Label Threshold", "number", 0.5, 0, 1, 0.01, Group: "Grading",
                    Description: "Secondary labels are kept only when their score is at least this value (multi-label mode only)."),
                new("rejectUnclassified", "Reject Unclassified", "boolean", true, Group: "Rules",
                    Description: "Count unknown detections as NG (default). Turn it off while tuning a new rule set so unmatched blobs do not fail the part."),
                new("preferHumanReview", "Prefer Human Review", "boolean", true, Group: "Review",
                    Description: "Human review entries from humanReviewJson override model and rule results for the matching detectionIndex."),
                new("modelVersion", "Model Version", "text", "rules-1", Group: "Provenance",
                    Description: "Version label written to modelVersion output and diagnostics for backend traceability."),
                new("trainingDataVersion", "Training Data Version", "text", "", Group: "Provenance",
                    Description: "Training dataset version written to trainingDataVersion output and diagnostics."),
                new("classWeightsJson", "Class Weights JSON", "text", "", Group: "Imbalance",
                    Description: "JSON object of classId -> weight (0..100] applied to model scores. Use it to lift rare classes under class imbalance."),
                new("minClassSamples", "Min Class Samples", "number", 5, 0, 1000000, 1, Group: "Imbalance",
                    Description: "Classes with fewer hits than this are reported as fewShot in classBalanceJson."),
                new("maxDetections", "Maximum Input Detections", "number", 5000, 1, 50000, 100, Group: "Limits",
                    Description: "Refuse oversized input lists before building per-detection diagnostics."),
                new("maxDiagnosticEntries", "Max Diagnostic Entries", "number", 200, 1, 5000, 1, Group: "Limits",
                    Description: "Upper bound for per-detection diagnostics; diagnosticsTruncated reports when entries were dropped. Counts and rule hash are always complete."),
                new("classScoresJson", "Class Scores JSON", "textarea", "", Group: "Model",
                    Description: "Optional model scores used when classificationMode is scores or hybrid. Array of {detectionIndex, scores:{className:score}} or {detectionIndex, scores:[...], classIds:[...], classNames:[...]}.")
                { OverriddenByPorts = ["classScoresJson"] },
                new("humanReviewJson", "Human Review JSON", "textarea", "", Group: "Review",
                    Description: "Optional human review feedback: [{detectionIndex, classId, className, classLevel, reviewer, note}]. Used for review carry-back and retraining samples.")
                { OverriddenByPorts = ["humanReviewJson"] },
            ],
            "Classify each detection by rules, model scores or both, with an explicit unknown class and a reject threshold. Wire: detections (+ optional classScoresJson / humanReviewJson) -> detections/classId/className/classConfidence/unknownScore/modelVersion. Low confidence is never promoted to a concrete defect type: anything below rejectThreshold becomes classId=0 (unknown). Rules match area/aspect/circularity and now carry className/classLevel/weight. Model scores arrive as classScoresJson from an upstream inference node. Multi-label mode keeps secondary labels above multiLabelThreshold. Human review JSON overrides the automatic result and is the feedback path for retraining. classBalanceJson reports few-shot classes and imbalance ratio. Duplicate names, duplicate class ids and inverted or out-of-range bounds fail loudly instead of silently never matching.",
            "builtin", new VisionToolCapabilities(SupportsRoi: false, EmitsOverlay: false, Deterministic: true),
            Actions: []),

        new("image.fuse", "Fuse Frames", "Preprocess",
            [Exec,
             new("image1", VisionDataType.Image, Required: false) { RequiredWhen = new("sourceMode", ["images"]) },
             new("image2", VisionDataType.Image, Required: false) { RequiredWhen = new("sourceMode", ["images"]) },
             new("image3", VisionDataType.Image, Required: false), new("image4", VisionDataType.Image, Required: false),
             new("image5", VisionDataType.Image, Required: false), new("image6", VisionDataType.Image, Required: false),
             new("image7", VisionDataType.Image, Required: false), new("image8", VisionDataType.Image, Required: false),
             new("frameSet", VisionDataType.FrameSet, Required: false) { RequiredWhen = new("sourceMode", ["frameSet"]) },
             new("mask", VisionDataType.Image, Required: false)],
            [
                new("image", VisionDataType.Image), new("width", VisionDataType.Integer),
                new("height", VisionDataType.Integer), new("channels", VisionDataType.Integer),
                new("inputCount", VisionDataType.Integer), new("weightsJson", VisionDataType.String),
                new("overflowPixelCount", VisionDataType.Integer), new("clippedRatio", VisionDataType.Double),
                new("timestampSkewUs", VisionDataType.Double, Required: false),
                new("sourceIndexMap", VisionDataType.Image, Required: false),
                new("validMask", VisionDataType.Image, Required: false),
                new("saturatedRatioBefore", VisionDataType.Double, Required: false),
                new("saturatedRatioAfter", VisionDataType.Double, Required: false),
                new("unrecoverableArea", VisionDataType.Integer, Required: false),
                new("focusIndexMap", VisionDataType.Image, Required: false),
                new("confidenceMap", VisionDataType.Image, Required: false),
                new("invalidMask", VisionDataType.Image, Required: false),
                new("diagnostics", VisionDataType.String), Next
            ],
            [
                new("sourceMode", "Input Source", "select", "images", Group: "Fusion", Options:
                [
                    new("Image ports (image1..image8)", "images"),
                    new("Synchronized FrameSet", "frameSet")
                ], Description: "images reads image1..image8. frameSet reads the camera images of a synchronized FrameSet in camera-ID order. FrameSet synchronization aligns capture times. Choose one input source."),
                new("alignmentPolicy", "Alignment Policy", "select", "sameFrame", Group: "Fusion", Options:
                [
                    new("Require Common Image Frame", "sameFrame"),
                    new("Use Prealigned Inputs", "prealigned"),
                    new("Legacy (No Alignment Check)", "legacy")
                ], Description: "Require Common Image Frame checks that all inputs declare the same known image coordinate frame. Use Prealigned Inputs only after verifying the images align in a common reference. Legacy mode preserves older pixelwise workflows without checking their frames."),
                new("mode", "Fusion Mode", "select", "mean", Group: "Fusion", Options:
                [
                    new("Mean (random noise / sqrt(N))", "mean"),
                    new("Weighted Sum", "weighted"),
                    new("Median (removes transient specks)", "median"),
                    new("Minimum (darkest pixel)", "min"),
                    new("Maximum (brightest pixel)", "max"),
                    new("Difference (image1 vs rest)", "diff"),
                    new("Specular Suppression (multi-light)", "specularSuppression"),
                    new("Focus Stack (multi-focus)", "focusStack")
                ], Description: "Mean is the fast default for noise averaging. Weighted uses weightsJson. Median rejects transient specks. Min/max suit multi-exposure fusion. Difference computes |image1 - image2| or signed difference. specularSuppression removes glare across multiple lights. focusStack extends depth of field across focus planes."),
                new("saturationThreshold", "Saturation Threshold", "number", 250, 1, 65535, 1, Group: "Specular", VisibleWhen: new("mode", ["specularSuppression"]), Description: "Gray level at or above which pixels are treated as specularly saturated."),
                new("underexposureThreshold", "Underexposure Threshold", "number", 5, 0, 65535, 1, Group: "Specular", VisibleWhen: new("mode", ["specularSuppression"]), Description: "Gray level at or below which pixels are treated as underexposed."),
                new("partIdsJson", "Part IDs JSON", "text", "", Group: "Specular", VisibleWhen: new("mode", ["specularSuppression"]), Description: "Optional JSON array of part IDs per frame to reject accidental cross-part fusion."),
                new("focusNoiseThreshold", "Focus Noise Threshold", "number", 5.0, 0, 1000, 0.5, Group: "Focus Stack", VisibleWhen: new("mode", ["focusStack"]), Description: "Minimum Laplacian energy threshold below which regions are marked low-confidence."),
                new("alignFocusScaleShift", "Align Focus Scale/Shift", "boolean", true, Group: "Focus Stack", VisibleWhen: new("mode", ["focusStack"]), Description: "Compensate slight translation/scale breathing across focus planes before stacking."),
                new("weightsJson", "Weights (JSON or CSV)", "text", "", Group: "Fusion",
                    Description: "Optional per-input weights for weighted mode, e.g. [0.7, 0.3] or 0.7,0.3.") { Advanced = true },
                new("normalizeWeights", "Normalize Weights", "boolean", true, Group: "Fusion",
                    Description: "When true, weights are normalized to sum to 1.0 before weighted fusion.") { Advanced = true },
                new("diffMode", "Difference Mode", "select", "abs", Group: "Fusion", Options:
                [
                    new("Absolute |A - B|", "abs"),
                    new("Signed (A - B)", "signed")
                ], Description: "Absolute difference or signed difference for diff mode.") { Advanced = true },
                new("depthColorPolicy", "Bit Depth & Color Policy", "select", "strict", Group: "Fusion", Options:
                [
                    new("Strict (Require Identical Depth & Channels)", "strict"),
                    new("Auto-Convert to Common Depth & Color Space", "autoConvert")
                ], Description: "strict rejects mismatched bit depths or channel counts; autoConvert promotes inputs to a common depth and color space.") { Advanced = true },
                new("timestampPolicy", "Timestamp Check Policy", "select", "ignore", Group: "Fusion", Options:
                [
                    new("Ignore", "ignore"),
                    new("Warn in Diagnostics", "warn"),
                    new("Fail on Skew Exceeded", "fail")
                ], Description: "Controls multi-camera timestamp skew validation for FrameSet inputs.") { Advanced = true },
                new("maxTimestampSkewUs", "Max Timestamp Skew (us)", "number", 0, 0, 1000000000, 100, Unit: "us", Group: "Limits",
                    Description: "Maximum allowed FrameSet trigger skew in microseconds (0 uses FrameSet.WithinTolerance only).") { Advanced = true },
                new("maxPixels", "Maximum Input Pixels", "number", 16000000, 1000, 200000000, 1000000, Group: "Limits",
                    Description: "Hard cap on the input area. Median holds every input plus the output in memory, so a full-resolution stack multiplies quickly."),
                new("maxFrameSetMembers", "Maximum FrameSet Cameras", "number", 8, 2, 64, 1, Group: "Limits",
                    Description: "Reject a synchronized FrameSet with more camera images than this before any fuse buffer is allocated."),
                new("maxTotalPixels", "Maximum Total Input Pixels", "number", 64000000, 1000, 1000000000, 1000000, Unit: "px", Group: "Limits",
                    Description: "Cap on input count x frame area. Fusion holds all inputs plus the output, so this prevents a valid per-image size from multiplying into an out-of-memory stack."),
            
                new("referenceGrid", "Reference Grid", "text", "", Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),],
            "Fuse registered images pixel by pixel using mean, weighted, median, min, max or diff. Supports optional valid-region mask, auto bit-depth/color adaptation, overflow/clipping metrics, and FrameSet timestamp skew checking.",
            "builtin", new VisionToolCapabilities(SupportsRoi: false, EmitsOverlay: false, Deterministic: true),
            Actions: []),

        new("calibration.conveyor", "Conveyor Tracking", "Calibration",
            [Exec, new("encoder", VisionDataType.Double, Required: false),
             new("speedDirection", VisionDataType.String, Required: false), new("motionState", VisionDataType.String, Required: false),
             new("lineSpeedAtTarget", VisionDataType.Double, Required: false)],
            [
                new("position", VisionDataType.Double), new("triggerOffset", VisionDataType.Double),
                new("compensatedPosition", VisionDataType.Double, Required: false), new("targetAllowed", VisionDataType.Boolean),
                new("unit", VisionDataType.String), new("encoderSampleId", VisionDataType.Integer),
                new("encoderAgeMs", VisionDataType.Double, Required: false),
                new("compensatedAt", VisionDataType.String, Required: false), new("sampleAgeMs", VisionDataType.Double, Required: false),
                new("timelineJson", VisionDataType.String, Required: false),
                new("counterEvent", VisionDataType.String, Required: false), new("sampleDelta", VisionDataType.Integer, Required: false),
                new("offsetUncertainty", VisionDataType.Double, Required: false), new("offsetBasis", VisionDataType.String, Required: false),
                new("speedStable", VisionDataType.Boolean, Required: false), new("reason", VisionDataType.String, Required: false),
                new("diagnostics", VisionDataType.String), Next
            ],
            [
                new("encoder", "Encoder Count", "number", 0, -1e15, 1e15, 1, Group: "Encoder",
                    Description: "Fallback count when the encoder port is disconnected. A connected encoder input wins, so the latched count at trigger time can drive the node."),
                new("countsPerUnit", "Counts Per Unit", "number", 1000, 0.000001, 1000000000, 0.001, Group: "Encoder",
                    Description: "Encoder counts per engineering unit (counts per millimetre). Measure it once per conveyor: move a known distance and divide the count difference."),
                new("unit", "Unit", "text", "mm", Group: "Encoder",
                    Description: "Label for the emitted positions (1..16 characters). No conversion is applied; the scale already lives in Counts Per Unit."),
                new("lineSpeedUnitPerSec", "Line Speed", "number", 0, 0, 1000000, 0.1, Unit: "unit/s", Group: "Trigger",
                    Description: "Belt speed at production rate. Needed to convert the trigger delay into a travel distance; 0 disables the compensation."),
                new("triggerDelayMs", "Trigger Delay", "number", 0, 0, 60000, 1, Unit: "ms", Group: "Trigger",
                    Description: "Time between the trigger signal (or the encoder latch) and the moment the part is actually picked or inspected: camera latency, processing time, PLC scan and gripper closure combined."),
                new("compensationSign", "Compensation Direction", "select", "add", Group: "Trigger", Options:
                [
                    new("Add (part advanced)", "add"),
                    new("Subtract (reverse running line)", "subtract")
                ], Description: "Must agree with Line Direction: forward=add, reverse=subtract. A mismatch blocks the robot target."),
                new("lineDirection", "Configured Line Direction", "select", "unconfirmed", Group: "Safety", Options:
                [
                    new("Unconfirmed", "unconfirmed"), new("Forward", "forward"), new("Reverse", "reverse")
                ], Description: "Commissioned physical line direction. Unconfirmed direction never emits compensatedPosition."),
                new("speedDirection", "Observed Speed Direction", "select", "unknown", Group: "Safety", Options:
                [
                    new("Unknown", "unknown"), new("Forward", "forward"), new("Reverse", "reverse")
                ], Description: "Direction reported by the encoder/drive at trigger time. A connected speedDirection port overrides this value."),
                new("motionState", "Motion State", "select", "unknown", Group: "Safety", Options:
                [
                    new("Unknown", "unknown"), new("Steady", "steady"), new("Decelerating", "decelerating"),
                    new("Reversing", "reversing"), new("Stopped", "stopped")
                ], Description: "Robot targets are blocked unless the line is steady, or stopped with zero speed. A connected motionState port overrides this value."),
            
                new("encoderLatchedAt", "Encoder Latched At", "text", "", Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("encoderSampleId", "Encoder Sample Id", "number", 0, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability.") { Integer = true },
                new("maxEncoderAgeMs", "Max Encoder Age Ms", "number", 0, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("previousEncoderSampleId", "Previous Encoder Sample Id", "number", 0, Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability.") { Integer = true },
                new("triggeredAt", "Triggered At", "text", "", Group: "Advanced", Description: "Read by the executor; exposed for tuning and traceability."),
                new("counterPolicy", "Counter Policy", "select", "strict", Group: "Timeline Counter", Options:
                [
                    new("Strict (any id rollback fails)", "strict"),
                    new("Wrap-aware (range rollover vs device reset)", "wrap"),
                    new("Ignore (report only, never blocks)", "ignore")
                ], Description: "How to interpret an encoder sample id that is not newer than the previous one. Strict keeps the legacy behaviour (fail). Wrap-aware uses counterModulus to tell a normal range rollover (allowed, delta unwrapped) from a device reset or stale sample (blocks the robot target). Ignore only reports counterEvent and never blocks."),
                new("counterModulus", "Counter Modulus (0=off)", "number", 0, 0, 1000000000000000, 1, Group: "Timeline Counter",
                    Description: "Modulus of the encoder sample-id counter, e.g. 65536 for a 16-bit counter, 4294967296 for 32-bit. 0 disables wrap detection. Only used when counterPolicy=wrap."),
                new("wrapGuard", "Wrap Guard (counts)", "number", 0, 0, 1000000000, 1, Group: "Timeline Counter",
                    Description: "End-zone width for recognizing a rollover: previous >= counterModulus - wrapGuard AND current <= wrapGuard counts as wrap. Narrower is stricter. Only used when counterPolicy=wrap."),
                new("maxSampleAgeMs", "Max Sample Age Ms (0=off)", "number", 0, 0, 60000, 1, Unit: "ms", Group: "Timeline Counter",
                    Description: "Maximum allowed age of the encoder sample at the compensation moment (encoderAgeMs + triggerDelayMs). Beyond it the robot target is blocked. 0 disables this gate."),
                new("speedToleranceRatio", "Speed Tolerance Ratio (0=off)", "number", 0, 0, 1, 0.01, Group: "Speed Uncertainty",
                    Description: "Allowed relative speed change between the latched line speed and lineSpeedAtTarget, e.g. 0.1 for 10%. 0 disables the stability gate. When a target speed is supplied, triggerOffset is reported as a bracket [offsetLow, offsetHigh] with offsetUncertainty, never as a measured value."),
                new("useTargetSpeed", "Use Target Speed Parameter", "boolean", false, Group: "Speed Uncertainty",
                    Description: "When no lineSpeedAtTarget port is connected, read the speed at the compensation moment from lineSpeedAtTargetUnitPerSec instead. A connected port always wins."),
                new("lineSpeedAtTargetUnitPerSec", "Target Speed (unit/s)", "number", 0, 0, 1000000, 0.1, Unit: "unit/s", Group: "Speed Uncertainty",
                    Description: "Fallback speed at the compensation moment when useTargetSpeed is on and no port is connected. Enables offset bracketing and the speed-change gate."),],
            "Conveyor tracking math: encoder counts to engineering position, plus the travel distance accumulated during the trigger delay. Wire: encoder -> position/triggerOffset/compensatedPosition/unit. compensatedPosition is emitted only when the configured line direction is confirmed, the observed direction matches, motion is steady (or stopped at zero speed), compensationSign agrees with the line direction, the counter sample is acceptable, sampleAgeMs is within maxSampleAgeMs, and the speed is stable; otherwise targetAllowed=false and no robot target is published. Timeline: encoderLatchedAt -> triggeredAt -> compensatedAt (triggeredAt + triggerDelayMs) are exported with encoderAgeMs (latch->trigger) and sampleAgeMs (latch->compensate, i.e. how old the sample is when used), plus a timelineJson for display. Counter: counterPolicy=strict (legacy, any id rollback fails) / wrap (counterModulus distinguishes a normal range rollover, which is allowed with an unwrapped sampleDelta, from a device reset or stale sample, which blocks) / ignore (report only). Speed: triggerOffset is a constant-speed estimate; with a lineSpeedAtTarget port (or useTargetSpeed) it becomes a bracket [offsetLow, offsetHigh] with offsetUncertainty and offsetBasis, and a change beyond speedToleranceRatio blocks the target instead of treating the estimate as measured. This node reads no hardware: the host latches the encoder count and direction state, which keeps the calibration in the recipe and out of the camera driver. Failures: countsPerUnit <= 0, negative delay or speed, non-finite target.",
            "builtin", new VisionToolCapabilities(SupportsRoi: false, EmitsOverlay: false, Deterministic: true),
            Actions: []),

        new("tolerance.profile", "Profile of a Line", "Measurement",
            [Exec, new("samples", VisionDataType.PointList),
             new("nominalLine", VisionDataType.Line2D, Required: false),
             new("nominalCircle", VisionDataType.Circle, Required: false),
             new("calibration", VisionDataType.Transform2D, Required: false)],
            [
                new("found", VisionDataType.Boolean), new("sampleCount", VisionDataType.Integer),
                new("profile", VisionDataType.Double), new("maxDeviation", VisionDataType.Double),
                new("minDeviation", VisionDataType.Double), new("meanDeviation", VisionDataType.Double),
                new("rmsDeviation", VisionDataType.Double), new("crossedSampleCount", VisionDataType.Integer),
                new("firstCrossedIndex", VisionDataType.Integer, Required: false), new("worstPointIndex", VisionDataType.Integer, Required: false),
                new("worstSignedDeviation", VisionDataType.Double, Required: false), new("nominalType", VisionDataType.String, Required: false),
                new("meanSampleSpacing", VisionDataType.Double, Required: false), new("maxAdjacentPointDistance", VisionDataType.Double, Required: false),
                new("samplingErrorBoundPx", VisionDataType.Double, Required: false),
                new("coverageLength", VisionDataType.Double, Required: false), new("samplingDensitySufficient", VisionDataType.Boolean, Required: false),
                new("gateEnabled", VisionDataType.Boolean), new("evaluationState", VisionDataType.String),
                new("unit", VisionDataType.String), new("calibrationSource", VisionDataType.String),
                new("reason", VisionDataType.String, Required: false),
                new("worstPoint", VisionDataType.Point2D), new("withinTolerance", VisionDataType.Boolean),
                new("diagnostics", VisionDataType.String), Next
            
                ,new("nominalExtentCoveredRatio", VisionDataType.Double, Required: false),
                new("nominalExtentKind", VisionDataType.String, Required: false),
                new("nominalExtentLength", VisionDataType.Double, Required: false),
                new("outsideNominalExtentCount", VisionDataType.Integer, Required: false),
                new("outsideNominalExtentIndicesJson", VisionDataType.String, Required: false),
                new("sampleOrderDirection", VisionDataType.String, Required: false),
                new("sampleOrderReversals", VisionDataType.Integer, Required: false),
                new("sampleOrderValid", VisionDataType.Boolean, Required: false),
                new("sortedForSamplingError", VisionDataType.Boolean, Required: false),],
            [
                new("mode", "Tolerance Zone", "select", "bilateral", Group: "Zone", Options:
                [
                    new("Bilateral (zone straddles nominal)", "bilateral"),
                    new("Unilateral outside (material side)", "unilateralOutside"),
                    new("Unilateral inside (cavity side)", "unilateralInside")
                ], Description: "Bilateral reports the full band width max-min. Unilateral reports only the allowed side and fails when any sample crosses to the other side - the metrology-room reading."),
                new("tolerance", "Profile Tolerance", "number", 0, 0, 1000000, 0.001, Group: "Limits",
                    Description: "Total width of the profile zone (the value in the feature control frame). 0 disables the gate and requires measurementOnly=true; withinTolerance stays false and evaluationState=not-evaluated."),
                new("measurementOnly", "Measurement Only", "boolean", false, Group: "Limits",
                    Description: "Required when tolerance=0, and never produces a judgement: withinTolerance stays false and evaluationState=not-evaluated even when tolerance>0, so a report-only run cannot be mistaken for a PASS."),
                new("unit", "Unit Label", "text", "px", Group: "Reporting",
                    Description: "Label only, no conversion (1..16 chars). px reports calibrationSource=pixel-uncalibrated; any other label needs a wired calibration transform (px -> unit) and reports calibrationSource=transform:<src>-><dst>; without it the label is only declared-unit and a physical judgement is refused."),
            ],
            "Profile of a line against a theoretical nominal: signed normal distance from every sample point to the nominal line or circle. Wire: samples PointList + exactly one of nominalLine/nominalCircle -> profile/max/min/mean/rms/crossedSampleCount, plus firstCrossedIndex/worstPointIndex/worstSignedDeviation for direct troubleshooting. nominalType states whether a line or a circle was used. Positive deviation means the +90 degree side of the line (below a left-to-right line) or outside the circle. Bilateral profile is max-min; unilateral modes report the allowed side only and count samples that crossed over. gateEnabled/evaluationState separate a real gate from report-only mode: tolerance=0 requires measurementOnly=true, and measurementOnly=true never publishes a judgement (withinTolerance stays false, reason=measurement-only) even when tolerance>0, so a report-only run is never read as a pass. Physical judgements need real calibration provenance: wire the calibration Transform2D (px -> unit, carrying source/scale/target frame); a unit label alone is refused with unit-not-calibrated. unit and calibrationSource (pixel-uncalibrated|declared-unit|transform:<src>-><dst>) state the reporting basis. meanSampleSpacing/maxAdjacentPointDistance/coverageLength expose the sampling grid: when a sparse grid would miss a narrow high point within 20% of the limit, withinTolerance turns false with reason=dense-resample-required instead of passing. Fewer than 3 samples returns found=false. Units follow the input coordinates; the nominal must be theoretical, not a golden-part fit.",
            "builtin", new VisionToolCapabilities(SupportsRoi: false, EmitsOverlay: false, Deterministic: true),
            Actions: [])
    ];
}
