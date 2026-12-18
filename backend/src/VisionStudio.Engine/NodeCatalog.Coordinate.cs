namespace VisionStudio.Engine;

public static partial class BuiltInNodeCatalog
{
    private static NodeCatalogItem[] CoordinateItems =>
    [
        new(
            "coordinate.transformPoint",
            "Transform Pixel Point to Coordinate",
            "Coordinate",
            [ExecIn, new("point", VisionDataType.Point2D), new("transform", VisionDataType.Transform2D), new("sourceImageId", VisionDataType.String, Required: false)],
            [new("point", VisionDataType.CoordinatePoint2D), new("x", VisionDataType.Double), new("y", VisionDataType.Double), new("frame", VisionDataType.String), new("unit", VisionDataType.String), new("sourceImageId", VisionDataType.String), new("sourcePixelX", VisionDataType.Double), new("sourcePixelY", VisionDataType.Double), new("transformId", VisionDataType.String), new("provenanceComplete", VisionDataType.Boolean, Required: false), new("coordinateJson", VisionDataType.String, Required: false), new("diagnostics", VisionDataType.String), Next],
            [
                new("sourceImageId", "Source Image ID", "text", "unattributed", Description: "Provenance identifier for the source image; a connected sourceImageId port takes precedence. Required to distinguish equal pixels from different cameras/ROIs."),
                new("timestamp", "Timestamp (UTC)", "text", "", Group: "Metadata", Description: "Optional ISO-8601 UTC acquisition timestamp stamped on the emitted unified coordinate; empty leaves it unset.")
            ],
            "Pixel-to-frame point transform: maps an image-space Point2D (pixels) through a validated Transform2D into a frame/unit-aware CoordinatePoint2D. Outputs retain sourceImageId, source pixel coordinates and transformId; rejects non-finite/out-of-range results and singular transforms. Use coordinate.transformCoordinatePoint to transform an already frame-aware CoordinatePoint2D between engineering frames.",
            "builtin"),
        new(
            "coordinate.transformPoint3D",
            "Transform 3D Point",
            "Coordinate",
            [ExecIn, new("point", VisionDataType.CoordinatePoint3D), new("transform", VisionDataType.Transform3D), new("sourceImageId", VisionDataType.String, Required: false)],
            [new("point", VisionDataType.CoordinatePoint3D), new("x", VisionDataType.Double), new("y", VisionDataType.Double), new("z", VisionDataType.Double), new("frame", VisionDataType.String), new("unit", VisionDataType.String), new("transformId", VisionDataType.String, Required: false), new("coordinateJson", VisionDataType.String, Required: false), new("diagnostics", VisionDataType.String), Next],
            [
                new("sourceImageId", "Source Image ID", "text", "unattributed", Description: "Provenance identifier recorded in diagnostics; a connected sourceImageId port takes precedence.") { OverriddenByPorts = ["sourceImageId"] }
            ],
            "Transform a frame-aware 3D point through a rigid row-major Transform3D. Requires exact source-frame and translation-unit matches, validates the 4x4 rigid transform (homogeneous/orthogonality/determinant residuals) with stable error codes, and emits target coordinates plus frame, unit, transformId and JSON diagnostics.",
            "builtin"),
        new(
            "coordinate.transformLine",
            "Transform Line",
            "Coordinate",
            [ExecIn, new("line", VisionDataType.Line2D), new("transform", VisionDataType.Transform2D)],
            [new("line", VisionDataType.CoordinateLine2D), new("length", VisionDataType.Measurement), new("lengthValue", VisionDataType.Double), new("angleDeg", VisionDataType.Double), new("frame", VisionDataType.String), new("unit", VisionDataType.String), new("diagnostics", VisionDataType.String), Next],
            [
                new("minLength", "Min Length (0=off)", "number", 0, 0, 1e9, 0.001, Description: "Optional minimum transformed length gate; 0 disables."),
                ],
            "Transform both endpoints of a pixel Line2D into a coordinate-aware line. minLength is evaluated after transformation in target units; diagnostics record both lengths, Start->End order and the (-180,180] angle interval. Degenerate input or output fails.",
            "builtin"),
        new(
            "coordinate.transformPose",
            "Transform Pixel Pose to Coordinate",
            "Coordinate",
            [ExecIn, new("pose", VisionDataType.Pose2D), new("transform", VisionDataType.Transform2D)],
            [new("pose", VisionDataType.CoordinatePose2D), new("x", VisionDataType.Double), new("y", VisionDataType.Double), new("thetaDeg", VisionDataType.Double), new("frame", VisionDataType.String), new("unit", VisionDataType.String), new("handednessChanged", VisionDataType.Boolean, Required: false), new("coordinateJson", VisionDataType.String, Required: false), new("diagnostics", VisionDataType.String), Next],
            [
                new("allowReflection", "Allow Mirrored Transform", "boolean", false, Description: "Off by default: a transform with a negative determinant mirrors orientation and is rejected. Enable only when the mirror is intentional (for example a documented axis flip)."),
                new("timestamp", "Timestamp (UTC)", "text", "", Group: "Metadata", Description: "Optional ISO-8601 UTC acquisition timestamp stamped on the emitted unified coordinate; empty leaves it unset."),
                ],
            "Pixel-to-frame pose transform: transforms an image-space Pose2D (X/Y/theta) and its local orientation into a named target frame as a CoordinatePose2D through a validated Transform2D. Orientation is the normalized Jacobian local-X-axis mapping (correct for shear/nonuniform scale); diagnostics identify rigid vs non-rigid distortion, handedness (mirror) changes, and retain source pixels/transform ID. Mirrored transforms are rejected unless allowReflection=true. Use coordinate.transformCoordinatePose to transform an already frame-aware CoordinatePose2D between engineering frames.",
            "builtin"),
        new(
            "coordinate.point",
            "Coordinate Point",
            "Coordinate",
            [ExecIn, new("x", VisionDataType.Double, Required: false), new("y", VisionDataType.Double, Required: false), new("tree", VisionDataType.FrameTree2D, Required: false)],
            [new("point", VisionDataType.CoordinatePoint2D), new("x", VisionDataType.Double), new("y", VisionDataType.Double), new("frame", VisionDataType.String), new("unit", VisionDataType.String), new("frameValidation", VisionDataType.String, Required: false), new("coordinateJson", VisionDataType.String, Required: false), new("frameContractJson", VisionDataType.String, Required: false), new("diagnostics", VisionDataType.String), Next],
            [
                new("x", "X", "number", 20, -1000000, 1000000, 0.001, Unit: "target", Group: "Point", Description: "Used when the X input is not connected.") { OverriddenByPorts = ["x"] },
                new("y", "Y", "number", 10, -1000000, 1000000, 0.001, Unit: "target", Group: "Point", Description: "Used when the Y input is not connected.") { OverriddenByPorts = ["y"] },
                new("frame", "Frame", "text", "Workpiece", Group: "Point", Description: "Must be non-empty. When a frame tree is connected, the name must exist on that tree. There is no global frame registry."),
                new("unit", "Unit", "select", "mm", Options: [new("mm", "mm"), new("cm", "cm"), new("m", "m")], Group: "Point", Description: "Mechanical length unit carried on the point (mm default; cm/m). Use px only in image-space nodes; switching unit does not convert values."),
                new("requireVerifiedFrame", "Require Verified Frame", "boolean", false, Group: "Point", Description: "When enabled, publishing fails if no frame tree is connected (frameValidation=unverified). Off by default so offline/debug recipes can still emit points."),
                new("timestamp", "Timestamp (UTC)", "text", "", Group: "Metadata", Description: "Optional ISO-8601 UTC acquisition timestamp stamped on the unified coordinate; empty leaves it unset."),
                new("valid", "Valid", "boolean", true, Group: "Metadata", Description: "Validity flag carried on the coordinate. Invalid coordinates are stamped, not silently repaired; downstream geometry decides whether to reject them."),
                new("sigmaX", "Sigma X", "number", 0, 0, 1e9, 0.001, Unit: "target", Group: "Metadata", Description: "1-sigma positional uncertainty along X in the point unit; 0 means unknown."),
                new("sigmaY", "Sigma Y", "number", 0, 0, 1e9, 0.001, Unit: "target", Group: "Metadata", Description: "1-sigma positional uncertainty along Y in the point unit; 0 means unknown."),
                new("sigmaZ", "Sigma Z", "number", 0, 0, 1e9, 0.001, Unit: "target", Group: "Metadata", Description: "1-sigma positional uncertainty along Z in the point unit; 0 for planar points."),
                new("frameContractJson", "Frame Contract JSON", "textarea", "", Group: "Metadata", Description: "Optional {name,unit,origin,xAxis,yAxis,zAxis,handedness,unitPerPixel} definition. When supplied, name/unit must match this point and the normalized contract is emitted on frameContractJson.")
            ,
                ],
            "Create a coordinate-aware reference point. Optional X/Y inputs override the constants so a match or detection can drive the point. Values must be finite. Without a tree the frame is marked unverified in diagnostics; a connected tree marks it verified and rejects unknown frames.",
            "builtin"),
        new(
            "coordinate.point3D",
            "Coordinate Point 3D",
            "Coordinate",
            [ExecIn, new("x", VisionDataType.Double, Required: false), new("y", VisionDataType.Double, Required: false), new("z", VisionDataType.Double, Required: false), new("tree", VisionDataType.FrameTree2D, Required: false)],
            [new("point", VisionDataType.CoordinatePoint3D), new("x", VisionDataType.Double), new("y", VisionDataType.Double), new("z", VisionDataType.Double),
             new("magnitude", VisionDataType.Double), new("xyMagnitude", VisionDataType.Double),
             new("azimuthDeg", VisionDataType.Double), new("azimuthDefined", VisionDataType.Boolean), new("elevationDeg", VisionDataType.Double),
             new("frame", VisionDataType.String), new("unit", VisionDataType.String), new("frameValidation", VisionDataType.String, Required: false), new("coordinateJson", VisionDataType.String, Required: false), new("frameContractJson", VisionDataType.String, Required: false), new("diagnostics", VisionDataType.String), Next],
            [
                new("x", "X", "number", 0, -1000000, 1000000, 0.001, Unit: "target", Group: "Point", Description: "X in the named frame. Optional X input overrides this constant; must be finite within +/-1e9.") { OverriddenByPorts = ["x"] },
                new("y", "Y", "number", 0, -1000000, 1000000, 0.001, Unit: "target", Group: "Point", Description: "Y in the named frame. Optional Y input overrides this constant; must be finite within +/-1e9.") { OverriddenByPorts = ["y"] },
                new("z", "Z", "number", 0, -1000000, 1000000, 0.001, Unit: "target", Group: "Point", Description: "Z in the named frame. Optional Z input overrides this constant; must be finite within +/-1e9.") { OverriddenByPorts = ["z"] },
                new("frame", "Frame", "text", "Workpiece", Group: "Point", Description: "Non-empty frame name stamped on the CoordinatePoint3D. There is no global registry; downstream transforms must match this name."),
                new("unit", "Unit", "select", "mm", Options: [new("mm", "mm"), new("cm", "cm"), new("m", "m")], Group: "Point", Description: "Length unit carried with the point. Downstream transforms must use the same unit."),
                new("requireVerifiedFrame", "Require Verified Frame", "boolean", false, Group: "Point", Description: "When enabled, publishing fails if no frame tree is connected (frameValidation=unverified). Off by default so offline/debug recipes can still emit points."),
                new("timestamp", "Timestamp (UTC)", "text", "", Group: "Metadata", Description: "Optional ISO-8601 UTC acquisition timestamp stamped on the unified coordinate; empty leaves it unset."),
                new("valid", "Valid", "boolean", true, Group: "Metadata", Description: "Validity flag carried on the coordinate; invalid values are stamped, not silently repaired."),
                new("sigmaX", "Sigma X", "number", 0, 0, 1e9, 0.001, Unit: "target", Group: "Metadata", Description: "1-sigma positional uncertainty along X in the point unit; 0 means unknown."),
                new("sigmaY", "Sigma Y", "number", 0, 0, 1e9, 0.001, Unit: "target", Group: "Metadata", Description: "1-sigma positional uncertainty along Y in the point unit; 0 means unknown."),
                new("sigmaZ", "Sigma Z", "number", 0, 0, 1e9, 0.001, Unit: "target", Group: "Metadata", Description: "1-sigma positional uncertainty along Z in the point unit; 0 means unknown."),
                new("frameContractJson", "Frame Contract JSON", "textarea", "", Group: "Metadata", Description: "Optional {name,unit,origin,xAxis,yAxis,zAxis,handedness,unitPerPixel} definition. When supplied, name/unit must match this point and the normalized contract is emitted on frameContractJson.")
            ,
                ],
            "Create a frame-aware 3D coordinate point. Optional X/Y/Z inputs override constants. Emits magnitude, XY magnitude, azimuth and elevation (deg) plus JSON diagnostics. Coordinates must be finite within +/-1e9; frame must be non-empty; unit is mm/cm/m.",
            "builtin"),
        new(
            "coordinate.distance",
            "Coordinate Distance",
            "Coordinate",
            [ExecIn, new("pointA", VisionDataType.CoordinatePoint2D), new("pointB", VisionDataType.CoordinatePoint2D)],
            [new("measurement", VisionDataType.Measurement), new("distance", VisionDataType.Double), new("dx", VisionDataType.Double), new("dy", VisionDataType.Double), new("coincident", VisionDataType.Boolean, Required: false), new("diagnostics", VisionDataType.String), Next],
            [

                new("metric", "Distance Metric", "select", "euclidean", Options: [new("Euclidean", "euclidean"), new("Manhattan", "manhattan")], Description: "Distance metric between the two coordinate points; both keep signed dx/dy."),
                new("coincidenceTolerance", "Coincidence Tolerance (0=exact)", "number", 0, 0, 1e9, 0.001, Description: "Distances at or below this value are reported as coincident. 0 means coincident only when the distance is exactly zero, so the flag can never contradict the distance."),
                ],
            "Distance between two frame-aware points, only when frame and unit match exactly. dx=B.x-A.x and dy=B.y-A.y; Measurement retains start/end/metric. Mismatch diagnostics list both frames/units and the mismatch type; no automatic conversion.",
            "builtin"),
        new(
            "coordinate.transformConstant",
            "Constant Transform",
            "Coordinate",
            [ExecIn],
            [new("transform", VisionDataType.Transform2D), new("x", VisionDataType.Double), new("y", VisionDataType.Double), new("angleDeg", VisionDataType.Double), new("sourceFrame", VisionDataType.String), new("targetFrame", VisionDataType.String), new("unit", VisionDataType.String), new("diagnostics", VisionDataType.String), Next],
            [
                new("sourceFrame", "Source Frame", "text", "Workpiece", Group: "Frames", Description: "Frame the transform maps from; must be non-empty."),
                new("targetFrame", "Target Frame", "text", "RobotBase", Group: "Frames", Description: "Frame the transform maps to; must be non-empty."),
                new("unit", "Unit", "select", "mm", Options:
                [
                    new("Pixels (px)", "px"), new("mm", "mm"), new("cm", "cm"), new("m", "m")
                ], Group: "Frames", Description: "Use px for image-space transforms used by image.warpAffine or caliper measurement; use mm/cm/m for engineering coordinates."),
                new("x", "X Translation", "number", 0, -1000000, 1000000, 0.001, Unit: "unit", Group: "Rigid Transform", Description: "Finite translation along the target frame X axis."),
                new("y", "Y Translation", "number", 0, -1000000, 1000000, 0.001, Unit: "unit", Group: "Rigid Transform", Description: "Finite translation along the target frame Y axis."),
                new("angleDeg", "Rotation", "number", 0, -3600, 3600, 0.001, Unit: "deg", Group: "Rigid Transform", Description: "Finite counter-clockwise rotation in degrees.")
            ,
                ],
            "Create a rigid 2D transform between named engineering or pixel frames. The single unit is shared by source and target (same-unit only). Angles are normalized to (-180,180] while diagnostics retain the raw input.",
            "builtin"),
        new(
            "coordinate.transformInverse",
            "Inverse Transform",
            "Coordinate",
            [ExecIn, new("transform", VisionDataType.Transform2D)],
            [new("transform", VisionDataType.Transform2D), new("sourceFrame", VisionDataType.String), new("targetFrame", VisionDataType.String), new("determinant", VisionDataType.Double), new("inputDeterminant", VisionDataType.Double), new("roundTripResidual", VisionDataType.Double, Required: false), new("diagnostics", VisionDataType.String), Next],
            [

                ],
            "Invert a Transform2D (including non-rigid affine) and swap source/target frame and units. Scale-aware determinant and condition-number gates reject singular/ill-conditioned inputs; diagnostics include matrices, determinants, threshold, type and active column-vector convention.",
            "builtin", TransformFrames: new(NodeTransformFramePolicy.Invert, PrimaryPort: "transform")),
        new(
            "coordinate.transformCompose",
            "Compose Transform",
            "Coordinate",
            [ExecIn, new("transformA", VisionDataType.Transform2D), new("transformB", VisionDataType.Transform2D)],
            [new("transform", VisionDataType.Transform2D), new("sourceFrame", VisionDataType.String), new("targetFrame", VisionDataType.String), new("viaFrame", VisionDataType.String, Required: false), new("determinant", VisionDataType.Double), new("conditionNumber", VisionDataType.Double, Required: false), new("diagnostics", VisionDataType.String), Next],
            [

                new("order", "Compose Order", "select", "outerInner", Options: [new("Outer*Inner", "outerInner"), new("Inner*Outer", "innerOuter")], Description: "Matrix multiply order when composing transforms."),
                ],
            "Compose A:S->M with B:M->T to produce S->T, enforcing frame/unit compatibility and rejecting singular or non-finite transforms. order=outerInner (default) runs Compose(A,B) and requires A.target == B.source; order=innerOuter runs Compose(B,A) and requires B.target == A.source. For image geometry with the default order, compose roi.transform (ReferenceImage->CurrentImage) as A with image.crop (CurrentImage->CropImage) as B. Emits the actual viaFrame, determinants, condition numbers, input matrices and JSON diagnostics.",
            "builtin", TransformFrames: new(NodeTransformFramePolicy.Compose, PrimaryPort: "transformA", SecondaryPort: "transformB")),
        new(
            "coordinate.frameTree",
            "Frame Tree",
            "Coordinate",
            [ExecIn],
            [new("tree", VisionDataType.FrameTree2D), new("transformCount", VisionDataType.Integer), new("frameCount", VisionDataType.Integer), new("frames", VisionDataType.String), new("diagnostics", VisionDataType.String), Next],
            [
                new("transformsJson", "Transforms JSON", "textarea", "[]",
                    Group: "Frame Tree",
                    Description: "Versioned schema {schemaVersion:1,transforms:[{sourceFrame,targetFrame,unit,x,y,angleDeg}]}; legacy bare arrays are accepted. Identical duplicate edges are deduplicated; conflicting edges fail.")
            ,

                ],
            "Build a bidirectional frame graph from validated rigid transforms. Identical duplicate edges are idempotently removed; conflicting edges fail. The frames output is a JSON array. Equal-length resolve paths choose the lexicographically smallest path and diagnostics list candidates.",
            "builtin"),
        new(
            "coordinate.frameResolve",
            "Resolve Frame Transform",
            "Coordinate",
            [ExecIn, new("tree", VisionDataType.FrameTree2D)],
            [new("transform", VisionDataType.Transform2D), new("path", VisionDataType.String), new("hopCount", VisionDataType.Integer), new("sourceFrame", VisionDataType.String), new("targetFrame", VisionDataType.String), new("diagnostics", VisionDataType.String), Next],
            [
                new("sourceFrame", "Source Frame", "text", "Workpiece", Group: "Resolve", Description: "Frame to resolve from; must exist in the frame tree."),
                new("targetFrame", "Target Frame", "text", "RobotBase", Group: "Resolve", Description: "Frame to resolve to; an unreachable target fails deterministically.")
            ,

                ],
            "Resolve the shortest transform path in a FrameTree2D, automatically using inverse edges. Equal-length paths choose the lexicographically smallest and diagnostics list candidates. sourceFrame=targetFrame returns a zero-hop identity; unknown frames and no-path failures list available frames.",
            "builtin"),
        new(
            "coordinate.pose",
            "Coordinate Pose",
            "Coordinate",
            [ExecIn, new("x", VisionDataType.Double, Required: false), new("y", VisionDataType.Double, Required: false), new("thetaDeg", VisionDataType.Double, Required: false), new("tree", VisionDataType.FrameTree2D, Required: false)],
            [new("pose", VisionDataType.CoordinatePose2D), new("x", VisionDataType.Double), new("y", VisionDataType.Double), new("thetaDeg", VisionDataType.Double), new("frame", VisionDataType.String), new("unit", VisionDataType.String), new("frameValidation", VisionDataType.String, Required: false), new("coordinateJson", VisionDataType.String, Required: false), new("frameContractJson", VisionDataType.String, Required: false), new("diagnostics", VisionDataType.String), Next],
            [
                new("x", "X", "number", 500, -1000000, 1000000, 0.001, Group: "Pose", Description: "Used when the X input is not connected.") { OverriddenByPorts = ["x"] },
                new("y", "Y", "number", 200, -1000000, 1000000, 0.001, Group: "Pose", Description: "Used when the Y input is not connected.") { OverriddenByPorts = ["y"] },
                new("thetaDeg", "Theta", "number", 0, -3600, 3600, 0.001, Unit: "deg", Group: "Pose", Description: "Used when the theta input is not connected. The output angle is normalized to (-180, 180].") { OverriddenByPorts = ["thetaDeg"] },
                new("frame", "Frame", "text", "RobotBase", Group: "Pose", Description: "Must be non-empty. When a frame tree is connected, the name must exist on that tree. There is no global frame registry."),
                new("unit", "Unit", "select", "mm", Options: [new("mm", "mm"), new("cm", "cm"), new("m", "m")], Group: "Pose", Description: "Length unit stamped on the pose; it does not convert the numeric X/Y values."),
                new("requireVerifiedFrame", "Require Verified Frame", "boolean", false, Group: "Pose", Description: "When enabled, publishing fails if no frame tree is connected (frameValidation=unverified). Off by default so offline/debug recipes can still emit poses."),
                new("timestamp", "Timestamp (UTC)", "text", "", Group: "Metadata", Description: "Optional ISO-8601 UTC acquisition timestamp stamped on the unified coordinate; empty leaves it unset."),
                new("valid", "Valid", "boolean", true, Group: "Metadata", Description: "Validity flag carried on the coordinate; invalid values are stamped, not silently repaired."),
                new("sigmaX", "Sigma X", "number", 0, 0, 1e9, 0.001, Unit: "target", Group: "Metadata", Description: "1-sigma positional uncertainty along X in the pose unit; 0 means unknown."),
                new("sigmaY", "Sigma Y", "number", 0, 0, 1e9, 0.001, Unit: "target", Group: "Metadata", Description: "1-sigma positional uncertainty along Y in the pose unit; 0 means unknown."),
                new("sigmaZ", "Sigma Z", "number", 0, 0, 1e9, 0.001, Unit: "target", Group: "Metadata", Description: "1-sigma positional uncertainty along Z in the pose unit; 0 for planar poses."),
                new("frameContractJson", "Frame Contract JSON", "textarea", "", Group: "Metadata", Description: "Optional {name,unit,origin,xAxis,yAxis,zAxis,handedness,unitPerPixel} definition. When supplied, name/unit must match this pose and the normalized contract is emitted on frameContractJson.")
            ,
                ],
            "Create a frame-aware 2D pose. Optional X/Y/theta inputs override the constants so a match result can drive the pose. Values must be finite and theta is normalized to (-180, 180]. Without a tree the frame is marked unverified in diagnostics; a connected tree marks it verified and rejects unknown frames.",
            "builtin"),
        new(
            "coordinate.poseToTransform",
            "Pose to Transform",
            "Coordinate",
            [ExecIn, new("pose", VisionDataType.CoordinatePose2D), new("tree", VisionDataType.FrameTree2D, Required: false)],
            [new("transform", VisionDataType.Transform2D), new("x", VisionDataType.Double), new("y", VisionDataType.Double), new("thetaDeg", VisionDataType.Double), new("sourceFrame", VisionDataType.String), new("targetFrame", VisionDataType.String), new("unit", VisionDataType.String), new("frameValidation", VisionDataType.String, Required: false), new("diagnostics", VisionDataType.String), Next],
            [new("sourceFrame", "Source Frame", "text", "Tool", Group: "Frames", Description: "Child/tool frame named by the new transform; must differ from the pose frame."),

                ],
            "Interpret a pose expressed in its parent frame as a rigid transform from Source Frame to that parent frame, rejecting a source frame equal to the pose frame. Useful for dynamic Tool->RobotBase transforms. Emits scalars, frames, determinant and JSON diagnostics.",
            "builtin"),
        new(
            "coordinate.transformCoordinatePoint",
            "Transform Coordinate Point (Frame to Frame)",
            "Coordinate",
            [ExecIn, new("point", VisionDataType.CoordinatePoint2D), new("transform", VisionDataType.Transform2D)],
            [new("point", VisionDataType.CoordinatePoint2D), new("x", VisionDataType.Double), new("y", VisionDataType.Double), new("frame", VisionDataType.String), new("unit", VisionDataType.String), new("sourceFrame", VisionDataType.String), new("determinant", VisionDataType.Double), new("conditionNumber", VisionDataType.Double, Required: false), new("coordinateJson", VisionDataType.String, Required: false), new("diagnostics", VisionDataType.String), Next],
            [
                ],
            "Frame-to-frame point transform: transforms a frame-aware CoordinatePoint2D through an engineering-frame Transform2D into another CoordinatePoint2D, verifying frame and unit compatibility. Mismatch diagnostics list both frame/unit values; transformed coordinates are finite and bounded, with input/output, determinant and a scale-aware condition-number gate recorded. Use coordinate.transformPoint for raw image-space Point2D input.",
            "builtin"),
        new(
            "coordinate.transformCoordinatePose",
            "Transform Coordinate Pose (Frame to Frame)",
            "Coordinate",
            [ExecIn, new("pose", VisionDataType.CoordinatePose2D), new("transform", VisionDataType.Transform2D)],
            [new("pose", VisionDataType.CoordinatePose2D), new("x", VisionDataType.Double), new("y", VisionDataType.Double), new("thetaDeg", VisionDataType.Double), new("frame", VisionDataType.String), new("unit", VisionDataType.String), new("conditionNumber", VisionDataType.Double, Required: false), new("coordinateJson", VisionDataType.String, Required: false), new("diagnostics", VisionDataType.String), Next],
            [],
            "Frame-to-frame pose transform: transforms a frame-aware CoordinatePose2D through an engineering-frame Transform2D into another CoordinatePose2D, verifying frame and unit compatibility. Orientation uses normalized Jacobian local-X-axis mapping; diagnostics flag shear/nonuniform-scale distortion, list both frame/unit values on mismatch, and record the condition number and Jacobian columns. Degenerate or ill-conditioned Jacobians are rejected. Use coordinate.transformPose for raw image-space Pose2D input.",
            "builtin"),
    ];
}
