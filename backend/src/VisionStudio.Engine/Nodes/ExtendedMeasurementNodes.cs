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


public sealed class CircleSpacingNode : IVisionNodeExecutor
{
    public string Type => "measure.circleSpacing";
    private const int MaxCircles = 256;

    private readonly record struct CircleEntry(VisionCircle Circle, int InputIndex);

    private sealed record PairGeometry(
        double CenterDistance, double EdgeDistance, bool GapValid, double? Gap, double GapUncertainty,
        string Relation, bool Contained, bool DisksIntersect, bool BoundariesIntersect, bool Overlapping,
        bool HasPointCircle, bool PointCircleAllowed, double EffectiveTolerance,
        double ExternalGap, double InternalGap, bool InternalTangent,
        double TangentBandLow, double TangentBandHigh, double? GapConfidenceLower, double? GapConfidenceUpper,
        double CenterDistanceUncertainty, double DirectionAngleDeg, double DirectionDeg360,
        double DirectionUnitX, double DirectionUnitY, bool DirectionDefined);

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        // 相切判据必须是可解释的长度公差：1e-9 px 远小于拟合/标定不确定度，
        // 会让本应相切的结果因数值噪声跳到 overlapping/separate。
        var tolerance = node.GetDouble("relationTolerancePx", 1e-6);
        if (!double.IsFinite(tolerance) || tolerance is < 0 or > 1)
            throw new InvalidOperationException("measure.circleSpacing relationTolerancePx must be finite within 0..1 px.");
        // 拟合不确定度必须参与相切/间隙判定：半径与圆心的拟合误差直接传播到间隙。
        var centerUncertainty = node.GetDouble("centerUncertaintyPx", 0);
        var radiusUncertainty = node.GetDouble("radiusUncertaintyPx", 0);
        if (!double.IsFinite(centerUncertainty) || centerUncertainty < 0
            || !double.IsFinite(radiusUncertainty) || radiusUncertainty < 0)
            throw new InvalidOperationException("measure.circleSpacing centerUncertaintyPx/radiusUncertaintyPx must be finite and >= 0.");
        var zeroRadiusPolicy = (node.GetString("zeroRadiusPolicy", "reject") ?? "reject").Trim().ToLowerInvariant();
        if (zeroRadiusPolicy is not ("allowpointcircle" or "reject"))
            throw new InvalidOperationException("measure.circleSpacing zeroRadiusPolicy must be allowPointCircle or reject.");

        var spacingModeRaw = (node.GetString("spacingMode", "auto") ?? "auto").Trim().ToLowerInvariant();
        if (spacingModeRaw is not ("auto" or "pair" or "nearest" or "index" or "adjacent"))
            throw new InvalidOperationException("measure.circleSpacing spacingMode must be auto, pair, nearest, index or adjacent.");
        var sortByRaw = (node.GetString("sortBy", "input") ?? "input").Trim().ToLowerInvariant();
        if (sortByRaw is not ("input" or "x" or "y" or "radius" or "axis"))
            throw new InvalidOperationException("measure.circleSpacing sortBy must be input, x, y, radius or axis.");
        var sortDescending = node.GetBool("sortDescending", false);
        var arrayDirectionDeg = node.GetDouble("arrayDirectionDeg", 0);
        if (!double.IsFinite(arrayDirectionDeg))
            throw new InvalidOperationException("measure.circleSpacing arrayDirectionDeg must be finite.");
        var indexA = node.GetInt("indexA", 0);
        var indexB = node.GetInt("indexB", 1);
        if (indexA is < 0 or > 1000000 || indexB is < 0 or > 1000000)
            throw new InvalidOperationException("measure.circleSpacing indexA/indexB must be non-negative integers within 0..1000000.");

        var fromJson = context.TryGetValue("circlesJson", out var circlesJsonValue);
        List<CircleEntry> entries;
        if (fromJson)
        {
            entries = ParseCirclesJson(circlesJsonValue.Require<string>("circlesJson"));
        }
        else
        {
            var hasA = context.TryGetValue("circleA", out var circleAValue);
            var hasB = context.TryGetValue("circleB", out var circleBValue);
            if (!hasA && !hasB)
                throw new InvalidOperationException("measure.circleSpacing requires at least 2 circles: connect circleA and circleB, or circlesJson with at least 2 entries.");
            if (!hasA || !hasB)
                throw new InvalidOperationException("measure.circleSpacing requires at least 2 circles: both circleA and circleB must be connected (one is missing).");
            var legacyA = circleAValue.Require<VisionCircle>("circleA");
            var legacyB = circleBValue.Require<VisionCircle>("circleB");
            ValidateCircle(legacyA, "circleA");
            ValidateCircle(legacyB, "circleB");
            entries = new List<CircleEntry> { new(legacyA, 0), new(legacyB, 1) };
        }
        if (entries.Count < 2)
            throw new InvalidOperationException($"measure.circleSpacing requires at least 2 circles (got {entries.Count}).");
        if (entries.Count > MaxCircles)
            throw new InvalidOperationException($"measure.circleSpacing supports at most {MaxCircles} circles (got {entries.Count}).");

        var ordered = SortEntries(entries, sortByRaw, sortDescending, arrayDirectionDeg);
        var circleCount = ordered.Count;
        var allPairs = new List<(int IndexA, int IndexB, PairGeometry Geometry)>();
        for (var i = 0; i < circleCount; i++)
        for (var j = i + 1; j < circleCount; j++)
            allPairs.Add((i, j, ComputePair(ordered[i].Circle, ordered[j].Circle,
                tolerance, centerUncertainty, radiusUncertainty, zeroRadiusPolicy)));

        var adjacentPairs = new List<(int IndexA, int IndexB, PairGeometry Geometry)>();
        for (var i = 0; i + 1 < circleCount; i++)
            adjacentPairs.Add((i, i + 1, ComputePair(ordered[i].Circle, ordered[i + 1].Circle,
                tolerance, centerUncertainty, radiusUncertainty, zeroRadiusPolicy)));

        var resolvedSpacingMode = spacingModeRaw == "auto" ? (fromJson ? "nearest" : "pair") : spacingModeRaw;
        int selectedIndexA, selectedIndexB;
        string selectionRule;
        if (resolvedSpacingMode == "nearest")
        {
            var best = allPairs.OrderBy(pair => pair.Geometry.CenterDistance).ThenBy(pair => pair.IndexA).ThenBy(pair => pair.IndexB).First();
            selectedIndexA = best.IndexA;
            selectedIndexB = best.IndexB;
            selectionRule = "nearest-center-distance";
        }
        else if (resolvedSpacingMode == "adjacent")
        {
            if (indexA >= circleCount - 1)
                throw new InvalidOperationException(
                    $"measure.circleSpacing adjacent mode requires 0 <= indexA < circleCount - 1 (circleCount={circleCount}, indexA={indexA}).");
            selectedIndexA = indexA;
            selectedIndexB = indexA + 1;
            selectionRule = "adjacent-index";
        }
        else
        {
            if (indexA >= circleCount || indexB >= circleCount)
                throw new InvalidOperationException(
                    $"measure.circleSpacing specified index out of range (circleCount={circleCount}, indexA={indexA}, indexB={indexB}).");
            if (indexA == indexB)
                throw new InvalidOperationException($"measure.circleSpacing indexA and indexB must be distinct (both {indexA}).");
            selectedIndexA = indexA;
            selectedIndexB = indexB;
            selectionRule = resolvedSpacingMode == "pair" ? "pair-indices" : "specified-index";
        }

        var selectedEntryA = ordered[selectedIndexA];
        var selectedEntryB = ordered[selectedIndexB];
        var selected = ComputePair(selectedEntryA.Circle, selectedEntryB.Circle,
            tolerance, centerUncertainty, radiusUncertainty, zeroRadiusPolicy);
        var a = selectedEntryA.Circle;
        var b = selectedEntryB.Circle;
        var centers = selected.CenterDistance;
        if (!double.IsFinite(centers)) throw new InvalidOperationException("measure.circleSpacing produced non-finite output.");
        var gap = selected.Gap;
        var gapValid = selected.GapValid;
        var gapUncertainty = selected.GapUncertainty;
        var effectiveTolerance = selected.EffectiveTolerance;
        var externalGap = selected.ExternalGap;
        var internalGap = selected.InternalGap;
        var internalTangent = selected.InternalTangent;
        var boundariesIntersect = selected.BoundariesIntersect;
        var contained = selected.Contained;
        var disksIntersect = selected.DisksIntersect;
        var relation = selected.Relation;
        var hasPointCircle = selected.HasPointCircle;
        var pointCircleAllowed = selected.PointCircleAllowed;
        var gapConfidenceLower = selected.GapConfidenceLower;
        var gapConfidenceUpper = selected.GapConfidenceUpper;
        var tangentBandLow = selected.TangentBandLow;
        var tangentBandHigh = selected.TangentBandHigh;
        var centerDistanceUncertainty = selected.CenterDistanceUncertainty;

        // 门限独立的可选间隙/中心距判定：几何关系始终输出，公差语义不污染 gap 的物理含义。
        var minGap = node.GetDouble("minGap", 0);
        var maxGap = node.GetDouble("maxGap", 0);
        var maxCenterDistance = node.GetDouble("maxCenterDistance", 0);
        if (!double.IsFinite(minGap) || minGap < 0 || !double.IsFinite(maxGap) || maxGap < 0 ||
            !double.IsFinite(maxCenterDistance) || maxCenterDistance < 0)
            throw new InvalidOperationException("measure.circleSpacing minGap/maxGap/maxCenterDistance must be finite and >= 0 (0 disables each).");
        if (maxGap > 0 && minGap > maxGap)
            throw new InvalidOperationException("measure.circleSpacing minGap must not exceed maxGap.");
        var toleranceEnabled = minGap > 0 || maxGap > 0 || maxCenterDistance > 0;
        var gapGatesEnabled = minGap > 0 || maxGap > 0;
        var withinTolerance = false;
        var denseResampleRequired = false;
        string toleranceReason;
        if (!toleranceEnabled) toleranceReason = "not-evaluated";
        else if (maxCenterDistance > 0 && centers > maxCenterDistance + 1e-9) toleranceReason = "center-distance-exceeded";
        // 内含/相切时 gap 无物理意义，配置了间隙门限就必须显式失败，不能把缺失值当合格。
        else if (gapGatesEnabled && gap is null) toleranceReason = "gap-undefined";
        else if (minGap > 0 && gap is { } gMin && gMin < minGap - 1e-9) toleranceReason = "gap-below-minimum";
        else if (maxGap > 0 && gap is { } gMax && gMax > maxGap + 1e-9) toleranceReason = "gap-above-maximum";
        else
        {
            // 原始值在限内但不确定度区间越限：不能直接放行，要求提高拟合质量/复测。
            var centerUncertaintyExceeded = maxCenterDistance > 0 && centers + centerDistanceUncertainty > maxCenterDistance + 1e-9;
            var minGapUncertaintyExceeded = minGap > 0 && gapConfidenceLower is { } low && low < minGap - 1e-9;
            var maxGapUncertaintyExceeded = maxGap > 0 && gapConfidenceUpper is { } high && high > maxGap + 1e-9;
            if (centerUncertaintyExceeded || minGapUncertaintyExceeded || maxGapUncertaintyExceeded)
            {
                denseResampleRequired = true;
                toleranceReason = "uncertainty-exceeds-limits";
            }
            else { withinTolerance = true; toleranceReason = "ok"; }
        }
        var evaluationState = !toleranceEnabled ? "not-evaluated" : withinTolerance ? "pass" : "fail";

        // 批量统计：全部无序圆对的最大/最小圆心距与边缘距离。
        var pairCenterDistances = allPairs.Select(pair => pair.Geometry.CenterDistance).ToArray();
        var pairEdgeDistances = allPairs.Select(pair => pair.Geometry.EdgeDistance).ToArray();
        var minPairCenterDistance = pairCenterDistances.Min();
        var maxPairCenterDistance = pairCenterDistances.Max();
        var minPairEdgeDistance = pairEdgeDistances.Min();
        var maxPairEdgeDistance = pairEdgeDistances.Max();
        var validGapValues = allPairs.Where(pair => pair.Geometry.GapValid && pair.Geometry.Gap.HasValue)
            .Select(pair => pair.Geometry.Gap!.Value).ToArray();
        // 阵列节距统计：按排序后相邻圆对计算圆心节距与边缘节距。
        var adjacencyCenterPitches = adjacentPairs.Select(pair => pair.Geometry.CenterDistance).ToArray();
        var adjacencyEdgePitches = adjacentPairs.Select(pair => pair.Geometry.EdgeDistance).ToArray();
        var centerPitchStats = ComputeStats(adjacencyCenterPitches);
        var edgePitchStats = ComputeStats(adjacencyEdgePitches);
        var arrayPitchCv = centerPitchStats.Mean > 1e-12 ? centerPitchStats.StdDev / centerPitchStats.Mean : 0;
        var directionSumX = 0d; var directionSumY = 0d; var directionCount = 0;
        foreach (var pair in adjacentPairs)
        {
            if (!pair.Geometry.DirectionDefined) continue;
            directionSumX += pair.Geometry.DirectionUnitX;
            directionSumY += pair.Geometry.DirectionUnitY;
            directionCount++;
        }
        var arrayDirectionCoherence = directionCount > 0 ? MeasurementMath.Hypot(directionSumX, directionSumY) / directionCount : 0;
        var arrayDirectionDefined = directionCount > 0 && arrayDirectionCoherence > 1e-9;
        var arrayDirectionDegValue = arrayDirectionDefined
            ? NormalizeAngle360(Math.Atan2(directionSumY, directionSumX) * 180 / Math.PI) : 0;

        var sortedIndicesJson = JsonSerializer.Serialize(ordered.Select(entry => entry.InputIndex).ToArray());
        var orderedCirclesJson = JsonSerializer.Serialize(ordered.Select((entry, index) => new
        {
            index,
            inputIndex = entry.InputIndex,
            x = Math.Round(entry.Circle.X, 6),
            y = Math.Round(entry.Circle.Y, 6),
            radius = Math.Round(entry.Circle.Radius, 6)
        }).ToArray());
        var pairsJson = JsonSerializer.Serialize(allPairs.Select(pair => PairRow(pair.IndexA, pair.IndexB, ordered, pair.Geometry)).ToArray());
        var adjacentPairsJson = JsonSerializer.Serialize(adjacentPairs.Select(pair => PairRow(pair.IndexA, pair.IndexB, ordered, pair.Geometry)).ToArray());
        var nearestNeighbors = BuildNearestNeighbors(ordered, tolerance, centerUncertainty, radiusUncertainty, zeroRadiusPolicy);
        var nearestNeighborsJson = JsonSerializer.Serialize(nearestNeighbors);

