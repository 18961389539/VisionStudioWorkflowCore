using System.Globalization;
using System.Text.Json;
using VisionStudio.Algorithms;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using JLVisionLib;

namespace VisionStudio.Engine.Nodes;

public sealed class ImageResizeNode : IVisionNodeExecutor
{
    public string Type => "image.resize";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowRoi: false, SpatialTransform: true, DefaultBackend: "jlvision"),
            cancellationToken: cancellationToken);
        var source = ctx.SourceMat;
        var widthValue = ReadDimension(node, "width");
        var heightValue = ReadDimension(node, "height");
        var widthSet = widthValue.HasValue;
        var heightSet = heightValue.HasValue;
        var width = widthValue ?? source.Width;
        var height = heightValue ?? source.Height;
        var aspectMode = node.GetString("aspectMode", "stretch").Trim().ToLowerInvariant();
        if (aspectMode is not ("stretch" or "lock"))
            throw new InvalidOperationException("image.resize aspectMode must be stretch or lock.");
        if (aspectMode == "lock")
        {
            if (widthSet && !heightSet) height = Math.Max(1, (int)Math.Round(source.Height * (double)width / source.Width));
            else if (heightSet && !widthSet) width = Math.Max(1, (int)Math.Round(source.Width * (double)height / source.Height));
            else if (widthSet && heightSet && Math.Abs((double)width / source.Width - (double)height / source.Height) > 1.0 / Math.Max(source.Width, source.Height))
                throw new InvalidOperationException("image.resize aspectMode=lock requires width and height to preserve the source aspect ratio; leave one dimension empty or use stretch.");
        }
        if (width < 1 || height < 1 || width > 16384 || height > 16384) throw new InvalidOperationException("Resize width and height must be between 1 and 16384.");
        var maxOutputPixels = ProtocolFraming.RequireRange(node.GetInt("maxOutputPixels", 64_000_000), 1000, 500_000_000, "image.resize maxOutputPixels");
        var outputPixels = (long)width * height;
        if (outputPixels > maxOutputPixels)
            throw new InvalidOperationException(
                $"image.resize.pixelBudgetExceeded: {width}x{height} needs {outputPixels} pixels, above maxOutputPixels={maxOutputPixels}. " +
                "Reduce the output size or raise the budget explicitly.");
        var method = node.GetString("interpolation", "linear").Trim().ToLowerInvariant();
        var interpolation = method switch
        {
            "nearest" => InterpolationFlags.Nearest,
            "cubic" => InterpolationFlags.Cubic,
            "area" => InterpolationFlags.Area,
            "lanczos" or "lanczos4" => InterpolationFlags.Lanczos4,
            "linear" => InterpolationFlags.Linear,
            _ => throw new InvalidOperationException("Interpolation must be nearest, linear, cubic, area, or lanczos.")
        };
        var inputKind = node.GetString("inputKind", "auto").Trim().ToLowerInvariant();
        if (inputKind is not ("auto" or "gray" or "mask" or "label"))
            throw new InvalidOperationException("image.resize inputKind must be auto, gray, mask or label.");
        var detectedMask = inputKind is "mask" or "label" || (inputKind == "auto" && PreprocessP1Diagnostics.IsBinary(source));
        if (detectedMask && method != "nearest")
            throw new InvalidOperationException($"image.resize mask/label input requires nearest interpolation; received {method}, which can create invalid intermediate values.");
        var output = ImageTransformOutput.Create(mat => JLVisionOperators.Resize(source, mat, new Size(width, height), interpolation: interpolation));
        var scaleX = source.Width > 0 ? (double)width / source.Width : 0;
        var scaleY = source.Height > 0 ? (double)height / source.Height : 0;

        // Pixel-center convention: x_dst = (x_src + 0.5) * scaleX - 0.5 = scaleX * x_src + 0.5 * (scaleX - 1)
        var transform = new VisionTransform2D(
            ctx.InputFrame, ctx.OutputFrame, "px",
            scaleX, 0, 0.5 * (scaleX - 1.0),
            0, scaleY, 0.5 * (scaleY - 1.0),
            0, 0, 1);

        VisionRoi? inputRoi = context.TryGetValue("roi", out var roiVal) ? roiVal.Require<VisionRoi>("roi") : node.GetRoi();
        var scaledRoi = inputRoi is null ? null : ScaleRoi(inputRoi, scaleX, scaleY);

        var outImg = VisionImage.Own(output);
        outImg.InheritMetadataFrom(ctx.Source);
        var updatedMeta = new Dictionary<string, string>(outImg.Metadata, StringComparer.OrdinalIgnoreCase);
        UpdateScaledPixelSizeMetadata(updatedMeta, scaleX, scaleY);
        var updatedCalibrationJson = UpdateScaledCalibrationMetadata(updatedMeta, width, height, scaleX, scaleY);
        outImg.SetMetadata(updatedMeta);

        var interpolationNote = method switch
        {
            "nearest" => "1x1 nearest-neighbor: zero edge halo/ringing; preserves discrete mask/label values.",
            "linear" => "2x2 bilinear: mild edge smoothing, no overshoot ringing.",
            "cubic" => "4x4 bicubic: sharper edges than linear with minor negative-lobe overshoot near high-contrast steps.",
            "area" => "pixel-area averaging: anti-aliased downsampling without moire.",
            _ => "8x8 Lanczos-4 sinc: sharpest edge preservation among smooth kernels with possible ringing near sharp steps."
        };

        var diag = CoordinateValidation.Diagnostics(Type,
            ("inputWidth", source.Width), ("inputHeight", source.Height),
            ("outputWidth", width), ("outputHeight", height),
            ("outputPixels", outputPixels), ("maxOutputPixels", maxOutputPixels),
            ("scaleX", scaleX), ("scaleY", scaleY),
            ("interpolation", method), ("interpolationNote", interpolationNote),
            ("pixelCenterConvention", "x_dst = (x_src + 0.5) * scaleX - 0.5; y_dst = (y_src + 0.5) * scaleY - 0.5"),
            ("aspectMode", aspectMode), ("widthSpecified", widthSet), ("heightSpecified", heightSet),
            ("inputKind", detectedMask ? "mask/label" : "gray"),
            ("anisotropic", Math.Abs(scaleX - scaleY) > 1e-12),
            ("roiScaled", scaledRoi is not null),
            ("calibrationUpdated", updatedCalibrationJson is not null));

        var outputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(outImg),
            ["outputWidth"] = VisionValue.Integer(width),
            ["outputHeight"] = VisionValue.Integer(height),
            ["scaleX"] = VisionValue.Double(scaleX),
            ["scaleY"] = VisionValue.Double(scaleY),
            ["transform"] = VisionValue.Transform(transform),
            ["diagnostics"] = VisionValue.String(diag)
        };
        if (scaledRoi is not null) outputs["scaledRoi"] = VisionValue.Roi(scaledRoi);
        if (updatedCalibrationJson is not null) outputs["updatedCalibrationJson"] = VisionValue.String(updatedCalibrationJson);

        var summary = new Dictionary<string, object?>
        {
            ["width"] = width, ["height"] = height,
            ["interpolation"] = method, ["interpolationNote"] = interpolationNote,
            ["aspectMode"] = aspectMode, ["scaleX"] = scaleX, ["scaleY"] = scaleY,
            ["roiScaled"] = scaledRoi is not null,
            ["calibrationUpdated"] = updatedCalibrationJson is not null,
            ["diagnostics"] = diag
        };
        return ValueTask.FromResult(PreprocessContract.Finish(ctx, new NodeExecutorResult(outputs, summary),
            outputImage: outImg, algorithmBackend: "jlvision"));
    }

    private static VisionRoi ScaleRoi(VisionRoi roi, double sx, double sy)
    {
        var isoScale = (sx + sy) * 0.5;
        return roi with
        {
            X = roi.X * sx,
            Y = roi.Y * sy,
            Width = roi.Width * sx,
            Height = roi.Height * sy,
            Radius = roi.Radius * isoScale,
            Points = roi.Points?.Select(p => new VisionRoiPoint(p.X * sx, p.Y * sy)).ToArray(),
            Strokes = roi.Strokes?.Select(s => s with
            {
                Width = s.Width * isoScale,
                Points = s.Points.Select(p => new VisionRoiPoint(p.X * sx, p.Y * sy)).ToArray()
            }).ToArray()
        };
    }

    private static void UpdateScaledPixelSizeMetadata(Dictionary<string, string> meta, double sx, double sy)
    {
        var iso = Math.Sqrt(sx * sy);
        if (iso > 0 && meta.TryGetValue("pixelSizeUm", out var ps) && double.TryParse(ps, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var psVal))
            meta["pixelSizeUm"] = (psVal / iso).ToString("G12", System.Globalization.CultureInfo.InvariantCulture);
        if (iso > 0 && meta.TryGetValue("pixelSizeMm", out var psm) && double.TryParse(psm, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var psmVal))
            meta["pixelSizeMm"] = (psmVal / iso).ToString("G12", System.Globalization.CultureInfo.InvariantCulture);
        if (sx > 0 && meta.TryGetValue("pixelSizeXUm", out var psx) && double.TryParse(psx, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var psxVal))
            meta["pixelSizeXUm"] = (psxVal / sx).ToString("G12", System.Globalization.CultureInfo.InvariantCulture);
        if (sy > 0 && meta.TryGetValue("pixelSizeYUm", out var psy) && double.TryParse(psy, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var psyVal))
            meta["pixelSizeYUm"] = (psyVal / sy).ToString("G12", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string? UpdateScaledCalibrationMetadata(Dictionary<string, string> meta, int newWidth, int newHeight, double sx, double sy)
    {
        if (!meta.TryGetValue("calibrationJson", out var raw) || string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            var model = JsonSerializer.Deserialize<CameraCalibrationModel>(raw, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (model is null || model.CameraMatrix is not { Length: 3 } m || m.Any(r => r is not { Length: 3 }))
                return null;
            double[][] scaledMatrix =
            [
                [m[0][0] * sx, m[0][1] * sx, (m[0][2] + 0.5) * sx - 0.5],
                [m[1][0] * sy, m[1][1] * sy, (m[1][2] + 0.5) * sy - 0.5],
                [m[2][0], m[2][1], m[2][2]]
            ];
            var updated = model with { ImageWidth = newWidth, ImageHeight = newHeight, CameraMatrix = scaledMatrix };
            var json = JsonSerializer.Serialize(updated);
            meta["calibrationJson"] = json;
            return json;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int? ReadDimension(NodeDefinition node, string name)
    {
        if (node.Parameters is null || !node.Parameters.TryGetValue(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (!value.TryGetInt32(out var number) || number is < 1 or > 16384)
                throw new InvalidOperationException(
                    $"image.resize {name} must be an integer between 1 and 16384; got {value.GetRawText()}. Leave it empty to inherit the source dimension.");
            return number;
        }
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()?.Trim();
            if (string.IsNullOrEmpty(text)) return null;
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number is >= 1 and <= 16384)
                return number;
            throw new InvalidOperationException(
                $"image.resize {name} must be an integer between 1 and 16384; got '{text}'. Leave it empty to inherit the source dimension.");
        }
        throw new InvalidOperationException(
            $"image.resize {name} must be a number or an empty value; got {value.ValueKind}.");
    }
}
