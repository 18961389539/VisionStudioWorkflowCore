using System.Text.Json;
using VisionStudio.Algorithms;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

public sealed class PointLineDistanceNode : IVisionNodeExecutor
{
    public string Type => "measure.pointLineDistance";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var segment = node.GetBool("segment", false);
        var maxDistance = node.GetDouble("maxDistance", 0);
        if (!double.IsFinite(maxDistance) || maxDistance < 0)
            throw new InvalidOperationException("measure.pointLineDistance maxDistance must be finite and >= 0 (0 disables the gate).");
        var requireWithinSegment = node.GetBool("requireWithinSegment", false);
        var pixelUnitPolicy = (node.GetString("pixelUnitPolicy", "reject") ?? "reject").Trim().ToLowerInvariant();
        if (pixelUnitPolicy is not ("warn" or "reject"))
            throw new InvalidOperationException("measure.pointLineDistance pixelUnitPolicy must be reject or warn.");
        var targetUnitRaw = (node.GetString("targetUnit", "") ?? "").Trim();
        if (targetUnitRaw.Length > 0)
            CoordinateValidation.RequirePixelOrMechanicalUnit(targetUnitRaw, "targetUnit");
        var pixelSize = node.GetDouble("pixelSize", 0);
        if (!double.IsFinite(pixelSize) || pixelSize < 0)
            throw new InvalidOperationException("measure.pointLineDistance pixelSize must be finite and >= 0 (required when converting px to a physical targetUnit).");
        var allowUnprovenancedUnits = node.GetBool("allowUnprovenancedUnits", false);
        var signedNormalJson = node.GetString("signedNormalJson", "") ?? "";

        var hasPoint2D = context.TryGetValue("point", out var pointValue);
        var hasLine2D = context.TryGetValue("line", out var lineValue);
        var hasPoint3D = context.TryGetValue("point3D", out var point3DValue);
        var hasLine3D = context.TryGetValue("line3D", out var line3DValue);
        var is3D = hasPoint3D || hasLine3D;
        if (is3D && (hasPoint2D || hasLine2D))
            throw new InvalidOperationException("measure.pointLineDistance accepts either 2D point+line or 3D point3D+line3D, not both.");
        if (is3D)
        {
            if (!hasPoint3D || !hasLine3D)
                throw new InvalidOperationException("measure.pointLineDistance 3D mode requires both point3D (CoordinatePoint3D) and line3D (CoordinateLine3D).");
        }
        else
        {
            if (!hasPoint2D || !hasLine2D)
                throw new InvalidOperationException("measure.pointLineDistance requires both point and line inputs (or point3D and line3D for 3D).");
        }

        var dimension = is3D ? "3D" : "2D";
        var metadataSource = is3D ? "coordinateTypes" : "parameters";
        string sourceFrame, sourceUnit, resultUnit;
        string pointFrame, lineFrame, pointUnit, lineUnit, lineEndUnit;
        var frameConsistent = true;
        var lineEndpointsCompatible = true;
        var pointValid = true;
        var lineValid = true;

        double pointX, pointY, pointZ;
        double lineStartX, lineStartY, lineStartZ;
        double lineEndX, lineEndY, lineEndZ;
        double dx, dy, dz, lineLengthSource;

