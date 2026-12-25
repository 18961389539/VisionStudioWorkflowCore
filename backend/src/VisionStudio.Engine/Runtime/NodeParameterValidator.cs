namespace VisionStudio.Engine.Runtime;

/// <summary>
/// Validates node input/output port bindings and numeric/coordinate-frame output contracts.
/// </summary>
public static class NodeParameterValidator
{
    public static void ValidateInputs(
        NodeDefinition node,
        NodeCatalogItem catalog,
        IReadOnlyDictionary<string, PortDescriptor> portsByName,
        IReadOnlyDictionary<string, VisionValue> inputs)
    {
        var declared = catalog.Inputs;
        for (var index = 0; index < declared.Count; index++)
        {
            var required = declared[index];
            if (required.DataType == VisionDataType.Control || !required.IsRequired(node, catalog)) continue;
            if (!inputs.ContainsKey(required.Name))
                throw new InvalidOperationException($"Required input '{node.Id}.{required.Name}' ({required.DataType}) is not connected.");
        }
        foreach (var input in inputs)
        {
            if (!portsByName.TryGetValue(input.Key, out var port))
                throw new InvalidOperationException($"Input port '{input.Key}' does not exist on node type '{node.Type}'.");
            if (!NodePortCompatibility.AreCompatible(input.Value.Type, port.DataType))
                throw new InvalidOperationException($"Runtime type mismatch on {node.Id}.{input.Key}: {input.Value.Type} -> {port.DataType}.");
        }
    }

    public static void ValidateOutputs(
        NodeDefinition node,
        NodeCatalogItem catalog,
        IReadOnlyDictionary<string, PortDescriptor> portsByName,
        IReadOnlyDictionary<string, VisionValue> outputs)
    {
        var declared = catalog.Outputs;
        for (var index = 0; index < declared.Count; index++)
        {
            var required = declared[index];
            if (required.DataType == VisionDataType.Control || !required.IsRequired(node, catalog)) continue;
            if (!outputs.ContainsKey(required.Name))
                throw new InvalidOperationException($"Executor '{node.Type}' did not return required output '{required.Name}' on node '{node.Id}'.");
        }
        foreach (var output in outputs)
        {
            if (!portsByName.TryGetValue(output.Key, out var port))
                throw new InvalidOperationException($"Executor '{node.Type}' returned undeclared output '{output.Key}'.");
            if (!NodePortCompatibility.AreCompatible(output.Value.Type, port.DataType))
                throw new InvalidOperationException($"Executor '{node.Type}' returned {output.Value.Type} on '{output.Key}', catalog declares {port.DataType}.");
            ValidateOutputNumericAndFrameContract(node.Type, node.Id, output.Key, output.Value);
        }
    }

