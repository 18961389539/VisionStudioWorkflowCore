namespace VisionStudio.Engine;

/// <summary>
/// 计量对齐与固定半径拟合（2026-10-28）。
///
/// 对照 ISO 1101 与成熟计量软件后确认的两个缺口：
/// 1) 最佳拟合对齐：<c>tolerance.profile</c> / <c>measure.contourDeviation</c> 都要求"已对齐的轮廓"，
///    但目录里没有任何节点负责把实测轮廓按最小二乘刚体对齐到理论轮廓。现场只能靠定位跟随
///    （<c>roi.transform</c>）或标定绕过，GD&T 结果直接差一个档。
/// 2) 固定半径拟合：销钉、探针、标准球、卡簧槽这类"半径已知、只求圆心"的场景，
///    <c>measure.fitCircle</c> 让半径自由浮动，弱边一多圆心就被拉偏。
///
/// 两个节点都是纯 managed 计算（不依赖 JLVision 原生对象），因为它们的价值在算法口径
/// （trimmed ICP、Kabsch 闭式解、Späth 迭代）而不是算子覆盖。
/// </summary>
public static class MeasurementAlignCatalog
{
    private static readonly PortDescriptor Exec = new("exec", VisionDataType.Control);
    private static readonly PortDescriptor Next = new("next", VisionDataType.Control);
    private static readonly PortDescriptor Diagnostics = new("diagnostics", VisionDataType.String);
    private static readonly PortDescriptor Found = new("found", VisionDataType.Boolean);