        VisionPoint2D point2D = default, lineStart2D = default, lineEnd2D = default;
        if (is3D)
        {
            var rawPoint = point3DValue.Require<VisionCoordinatePoint3D>("point3D");
            var rawLine = line3DValue.Require<VisionCoordinateLine3D>("line3D");
            var pointCoord = CoordinateValidation.RequireFinitePoint3D(rawPoint, "point3D");
            var lineStartCoord = CoordinateValidation.RequireFinitePoint3D(rawLine.Start, "line3D.start");
            var lineEndCoord = CoordinateValidation.RequireFinitePoint3D(rawLine.End, "line3D.end");
            var physicalUnits = new[] { "mm", "cm", "m", "um", "in" };
            CoordinateValidation.RequireUnit(pointCoord.Unit, "point3D.unit", physicalUnits);
            CoordinateValidation.RequireUnit(lineStartCoord.Unit, "line3D.start.unit", physicalUnits);
            CoordinateValidation.RequireUnit(lineEndCoord.Unit, "line3D.end.unit", physicalUnits);
            pointFrame = CoordinateValidation.RequireFrame(pointCoord.Frame, "point3D.frame");
            lineFrame = CoordinateValidation.RequireFrame(lineStartCoord.Frame, "line3D.start.frame");
            var lineEndFrame = CoordinateValidation.RequireFrame(lineEndCoord.Frame, "line3D.end.frame");
            frameConsistent = string.Equals(pointFrame, lineFrame, StringComparison.OrdinalIgnoreCase)
                && string.Equals(lineFrame, lineEndFrame, StringComparison.OrdinalIgnoreCase);
            if (!frameConsistent)
                throw new InvalidOperationException(
                    $"measure.pointLineDistance.frameMismatch: point3D frame '{pointFrame}', line3D start frame '{lineFrame}' and end frame '{lineEndFrame}' must match.");
            lineEndpointsCompatible = rawLine.EndpointsCompatible;
            pointValid = pointCoord.Valid;
            lineValid = lineStartCoord.Valid && lineEndCoord.Valid;
            sourceFrame = pointFrame;
            sourceUnit = lineStartCoord.Unit;
            pointUnit = pointCoord.Unit;
            lineUnit = lineStartCoord.Unit;
            lineEndUnit = lineEndCoord.Unit;
            resultUnit = targetUnitRaw.Length > 0 ? targetUnitRaw : sourceUnit;
            if (VisionCoordinateConventions.IsPixelUnit(resultUnit))
                throw new InvalidOperationException("measure.pointLineDistance.targetUnit: 3D coordinate inputs cannot be converted to pixel targetUnit.");
            var pointToSource = LinearUnitFactor(pointCoord.Unit, sourceUnit, "point3D.unit", "line3D.start.unit");
            var endToSource = LinearUnitFactor(lineEndCoord.Unit, sourceUnit, "line3D.end.unit", "line3D.start.unit");
            pointX = pointCoord.X * pointToSource; pointY = pointCoord.Y * pointToSource; pointZ = pointCoord.Z * pointToSource;
            lineStartX = lineStartCoord.X; lineStartY = lineStartCoord.Y; lineStartZ = lineStartCoord.Z;
            lineEndX = lineEndCoord.X * endToSource; lineEndY = lineEndCoord.Y * endToSource; lineEndZ = lineEndCoord.Z * endToSource;
            dx = lineEndX - lineStartX; dy = lineEndY - lineStartY; dz = lineEndZ - lineStartZ;
            lineLengthSource = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }
        else
        {
            point2D = pointValue.Require<VisionPoint2D>("point");
            var line2D = lineValue.Require<VisionLine2D>("line");
            lineStart2D = line2D.Start; lineEnd2D = line2D.End;
            if (new[] { point2D.X, point2D.Y, lineStart2D.X, lineStart2D.Y, lineEnd2D.X, lineEnd2D.Y }.Any(value => !double.IsFinite(value)))
                throw new InvalidOperationException("Point and line coordinates must be finite.");
            sourceFrame = CoordinateValidation.RequireFrame(node.GetString("sourceFrame", "image"), "sourceFrame");
            sourceUnit = CoordinateValidation.RequirePixelOrMechanicalUnit(node.GetString("sourceUnit", "px"), "sourceUnit");
            if (!VisionCoordinateConventions.IsPixelUnit(sourceUnit) && !allowUnprovenancedUnits)
                throw new InvalidOperationException(
                    "measure.pointLineDistance.physicalUnitRequiresProvenance: Point2D and Line2D carry no frame/unit provenance, so sourceUnit cannot promote pixel coordinates to a physical unit. Transform geometry with coordinate.transformPoint / coordinate.transformLine first.");
            resultUnit = targetUnitRaw.Length > 0 ? targetUnitRaw : sourceUnit;
            pointFrame = sourceFrame; lineFrame = sourceFrame; pointUnit = sourceUnit; lineUnit = sourceUnit; lineEndUnit = sourceUnit;
            pointX = point2D.X; pointY = point2D.Y; pointZ = 0;
            lineStartX = lineStart2D.X; lineStartY = lineStart2D.Y; lineStartZ = 0;
            lineEndX = lineEnd2D.X; lineEndY = lineEnd2D.Y; lineEndZ = 0;
            dx = lineEndX - lineStartX; dy = lineEndY - lineStartY; dz = 0;
            lineLengthSource = MeasurementMath.Hypot(dx, dy);
        }