        var diag = CoordinateValidation.Diagnostics(Type, ("centerDistance", centers), ("gap", gap), ("gapValid", gapValid),
            ("edgeDistance", selected.EdgeDistance), ("relation", relation),
            ("contained", contained), ("disksIntersect", disksIntersect), ("boundariesIntersect", boundariesIntersect),
            ("internalTangent", internalTangent), ("relationTolerancePx", tolerance),
            ("centerUncertaintyPx", centerUncertainty), ("radiusUncertaintyPx", radiusUncertainty),
            ("gapUncertaintyPx", gapUncertainty), ("effectiveRelationTolerancePx", effectiveTolerance),
            ("tangentBandLow", tangentBandLow), ("tangentBandHigh", tangentBandHigh),
            ("gapConfidenceLower", gapConfidenceLower), ("gapConfidenceUpper", gapConfidenceUpper),
            ("centerDistanceUncertaintyPx", centerDistanceUncertainty),
            ("denseResampleRequired", denseResampleRequired),
            ("externalGap", externalGap), ("internalGap", internalGap), ("radiusA", a.Radius), ("radiusB", b.Radius),
            ("minGap", minGap), ("maxGap", maxGap), ("maxCenterDistance", maxCenterDistance),
            ("toleranceEnabled", toleranceEnabled), ("withinTolerance", withinTolerance),
            ("hasPointCircle", hasPointCircle), ("zeroRadiusPolicy", zeroRadiusPolicy),
            ("pointCircleAllowed", pointCircleAllowed),
            ("gapDefinition", "centerDistance - radiusA - radiusB; only for non-contained, non-intersecting circles (allowed point circles included)"),
            ("spacingMode", resolvedSpacingMode), ("selectionRule", selectionRule),
            ("sortBy", sortByRaw), ("sortDescending", sortDescending), ("circleCount", circleCount),
            ("pairCount", allPairs.Count), ("indexA", selectedIndexA), ("indexB", selectedIndexB),
            ("inputIndexA", selectedEntryA.InputIndex), ("inputIndexB", selectedEntryB.InputIndex),
            ("directionAngleDeg", selected.DirectionAngleDeg), ("directionDeg360", selected.DirectionDeg360),
            ("minPairCenterDistance", minPairCenterDistance), ("maxPairCenterDistance", maxPairCenterDistance),
            ("minPairEdgeDistance", minPairEdgeDistance), ("maxPairEdgeDistance", maxPairEdgeDistance),
            ("validGapPairCount", validGapValues.Length),
            ("arrayPitchCount", adjacentPairs.Count), ("arrayPitchMean", centerPitchStats.Mean),
            ("arrayPitchMin", centerPitchStats.Min), ("arrayPitchMax", centerPitchStats.Max),
            ("arrayPitchStdDev", centerPitchStats.StdDev), ("arrayPitchRange", centerPitchStats.Range),
            ("arrayDirectionDeg", arrayDirectionDegValue), ("arrayDirectionDefined", arrayDirectionDefined),
            ("arrayDirectionCoherence", arrayDirectionCoherence),
            ("reason", toleranceReason), ("evaluationState", evaluationState));

        var outputs = new Dictionary<string, VisionValue> {
            ["centerDistance"] = VisionValue.Double(centers),
            ["edgeDistance"] = VisionValue.Double(selected.EdgeDistance),
            ["centerPitch"] = VisionValue.Double(centers),
            ["edgePitch"] = VisionValue.Double(selected.EdgeDistance),
            ["gapValid"] = VisionValue.Boolean(gapValid),
            ["hasPointCircle"] = VisionValue.Boolean(hasPointCircle),
            ["zeroRadiusPolicy"] = VisionValue.String(zeroRadiusPolicy == "allowpointcircle" ? "allowPointCircle" : "reject"),
            ["pointCircleAllowed"] = VisionValue.Boolean(pointCircleAllowed),
            ["gapDefinition"] = VisionValue.String("centerDistance - radiusA - radiusB; only for non-contained, non-intersecting circles (allowed point circles included)"),
            ["relation"] = VisionValue.String(relation), ["overlapping"] = VisionValue.Boolean(disksIntersect && !boundariesIntersect),
            ["disksIntersect"] = VisionValue.Boolean(disksIntersect), ["boundariesIntersect"] = VisionValue.Boolean(boundariesIntersect),
            ["contained"] = VisionValue.Boolean(contained),
            ["toleranceEnabled"] = VisionValue.Boolean(toleranceEnabled), ["withinTolerance"] = VisionValue.Boolean(withinTolerance),
            ["reason"] = VisionValue.String(toleranceReason), ["evaluationState"] = VisionValue.String(evaluationState),
            ["centerUncertaintyPx"] = VisionValue.Double(centerUncertainty),
            ["radiusUncertaintyPx"] = VisionValue.Double(radiusUncertainty),
            ["gapUncertaintyPx"] = VisionValue.Double(gapUncertainty),
            ["effectiveRelationTolerancePx"] = VisionValue.Double(effectiveTolerance),
            ["tangentBandLow"] = VisionValue.Double(tangentBandLow),
            ["tangentBandHigh"] = VisionValue.Double(tangentBandHigh),
            ["denseResampleRequired"] = VisionValue.Boolean(denseResampleRequired),
            ["directionAngleDeg"] = VisionValue.Double(selected.DirectionAngleDeg),
            ["directionDeg360"] = VisionValue.Double(selected.DirectionDeg360),
            ["directionUnitX"] = VisionValue.Double(selected.DirectionUnitX),
            ["directionUnitY"] = VisionValue.Double(selected.DirectionUnitY),
            ["directionDefined"] = VisionValue.Boolean(selected.DirectionDefined),
            ["spacingMode"] = VisionValue.String(resolvedSpacingMode),
            ["selectionRule"] = VisionValue.String(selectionRule),
            ["sortBy"] = VisionValue.String(sortByRaw), ["sortDescending"] = VisionValue.Boolean(sortDescending),
            ["circleCount"] = VisionValue.Integer(circleCount), ["pairCount"] = VisionValue.Integer(allPairs.Count),
            ["indexA"] = VisionValue.Integer(selectedIndexA), ["indexB"] = VisionValue.Integer(selectedIndexB),
            ["inputIndexA"] = VisionValue.Integer(selectedEntryA.InputIndex), ["inputIndexB"] = VisionValue.Integer(selectedEntryB.InputIndex),
            ["sortedIndicesJson"] = VisionValue.String(sortedIndicesJson),
            ["orderedCirclesJson"] = VisionValue.String(orderedCirclesJson),
            ["pairsJson"] = VisionValue.String(pairsJson),
            ["adjacentPairsJson"] = VisionValue.String(adjacentPairsJson),
            ["nearestNeighborsJson"] = VisionValue.String(nearestNeighborsJson),
            ["minPairCenterDistance"] = VisionValue.Double(minPairCenterDistance),
            ["maxPairCenterDistance"] = VisionValue.Double(maxPairCenterDistance),
            ["minPairEdgeDistance"] = VisionValue.Double(minPairEdgeDistance),
            ["maxPairEdgeDistance"] = VisionValue.Double(maxPairEdgeDistance),
            ["minSpacing"] = VisionValue.Double(minPairCenterDistance),
            ["maxSpacing"] = VisionValue.Double(maxPairCenterDistance),
            ["validGapPairCount"] = VisionValue.Integer(validGapValues.Length),
            ["arrayPitchCount"] = VisionValue.Integer(adjacentPairs.Count),
            ["arrayPitchMean"] = VisionValue.Double(centerPitchStats.Mean),
            ["arrayPitchMin"] = VisionValue.Double(centerPitchStats.Min),
            ["arrayPitchMax"] = VisionValue.Double(centerPitchStats.Max),
            ["arrayPitchStdDev"] = VisionValue.Double(centerPitchStats.StdDev),
            ["arrayPitchRange"] = VisionValue.Double(centerPitchStats.Range),
            ["arrayEdgePitchMean"] = VisionValue.Double(edgePitchStats.Mean),
            ["arrayEdgePitchMin"] = VisionValue.Double(edgePitchStats.Min),
            ["arrayEdgePitchMax"] = VisionValue.Double(edgePitchStats.Max),
            ["arrayEdgePitchStdDev"] = VisionValue.Double(edgePitchStats.StdDev),
            ["arrayEdgePitchRange"] = VisionValue.Double(edgePitchStats.Range),
            ["arrayPitchCoefficientOfVariation"] = VisionValue.Double(arrayPitchCv),
            ["arrayDirectionDeg"] = VisionValue.Double(arrayDirectionDegValue),
            ["arrayDirectionCoherence"] = VisionValue.Double(arrayDirectionCoherence),
            ["arrayDirectionDefined"] = VisionValue.Boolean(arrayDirectionDefined),
            ["diagnostics"] = VisionValue.String(diag) };
        if (validGapValues.Length > 0)
        {
            outputs["minPairGap"] = VisionValue.Double(validGapValues.Min());
            outputs["maxPairGap"] = VisionValue.Double(validGapValues.Max());
        }
        if (gap is { } validGap)
        {
            outputs["gap"] = VisionValue.Double(validGap);
            outputs["measurement"] = VisionValue.Measurement(new VisionMeasurement(validGap, "px", "minimumCircumferenceGap"));
            outputs["gapConfidenceLower"] = VisionValue.Double(gapConfidenceLower!.Value);
            outputs["gapConfidenceUpper"] = VisionValue.Double(gapConfidenceUpper!.Value);
        }
        var overlays = new List<VisionOverlay>
        {
            new("circle-centers", VisionOverlayType.Line, X: a.X, Y: a.Y, X2: b.X, Y2: b.Y, Stroke: "#722ed1", StrokeWidth: 1.5)
        };
        return ValueTask.FromResult(new NodeExecutorResult(outputs,
            new Dictionary<string, object?> { ["centerDistance"] = centers, ["edgeDistance"] = selected.EdgeDistance,
                ["gap"] = gap, ["gapValid"] = gapValid,
                ["hasPointCircle"] = hasPointCircle, ["zeroRadiusPolicy"] = zeroRadiusPolicy, ["pointCircleAllowed"] = pointCircleAllowed,
                ["overlapping"] = disksIntersect && !boundariesIntersect, ["disksIntersect"] = disksIntersect,
                ["boundariesIntersect"] = boundariesIntersect, ["contained"] = contained, ["relation"] = relation,
                ["minGap"] = minGap, ["maxGap"] = maxGap, ["maxCenterDistance"] = maxCenterDistance,
                ["toleranceEnabled"] = toleranceEnabled, ["withinTolerance"] = withinTolerance,
                ["centerUncertaintyPx"] = centerUncertainty, ["radiusUncertaintyPx"] = radiusUncertainty,
                ["gapUncertaintyPx"] = gapUncertainty, ["effectiveRelationTolerancePx"] = effectiveTolerance,
                ["gapConfidenceLower"] = gapConfidenceLower, ["gapConfidenceUpper"] = gapConfidenceUpper,
                ["denseResampleRequired"] = denseResampleRequired,
                ["directionAngleDeg"] = selected.DirectionAngleDeg, ["directionDeg360"] = selected.DirectionDeg360,
                ["spacingMode"] = resolvedSpacingMode, ["selectionRule"] = selectionRule,
                ["sortBy"] = sortByRaw, ["circleCount"] = circleCount, ["pairCount"] = allPairs.Count,
                ["indexA"] = selectedIndexA, ["indexB"] = selectedIndexB,
                ["inputIndexA"] = selectedEntryA.InputIndex, ["inputIndexB"] = selectedEntryB.InputIndex,
                ["minPairCenterDistance"] = minPairCenterDistance, ["maxPairCenterDistance"] = maxPairCenterDistance,
                ["minPairEdgeDistance"] = minPairEdgeDistance, ["maxPairEdgeDistance"] = maxPairEdgeDistance,
                ["arrayPitchCount"] = adjacentPairs.Count, ["arrayPitchMean"] = centerPitchStats.Mean,
                ["arrayPitchMin"] = centerPitchStats.Min, ["arrayPitchMax"] = centerPitchStats.Max,
                ["arrayPitchStdDev"] = centerPitchStats.StdDev, ["arrayPitchRange"] = centerPitchStats.Range,
                ["arrayDirectionDeg"] = arrayDirectionDegValue,
                ["reason"] = toleranceReason, ["evaluationState"] = evaluationState, ["diagnostics"] = diag },
            overlays));
    }

    private static void ValidateCircle(VisionCircle circle, string label)
    {
        if (!double.IsFinite(circle.X) || !double.IsFinite(circle.Y))
            throw new InvalidOperationException("Circle centers must be finite.");
        if (!double.IsFinite(circle.Radius) || circle.Radius < 0)
            throw new InvalidOperationException("Circle radii must be finite and non-negative.");
    }

    private static List<CircleEntry> ParseCirclesJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException("measure.circleSpacing circlesJson must be a JSON array of at least 2 circles.");
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"measure.circleSpacing circlesJson is not valid JSON: {ex.Message}");
        }
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("measure.circleSpacing circlesJson must be a JSON array of circles ({x,y,r} or [x,y,r]).");
            var entries = new List<CircleEntry>();
            var inputIndex = 0;
            foreach (var element in document.RootElement.EnumerateArray())
            {
                double x, y, radius;
                if (element.ValueKind == JsonValueKind.Object)
                {
                    x = ReadNumber(element, "x", inputIndex);
                    y = ReadNumber(element, "y", inputIndex);
                    radius = TryReadNumber(element, "r", out var rValue)
                        ? rValue
                        : TryReadNumber(element, "radius", out var radiusValue)
                            ? radiusValue
                            : throw new InvalidOperationException($"measure.circleSpacing circlesJson[{inputIndex}] must contain numeric x, y and r/radius.");
                }
                else if (element.ValueKind == JsonValueKind.Array && element.GetArrayLength() >= 3)
                {
                    x = element[0].GetDouble();
                    y = element[1].GetDouble();
                    radius = element[2].GetDouble();
                }
                else
                {
                    throw new InvalidOperationException($"measure.circleSpacing circlesJson[{inputIndex}] must be an object {{x,y,r}} or array [x,y,r].");
                }
                ValidateCircle(new VisionCircle(x, y, radius), $"circlesJson[{inputIndex}]");
                entries.Add(new CircleEntry(new VisionCircle(x, y, radius), inputIndex));
                inputIndex++;
            }
            if (entries.Count < 2)
                throw new InvalidOperationException($"measure.circleSpacing circlesJson requires at least 2 circles (got {entries.Count}).");
            if (entries.Count > MaxCircles)
                throw new InvalidOperationException($"measure.circleSpacing supports at most {MaxCircles} circles (got {entries.Count}).");
            return entries;
        }
    }

    private static double ReadNumber(JsonElement element, string name, int index)
    {
        if (!TryReadNumber(element, name, out var value))
            throw new InvalidOperationException($"measure.circleSpacing circlesJson[{index}] must contain numeric x, y and r/radius.");
        return value;
    }

    private static bool TryReadNumber(JsonElement element, string name, out double value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (property.Value.ValueKind != JsonValueKind.Number)
                throw new InvalidOperationException($"measure.circleSpacing circlesJson property '{name}' must be numeric.");
            value = property.Value.GetDouble();
            return true;
        }
        value = 0;
        return false;
    }

    private static List<CircleEntry> SortEntries(
        List<CircleEntry> entries, string sortBy, bool descending, double arrayDirectionDeg)
    {
        var radians = arrayDirectionDeg * Math.PI / 180;
        var ux = Math.Cos(radians);
        var uy = Math.Sin(radians);
        IEnumerable<CircleEntry> sorted = sortBy switch
        {
            "x" => entries.OrderBy(entry => entry.Circle.X).ThenBy(entry => entry.Circle.Y).ThenBy(entry => entry.InputIndex),
            "y" => entries.OrderBy(entry => entry.Circle.Y).ThenBy(entry => entry.Circle.X).ThenBy(entry => entry.InputIndex),
            "radius" => entries.OrderBy(entry => entry.Circle.Radius).ThenBy(entry => entry.InputIndex),
            "axis" => entries.OrderBy(entry => entry.Circle.X * ux + entry.Circle.Y * uy)
                .ThenBy(entry => entry.Circle.Y).ThenBy(entry => entry.InputIndex),
            _ => entries.OrderBy(entry => entry.InputIndex)
        };
        var list = sorted.ToList();
        if (descending) list.Reverse();
        return list;
    }

    private static PairGeometry ComputePair(
        VisionCircle first, VisionCircle second, double tolerance,
        double centerUncertainty, double radiusUncertainty, string zeroRadiusPolicy)
    {
        var centerDistance = MeasurementMath.Hypot(first.X - second.X, first.Y - second.Y);
        if (!double.IsFinite(centerDistance))
            throw new InvalidOperationException("measure.circleSpacing produced non-finite output.");
        var radiusDifference = Math.Abs(first.Radius - second.Radius);
        var gapUncertainty = Math.Sqrt(2) * centerUncertainty + Math.Sqrt(2) * radiusUncertainty;
        var effectiveTolerance = tolerance + gapUncertainty;
        var externalGap = Math.Abs(centerDistance - (first.Radius + second.Radius));
        var internalGap = Math.Abs(centerDistance - radiusDifference);
        var internalTangent = radiusDifference > 0 && internalGap <= effectiveTolerance;
        var boundariesIntersect = externalGap <= effectiveTolerance || internalTangent;
        var contained = !boundariesIntersect && centerDistance < radiusDifference;
        var disksIntersect = centerDistance <= first.Radius + second.Radius;
        var hasPointCircle = first.Radius == 0 || second.Radius == 0;
        var pointCircleAllowed = !hasPointCircle || zeroRadiusPolicy == "allowpointcircle";
        var gapValid = pointCircleAllowed && !contained && !boundariesIntersect;
        double? gap = gapValid ? centerDistance - first.Radius - second.Radius : null;
        double? gapConfidenceLower = gap is { } gapVal ? gapVal - gapUncertainty : null;
        double? gapConfidenceUpper = gap is { } gapVal2 ? gapVal2 + gapUncertainty : null;
        var relation = boundariesIntersect ? "tangent" : contained ? "contained" : disksIntersect ? "overlapping" : "separate";
        var dx = second.X - first.X;
        var dy = second.Y - first.Y;
        var directionAngle = Math.Atan2(dy, dx) * 180 / Math.PI;
        var directionDefined = centerDistance > 1e-12;
        var directionUnitX = directionDefined ? dx / centerDistance : 0;
        var directionUnitY = directionDefined ? dy / centerDistance : 0;
        return new PairGeometry(
            centerDistance, centerDistance - first.Radius - second.Radius, gapValid, gap, gapUncertainty,
            relation, contained, disksIntersect, boundariesIntersect, disksIntersect && !boundariesIntersect,
            hasPointCircle, pointCircleAllowed, effectiveTolerance,
            externalGap, internalGap, internalTangent,
            externalGap - gapUncertainty, externalGap + gapUncertainty, gapConfidenceLower, gapConfidenceUpper,
            Math.Sqrt(2) * centerUncertainty, directionAngle, NormalizeAngle360(directionAngle),
            directionUnitX, directionUnitY, directionDefined);
    }

    private static double NormalizeAngle360(double angle)
    {
        var value = angle % 360;
        return value < 0 ? value + 360 : value;
    }

    private static (double Mean, double Min, double Max, double StdDev, double Range) ComputeStats(double[] values)
    {
        if (values.Length == 0) return (0, 0, 0, 0, 0);
        var mean = values.Average();
        var min = values.Min();
        var max = values.Max();
        var stdDev = Math.Sqrt(values.Select(value => (value - mean) * (value - mean)).Average());
        return (mean, min, max, stdDev, max - min);
    }

    private static object PairRow(int indexA, int indexB, List<CircleEntry> ordered, PairGeometry geometry)
        => new
        {
            indexA, indexB,
            inputIndexA = ordered[indexA].InputIndex,
            inputIndexB = ordered[indexB].InputIndex,
            centerDistance = Math.Round(geometry.CenterDistance, 6),
            edgeDistance = Math.Round(geometry.EdgeDistance, 6),
            gap = geometry.Gap is { } gap ? Math.Round(gap, 6) : (double?)null,
            gapValid = geometry.GapValid,
            relation = geometry.Relation,
            directionAngleDeg = Math.Round(geometry.DirectionAngleDeg, 6),
            directionDeg360 = Math.Round(geometry.DirectionDeg360, 6)
        };

    private static object[] BuildNearestNeighbors(
        List<CircleEntry> ordered, double tolerance, double centerUncertainty, double radiusUncertainty, string zeroRadiusPolicy)
    {
        var rows = new List<object>();
        for (var i = 0; i < ordered.Count; i++)
        {
            var bestIndex = -1;
            var bestDistance = double.MaxValue;
            PairGeometry? bestGeometry = null;
            for (var j = 0; j < ordered.Count; j++)
            {
                if (i == j) continue;
                var geometry = ComputePair(ordered[i].Circle, ordered[j].Circle,
                    tolerance, centerUncertainty, radiusUncertainty, zeroRadiusPolicy);
                if (geometry.CenterDistance < bestDistance - 1e-12
                    || geometry.CenterDistance <= bestDistance + 1e-12 && bestIndex >= 0 && j < bestIndex)
                {
                    bestDistance = geometry.CenterDistance;
                    bestIndex = j;
                    bestGeometry = geometry;
                }
            }
            if (bestGeometry is null) continue;
            rows.Add(new
            {
                index = i, inputIndex = ordered[i].InputIndex,
                nearestIndex = bestIndex, nearestInputIndex = ordered[bestIndex].InputIndex,
                centerDistance = Math.Round(bestGeometry.CenterDistance, 6),
                edgeDistance = Math.Round(bestGeometry.EdgeDistance, 6),
                gapValid = bestGeometry.GapValid,
                gap = bestGeometry.Gap is { } gap ? Math.Round(gap, 6) : (double?)null,
                relation = bestGeometry.Relation,
                directionAngleDeg = Math.Round(bestGeometry.DirectionAngleDeg, 6),
                directionDeg360 = Math.Round(bestGeometry.DirectionDeg360, 6)
            });
        }
        return rows.ToArray();
    }
}

