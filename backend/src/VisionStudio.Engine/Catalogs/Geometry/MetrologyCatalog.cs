namespace VisionStudio.Engine;

internal static class MetrologyCatalog
{
    internal static readonly IReadOnlyList<NodeCatalogItem> Items =
    [
        new("measure.metrology", "Multi-Object Metrology (JLVision)", "Measurement",
            [new("exec", VisionDataType.Control), new("image", VisionDataType.Image), new("pose", VisionDataType.Pose2D, Required: false)],
            [new("image", VisionDataType.Image), new("found", VisionDataType.Boolean), new("count", VisionDataType.Integer),
                new("foundCount", VisionDataType.Integer), new("objectCount", VisionDataType.Integer),
                new("addedCount", VisionDataType.Integer), new("addFailureCount", VisionDataType.Integer), new("missingCount", VisionDataType.Integer),
                new("previewOnly", VisionDataType.Boolean),
                new("qualityUnknownCount", VisionDataType.Integer), new("residualExceededCount", VisionDataType.Integer),
                new("measurements", VisionDataType.String), new("results", VisionDataType.MetrologyResults),
                new("residualRms", VisionDataType.Double, Required: false), new("residualMax", VisionDataType.Double, Required: false),
                new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)],
            [
                new("debugImagePreviewOnly", "Input Image Preview", "boolean", false, Internal: true),
                new("objects", "Measurement Objects (JSON)", "textarea", "[]", Group: "Model", Description:
                    "JSON array of measurement objects. line: {type,rowBegin,columnBegin,rowEnd,columnEnd}; circle: {type,row,column,radius}; " +
                    "ellipse: {type,row,column,phiDeg,radius1,radius2}; rectangle2: {type,row,column,phiDeg,length1,length2}. " +
                    "phiDeg is counter-clockwise-positive in image coordinates (image-ccw-deg, same convention as roi.transform and the reported phiDeg). " +
                    "Optional per object: name, measureLength1, measureLength2, sigma, threshold, transition, select, minScore, qualityConfirmed."),
                new("alignMode", "Alignment", "select", "none", Group: "Alignment", Options:
                    [
                        new("None (geometry is already in image coordinates)", "none"),
                        new("Pose input (dynamic ROI)", "pose"),
                        new("Fixed row/column/angle", "fixed")
                    ], Description: "Rigidly moves every object before measuring. pose expects a Pose2D input (x/column, y/row, theta) such as a match.shape result, with theta counter-clockwise-positive in image coordinates (the roi.transform convention); fixed uses the three parameters below."),
                new("alignRow", "Fixed Alignment Row", "number", 0, -100000, 100000, 0.1, Unit: "px", Group: "Alignment", VisibleWhen: new("alignMode", ["fixed"]), Description: "Row translation applied to all objects when Alignment = fixed."),
                new("alignColumn", "Fixed Alignment Column", "number", 0, -100000, 100000, 0.1, Unit: "px", Group: "Alignment", VisibleWhen: new("alignMode", ["fixed"]), Description: "Column translation applied to all objects when Alignment = fixed."),
                new("alignAngleDeg", "Fixed Alignment Angle", "number", 0, -180, 180, 0.1, Unit: "deg", Group: "Alignment", VisibleWhen: new("alignMode", ["fixed"]), Description: "Counter-clockwise rotation in image coordinates (y-down; the roi.transform / match.shape convention) applied to all objects and their phiDeg when Alignment = fixed; pose alignment uses the same counter-clockwise convention."),
                new("measureSigma", "Measure Sigma", "number", 1, 0.4, 100, 0.1, Group: "Measure", Description: "Gaussian smoothing sigma of the 1D edge profile. Larger values stabilise noisy edges but bias sharp corners."),
                new("measureThreshold", "Measure Threshold", "number", 30, 1, 255, 1, Group: "Measure", Description: "Minimum edge amplitude (0..255) inside each measure region."),
                new("measureLength1", "Measure Length 1", "number", 20, 1, 10000, 0.5, Unit: "px", Group: "Measure", Description: "Half length of the measure region perpendicular to the object boundary (search depth)."),
                new("measureLength2", "Measure Length 2", "number", 5, 0, 10000, 0.5, Unit: "px", Group: "Measure", Description: "Half width of the measure region along the boundary."),
                new("transition", "Edge Transition", "select", "all", Options:
                    [
                        new("All", "all"),
                        new("Dark to light", "positive"),
                        new("Light to dark", "negative")
                    ], Group: "Measure", Description: "Which edge polarity counts. Use positive/negative on parts with two nearby boundaries (rings, coatings) to avoid mixing them."),
                new("select", "Edge Selection", "select", "all", Options:
                    [
                        new("All", "all"),
                        new("First from start", "first"),
                        new("Last from start", "last")
                    ], Group: "Measure", Description: "Which detected edge inside each measure region feeds the fit."),
                new("minScore", "Minimum Edge Score", "number", 0.3, 0, 1, 0.01, Group: "Measure", Description: "Native minimum fuzzy score for a measure region to contribute."),
                new("requireAllFound", "Require All Objects", "boolean", true, Group: "Result", Description: "true = found requires every object to produce a result; false = found when at least one object succeeds. Per-object results are always returned in measurements."),
                new("confirmUnknownQuality", "Confirm Unknown Quality", "boolean", false, Group: "Result", Description: "Explicit manual confirmation for ellipse/rectangle2 qualityUnknown results. Default false blocks automatic PASS; per-object qualityConfirmed can be used instead."),
                new("requireQualityKnown", "Require Quality Known", "boolean", true, Group: "Result", Description: "true = an object whose quality is unknown blocks found; false = geometry alone decides. Ellipse/rectangle2 have no computable residual, so they stay qualityUnknown unless confirmed."),
                new("maxResidualPx", "Max Per-Object Residual (0=off)", "number", 0, 0, 100000, 0.01, Unit: "px", Group: "Result", Description: "Per-object residual gate. residualRms averages bad objects away; this rejects any single object above the limit with qualityStatus=residual-exceeded.")
            ],
            "JLVision-backed multi-object image metrology: one JLVision metrology model with mixed line / circle / ellipse / rectangle2 measurement objects, applied once per image. " +
            "Use this node to extract measured features directly from an image (image + objects JSON -> measurements/results); use measure.metrologyModel instead when you need datum establishment, GD&T constructions, tolerances and uncertainty evaluation. " +
            "Objects can be rigidly aligned by a pose input (dynamic ROI) or fixed offsets, which is the intended way to measure at a located position. " +
            "Outputs one JSON row per object in image coordinates: circle -> row/column/radius; ellipse -> row/column/phiDeg/radius1/radius2; " +
            "rectangle2 -> row/column/phiDeg/length1/length2; line -> ny/nx/distancePx (Hesse normal form) plus normalAngleDeg. " +
            "All Pose2D and phiDeg angles use the image counter-clockwise convention (positive = counter-clockwise on screen, y-down), matching roi.transform: " +
            "object phiDeg, the pose/fixed alignment rotation and the reported phiDeg (phiConvention=image-ccw-deg) are one convention end to end, so a match.shape pose wired into alignMode=pose lands objects at the same physical position roi.transform would compute. " +
            "Real limits of JLVisionLib 1.0.0: get_metrology_object_result returns a fixed value tuple per object type and no native score, " +
            "so quality is reported as residualPx computed from the native measure points for circle and line only; ellipse/rectangle2 carry qualityUnknown=true and qualityStatus=unknown until explicitly confirmed. found never auto-passes unknown quality. " +
            "Alignment is applied to the object geometry before measuring (AlignMetrologyModel is not used because its pose semantics are undocumented in this wrapper). " +
            "No fuzzy-score map, no per-region rejection list, and no multi-instance (instance='all' only) in this version.",
            "builtin", new VisionToolCapabilities(EmitsOverlay: true)),
        new("measure.metrologyResult", "Select Metrology Result", "Measurement",
            [new("exec", VisionDataType.Control), new("results", VisionDataType.MetrologyResults)],
            [new("found", VisionDataType.Boolean), new("count", VisionDataType.Integer), new("name", VisionDataType.String), new("kind", VisionDataType.String),
                new("authoredId", VisionDataType.Integer), new("status", VisionDataType.String),
                new("reason", VisionDataType.String), new("geometryValid", VisionDataType.Boolean),
                new("conflictsJson", VisionDataType.String, Required: false), new("resultsJson", VisionDataType.String),
                new("center", VisionDataType.Point2D, Required: false), new("circle", VisionDataType.Circle, Required: false),
                new("line", VisionDataType.Line2D, Required: false), new("rectangle", VisionDataType.Rectangle2D, Required: false),
                new("pose", VisionDataType.Pose2D, Required: false), new("radius", VisionDataType.Double, Required: false),
                new("residual", VisionDataType.Double, Required: false), new("diagnostics", VisionDataType.String), new("next", VisionDataType.Control)
                ,new("qualityKnown", VisionDataType.Boolean, Required: false),
                new("qualityStatus", VisionDataType.String, Required: false),],
            [new("name", "Object Name", "text", "", Description: "Select by unique authored object name. Empty uses the index."),
                new("index", "Index", "number", 0, 0, 511, 1, VisibleWhen: new("name", [""]), Description: "Zero-based authored object index; failed objects retain their position.")],
            "Select one typed metrology result by name or authored index. resultsJson is versioned as {schemaVersion:1,results:[...]} and previews every authored object with index/name/kind/found/status/selected, compact geometry and failureReasons (including add-failure, quality-unknown and residual-exceeded), so the full result list is auditable before selecting; diagnostics repeat both selectedName and selectedIndex. Names are trimmed and validated on load: blank or duplicate names are listed in conflictsJson and the node returns found=false / status=name-conflict instead of silently taking the first match. Missing or failed objects return found=false, authoredId and status/reason, and geometryValid=false with no geometry ports assigned, so a downstream node cannot reuse stale cached geometry. Reject duplicate object indices, lists over 512 objects, and invalid geometry or residuals in a successful selected result.",
            "builtin", new VisionToolCapabilities(EmitsOverlay: false)),
        new("measure.metrologyModel", "GD&T Metrology Model", "Measurement",
            [new("exec", VisionDataType.Control),
                new("features", VisionDataType.String, Required: false),
                new("cache", VisionDataType.String, Required: false),
                new("history", VisionDataType.String, Required: false),
                new("previousModel", VisionDataType.String, Required: false)],
            [new("found", VisionDataType.Boolean), new("computed", VisionDataType.Boolean), new("qualityPassed", VisionDataType.Boolean),
                new("overallStatus", VisionDataType.String), new("datumStatus", VisionDataType.String),
                new("remainingDegreesOfFreedom", VisionDataType.Integer), new("coordinateFrame", VisionDataType.String),
                new("datumDiagnostics", VisionDataType.String), new("items", VisionDataType.String),
                new("report", VisionDataType.String), new("spc", VisionDataType.String),
                new("diagnostics", VisionDataType.String), new("assumptionsJson", VisionDataType.String, Required: false),
                new("spatialScope", VisionDataType.String, Required: false),
                new("projectionAssumption", VisionDataType.String, Required: false),
                new("cmmEquivalent", VisionDataType.Boolean, Required: false),
                new("threeDSupported", VisionDataType.Boolean, Required: false),
                new("cache", VisionDataType.String),
                new("instanceCount", VisionDataType.Integer), new("next", VisionDataType.Control)],
            [
                new("modelJson", "Metrology Model", "textarea",
                    """{"schemaVersion":1,"modelId":"part","modelVersion":"1.0.0","unit":"mm","frameId":"part","frameFamily":"part","handedness":"right","features":[],"datums":[],"constructions":[],"items":[]}""",
                    Group: "Model", Description: "Model definition: features, datums, constructions and tolerance items. Measured geometry can also arrive on the features port and is matched by id."),
                new("mode", "Mode", "select", "evaluate", Options:
                    [new("Evaluate", "evaluate"), new("Static check", "check")],
                    Group: "Model", Description: "evaluate computes measured values and tolerances. check validates references, units, frames and the dependency graph without judging a part."),
                new("propagation", "Uncertainty Propagation", "select", "gum", Options:
                    [new("GUM analytical", "gum"), new("Monte Carlo", "monteCarlo")],
                    Group: "Measure", Description: "gum combines feature, datum, calibration, transform and computation uncertainties in root-sum-square. monteCarlo perturbs the same inputs with a fixed seed and uses the sample standard deviation."),
                new("coverageFactor", "Coverage Factor", "number", 2, 0.1, 10, 0.1, Group: "Measure",
                    Description: "k in expandedUncertainty = k × uncertainty. 2 is the usual 95% coverage when the combined uncertainty is approximately normal."),
                new("confidenceLevel", "Confidence Level", "number", 0.95, 0.5, 0.999, 0.001, Group: "Measure",
                    Description: "Recorded with the result. It does not change the coverage factor; set both so the report states which convention was used."),
                new("guardBand", "Guard Band", "boolean", true, Group: "Result",
                    Description: "When the expanded-uncertainty interval lies fully inside the tolerance, the decision is PassWithGuardBand. When it crosses a limit, the decision is Indeterminate instead of Pass. When it lies fully outside, the decision is Fail."),
                new("requireFullyConstrained", "Require Fully Constrained Datum", "boolean", true, Group: "Result",
                    Description: "Datum-referenced items keep their measured value but are not released while tx, ty or theta remains free."),
                new("requireQualityGate", "Require Upstream Quality", "boolean", true, Group: "Result",
                    Description: "A feature with qualityPassed other than true is unstable: the number is kept and the item cannot pass."),
                new("maxFitError", "Max Fit Error (0=off)", "number", 0, 0, 1000000, 0.001, Group: "Result",
                    Description: "Fit error above this value marks the feature unstable. 0 disables the gate."),
                new("minSupportLength", "Min Support Length (0=off)", "number", 0, 0, 1000000, 0.001, Group: "Result",
                    Description: "Line, axis and plane features shorter than this are unstable. 0 disables the gate."),
                new("changedFeatureIds", "Changed Feature Ids", "text", "", Group: "Diagnostics",
                    Description: "Comma-separated feature ids. With a cache input, only these features and their downstream items are recomputed."),
                new("goldenJson", "Golden Samples", "textarea", "", Group: "Diagnostics",
                    Description: "Replay check: [{\"name\":\"HoleDiameter\",\"measured\":10.03,\"tolerance\":0.0001}]. A mismatch is replay-mismatch and blocks a pass."),
                new("require3D", "Require 3D Metrology", "boolean", false, Group: "Scope",
                    Description: "Explicit 3D metrology request. When true the node refuses with error 3d-chain-required instead of returning planar-projection numbers, because pointCloud/3dCalibration inputs are not connected. Default false reports planar results with explicit 2D projection assumptions."),
                new ParameterDescriptor("monteCarloSamples", "Monte Carlo Samples", "number", 200, 20, 2000, 1, Group: "Measure",
                    VisibleWhen: new("propagation", ["monteCarlo"]),
                    Description: "Deterministic sample count for Monte Carlo propagation. The seed comes from the model id and the item name.")
                { Integer = true }
            ],
            "Managed GD&T metrology model for size, datum and tolerance on one part (managed backend; does not measure image features itself). " +
            "Use measure.metrology to extract circle/line/ellipse/rectangle features from an image, then pass them here as features or modelJson when you need datum establishment, GD&T evaluation and uncertainty. The pipeline is explicit: input features, preprocessing, datum establishment, coordinate transform, constructed geometry, dimensions, tolerance evaluation and structured output. " +
            "Datums are point, line, circle, axis, plane or frame, with A/B/C priority. A planar frame has three degrees of freedom (tx, ty, theta); datumStatus, remainingDegreesOfFreedom, coordinateFrame and datumDiagnostics say whether it is fully constrained. " +
            "Every item uses the same fields: nominal, measured, deviation, lowerTolerance, upperTolerance, evaluationState, pass, reason, plus uncertainty, expandedUncertainty and guardBandResult (Pass, Fail, PassWithGuardBand, Indeterminate). " +
            "computed means a number exists; qualityPassed means it may be released. An out-of-tolerance or unstable result keeps the measured value. " +
            "Tolerance kinds: bilateral, unilateral, position, straightness, flatness, roundness, cylindricity, parallelism, perpendicularity, coaxiality, concentricity, circularRunout, totalRunout, profile and datumReference. " +
            "Flatness, cylindricity and total runout are planar projections (threeDSupported=false) and are not a CMM judgement. " +
            "Every result explicitly declares the 2D projection assumption (spatialScope=planar-projection, projectionAssumption=2d-planar-projection, cmmEquivalent=false, threeDSupported=false, threeDChainRequired=[pointCloud,3dCalibration]) in assumptionsJson, report and node diagnostics; require3D=true refuses with error 3d-chain-required because point-cloud/3D-calibration inputs are not connected. " +
            "Before evaluation the model checks missing features, type, frame, unit, part, handedness, upstream quality, NaN/Infinity and datum support, and returns codes such as missing-feature, type-mismatch, frame-mismatch, unit-mismatch, unstable-datum and insufficient-support. " +
            "Constructions cover line-from-points, intersection, point-line distance, circle-center distance, circle-line intersection, parallel, perpendicular, midline, symmetry axis, projected point and frame alignment. " +
            "Instances carry instance, batch, camera and station ids. changedFeatureIds plus the cache port recomputes only the dirty downstream items. " +
            "modelVersion, calibrationVersion and algorithmVersion are compared with previousModel so a change can require recalibration or regression. history feeds Cp, Cpk, Pp, Ppk and a trend warning. found follows computation, not the tolerance decision.",
            "builtin", new VisionToolCapabilities(EmitsOverlay: true))
    ];
}