        if (!double.IsFinite(lineLengthSource) || lineLengthSource < 1e-9)
            throw new InvalidOperationException("距离计算要求有限、非零长度的直线。");
        var ux = dx / lineLengthSource; var uy = dy / lineLengthSource; var uz = is3D ? dz / lineLengthSource : 0;
        var rawT = ((pointX - lineStartX) * ux + (pointY - lineStartY) * uy + (pointZ - lineStartZ) * uz) / lineLengthSource;
        var t = segment ? Math.Clamp(rawT, 0, 1) : rawT;
        var closestX = lineStartX + t * dx; var closestY = lineStartY + t * dy; var closestZ = lineStartZ + t * dz;
        var projectedX = lineStartX + rawT * dx; var projectedY = lineStartY + rawT * dy; var projectedZ = lineStartZ + rawT * dz;
        var vectorX = pointX - closestX; var vectorY = pointY - closestY; var vectorZ = pointZ - closestZ;
        var distanceSource = Math.Sqrt(vectorX * vectorX + vectorY * vectorY + vectorZ * vectorZ);
        var projectedVectorX = pointX - projectedX; var projectedVectorY = pointY - projectedY; var projectedVectorZ = pointZ - projectedZ;
        var lineDistanceSource = Math.Sqrt(projectedVectorX * projectedVectorX + projectedVectorY * projectedVectorY + projectedVectorZ * projectedVectorZ);

        const double endpointTolerance = 1e-9;
        var within = rawT >= -endpointTolerance && rawT <= 1 + endpointTolerance;
        var clamped = Math.Abs(t - rawT) > endpointTolerance;
        var clampReason = !segment ? "not-clamped"
            : rawT < -endpointTolerance ? "clamped-to-start"
            : rawT > 1 + endpointTolerance ? "clamped-to-end"
            : "none";
        var startDistance = Math.Sqrt(Math.Pow(pointX - lineStartX, 2) + Math.Pow(pointY - lineStartY, 2) + Math.Pow(pointZ - lineStartZ, 2));
        var endDistance = Math.Sqrt(Math.Pow(pointX - lineEndX, 2) + Math.Pow(pointY - lineEndY, 2) + Math.Pow(pointZ - lineEndZ, 2));
        var endpointDistanceSource = Math.Min(startDistance, endDistance);

        // 距离方向：由最近点指向被测点（distanceVector）及其单位方向。
        var directionDefined = distanceSource > 1e-12;
        var distanceDirectionX = directionDefined ? vectorX / distanceSource : 0;
        var distanceDirectionY = directionDefined ? vectorY / distanceSource : 0;
        var distanceDirectionZ = directionDefined ? vectorZ / distanceSource : 0;
        var distanceDirectionPolarDeg = directionDefined ? Math.Atan2(distanceDirectionY, distanceDirectionX) * 180 / Math.PI : 0;

        double signedDistanceSource;
        double signedNormalX = 0, signedNormalY = 0, signedNormalZ = 0;
        bool signedDistanceDefined = true;
        string signedConvention;
        if (is3D)
        {
            var requestedNormal = ParseNormalVector(signedNormalJson);
            if (requestedNormal is null)
            {
                signedDistanceSource = lineDistanceSource;
                signedDistanceDefined = false;
                signedConvention = "3DUnsignedWithoutNormal";
            }
            else
            {
                var normal = requestedNormal.Value;
                var dotAlong = normal.X * ux + normal.Y * uy + normal.Z * uz;
                var perpendicularX = normal.X - dotAlong * ux;
                var perpendicularY = normal.Y - dotAlong * uy;
                var perpendicularZ = normal.Z - dotAlong * uz;
                var perpendicularLength = Math.Sqrt(perpendicularX * perpendicularX + perpendicularY * perpendicularY + perpendicularZ * perpendicularZ);
                if (!double.IsFinite(perpendicularLength) || perpendicularLength < 1e-12)
                    throw new InvalidOperationException("measure.pointLineDistance signedNormalJson must not be parallel to the line in 3D.");
                signedNormalX = perpendicularX / perpendicularLength;
                signedNormalY = perpendicularY / perpendicularLength;
                signedNormalZ = perpendicularZ / perpendicularLength;
                signedDistanceSource = projectedVectorX * signedNormalX + projectedVectorY * signedNormalY + projectedVectorZ * signedNormalZ;
                signedConvention = "3DRequestedNormalProjectedPerpendicularToLine";
            }
        }
        else
        {
            signedNormalX = uy; signedNormalY = -ux; signedNormalZ = 0;
            signedDistanceSource = (pointX - lineStartX) * signedNormalX + (pointY - lineStartY) * signedNormalY;
            signedConvention = "StartToEndLeftNormalImageYDown";
        }

