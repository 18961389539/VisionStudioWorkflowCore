using System.Text.Json;
using JLVisionLib;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Algorithms;
using OpenCvSharp;

namespace VisionStudio.Engine.Nodes;

public sealed class JLVisionSurfaceNode : IVisionNodeExecutor
{
    public string Type => "jlvision.surface";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var operation = AdvancedJl.Choice(node, "operator", "sfsPentland", "sfsPentland", "sfsOrigLr", "sfsModLr", "shadeHeightField", "reconstructGradient");
        var source = context.RequireImage("image");
        if (operation.StartsWith("sfs", StringComparison.Ordinal) && source.Mat.Type() != MatType.CV_8UC1)
            throw new InvalidOperationException("明暗重建需要单通道 8 位灰度图；请先进行灰度与像素类型转换。");
        if (!operation.StartsWith("sfs", StringComparison.Ordinal) && source.Mat.Type() != MatType.CV_32FC1)
            throw new InvalidOperationException("高度场渲染和梯度重建需要单通道实数图，请先转换为 real 像素类型。");

        var invalidPolicy = AdvancedJl.Choice(node, "invalidInputPolicy", "fail", "fail", "sanitize");
        var heightUnit = AdvancedJl.Choice(node, "heightUnit", "auto", "auto", "relative", "um", "mm", "m", "px");
        var calibrationCurveJson = node.GetString("calibrationCurveJson", "").Trim();
        var calibrationScale = AdvancedJl.Number(node, "calibrationScale", 1.0);
        var calibrationOffset = AdvancedJl.Number(node, "calibrationOffset", 0.0);
        var calibrationVersion = node.GetString("calibrationVersion", "").Trim();
        var enableHeightClamp = node.GetBool("enableHeightClamp", false);
        var minHeightClamp = AdvancedJl.Number(node, "minHeight", -1000.0);
        var maxHeightClamp = AdvancedJl.Number(node, "maxHeight", 1000.0);
        if (enableHeightClamp && minHeightClamp >= maxHeightClamp)
            throw new InvalidOperationException("jlvision.surface minHeight must be < maxHeight when enableHeightClamp=true.");
        var exportPath = node.GetString("exportPath", "").Trim();
        var exportFormat = AdvancedJl.Choice(node, "exportFormat", "csv", "csv", "xyz", "json");

        var curve = ParseCalibrationCurve(calibrationCurveJson);
        var hasCalibration = curve is not null || Math.Abs(calibrationScale - 1.0) > 1e-12 || Math.Abs(calibrationOffset) > 1e-12;

        // Invalid pixel detection (non-finite for float, or 0/255 saturation for 8U)
        using var preparedInput = source.Mat.Clone();
        using var validMaskMat = new Mat(source.Height, source.Width, MatType.CV_8UC1, Scalar.All(255));
        long invalidCount = 0;
        if (preparedInput.Depth() == MatType.CV_32F)
        {
            preparedInput.GetArray(out float[] vals);
            var maskBytes = new byte[vals.Length];
            for (var i = 0; i < vals.Length; i++)
            {
                if (!float.IsFinite(vals[i]))
                {
                    if (invalidPolicy == "fail")
                        throw new InvalidOperationException("高度场或梯度图包含 NaN 或无穷值。");
                    vals[i] = 0f;
                    maskBytes[i] = 0;
                    invalidCount++;
                }
                else maskBytes[i] = 255;
            }
            if (invalidCount > 0)
            {
                preparedInput.SetArray(vals);
                validMaskMat.SetArray(maskBytes);
            }
        }
        else if (preparedInput.Depth() == MatType.CV_8U)
        {
            preparedInput.GetArray(out byte[] vals);
            var maskBytes = new byte[vals.Length];
            for (var i = 0; i < vals.Length; i++)
            {
                if (vals[i] == 0 || vals[i] == 255)
                {
                    maskBytes[i] = 0;
                    invalidCount++;
                }
                else maskBytes[i] = 255;
            }
            if (invalidCount > 0)
                validMaskMat.SetArray(maskBytes);
        }
        var totalPixels = (long)source.Width * source.Height;
        var invalidRatio = totalPixels > 0 ? (double)invalidCount / totalPixels : 0.0;

        // Optional flat-field correction for SfS
        var flatFieldApplied = false;
        if (operation.StartsWith("sfs", StringComparison.Ordinal) && context.TryGetValue("flatField", out var ffVal))
        {
            var ffImg = ffVal.Require<VisionImage>("flatField");
            if (ffImg.Width != source.Width || ffImg.Height != source.Height)
                throw new InvalidOperationException("jlvision.surface flatField size must match input image size.");
            JlVisionSurfaceNodeAlgorithms.ApplyFlatFieldInPlace(preparedInput, ffImg.Mat);
            flatFieldApplied = true;
        }

