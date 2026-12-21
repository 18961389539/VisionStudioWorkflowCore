using System.Globalization;
using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// coordinate.distance（2026-12-18 扩展）：2D/3D 点对点（欧氏/曼哈顿/X/Y/Z 轴）、点到线（正交投影或
/// 有限线段夹取）、点到平面（正交投影）距离；显式 signed 选择、投影模式、单位自动换算（仅同坐标系内）、
/// 坐标系检查与一阶不确定度传播。不同坐标系绝不直接相减。
/// </summary>
public sealed class CoordinateDistanceNode : IVisionNodeExecutor
{
    private sealed record PlaneData(double Nx, double Ny, double Nz, double Px, double Py, double Pz, string Frame, string Unit);

    public string Type => "coordinate.distance";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        return CoordinateNodeDiagnostics.Guard(Type, () => ExecuteCore(context, node, cancellationToken));
    }

    private ValueTask<NodeExecutorResult> ExecuteCore(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var modeText = node.GetString("distanceMode", "pointToPoint").Trim().ToLowerInvariant();
        var mode = modeText switch
        {
            "pointtopoint" or "point-to-point" => "pointToPoint",
            "pointtoline" or "point-to-line" => "pointToLine",
            "pointtoplane" or "point-to-plane" => "pointToPlane",
            _ => throw new InvalidOperationException("coordinate.distance distanceMode must be pointToPoint, pointToLine or pointToPlane.")
        };
        var metric = node.GetString("metric", "euclidean").Trim().ToLowerInvariant();
        if (metric is not ("euclidean" or "manhattan" or "x" or "y" or "z"))
            throw new InvalidOperationException("coordinate.distance metric must be euclidean, manhattan, x, y or z.");
        var signed = node.GetBool("signed", false);
        var projectionText = node.GetString("projectionMode", "orthogonal").Trim().ToLowerInvariant();
        var projectionMode = projectionText switch
        {
            "orthogonal" => "orthogonal",
            "segment" => "segment",
            _ => throw new InvalidOperationException("coordinate.distance projectionMode must be orthogonal or segment.")
        };

        var hasPointA = context.TryGetValue("pointA", out var pointAValue);
        var hasPointB = context.TryGetValue("pointB", out var pointBValue);
        var hasPointA3D = context.TryGetValue("pointA3D", out var pointA3DValue);
        var hasPointB3D = context.TryGetValue("pointB3D", out var pointB3DValue);
        var hasLine = context.TryGetValue("line", out var lineValue);
        var has2D = hasPointA || hasPointB;
        var has3D = hasPointA3D || hasPointB3D;

        string frame, unit, dimension, metricOutput;
        var distance = 0d;
        var signedDistance = 0d;
        var dx = 0d; var dy = 0d; var dz = 0d;
        var distanceUncertainty = 0d;
        var uncertaintyKnown = false;
        var conversionApplied = false;
        double? projectedZ = null;
        string projectionOutput;
        var projectionApplied = false;
        VisionPoint2D? projected2D = null;
        VisionPoint2D? projected3D = null;
        string startLabel, endLabel;
        var extraDiagnostics = new List<(string Key, object? Value)>();
        var valid = true;
        var warnings = new List<(bool, string)>();
        double pointSigmaX = 0, pointSigmaY = 0, pointSigmaZ = 0;

        if (mode == "pointToPoint")
        {
            if (has2D && has3D)
                throw new InvalidOperationException("coordinate.distance.typeMismatch: pointToPoint accepts either 2D inputs (pointA/pointB) or 3D inputs (pointA3D/pointB3D), not both.");
            if (hasLine)
                throw new InvalidOperationException("coordinate.distance.conflictingInputs: line input is only used with distanceMode=pointToLine.");
            if (signed)
                throw new InvalidOperationException("coordinate.distance signed must be false for pointToPoint; signedDistance is only meaningful for pointToLine/pointToPlane (use metric=x/y/z or inspect dx/dy/dz for signed offsets).");
            if (has2D)
            {
                if (!hasPointA || !hasPointB)
                    throw new InvalidOperationException("coordinate.distance.missingInput: pointToPoint requires both pointA and pointB (2D) or both pointA3D and pointB3D (3D).");
                var a = CoordinateValidation.RequireFinitePoint(pointAValue.Require<VisionCoordinatePoint2D>("pointA"), "pointA");
                var b = CoordinateValidation.RequireFinitePoint(pointBValue.Require<VisionCoordinatePoint2D>("pointB"), "pointB");
                RequireSameFrame(a.Frame, b.Frame, "pointA", "pointB");
                var factor = RequireConvertibleUnit(a.Unit, b.Unit, "pointA", "pointB");
                conversionApplied = !a.Unit.Equals(b.Unit, StringComparison.OrdinalIgnoreCase);
                unit = a.Unit; frame = a.Frame; dimension = "2D";
                dx = b.X * factor - a.X;
                dy = b.Y * factor - a.Y;
                dz = 0;
                var (bx, by, bz) = Sigmas(b.Uncertainty);
                var (ax, ay, az) = Sigmas(a.Uncertainty);
                bx *= factor; by *= factor; bz *= factor;
                (distance, signedDistance, distanceUncertainty, uncertaintyKnown) = PointDistance(dx, dy, 0, metric, ax, ay, az, bx, by, bz);
                valid = a.Valid && b.Valid;
                if (!valid) warnings.Add((true, CoordinateWarnings.InvalidCoordinate));
                startLabel = $"{a.Frame}:{a.X},{a.Y}";
                endLabel = $"{b.Frame}:{b.X},{b.Y}";
                metricOutput = metric;
                extraDiagnostics.Add(("sourceUnitA", a.Unit));
                extraDiagnostics.Add(("sourceUnitB", b.Unit));
                extraDiagnostics.Add(("unitScale", factor));
                extraDiagnostics.Add(("sigmaA", new[] { ax, ay, az }));
                extraDiagnostics.Add(("sigmaB", new[] { bx, by, bz }));
            }
            else if (has3D)
            {
                if (!hasPointA3D || !hasPointB3D)
                    throw new InvalidOperationException("coordinate.distance.missingInput: pointToPoint requires both pointA3D and pointB3D (3D) or both pointA and pointB (2D).");
                var a = CoordinateValidation.RequireFinitePoint3D(pointA3DValue.Require<VisionCoordinatePoint3D>("pointA3D"), "pointA3D");
                var b = CoordinateValidation.RequireFinitePoint3D(pointB3DValue.Require<VisionCoordinatePoint3D>("pointB3D"), "pointB3D");
                RequireSameFrame(a.Frame, b.Frame, "pointA3D", "pointB3D");
                var factor = RequireConvertibleUnit(a.Unit, b.Unit, "pointA3D", "pointB3D");
                conversionApplied = !a.Unit.Equals(b.Unit, StringComparison.OrdinalIgnoreCase);
                unit = a.Unit; frame = a.Frame; dimension = "3D";
                dx = b.X * factor - a.X;
                dy = b.Y * factor - a.Y;
                dz = b.Z * factor - a.Z;
                var (ax, ay, az) = Sigmas(a.Uncertainty);
                var (bx, by, bz) = Sigmas(b.Uncertainty);
                bx *= factor; by *= factor; bz *= factor;
                (distance, signedDistance, distanceUncertainty, uncertaintyKnown) = PointDistance(dx, dy, dz, metric, ax, ay, az, bx, by, bz);
                valid = a.Valid && b.Valid;
                if (!valid) warnings.Add((true, CoordinateWarnings.InvalidCoordinate));
                startLabel = $"{a.Frame}:{a.X},{a.Y},{a.Z}";
                endLabel = $"{b.Frame}:{b.X},{b.Y},{b.Z}";
                metricOutput = metric;
                extraDiagnostics.Add(("sourceUnitA", a.Unit));
                extraDiagnostics.Add(("sourceUnitB", b.Unit));
                extraDiagnostics.Add(("unitScale", factor));
                extraDiagnostics.Add(("sigmaA", new[] { ax, ay, az }));
                extraDiagnostics.Add(("sigmaB", new[] { bx, by, bz }));
            }
            else
            {
                throw new InvalidOperationException("coordinate.distance.missingInput: pointToPoint requires pointA+pointB (2D) or pointA3D+pointB3D (3D).");
            }
            projectionOutput = "none";
        }
        else if (mode == "pointToLine")
        {
            if (hasPointB || hasPointB3D || hasPointA3D)
                throw new InvalidOperationException("coordinate.distance.conflictingInputs: pointToLine uses pointA (2D) and line only; pointB/pointB3D/pointA3D must not be connected.");
            if (!hasPointA || !hasLine)
                throw new InvalidOperationException("coordinate.distance.missingInput: pointToLine requires pointA (2D) and line inputs.");
            var point = CoordinateValidation.RequireFinitePoint(pointAValue.Require<VisionCoordinatePoint2D>("pointA"), "pointA");
            var line = lineValue.Require<VisionCoordinateLine2D>("line");
            var lineStart = CoordinateValidation.RequireFinitePoint(line.Start, "line.start");
            var lineEnd = CoordinateValidation.RequireFinitePoint(line.End, "line.end");
            RequireSameFrame(point.Frame, lineStart.Frame, "pointA", "line.start");
            RequireSameFrame(point.Frame, lineEnd.Frame, "pointA", "line.end");
            var factor0 = RequireConvertibleUnit(point.Unit, lineStart.Unit, "pointA", "line.start");
            var factor1 = RequireConvertibleUnit(point.Unit, lineEnd.Unit, "pointA", "line.end");
            conversionApplied = !point.Unit.Equals(lineStart.Unit, StringComparison.OrdinalIgnoreCase)
                || !point.Unit.Equals(lineEnd.Unit, StringComparison.OrdinalIgnoreCase);
            frame = point.Frame; unit = point.Unit; dimension = "point-line";
            var x0 = lineStart.X * factor0; var y0 = lineStart.Y * factor0;
            var x1 = lineEnd.X * factor1; var y1 = lineEnd.Y * factor1;
            var ux = x1 - x0; var uy = y1 - y0; var length = double.Hypot(ux, uy);
            if (!(length > 1e-12) || !double.IsFinite(length))
                throw new InvalidOperationException("coordinate.distance.degenerateLine: line has zero length (or non-finite endpoints) after unit conversion; cannot compute point-to-line distance.");
            var dirX = ux / length; var dirY = uy / length;
            var px = point.X; var py = point.Y;
            var along = (px - x0) * dirX + (py - y0) * dirY;
            var rawT = along / length;
            var signedOrthogonal = dirX * (py - y0) - dirY * (px - x0);
            double qx, qy, gradientX, gradientY;
            if (projectionMode == "segment")
            {
                var clampedT = Math.Clamp(rawT, 0d, 1d);
                qx = x0 + clampedT * ux; qy = y0 + clampedT * uy;
                var ex = px - qx; var ey = py - qy; var offset = double.Hypot(ex, ey);
                signedDistance = offset == 0 ? 0 : (signedOrthogonal < 0 ? -offset : offset);
                distance = signed ? signedDistance : offset;
                if (offset > 0) { gradientX = ex / offset; gradientY = ey / offset; }
                else { gradientX = 0; gradientY = 0; }
                extraDiagnostics.Add(("projectionT", Math.Clamp(rawT, 0d, 1d)));
                extraDiagnostics.Add(("projectionClamped", rawT < 0 || rawT > 1));
            }
            else
            {
                qx = x0 + rawT * ux; qy = y0 + rawT * uy;
                signedDistance = signedOrthogonal;
                distance = signed ? signedDistance : Math.Abs(signedOrthogonal);
                gradientX = -dirY;
                gradientY = dirX;
                extraDiagnostics.Add(("projectionT", rawT));
                extraDiagnostics.Add(("projectionClamped", false));
            }
            projected2D = new VisionPoint2D(qx, qy);
            projectionOutput = projectionMode;
            projectionApplied = true;
            metricOutput = signed ? "signed-projection" : projectionMode == "segment" ? "segment-projection" : "orthogonal-projection";
            var (ax, ay, _) = Sigmas(point.Uncertainty);
            distanceUncertainty = Math.Sqrt(gradientX * gradientX * ax * ax + gradientY * gradientY * ay * ay);
            uncertaintyKnown = ax > 0 || ay > 0;
            pointSigmaX = ax; pointSigmaY = ay;
            valid = point.Valid && lineStart.Valid && lineEnd.Valid;
            if (!valid) warnings.Add((true, CoordinateWarnings.InvalidCoordinate));
            startLabel = $"{point.Frame}:{point.X},{point.Y}";
            endLabel = $"line:{lineStart.Frame}:{lineStart.X},{lineStart.Y}->{lineEnd.X},{lineEnd.Y}";
            extraDiagnostics.Add(("sourceUnitA", point.Unit));
            extraDiagnostics.Add(("sourceUnitLineStart", lineStart.Unit));
            extraDiagnostics.Add(("sourceUnitLineEnd", lineEnd.Unit));
            extraDiagnostics.Add(("unitScaleLineStart", factor0));
            extraDiagnostics.Add(("unitScaleLineEnd", factor1));
            extraDiagnostics.Add(("linePointX", x0)); extraDiagnostics.Add(("linePointY", y0));
            extraDiagnostics.Add(("lineDirectionX", ux)); extraDiagnostics.Add(("lineDirectionY", uy));
            extraDiagnostics.Add(("signedConvention", "positive when point is on the left side of directed line Start->End (cross(AB, AP) > 0)"));
            extraDiagnostics.Add(("sigmaPoint", new[] { ax, ay }));
        }
        else
        {
            if (hasPointA || hasPointB || hasPointB3D || hasLine)
                throw new InvalidOperationException("coordinate.distance.conflictingInputs: pointToPlane uses pointA3D and planeJson only; 2D point inputs, pointB3D and line must not be connected.");
            if (!hasPointA3D)
                throw new InvalidOperationException("coordinate.distance.missingInput: pointToPlane requires pointA3D (CoordinatePoint3D).");
            if (projectionMode == "segment")
                throw new InvalidOperationException("coordinate.distance projectionMode must be orthogonal for pointToPlane (segment clamping applies only to pointToLine).");
            var point = CoordinateValidation.RequireFinitePoint3D(pointA3DValue.Require<VisionCoordinatePoint3D>("pointA3D"), "pointA3D");
            var plane = ParsePlane(node.GetString("planeJson", ""));
            RequireSameFrame(point.Frame, plane.Frame, "pointA3D", "plane");
            var factor = RequireConvertibleUnit(point.Unit, plane.Unit, "pointA3D", "plane");
            conversionApplied = !point.Unit.Equals(plane.Unit, StringComparison.OrdinalIgnoreCase);
            frame = point.Frame; unit = point.Unit; dimension = "point-plane";
            var normalLength = Math.Sqrt(plane.Nx * plane.Nx + plane.Ny * plane.Ny + plane.Nz * plane.Nz);
            if (!(normalLength > 1e-12) || !double.IsFinite(normalLength))
                throw new InvalidOperationException("coordinate.distance.planeInvalid: planeJson normal must be non-zero and finite.");
            var nx = plane.Nx / normalLength; var ny = plane.Ny / normalLength; var nz = plane.Nz / normalLength;
            var p0x = plane.Px * factor; var p0y = plane.Py * factor; var p0z = plane.Pz * factor;
            var ex = point.X - p0x; var ey = point.Y - p0y; var ez = point.Z - p0z;
            signedDistance = nx * ex + ny * ey + nz * ez;
            distance = signed ? signedDistance : Math.Abs(signedDistance);
            projected3D = new VisionPoint2D(point.X - signedDistance * nx, point.Y - signedDistance * ny);
            projectedZ = point.Z - signedDistance * nz;
            projectionOutput = "orthogonal";
            projectionApplied = true;
            metricOutput = signed ? "signed-plane" : "plane";
            var (ax, ay, az) = Sigmas(point.Uncertainty);
            distanceUncertainty = Math.Sqrt(nx * nx * ax * ax + ny * ny * ay * ay + nz * nz * az * az);
            uncertaintyKnown = ax > 0 || ay > 0 || az > 0;
            pointSigmaX = ax; pointSigmaY = ay; pointSigmaZ = az;
            valid = point.Valid;
            if (!valid) warnings.Add((true, CoordinateWarnings.InvalidCoordinate));
            startLabel = $"{point.Frame}:{point.X},{point.Y},{point.Z}";
            endLabel = $"plane:{plane.Frame}:n=({nx:0.###},{ny:0.###},{nz:0.###})";
            extraDiagnostics.Add(("sourceUnitPoint", point.Unit));
            extraDiagnostics.Add(("sourceUnitPlane", plane.Unit));
            extraDiagnostics.Add(("unitScalePlane", factor));
            extraDiagnostics.Add(("planeNormalRaw", new[] { plane.Nx, plane.Ny, plane.Nz }));
            extraDiagnostics.Add(("planeNormalUnit", new[] { nx, ny, nz }));
            extraDiagnostics.Add(("planePoint", new[] { p0x, p0y, p0z }));
            extraDiagnostics.Add(("signedConvention", "positive along the normalized plane normal (n . (P - P0)); negative on the opposite side"));
            extraDiagnostics.Add(("sigmaPoint", new[] { ax, ay, az }));
            extraDiagnostics.Add(("projectedZ", projectedZ));
        }

        if (!double.IsFinite(distance) || !double.IsFinite(signedDistance) || !double.IsFinite(distanceUncertainty))
            throw new InvalidOperationException("coordinate.distance produced a non-finite distance or uncertainty.");

        var coincidenceTolerance = node.GetDouble("coincidenceTolerance", 0);
        if (!double.IsFinite(coincidenceTolerance) || coincidenceTolerance < 0)
            throw new InvalidOperationException("coordinate.distance coincidenceTolerance must be finite and >= 0 (0 = coincident only when distance is exactly zero).");
        var magnitude = Math.Abs(signedDistance);
        var coincident = coincidenceTolerance > 0 ? magnitude <= coincidenceTolerance : magnitude == 0;
        var measurement = new VisionMeasurement(distance, unit, "Distance")
        {
            Start = startLabel,
            End = endLabel,
            Metric = metricOutput
        };

        var diag = CoordinateValidation.Diagnostics(Type,
            ("distance", distance), ("signedDistance", signedDistance), ("signed", signed), ("metric", metricOutput),
            ("mode", mode), ("dimension", dimension), ("dx", dx), ("dy", dy), ("dz", dz),
            ("dxContract", mode == "pointToPoint" ? "converted B - A in output unit" : "zero for pointToLine/pointToPlane; see projectedX/Y/Z"),
            ("frame", frame), ("unit", unit), ("coincident", coincident), ("coincidenceTolerance", coincidenceTolerance),
            ("distanceUncertainty", distanceUncertainty), ("uncertaintyKnown", uncertaintyKnown),
            ("uncertaintyConvention", "1-sigma first-order propagation; independent point sigmas added in quadrature (A^2+B^2); line/plane assumed exact; 0/unknown when all contributing sigmas are zero"),
            ("projectionMode", projectionOutput), ("projectionApplied", projectionApplied),
            ("projectedX", projected2D?.X ?? projected3D?.X), ("projectedY", projected2D?.Y ?? projected3D?.Y),
            ("unitConversionApplied", conversionApplied), ("unitConversionContract", "auto-converts only within the same frame between mechanical units (mm/cm/m/um/in); px is never mixed with mechanical units; frames are never auto-converted"),
            ("sigmaPoint", new[] { pointSigmaX, pointSigmaY, pointSigmaZ }),
            ("start", startLabel), ("end", endLabel));
        foreach (var (key, value) in extraDiagnostics)
            diag = AppendDiagnostic(diag, key, value);

        var envelope = new CoordinateEnvelope
        {
            Valid = valid, SourceFrame = frame, TargetFrame = frame, Unit = unit, TransformPath = frame,
            ConditionNumber = 0, Residual = 0,
            Warnings = CoordinateWarnings.Collect(warnings.ToArray())
        };
        var outputs = new Dictionary<string, VisionValue>
        {
            ["measurement"] = VisionValue.Measurement(measurement),
            ["distance"] = VisionValue.Double(distance),
            ["signedDistance"] = VisionValue.Double(signedDistance),
            ["dx"] = VisionValue.Double(dx), ["dy"] = VisionValue.Double(dy), ["dz"] = VisionValue.Double(dz),
            ["coincident"] = VisionValue.Boolean(coincident),
            ["metric"] = VisionValue.String(metricOutput),
            ["dimension"] = VisionValue.String(dimension),
            ["distanceUncertainty"] = VisionValue.Double(distanceUncertainty),
            ["uncertaintyKnown"] = VisionValue.Boolean(uncertaintyKnown),
            ["unit"] = VisionValue.String(unit), ["frame"] = VisionValue.String(frame),
            ["projectionMode"] = VisionValue.String(projectionOutput),
            ["projectionApplied"] = VisionValue.Boolean(projectionApplied),
            ["unitConversionApplied"] = VisionValue.Boolean(conversionApplied),
            ["diagnostics"] = VisionValue.String(diag)
        };
        if (projected2D is { } p2) { outputs["projectedX"] = VisionValue.Double(p2.X); outputs["projectedY"] = VisionValue.Double(p2.Y); }
        if (projected3D is { } p3)
        {
            outputs["projectedX"] = VisionValue.Double(p3.X);
            outputs["projectedY"] = VisionValue.Double(p3.Y);
            outputs["projectedZ"] = VisionValue.Double(projectedZ ?? 0);
        }
        var summary = new Dictionary<string, object?>
        {
            ["distance"] = Math.Round(distance, 6), ["signedDistance"] = signedDistance,
            ["unit"] = unit, ["frame"] = frame, ["coincident"] = coincident,
            ["metric"] = metricOutput, ["dimension"] = dimension,
            ["distanceUncertainty"] = distanceUncertainty, ["uncertaintyKnown"] = uncertaintyKnown,
            ["projectionMode"] = projectionOutput, ["projectionApplied"] = projectionApplied,
            ["unitConversionApplied"] = conversionApplied, ["diagnostics"] = diag
        };
        return ValueTask.FromResult(CoordinateNodeDiagnostics.Finish(Type, new NodeExecutorResult(outputs, summary), envelope));
    }

    private static (double Distance, double SignedDistance, double Uncertainty, bool UncertaintyKnown) PointDistance(
        double dx, double dy, double dz, string metric,
        double ax, double ay, double az, double bx, double by, double bz)
    {
        var vx = ax * ax + bx * bx;
        var vy = ay * ay + by * by;
        var vz = az * az + bz * bz;
        double distance;
        switch (metric)
        {
            case "x": distance = Math.Abs(dx); break;
            case "y": distance = Math.Abs(dy); break;
            case "z": distance = Math.Abs(dz); break;
            case "manhattan": distance = Math.Abs(dx) + Math.Abs(dy) + Math.Abs(dz); break;
            default: distance = double.Hypot(double.Hypot(dx, dy), dz); break;
        }
        var known = vx > 0 || vy > 0 || vz > 0;
        double uncertainty;
        if (metric is "x" or "y" or "z")
        {
            uncertainty = Math.Sqrt(metric == "x" ? vx : metric == "y" ? vy : vz);
        }
        else if (metric == "manhattan")
        {
            var sum = (dx != 0 ? vx : 0) + (dy != 0 ? vy : 0) + (dz != 0 ? vz : 0);
            uncertainty = sum > 0 ? Math.Sqrt(sum) : Math.Sqrt(vx + vy + vz);
        }
        else if (distance > 0)
        {
            var gx = dx / distance; var gy = dy / distance; var gz = dz / distance;
            uncertainty = Math.Sqrt(gx * gx * vx + gy * gy * vy + gz * gz * vz);
        }
        else
        {
            // Coincident points: the directional derivative is undefined; report the displacement-vector
            // RMS magnitude as a conservative 1-sigma bound rather than pretending certainty.
            uncertainty = Math.Sqrt(vx + vy + vz);
        }
        return (distance, distance, uncertainty, known);
    }

    private static (double X, double Y, double Z) Sigmas(VisionCoordinateUncertainty? uncertainty)
        => uncertainty is { } value ? (value.SigmaX, value.SigmaY, value.SigmaZ) : (0, 0, 0);

    private static void RequireSameFrame(string frameA, string frameB, string nameA, string nameB)
    {
        if (string.Equals(frameA, frameB, StringComparison.OrdinalIgnoreCase)) return;
        throw new InvalidOperationException(
            $"coordinate.distance mismatch (frame): {nameA} frame='{frameA}'; {nameB} frame='{frameB}'. Automatic coordinate-frame conversion is not allowed; transform both inputs to the same frame first.");
    }

    /// <summary>Returns the factor that converts a value in <paramref name="unitFrom"/> into <paramref name="unitTo"/>.</summary>
    private static double RequireConvertibleUnit(string unitTo, string unitFrom, string nameTo, string nameFrom)
    {
        if (TryConvertFactor(unitFrom, unitTo, out var factor)) return factor;
        throw new InvalidOperationException(
            $"coordinate.distance mismatch (unit): {nameTo} unit='{unitTo}'; {nameFrom} unit='{unitFrom}'. Units cannot be auto-converted (px is only convertible with px; mechanical units mm/cm/m/um/in convert among themselves).");
    }

    private static bool TryConvertFactor(string fromUnit, string toUnit, out double factor)
    {
        var from = fromUnit.Trim().ToLowerInvariant();
        var to = toUnit.Trim().ToLowerInvariant();
        if (from == to) { factor = 1; return true; }
        if (from == "px" || to == "px") { factor = 0; return false; }
        var fromMm = ToMillimeters(from); var toMm = ToMillimeters(to);
        if (!double.IsFinite(fromMm) || !double.IsFinite(toMm) || fromMm <= 0 || toMm <= 0) { factor = 0; return false; }
        factor = fromMm / toMm;
        return double.IsFinite(factor) && factor > 0;
    }

    private static double ToMillimeters(string unit) => unit switch
    {
        "mm" => 1d,
        "cm" => 10d,
        "m" => 1000d,
        "um" => 0.001d,
        "in" => 25.4d,
        _ => double.NaN
    };

    private static PlaneData ParsePlane(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException("coordinate.distance.planeInvalid: pointToPlane requires planeJson {normal:[nx,ny,nz], point:[px,py,pz], frame, unit}.");
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw PlaneError("planeJson must be a JSON object.");
            var normal = ReadTriple(root, "normal");
            var planePoint = ReadTriple(root, "point");
            var frame = RequirePlaneString(root, "frame");
            var unit = RequirePlaneString(root, "unit");
            CoordinateValidation.RequireUnit(unit, "plane.unit");
            return new PlaneData(normal[0], normal[1], normal[2], planePoint[0], planePoint[1], planePoint[2], frame, unit);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"coordinate.distance.planeInvalid: planeJson is not valid JSON: {ex.Message}", ex);
        }
    }

    private static double[] ReadTriple(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array || array.GetArrayLength() != 3)
            throw PlaneError($"planeJson '{name}' must be an array of 3 finite numbers.");
        var values = new double[3];
        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out var value) || !double.IsFinite(value) || Math.Abs(value) > 1e9)
                throw PlaneError($"planeJson '{name}' must contain finite numbers within +/-1e9.");
            values[index++] = value;
        }
        return values;
    }

    private static string RequirePlaneString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(element.GetString()))
            throw PlaneError($"planeJson requires a non-empty '{name}' string.");
        return element.GetString()!.Trim();
    }

    private static InvalidOperationException PlaneError(string detail) => new($"coordinate.distance.planeInvalid: {detail}");

    private static string AppendDiagnostic(string json, string key, object? value)
    {
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(json) is System.Text.Json.Nodes.JsonObject obj)
            {
                obj[key] = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(value));
                return obj.ToJsonString();
            }
        }
        catch (JsonException)
        {
            // diagnostics is best-effort text; keep the base payload instead of failing the node.
        }
        return json;
    }
}