        // 单位转换：2D px->physical 需要 pixelSize；physical->physical 使用标准换算；3D 只做物理单位换算。
        var conversionFactor = is3D
            ? LinearUnitFactor(sourceUnit, resultUnit, "line3D.start.unit", "targetUnit")
            : PixelOrLinearUnitFactor(sourceUnit, resultUnit, pixelSize);
        var unitConverted = Math.Abs(conversionFactor - 1) > 1e-15
            || (is3D && (!string.Equals(pointUnit, sourceUnit, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(lineEndUnit, sourceUnit, StringComparison.OrdinalIgnoreCase)));
        var distance = distanceSource * conversionFactor;
        var lineDistance = lineDistanceSource * conversionFactor;
        var signedDistance = signedDistanceSource * conversionFactor;
        var endpointDistance = endpointDistanceSource * conversionFactor;
        var lineLength = lineLengthSource * conversionFactor;
        var closestOutX = closestX * conversionFactor; var closestOutY = closestY * conversionFactor; var closestOutZ = closestZ * conversionFactor;
        var projectedOutX = projectedX * conversionFactor; var projectedOutY = projectedY * conversionFactor; var projectedOutZ = projectedZ * conversionFactor;
        var closestPoint2D = new VisionPoint2D(closestOutX, closestOutY);
        var projectedPoint2D = new VisionPoint2D(projectedOutX, projectedOutY);
        var closestPoint3D = new VisionCoordinatePoint3D(closestOutX, closestOutY, closestOutZ, sourceFrame, resultUnit,
            is3D ? point3DValue.Require<VisionCoordinatePoint3D>("point3D").Timestamp : null, pointValid && lineValid);
        var projectedPoint3D = new VisionCoordinatePoint3D(projectedOutX, projectedOutY, projectedOutZ, sourceFrame, resultUnit,
            is3D ? point3DValue.Require<VisionCoordinatePoint3D>("point3D").Timestamp : null, pointValid && lineValid);

        if (new[] { distance, closestOutX, closestOutY, closestOutZ, projectedOutX, projectedOutY, rawT, signedDistance }.Any(value => !double.IsFinite(value)))
            throw new InvalidOperationException("点线距离计算超出有限数值范围，请检查坐标单位和幅值。");

        // 既有像素/机械单位策略只针对 2D 无溯源点线；3D 坐标自带 frame/unit。
        var unitCalibrated = !VisionCoordinateConventions.IsPixelUnit(sourceUnit);
        var pixelUnitUncalibrated = !is3D && VisionCoordinateConventions.IsPixelUnit(sourceUnit)
            && !VisionCoordinateConventions.IsKnownImageFrameName(sourceFrame);
        if (pixelUnitUncalibrated && pixelUnitPolicy == "reject")
            throw new InvalidOperationException(
                $"measure.pointLineDistance pixelUnitPolicy=reject: sourceUnit=px cannot be used in frame '{sourceFrame}'; calibrate to a physical unit before assigning a world/robot frame.");
        var warningCount = pixelUnitUncalibrated && pixelUnitPolicy == "warn" ? 1 : 0;

        var gateEnabled = maxDistance > 0 || requireWithinSegment;
        var segmentPassed = !requireWithinSegment || within;
        var distancePassed = maxDistance <= 0 || distance <= maxDistance + 1e-9;
        var withinTolerance = gateEnabled && segmentPassed && distancePassed;
        var reason = !segmentPassed ? "outside-segment" : !distancePassed ? "distance-exceeded" : gateEnabled ? "ok" : "not-evaluated";
        var evaluationState = !gateEnabled ? "not-evaluated" : withinTolerance ? "pass" : "fail";
        var referenceKind = segment ? "segment" : "infinite-line";
        var diag = CoordinateValidation.Diagnostics(Type,
            ("distance", distance), ("distanceSourceUnit", distanceSource), ("dimension", dimension),
            ("referenceKind", referenceKind), ("distanceTo", segment ? "segment" : "line"), ("signedDistance", signedDistance),
            ("signedDistanceDefined", signedDistanceDefined), ("signedDistanceTo", "infiniteLine"),
            ("lineDistance", lineDistance), ("endpointDistance", endpointDistance), ("lineLength", lineLength),
            ("closestPointX", closestOutX), ("closestPointY", closestOutY), ("closestPointZ", closestOutZ),
            ("projectedPointX", projectedOutX), ("projectedPointY", projectedOutY), ("projectedPointZ", projectedOutZ),
            ("rawProjectionT", rawT), ("projectionT", t), ("projectionRatio", t), ("projectionClamped", clamped),
            ("clampReason", clampReason), ("withinSegment", within),
            ("distanceDirectionDefined", directionDefined), ("distanceDirectionX", distanceDirectionX),
            ("distanceDirectionY", distanceDirectionY), ("distanceDirectionZ", distanceDirectionZ),
            ("distanceDirectionPolarDeg", distanceDirectionPolarDeg),
            ("signedNormalX", signedNormalX), ("signedNormalY", signedNormalY), ("signedNormalZ", signedNormalZ),
            ("maxDistance", maxDistance), ("requireWithinSegment", requireWithinSegment),
            ("sourceFrame", sourceFrame), ("lineFrame", lineFrame), ("pointFrame", pointFrame), ("resultFrame", sourceFrame),
            ("sourceUnit", sourceUnit), ("pointUnit", pointUnit), ("lineUnit", lineUnit), ("lineEndUnit", lineEndUnit), ("resultUnit", resultUnit),
            ("targetUnit", resultUnit), ("unitConverted", unitConverted), ("unitConversionFactor", conversionFactor),
            ("unitCalibrated", unitCalibrated), ("coordinateMetadataSource", metadataSource),
            ("frameConsistent", frameConsistent), ("lineEndpointsCompatible", lineEndpointsCompatible),
            ("pointValid", pointValid), ("lineValid", lineValid),
            ("pixelUnitPolicy", pixelUnitPolicy), ("pixelUnitUncalibrated", pixelUnitUncalibrated), ("warningCount", warningCount),
            ("signedConvention", signedConvention), ("withinTolerance", withinTolerance), ("reason", reason),
            ("evaluationState", evaluationState));

        var outputs = new Dictionary<string, VisionValue> {
            ["distance"] = VisionValue.Double(distance), ["closestPoint"] = VisionValue.Point(closestPoint2D),
            ["projectedPoint"] = VisionValue.Point(projectedPoint2D),
            ["closestPoint3D"] = VisionValue.CoordinatePoint3D(closestPoint3D),
            ["projectedPoint3D"] = VisionValue.CoordinatePoint3D(projectedPoint3D),
            ["closestPointX"] = VisionValue.Double(closestOutX), ["closestPointY"] = VisionValue.Double(closestOutY),
            ["closestPointZ"] = VisionValue.Double(closestOutZ),
            ["projectedPointX"] = VisionValue.Double(projectedOutX), ["projectedPointY"] = VisionValue.Double(projectedOutY),
            ["projectedPointZ"] = VisionValue.Double(projectedOutZ),
            // signedDistance/lineDistance 始终是无限直线垂距；segment 只在投影落在线段内时才有定义。
            ["signedDistance"] = VisionValue.Double(signedDistance), ["lineDistance"] = VisionValue.Double(lineDistance),
            ["signedDistanceDefined"] = VisionValue.Boolean(signedDistanceDefined),
            ["signedConvention"] = VisionValue.String(signedConvention),
            ["signedNormalX"] = VisionValue.Double(signedNormalX), ["signedNormalY"] = VisionValue.Double(signedNormalY),
            ["signedNormalZ"] = VisionValue.Double(signedNormalZ),
            ["referenceKind"] = VisionValue.String(referenceKind), ["endpointDistance"] = VisionValue.Double(endpointDistance),
            ["lineLength"] = VisionValue.Double(lineLength),
            ["projectionT"] = VisionValue.Double(t), ["projectionRatio"] = VisionValue.Double(t),
            ["rawProjectionT"] = VisionValue.Double(rawT), ["projectionClamped"] = VisionValue.Boolean(clamped),
            ["clampReason"] = VisionValue.String(clampReason), ["withinSegment"] = VisionValue.Boolean(within),
            ["distanceVectorX"] = VisionValue.Double(vectorX * conversionFactor),
            ["distanceVectorY"] = VisionValue.Double(vectorY * conversionFactor),
            ["distanceVectorZ"] = VisionValue.Double(vectorZ * conversionFactor),
            ["distanceDirectionDefined"] = VisionValue.Boolean(directionDefined),
            ["distanceDirectionX"] = VisionValue.Double(distanceDirectionX),
            ["distanceDirectionY"] = VisionValue.Double(distanceDirectionY),
            ["distanceDirectionZ"] = VisionValue.Double(distanceDirectionZ),
            ["distanceDirectionPolarDeg"] = VisionValue.Double(distanceDirectionPolarDeg),
            ["dimension"] = VisionValue.String(dimension),
            ["sourceFrame"] = VisionValue.String(sourceFrame), ["lineFrame"] = VisionValue.String(lineFrame),
            ["pointFrame"] = VisionValue.String(pointFrame), ["resultFrame"] = VisionValue.String(sourceFrame),
            ["sourceUnit"] = VisionValue.String(sourceUnit), ["pointUnit"] = VisionValue.String(pointUnit),
            ["lineUnit"] = VisionValue.String(lineUnit), ["lineEndUnit"] = VisionValue.String(lineEndUnit), ["resultUnit"] = VisionValue.String(resultUnit),
            ["targetUnit"] = VisionValue.String(resultUnit), ["unit"] = VisionValue.String(resultUnit),
            ["unitConverted"] = VisionValue.Boolean(unitConverted), ["unitConversionFactor"] = VisionValue.Double(conversionFactor),
            ["unitCalibrated"] = VisionValue.Boolean(unitCalibrated),
            ["coordinateMetadataSource"] = VisionValue.String(metadataSource),
            ["frameConsistent"] = VisionValue.Boolean(frameConsistent), ["lineEndpointsCompatible"] = VisionValue.Boolean(lineEndpointsCompatible),
            ["pointValid"] = VisionValue.Boolean(pointValid), ["lineValid"] = VisionValue.Boolean(lineValid),
            ["warningCount"] = VisionValue.Integer(warningCount),
            ["withinTolerance"] = VisionValue.Boolean(withinTolerance), ["reason"] = VisionValue.String(reason),
            ["evaluationState"] = VisionValue.String(evaluationState), ["diagnostics"] = VisionValue.String(diag) };
        if (unitConverted)
        {
            outputs["distanceInSourceUnit"] = VisionValue.Double(distanceSource);
            outputs["signedDistanceInSourceUnit"] = VisionValue.Double(signedDistanceSource);
        }
        if (segment && within && signedDistanceDefined) outputs["signedSegmentDistance"] = VisionValue.Double(signedDistance);

        var overlays = new List<VisionOverlay>();
        if (!is3D)
        {
            overlays.Add(new VisionOverlay("line-reference", VisionOverlayType.Line, X: lineStart2D.X, Y: lineStart2D.Y, X2: lineEnd2D.X, Y2: lineEnd2D.Y, Stroke: "#1677ff", StrokeWidth: 1.5));
            overlays.Add(new VisionOverlay("line-start", VisionOverlayType.Point, X: lineStart2D.X, Y: lineStart2D.Y, Stroke: "#1677ff"));
            overlays.Add(new VisionOverlay("line-end", VisionOverlayType.Point, X: lineEnd2D.X, Y: lineEnd2D.Y, Stroke: "#1677ff"));
            overlays.Add(new VisionOverlay("point-line-distance", VisionOverlayType.Line, X: point2D.X, Y: point2D.Y, X2: closestX, Y2: closestY, Stroke: "#722ed1", StrokeWidth: 2, Label: "closest"));
            if (MeasurementMath.Hypot(projectedOutX - closestOutX, projectedOutY - closestOutY) > endpointTolerance)
                overlays.Add(new VisionOverlay("point-line-projection", VisionOverlayType.Line, X: point2D.X, Y: point2D.Y, X2: projectedX, Y2: projectedY, Stroke: "#8c8c8c", StrokeWidth: 1, Label: "projection"));
        }
        return ValueTask.FromResult(new NodeExecutorResult(outputs, new Dictionary<string, object?> {
            ["distance"] = distance, ["signedDistance"] = signedDistance, ["lineDistance"] = lineDistance,
            ["dimension"] = dimension, ["segment"] = segment, ["referenceKind"] = referenceKind,
            ["signedConvention"] = signedConvention, ["signedDistanceMeaning"] = signedDistanceDefined ? "到无限直线的有向垂距" : "3D未提供法向，signedDistance等于无符号垂距",
            ["endpointDistance"] = endpointDistance, ["clampReason"] = clampReason,
            ["projectionT"] = t, ["rawProjectionT"] = rawT,
            ["distanceDirectionX"] = distanceDirectionX, ["distanceDirectionY"] = distanceDirectionY,
            ["distanceDirectionZ"] = distanceDirectionZ, ["distanceDirectionPolarDeg"] = distanceDirectionPolarDeg,
            ["sourceFrame"] = sourceFrame, ["resultFrame"] = sourceFrame,
            ["sourceUnit"] = sourceUnit, ["pointUnit"] = pointUnit, ["lineUnit"] = lineUnit, ["lineEndUnit"] = lineEndUnit,
            ["resultUnit"] = resultUnit, ["unitConverted"] = unitConverted,
            ["unitConversionFactor"] = conversionFactor, ["coordinateMetadataSource"] = metadataSource,
            ["pointFrame"] = pointFrame, ["lineFrame"] = lineFrame, ["frameConsistent"] = frameConsistent,
            ["withinTolerance"] = withinTolerance, ["reason"] = reason, ["evaluationState"] = evaluationState,
            ["diagnostics"] = diag },
            overlays));
    }

