using System.Diagnostics;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 图像几何/梯度/距离变换的共用校验与数值辅助（image.flip / image.gradient / image.distanceTransform，2026-10-28）。
/// 三个节点都是像素级一一映射：输出尺寸与输入一致，因此不需要重采样质量参数，也不改变坐标帧。
/// </summary>
internal static class ImageGeometryMath
{
    internal const int MaxAxis = 16384;
    internal const long MaxPixels = 64_000_000;

    /// <summary>镜像只需要搬运像素，int16 也可原样翻转。</summary>
    internal static void ValidateGeometryDepth(Mat source, string nodeType)
    {
        if (source.Empty() || source.Width < 1 || source.Height < 1)
            throw new InvalidOperationException($"{nodeType} requires a non-empty image.");
        if (source.Depth() is not (MatType.CV_8U or MatType.CV_16U or MatType.CV_16S or MatType.CV_32F))
            throw new InvalidOperationException(
                $"{nodeType} supports 8-bit, 16-bit or float32 images; received {source.Depth()}.");
        if (source.Channels() is < 1 or > 4)
            throw new InvalidOperationException($"{nodeType} supports 1..4 channels; received {source.Channels()}.");
        ValidateSize(source, nodeType);
    }

    /// <summary>导数与距离场要求数值域，int16 由调用方先转换。</summary>
    internal static void ValidateNumericDepth(Mat source, string nodeType)
    {
        if (source.Empty() || source.Width < 1 || source.Height < 1)
            throw new InvalidOperationException($"{nodeType} requires a non-empty image.");
        if (source.Depth() is not (MatType.CV_8U or MatType.CV_16U or MatType.CV_32F))
            throw new InvalidOperationException(
                $"{nodeType} supports 8-bit, 16-bit or float32 images; received {source.Depth()}.");
        if (source.Channels() is < 1 or > 4)
            throw new InvalidOperationException($"{nodeType} supports 1..4 channels; received {source.Channels()}.");
        ValidateSize(source, nodeType);
    }

    private static void ValidateSize(Mat source, string nodeType)
    {
        if (source.Width > MaxAxis || source.Height > MaxAxis || source.Total() > MaxPixels)
            throw new InvalidOperationException(
                $"{nodeType} image must be at most {MaxAxis} per axis and {MaxPixels} pixels.");
    }

    /// <summary>两张输出图像的共同所有权：结果构造失败时一次释放，成功后交给各自的 VisionImage。</summary>
    internal sealed class ImagePairOwner(VisionImage first, VisionImage? second) : IDisposable
    {
        public void Dispose()
        {
            first.Dispose();
            second?.Dispose();
        }
    }
}

/// <summary>
/// 镜像翻转（image.flip）：成熟视觉库的 mirror_image 等价物。
/// 现场用途：相机倒装/镜像安装、镜像工件与模板同向对齐、左右工位共用一套模板。
/// </summary>
public sealed class ImageFlipNode : IVisionNodeExecutor
{
    public string Type => "image.flip";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var mode = (node.GetString("mode", "horizontal") ?? "horizontal").Trim().ToLowerInvariant();
        var flip = mode switch
        {
            "horizontal" => FlipMode.Y,
            "vertical" => FlipMode.X,
            "both" => FlipMode.XY,
            _ => throw new InvalidOperationException(
                "image.flip mode must be horizontal, vertical or both.")
        };
        var flipCode = (int)flip;

        var emptyPolicy = (node.GetString("emptyPolicy", "fail") ?? "fail").Trim().ToLowerInvariant();
        if (emptyPolicy is not ("fail" or "passthrough"))
            throw new InvalidOperationException("image.flip emptyPolicy must be fail or passthrough.");
        var geometrySyncPolicy = (node.GetString("geometrySyncPolicy", "warn") ?? "warn").Trim().ToLowerInvariant();
        if (geometrySyncPolicy is not ("warn" or "fail"))
            throw new InvalidOperationException("image.flip geometrySyncPolicy must be warn or fail.");

