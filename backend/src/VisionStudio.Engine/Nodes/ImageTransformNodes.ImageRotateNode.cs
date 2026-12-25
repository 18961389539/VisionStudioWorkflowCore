using System.Globalization;
using System.Text.Json;
using VisionStudio.Algorithms;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class ImageRotateNode : IVisionNodeExecutor
{
    public string Type => "image.rotate";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowRoi: false, SpatialTransform: true, DefaultBackend: "jlvision"),
            cancellationToken: cancellationToken);
        var source = ctx.SourceMat;
        var angle = node.GetDouble("angleDeg", 0);
        if (!double.IsFinite(angle)) throw new InvalidOperationException("Rotation angle must be finite.");
        var normalizedAngle = VisionTransform2D.NormalizeAngleDeg(angle);
        var maxOutputPixels = ProtocolFraming.RequireRange(node.GetInt("maxOutputPixels", 64_000_000), 1000, 500_000_000, "image.rotate maxOutputPixels");
        var expand = node.GetBool("expand", true);
        var requestedInterpolation = node.GetString("interpolation", "linear").Trim().ToLowerInvariant();
        var interpolation = requestedInterpolation switch
        {
            "nearest" => InterpolationFlags.Nearest,
            "linear" => InterpolationFlags.Linear,
            "cubic" => InterpolationFlags.Cubic,
            _ => throw new InvalidOperationException("image.rotate interpolation must be nearest, linear or cubic.")
        };
        var inputKind = node.GetString("inputKind", "auto").Trim().ToLowerInvariant();
        if (inputKind is not ("auto" or "gray" or "mask" or "label"))
            throw new InvalidOperationException("image.rotate inputKind must be auto, gray, mask or label.");
        var detectedMask = inputKind is "mask" or "label" || (inputKind == "auto" && PreprocessP1Diagnostics.IsBinary(source));
        var interpolationUsed = detectedMask ? "nearest" : requestedInterpolation;
        if (detectedMask) interpolation = InterpolationFlags.Nearest;
        var centerMode = node.GetString("centerMode", "imageCenter").Trim().ToLowerInvariant();
        if (centerMode is not ("imagecenter" or "custom"))
            throw new InvalidOperationException("image.rotate centerMode must be imageCenter or custom.");
        var center = centerMode == "custom"
            ? new Point2f(
                (float)CoordinateValidation.RequireFinite(node.GetDouble("centerX", (source.Width - 1) / 2.0), "centerX"),
                (float)CoordinateValidation.RequireFinite(node.GetDouble("centerY", (source.Height - 1) / 2.0), "centerY"))
            : new Point2f((source.Width - 1) / 2f, (source.Height - 1) / 2f);

        var borderModeName = node.GetString("borderMode", "constant").Trim().ToLowerInvariant();
        var borderType = borderModeName switch
        {
            "constant" => BorderTypes.Constant,
            "reflect" => BorderTypes.Reflect,
            "reflect101" => BorderTypes.Reflect101,
            "replicate" => BorderTypes.Replicate,
            _ => throw new InvalidOperationException("image.rotate borderMode must be constant, reflect, reflect101 or replicate.")
        };
        var borderValue = node.GetDouble("borderValue", 0);
        if (!double.IsFinite(borderValue) || borderValue is < 0 or > 65535)
            throw new InvalidOperationException("image.rotate borderValue must be finite in 0..65535.");

        using var matrix = ImageTransformNodeAlgorithms.GetRotationMatrix2D(center, normalizedAngle, 1);
        var width = source.Width; var height = source.Height;
        if (expand)
        {
            if (centerMode == "imagecenter")
            {
                var cos = Math.Abs(matrix.At<double>(0, 0)); var sin = Math.Abs(matrix.At<double>(0, 1));
                width = Math.Max(1, (int)Math.Ceiling(source.Width * cos + source.Height * sin - 1e-10));
                height = Math.Max(1, (int)Math.Ceiling(source.Width * sin + source.Height * cos - 1e-10));
                matrix.Set(0, 2, matrix.At<double>(0, 2) + (width - 1) / 2d - center.X);
                matrix.Set(1, 2, matrix.At<double>(1, 2) + (height - 1) / 2d - center.Y);
            }
            else
            {
                var m00 = matrix.At<double>(0, 0); var m01 = matrix.At<double>(0, 1); var m02 = matrix.At<double>(0, 2);
                var m10 = matrix.At<double>(1, 0); var m11 = matrix.At<double>(1, 1); var m12 = matrix.At<double>(1, 2);
                var corners = new (double X, double Y)[]
                {
                    (m02, m12),
                    (m00 * (source.Width - 1) + m02, m10 * (source.Width - 1) + m12),
                    (m01 * (source.Height - 1) + m02, m11 * (source.Height - 1) + m12),
                    (m00 * (source.Width - 1) + m01 * (source.Height - 1) + m02, m10 * (source.Width - 1) + m11 * (source.Height - 1) + m12)
                };
                var minX = corners.Min(c => c.X);
                var maxX = corners.Max(c => c.X);
                var minY = corners.Min(c => c.Y);
                var maxY = corners.Max(c => c.Y);
                width = Math.Max(1, (int)Math.Ceiling(maxX - minX + 1 - 1e-10));
                height = Math.Max(1, (int)Math.Ceiling(maxY - minY + 1 - 1e-10));
                matrix.Set(0, 2, m02 - minX);
                matrix.Set(1, 2, m12 - minY);
            }
        }
        if (width > 32768 || height > 32768)
            throw new InvalidOperationException($"image.rotate.outputAxisExceeded: {width}x{height} exceeds the 32768-pixel axis limit.");
        var outputPixels = (long)width * height;
        if (outputPixels > maxOutputPixels)
            throw new InvalidOperationException(
                $"image.rotate.pixelBudgetExceeded: {width}x{height} needs {outputPixels} pixels, above maxOutputPixels={maxOutputPixels}. " +
                "Reduce the source size, disable expand, or raise the budget explicitly.");
        var output = ImageTransformOutput.Create(mat => ImageTransformNodeAlgorithms.WarpAffine(source, mat, matrix, new Size(width, height), interpolation, borderType, Scalar.All(borderValue)));
        var validMaskMat = ImageTransformNodeAlgorithms.CreateRotatedValidMask(source, matrix, new Size(width, height));
        var transform = new VisionTransform2D(ctx.InputFrame, ctx.OutputFrame, "px",
            matrix.At<double>(0, 0), matrix.At<double>(0, 1), matrix.At<double>(0, 2),
            matrix.At<double>(1, 0), matrix.At<double>(1, 1), matrix.At<double>(1, 2), 0, 0, 1);

        var rotationMatrixJson = JsonSerializer.Serialize(new
        {
            row0 = new[] { matrix.At<double>(0, 0), matrix.At<double>(0, 1), matrix.At<double>(0, 2) },
            row1 = new[] { matrix.At<double>(1, 0), matrix.At<double>(1, 1), matrix.At<double>(1, 2) },
            angleDeg = angle,
            normalizedAngleDeg = normalizedAngle,
            centerX = center.X,
            centerY = center.Y,
            angleConvention = "OpenCV getRotationMatrix2D: CCW positive in Cartesian (y-up), CW visually in y-down image coordinates"
        });

        VisionRoi? inputRoi = context.TryGetValue("roi", out var roiVal) ? roiVal.Require<VisionRoi>("roi") : node.GetRoi();
        var rotatedRoi = inputRoi is null ? null : TransformRoi(inputRoi, transform);

        var outImg = VisionImage.Own(output);
        var validMaskImg = VisionImage.Own(validMaskMat);
        outImg.InheritMetadataFrom(ctx.Source);
        if (outImg.Metadata.TryGetValue("calibrationJson", out var calRaw) && !string.IsNullOrWhiteSpace(calRaw))
        {
            try
            {
                var cal = JsonSerializer.Deserialize<CameraCalibrationModel>(calRaw, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (cal is not null && cal.CameraMatrix is { Length: 3 } m && m.All(r => r is { Length: 3 }))
                {
                    var p = transform.Apply(new VisionPoint2D(m[0][2], m[1][2]));
                    double[][] updatedMat =
                    [
                        [m[0][0], m[0][1], p.X],
                        [m[1][0], m[1][1], p.Y],
                        [m[2][0], m[2][1], m[2][2]]
                    ];
                    var updatedCal = cal with { ImageWidth = width, ImageHeight = height, CameraMatrix = updatedMat };
                    var meta = new Dictionary<string, string>(outImg.Metadata, StringComparer.OrdinalIgnoreCase)
                    {
                        ["calibrationJson"] = JsonSerializer.Serialize(updatedCal)
                    };
                    outImg.SetMetadata(meta);
                }
            }
            catch (JsonException)
            {
                // 标定元数据 JSON 结构不兼容时跳过内参更新，保留原始元数据。
            }
        }

        var diag = CoordinateValidation.Diagnostics(Type,
            ("inputWidth", source.Width), ("inputHeight", source.Height),
            ("outputWidth", width), ("outputHeight", height),
            ("outputPixels", outputPixels), ("maxOutputPixels", maxOutputPixels),
            ("angleDeg", angle), ("normalizedAngleDeg", normalizedAngle), ("expand", expand),
            ("angleConvention", "OpenCV getRotationMatrix2D: CCW positive in Cartesian (y-up), CW visually in y-down image coordinates"),
            ("centerMode", centerMode), ("centerX", center.X), ("centerY", center.Y),
            ("borderMode", borderModeName), ("borderValue", borderValue),
            ("cropWhenNotExpanded", "fixed source-sized canvas anchored at (0,0)"),
            ("interpolationRequested", requestedInterpolation), ("interpolationUsed", interpolationUsed),
            ("inputKind", detectedMask ? "mask/label" : "gray"),
            ("roiUpdated", rotatedRoi is not null),
            ("transformSource", ctx.InputFrame), ("transformTarget", ctx.OutputFrame));

        var outputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(outImg),
            ["outputWidth"] = VisionValue.Integer(width),
            ["outputHeight"] = VisionValue.Integer(height),
            ["transform"] = VisionValue.Transform(transform),
            ["rotationMatrixJson"] = VisionValue.String(rotationMatrixJson),
            ["diagnostics"] = VisionValue.String(diag)
        };
        if (rotatedRoi is not null) outputs["rotatedRoi"] = VisionValue.Roi(rotatedRoi);

        var summary = new Dictionary<string, object?>
        {
            ["angleDeg"] = angle, ["normalizedAngleDeg"] = normalizedAngle, ["expand"] = expand,
            ["centerMode"] = centerMode, ["centerX"] = center.X, ["centerY"] = center.Y,
            ["borderMode"] = borderModeName, ["width"] = width, ["height"] = height,
            ["interpolation"] = interpolationUsed, ["transform"] = transform,
            ["rotationMatrixJson"] = rotationMatrixJson,
            ["roiUpdated"] = rotatedRoi is not null, ["diagnostics"] = diag
        };
        return ValueTask.FromResult(PreprocessContract.Finish(ctx, new NodeExecutorResult(outputs, summary),
            outputImage: outImg, validMaskImage: validMaskImg, algorithmBackend: "jlvision"));
    }

    private static VisionRoi TransformRoi(VisionRoi roi, VisionTransform2D t)
    {
        VisionRoiPoint MapPt(double x, double y)
        {
            var q = t.Apply(new VisionPoint2D(x, y));
            return new VisionRoiPoint(q.X, q.Y);
        }

        return roi.Type switch
        {
            VisionRoiType.Rectangle => new VisionRoi(
                VisionRoiType.Polygon,
                Points:
                [
                    MapPt(roi.X ?? 0, roi.Y ?? 0),
                    MapPt((roi.X ?? 0) + (roi.Width ?? 0), roi.Y ?? 0),
                    MapPt((roi.X ?? 0) + (roi.Width ?? 0), (roi.Y ?? 0) + (roi.Height ?? 0)),
                    MapPt(roi.X ?? 0, (roi.Y ?? 0) + (roi.Height ?? 0))
                ]),
            VisionRoiType.Circle => roi with
            {
                X = t.Apply(new VisionPoint2D(roi.X ?? 0, roi.Y ?? 0)).X,
                Y = t.Apply(new VisionPoint2D(roi.X ?? 0, roi.Y ?? 0)).Y
            },
            VisionRoiType.Polygon => roi with
            {
                Points = roi.Points?.Select(p => MapPt(p.X, p.Y)).ToArray()
            },
            VisionRoiType.Brush => roi with
            {
                Strokes = roi.Strokes?.Select(s => s with
                {
                    Points = s.Points.Select(p => MapPt(p.X, p.Y)).ToArray()
                }).ToArray()
            },
            _ => roi
        };
    }
}