internal static class MultiPointFit
{
    public static (int SourceIndex, VisionPoint2D Point)[] ReadEntries(
        NodeExecutionContext context,
        CancellationToken cancellationToken,
        int minimumCount = 2)
    {
        var inputs = new SortedDictionary<int, VisionPoint2D>();
        foreach (var (name, value) in context.Inputs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!name.StartsWith("point", StringComparison.OrdinalIgnoreCase)) continue;
            if (!int.TryParse(name.AsSpan(5), out var index) || index is < 1 or > 12
                || !name.Equals($"point{index}", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Fit point inputs must be named point1 through point12.");
            var point = value.Require<VisionPoint2D>(name);
            if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
                throw new InvalidOperationException("Fit points must have finite coordinates.");
            if (!inputs.TryAdd(index, point)) throw new InvalidOperationException($"Fit input point{index} was supplied more than once.");
        }
        if (inputs.Count < minimumCount)
            throw new InvalidOperationException($"Connect at least {minimumCount} point inputs (point1 through point12).");
        return inputs.Select(pair => (pair.Key, pair.Value)).ToArray();
    }

    public static VisionPoint2D[] Read(NodeExecutionContext context, CancellationToken cancellationToken, int minimumCount = 2)
        => ReadEntries(context, cancellationToken, minimumCount).Select(entry => entry.Point).ToArray();

    // Production path: JLVision FitLineContourXld / FitCircleContourXld, then MAD residual
    // metrics (inlier count / RMS / max) in managed code. GeometryFitting remains available
    // for pure-managed unit tests; nodes must not invent a second fitting algorithm.
    public sealed record LineFitDetail(
        VisionLine2D Line, double RmsError, double MaxError, int InlierCount, int PointCount,
        bool[] InlierMask, double InlierLimit, int Iterations);

    public static GeometryFitting.LineFit LineFit(VisionPoint2D[] p, CancellationToken cancellationToken = default,
        double seedTolerancePx = SeedTolerancePx)
    {
        var detail = LineFitDetailed(p, cancellationToken, seedTolerancePx);
        return new(detail.Line, detail.RmsError, detail.MaxError, detail.InlierCount, detail.PointCount, detail.Line.AngleDeg);
    }

    public static LineFitDetail LineFitDetailed(VisionPoint2D[] p, CancellationToken cancellationToken = default,
        double seedTolerancePx = SeedTolerancePx)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Gross-outlier prefilter (pair consensus) before JLVision so a single leverage point
        // cannot warp FitLineContourXld; the geometric fit itself stays JLVision.
        var (seed, seedIterations) = LineInlierSeed(p, seedTolerancePx, cancellationToken);
        var line = JLVisionPointFitting.Line(seed);
        cancellationToken.ThrowIfCancellationRequested();
        var dx = line.End.X - line.Start.X;
        var dy = line.End.Y - line.Start.Y;
        var length = double.Hypot(dx, dy);
        if (!double.IsFinite(length) || length < 1e-12) throw new InvalidOperationException("JLVision line fit is degenerate.");
        dx /= length; dy /= length;
        var residuals = Residuals(p, pt => LineResidual(pt, line.Start, dx, dy), cancellationToken);
        var (limit, rms, maxErr, count) = MadInliers(residuals, 2, cancellationToken);
        var mask = new bool[p.Length];
        for (var i = 0; i < p.Length; i++) mask[i] = residuals[i] <= limit;
        if (count < p.Length && count >= 2)
        {
            var keep = Inliers(p, residuals, limit, cancellationToken);
            line = JLVisionPointFitting.Line(keep);
            cancellationToken.ThrowIfCancellationRequested();
            dx = line.End.X - line.Start.X; dy = line.End.Y - line.Start.Y;
            length = double.Hypot(dx, dy);
            if (!double.IsFinite(length) || length < 1e-12) throw new InvalidOperationException("JLVision line fit is degenerate after inlier refine.");
            dx /= length; dy /= length;
            var refined = Residuals(keep, pt => LineResidual(pt, line.Start, dx, dy), cancellationToken);
            rms = Rms(refined, cancellationToken);
            maxErr = refined.Max();
            count = keep.Length;
        }
        return new(line, rms, maxErr, count, p.Length, mask, limit, seedIterations);
    }