    public static void ValidateOutputNumericAndFrameContract(string nodeType, string nodeId, string portName, VisionValue value)
    {
        void RequireFinite(double number, string label)
        {
            if (!double.IsFinite(number))
                throw new InvalidOperationException($"Node '{nodeId}' ({nodeType}) emitted non-finite value {number} on '{label}'. NaN and Infinity cannot pass downstream.");
        }

        void RequireNonEmptyFrame(string? frame, string label)
        {
            if (string.IsNullOrWhiteSpace(frame))
                throw new InvalidOperationException($"Node '{nodeId}' ({nodeType}) emitted an empty coordinate frame on '{label}'. Empty string cannot represent a missing coordinate frame.");
        }

        switch (value.Type)
        {
            case VisionDataType.Double:
                RequireFinite(value.Require<double>(portName), portName);
                break;
            case VisionDataType.Point2D:
            {
                var p = value.Require<VisionPoint2D>(portName);
                RequireFinite(p.X, $"{portName}.x");
                RequireFinite(p.Y, $"{portName}.y");
                break;
            }
            case VisionDataType.Line2D:
            {
                var l = value.Require<VisionLine2D>(portName);
                RequireFinite(l.Start.X, $"{portName}.start.x");
                RequireFinite(l.Start.Y, $"{portName}.start.y");
                RequireFinite(l.End.X, $"{portName}.end.x");
                RequireFinite(l.End.Y, $"{portName}.end.y");
                break;
            }
            case VisionDataType.Pose2D:
            {
                var pose = value.Require<VisionPose2D>(portName);
                RequireFinite(pose.X, $"{portName}.x");
                RequireFinite(pose.Y, $"{portName}.y");
                RequireFinite(pose.ThetaDeg, $"{portName}.thetaDeg");
                break;
            }
            case VisionDataType.Circle:
            {
                var c = value.Require<VisionCircle>(portName);
                RequireFinite(c.X, $"{portName}.x");
                RequireFinite(c.Y, $"{portName}.y");
                RequireFinite(c.Radius, $"{portName}.radius");
                break;
            }
            case VisionDataType.Rectangle2D:
            {
                var r = value.Require<VisionRectangle2D>(portName);
                RequireFinite(r.X, $"{portName}.x");
                RequireFinite(r.Y, $"{portName}.y");
                RequireFinite(r.Width, $"{portName}.width");
                RequireFinite(r.Height, $"{portName}.height");
                RequireFinite(r.AngleDeg, $"{portName}.angleDeg");
                break;
            }
            case VisionDataType.Transform2D:
            {
                var t = value.Require<VisionTransform2D>(portName);
                RequireNonEmptyFrame(t.SourceFrame, $"{portName}.sourceFrame");
                RequireNonEmptyFrame(t.TargetFrame, $"{portName}.targetFrame");
                foreach (var entry in t.Matrix) RequireFinite(entry, $"{portName}.matrix");
                break;
            }
            case VisionDataType.Transform3D:
            {
                var t = value.Require<VisionTransform3D>(portName);
                RequireNonEmptyFrame(t.SourceFrame, $"{portName}.sourceFrame");
                RequireNonEmptyFrame(t.TargetFrame, $"{portName}.targetFrame");
                foreach (var entry in t.Matrix) RequireFinite(entry, $"{portName}.matrix");
                break;
            }
            case VisionDataType.CoordinatePoint2D:
            {
                var p = value.Require<VisionCoordinatePoint2D>(portName);
                RequireNonEmptyFrame(p.Frame, $"{portName}.frame");
                RequireFinite(p.X, $"{portName}.x");
                RequireFinite(p.Y, $"{portName}.y");
                RequireFinite(p.Z, $"{portName}.z");
                break;
            }
            case VisionDataType.CoordinatePoint3D:
            {
                var p = value.Require<VisionCoordinatePoint3D>(portName);
                RequireNonEmptyFrame(p.Frame, $"{portName}.frame");
                RequireFinite(p.X, $"{portName}.x");
                RequireFinite(p.Y, $"{portName}.y");
                RequireFinite(p.Z, $"{portName}.z");
                break;
            }
            case VisionDataType.CoordinatePose2D:
            {
                var p = value.Require<VisionCoordinatePose2D>(portName);
                RequireNonEmptyFrame(p.Frame, $"{portName}.frame");
                RequireFinite(p.X, $"{portName}.x");
                RequireFinite(p.Y, $"{portName}.y");
                RequireFinite(p.Z, $"{portName}.z");
                RequireFinite(p.ThetaDeg, $"{portName}.thetaDeg");
                break;
            }
            case VisionDataType.CoordinatePose3D:
            {
                var p = value.Require<VisionCoordinatePose3D>(portName);
                RequireNonEmptyFrame(p.Frame, $"{portName}.frame");
                RequireFinite(p.X, $"{portName}.x");
                RequireFinite(p.Y, $"{portName}.y");
                RequireFinite(p.Z, $"{portName}.z");
                RequireFinite(p.Qw, $"{portName}.qw");
                RequireFinite(p.Qx, $"{portName}.qx");
                RequireFinite(p.Qy, $"{portName}.qy");
                RequireFinite(p.Qz, $"{portName}.qz");
                var norm = Math.Sqrt(p.Qw * p.Qw + p.Qx * p.Qx + p.Qy * p.Qy + p.Qz * p.Qz);
                if (Math.Abs(norm - 1) > 1e-6)
                    throw new InvalidOperationException($"Node '{nodeId}' ({nodeType}) emitted a non-unit quaternion (|q|={norm:0.######}) on '{portName}'. CoordinatePose3D requires a unit quaternion.");
                break;
            }
            case VisionDataType.CoordinateLine2D:
            {
                var l = value.Require<VisionCoordinateLine2D>(portName);
                RequireNonEmptyFrame(l.Start.Frame, $"{portName}.start.frame");
                RequireNonEmptyFrame(l.End.Frame, $"{portName}.end.frame");
                RequireFinite(l.Start.X, $"{portName}.start.x");
                RequireFinite(l.Start.Y, $"{portName}.start.y");
                RequireFinite(l.End.X, $"{portName}.end.x");
                RequireFinite(l.End.Y, $"{portName}.end.y");
                break;
            }
            case VisionDataType.CoordinateLine3D:
            {
                var l = value.Require<VisionCoordinateLine3D>(portName);
                RequireNonEmptyFrame(l.Start.Frame, $"{portName}.start.frame");
                RequireNonEmptyFrame(l.End.Frame, $"{portName}.end.frame");
                RequireFinite(l.Start.X, $"{portName}.start.x");
                RequireFinite(l.Start.Y, $"{portName}.start.y");
                RequireFinite(l.Start.Z, $"{portName}.start.z");
                RequireFinite(l.End.X, $"{portName}.end.x");
                RequireFinite(l.End.Y, $"{portName}.end.y");
                RequireFinite(l.End.Z, $"{portName}.end.z");
                break;
            }
            case VisionDataType.RobotTarget2D:
            {
                var target = value.Require<VisionRobotTarget2D>(portName);
                RequireNonEmptyFrame(target.Frame, $"{portName}.frame");
                RequireFinite(target.X, $"{portName}.x");
                RequireFinite(target.Y, $"{portName}.y");
                RequireFinite(target.RDeg, $"{portName}.rDeg");
                break;
            }
            case VisionDataType.Measurement:
                RequireFinite(value.Require<VisionMeasurement>(portName).Value, $"{portName}.value");
                break;
            case VisionDataType.NumberList:
            {
                var list = value.Require<IReadOnlyList<double>>(portName);
                for (var i = 0; i < list.Count; i++) RequireFinite(list[i], $"{portName}[{i}]");
                break;
            }
            case VisionDataType.PointList:
            {
                var list = value.Require<IReadOnlyList<VisionPoint2D>>(portName);
                for (var i = 0; i < list.Count; i++)
                {
                    RequireFinite(list[i].X, $"{portName}[{i}].x");
                    RequireFinite(list[i].Y, $"{portName}[{i}].y");
                }
                break;
            }
            case VisionDataType.DetectionList:
            {
                var list = value.Require<IReadOnlyList<VisionDetection>>(portName);
                for (var i = 0; i < list.Count; i++)
                {
                    var d = list[i];
                    RequireFinite(d.X, $"{portName}[{i}].x");
                    RequireFinite(d.Y, $"{portName}[{i}].y");
                    RequireFinite(d.Width, $"{portName}[{i}].width");
                    RequireFinite(d.Height, $"{portName}[{i}].height");
                    RequireFinite(d.Area, $"{portName}[{i}].area");
                    RequireFinite(d.Perimeter, $"{portName}[{i}].perimeter");
                    RequireFinite(d.Circularity, $"{portName}[{i}].circularity");
                    if (d.Confidence is { } conf) RequireFinite(conf, $"{portName}[{i}].confidence");
                    if (d.CoordinateFrame is not null && string.IsNullOrWhiteSpace(d.CoordinateFrame))
                        throw new InvalidOperationException($"Node '{nodeId}' ({nodeType}) emitted an empty CoordinateFrame on '{portName}[{i}]'. Use null or a non-empty frame name.");
                }
                break;
            }
            case VisionDataType.Contour:
            {
                var contours = value.Require<IReadOnlyList<VisionContour>>(portName);
                for (var i = 0; i < contours.Count; i++)
                {
                    var c = contours[i];
                    if (c.CoordinateFrame is not null && string.IsNullOrWhiteSpace(c.CoordinateFrame))
                        throw new InvalidOperationException($"Node '{nodeId}' ({nodeType}) emitted an empty CoordinateFrame on '{portName}[{i}]'. Use null or a non-empty frame name.");
                    RequireFinite(c.Area, $"{portName}[{i}].area");
                    RequireFinite(c.Perimeter, $"{portName}[{i}].perimeter");
                    RequireFinite(c.Circularity, $"{portName}[{i}].circularity");
                    for (var j = 0; j < c.Points.Count; j++)
                    {
                        RequireFinite(c.Points[j].X, $"{portName}[{i}].points[{j}].x");
                        RequireFinite(c.Points[j].Y, $"{portName}[{i}].points[{j}].y");
                    }
                }
                break;
            }
            case VisionDataType.Region:
                RequireNonEmptyFrame(value.Require<VisionRegion>(portName).CoordinateSystem, $"{portName}.coordinateSystem");
                break;
            case VisionDataType.String when portName is "frame" or "sourceFrame" or "targetFrame" or "coordinateFrame":
                RequireNonEmptyFrame(value.Require<string>(portName), portName);
                break;
        }
    }
}