        var source = context.RequireImage("image");
        if (source.Mat.Empty())
        {
            if (emptyPolicy == "fail")
                throw new InvalidOperationException("image.flip requires a non-empty image.");
            var sentinel = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(0));
            var emptyDiag = CoordinateValidation.Diagnostics(Type, ("mode", mode), ("emptyPassthrough", true),
                ("sourceWidth", source.Width), ("sourceHeight", source.Height), ("sourceChannels", source.Mat.Channels()),
                ("sourceType", source.Mat.Type().ToString()), ("sentinelWidth", 1), ("sentinelHeight", 1),
                ("sentinelChannels", 1), ("sentinelType", MatType.CV_8UC1.ToString()));
            return ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
                {
                    ["image"] = VisionValue.Image(VisionImage.Own(sentinel)), ["width"] = VisionValue.Integer(1),
                    ["height"] = VisionValue.Integer(1), ["channels"] = VisionValue.Integer(1),
                    ["transformMatrixJson"] = VisionValue.String("[]"),
                    ["handednessChanged"] = VisionValue.Boolean(mode is "horizontal" or "vertical"),
                    ["axisOrientation"] = VisionValue.String("empty-passthrough"),
                    ["diagnostics"] = VisionValue.String(emptyDiag)
                },
                new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["mode"] = mode, ["emptyPassthrough"] = true, ["sourceWidth"] = source.Width, ["sourceHeight"] = source.Height,
                    ["sourceChannels"] = source.Mat.Channels(), ["sentinelWidth"] = 1, ["sentinelHeight"] = 1,
                    ["sentinelChannels"] = 1, ["diagnostics"] = emptyDiag
                }));
        }
        ImageGeometryMath.ValidateGeometryDepth(source.Mat, Type);
        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowRoi: false, SpatialTransform: true, DefaultBackend: "opencv"),
            cancellationToken: cancellationToken);

        var sx = mode is "horizontal" or "both" ? -1d : 1d;
        var sy = mode is "vertical" or "both" ? -1d : 1d;
        var tx = sx < 0 ? source.Width - 1d : 0d;
        var ty = sy < 0 ? source.Height - 1d : 0d;
        var handednessChanged = sx * sy < 0;
        var axisOrientation = mode switch
        {
            "horizontal" => "flipped-x-handedness-inverted",
            "vertical" => "flipped-y-handedness-inverted",
            _ => "rotated-180-handedness-preserved"
        };

        if (geometrySyncPolicy == "fail" && handednessChanged
            && (source.Metadata.ContainsKey("calibrationJson") || source.Metadata.ContainsKey("handEye") || source.Metadata.ContainsKey("robotFrame")))
            throw new InvalidOperationException(
                $"image.flip.geometrySyncRequired: mirror flip '{mode}' inverts coordinate handedness on calibrated/robot-linked image; use mode=both or recalibrate hand-eye.");

        var flipped = ImageGeometryAlgorithms.Flip(source.Mat, flip);
        var image = VisionImage.Own(flipped);
        var transform = new VisionTransform2D(ctx.InputFrame, ctx.OutputFrame, "px", sx, 0, tx, 0, sy, ty, 0, 0, 1);
        var transformMatrixJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            mode,
            sourceFrame = ctx.InputFrame,
            targetFrame = ctx.OutputFrame,
            handednessChanged,
            axisOrientation,
            row0 = new[] { sx, 0d, tx },
            row1 = new[] { 0d, sy, ty },
            row2 = new[] { 0d, 0d, 1d }
        });

        VisionRoi? inputRoi = context.TryGetValue("roi", out var roiVal) ? roiVal.Require<VisionRoi>("roi") : node.GetRoi();
        var flippedRoi = inputRoi is null ? null : FlipRoi(inputRoi, source.Width, source.Height, sx, sy, transform);

        image.InheritMetadataFrom(source);
        var meta = new Dictionary<string, string>(image.Metadata, StringComparer.OrdinalIgnoreCase)
        {
            ["axisOrientation"] = axisOrientation,
            ["handednessChanged"] = handednessChanged.ToString().ToLowerInvariant()
        };
        if (meta.TryGetValue("calibrationJson", out var calRaw) && !string.IsNullOrWhiteSpace(calRaw))
        {
            try
            {
                var cal = System.Text.Json.JsonSerializer.Deserialize<CameraCalibrationModel>(calRaw,
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (cal is not null && cal.CameraMatrix is { Length: 3 } m && m.All(r => r is { Length: 3 }))
                {
                    var cxNew = sx < 0 ? source.Width - 1d - m[0][2] : m[0][2];
                    var cyNew = sy < 0 ? source.Height - 1d - m[1][2] : m[1][2];
                    double[][] updatedMat =
                    [
                        [m[0][0], m[0][1], cxNew],
                        [m[1][0], m[1][1], cyNew],
                        [m[2][0], m[2][1], m[2][2]]
                    ];
                    meta["calibrationJson"] = System.Text.Json.JsonSerializer.Serialize(cal with { CameraMatrix = updatedMat });
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // 标定元数据 JSON 结构不兼容时保持原值，避免翻转/平移操作破坏来源记录。
            }
        }
        image.SetMetadata(meta);

        var imageCoordWarning = handednessChanged
            ? "image-coordinate-handedness-inverted: apply transform/flippedRoi to all downstream image geometry"
            : "image-coordinates-rotated-180: apply transform/flippedRoi to downstream image geometry";
        var robotCoordWarning = handednessChanged
            ? "robot-coordinate-handeye-recalibration-required: mirror flip inverts camera-robot chirality"
            : "robot-coordinate-pose-180-shift: verify robot-camera alignment transform";
        var warnings = new[] { imageCoordWarning, robotCoordWarning };

        timer.Stop();

        return ValueTask.FromResult(NodeOutputContracts.CreateOwnedResult(image, () =>
        {
            var diagnostics = CoordinateValidation.Diagnostics(
                Type,
                ("mode", mode), ("flipCode", flipCode),
                ("handednessChanged", handednessChanged),
                ("axisOrientation", axisOrientation),
                ("imageCoordinateWarning", imageCoordWarning),
                ("robotCoordinateWarning", robotCoordWarning),
                ("roiSynced", flippedRoi is not null),
                ("coordinateMapping", mode switch
                {
                    "horizontal" => "x'=width-1-x; y'=y",
                    "vertical" => "x'=x; y'=height-1-y",
                    _ => "x'=width-1-x; y'=height-1-y"
                }),
                ("transformSource", ctx.InputFrame), ("transformTarget", ctx.OutputFrame),
                ("width", image.Width), ("height", image.Height), ("channels", image.Mat.Channels()),
                ("sourceType", source.Mat.Depth().ToString()),
                ("elapsedMs", timer.Elapsed.TotalMilliseconds));
            var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["image"] = VisionValue.Image(image),
                ["width"] = VisionValue.Integer(image.Width),
                ["height"] = VisionValue.Integer(image.Height),
                ["channels"] = VisionValue.Integer(image.Mat.Channels()),
                ["transform"] = VisionValue.Transform(transform),
                ["transformMatrixJson"] = VisionValue.String(transformMatrixJson),
                ["handednessChanged"] = VisionValue.Boolean(handednessChanged),
                ["axisOrientation"] = VisionValue.String(axisOrientation),
                ["diagnostics"] = VisionValue.String(diagnostics)
            };
            if (flippedRoi is not null) outputs["flippedRoi"] = VisionValue.Roi(flippedRoi);

            return PreprocessContract.Finish(ctx, new NodeExecutorResult(
                outputs,
                new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["mode"] = mode, ["flipCode"] = flipCode,
                    ["handednessChanged"] = handednessChanged, ["axisOrientation"] = axisOrientation,
                    ["imageCoordinateWarning"] = imageCoordWarning, ["robotCoordinateWarning"] = robotCoordWarning,
                    ["roiSynced"] = flippedRoi is not null,
                    ["width"] = image.Width, ["height"] = image.Height,
                    ["channels"] = image.Mat.Channels(), ["transform"] = transform,
                    ["transformMatrixJson"] = transformMatrixJson,
                    ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
                    ["algorithmBackend"] = "opencv", ["diagnostics"] = diagnostics
                }), outputImage: image, algorithmBackend: "opencv", warnings: warnings);
        }, cancellationToken));
    }

    private static VisionRoi FlipRoi(VisionRoi roi, int width, int height, double sx, double sy, VisionTransform2D t)
    {
        VisionRoiPoint MapPt(double x, double y)
        {
            var q = t.Apply(new VisionPoint2D(x, y));
            return new VisionRoiPoint(q.X, q.Y);
        }

        return roi.Type switch
        {
            VisionRoiType.Rectangle => roi with
            {
                X = sx < 0 ? width - ((roi.X ?? 0) + (roi.Width ?? 0)) : roi.X,
                Y = sy < 0 ? height - ((roi.Y ?? 0) + (roi.Height ?? 0)) : roi.Y
            },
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

/// <summary>
/// 一阶梯度幅值 + 方向（image.gradient）。
/// 现场用途：纹理主方向、拉丝/织纹各向异性评估、梯度方向直方图、弱边增强前的方向滤波。
/// 桥里只有 sobelAmp（幅值），方向分量此前只能写脚本。
/// </summary>
public sealed class ImageGradientNode : IVisionNodeExecutor
{
    public string Type => "image.gradient";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowRoi: false, DefaultBackend: "opencv"),
            cancellationToken: cancellationToken);
        var source = ctx.Source;
        ImageGeometryMath.ValidateNumericDepth(source.Mat, Type);
        if (source.Mat.Depth() == MatType.CV_32F)
        {
            var samples = (long)source.Mat.Total() * source.Mat.Channels();
            var nonFinite = samples - PreprocessP1Diagnostics.FiniteCount(source.Mat);
            if (nonFinite > 0)
                throw new InvalidOperationException(
                    $"image.gradient.nonFiniteInput: {nonFinite} float sample(s) are NaN or Inf. Sobel/Scharr would spread them across the whole magnitude map; clean the source first.");
        }

        var op = (node.GetString("operator", "sobel") ?? "sobel").Trim().ToLowerInvariant();
        if (op is not ("sobel" or "scharr" or "laplacian"))
            throw new InvalidOperationException("image.gradient operator must be sobel, scharr or laplacian.");

        var kernelSize = node.GetInt("kernelSize", 3);
        if (op == "scharr" && kernelSize != 3)
        {
            // Scharr 只有 3x3 定义，静默忽略比报错更容易让人误以为换了尺寸。
            throw new InvalidOperationException(
                "image.gradient kernelSize must be 3 when operator=scharr (Scharr has a single 3x3 form).");
        }
        if (kernelSize is not (3 or 5 or 7))
            throw new InvalidOperationException("image.gradient kernelSize must be 3, 5 or 7.");

        var scaleMode = (node.GetString("scaleMode", "none") ?? "none").Trim().ToLowerInvariant();
        if (scaleMode is not ("none" or "stretch"))
            throw new InvalidOperationException("image.gradient scaleMode must be none or stretch.");

        var component = (node.GetString("component", "magnitude") ?? "magnitude").Trim().ToLowerInvariant();
        if (component is not ("magnitude" or "x" or "y"))
            throw new InvalidOperationException("image.gradient component must be magnitude, x or y.");
        if (op == "laplacian" && component != "magnitude")
            throw new InvalidOperationException("image.gradient component=x/y is not applicable to operator=laplacian.");

        var angleRange = (node.GetString("angleRange", "0_360") ?? "0_360").Trim().ToLowerInvariant();
        if (angleRange is not ("0_360" or "0_180"))
            throw new InvalidOperationException("image.gradient angleRange must be 0_360 or 0_180.");

        var borderName = (node.GetString("borderType", "reflect101") ?? "reflect101").Trim().ToLowerInvariant();
        var border = borderName switch
        {
            "reflect101" => BorderTypes.Reflect101,
            "reflect" => BorderTypes.Reflect,
            "replicate" => BorderTypes.Replicate,
            "constant" => BorderTypes.Constant,
            _ => throw new InvalidOperationException("image.gradient borderType must be reflect101, reflect, replicate or constant.")
        };

        var histogramBins = node.GetInt("histogramBins", 8);
        if (histogramBins is < 4 or > 36)
            throw new InvalidOperationException("image.gradient histogramBins must be within 4..36.");

        var emitDirection = node.GetBool("emitDirection", true);
        var emitComponents = node.GetBool("emitComponents", false);

        var ext = ImageGeometryAlgorithms.GradientEx(
            source.Mat, op, kernelSize, scaleMode, emitDirection,
            component, angleRange, border, histogramBins, emitComponents, cancellationToken);
        var gradient = ext.Base;
        var meanMagnitude = gradient.Mean;
        var maxMagnitude = gradient.Maximum;
        var p99Magnitude = gradient.Percentile99;
        var image = VisionImage.Own(gradient.Magnitude);
        var direction = gradient.Direction is null ? null : VisionImage.Own(gradient.Direction);
        var gradXImg = ext.GradX is null ? null : VisionImage.Own(ext.GradX);
        var gradYImg = ext.GradY is null ? null : VisionImage.Own(ext.GradY);
        timer.Stop();

        var directionHistogramJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            angleRange,
            bins = histogramBins,
            weights = ext.DirectionHistogram.Select(v => Math.Round(v, 6)).ToArray(),
            dominantAngleDeg = Math.Round(ext.DominantAngleDeg, 3)
        });
        var totalPx = Math.Max(1L, source.Mat.Total());
        var edgeQualityJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            edgeDensity = Math.Round(ext.EdgeDensity, 6),
            dominantAngleDeg = Math.Round(ext.DominantAngleDeg, 3),
            p99ToMeanRatio = meanMagnitude > 1e-9 ? Math.Round(p99Magnitude / meanMagnitude, 4) : 0d,
            zeroGradientRatio = Math.Round((double)gradient.ZeroGradientPixels / totalPx, 6)
        });

        return ValueTask.FromResult(NodeOutputContracts.CreateOwnedResult(
            new ImageGeometryMath.ImagePairOwner(image, direction), () =>
            {
                var diagnostics = CoordinateValidation.Diagnostics(
                    Type,
                    ("operator", op), ("component", component), ("kernelSize", op == "scharr" ? 3 : kernelSize), ("scaleMode", scaleMode),
                    ("angleRange", angleRange), ("borderType", borderName), ("histogramBins", histogramBins),
                    ("emitDirection", emitDirection), ("emitComponents", emitComponents),
                    ("inputDepth", source.Mat.Depth().ToString()),
                    ("inputChannels", source.Mat.Channels()), ("grayWeights", "BGR(A)->BT.601; alpha ignored"),
                    ("intermediateDepth", "CV_32F"), ("outputScale", gradient.OutputScale),
                    ("zeroGradientPixels", gradient.ZeroGradientPixels), ("zeroGradientDirection", 0),
                    ("edgeDensity", ext.EdgeDensity), ("dominantAngleDeg", ext.DominantAngleDeg),
                    ("directionUnit", "degree"), ("directionConvention", $"atan2(dy,dx), {angleRange}, +x=0deg, +y=90deg, y-down"),
                    ("meanMagnitude", meanMagnitude), ("maxMagnitude", maxMagnitude), ("p99Magnitude", p99Magnitude),
                    ("width", image.Width), ("height", image.Height),
                    ("elapsedMs", timer.Elapsed.TotalMilliseconds));
                var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
                {
                    ["image"] = VisionValue.Image(image),
                    ["meanMagnitude"] = VisionValue.Double(meanMagnitude),
                    ["maxMagnitude"] = VisionValue.Double(maxMagnitude),
                    ["p99Magnitude"] = VisionValue.Double(p99Magnitude),
                    ["edgeDensity"] = VisionValue.Double(ext.EdgeDensity),
                    ["directionHistogramJson"] = VisionValue.String(directionHistogramJson),
                    ["edgeQualityJson"] = VisionValue.String(edgeQualityJson),
                    ["directionUnit"] = VisionValue.String("degree"),
                    ["diagnostics"] = VisionValue.String(diagnostics)
                };
                if (direction is not null) outputs["direction"] = VisionValue.Image(direction);
                if (gradXImg is not null) { gradXImg.InheritMetadataFrom(source); outputs["gradX"] = VisionValue.Image(gradXImg); }
                if (gradYImg is not null) { gradYImg.InheritMetadataFrom(source); outputs["gradY"] = VisionValue.Image(gradYImg); }
                return PreprocessContract.Finish(ctx, new NodeExecutorResult(
                    outputs,
                    new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["operator"] = op, ["component"] = component, ["kernelSize"] = op == "scharr" ? 3 : kernelSize,
                        ["scaleMode"] = scaleMode, ["angleRange"] = angleRange, ["borderType"] = borderName,
                        ["emitDirection"] = emitDirection,
                        ["meanMagnitude"] = meanMagnitude, ["maxMagnitude"] = maxMagnitude,
                        ["p99Magnitude"] = p99Magnitude, ["edgeDensity"] = ext.EdgeDensity,
                        ["dominantAngleDeg"] = ext.DominantAngleDeg,
                        ["directionHistogramJson"] = directionHistogramJson,
                        ["edgeQualityJson"] = edgeQualityJson,
                        ["directionUnit"] = "degree",
                        ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
                        ["algorithmBackend"] = "opencv", ["diagnostics"] = diagnostics
                    }), outputImage: image, outputColorSpace: "gray", algorithmBackend: "opencv");
            }, cancellationToken));
    }
}