    private static (VisionPoint2D[] Inliers, int Iterations) LineInlierSeed(VisionPoint2D[] pts, double tolerancePx, CancellationToken cancellationToken)
    {
        if (pts.Length < 3) return (pts, 0);
        var candidates = pts.Length <= 120 ? pts : Enumerable.Range(0, 120).Select(i => pts[i * pts.Length / 120]).ToArray();
        var bestCount = 0;
        var bestScore = double.MaxValue;
        var bestOrigin = pts[0]; var bestX = 0d; var bestY = 0d;
        var iterations = 0;
        for (var i = 0; i < candidates.Length; i++)
        for (var j = i + 1; j < candidates.Length; j++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            iterations++;
            var pairDx = candidates[j].X - candidates[i].X; var pairDy = candidates[j].Y - candidates[i].Y;
            var len = double.Hypot(pairDx, pairDy);
            if (!double.IsFinite(len) || len < 1e-9) continue;
            pairDx /= len; pairDy /= len;
            var count = 0; var score = 0d;
            for (var k = 0; k < pts.Length; k++)
            {
                if ((k & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                var residual = LineResidual(pts[k], candidates[i], pairDx, pairDy);
                if (residual <= tolerancePx) count++;
                var capped = Math.Min(residual, tolerancePx);
                score += capped * capped;
            }
            if (count > bestCount || count == bestCount && score < bestScore)
            {
                bestCount = count; bestScore = score;
                bestOrigin = candidates[i]; bestX = pairDx; bestY = pairDy;
            }
        }
        if (bestCount < 2) return (pts, iterations);
        var inliers = new List<VisionPoint2D>(bestCount);
        for (var i = 0; i < pts.Length; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (LineResidual(pts[i], bestOrigin, bestX, bestY) <= tolerancePx) inliers.Add(pts[i]);
        }
        return (inliers.ToArray(), iterations);
    }

    public static GeometryFitting.CircleFit CircleFit(VisionPoint2D[] p, CancellationToken cancellationToken = default,
        double seedTolerancePx = SeedTolerancePx, int seedAttempts = 0)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (p.Length < 3) throw new InvalidOperationException("A circle fit requires at least three points.");
        // 最小二乘会被离群点整体拉偏，一旦圆本身偏了，MAD 就再也分不出内外点。
        // 先用确定性 3 点采样挑“支撑最多”的种子圆，再做 MAD 精修。
        var circle = p.Length > 3 ? RobustCircleSeed(p, cancellationToken, seedTolerancePx, seedAttempts) : JLVisionPointFitting.Circle(p);
        cancellationToken.ThrowIfCancellationRequested();
        var residuals = Residuals(p, pt => Math.Abs(double.Hypot(pt.X - circle.X, pt.Y - circle.Y) - circle.Radius), cancellationToken);
        var (limit, rms, maxErr, count) = MadInliers(residuals, 3, cancellationToken);
        if (count < p.Length && count >= 3)
        {
            var keep = Inliers(p, residuals, limit, cancellationToken);
            circle = JLVisionPointFitting.Circle(keep);
            cancellationToken.ThrowIfCancellationRequested();
            var refined = Residuals(keep, pt => Math.Abs(double.Hypot(pt.X - circle.X, pt.Y - circle.Y) - circle.Radius), cancellationToken);
            rms = Rms(refined, cancellationToken);
            maxErr = refined.Max();
            count = keep.Length;
        }
        return new(circle, rms, maxErr, count, p.Length);
    }

    /// <summary>支撑集固定的 2px 容差：只用于种子评估，不参与最终质量判定。</summary>
    private const double SeedTolerancePx = 2;

    private static VisionCircle RobustCircleSeed(VisionPoint2D[] p, CancellationToken cancellationToken,
        double seedTolerancePx = SeedTolerancePx, int requestedAttempts = 0)
    {
        // 种子采样依赖数组下标；先按坐标排序，保证同一点集重排后仍采样到相同三元组。
        var ordered = p.OrderBy(point => point.X).ThenBy(point => point.Y).ToArray();
        var best = JLVisionPointFitting.Circle(ordered);
        var bestCount = CountWithin(best, ordered, cancellationToken, seedTolerancePx);
        if (bestCount == ordered.Length) return best;
        var bestScore = double.MaxValue;
        uint state = 0x9E3779B9u;
        int Next(int bound) { state = unchecked(state * 1664525u + 1013904223u); return (int)(state % (uint)bound); }
        // 点数越多，单次采样成本越高；大轮廓降低采样次数，保持节拍稳定。
        var attempts = requestedAttempts > 0 ? requestedAttempts : ordered.Length > 200 ? 80 : 400;
        for (var attempt = 0; attempt < attempts && bestCount < ordered.Length; attempt++)
        {
            if ((attempt & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
            var i = Next(ordered.Length); var j = Next(ordered.Length); var k = Next(ordered.Length);
            if (i == j || j == k || i == k) continue;
            VisionCircle candidate;
            try { candidate = JLVisionPointFitting.Circle([ordered[i], ordered[j], ordered[k]]); }
            catch { continue; }
            if (!double.IsFinite(candidate.Radius) || candidate.Radius <= 0 || !double.IsFinite(candidate.X) || !double.IsFinite(candidate.Y)) continue;
            var count = CountWithin(candidate, ordered, cancellationToken, seedTolerancePx);
            var score = 0d;
            foreach (var point in ordered)
            {
                var residual = Math.Abs(double.Hypot(point.X - candidate.X, point.Y - candidate.Y) - candidate.Radius);
                score += Math.Min(residual, seedTolerancePx) * Math.Min(residual, seedTolerancePx);
            }
            if (count > bestCount || count == bestCount && score < bestScore)
            {
                bestCount = count; bestScore = score; best = candidate;
            }
        }
        return best;
    }

    private static int CountWithin(VisionCircle circle, VisionPoint2D[] points, CancellationToken cancellationToken,
        double tolerancePx = SeedTolerancePx)
    {
        var count = 0;
        for (var index = 0; index < points.Length; index++)
        {
            if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (Math.Abs(double.Hypot(points[index].X - circle.X, points[index].Y - circle.Y) - circle.Radius) <= tolerancePx) count++;
        }
        return count;
    }

    private static (double Limit, double Rms, double MaxError, int Count) MadInliers(double[] residuals, int minimumCount, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sorted = residuals.OrderBy(r => r).ToArray();
        var med = SortedMedian(sorted);
        var deviations = new double[residuals.Length];
        for (var i = 0; i < residuals.Length; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            deviations[i] = Math.Abs(residuals[i] - med);
        }
        Array.Sort(deviations);
        cancellationToken.ThrowIfCancellationRequested();
        var mad = 1.4826 * SortedMedian(deviations);
        var limit = Math.Min(double.MaxValue, Math.Max(3 * mad, 0.75));
        // Keep the reported threshold and the actual support set consistent.
        // Circle refinement needs three points; line refinement needs two.
        limit = Math.Max(limit, sorted[minimumCount - 1]);
        var inlierResiduals = sorted.TakeWhile(r => r <= limit).ToArray();
        return (limit, Rms(inlierResiduals, cancellationToken), inlierResiduals[^1], inlierResiduals.Length);
    }

    private static double SortedMedian(double[] sorted)
        => sorted.Length % 2 == 1 ? sorted[sorted.Length / 2]
            : sorted[sorted.Length / 2 - 1] + (sorted[sorted.Length / 2] - sorted[sorted.Length / 2 - 1]) / 2;

    private static double LineResidual(VisionPoint2D point, VisionPoint2D origin, double ux, double uy)
        => Math.Abs(Math.FusedMultiplyAdd(point.Y - origin.Y, ux, -(point.X - origin.X) * uy));

    private static double[] Residuals(VisionPoint2D[] points, Func<VisionPoint2D, double> measure, CancellationToken cancellationToken)
    {
        var residuals = new double[points.Length];
        for (var i = 0; i < points.Length; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var residual = measure(points[i]);
            if (!double.IsFinite(residual) || residual < 0)
                throw new InvalidOperationException("Fit residuals exceed the finite numeric range; adjust coordinates or units.");
            residuals[i] = residual;
        }
        return residuals;
    }

    private static VisionPoint2D[] Inliers(VisionPoint2D[] points, double[] residuals, double limit, CancellationToken cancellationToken)
    {
        var selected = new List<VisionPoint2D>();
        for (var i = 0; i < points.Length; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (residuals[i] <= limit) selected.Add(points[i]);
        }
        return selected.ToArray();
    }

    private static double Rms(double[] residuals, CancellationToken cancellationToken)
    {
        var maximum = residuals.Max();
        if (maximum == 0) return 0;
        var squares = 0d;
        for (var i = 0; i < residuals.Length; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var scaled = residuals[i] / maximum;
            squares += scaled * scaled;
        }
        cancellationToken.ThrowIfCancellationRequested();
        return maximum * Math.Sqrt(squares / residuals.Length);
    }

    public static VisionLine2D Line(VisionPoint2D[] p, CancellationToken cancellationToken = default) => LineFit(p, cancellationToken).Line;
    public static VisionCircle Circle(VisionPoint2D[] p, CancellationToken cancellationToken = default) => CircleFit(p, cancellationToken).Circle;

    /// <summary>全点 RMS：不剔除离群点，用来暴露“少数点撑起高置信结果”。</summary>
    public static double AllPointRms(VisionPoint2D[] points, VisionCircle circle, CancellationToken cancellationToken = default)
        => Rms(Residuals(points, pt => Math.Abs(double.Hypot(pt.X - circle.X, pt.Y - circle.Y) - circle.Radius), cancellationToken), cancellationToken);

    public static double AllPointRms(VisionPoint2D[] points, VisionLine2D line, CancellationToken cancellationToken = default)
    {
        var dx = line.End.X - line.Start.X; var dy = line.End.Y - line.Start.Y;
        var length = double.Hypot(dx, dy);
        if (!double.IsFinite(length) || length < 1e-12) throw new InvalidOperationException("JLVision line fit is degenerate.");
        return Rms(Residuals(points, pt => LineResidual(pt, line.Start, dx / length, dy / length), cancellationToken), cancellationToken);
    }

    /// <summary>
    /// 质量门：内点 RMS + 支撑数量 + 支撑比例三者同时约束。门限全关时返回 not-evaluated，避免“未设置即合格”。
    /// </summary>
    public static (bool Found, string Reason, bool GatesEnabled) EvaluateGates(
        double rms, int inlierCount, int pointCount, double maxRms, int minInlierCount, double minInlierRatio)
    {
        var enabled = maxRms > 0 || minInlierCount > 0 || minInlierRatio > 0;
        if (!enabled) return (true, "ok", false);
        if (inlierCount < minInlierCount) return (false, "insufficient-inliers", true);
        var ratio = pointCount == 0 ? 0 : (double)inlierCount / pointCount;
        if (minInlierRatio > 0 && ratio < minInlierRatio - 1e-12) return (false, "insufficient-inlier-ratio", true);
        if (maxRms > 0 && rms > maxRms) return (false, "rms-exceeded", true);
        return (true, "ok", true);
    }

}

public sealed class FitLineNode : IVisionNodeExecutor
{
    public string Type => "measure.fitLine";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var maxRms = node.GetDouble("maxRmsError", 0);
        if (!double.IsFinite(maxRms) || maxRms < 0) throw new InvalidOperationException("measure.fitLine maxRmsError must be finite and >= 0 (0 disables the gate).");
        var minInlierCount = node.GetInt("minInlierCount", 0);
        if (minInlierCount < 0) throw new InvalidOperationException("measure.fitLine minInlierCount must be >= 0 (0 disables the gate).");
        var minInlierRatio = node.GetDouble("minInlierRatio", 0);
        if (!double.IsFinite(minInlierRatio) || minInlierRatio is < 0 or > 1) throw new InvalidOperationException("measure.fitLine minInlierRatio must be within 0..1 (0 disables the gate).");
        var minSpan = node.GetDouble("minSpan", 0);
        if (!double.IsFinite(minSpan) || minSpan < 0) throw new InvalidOperationException("measure.fitLine minSpan must be finite and >= 0 (0 disables the gate).");
        var maxError = node.GetDouble("maxError", 0);
        if (!double.IsFinite(maxError) || maxError < 0) throw new InvalidOperationException("measure.fitLine maxError must be finite and >= 0 (0 disables the gate).");
        var maxOutlierRatio = node.GetDouble("maxOutlierRatio", 0);
        if (!double.IsFinite(maxOutlierRatio) || maxOutlierRatio is < 0 or > 1) throw new InvalidOperationException("measure.fitLine maxOutlierRatio must be within 0..1 (0 disables the gate).");
        var minDirectionConfidence = node.GetDouble("minDirectionConfidence", 0);
        if (!double.IsFinite(minDirectionConfidence) || minDirectionConfidence is < 0 or > 1) throw new InvalidOperationException("measure.fitLine minDirectionConfidence must be within 0..1 (0 disables the gate).");
        var maxConditionNumber = node.GetDouble("maxConditionNumber", 0);
        if (!double.IsFinite(maxConditionNumber) || maxConditionNumber < 0) throw new InvalidOperationException("measure.fitLine maxConditionNumber must be finite and >= 0 (0 disables the gate).");
        var fitMethod = LineFittingMethods.NormalizeMethod(node.GetString("fitMethod", "tukey"));

        var legacyThresholdParameter = node.GetDouble("seedInlierThresholdPx", 0);
        if (!double.IsFinite(legacyThresholdParameter) || legacyThresholdParameter is < 0 or > 100)
            throw new InvalidOperationException("measure.fitLine seedInlierThresholdPx must be within 0..100 (0 derives it automatically).");
        var thresholdParameter = node.GetDouble("seedInlierThreshold", 0);
        if (!double.IsFinite(thresholdParameter) || thresholdParameter is < 0 or > 1e9)
            throw new InvalidOperationException("measure.fitLine seedInlierThreshold must be finite and within 0..1e9 (0 derives it automatically).");
        var residualUnitRaw = (node.GetString("residualUnit", "auto") ?? "auto").Trim();
        if (residualUnitRaw.Length == 0) residualUnitRaw = "auto";
        if (residualUnitRaw.Length > 32) throw new InvalidOperationException("measure.fitLine residualUnit must be at most 32 characters.");
        var maxIterations = node.GetInt("maxIterations", 0);
        if (maxIterations is < 0 or > 100000) throw new InvalidOperationException("measure.fitLine maxIterations must be within 0..100000 (0 = automatic).");
        var ransacConfidence = node.GetDouble("ransacConfidence", 0.99);
        if (!double.IsFinite(ransacConfidence) || ransacConfidence is < 0.5 or > 0.999999)
            throw new InvalidOperationException("measure.fitLine ransacConfidence must be within 0.5..0.999999.");
        var randomSeed = node.GetInt("randomSeed", 0);
        if (randomSeed < 0) throw new InvalidOperationException("measure.fitLine randomSeed must be >= 0.");
        var duplicatePointPolicy = (node.GetString("duplicatePointPolicy", "report") ?? "report").Trim().ToLowerInvariant();
        if (duplicatePointPolicy is not ("report" or "dedupe"))
            throw new InvalidOperationException("measure.fitLine duplicatePointPolicy must be report or dedupe.");
        var maxEvidencePoints = node.GetInt("maxEvidencePoints", 256);
        if (maxEvidencePoints is < 1 or > 512)
            throw new InvalidOperationException("measure.fitLine maxEvidencePoints must be within 1..512.");
        var nearCoincidentTolerance = node.GetDouble("nearCoincidentTolerance", 1e-6);
        if (!double.IsFinite(nearCoincidentTolerance) || nearCoincidentTolerance is < 0 or > 1_000_000)
            throw new InvalidOperationException("measure.fitLine nearCoincidentTolerance must be finite within 0..1000000 (0 disables near-coincident pair counting).");

        // Optional PointList input (edge points, contour samples, caliper arrays); point1..point12 stays supported.
        var hasPointList = context.TryGetValue("points", out var pointListValue);
        var hasIndividualPoints = context.Inputs.Keys.Any(name =>
            name.StartsWith("point", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(name.AsSpan(5), out var slot) && slot is >= 1 and <= 12
            && name.Equals($"point{slot}", StringComparison.OrdinalIgnoreCase));
        if (hasPointList && hasIndividualPoints)
            throw new InvalidOperationException("measure.fitLine accepts either the points PointList or point1..point12 inputs, not both.");
        (int SourceIndex, VisionPoint2D Point)[] pointEntries;
        if (hasPointList)
        {
            var list = pointListValue.Require<IReadOnlyList<VisionPoint2D>>("points");
            if (list.Count < 2) throw new InvalidOperationException("measure.fitLine points input requires at least 2 points.");
            var entries = new List<(int SourceIndex, VisionPoint2D Point)>(list.Count);
            for (var i = 0; i < list.Count; i++)
            {
                if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (!double.IsFinite(list[i].X) || !double.IsFinite(list[i].Y))
                    throw new InvalidOperationException("Fit points must have finite coordinates.");
                entries.Add((i + 1, list[i]));
            }
            pointEntries = entries.ToArray();
        }
        else pointEntries = MultiPointFit.ReadEntries(context, cancellationToken);
        var points = pointEntries.Select(entry => entry.Point).ToArray();
        var nearCoincidentStats = AnalyzeNearCoincident(points, nearCoincidentTolerance, cancellationToken);
        var nearCoincidentPairs = nearCoincidentStats.PairCount;
        var nearCoincidentPoints = nearCoincidentStats.PointCount;
        var nearCoincident = nearCoincidentPairs > 0;
        var minPointSeparation = double.IsFinite(nearCoincidentStats.MinDistance) ? nearCoincidentStats.MinDistance : 0d;

        double[]? inputWeights = null;
        if (context.TryGetValue("weights", out var weightsValue))
        {
            var list = weightsValue.Require<IReadOnlyList<double>>("weights");
            if (list.Count != points.Length)
                throw new InvalidOperationException($"measure.fitLine weights count {list.Count} must match point count {points.Length}.");
            for (var i = 0; i < list.Count; i++)
            {
                if (!double.IsFinite(list[i]) || list[i] <= 0)
                    throw new InvalidOperationException("measure.fitLine weights must be finite and > 0.");
            }
            inputWeights = list.ToArray();
        }

        // 重复点会隐式增加权重：默认只报告，选择 dedupe 时按坐标去重后再拟合（权重按位置累加）。
        var distinctPoints = points.Distinct().ToArray();
        var duplicatePointCount = points.Length - distinctPoints.Length;
        VisionPoint2D[] fitPoints;
        double[]? fitWeights;
        if (duplicatePointPolicy == "dedupe")
        {
            var unique = new List<VisionPoint2D>();
            var sums = new List<double>();
            var indexByPoint = new Dictionary<VisionPoint2D, int>();
            for (var i = 0; i < points.Length; i++)
            {
                if (indexByPoint.TryGetValue(points[i], out var existing)) sums[existing] += inputWeights?[i] ?? 1;
                else
                {
                    indexByPoint[points[i]] = unique.Count;
                    unique.Add(points[i]);
                    sums.Add(inputWeights?[i] ?? 1);
                }
            }
            fitPoints = unique.ToArray();
            fitWeights = inputWeights is null ? null : sums.ToArray();
        }
        else
        {
            fitPoints = points;
            fitWeights = inputWeights;
        }
        if (fitPoints.Length < 2)
            throw new InvalidOperationException("measure.fitLine has fewer than two distinct points after deduplication.");

        // 阈值解析：新参数 seedInlierThreshold 优先；旧参数 seedInlierThresholdPx 继续兼容；
        // 都未设置时从点坐标噪声自动估计（单位无关），完全共线时回退旧的 2 默认值。
        string ResolveUnit(string fallback) => residualUnitRaw.Equals("auto", StringComparison.OrdinalIgnoreCase) ? fallback : residualUnitRaw;
        double seedThreshold;
        string seedThresholdSource;
        string residualUnit;
        if (thresholdParameter > 0)
        {
            seedThreshold = thresholdParameter;
            seedThresholdSource = "parameter";
            residualUnit = ResolveUnit("unitless");
        }
        else if (legacyThresholdParameter > 0)
        {
            seedThreshold = legacyThresholdParameter;
            seedThresholdSource = "parameter";
            residualUnit = "px";
        }
        else if (maxRms > 0)
        {
            seedThresholdSource = "maxRmsError";
            residualUnit = ResolveUnit("px");
            seedThreshold = string.Equals(residualUnit, "px", StringComparison.OrdinalIgnoreCase) ? Math.Max(maxRms, 0.75) : maxRms;
        }
        else
        {
            var estimated = LineFittingMethods.EstimateResidualThreshold(fitPoints, cancellationToken);
            if (estimated is > 0)
            {
                seedThreshold = estimated.Value;
                seedThresholdSource = "auto";
                residualUnit = ResolveUnit("unitless");
            }
            else
            {
                seedThreshold = 2;
                seedThresholdSource = "default";
                residualUnit = ResolveUnit("px");
            }
        }

        var useLegacyPath = fitMethod == "tukey" && fitWeights is null;
        LineFittingMethods.Result fitResult;
        if (useLegacyPath)
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var detail = MultiPointFit.LineFitDetailed(fitPoints, cancellationToken, seedThreshold);
            stopwatch.Stop();
            var ldx = detail.Line.End.X - detail.Line.Start.X;
            var ldy = detail.Line.End.Y - detail.Line.Start.Y;
            var llen = double.Hypot(ldx, ldy);
            if (!double.IsFinite(llen) || llen < 1e-12) throw new InvalidOperationException("JLVision line fit is degenerate.");
            fitResult = LineFittingMethods.BuildResult(fitPoints, null, detail.Line.Start.X, detail.Line.Start.Y, ldx / llen, ldy / llen,
                detail.InlierLimit, "tukey", detail.Iterations, stopwatch.Elapsed.TotalMilliseconds,
                fixedMask: detail.InlierMask, fixedLine: detail.Line, cancellationToken: cancellationToken);
        }
        else
        {
            fitResult = LineFittingMethods.Fit(fitPoints, new LineFittingMethods.Options(
                fitMethod, seedThreshold, fitWeights, maxIterations, ransacConfidence, randomSeed), cancellationToken);
        }
        var line = fitResult.Line;
        if (!double.IsFinite(fitResult.RmsError) || !double.IsFinite(fitResult.MaxError)) throw new InvalidOperationException("measure.fitLine produced non-finite residuals.");
        var allPointRms = MultiPointFit.AllPointRms(fitPoints, line, cancellationToken);

        var outliers = fitPoints.Length - fitResult.InlierCount;
        var inlierRatio = fitPoints.Length == 0 ? 0 : (double)fitResult.InlierCount / fitPoints.Length;
        var outlierRatio = fitPoints.Length == 0 ? 0 : (double)outliers / fitPoints.Length;
        var (found, reason, gatesEnabled) = MultiPointFit.EvaluateGates(fitResult.RmsError, fitResult.InlierCount, fitPoints.Length, maxRms, minInlierCount, minInlierRatio);
        var geometryGatesEnabled = minSpan > 0 || maxError > 0 || maxOutlierRatio > 0 || minDirectionConfidence > 0 || maxConditionNumber > 0;
        if (found)
        {
            if (maxError > 0 && fitResult.MaxError > maxError + 1e-12) { found = false; reason = "max-error-exceeded"; }
            else if (maxOutlierRatio > 0 && outlierRatio > maxOutlierRatio + 1e-12) { found = false; reason = "outlier-ratio-exceeded"; }
            else if (minSpan > 0 && fitResult.SupportSpan < minSpan - 1e-9) { found = false; reason = "span-insufficient"; }
            else if (maxConditionNumber > 0 && fitResult.ConditionNumber > maxConditionNumber) { found = false; reason = "condition-number-exceeded"; }
            else if (minDirectionConfidence > 0 && fitResult.Confidence < minDirectionConfidence - 1e-12) { found = false; reason = "direction-confidence-insufficient"; }
        }
        gatesEnabled = gatesEnabled || geometryGatesEnabled;

        // 方向极性显式化：angle 由 Start→End 决定，反向输入会差 180°，而平行度等下游只关心无向直线。
        var angleMod180 = VisionTransform2D.NormalizeAngleDeg(line.AngleDeg) % 180;
        if (angleMod180 < 0) angleMod180 += 180;
        // 极性按输入点序（首点→末点）在拟合方向上的投影判定：反向输入翻转符号，
        // 而角度本身可能被拟合库归一化，不能直接拿端点方向当极性。
        var dx = line.End.X - line.Start.X; var dy = line.End.Y - line.Start.Y;
        var length = double.Hypot(dx, dy);
        if (!(length > 1e-12) || !double.IsFinite(length)) throw new InvalidOperationException("measure.fitLine produced a degenerate line.");
        var axial = ((points[^1].X - points[0].X) * dx + (points[^1].Y - points[0].Y) * dy) / length;
        var directionSign = axial >= 0 ? 1 : -1;
        var endpointSource = useLegacyPath ? "legacy-jlvision-line" : "inlier-projection-extent";
        var evaluationState = !gatesEnabled ? "not-evaluated" : found ? "pass" : "fail";

        // Source indices are one-based input slot numbers (point1..point12) or one-based PointList positions.
        var evidenceClassificationThreshold = useLegacyPath ? seedThreshold : fitResult.InlierLimit;
        var evidence = new List<object>(pointEntries.Length);
        var evidenceInlierFlags = new bool[pointEntries.Length];
        var inlierSources = new List<int>();
        var outlierSources = new List<int>();
        var maxResidualValue = -1d;
        var maxResidualPoint = pointEntries[0].Point;
        var maxResidualSource = pointEntries[0].SourceIndex;
        for (var i = 0; i < pointEntries.Length; i++)
        {
            var entry = pointEntries[i];
            var sourceIndex = entry.SourceIndex;
            var point = entry.Point;
            var residual = Math.Abs((point.X - line.Start.X) * dy - (point.Y - line.Start.Y) * dx) / length;
            var isInlier = residual <= evidenceClassificationThreshold;
            evidenceInlierFlags[i] = isInlier;
            if (residual > maxResidualValue)
            {
                maxResidualValue = residual;
                maxResidualPoint = point;
                maxResidualSource = sourceIndex;
            }
            (isInlier ? inlierSources : outlierSources).Add(sourceIndex);
            evidence.Add(new
            {
                sourceIndex,
                sourcePort = hasPointList ? $"points[{sourceIndex - 1}]" : $"point{sourceIndex}",
                residual,
                isInlier
            });
        }
        var inlierSourcesJson = System.Text.Json.JsonSerializer.Serialize(inlierSources.Take(maxEvidencePoints).ToArray());
        var outlierSourcesJson = System.Text.Json.JsonSerializer.Serialize(outlierSources.Take(maxEvidencePoints).ToArray());
        var pointResidualsJson = System.Text.Json.JsonSerializer.Serialize(evidence.Take(maxEvidencePoints).ToArray());
        var evidenceTruncated = points.Length > maxEvidencePoints;
        var covarianceJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            method = fitResult.Method,
            unit = residualUnit,
            parameterization = "offsetAtWeightedCentroid,slope",
            sigma = fitResult.Sigma,
            offsetVariance = fitResult.OffsetVariance,
            slopeVariance = fitResult.SlopeVariance,
            offsetSlopeCovariance = fitResult.OffsetSlopeCovariance,
            covariance = new[]
            {
                new[] { fitResult.OffsetVariance, fitResult.OffsetSlopeCovariance },
                new[] { fitResult.OffsetSlopeCovariance, fitResult.SlopeVariance }
            },
            angleStdDevDeg = fitResult.AngleStdDevDeg,
            directionStdDevRad = fitResult.DirectionStdDevRad,
            lineOffsetStdDev = fitResult.LineOffsetStdDev,
            positionStdDev = fitResult.PositionStdDev,
            effectivePointCount = fitResult.EffectivePointCount,
            supportSpan = fitResult.SupportSpan,
            conditionNumber = fitResult.ConditionNumber
        });

        var diag = CoordinateValidation.Diagnostics(Type,
            ("pointCount", points.Length), ("inlierCount", fitResult.InlierCount), ("outlierCount", outliers),
            ("inlierRatio", inlierRatio), ("outlierRatio", outlierRatio),
            ("rmsError", fitResult.RmsError), ("maxError", fitResult.MaxError), ("allPointRmsError", allPointRms),
            ("maxRmsError", maxRms), ("minInlierCount", minInlierCount), ("minInlierRatio", minInlierRatio),
            ("minSpan", minSpan), ("maxErrorGate", maxError), ("maxOutlierRatio", maxOutlierRatio),
            ("minDirectionConfidence", minDirectionConfidence), ("maxConditionNumber", maxConditionNumber),
            ("gatesEnabled", gatesEnabled), ("found", found), ("reason", reason), ("evaluationState", evaluationState),
            ("fitMethod", fitResult.Method),
            ("seedInlierThresholdPx", seedThreshold), ("seedInlierThreshold", seedThreshold), ("residualUnit", residualUnit),
            ("seedThresholdSource", seedThresholdSource),
            ("duplicatePointPolicy", duplicatePointPolicy), ("duplicatePointCount", duplicatePointCount),
            ("fitPointCount", fitPoints.Length),
            ("nearCoincident", nearCoincident), ("nearCoincidentTolerance", nearCoincidentTolerance),
            ("nearCoincidentPairCount", nearCoincidentPairs), ("nearCoincidentPointCount", nearCoincidentPoints),
            ("minPointSeparation", minPointSeparation),
            ("startPointX", line.Start.X), ("startPointY", line.Start.Y),
            ("endPointX", line.End.X), ("endPointY", line.End.Y), ("endpointSource", endpointSource),
            ("evidenceClassificationThresholdPx", seedThreshold),
            ("evidenceClassificationThreshold", evidenceClassificationThreshold), ("evidenceClassificationUnit", residualUnit),
            ("sourceIndexBase", 1),
            ("maxEvidencePoints", maxEvidencePoints), ("evidenceTruncated", evidenceTruncated),
            ("inlierSourceIndicesTruncated", inlierSources.Count > maxEvidencePoints),
            ("outlierSourceIndicesTruncated", outlierSources.Count > maxEvidencePoints),
            ("length", line.Length), ("angleDeg", line.AngleDeg), ("angleMod180", angleMod180), ("directionSign", directionSign),
            ("polarityKnown", true),
            ("angleStdDevDeg", fitResult.AngleStdDevDeg), ("lineOffsetStdDev", fitResult.LineOffsetStdDev),
            ("directionStdDevRad", fitResult.DirectionStdDevRad), ("positionStdDev", fitResult.PositionStdDev),
            ("confidence", fitResult.Confidence), ("effectivePointCount", fitResult.EffectivePointCount),
            ("supportSpan", fitResult.SupportSpan), ("supportMaxGap", fitResult.SupportMaxGap), ("normalSpread", fitResult.NormalSpread),
            ("conditionNumber", fitResult.ConditionNumber), ("fitIterations", fitResult.Iterations), ("fitElapsedMs", fitResult.ElapsedMs),
            ("maxResidualSourceIndex", maxResidualSource), ("maxResidual", maxResidualValue));

        var overlays = new List<VisionOverlay>();
        var ux = dx / length; var uy = dy / length;
        var nx = -uy; var ny = ux;
        overlays.Add(new("fitline-fit", VisionOverlayType.Line, X: line.Start.X, Y: line.Start.Y, X2: line.End.X, Y2: line.End.Y,
            Stroke: "#1677ff", StrokeWidth: 2.5, Label: "fit"));
        overlays.Add(new("fitline-support-span", VisionOverlayType.Line, X: line.Start.X, Y: line.Start.Y, X2: line.End.X, Y2: line.End.Y,
            Stroke: "#13c2c2", StrokeWidth: 1.5, Label: "support"));
        VisionOverlayPoint[] Band(double halfWidth) =>
        [
            new(line.Start.X + nx * halfWidth, line.Start.Y + ny * halfWidth),
            new(line.End.X + nx * halfWidth, line.End.Y + ny * halfWidth),
            new(line.End.X - nx * halfWidth, line.End.Y - ny * halfWidth),
            new(line.Start.X - nx * halfWidth, line.Start.Y - ny * halfWidth)
        ];
        overlays.Add(new("fitline-error-band", VisionOverlayType.Polygon, Points: Band(Math.Max(0, fitResult.RmsError)),
            Stroke: "#91d5ff", StrokeWidth: 1, Fill: "rgba(145, 213, 255, 0.18)", Label: "rms-band"));
        overlays.Add(new("fitline-confidence-band", VisionOverlayType.Polygon, Points: Band(1.96 * Math.Max(0, fitResult.LineOffsetStdDev)),
            Stroke: "#b37feb", StrokeWidth: 1, Fill: "rgba(179, 127, 235, 0.12)", Label: "95%-ci"));
        var overlayCount = Math.Min(pointEntries.Length, maxEvidencePoints);
        for (var i = 0; i < overlayCount; i++)
        {
            var entry = pointEntries[i];
            var isInlier = evidenceInlierFlags[i];
            overlays.Add(new($"fitline-{(isInlier ? "inlier" : "outlier")}-{entry.SourceIndex}", VisionOverlayType.Point,
                X: entry.Point.X, Y: entry.Point.Y,
                Stroke: isInlier ? "#52c41a" : "#f5222d", StrokeWidth: isInlier ? 2 : 3, Label: $"#{entry.SourceIndex}"));
        }
        overlays.Add(new("fitline-max-residual", VisionOverlayType.Point, X: maxResidualPoint.X, Y: maxResidualPoint.Y,
            Stroke: "#fa8c16", StrokeWidth: 3, Label: "max-residual"));

        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue>
        {
            ["line"] = VisionValue.Line(line), ["length"] = VisionValue.Double(line.Length), ["angle"] = VisionValue.Double(line.AngleDeg),
            ["angleMod180"] = VisionValue.Double(angleMod180), ["directionSign"] = VisionValue.Integer(directionSign), ["polarityKnown"] = VisionValue.Boolean(true),
            ["rmsError"] = VisionValue.Double(fitResult.RmsError), ["maxError"] = VisionValue.Double(fitResult.MaxError), ["allPointRmsError"] = VisionValue.Double(allPointRms),
            ["inlierCount"] = VisionValue.Integer(fitResult.InlierCount), ["pointCount"] = VisionValue.Integer(points.Length), ["outlierCount"] = VisionValue.Integer(outliers),
            ["inlierRatio"] = VisionValue.Double(inlierRatio), ["outlierRatio"] = VisionValue.Double(outlierRatio),
            ["nearCoincident"] = VisionValue.Boolean(nearCoincident),
            ["nearCoincidentPairCount"] = VisionValue.Integer(nearCoincidentPairs),
            ["nearCoincidentPointCount"] = VisionValue.Integer(nearCoincidentPoints),
            ["nearCoincidentTolerance"] = VisionValue.Double(nearCoincidentTolerance),
            ["minPointSeparation"] = VisionValue.Double(minPointSeparation),
            ["startPoint"] = VisionValue.Point(line.Start), ["endPoint"] = VisionValue.Point(line.End),
            ["endpointSource"] = VisionValue.String(endpointSource),
            ["found"] = VisionValue.Boolean(found), ["reason"] = VisionValue.String(reason),
            ["duplicatePointCount"] = VisionValue.Integer(duplicatePointCount), ["fitPointCount"] = VisionValue.Integer(fitPoints.Length),
            ["duplicatePointPolicy"] = VisionValue.String(duplicatePointPolicy),
            ["inlierSourceIndicesJson"] = VisionValue.String(inlierSourcesJson),
            ["outlierSourceIndicesJson"] = VisionValue.String(outlierSourcesJson),
            ["pointResidualsJson"] = VisionValue.String(pointResidualsJson),
            ["evidenceTruncated"] = VisionValue.Boolean(evidenceTruncated),
            ["evidenceClassificationThresholdPx"] = VisionValue.Double(seedThreshold),
            ["evidenceClassificationThreshold"] = VisionValue.Double(evidenceClassificationThreshold),
            ["evidenceClassificationUnit"] = VisionValue.String(residualUnit),
            ["maxEvidencePoints"] = VisionValue.Integer(maxEvidencePoints),
            ["fitMethod"] = VisionValue.String(fitResult.Method),
            ["residualUnit"] = VisionValue.String(residualUnit),
            ["seedInlierThreshold"] = VisionValue.Double(seedThreshold),
            ["angleStdDev"] = VisionValue.Double(fitResult.AngleStdDevDeg),
            ["lineOffsetStdDev"] = VisionValue.Double(fitResult.LineOffsetStdDev),
            ["directionStdDev"] = VisionValue.Double(fitResult.DirectionStdDevRad),
            ["positionStdDev"] = VisionValue.Double(fitResult.PositionStdDev),
            ["confidence"] = VisionValue.Double(fitResult.Confidence),
            ["covarianceJson"] = VisionValue.String(covarianceJson),
            ["effectivePointCount"] = VisionValue.Double(fitResult.EffectivePointCount),
            ["supportSpan"] = VisionValue.Double(fitResult.SupportSpan),
            ["conditionNumber"] = VisionValue.Double(fitResult.ConditionNumber),
            ["fitIterations"] = VisionValue.Integer(fitResult.Iterations),
            ["fitElapsedMs"] = VisionValue.Double(fitResult.ElapsedMs),
            ["evaluationState"] = VisionValue.String(evaluationState), ["diagnostics"] = VisionValue.String(diag)
        }, new Dictionary<string, object?>
        {
            ["pointCount"] = points.Length, ["length"] = line.Length, ["angleDeg"] = line.AngleDeg,
            ["angleMod180"] = Math.Round(angleMod180, 6), ["directionSign"] = directionSign,
            ["fitMethod"] = fitResult.Method,
            ["seedInlierThresholdPx"] = Math.Round(seedThreshold, 6), ["seedInlierThreshold"] = Math.Round(seedThreshold, 6),
            ["seedThresholdSource"] = seedThresholdSource, ["residualUnit"] = residualUnit,
            ["duplicatePointPolicy"] = duplicatePointPolicy, ["duplicatePointCount"] = duplicatePointCount, ["fitPointCount"] = fitPoints.Length,
            ["inlierSourceIndicesJson"] = inlierSourcesJson, ["outlierSourceIndicesJson"] = outlierSourcesJson,
            ["pointResidualsJson"] = pointResidualsJson, ["evidenceTruncated"] = evidenceTruncated,
            ["maxEvidencePoints"] = maxEvidencePoints,
            ["rmsError"] = Math.Round(fitResult.RmsError, 4), ["maxError"] = Math.Round(fitResult.MaxError, 4), ["allPointRmsError"] = Math.Round(allPointRms, 4),
            ["inlierCount"] = fitResult.InlierCount, ["inlierRatio"] = Math.Round(inlierRatio, 6),
            ["outlierRatio"] = Math.Round(outlierRatio, 6),
            ["nearCoincident"] = nearCoincident, ["nearCoincidentPairCount"] = nearCoincidentPairs,
            ["nearCoincidentPointCount"] = nearCoincidentPoints,
            ["minPointSeparation"] = Math.Round(minPointSeparation, 6),
            ["endpointSource"] = endpointSource,
            ["angleStdDev"] = Math.Round(fitResult.AngleStdDevDeg, 6), ["lineOffsetStdDev"] = Math.Round(fitResult.LineOffsetStdDev, 6),
            ["directionStdDev"] = Math.Round(fitResult.DirectionStdDevRad, 6), ["positionStdDev"] = Math.Round(fitResult.PositionStdDev, 6),
            ["confidence"] = Math.Round(fitResult.Confidence, 6), ["effectivePointCount"] = Math.Round(fitResult.EffectivePointCount, 6),
            ["supportSpan"] = Math.Round(fitResult.SupportSpan, 6), ["conditionNumber"] = Math.Round(fitResult.ConditionNumber, 6),
            ["fitIterations"] = fitResult.Iterations, ["fitElapsedMs"] = Math.Round(fitResult.ElapsedMs, 3),
            ["found"] = found, ["reason"] = reason, ["evaluationState"] = evaluationState, ["diagnostics"] = diag
        }, overlays));
    }

    /// <summary>
    /// 近重合点检查：用网格统计间距 ≤ tolerance 的点对与涉及点数，并用平面扫描求最近点对距离。
    /// tolerance=0 只关闭网格配对统计（精确重复点仍由 duplicatePointCount 单独报告）。
    /// </summary>
    private static (double MinDistance, int PairCount, int PointCount) AnalyzeNearCoincident(
        VisionPoint2D[] points, double tolerance, CancellationToken cancellationToken)
    {
        var n = points.Length;
        if (n < 2) return (double.PositiveInfinity, 0, 0);
        var pairCount = 0;
        var involved = new bool[n];
        if (tolerance > 0)
        {
            var cells = new Dictionary<(long X, long Y), List<int>>();
            for (var i = 0; i < n; i++)
            {
                if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                var scaledX = points[i].X / tolerance;
                var scaledY = points[i].Y / tolerance;
                if (!double.IsFinite(scaledX) || !double.IsFinite(scaledY) ||
                    Math.Abs(scaledX) > 1e15 || Math.Abs(scaledY) > 1e15) continue;
                var cellX = (long)Math.Floor(scaledX);
                var cellY = (long)Math.Floor(scaledY);
                for (var dx = -1; dx <= 1; dx++)
                for (var dy = -1; dy <= 1; dy++)
                {
                    if (!cells.TryGetValue((cellX + dx, cellY + dy), out var bucket)) continue;
                    foreach (var j in bucket)
                    {
                        if (DistanceSquared(points[i], points[j]) > tolerance * tolerance) continue;
                        pairCount++;
                        involved[i] = true;
                        involved[j] = true;
                    }
                }
                if (!cells.TryGetValue((cellX, cellY), out var own)) cells[(cellX, cellY)] = own = new List<int>();
                own.Add(i);
            }
        }
        var pointCount = 0;
        for (var i = 0; i < involved.Length; i++)
            if (involved[i]) pointCount++;

        var order = Enumerable.Range(0, n).OrderBy(i => points[i].X).ThenBy(i => points[i].Y).ToArray();
        var bestSquared = DistanceSquared(points[order[0]], points[order[1]]);
        var active = new SortedSet<(double Y, int Index)>();
        var left = 0;
        for (var right = 0; right < n; right++)
        {
            if ((right & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var current = points[order[right]];
            var limit = Math.Sqrt(bestSquared);
            while (left < right && current.X - points[order[left]].X > limit)
            {
                active.Remove((points[order[left]].Y, order[left]));
                left++;
            }
            foreach (var item in active.GetViewBetween((current.Y - limit, int.MinValue), (current.Y + limit, int.MaxValue)))
            {
                var d2 = DistanceSquared(current, points[item.Index]);
                if (d2 < bestSquared) bestSquared = d2;
            }
            active.Add((current.Y, order[right]));
        }
        return (Math.Sqrt(bestSquared), pairCount, pointCount);
    }

    private static double DistanceSquared(VisionPoint2D a, VisionPoint2D b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return dx * dx + dy * dy;
    }
}

public sealed class FitCircleNode : IVisionNodeExecutor
{
    public string Type => "measure.fitCircle";

    private const int MaxOverlayPoints = 512;

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var maxRms = node.GetDouble("maxRmsError", 0);
        if (!double.IsFinite(maxRms) || maxRms < 0)
            throw new InvalidOperationException("measure.fitCircle maxRmsError must be finite and >= 0 (0 disables the gate).");
        var minInlierCount = node.GetInt("minInlierCount", 0);
        if (minInlierCount < 0)
            throw new InvalidOperationException("measure.fitCircle minInlierCount must be >= 0 (0 disables the gate).");
        var minInlierRatio = node.GetDouble("minInlierRatio", 0);
        if (!double.IsFinite(minInlierRatio) || minInlierRatio is < 0 or > 1)
            throw new InvalidOperationException("measure.fitCircle minInlierRatio must be within 0..1 (0 disables the gate).");
        var seedToleranceParameter = node.GetDouble("seedInlierThresholdPx", 2);
        if (!double.IsFinite(seedToleranceParameter) || seedToleranceParameter is < 0 or > 100)
            throw new InvalidOperationException("measure.fitCircle seedInlierThresholdPx must be within 0..100 (0 uses the 2 px default).");
        var seedAttemptsParameter = node.GetInt("seedAttempts", 0);
        if (seedAttemptsParameter is < 0 or > 10000)
            throw new InvalidOperationException("measure.fitCircle seedAttempts must be within 0..10000 (0 auto).");
        var minAngleCoverage = node.GetDouble("minAngleCoverageDeg", 0);
        if (!double.IsFinite(minAngleCoverage) || minAngleCoverage is < 0 or > 359)
            throw new InvalidOperationException("measure.fitCircle minAngleCoverageDeg must be within 0..359 (0 disables).");

        var fitMethodInput = (node.GetString("fitMethod", "taubin") ?? "taubin").Trim();
        var fitMethodKey = fitMethodInput.ToLowerInvariant();
        if (fitMethodKey is not ("geometric" or "pratt" or "taubin" or "levenbergmarquardt" or "ransacgeometric"))
            throw new InvalidOperationException("measure.fitCircle fitMethod must be geometric, pratt, taubin, levenbergMarquardt or ransacGeometric.");
        var fitMethodOutput = fitMethodKey switch
        {
            "levenbergmarquardt" => "levenbergMarquardt",
            "ransacgeometric" => "ransacGeometric",
            _ => fitMethodKey
        };
        var outlierMethod = (node.GetString("outlierMethod", "mad") ?? "mad").Trim().ToLowerInvariant();
        if (outlierMethod is not ("mad" or "huber" or "tukey" or "ransac" or "none"))
            throw new InvalidOperationException("measure.fitCircle outlierMethod must be mad, huber, tukey, ransac or none.");
        var outlierThreshold = node.GetDouble("outlierThreshold", 0);
        if (!double.IsFinite(outlierThreshold) || outlierThreshold is < 0 or > 1_000_000)
            throw new InvalidOperationException("measure.fitCircle outlierThreshold must be within 0..1000000 (0 auto).");
        var maxIterations = node.GetInt("maxIterations", 8);
        if (maxIterations is < 1 or > 1000)
            throw new InvalidOperationException("measure.fitCircle maxIterations must be within 1..1000.");
        var keepBestConsensus = node.GetBool("keepBestConsensus", true);
        var allowMultipleRuns = node.GetBool("allowMultipleRuns", false);
        var minRadius = node.GetDouble("minRadius", 0);
        var maxRadius = node.GetDouble("maxRadius", 0);
        if (!double.IsFinite(minRadius) || minRadius is < 0 or > 1_000_000_000
            || !double.IsFinite(maxRadius) || maxRadius is < 0 or > 1_000_000_000
            || (minRadius > 0 && maxRadius > 0 && minRadius > maxRadius))
            throw new InvalidOperationException("measure.fitCircle minRadius/maxRadius must be finite >= 0 and satisfy minRadius <= maxRadius when both are enabled.");
        var minPointSpan = node.GetDouble("minPointSpan", 0);
        if (!double.IsFinite(minPointSpan) || minPointSpan is < 0 or > 1_000_000_000)
            throw new InvalidOperationException("measure.fitCircle minPointSpan must be finite and >= 0 (0 disables).");
        var minInlierAngleCoverageDeg = node.GetDouble("minInlierAngleCoverageDeg", 0);
        if (!double.IsFinite(minInlierAngleCoverageDeg) || minInlierAngleCoverageDeg is < 0 or > 359)
            throw new InvalidOperationException("measure.fitCircle minInlierAngleCoverageDeg must be within 0..359 (0 disables).");
        var maxAngularGapDegLimit = node.GetDouble("maxAngularGapDeg", 0);
        if (!double.IsFinite(maxAngularGapDegLimit) || maxAngularGapDegLimit is < 0 or > 360)
            throw new InvalidOperationException("measure.fitCircle maxAngularGapDeg must be within 0..360 (0 disables).");
        var maxCenterShift = node.GetDouble("maxCenterShift", 0);
        if (!double.IsFinite(maxCenterShift) || maxCenterShift is < 0 or > 1_000_000_000)
            throw new InvalidOperationException("measure.fitCircle maxCenterShift must be finite and >= 0 (0 disables).");
        var maxConditionNumber = node.GetDouble("maxConditionNumber", 0);
        if (!double.IsFinite(maxConditionNumber) || maxConditionNumber is < 0 or > 1e15)
            throw new InvalidOperationException("measure.fitCircle maxConditionNumber must be within 0..1e15 (0 disables).");
        var maxCircles = node.GetInt("maxCircles", 1);
        if (maxCircles is < 1 or > 20)
            throw new InvalidOperationException("measure.fitCircle maxCircles must be within 1..20.");
        var selectionInput = (node.GetString("circleSelection", "maxSupport") ?? "maxSupport").Trim().ToLowerInvariant();
        if (selectionInput is not ("maxsupport" or "largestradius" or "smallestradius" or "leftmost" or "rightmost" or "topmost" or "bottommost" or "bestrms"))
            throw new InvalidOperationException("measure.fitCircle circleSelection must be maxSupport, largestRadius, smallestRadius, leftmost, rightmost, topmost, bottommost or bestRms.");
        var selectionOutput = selectionInput switch
        {
            "maxsupport" => "maxSupport",
            "largestradius" => "largestRadius",
            "smallestradius" => "smallestRadius",
            "bestrms" => "bestRms",
            _ => selectionInput
        };
        var maxEvidencePoints = node.GetInt("maxEvidencePoints", 2000);
        if (maxEvidencePoints is < 1 or > 20000)
            throw new InvalidOperationException("measure.fitCircle maxEvidencePoints must be within 1..20000.");

        // 可选 PointList 端口突破 point1..12 上限；与单点端口同时连接时拒绝，避免隐式合并出不可追溯的点序。
        var hasPointList = context.TryGetValue("points", out var pointListValue);
        var hasIndividualPoints = context.Inputs.Keys.Any(name =>
            name.StartsWith("point", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(name.AsSpan(5), out var slot) && slot is >= 1 and <= 12
            && name.Equals($"point{slot}", StringComparison.OrdinalIgnoreCase));
        if (hasPointList && hasIndividualPoints)
            throw new InvalidOperationException("measure.fitCircle accepts either the points PointList or point1..point12 inputs, not both.");
        VisionPoint2D[] points;
        if (hasPointList)
        {
            var list = pointListValue.Require<IReadOnlyList<VisionPoint2D>>("points");
            BestFitMath.ValidatePoints(list, Type, "points");
            points = list.ToArray();
            if (points.Length < 3)
                throw new InvalidOperationException("measure.fitCircle points input requires at least 3 points.");
        }
        else points = MultiPointFit.Read(context, cancellationToken, minimumCount: 3);

        double[]? inputWeights = null;
        if (context.TryGetValue("weights", out var weightsValue))
        {
            var weightList = weightsValue.Require<IReadOnlyList<double>>("weights");
            if (weightList.Count != points.Length)
                throw new InvalidOperationException(
                    $"measure.fitCircle weights length ({weightList.Count}) must match the number of fit points ({points.Length}).");
            inputWeights = new double[weightList.Count];
            for (var i = 0; i < weightList.Count; i++)
            {
                var weight = weightList[i];
                if (!double.IsFinite(weight) || weight < 0)
                    throw new InvalidOperationException("measure.fitCircle weights must be finite and >= 0.");
                inputWeights[i] = weight;
            }
        }

        var seedTolerance = seedToleranceParameter > 0 ? seedToleranceParameter : 2;
        var seedAttempts = seedAttemptsParameter > 0 ? seedAttemptsParameter : points.Length > 200 ? 80 : 400;
        var fitPoints = new CircleFitting.CirclePoint[points.Length];
        for (var i = 0; i < points.Length; i++)
            fitPoints[i] = new CircleFitting.CirclePoint(points[i].X, points[i].Y, inputWeights is null ? 1d : inputWeights[i]);

        var result = CircleFitting.Fit(fitPoints, new CircleFitting.CircleFitOptions
        {
            FitMethod = fitMethodKey,
            OutlierMethod = outlierMethod,
            OutlierThreshold = outlierThreshold,
            MaxIterations = maxIterations,
            MinInlierCount = minInlierCount,
            SeedInlierThresholdPx = seedTolerance,
            SeedAttempts = seedAttemptsParameter,
            KeepBestConsensus = keepBestConsensus,
            AllowMultipleRuns = allowMultipleRuns,
            MaxCircles = maxCircles,
            CircleSelection = selectionInput
        }, cancellationToken);
        var circle = result.Circle;
        if (!double.IsFinite(result.RmsError) || !double.IsFinite(result.MaxError) || !double.IsFinite(circle.Radius) || circle.Radius <= 0)
            throw new InvalidOperationException("measure.fitCircle produced a non-finite or non-positive circle.");

        var violations = new List<string>();
        if (minInlierCount > 0 && result.InlierCount < minInlierCount) violations.Add("insufficient-inliers");
        if (minInlierRatio > 0 && result.InlierRatio < minInlierRatio - 1e-12) violations.Add("insufficient-inlier-ratio");
        if (maxRms > 0 && result.RmsError > maxRms + 1e-12) violations.Add("rms-exceeded");
        if (minAngleCoverage > 0 && result.AngleCoverageDeg + 1e-9 < minAngleCoverage) violations.Add("angle-coverage-insufficient");
        if (minRadius > 0 && circle.Radius + 1e-12 < minRadius) violations.Add("radius-below-min");
        if (maxRadius > 0 && circle.Radius > maxRadius + 1e-12) violations.Add("radius-above-max");
        if (minPointSpan > 0 && result.PointSpan + 1e-9 < minPointSpan) violations.Add("point-span-too-small");
        if (minInlierAngleCoverageDeg > 0 && result.AngleCoverageDeg + 1e-9 < minInlierAngleCoverageDeg) violations.Add("inlier-angle-coverage-insufficient");
        if (maxAngularGapDegLimit > 0 && result.MaxAngularGapDeg > maxAngularGapDegLimit + 1e-9) violations.Add("angular-gap-exceeded");
        if (maxCenterShift > 0 && result.CenterShift > maxCenterShift + 1e-9) violations.Add("center-shift-exceeded");
        if (maxConditionNumber > 0 && result.ConditionNumber > maxConditionNumber + 1e-9) violations.Add("condition-number-exceeded");

        var gatesEnabled = maxRms > 0 || minInlierCount > 0 || minInlierRatio > 0 || minAngleCoverage > 0
            || minRadius > 0 || maxRadius > 0 || minPointSpan > 0 || minInlierAngleCoverageDeg > 0
            || maxAngularGapDegLimit > 0 || maxCenterShift > 0 || maxConditionNumber > 0;
        var qualityPassed = violations.Count == 0;
        var fitFound = result.FitFound;
        var found = fitFound && qualityPassed;
        var reason = violations.Count == 0 ? "ok" : violations[0];
        var evaluationState = !gatesEnabled ? "not-evaluated" : qualityPassed ? "pass" : "fail";
        var coveragePassed = minAngleCoverage <= 0 || result.AngleCoverageDeg + 1e-9 >= minAngleCoverage;

        var inlierSources = result.InlierIndices.Select(index => index + 1).ToArray();
        var outlierSources = result.OutlierIndices.Select(index => index + 1).ToArray();
        var evidenceTruncated = points.Length > maxEvidencePoints;
        var inlierSourcesJson = System.Text.Json.JsonSerializer.Serialize(inlierSources.Take(maxEvidencePoints).ToArray());
        var outlierSourcesJson = System.Text.Json.JsonSerializer.Serialize(outlierSources.Take(maxEvidencePoints).ToArray());
        var evidence = new List<object>(Math.Min(points.Length, maxEvidencePoints));
        for (var i = 0; i < points.Length && i < maxEvidencePoints; i++)
        {
            var angle = Math.Atan2(points[i].Y - circle.Y, points[i].X - circle.X) * 180 / Math.PI;
            angle = ((angle % 360) + 360) % 360;
            evidence.Add(new
            {
                sourceIndex = i + 1,
                x = Math.Round(points[i].X, 6),
                y = Math.Round(points[i].Y, 6),
                residual = Math.Round(result.Residuals[i], 6),
                signedResidual = Math.Round(result.SignedResiduals[i], 6),
                angleDeg = Math.Round(angle, 4),
                isInlier = result.InlierMask[i],
                weight = inputWeights is null ? 1d : inputWeights[i]
            });
        }
        var pointResidualsJson = System.Text.Json.JsonSerializer.Serialize(evidence);
        var candidateObjects = result.Candidates.Select(candidate => new
        {
            x = Math.Round(candidate.Circle.X, 6),
            y = Math.Round(candidate.Circle.Y, 6),
            radius = Math.Round(candidate.Circle.Radius, 6),
            inlierCount = candidate.InlierCount,
            pointCount = candidate.PointCount,
            outlierCount = candidate.OutlierCount,
            inlierRatio = Math.Round(candidate.InlierRatio, 6),
            rmsError = Math.Round(candidate.RmsError, 6),
            maxError = Math.Round(candidate.MaxError, 6),
            angleCoverageDeg = Math.Round(candidate.AngleCoverageDeg, 4),
            maxAngularGapDeg = Math.Round(candidate.MaxAngularGapDeg, 4),
            conditionNumber = Math.Round(candidate.ConditionNumber, 6),
            centerStdDevX = Math.Round(candidate.CenterStdDevX, 6),
            centerStdDevY = Math.Round(candidate.CenterStdDevY, 6),
            radiusStdDev = Math.Round(candidate.RadiusStdDev, 6),
            radiusConfidence = Math.Round(candidate.RadiusConfidence, 6),
            centerStability = Math.Round(candidate.CenterStability, 6),
            arcStartAngleDeg = Math.Round(candidate.ArcStartAngleDeg, 4),
            arcEndAngleDeg = Math.Round(candidate.ArcEndAngleDeg, 4),
            arcDirection = candidate.ArcDirection,
            isFullCircle = candidate.IsFullCircle
        }).ToArray();
        var circleCandidatesJson = System.Text.Json.JsonSerializer.Serialize(candidateObjects);
        var qualityViolationsJson = System.Text.Json.JsonSerializer.Serialize(violations);
        var centerCovarianceJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            xx = Math.Round(result.CenterCovarianceXX, 9),
            xy = Math.Round(result.CenterCovarianceXY, 9),
            yy = Math.Round(result.CenterCovarianceYY, 9)
        });

        var overlayPointLimit = MaxOverlayPoints;
        var overlayTruncated = result.InlierCount > overlayPointLimit || result.OutlierCount > overlayPointLimit;
        var diag = CoordinateValidation.Diagnostics(Type,
            ("pointCount", points.Length), ("inlierCount", result.InlierCount), ("outlierCount", result.OutlierCount),
            ("inlierRatio", result.InlierRatio), ("rmsError", result.RmsError), ("maxError", result.MaxError),
            ("allPointRmsError", result.AllPointRmsError), ("maxRmsError", maxRms),
            ("minInlierCount", minInlierCount), ("minInlierRatio", minInlierRatio),
            ("fitMethod", fitMethodOutput), ("outlierMethod", outlierMethod), ("outlierThreshold", outlierThreshold),
            ("outlierIterations", result.OutlierIterations), ("refinementIterations", result.RefinementIterations),
            ("keepBestConsensus", keepBestConsensus), ("allowMultipleRuns", allowMultipleRuns),
            ("seedInlierThresholdPx", seedTolerance), ("seedAttempts", seedAttempts),
            ("gatesEnabled", gatesEnabled), ("fitFound", fitFound), ("qualityPassed", qualityPassed),
            ("found", found), ("reason", reason), ("evaluationState", evaluationState),
            ("angleCoverageDeg", result.AngleCoverageDeg), ("allPointAngleCoverageDeg", result.AllPointAngleCoverageDeg),
            ("minAngleCoverageDeg", minAngleCoverage), ("minInlierAngleCoverageDeg", minInlierAngleCoverageDeg),
            ("coveragePassed", coveragePassed), ("maxAngularGapDeg", result.MaxAngularGapDeg),
            ("maxAngularGapDegLimit", maxAngularGapDegLimit), ("gapStartAngleDeg", result.GapStartAngleDeg),
            ("gapEndAngleDeg", result.GapEndAngleDeg), ("arcStartAngleDeg", result.ArcStartAngleDeg),
            ("arcEndAngleDeg", result.ArcEndAngleDeg), ("arcCoverageDeg", result.ArcCoverageDeg),
            ("arcDirection", result.ArcDirection), ("isFullCircle", result.IsFullCircle),
            ("pointSpan", result.PointSpan), ("minPointSpan", minPointSpan),
            ("conditionNumber", result.ConditionNumber), ("maxConditionNumber", maxConditionNumber),
            ("centerShift", result.CenterShift), ("maxCenterShift", maxCenterShift),
            ("centerStdDevX", result.CenterStdDevX), ("centerStdDevY", result.CenterStdDevY),
            ("radiusStdDev", result.RadiusStdDev), ("radiusConfidence", result.RadiusConfidence),
            ("centerStability", result.CenterStability),
            ("minRadius", minRadius), ("maxRadius", maxRadius),
            ("weightedFit", result.WeightedFit), ("weightedPointCount", result.WeightedPointCount), ("weightSum", result.WeightSum),
            ("maxCircles", maxCircles), ("circleSelection", selectionOutput), ("candidateCount", result.Candidates.Count),
            ("maxEvidencePoints", maxEvidencePoints), ("evidenceTruncated", evidenceTruncated),
            ("overlayPointLimit", overlayPointLimit), ("overlayTruncated", overlayTruncated),
            ("radius", circle.Radius), ("centerX", circle.X), ("centerY", circle.Y));

        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["circle"] = VisionValue.Circle(circle),
            ["center"] = VisionValue.Point(new(circle.X, circle.Y)),
            ["radius"] = VisionValue.Double(circle.Radius),
            ["rmsError"] = VisionValue.Double(result.RmsError),
            ["maxError"] = VisionValue.Double(result.MaxError),
            ["allPointRmsError"] = VisionValue.Double(result.AllPointRmsError),
            ["inlierCount"] = VisionValue.Integer(result.InlierCount),
            ["pointCount"] = VisionValue.Integer(points.Length),
            ["outlierCount"] = VisionValue.Integer(result.OutlierCount),
            ["inlierRatio"] = VisionValue.Double(result.InlierRatio),
            ["found"] = VisionValue.Boolean(found),
            ["fitFound"] = VisionValue.Boolean(fitFound),
            ["qualityPassed"] = VisionValue.Boolean(qualityPassed),
            ["reason"] = VisionValue.String(reason),
            ["evaluationState"] = VisionValue.String(evaluationState),
            ["fitMethod"] = VisionValue.String(fitMethodOutput),
            ["outlierMethod"] = VisionValue.String(outlierMethod),
            ["outlierIterations"] = VisionValue.Integer(result.OutlierIterations),
            ["refinementIterations"] = VisionValue.Integer(result.RefinementIterations),
            ["seedInlierThresholdPx"] = VisionValue.Double(seedTolerance),
            ["seedAttempts"] = VisionValue.Integer(seedAttempts),
            ["angleCoverageDeg"] = VisionValue.Double(result.AngleCoverageDeg),
            ["coveragePassed"] = VisionValue.Boolean(coveragePassed),
            ["inlierAngleCoverageDeg"] = VisionValue.Double(result.AngleCoverageDeg),
            ["allPointAngleCoverageDeg"] = VisionValue.Double(result.AllPointAngleCoverageDeg),
            ["maxAngularGapDeg"] = VisionValue.Double(result.MaxAngularGapDeg),
            ["gapStartAngleDeg"] = VisionValue.Double(result.GapStartAngleDeg),
            ["gapEndAngleDeg"] = VisionValue.Double(result.GapEndAngleDeg),
            ["arcStartAngleDeg"] = VisionValue.Double(result.ArcStartAngleDeg),
            ["arcEndAngleDeg"] = VisionValue.Double(result.ArcEndAngleDeg),
            ["arcCoverageDeg"] = VisionValue.Double(result.ArcCoverageDeg),
            ["arcDirection"] = VisionValue.String(result.ArcDirection),
            ["isFullCircle"] = VisionValue.Boolean(result.IsFullCircle),
            ["pointSpan"] = VisionValue.Double(result.PointSpan),
            ["conditionNumber"] = VisionValue.Double(result.ConditionNumber),
            ["centerShift"] = VisionValue.Double(result.CenterShift),
            ["centerStdDevX"] = VisionValue.Double(result.CenterStdDevX),
            ["centerStdDevY"] = VisionValue.Double(result.CenterStdDevY),
            ["radiusStdDev"] = VisionValue.Double(result.RadiusStdDev),
            ["centerCovariance"] = VisionValue.String(centerCovarianceJson),
            ["radiusConfidence"] = VisionValue.Double(result.RadiusConfidence),
            ["centerStability"] = VisionValue.Double(result.CenterStability),
            ["candidateCount"] = VisionValue.Integer(result.Candidates.Count),
            ["circleCandidatesJson"] = VisionValue.String(circleCandidatesJson),
            ["inlierSourceIndicesJson"] = VisionValue.String(inlierSourcesJson),
            ["outlierSourceIndicesJson"] = VisionValue.String(outlierSourcesJson),
            ["pointResidualsJson"] = VisionValue.String(pointResidualsJson),
            ["evidenceTruncated"] = VisionValue.Boolean(evidenceTruncated),
            ["qualityViolationsJson"] = VisionValue.String(qualityViolationsJson),
            ["weightedFit"] = VisionValue.Boolean(result.WeightedFit),
            ["weightedPointCount"] = VisionValue.Integer(result.WeightedPointCount),
            ["weightSum"] = VisionValue.Double(result.WeightSum),
            ["diagnostics"] = VisionValue.String(diag)
        };
        var summary = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["pointCount"] = points.Length,
            ["x"] = Math.Round(circle.X, 6), ["y"] = Math.Round(circle.Y, 6), ["radius"] = Math.Round(circle.Radius, 6),
            ["rmsError"] = Math.Round(result.RmsError, 6), ["maxError"] = Math.Round(result.MaxError, 6),
            ["allPointRmsError"] = Math.Round(result.AllPointRmsError, 6),
            ["inlierCount"] = result.InlierCount, ["outlierCount"] = result.OutlierCount,
            ["inlierRatio"] = Math.Round(result.InlierRatio, 6),
            ["fitMethod"] = fitMethodOutput, ["outlierMethod"] = outlierMethod,
            ["outlierIterations"] = result.OutlierIterations, ["refinementIterations"] = result.RefinementIterations,
            ["seedInlierThresholdPx"] = Math.Round(seedTolerance, 4), ["seedAttempts"] = seedAttempts,
            ["angleCoverageDeg"] = Math.Round(result.AngleCoverageDeg, 4),
            ["maxAngularGapDeg"] = Math.Round(result.MaxAngularGapDeg, 4),
            ["arcStartAngleDeg"] = Math.Round(result.ArcStartAngleDeg, 4),
            ["arcEndAngleDeg"] = Math.Round(result.ArcEndAngleDeg, 4),
            ["arcDirection"] = result.ArcDirection, ["isFullCircle"] = result.IsFullCircle,
            ["pointSpan"] = Math.Round(result.PointSpan, 6),
            ["conditionNumber"] = Math.Round(result.ConditionNumber, 6),
            ["centerShift"] = Math.Round(result.CenterShift, 6),
            ["centerStdDevX"] = Math.Round(result.CenterStdDevX, 6),
            ["centerStdDevY"] = Math.Round(result.CenterStdDevY, 6),
            ["radiusStdDev"] = Math.Round(result.RadiusStdDev, 6),
            ["radiusConfidence"] = Math.Round(result.RadiusConfidence, 6),
            ["centerStability"] = Math.Round(result.CenterStability, 6),
            ["candidateCount"] = result.Candidates.Count,
            ["coveragePassed"] = coveragePassed,
            ["weightedFit"] = result.WeightedFit,
            ["fitFound"] = fitFound, ["qualityPassed"] = qualityPassed,
            ["found"] = found, ["reason"] = reason, ["evaluationState"] = evaluationState,
            ["algorithmBackend"] = "managed", ["diagnostics"] = diag
        };

        var overlays = BuildOverlays(result, points);
        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary, overlays));
    }

    private static List<VisionOverlay> BuildOverlays(CircleFitting.CircleFitResult result, VisionPoint2D[] points)
    {
        var overlays = new List<VisionOverlay>();
        var circle = result.Circle;
        overlays.Add(new VisionOverlay("fit-circle", VisionOverlayType.Circle,
            X: circle.X, Y: circle.Y, Radius: circle.Radius, Stroke: "#52c41a", StrokeWidth: 2.5,
            Label: $"R={circle.Radius:0.###}"));
        overlays.Add(new VisionOverlay("fit-center", VisionOverlayType.Point,
            X: circle.X, Y: circle.Y, Stroke: "#ff4d4f", StrokeWidth: 2));
        if (result.RmsError > 0 && circle.Radius > result.RmsError)
        {
            overlays.Add(new VisionOverlay("fit-error-band-outer", VisionOverlayType.Circle,
                X: circle.X, Y: circle.Y, Radius: circle.Radius + result.RmsError, Stroke: "#8c8c8c", StrokeWidth: 1));
            overlays.Add(new VisionOverlay("fit-error-band-inner", VisionOverlayType.Circle,
                X: circle.X, Y: circle.Y, Radius: Math.Max(0, circle.Radius - result.RmsError), Stroke: "#8c8c8c", StrokeWidth: 1));
        }
        if (!result.IsFullCircle && result.ArcCoverageDeg > 0)
        {
            overlays.Add(new VisionOverlay("fit-arc-coverage", VisionOverlayType.Polyline,
                Points: SampleArc(circle.X, circle.Y, circle.Radius, result.ArcStartAngleDeg, result.ArcCoverageDeg),
                Stroke: "#1677ff", StrokeWidth: 1.5, Label: $"coverage {result.ArcCoverageDeg:0.#}°"));
        }
        if (!result.IsFullCircle && result.MaxAngularGapDeg > 0)
        {
            overlays.Add(new VisionOverlay("fit-max-gap", VisionOverlayType.Polyline,
                Points: SampleArc(circle.X, circle.Y, circle.Radius, result.GapStartAngleDeg, result.MaxAngularGapDeg),
                Stroke: "#fa8c16", StrokeWidth: 1.5, Label: $"gap {result.MaxAngularGapDeg:0.#}°"));
        }

        var inlierShown = 0;
        var outlierShown = 0;
        for (var i = 0; i < points.Length; i++)
        {
            if (result.InlierMask[i])
            {
                if (inlierShown < MaxOverlayPoints)
                    overlays.Add(new VisionOverlay($"fit-inlier-{i}", VisionOverlayType.Point,
                        X: points[i].X, Y: points[i].Y, Stroke: "#52c41a", StrokeWidth: 1.5));
                inlierShown++;
            }
            else
            {
                if (outlierShown < MaxOverlayPoints)
                    overlays.Add(new VisionOverlay($"fit-outlier-{i}", VisionOverlayType.Point,
                        X: points[i].X, Y: points[i].Y, Stroke: "#ff4d4f", StrokeWidth: 1.5));
                outlierShown++;
            }
        }

        if (result.InlierIndices.Length > 0)
        {
            var worstIndex = result.InlierIndices[0];
            for (var i = 1; i < result.InlierIndices.Length; i++)
            {
                var index = result.InlierIndices[i];
                if (result.Residuals[index] > result.Residuals[worstIndex]) worstIndex = index;
            }
            var point = points[worstIndex];
            var dx = point.X - circle.X;
            var dy = point.Y - circle.Y;
            var distance = Math.Sqrt(dx * dx + dy * dy);
            if (distance > 1e-12)
            {
                var projection = new VisionPoint2D(
                    circle.X + dx / distance * circle.Radius,
                    circle.Y + dy / distance * circle.Radius);
                overlays.Add(new VisionOverlay("fit-max-residual-line", VisionOverlayType.Line,
                    X: point.X, Y: point.Y, X2: projection.X, Y2: projection.Y, Stroke: "#faad14", StrokeWidth: 1.5));
            }
            overlays.Add(new VisionOverlay("fit-max-residual", VisionOverlayType.Point,
                X: point.X, Y: point.Y, Stroke: "#faad14", StrokeWidth: 3,
                Label: $"max {result.MaxError:0.###}"));
        }

        for (var i = 1; i < result.Candidates.Count; i++)
        {
            var candidate = result.Candidates[i];
            overlays.Add(new VisionOverlay($"fit-circle-candidate-{i}", VisionOverlayType.Circle,
                X: candidate.Circle.X, Y: candidate.Circle.Y, Radius: candidate.Circle.Radius,
                Stroke: "#597ef7", StrokeWidth: 1.5));
        }
        return overlays;
    }

    private static IReadOnlyList<VisionOverlayPoint> SampleArc(double cx, double cy, double radius, double startDeg, double sweepDeg)
    {
        var sweep = Math.Clamp(sweepDeg, 0, 360);
        var segments = Math.Clamp((int)Math.Ceiling(sweep / 5), 8, 128);
        var points = new VisionOverlayPoint[segments + 1];
        for (var i = 0; i <= segments; i++)
        {
            var angle = (startDeg + sweep * i / segments) * Math.PI / 180;
            points[i] = new VisionOverlayPoint(cx + radius * Math.Cos(angle), cy + radius * Math.Sin(angle));
        }
        return points;
    }
}