    public static IReadOnlyList<NodeCatalogItem> Items { get; } =
    [
        new("measure.bestFitAlign", "Best-Fit Alignment", "Measurement",
            [
                Exec,
                new("measured", VisionDataType.PointList),
                new("reference", VisionDataType.PointList)
            ],
            [
                new("transform", VisionDataType.Transform2D),
                new("alignedPoints", VisionDataType.PointList),
                new("rotationDeg", VisionDataType.Double),
                new("deltaX", VisionDataType.Double),
                new("deltaY", VisionDataType.Double),
                new("scale", VisionDataType.Double), new("scaleDeviation", VisionDataType.Double, Required: false),
                new("scaleGateEnabled", VisionDataType.Boolean, Required: false), new("scaleWithinTolerance", VisionDataType.Boolean, Required: false),
                new("rigidScaleEnforced", VisionDataType.Boolean, Required: false), new("reason", VisionDataType.String, Required: false),
                new("rmsError", VisionDataType.Double),
                new("maxError", VisionDataType.Double),
                new("meanError", VisionDataType.Double),
                new("reverseRmsError", VisionDataType.Double, Required: false),
                new("reverseMaxError", VisionDataType.Double, Required: false),
                new("reverseMeanError", VisionDataType.Double, Required: false),
                new("symmetricRmsError", VisionDataType.Double, Required: false),
                new("symmetricMaxError", VisionDataType.Double, Required: false),
                new("symmetricMeanError", VisionDataType.Double, Required: false),
                new("residualGateEnabled", VisionDataType.Boolean, Required: false),
                new("residualWithinTolerance", VisionDataType.Boolean, Required: false),
                new("nearestEvaluations", VisionDataType.Double, Required: false),
                new("maxNearestEvaluations", VisionDataType.Double, Required: false),
                new("evaluationBudgetExceeded", VisionDataType.Boolean, Required: false),
                new("timeBudgetExceeded", VisionDataType.Boolean, Required: false),
                new("inlierCount", VisionDataType.Integer),
                new("pointCount", VisionDataType.Integer),
                new("iterations", VisionDataType.Integer),
                new("converged", VisionDataType.Boolean),
                new("thinningMethod", VisionDataType.String, Required: false),
                new("residualHotspotsJson", VisionDataType.String, Required: false),
                Found,
                Diagnostics,
                Next
            ],
            [
                new("fitMode", "Fit Mode", "select", "rigid",
                    Options: [new("Rigid (rotation + translation)", "rigid"), new("Similarity (adds uniform scale)", "similarity")],
                    Group: "Fit", Description: "rigid is the metrology default: the part cannot grow or shrink, so scale=1 is enforced and a violation fails. similarity also solves a uniform scale, useful for thermal drift and film/print inspection, but it hides true size errors unless scaleTolerance/minScale/maxScale are set."),
                new("scaleTolerance", "Scale Tolerance (0=off)", "number", 0, 0, 1, 0.001, Group: "Fit",
                    Description: "Allowed |scale-1| in similarity mode. Independent of the residual gate, so a small RMS cannot mask a dimensionally significant zoom."),
                new("minScale", "Min Scale (0=off)", "number", 0, 0, 1000, 0.001, Group: "Fit",
                    Description: "Optional lower bound for the solved similarity scale."),
                new("maxScale", "Max Scale (0=off)", "number", 0, 0, 1000, 0.001, Group: "Fit",
                    Description: "Optional upper bound for the solved similarity scale."),
                new("trimFraction", "Trim Fraction", "number", 0.1, 0, 0.45, 0.01,
                    Group: "Fit", Description: "Share of worst correspondences dropped each iteration (trimmed ICP). 0.1 tolerates burrs and partial occlusion; 0 disables trimming and is only safe on complete, clean contours."),
                new("maxIterations", "Max Iterations", "number", 40, 1, 200, 1,
                    Group: "Fit", Description: "ICP iteration budget. Convergence is usually reached in 5..15 iterations on industrial contours."),
                new("tolerancePx", "Convergence Tolerance (px)", "number", 0.0001, 1e-9, 10, 0.0001,
                    Group: "Fit", Description: "Stop when both the incremental rotation and the incremental translation fall below this value. Smaller than the measurement resolution is pointless."),
                new("maxPoints", "Point Budget", "number", 600, 60, 1500, 20,
                    Group: "Data", Description: "Both contours are thinned to at most this many original vertices by arc length (not by input index) before matching, so short burrs and local deformation are not skipped by a stride. Cost grows with the square of this number: 600 keeps a 40-iteration fit in the tens of milliseconds."),
                new("initialRotationDeg", "Initial Rotation (deg)", "number", 0, -180, 180, 0.5, Unit: "deg",
                    Group: "Initial Alignment", Description: "Starting rotation applied before the first iteration. Needed when the part may be flipped or rotated far from the nominal, because ICP only converges to the nearest local minimum. Ignored when autoInitialRotation is on."),
                new("autoInitialRotation", "Auto Initial Rotation", "boolean", true,
                    Group: "Initial Alignment", Description: "Coarse-search a full turn in 30 deg steps before refining, and start the ICP from the best candidate. Costs one extra pass over a thinned point set and removes the most common failure: a valid part that aligns to the wrong pose because the caller did not know the angle."),
                new("maxRmsError", "Max RMS Error (0=off)", "number", 0, 0, 1000000, 0.001, Unit: "px", Group: "Residual Gate",
                    Description: "Reject the alignment when the two-way RMS residual exceeds this value. 0 disables the gate; found=false with reason=residual-exceeded."),
                new("maxMeanError", "Max Mean Error (0=off)", "number", 0, 0, 1000000, 0.001, Unit: "px", Group: "Residual Gate",
                    Description: "Reject when the mean residual exceeds this value. 0 disables the gate."),
                new("maxPointError", "Max Point Error (0=off)", "number", 0, 0, 1000000, 0.001, Unit: "px", Group: "Residual Gate",
                    Description: "Reject when any single correspondence residual exceeds this value. 0 disables the gate."),
                new("maxNearestEvaluations", "Max Nearest Evaluations", "number", 50000000, 1, 2000000000, 1000, Group: "Budget",
                    Description: "Hard budget on nearest-segment evaluations across all ICP iterations. Exceeding it fails with reason=evaluation-budget-exceeded instead of stalling the run.") { Integer = true },
                new("timeBudgetMs", "Time Budget (ms, 0=off)", "number", 0, 0, 3600000, 10, Group: "Budget",
                    Description: "Optional wall-clock budget for the whole fit. 0 disables it; exceeding it yields a budget-exceeded failure, never a silently truncated result."),
                new("closedReference", "Closed Reference", "boolean", true,
                    Group: "Data", Description: "Treat the reference polyline as a closed loop (last point connects back to the first). Turn off for open profiles such as a machined edge that does not wrap around.")
            ],
            "Rigid scale=1 is enforced; similarity mode reports scaleDeviation and gates on scaleTolerance/minScale/maxScale so a good residual cannot hide a real size error. Rigid (or similarity) best-fit alignment of a measured contour onto a reference contour, the step every GD&T node silently assumes. Trimmed ICP matches each measured point to the nearest segment of the reference polyline, drops the worst trimFraction, and solves the optimal 2D transform in closed form (Kabsch); no SVD and no randomness, so the same input always gives the same transform. Emits the transform, the aligned point list and the residual statistics BEFORE alignment is discarded — feed alignedPoints to tolerance.profile / measure.contourDeviation and the residual becomes the form error. rmsError is sqrt(mean(distance²)) over all sampled points. found requires converged=true and finite transform/residuals; non-converged or degenerate fits are rejected. Budget: measured/reference are thinned to maxPoints by arc length (thinningMethod=arcLength), so a 20k-point contour is fitted on evenly spaced original vertices, not on every pixel; residualHotspotsJson lists the ten worst post-alignment residuals with their source indices for field diagnosis.",
            "builtin"),

        new("measure.fitCircleFixedRadius", "Fixed Radius Circle Fit", "Measurement",
            [Exec, new("points", VisionDataType.PointList), new("weights", VisionDataType.NumberList, Required: false)],
            [
                new("circle", VisionDataType.Circle),
                new("centerX", VisionDataType.Double),
                new("centerY", VisionDataType.Double),
                new("radius", VisionDataType.Double),
                new("rmsError", VisionDataType.Double),
                new("maxError", VisionDataType.Double),
                new("pointCount", VisionDataType.Integer),
                new("iterations", VisionDataType.Integer),
                new("converged", VisionDataType.Boolean),
                new("withinTolerance", VisionDataType.Boolean),
                new("tooCloseCount", VisionDataType.Integer),
                new("tooFarCount", VisionDataType.Integer),
                new("minSignedError", VisionDataType.Double),
                new("maxSignedError", VisionDataType.Double),
                new("arcCoverageDeg", VisionDataType.Double),
                new("minArcCoverageDeg", VisionDataType.Double, Required: false),
                new("arcCoverageOk", VisionDataType.Boolean, Required: false),
                new("centerUncertaintyPx", VisionDataType.Double, Required: false),
                new("maxCenterUncertainty", VisionDataType.Double, Required: false),
                new("observabilityOk", VisionDataType.Boolean, Required: false),
                new("maxRadialError", VisionDataType.Double, Required: false),
                new("residualsJson", VisionDataType.String),
                new("reason", VisionDataType.String),
                new("evaluationState", VisionDataType.String),
                new("fitFound", VisionDataType.Boolean, Required: false),
                new("qualityPassed", VisionDataType.Boolean, Required: false),
                new("maxAngularGapDeg", VisionDataType.Double, Required: false),
                new("angularGapOk", VisionDataType.Boolean, Required: false),
                new("pointSpan", VisionDataType.Double, Required: false),
                new("conditionNumber", VisionDataType.Double, Required: false),
                new("centerStdDevX", VisionDataType.Double, Required: false),
                new("centerStdDevY", VisionDataType.Double, Required: false),
                new("centerRmsError", VisionDataType.Double, Required: false),
                new("centerCovariance", VisionDataType.String, Required: false),
                new("centerMaxDeviation", VisionDataType.Double, Required: false),
                new("maxCenterStep", VisionDataType.Double, Required: false),
                new("radiusBias", VisionDataType.Double, Required: false),
                new("radiusBiasStdError", VisionDataType.Double, Required: false),
                new("radiusSystematicError", VisionDataType.Boolean, Required: false),
                new("fittedFreeRadius", VisionDataType.Double, Required: false),
                new("fixedRadiusDeviation", VisionDataType.Double, Required: false),
                new("radiusConsistency", VisionDataType.Double, Required: false),
                new("freeFitAvailable", VisionDataType.Boolean, Required: false),
                new("weightedFit", VisionDataType.Boolean, Required: false),
                new("weightedPointCount", VisionDataType.Integer, Required: false),
                new("weightSum", VisionDataType.Double, Required: false),
                Found,
                Diagnostics,
                Next
            ],
            [
                new("radius", "Known Radius", "number", 50, 0.001, 10000000, 0.001, Group: "Fit",
                    Description: "The radius that must not change (pin, probe tip, standard ball, circlip groove). Unlike measure.fitCircle this value is never re-estimated, so a weak arc cannot drag the centre."),
                new("maxRmsError", "Max RMS Error", "number", 0, 0, 1000000, 0.001, Group: "Limits",
                    Description: "Optional quality gate: fail when the RMS radial residual exceeds this value. 0 disables the gate. Set it to roughly the expected edge noise."),
                new("maxRadialError", "Max Radial Error (legacy)", "number", 0, 0, 1000000, 0.001, Group: "Limits",
                    Description: "Legacy name of maxAllowedRadialError; kept for saved workflows. maxAllowedRadialError wins when both are set."),
                new("maxAllowedRadialError", "Max Allowed Radial Error", "number", 0, 0, 1000000, 0.001, Group: "Limits",
                    Description: "Optional per-point gate: fail when any single |measured - known radius| exceeds this value. 0 disables."),
                new("minArcCoverageDeg", "Min Arc Coverage", "number", 0, 0, 359, 1, Unit: "deg", Group: "Limits",
                    Description: "Reject arcs spanning less than this. Without angular coverage the centre is not observable; 0 disables the gate."),
                new("maxAngularGapDeg", "Max Angular Gap (0=off)", "number", 0, 0, 360, 1, Unit: "deg", Group: "Limits",
                    Description: "Reject when the largest angular hole between adjacent points exceeds this limit even if total coverage passes. 0 disables."),
                new("maxCenterUncertainty", "Max Centre Uncertainty (0=off)", "number", 0, 0, 1000000, 0.001, Unit: "px", Group: "Limits",
                    Description: "Reject when the propagated centre uncertainty exceeds this value. 0 disables the gate."),
                new("maxIterations", "Max Iterations", "number", 100, 1, 1000, 1, Group: "Fit",
                    Description: "Weighted Spath fixed-point iteration budget. Convergence is quadratic near the solution, so 100 is generous."),
                new("tolerancePx", "Convergence Tolerance (px)", "number", 1e-6, 1e-12, 1, 1e-7, Group: "Fit",
                    Description: "Stop when the centre moves less than this between iterations.")
            ],
            "Least-squares circle fit with a known, fixed radius: it solves for the centre only, so every input point is judged as 'too close' or 'too far' and the centre cannot drift to absorb a bad arc. Optional weights NumberList (aligned with points) weights each point; coordinates are normalized by the centroid and known radius with compensated summation before the weighted Spath iteration. Dedicated fixed-radius quality metrics include centre covariance/std-dev, centre RMS, worst centre deviation, max iteration step, radius bias/systematic-error test, and a free-fit radius comparison (fittedFreeRadius, fixedRadiusDeviation, radiusConsistency). found requires convergence and the optional RMS/radial/arc-coverage/max-angular-gap/centre-uncertainty gates; fitFound and qualityPassed separate mathematical convergence from measurement credibility. Residuals are radial distances (measured minus known radius) in input units; tooCloseCount/tooFarCount split offending points by sign and residualsJson keeps every signed residual.",
            "builtin")
    ];
}