/// <summary>
/// 距离变换（image.distanceTransform）：掩膜内（或外）每个像素到最近零像素的距离。
/// 现场用途：壁厚与通道宽度、骨架剪枝前的距离场、分水岭标记、居中度评估。
/// </summary>
public sealed class ImageDistanceTransformNode : IVisionNodeExecutor
{
    public string Type => "image.distanceTransform";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowedChannels: [1], AllowedDepths: [MatType.CV_8U], AllowRoi: false, DefaultBackend: "opencv"),
            cancellationToken: cancellationToken);
        var source = ctx.Source;
        if (source.Mat.Width > ImageGeometryMath.MaxAxis || source.Mat.Height > ImageGeometryMath.MaxAxis
            || source.Mat.Total() > ImageGeometryMath.MaxPixels)
            throw new InvalidOperationException(
                $"image.distanceTransform image must be at most {ImageGeometryMath.MaxAxis} per axis and {ImageGeometryMath.MaxPixels} pixels.");

        var distanceType = (node.GetString("distanceType", "l2") ?? "l2").Trim().ToLowerInvariant();
        if (distanceType is "chessboard" or "chebyshev") distanceType = "c";
        var metric = distanceType switch
        {
            "l2" => DistanceTypes.L2,
            "l1" => DistanceTypes.L1,
            "c" => DistanceTypes.C,
            _ => throw new InvalidOperationException("image.distanceTransform distanceType must be l2, l1 or c (chessboard).")
        };

        var maskSize = node.GetInt("maskSize", 3);
        if (maskSize is not (3 or 5 or 7))
            throw new InvalidOperationException("image.distanceTransform maskSize must be 3, 5 or 7.");
        if (distanceType is "l1" or "c" && maskSize != 3)
            throw new InvalidOperationException(
                $"image.distanceTransform maskSize must be 3 for the {distanceType.ToUpperInvariant()} metric.");

        var mode = (node.GetString("mode", "foreground") ?? "foreground").Trim().ToLowerInvariant();
        if (mode is not ("foreground" or "background"))
            throw new InvalidOperationException("image.distanceTransform mode must be foreground or background.");
        var paddingName = (node.GetString("padding", "background") ?? "background").Trim().ToLowerInvariant();
        var padding = paddingName switch
        {
            "background" => BorderTypes.Constant,
            "reflect" => BorderTypes.Reflect,
            "replicate" => BorderTypes.Replicate,
            _ => throw new InvalidOperationException("image.distanceTransform padding must be background, reflect or replicate.")
        };
        var maskPolicy = (node.GetString("maskPolicy", "nonzero") ?? "nonzero").Trim().ToLowerInvariant();
        if (maskPolicy is not ("nonzero" or "binaryonly"))
            throw new InvalidOperationException("image.distanceTransform maskPolicy must be nonzero or binaryOnly.");
        if (maskPolicy == "binaryonly" && !PreprocessP1Diagnostics.IsBinary(source.Mat))
            throw new InvalidOperationException("image.distanceTransform maskPolicy=binaryOnly requires at most one nonzero value; threshold first or choose nonzero.");

        var overflowPolicy = (node.GetString("overflowPolicy", "fail") ?? "fail").Trim().ToLowerInvariant();
        if (overflowPolicy is not ("fail" or "saturate"))
            throw new InvalidOperationException("image.distanceTransform overflowPolicy must be fail or saturate.");

        var distance = ImageGeometryAlgorithms.DistanceTransform(source.Mat, mode, metric, maskSize, padding, cancellationToken);
        var maxDistance = distance.Maximum;
        var foregroundCount = distance.ForegroundCount;
        var meanDistance = distance.Mean;

        var maxLoc = distance.MaxLocation;
        var maxDistancePoint = new VisionPoint2D(maxLoc.X, maxLoc.Y);

        var (stdDistance, medianDistance, p95Distance) = MeasureDistanceStats(distance.Image);
        var distanceStatsJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            distanceUnit = "px",
            foregroundCount,
            backgroundCount = source.Mat.Total() - foregroundCount,
            minDistance = 0d,
            maxDistance = Math.Round(maxDistance, 6),
            meanDistance = Math.Round(meanDistance, 6),
            stdDistance = Math.Round(stdDistance, 6),
            medianDistance = Math.Round(medianDistance, 6),
            p95Distance = Math.Round(p95Distance, 6),
            maxDistanceX = maxLoc.X,
            maxDistanceY = maxLoc.Y,
            borderTouchingCount = distance.BorderTouchingCount,
            borderAffectedRatio = Math.Round(distance.BorderAffectedRatio, 6)
        });

        var targetDepth = ctx.OutputBitDepthSetting switch
        {
            "8" => MatType.CV_8U,
            "16" => MatType.CV_16U,
            _ => MatType.CV_32F
        };
        var precisionCompressed = targetDepth != MatType.CV_32F;
        if (precisionCompressed)
        {
            var limit = targetDepth == MatType.CV_8U ? 255.0 : 65535.0;
            if (overflowPolicy == "fail" && maxDistance > limit)
            {
                distance.Image.Dispose();
                throw new InvalidOperationException(
                    $"image.distanceTransform.precisionOverflow: maxDistance={maxDistance:0.###} exceeds {limit} for {ctx.OutputBitDepthSetting}-bit output; use outputBitDepth=auto/32f or overflowPolicy=saturate.");
            }
        }

        Mat finalMat;
        if (targetDepth == MatType.CV_32F)
        {
            finalMat = distance.Image;
        }
        else
        {
            finalMat = new Mat();
            distance.Image.ConvertTo(finalMat, targetDepth);
            distance.Image.Dispose();
        }

        var image = VisionImage.Own(finalMat);
        timer.Stop();

        return ValueTask.FromResult(NodeOutputContracts.CreateOwnedResult(image, () =>
        {
            var diagnostics = CoordinateValidation.Diagnostics(
                Type,
                ("distanceType", distanceType), ("maskSize", maskSize), ("mode", mode),
                ("distanceUnit", "px"), ("outputDepth", PreprocessP1Diagnostics.DepthName(image.Mat.Depth())),
                ("precisionCompressed", precisionCompressed), ("overflowPolicy", overflowPolicy),
                ("padding", paddingName), ("maskPolicy", maskPolicy),
                ("nonzeroValues", PreprocessP1Diagnostics.NonZeroValues(source.Mat)),
                ("foregroundCount", foregroundCount), ("backgroundCount", source.Mat.Total() - foregroundCount),
                ("borderTouchingCount", distance.BorderTouchingCount), ("borderAffectedRatio", distance.BorderAffectedRatio),
                ("maxDistance", maxDistance), ("meanDistance", meanDistance),
                ("stdDistance", stdDistance), ("medianDistance", medianDistance), ("p95Distance", p95Distance),
                ("maxDistancePoint", $"{maxLoc.X},{maxLoc.Y}"),
                ("width", image.Width), ("height", image.Height),
                ("elapsedMs", timer.Elapsed.TotalMilliseconds));
            return PreprocessContract.Finish(ctx, new NodeExecutorResult(
                new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
                {
                    ["image"] = VisionValue.Image(image),
                    ["maxDistance"] = VisionValue.Double(maxDistance),
                    ["maxDistancePoint"] = VisionValue.Point(maxDistancePoint),
                    ["meanDistance"] = VisionValue.Double(meanDistance),
                    ["distanceUnit"] = VisionValue.String("px"),
                    ["foregroundCount"] = VisionValue.Integer(foregroundCount),
                    ["distanceStatsJson"] = VisionValue.String(distanceStatsJson),
                    ["diagnostics"] = VisionValue.String(diagnostics)
                },
                new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["distanceType"] = distanceType, ["maskSize"] = maskSize, ["mode"] = mode,
                    ["distanceUnit"] = "px", ["precisionCompressed"] = precisionCompressed,
                    ["padding"] = paddingName, ["maskPolicy"] = maskPolicy,
                    ["foregroundCount"] = foregroundCount, ["maxDistance"] = maxDistance,
                    ["maxDistancePoint"] = maxDistancePoint,
                    ["borderAffectedRatio"] = distance.BorderAffectedRatio,
                    ["meanDistance"] = meanDistance, ["stdDistance"] = stdDistance,
                    ["medianDistance"] = medianDistance, ["p95Distance"] = p95Distance,
                    ["distanceStatsJson"] = distanceStatsJson,
                    ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
                    ["algorithmBackend"] = "opencv", ["diagnostics"] = diagnostics
                }), outputImage: image, outputColorSpace: "gray", algorithmBackend: "opencv");
        }, cancellationToken));
    }

    private static (double Std, double Median, double P95) MeasureDistanceStats(Mat dist32)
    {
        using var cont = dist32.IsContinuous() ? null : dist32.Clone();
        (cont ?? dist32).GetArray(out float[] vals);
        var fg = new List<float>(vals.Length);
        double sum = 0;
        foreach (var v in vals)
        {
            if (v > 0f && float.IsFinite(v))
            {
                fg.Add(v);
                sum += v;
            }
        }
        if (fg.Count == 0) return (0, 0, 0);
        fg.Sort();
        var mean = sum / fg.Count;
        double sq = 0;
        foreach (var v in fg) sq += (v - mean) * (v - mean);
        var std = Math.Sqrt(sq / fg.Count);
        var median = fg[fg.Count / 2];
        var p95 = fg[Math.Clamp((int)Math.Ceiling(fg.Count * 0.95) - 1, 0, fg.Count - 1)];
        return (std, median, p95);
    }
}
