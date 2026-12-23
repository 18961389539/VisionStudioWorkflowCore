using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

public static partial class Batch5PrecisionCatalog
{
    private static NodeCatalogItem[] PartC() =>
    [
        new(
            "match.assignment",
            "Global Correspondence Assignment",
            "Matching",
            [
                new("exec", VisionDataType.Control),
                new("referenceJson", VisionDataType.String, Required: false),
                new("detections", VisionDataType.DetectionList, Required: false),
                new("measuredPoints", VisionDataType.PointList, Required: false),
                new("measuredMetaJson", VisionDataType.String, Required: false),
                new("alignmentValid", VisionDataType.Boolean, Required: false),
                new("inputTruncated", VisionDataType.Boolean, Required: false),
                new("captureValid", VisionDataType.Boolean, Required: false)
            ],
            [
                new("pairsJson", VisionDataType.String),
                new("matchedCount", VisionDataType.Integer),
                new("missingCount", VisionDataType.Integer),
                new("extraCount", VisionDataType.Integer),
                new("unmatchedReferenceJson", VisionDataType.String),
                new("unmatchedDetectedJson", VisionDataType.String),
                new("totalCost", VisionDataType.Double),
                new("ambiguous", VisionDataType.Boolean),
                new("assignmentValid", VisionDataType.Boolean),
                new("reason", VisionDataType.String),
                new("diagnostics", VisionDataType.String),
                new("next", VisionDataType.Control)
            ],
            [
                new("referenceJson", "Reference JSON", "text", "", Group: "Reference",
                    Description: "Design reference JSON with schemaVersion, frame, unit, product, and unique-ID items[].") { OverriddenByPorts = ["referenceJson"] },
                new("anchor", "Anchor Point", "select", "circleCenter", Group: "Input", Options:
                [
                    new("Circle Center", "circleCenter"),
                    new("Bounding Box Center", "bboxCenter"),
                    new("Bounding Box Top-Left", "bboxTopLeft"),
                    new("Point (PointList)", "point")
                ], Description: "Explicitly selects which point is extracted from DetectionList items and records anchorUsed in diagnostics."),
                new("measuredFrame", "Measured Frame", "text", "Workpiece", Group: "Input",
                    Description: "Coordinate frame of measured inputs; must match referenceJson.frame."),
                new("measuredUnit", "Measured Unit", "text", "mm", Group: "Input",
                    Description: "Coordinate unit of measured inputs; must match referenceJson.unit."),
                new("allowUnprovenPointsInMm", "Allow Unproven PointList in mm", "boolean", false, Group: "Input",
                    Description: "When false (default), raw PointList without provenance in measuredMetaJson is rejected when measuredUnit is mm."),
                new("measuredMetaJson", "Measured Meta JSON", "text", "", Group: "Input",
                    Description: "Optional metadata JSON providing class, size, angleDeg, id, originalIndex, frame, unit, and provenance.") { OverriddenByPorts = ["measuredMetaJson"] },
                new("alignmentValid", "Alignment Valid", "boolean", true, Group: "Quality",
                    Description: "Upstream fixture/alignment validity flag; false blocks missing-part decisions.") { OverriddenByPorts = ["alignmentValid"] },
                new("inputTruncated", "Input Truncated", "boolean", false, Group: "Quality",
                    Description: "Upstream detection truncation flag; true marks assignmentValid=false.") { OverriddenByPorts = ["inputTruncated"] },
                new("captureValid", "Capture Valid", "boolean", true, Group: "Quality",
                    Description: "Upstream capture validity flag; false distinguishes capture failure from valid empty detection.") { OverriddenByPorts = ["captureValid"] },
                new("maxDistance", "Max Association Radius", "number", 0.80, 1e-6, 100000, 0.05, Group: "Cost",
                    Description: "Association radius independent of product tolerance; pairs beyond this distance are forbidden."),
                new("classPolicy", "Class Policy", "select", "strict", Group: "Cost", Options:
                [
                    new("Strict", "strict"),
                    new("Prefer", "prefer"),
                    new("Ignore", "ignore")
                ], Description: "How object classes constrain assignment."),
                new("anglePeriodDeg", "Angle Period (deg)", "number", 360, 1, 360, 1, Unit: "deg", Group: "Cost",
                    Description: "Periodic angle wrap period (e.g., 180 or 360 degrees)."),
                new("maxAngle", "Max Angle Diff (0=off)", "number", 0, 0, 360, 1, Unit: "deg", Group: "Cost",
                    Description: "Maximum periodic angle difference; 0 disables angle gating."),
                new("maxSizeRatio", "Max Size Ratio (0=off)", "number", 0, 0, 100, 0.1, Group: "Cost",
                    Description: "Maximum size ratio (>1 enables size gating and log-ratio cost)."),
                new("weightsJson", "Weights JSON", "text", "", Group: "Cost",
                    Description: "Optional JSON weights: {distance, angle, size, classMismatchPenalty}."),
                new("missingCost", "Missing Cost", "number", 0.65, 0, 100, 0.05, Group: "Cost",
                    Description: "Cost for leaving a reference position unmatched (missing part)."),
                new("extraCost", "Extra Cost", "number", 0.65, 0, 100, 0.05, Group: "Cost",
                    Description: "Cost for leaving a detected object unmatched (extra part)."),
                new("ambiguityMargin", "Ambiguity Margin", "number", 1e-4, 0, 10, 1e-4, Group: "Ambiguity",
                    Description: "Minimum cost margin between best and alternative real assignment before flagging ambiguous."),
                new("maxObjects", "Max Objects Per Side", "number", 256, 1, 256, 1, Group: "Limits",
                    Description: "Maximum objects per side (v1 cap 256).") { Integer = true },
                new("timeBudgetMs", "Time Budget (ms)", "number", 50, 0, 10000, 5, Unit: "ms", Group: "Limits",
                    Description: "Time budget for ambiguity re-solve checks; exceeding marks ambiguityUnknown.") { Integer = true },
                new("referenceVersion", "Reference Version", "text", "", Group: "Trace",
                    Description: "Optional reference table version recorded in pairsJson and diagnostics."),
                new("transformId", "Transform ID", "text", "", Group: "Trace",
                    Description: "Optional upstream alignment transform ID recorded in pairsJson and diagnostics.")
            ],
            "Optimal global one-to-one correspondence matching using an (N+M)x(N+M) Hungarian solver with dimensionless cost, periodic angle difference, missing/extra slots, and real-pair ambiguity detection.",
            "builtin",
            Capabilities: new VisionToolCapabilities(SupportsParallel: true, Deterministic: true, ExecutionMode: VisionExecutionMode.WorkflowCore),
            Actions: []),
        new(
            "inspection.assemblyRelation",
            "Assembly Relation Verification",
            "Inspection",
            [
                new("exec", VisionDataType.Control),
                new("pairsJson", VisionDataType.String),
                new("unmatchedReferenceJson", VisionDataType.String, Required: false),
                new("unmatchedDetectedJson", VisionDataType.String, Required: false),
                new("assignmentValid", VisionDataType.Boolean, Required: false),
                new("ambiguous", VisionDataType.Boolean, Required: false),
                new("reason", VisionDataType.String, Required: false),
                new("rulesJson", VisionDataType.String, Required: false),
                new("referenceJson", VisionDataType.String, Required: false)
            ],
            [
                new("pass", VisionDataType.Boolean),
                new("review", VisionDataType.Boolean),
                new("decision", VisionDataType.String),
                new("failedRuleCount", VisionDataType.Integer),
                new("failedRulesJson", VisionDataType.String),
                new("skippedRulesJson", VisionDataType.String),
                new("violationsJson", VisionDataType.String),
                new("diagnostics", VisionDataType.String),
                new("next", VisionDataType.Control)
            ],
            [
                new("rulesJson", "Rules JSON", "text", "", Group: "Rules",
                    Description: "Assembly rules JSON (schemaVersion, frame, unit, rules[]). Compiled before evaluation; invalid rules fail compilation.") { OverriddenByPorts = ["rulesJson"] },
                new("referenceJson", "Reference JSON", "text", "", Group: "Reference",
                    Description: "Optional reference JSON used to validate rule IDs, frame, and unit.") { OverriddenByPorts = ["referenceJson"] },
                new("assignmentValid", "Assignment Valid", "boolean", true, Group: "Quality",
                    Description: "Upstream assignment validity flag; false produces REVIEW.") { OverriddenByPorts = ["assignmentValid"] },
                new("ambiguous", "Ambiguous", "boolean", false, Group: "Quality",
                    Description: "Upstream ambiguity flag; true blocks OK and produces REVIEW unless a trusted failure already produced NG.") { OverriddenByPorts = ["ambiguous"] }
            ],
            "Compile and evaluate declarative assembly relation rules (required, count, extraCount, position, distance, ordered, equalSpacing) with unrounded boundary checks and OK/NG/REVIEW separation.",
            "builtin",
            Capabilities: new VisionToolCapabilities(SupportsParallel: true, Deterministic: true, ExecutionMode: VisionExecutionMode.WorkflowCore),
            Actions: []),
        new(
            "measure.uncertaintyPropagation",
            "Measurement Uncertainty Propagation",
            "Measurement",
            [
                new("exec", VisionDataType.Control),
                new("values", VisionDataType.NumberList),
                new("standardUncertainties", VisionDataType.NumberList),
                new("covarianceJson", VisionDataType.String, Required: false),
                new("correlationJson", VisionDataType.String, Required: false),
                new("sourceIdsJson", VisionDataType.String, Required: false)
            ],
            [
                new("value", VisionDataType.Double),
                new("combinedStandardUncertainty", VisionDataType.Double),
                new("coverageFactor", VisionDataType.Double),
                new("expandedUncertainty", VisionDataType.Double),
                new("lowerBound", VisionDataType.Double),
                new("upperBound", VisionDataType.Double),
                new("contributionsJson", VisionDataType.String),
                new("decision", VisionDataType.String),
                new("diagnostics", VisionDataType.String),
                new("next", VisionDataType.Control)
            ],
            [
                new("model", "Propagation Model", "select", "subtract", Group: "Model", Options:
                [
                    new("Subtract (x - y)", "subtract"),
                    new("Add (sum)", "add"),
                    new("Scale (k * x)", "scale"),
                    new("2D Distance", "distance2d"),
                    new("Linear (weights)", "linear")
                ], Description: "Analytical GUM propagation model (or Monte Carlo when non-differentiable)."),
                new("scaleFactor", "Scale Factor", "number", 1.0, -1e9, 1e9, 0.1, Group: "Model", Description: "Scale Factor (scaleFactor) parameter."),
                new("weightsJson", "Linear Weights JSON", "text", "", Group: "Model", Description: "Linear Weights JSON (weightsJson) parameter."),
                new("unit", "Target Unit", "text", "mm", Group: "Units", Description: "Target Unit (unit) parameter."),
                new("unitsJson", "Input Units JSON", "text", "", Group: "Units", Description: "Input Units JSON (unitsJson) parameter."),
                new("independent", "Declare Independent", "boolean", false, Group: "Correlation",
                    Description: "Must be explicitly enabled when no covariance/correlation matrix is supplied."),
                new("covarianceJson", "Covariance Matrix JSON", "text", "", Group: "Correlation", Description: "Covariance Matrix JSON (covarianceJson) parameter.") { OverriddenByPorts = ["covarianceJson"] },
                new("correlationJson", "Correlation Matrix JSON", "text", "", Group: "Correlation", Description: "Correlation Matrix JSON (correlationJson) parameter.") { OverriddenByPorts = ["correlationJson"] },
                new("guardbandRule", "Guardband Rule", "select", "iso14253_1", Group: "Guardband", Options:
                [
                    new("ISO 14253-1", "iso14253_1"),
                    new("ASME B89.7.3.1", "asmeb89_7_3_1"),
                    new("ILAC-G8", "ilac_g8"),
                    new("Simple Acceptance", "simple"),
                    new("Custom Multiplier", "custom")
                ], Description: "Guardband decision rule applied when tolerance limits are enabled."),
                new("guardbandMultiplier", "Guardband Multiplier", "number", 1.0, 0.0, 100.0, 0.1, Group: "Guardband",
                    Description: "Custom guardband multiplier (used by the custom rule; must be >= 0)."),
                new("sourceIdsJson", "Source IDs JSON", "text", "", Group: "Trace", Description: "Source IDs JSON (sourceIdsJson) parameter.") { OverriddenByPorts = ["sourceIdsJson"] },
                new("coverageFactor", "Coverage Factor (k)", "number", 2.0, 0.1, 10.0, 0.1, Group: "Coverage", Description: "Coverage Factor (k) (coverageFactor) parameter."),
                new("coverageBasis", "Coverage Basis", "text", "k=2 GUM normal coverage", Group: "Coverage", Description: "Coverage Basis (coverageBasis) parameter."),
                new("useMonteCarloOnNonLinear", "Monte Carlo on Non-Linear", "boolean", true, Group: "Monte Carlo", Description: "Monte Carlo on Non-Linear (useMonteCarloOnNonLinear) parameter."),
                new("monteCarloSamples", "Monte Carlo Samples", "number", 10000, 100, 1000000, 1000, Group: "Monte Carlo", Description: "Monte Carlo Samples (monteCarloSamples) parameter.") { Integer = true },
                new("monteCarloSeed", "Monte Carlo Seed", "number", 42, 0, 2147483647, 1, Group: "Monte Carlo", Description: "Monte Carlo Seed (monteCarloSeed) parameter.") { Integer = true },
                new("residualOnlyEstimate", "Residual-Only Estimate", "boolean", false, Group: "Quality", Description: "Residual-Only Estimate (residualOnlyEstimate) parameter."),
                new("enableTolerance", "Enable Spec Gate", "boolean", false, Group: "Tolerance", Description: "Enable Spec Gate (enableTolerance) parameter."),
                new("lowerSpec", "Lower Spec", "number", 0.0, -1e9, 1e9, 0.01, Group: "Tolerance", Description: "Lower Spec (lowerSpec) parameter."),
                new("upperSpec", "Upper Spec", "number", 0.0, -1e9, 1e9, 0.01, Group: "Tolerance", Description: "Upper Spec (upperSpec) parameter.")
            ],
            "GUM uncertainty propagation (u^2 = J * Sigma * J^T) with unit scaling, matrix PSD validation, seeded Monte Carlo fallback for non-differentiable 2D distance, and conservative OK/NG/REVIEW gating.",
            "builtin",
            Capabilities: new VisionToolCapabilities(SupportsParallel: true, Deterministic: true, ExecutionMode: VisionExecutionMode.WorkflowCore),
            Actions: []),
        new(
            "measure.skeletonWidth",
            "Skeleton Normal Width",
            "Measurement",
            [
                new("exec", VisionDataType.Control),
                new("region", VisionDataType.Region),
                new("image", VisionDataType.Image, Required: false),
                new("scale", VisionDataType.Double, Required: false)
            ],
            [
                new("widthProfileJson", VisionDataType.String),
                new("validRatio", VisionDataType.Double),
                new("minWidth", VisionDataType.Double),
                new("minWidthPoint", VisionDataType.Point2D),
                new("outOfToleranceSegmentsJson", VisionDataType.String),
                new("branchCount", VisionDataType.Integer),
                new("measurementKind", VisionDataType.String),
                new("diagnostics", VisionDataType.String),
                new("next", VisionDataType.Control)
            ],
            [
                new("scale", "Scale (unit/px)", "number", 1.0, 1e-6, 1e6, 0.01, Group: "Units", Description: "Scale (unit/px) (scale) parameter.") { OverriddenByPorts = ["scale"] },
                new("step", "Arc Sampling Step (px)", "number", 1.0, 0.5, 50.0, 0.5, Unit: "px", Group: "Sampling", Description: "Arc Sampling Step (px) (step) parameter."),
                new("branchPolicy", "Branch Policy", "select", "excludeJunctions", Group: "Topology", Options:
                [
                    new("Exclude Junctions", "excludeJunctions"),
                    new("Split Branches", "split"),
                    new("Prune Spurs", "prune")
                ], Description: "Policy for handling skeleton junctions and spurs."),
                new("endTrimPx", "End Trim (px)", "number", 1.5, 0, 50, 0.5, Unit: "px", Group: "Sampling", Description: "End Trim (px) (endTrimPx) parameter."),
                new("junctionRadiusPx", "Junction Exclude Radius (px)", "number", 2.5, 0, 50, 0.5, Unit: "px", Group: "Topology", Description: "Junction Exclude Radius (px) (junctionRadiusPx) parameter."),
                new("minWidth", "Min Width (0=off)", "number", 0.0, 0, 1e6, 0.1, Group: "Tolerance", Description: "Min Width (0=off) (minWidth) parameter."),
                new("maxWidth", "Max Width (0=off)", "number", 0.0, 0, 1e6, 0.1, Group: "Tolerance", Description: "Max Width (0=off) (maxWidth) parameter."),
                new("subpixelEdge", "Grayscale Subpixel Refinement", "boolean", true, Group: "Measurement", Description: "Grayscale Subpixel Refinement (subpixelEdge) parameter.")
            ],
            "Measure arc-length-sampled normal widths along region skeleton paths with junction/endpoint/hole invalidation and optional grayscale subpixel refinement.",
            "builtin",
            Capabilities: new VisionToolCapabilities(SupportsParallel: true, Deterministic: true, ExecutionMode: VisionExecutionMode.WorkflowCore),
            Actions: []),
        new(
            "defect.deformationField",
            "Local Deformation Field",
            "Defect",
            [
                new("exec", VisionDataType.Control),
                new("image", VisionDataType.Image),
                new("reference", VisionDataType.Image),
                new("mask", VisionDataType.Image, Required: false),
                new("initialTransform", VisionDataType.Transform2D, Required: false)
            ],
            [
                new("dxMap", VisionDataType.Image),
                new("dyMap", VisionDataType.Image),
                new("validMask", VisionDataType.Image),
                new("confidenceMap", VisionDataType.Image),
                new("maxDisplacement", VisionDataType.Double),
                new("p95Displacement", VisionDataType.Double),
                new("deformationRegion", VisionDataType.Region),
                new("overlayImage", VisionDataType.Image),
                new("diagnostics", VisionDataType.String),
                new("next", VisionDataType.Control)
            ],
            [
                new("gridStep", "Grid Step (px)", "number", 8, 1, 128, 1, Unit: "px", Group: "Sampling", Description: "Grid Step (px) (gridStep) parameter.") { Integer = true },
                new("windowSize", "Window Size (odd px)", "number", 21, 5, 101, 2, Unit: "px", Group: "Sampling", Description: "Window Size (odd px) (windowSize) parameter.") { Integer = true },
                new("maxShift", "Max Search Shift (px)", "number", 8, 1, 64, 1, Unit: "px", Group: "Sampling", Description: "Max Search Shift (px) (maxShift) parameter.") { Integer = true },
                new("minTexture", "Min Texture StdDev", "number", 5.0, 0, 255, 0.5, Group: "Quality", Description: "Min Texture StdDev (minTexture) parameter."),
                new("maxForwardBackwardError", "Max Forward-Backward Error (px)", "number", 1.0, 0.05, 20, 0.1, Unit: "px", Group: "Quality", Description: "Max Forward-Backward Error (px) (maxForwardBackwardError) parameter."),
                new("minNccScore", "Min NCC Score", "number", 0.4, 0, 1, 0.05, Group: "Quality", Description: "Min NCC Score (minNccScore) parameter."),
                new("deformationThresholdPx", "Deformation Threshold (px)", "number", 1.0, 0.05, 100, 0.1, Unit: "px", Group: "Defect", Description: "Deformation Threshold (px) (deformationThresholdPx) parameter.")
            ],
            "Detect 2D in-plane local deformation field via NCC grid search, subpixel peak refinement, and forward-backward consistency filtering.",
            "builtin",
            Capabilities: new VisionToolCapabilities(SupportsParallel: true, Deterministic: true, ExecutionMode: VisionExecutionMode.WorkflowCore),
            Actions: []),
        new(
            "defect.periodicTexture",
            "Periodic Texture Defect",
            "Defect",
            [
                new("exec", VisionDataType.Control),
                new("image", VisionDataType.Image),
                new("roi", VisionDataType.Roi, Required: false)
            ],
            [
                new("periodPx", VisionDataType.Double),
                new("orientationDeg", VisionDataType.Double),
                new("phaseMap", VisionDataType.Image),
                new("residualImage", VisionDataType.Image),
                new("defectRegion", VisionDataType.Region),
                new("validMask", VisionDataType.Image),
                new("reliable", VisionDataType.Boolean),
                new("decision", VisionDataType.String),
                new("diagnostics", VisionDataType.String),
                new("next", VisionDataType.Control)
            ],
            [
                new("minPeriodPx", "Min Period (px)", "number", 4.0, 2, 512, 1, Unit: "px", Group: "Spectrum", Description: "Min Period (px) (minPeriodPx) parameter."),
                new("maxPeriodPx", "Max Period (px)", "number", 64.0, 3, 512, 1, Unit: "px", Group: "Spectrum", Description: "Max Period (px) (maxPeriodPx) parameter."),
                new("minAngleDeg", "Min Angle (deg)", "number", -90.0, -90, 90, 1, Unit: "deg", Group: "Spectrum", Description: "Min Angle (deg) (minAngleDeg) parameter."),
                new("maxAngleDeg", "Max Angle (deg)", "number", 90.0, -90, 90, 1, Unit: "deg", Group: "Spectrum", Description: "Max Angle (deg) (maxAngleDeg) parameter."),
                new("minPeakRatio", "Min Peak Ratio", "number", 0.25, 0, 1, 0.05, Group: "Quality", Description: "Min Peak Ratio (minPeakRatio) parameter."),
                new("residualThreshold", "Residual Threshold", "number", 25.0, 1, 255, 1, Group: "Defect", Description: "Residual Threshold (residualThreshold) parameter."),
                new("minPeriodsRequired", "Min Periods Required", "number", 4, 2, 100, 1, Group: "Quality", Description: "Min Periods Required (minPeriodsRequired) parameter.") { Integer = true }
            ],
            "Estimate fundamental period & orientation jointly via FFT + autocorrelation (avoiding harmonics), build local neighbor median template, and detect broken/missing/phase-shifted periodic texture defects.",
            "builtin",
            Capabilities: new VisionToolCapabilities(SupportsParallel: true, Deterministic: true, ExecutionMode: VisionExecutionMode.WorkflowCore, SupportsRoi: true),
            Actions: []),
        new(
            "surface.photometricStereo",
            "Photometric Stereo Surface",
            "Surface",
            [
                new("exec", VisionDataType.Control),
                new("frameSet", VisionDataType.FrameSet),
                new("lightsJson", VisionDataType.String, Required: false),
                new("darkField", VisionDataType.Image, Required: false),
                new("roi", VisionDataType.Roi, Required: false)
            ],
            [
                new("normalX", VisionDataType.Image),
                new("normalY", VisionDataType.Image),
                new("normalZ", VisionDataType.Image),
                new("albedo", VisionDataType.Image),
                new("residual", VisionDataType.Image),
                new("validMask", VisionDataType.Image),
                new("confidenceMap", VisionDataType.Image),
                new("conditionNumber", VisionDataType.Double),
                new("validRatio", VisionDataType.Double),
                new("diagnostics", VisionDataType.String),
                new("next", VisionDataType.Control)
            ],
            [
                new("lightsJson", "Lights Calibration JSON", "text", "", Group: "Calibration", Description: "Lights Calibration JSON (lightsJson) parameter.") { OverriddenByPorts = ["lightsJson"] },
                new("saturationThreshold", "Saturation Threshold", "number", 250, 1, 65535, 1, Group: "Quality", Description: "Saturation Threshold (saturationThreshold) parameter."),
                new("shadowThreshold", "Shadow Threshold", "number", 5, 0, 65535, 1, Group: "Quality", Description: "Shadow Threshold (shadowThreshold) parameter."),
                new("maxResidual", "Max Normalized Residual", "number", 0.20, 0.01, 2.0, 0.01, Group: "Quality", Description: "Max Normalized Residual (maxResidual) parameter."),
                new("minValidDirections", "Min Valid Light Directions", "number", 3, 3, 16, 1, Group: "Quality", Description: "Min Valid Light Directions (minValidDirections) parameter.") { Integer = true },
                new("maxConditionNumber", "Max Light Matrix Condition Number", "number", 50.0, 1.0, 1000.0, 1.0, Group: "Calibration", Description: "Max Light Matrix Condition Number (maxConditionNumber) parameter."),
                new("bitDepth", "Bit Depth", "number", 0, 0, 16, 1, Group: "Quality", Description: "Input bit depth override (0 = auto from frame set).") { Integer = true },
                new("uint16Alignment", "UInt16 Alignment", "select", "auto", Group: "Quality", Options:
                [
                    new("Auto (metadata first)", "auto"),
                    new("Low / LSB aligned", "low"),
                    new("High / MSB aligned", "high")
                ], Description: "Alignment of 10/12-bit camera data stored in a 16-bit container. Auto prefers frame/image metadata and falls back to low alignment.")
            ],
            "Photometric stereo surface normal and albedo reconstruction from calibrated multi-light FrameSet with dark-field subtraction, light matrix rank/condition check, and shadow/saturation masking.",
            "builtin",
            Capabilities: new VisionToolCapabilities(SupportsParallel: true, Deterministic: true, ExecutionMode: VisionExecutionMode.WorkflowCore, SupportsRoi: true),
            Actions: []),
        new(
            "image.multiFrameSuperResolution",
            "Multi-Frame Super Resolution (Experimental 2x)",
            "Preprocess",
            [
                new("exec", VisionDataType.Control),
                new("frameSet", VisionDataType.FrameSet),
                new("transformsJson", VisionDataType.String, Required: false)
            ],
            [
                new("image", VisionDataType.Image),
                new("samplingCoverageMap", VisionDataType.Image),
                new("validMask", VisionDataType.Image),
                new("backProjectionResidual", VisionDataType.Double),
                new("degraded", VisionDataType.Boolean),
                new("degradeReason", VisionDataType.String),
                new("coordinateScaleNote", VisionDataType.String),
                new("diagnostics", VisionDataType.String),
                new("next", VisionDataType.Control)
            ],
            [
                new("transformsJson", "Frame Shifts JSON", "text", "", Group: "Registration", Description: "Frame Shifts JSON (transformsJson) parameter.") { OverriddenByPorts = ["transformsJson"] },
                new("maxIterations", "Max Back-Projection Iterations", "number", 8, 1, 50, 1, Group: "Reconstruction", Description: "Max Back-Projection Iterations (maxIterations) parameter.") { Integer = true },
                new("minPhaseSpread", "Min Subpixel Phase Spread", "number", 0.15, 0.01, 0.9, 0.05, Group: "Quality", Description: "Min Subpixel Phase Spread (minPhaseSpread) parameter."),
                new("maxMotionOutlierRatio", "Max Motion Outlier Ratio", "number", 0.25, 0.01, 1.0, 0.05, Group: "Quality", Description: "Max Motion Outlier Ratio (maxMotionOutlierRatio) parameter."),
                new("maxPixelsBudget", "Max Output Pixels Budget", "number", 4000000, 1000, 64000000, 10000, Group: "Limits", Description: "Max Output Pixels Budget (maxPixelsBudget) parameter.") { Integer = true }
            ],
            "Experimental 2x static planar multi-frame super resolution (4-8 frames) with phase diversity check, motion rejection, iterative back-projection, and explicit coordinate scale notice.",
            "builtin",
            Capabilities: new VisionToolCapabilities(SupportsParallel: true, Deterministic: true, ExecutionMode: VisionExecutionMode.WorkflowCore),
            Actions: [])
    ];
}
