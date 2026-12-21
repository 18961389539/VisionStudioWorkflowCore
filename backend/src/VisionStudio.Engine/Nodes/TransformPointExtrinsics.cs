using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal sealed record ExtrinsicMapping(double[] Matrix, string PlaneFrame, string CameraFrame, string Unit);

internal static class TransformPointExtrinsics
{
    public static ExtrinsicMapping FromTransform(VisionTransform3D transform)
    {
        if (transform.Matrix.Length != 16) throw new InvalidOperationException("coordinate.transformPoint.extrinsicsInvalid: extrinsics Transform3D matrix must have 16 row-major entries.");
        var frames = new[] { transform.SourceFrame?.Trim() ?? "", transform.TargetFrame?.Trim() ?? "" };
        if (frames.Any(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException("coordinate.transformPoint.extrinsicsInvalid: extrinsics Transform3D requires non-empty sourceFrame (plane) and targetFrame (camera).");
        var unit = transform.Unit?.Trim() ?? "";
        if (unit is not ("mm" or "cm" or "m" or "um" or "in"))
            throw new InvalidOperationException($"coordinate.transformPoint.extrinsicsInvalid: extrinsics Transform3D unit '{unit}' must be mm, cm, m, um or in.");
        var matrix = transform.Matrix.ToArray();
        ValidateMatrix(matrix);
        return new ExtrinsicMapping(matrix, frames[0], frames[1], unit);
    }

    public static ExtrinsicMapping ParseJson(string json)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException ex) { throw new InvalidOperationException($"coordinate.transformPoint.extrinsicsInvalid: extrinsicsJson is not valid JSON: {ex.Message}", ex); }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("coordinate.transformPoint.extrinsicsInvalid: extrinsicsJson must be a JSON object.");
            var planeFrame = OptionalString(root, "sourceFrame") ?? OptionalString(root, "planeFrame") ?? "Plane";
            var cameraFrame = OptionalString(root, "targetFrame") ?? OptionalString(root, "cameraFrame") ?? "Camera";
            var unit = OptionalString(root, "unit") ?? "mm";
            if (unit is not ("mm" or "cm" or "m" or "um" or "in"))
                throw new InvalidOperationException($"coordinate.transformPoint.extrinsicsInvalid: extrinsicsJson unit '{unit}' must be mm, cm, m, um or in.");
            double[] matrix;
            if (root.TryGetProperty("matrix", out var matrixElement))
            {
                matrix = ReadMatrix(matrixElement);
            }
            else if (root.TryGetProperty("rvec", out var rvecElement) || root.TryGetProperty("tvec", out var tvecElement))
            {
                if (!root.TryGetProperty("rvec", out rvecElement) || !root.TryGetProperty("tvec", out tvecElement))
                    throw new InvalidOperationException("coordinate.transformPoint.extrinsicsInvalid: extrinsicsJson rvec/tvec form requires both rvec and tvec.");
                var rvec = ReadTriple(rvecElement, "rvec"); var tvec = ReadTriple(tvecElement, "tvec");
                matrix = BuildMatrix(rvec, tvec);
            }
            else
            {
                if (!root.TryGetProperty("rotation", out var rotationElement) || !root.TryGetProperty("translation", out var translationElement))
                    throw new InvalidOperationException("coordinate.transformPoint.extrinsicsInvalid: extrinsicsJson must contain matrix[16], rvec+tvec, or rotation+translation.");
                var rotation = ReadRotation(rotationElement); var translation = ReadTriple(translationElement, "translation");
                matrix = [rotation[0], rotation[1], rotation[2], translation[0], rotation[3], rotation[4], rotation[5], translation[1], rotation[6], rotation[7], rotation[8], translation[2], 0, 0, 0, 1];
            }
            ValidateMatrix(matrix);
            return new ExtrinsicMapping(matrix, planeFrame, cameraFrame, unit);
        }
    }

    public static (double X, double Y, double RayScale) PixelToPlane(LoadedCalibration calibration, double uUndistorted, double vUndistorted, ExtrinsicMapping extrinsic)
    {
        var m = calibration.Model.CameraMatrix;
        var fx = m[0][0]; var skew = m[0][1]; var cx = m[0][2]; var fy = m[1][1]; var cy = m[1][2];
        var yn = (vUndistorted - cy) / fy;
        var xn = (uUndistorted - cx - skew * yn) / fx;
        var e = extrinsic.Matrix;
        var t0 = e[3]; var t1 = e[7]; var t2 = e[11];
        var cxPlane = -(e[0] * t0 + e[4] * t1 + e[8] * t2);
        var cyPlane = -(e[1] * t0 + e[5] * t1 + e[9] * t2);
        var czPlane = -(e[2] * t0 + e[6] * t1 + e[10] * t2);
        var dxPlane = e[0] * xn + e[4] * yn + e[8];
        var dyPlane = e[1] * xn + e[5] * yn + e[9];
        var dzPlane = e[2] * xn + e[6] * yn + e[10];
        if (!double.IsFinite(dzPlane) || Math.Abs(dzPlane) < 1e-12)
            throw new InvalidOperationException($"coordinate.transformPoint.rayParallelToPlane: the camera ray is parallel to the calibration plane (plane-frame direction z={dzPlane:0.###e0}); the pixel has no finite plane coordinate.");
        var scale = -czPlane / dzPlane;
        var x = cxPlane + scale * dxPlane;
        var y = cyPlane + scale * dyPlane;
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(scale))
            throw new InvalidOperationException("coordinate.transformPoint.rangeExceeded: ray-plane projection produced non-finite coordinates.");
        return (x, y, scale);
    }

    private static void ValidateMatrix(double[] m)
    {
        if (m.Length != 16 || m.Any(v => !double.IsFinite(v) || Math.Abs(v) > 1e12))
            throw new InvalidOperationException("coordinate.transformPoint.extrinsicsInvalid: extrinsics matrix must be a finite row-major 4x4 matrix.");
        if (Math.Abs(m[12]) > 1e-9 || Math.Abs(m[13]) > 1e-9 || Math.Abs(m[14]) > 1e-9 || Math.Abs(m[15] - 1) > 1e-9)
            throw new InvalidOperationException("coordinate.transformPoint.extrinsicsInvalid: extrinsics matrix last row must be [0,0,0,1].");
        for (var r = 0; r < 3; r++)
        for (var c = 0; c < 3; c++)
        {
            var dot = 0d;
            for (var k = 0; k < 3; k++) dot += m[k * 4 + r] * m[k * 4 + c];
            if (Math.Abs(dot - (r == c ? 1 : 0)) > 1e-3)
                throw new InvalidOperationException($"coordinate.transformPoint.extrinsicsInvalid: extrinsics rotation is not orthonormal (column dot residual={dot - (r == c ? 1 : 0):0.######}).");
        }
        var det = m[0] * (m[5] * m[10] - m[6] * m[9]) - m[1] * (m[4] * m[10] - m[6] * m[8]) + m[2] * (m[4] * m[9] - m[5] * m[8]);
        if (Math.Abs(det - 1) > 1e-3)
            throw new InvalidOperationException($"coordinate.transformPoint.extrinsicsInvalid: extrinsics rotation determinant is {det:0.######} (expected +1).");
    }

    private static double[] ReadMatrix(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array && element.GetArrayLength() == 4 && element[0].ValueKind == JsonValueKind.Array)
        {
            var flat = new double[16];
            for (var r = 0; r < 4; r++)
            {
                var row = element[r];
                if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != 4)
                    throw new InvalidOperationException("coordinate.transformPoint.extrinsicsInvalid: nested matrix must be 4 rows of 4 numbers.");
                for (var c = 0; c < 4; c++) flat[r * 4 + c] = ReadNumber(row[c], $"matrix[{r}][{c}]");
            }
            return flat;
        }
        if (element.ValueKind == JsonValueKind.Array && element.GetArrayLength() == 16)
            return element.EnumerateArray().Select((item, index) => ReadNumber(item, $"matrix[{index}]")).ToArray();
        throw new InvalidOperationException("coordinate.transformPoint.extrinsicsInvalid: matrix must be 16 row-major numbers or a 4x4 nested array.");
    }

    private static double[] ReadRotation(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array && element.GetArrayLength() == 3 && element[0].ValueKind == JsonValueKind.Number)
            return BuildRotation(ReadTriple(element, "rotation"));
        if (element.ValueKind == JsonValueKind.Array && element.GetArrayLength() == 9)
            return element.EnumerateArray().Select((item, index) => ReadNumber(item, $"rotation[{index}]")).ToArray();
        if (element.ValueKind == JsonValueKind.Array && element.GetArrayLength() == 3 && element[0].ValueKind == JsonValueKind.Array)
        {
            var flat = new double[9];
            for (var r = 0; r < 3; r++)
            {
                var row = element[r];
                if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != 3)
                    throw new InvalidOperationException("coordinate.transformPoint.extrinsicsInvalid: nested rotation must be 3 rows of 3 numbers.");
                for (var c = 0; c < 3; c++) flat[r * 3 + c] = ReadNumber(row[c], $"rotation[{r}][{c}]");
            }
            return flat;
        }
        throw new InvalidOperationException("coordinate.transformPoint.extrinsicsInvalid: rotation must be a 3-element Rodrigues vector, 9 flat values or a 3x3 array.");
    }

    private static double[] ReadTriple(JsonElement element, string label)
    {
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() != 3)
            throw new InvalidOperationException($"coordinate.transformPoint.extrinsicsInvalid: {label} must be an array of 3 numbers.");
        return [ReadNumber(element[0], $"{label}[0]"), ReadNumber(element[1], $"{label}[1]"), ReadNumber(element[2], $"{label}[2]")];
    }

    private static double ReadNumber(JsonElement element, string label)
    {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out var value) || !double.IsFinite(value))
            throw new InvalidOperationException($"coordinate.transformPoint.extrinsicsInvalid: {label} must be a finite number.");
        return value;
    }

    private static string? OptionalString(JsonElement root, string name)
        => root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.GetString()) ? prop.GetString()!.Trim() : null;

    private static double[] BuildMatrix(double[] rvec, double[] tvec)
    {
        var rotation = BuildRotation(rvec);
        return [rotation[0], rotation[1], rotation[2], tvec[0], rotation[3], rotation[4], rotation[5], tvec[1], rotation[6], rotation[7], rotation[8], tvec[2], 0, 0, 0, 1];
    }

    private static double[] BuildRotation(double[] rvec)
    {
        var theta = Math.Sqrt(rvec[0] * rvec[0] + rvec[1] * rvec[1] + rvec[2] * rvec[2]);
        if (theta < 1e-15) return [1, 0, 0, 0, 1, 0, 0, 0, 1];
        var kx = rvec[0] / theta; var ky = rvec[1] / theta; var kz = rvec[2] / theta;
        var c = Math.Cos(theta); var s = Math.Sin(theta); var v = 1 - c;
        return
        [
            c + kx * kx * v, kx * ky * v - kz * s, kx * kz * v + ky * s,
            ky * kx * v + kz * s, c + ky * ky * v, ky * kz * v - kx * s,
            kz * kx * v - ky * s, kz * ky * v + kx * s, c + kz * kz * v
        ];
    }
}