    private readonly record struct Normal3D(double X, double Y, double Z);

    private static Normal3D? ParseNormalVector(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() != 3)
                throw new InvalidOperationException("measure.pointLineDistance signedNormalJson must be a JSON array [nx,ny,nz].");
            var x = document.RootElement[0].GetDouble();
            var y = document.RootElement[1].GetDouble();
            var z = document.RootElement[2].GetDouble();
            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z)
                || Math.Sqrt(x * x + y * y + z * z) < 1e-12)
                throw new InvalidOperationException("measure.pointLineDistance signedNormalJson must be finite and non-zero.");
            return new Normal3D(x, y, z);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"measure.pointLineDistance signedNormalJson is not valid JSON: {ex.Message}");
        }
    }

    private static double LinearUnitFactor(string fromUnit, string toUnit, string fromLabel, string toLabel)
    {
        var from = fromUnit.Trim().ToLowerInvariant();
        var to = toUnit.Trim().ToLowerInvariant();
        if (from == to) return 1d;
        var meters = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["um"] = 1e-6, ["mm"] = 1e-3, ["cm"] = 1e-2, ["m"] = 1d, ["in"] = 0.0254d
        };
        if (!meters.ContainsKey(from) || !meters.ContainsKey(to))
            throw new InvalidOperationException($"measure.pointLineDistance {fromLabel}/{toLabel}: unsupported unit conversion '{fromUnit}' -> '{toUnit}' (supported: um, mm, cm, m, in).");
        return meters[from] / meters[to];
    }

    private static double PixelOrLinearUnitFactor(string fromUnit, string toUnit, double pixelSize)
    {
        var from = fromUnit.Trim().ToLowerInvariant();
        var to = toUnit.Trim().ToLowerInvariant();
        if (from == to) return 1d;
        if (from == "px")
        {
            if (to == "px") return 1d;
            if (pixelSize <= 0)
                throw new InvalidOperationException("measure.pointLineDistance pixelSize must be > 0 to convert sourceUnit=px to a physical targetUnit.");
            return pixelSize;
        }
        if (to == "px")
            throw new InvalidOperationException("measure.pointLineDistance targetUnit px cannot be reached from a physical sourceUnit; use px source or a physical targetUnit.");
        return LinearUnitFactor(from, to, "sourceUnit", "targetUnit");
    }
}