        if (operation == "reconstructGradient")
        {
            var columns = context.RequireImage("gradientColumns");
            if (columns.Width != source.Width || columns.Height != source.Height || columns.Mat.Type() != MatType.CV_32FC1)
                throw new InvalidOperationException("行、列梯度必须为同尺寸的单通道实数图；不接受彩色图或隐式灰度转换。");
            if (!AdvancedImageValidation.FiniteFloatImage(columns.Mat)) throw new InvalidOperationException("列梯度图包含 NaN 或无穷值。");
        }

        using var ctx = PreprocessContract.PrepareFromImage(context, node, Type, source,
            new PreprocessOptions(AllowRoi: false, DefaultBackend: "jlvision"),
            cancellationToken: cancellationToken);

        using var image = JLVisionImages.FromMat(preparedInput);
        var slant = operation == "reconstructGradient" ? 0 : AdvancedJl.Number(node, "slant", .5, 0, Math.PI / 2);
        var tilt = operation == "reconstructGradient" ? 0 : AdvancedJl.Number(node, "tilt", 0, -Math.PI * 2, Math.PI * 2);
        var albedo = operation == "reconstructGradient" ? 1 : AdvancedJl.Number(node, "albedo", 1, .000001);
        var ambient = operation == "reconstructGradient" ? 0 : AdvancedJl.Number(node, "ambient", 0, 0);
        JlImage? result = null;
        try
        {
            switch (operation)
            {
                case "sfsPentland": result = image.SfsPentland(slant, tilt, albedo, ambient); break;
                case "sfsOrigLr": result = image.SfsOrigLr(slant, tilt, albedo, ambient); break;
                case "sfsModLr": result = image.SfsModLr(slant, tilt, albedo, ambient); break;
                case "shadeHeightField":
                    using (var s = new JlTuple(slant)) using (var t = new JlTuple(tilt)) using (var a = new JlTuple(albedo)) using (var b = new JlTuple(ambient))
                        result = image.ShadeHeightField(s, t, a, b, node.GetBool("shadows", false) ? "true" : "false"); break;
                case "reconstructGradient":
                    using (var second = JLVisionImages.FromMat(context.RequireImage("gradientColumns").Mat))
                    using (var vector = image.RealToVectorField(second, "vector_field_relative"))
                    using (var names = new JlTuple()) using (var values = new JlTuple())
                        result = vector.ReconstructHeightFieldFromGradient(node.GetString("method", "poisson"), names, values);
                    break;
            }
            var isShading = operation == "shadeHeightField";
            using var resultMat = JLVisionImages.ToMat(result!);
            if (!AdvancedImageValidation.FiniteFloatImage(resultMat))
                throw new InvalidOperationException(
                    $"jlvision.surface.invalidSurfaceResult: operator '{operation}' produced NaN or infinite values; the gradient field or lighting model may be inconsistent.");

            long clippedHeightCount = 0;
            if (!isShading && resultMat.Depth() == MatType.CV_32F && (hasCalibration || enableHeightClamp))
            {
                resultMat.GetArray(out float[] heights);
                for (var i = 0; i < heights.Length; i++)
                {
                    double h = heights[i] * calibrationScale + calibrationOffset;
                    if (curve is not null) h = EvalCalibrationCurve(curve, h);
                    if (enableHeightClamp)
                    {
                        if (h < minHeightClamp) { h = minHeightClamp; clippedHeightCount++; }
                        else if (h > maxHeightClamp) { h = maxHeightClamp; clippedHeightCount++; }
                    }
                    heights[i] = (float)h;
                }
                resultMat.SetArray(heights);
            }

            var zeroHeightRatio = 0d;
            var heightMin = 0d;
            var heightMax = 0d;
            var surfaceNoise = 0d;
            if (!isShading)
            {
                (heightMin, heightMax) = JlVisionSurfaceNodeAlgorithms.MinMax(resultMat);
                if (resultMat.Depth() == MatType.CV_32F)
                {
                    resultMat.GetArray(out float[] heights);
                    zeroHeightRatio = heights.Length == 0 ? 0 : heights.LongCount(value => Math.Abs(value) <= 1e-9) / (double)heights.Length;
                }
                surfaceNoise = JlVisionSurfaceNodeAlgorithms.MeasureSurfaceNoise(resultMat);
            }

            var resolvedUnit = heightUnit != "auto"
                ? heightUnit
                : isShading ? "intensity" : hasCalibration ? "mm" : "relative";
            var relation = isShading
                ? $"Forward Lambertian rendering: Z(x,y) -> I = albedo({albedo:G3})*cos(theta_i) + ambient({ambient:G3}), slant={slant:F3}rad, tilt={tilt:F3}rad."
                : operation == "reconstructGradient"
                    ? $"Gradient integration ({node.GetString("method", "poisson")}): (dZ/dx, dZ/dy) -> Z(x,y)" + (hasCalibration ? $" -> calibrated({resolvedUnit})." : " (relative height).")
                    : $"Lambertian SfS ({operation}): I = albedo({albedo:G3})*cos(theta_i) + ambient({ambient:G3}) -> integrated Z(x,y)" + (hasCalibration ? $" -> calibrated({resolvedUnit})." : " (relative height).") + (flatFieldApplied ? " [flatField applied]" : "");

            string? exportedFile = null;
            if (!isShading && !string.IsNullOrWhiteSpace(exportPath))
            {
                ExportSurfaceData(resultMat, exportPath, exportFormat, cancellationToken);
                exportedFile = exportPath;
            }

            var outImg = VisionImage.Own(resultMat.Clone());
            if (!string.IsNullOrEmpty(calibrationVersion))
                outImg.SetMetadata([new KeyValuePair<string, string>("surfaceCalibrationVersion", calibrationVersion)]);

            using var outputs = new AdvancedJl.OwnedOutputs
            {
                ["image"] = VisionValue.Image(outImg),
                ["resultKind"] = VisionValue.String(isShading ? "shading" : hasCalibration ? "calibratedHeight" : "relativeHeight"),
                ["unit"] = VisionValue.String(resolvedUnit),
                ["surfaceNoise"] = VisionValue.Double(surfaceNoise),
                ["invalidPixelCount"] = VisionValue.Integer(invalidCount),
                ["invalidPixelRatio"] = VisionValue.Double(invalidRatio),
                ["clippedHeightCount"] = VisionValue.Integer(clippedHeightCount),
                ["intensityToHeightRelation"] = VisionValue.String(relation),
                ["calibrationVersion"] = VisionValue.String(calibrationVersion)
            };
            outputs[isShading ? "shadingImage" : "heightField"] = outputs["image"];
            if (!isShading)
            {
                outputs["heightMin"] = VisionValue.Double(heightMin);
                outputs["heightMax"] = VisionValue.Double(heightMax);
                outputs["heightRange"] = VisionValue.Double(heightMax - heightMin);
                outputs["zeroHeightRatio"] = VisionValue.Double(zeroHeightRatio);
            }
            if (exportedFile is not null)
                outputs["exportedPath"] = VisionValue.String(exportedFile);

            var rawResult = AdvancedJl.Result(node, operation, outputs);
            return ValueTask.FromResult(PreprocessContract.Finish(
                ctx, rawResult, outputImage: outImg,
                validMaskImage: VisionImage.Own(validMaskMat.Clone()),
                algorithmBackend: "jlvision"));
        }
        finally { result?.Dispose(); }
    }

    private static (double X, double Y)[]? ParseCalibrationCurve(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        double[][]? raw;
        try { raw = JsonSerializer.Deserialize<double[][]>(json); }
        catch (JsonException ex) { throw new InvalidOperationException($"jlvision.surface invalid calibrationCurveJson: {ex.Message}"); }
        if (raw is null || raw.Length < 2)
            throw new InvalidOperationException("jlvision.surface calibrationCurveJson requires at least 2 [x, y] points.");
        var pts = new (double X, double Y)[raw.Length];
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] is null || raw[i].Length != 2 || !double.IsFinite(raw[i][0]) || !double.IsFinite(raw[i][1]))
                throw new InvalidOperationException("jlvision.surface calibrationCurveJson entries must be finite [x, y] pairs.");
            pts[i] = (raw[i][0], raw[i][1]);
        }
        Array.Sort(pts, (a, b) => a.X.CompareTo(b.X));
        return pts;
    }

    private static double EvalCalibrationCurve((double X, double Y)[] pts, double x)
    {
        if (x <= pts[0].X) return pts[0].Y;
        if (x >= pts[^1].X) return pts[^1].Y;
        for (var i = 1; i < pts.Length; i++)
        {
            if (x <= pts[i].X)
            {
                var dx = pts[i].X - pts[i - 1].X;
                if (dx <= 1e-12) return pts[i].Y;
                var t = (x - pts[i - 1].X) / dx;
                return pts[i - 1].Y + t * (pts[i].Y - pts[i - 1].Y);
            }
        }
        return pts[^1].Y;
    }

    private static void ExportSurfaceData(Mat mat, string path, string format, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var f32 = mat.Depth() == MatType.CV_32F ? null : new Mat();
        if (f32 is not null) mat.ConvertTo(f32, MatType.CV_32F);
        var src = f32 ?? mat;
        src.GetArray(out float[] vals);
        var w = src.Cols;
        var h = src.Rows;

        using var writer = new StreamWriter(path, false, System.Text.Encoding.UTF8);
        if (format == "json")
        {
            writer.Write(JsonSerializer.Serialize(new { width = w, height = h, values = vals }));
        }
        else if (format == "xyz")
        {
            for (var y = 0; y < h; y++)
            {
                ct.ThrowIfCancellationRequested();
                for (var x = 0; x < w; x++)
                    writer.WriteLine(FormattableString.Invariant($"{x} {y} {vals[y * w + x]:G6}"));
            }
        }
        else // csv
        {
            for (var y = 0; y < h; y++)
            {
                ct.ThrowIfCancellationRequested();
                var row = new string[w];
                for (var x = 0; x < w; x++)
                    row[x] = vals[y * w + x].ToString("G6", System.Globalization.CultureInfo.InvariantCulture);
                writer.WriteLine(string.Join(',', row));
            }
        }
    }
}
