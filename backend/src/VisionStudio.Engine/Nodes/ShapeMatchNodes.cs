using VisionStudio.Engine.Algorithms;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// JLVision native shape-model matching (find_shape_model direction). Managed chamfer is
/// explicit opt-in only (engine=managedChamfer|chamfer). engine=auto is an alias of native
/// and never silently falls back to chamfer. Surfaces pyramid levels, anisotropic scale,
/// clutter/polarity, deformation, and model metrics. Honest gap vs PatMax: no feature-vector
/// PatMax / trained clutter model / full HALCON XLD LS deformation.
/// </summary>
public sealed class ShapeMatchNode : IVisionNodeExecutor
{
    public string Type => "match.shape";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var level = NodeCompletionGuards.DiagnosticsLevel(node);
        const int attempts = 1;
        _ = context.RequireImage("image");
        if (context.RequireImage("image").Mat.Empty())
            throw new InvalidOperationException("match.shape requires a non-empty scene image.");

        ValidateShapePolicies(node);

        var engine = node.GetString("engine", "native").Trim().ToLowerInvariant();
        if (engine is "managedchamfer" or "chamfer")
        {
            if (!string.IsNullOrWhiteSpace(node.GetString("modelAssetId", string.Empty)) ||
                !string.IsNullOrWhiteSpace(node.GetString("trainedModelData", string.Empty)))
                throw new InvalidOperationException(
                    "match.shape managedChamfer does not consume trained native model assets; select engine=native or clear the model asset/trained model to avoid silently matching a different template.");
        }
        NodeExecutorResult result;
        if (engine is "managedchamfer" or "chamfer")
            result = ManagedShapeMatch.Execute(context, node, cancellationToken);
        else if (engine == "auto")
        {
            // JLVision-first: auto == native. Never silent-fallback to managed chamfer.
            // Labs/tests that need chamfer must set engine=managedChamfer|chamfer explicitly.
            try { result = JLVisionMatching.Execute(context, node, true, cancellationToken); }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or TypeInitializationException)
            {
                throw new InvalidOperationException(
                    "match.shape engine=auto requires JLVision native matching and does not fall back to managed chamfer. " +
                    "Set engine=managedChamfer explicitly for the lab/cross-platform chamfer path. " +
                    $"Native load failed: {ex.GetType().Name}: {ex.Message}", ex);
            }
        }
        else if (engine == "native")
            result = JLVisionMatching.Execute(context, node, true, cancellationToken);
        else
            throw new InvalidOperationException($"match.shape engine '{engine}' is not supported (native|managedChamfer|auto).");

        var outputs = new Dictionary<string, VisionValue>(result.Outputs);
        var summary = new Dictionary<string, object?>(result.Summary) { ["engine"] = engine };
        var managed = engine is "managedchamfer" or "chamfer";
        summary["matchingBackend"] = managed ? "managed" : "jlvision";
        summary["algorithmBackend"] = managed ? "managed" : "jlvision";

        var found = outputs.TryGetValue("found", out var foundValue) && foundValue.Require<bool>("found");
        var score = outputs.TryGetValue("score", out var scoreValue) ? scoreValue.Require<double>("score") : 0d;
        var count = outputs.TryGetValue("count", out var countValue) ? countValue.Require<long>("count") : 0L;
        if (!double.IsFinite(score)) throw new InvalidOperationException("match.shape score must be finite.");
        if (score is < 0 or > 1) throw new InvalidOperationException("match.shape score must be within [0,1].");
        if (count < 0) throw new InvalidOperationException("match.shape count must be non-negative.");

        EmitDouble(outputs, summary, "pyramidLevels", "pyramidLevels");
        EmitDouble(outputs, summary, "maxDeformationPx", "maxDeformationPx");
        EmitDouble(outputs, summary, "angleRefineDeltaDeg", "angleRefineDeltaDeg");
        EmitDouble(outputs, summary, "scaleRefineDelta", "scaleRefineDelta");
        EmitDouble(outputs, summary, "xldSnapDeltaPx", "xldSnapDeltaPx");
        EmitDouble(outputs, summary, "modelMeanRadiusPx", "modelMeanRadiusPx");
        EmitDouble(outputs, summary, "modelMeanNormalMagnitude", "modelMeanNormalMagnitude");
        EmitBool(outputs, summary, "clutterEnabled", "clutterEnabled");
        EmitBool(outputs, summary, "modelCacheHit", "modelCacheHit");
        EmitString(outputs, summary, "polarityMode", "polarityMode");
        EmitString(outputs, summary, "subpixelMethod", "subpixelMethod");
        EmitDouble(outputs, summary, "suppressedCount", "suppressedCount");
        if (summary.TryGetValue("suppressionReasons", out var suppressionReasons))
            outputs["suppressionReasonsJson"] = VisionValue.String(System.Text.Json.JsonSerializer.Serialize(suppressionReasons));

        if (!summary.ContainsKey("subpixelMethod"))
        {
            summary["subpixelMethod"] = engine is "managedchamfer" or "chamfer"
                ? "parabolic_xy+continuous_angle_scale+xld_normal_snap"
                : "jlvision_least_squares";
            outputs["subpixelMethod"] = VisionValue.String((string)summary["subpixelMethod"]!);
        }

        var scaleTolX = node.GetDouble("scaleToleranceXPercent", 0);
        var scaleTolY = node.GetDouble("scaleToleranceYPercent", 0);
        var anisotropic = scaleTolX > 0 || scaleTolY > 0;
        summary["anisotropicScale"] = anisotropic;
        outputs["anisotropicScale"] = VisionValue.Boolean(anisotropic);

        if (outputs.TryGetValue("scaleX", out var sxv) && outputs.TryGetValue("scaleY", out var syv))
        {
            var sx = sxv.Require<double>("scaleX"); var sy = syv.Require<double>("scaleY");
            if (!double.IsFinite(sx) || !double.IsFinite(sy) || sx <= 0 || sy <= 0)
                throw new InvalidOperationException("match.shape scaleX/scaleY must be finite and > 0.");
        }

        var warn = NodeCompletionGuards.CountWarnings(
            found && score < node.GetDouble("minScore", 0.6) - 1e-9,
            count == 0 && found,
            anisotropic && engine is "managedchamfer" or "chamfer");

        var diag = NodeCompletionGuards.BuildDiagnostics(
            Type, level, warn, attempts,
            ("engine", engine), ("found", found), ("score", score), ("count", count),
            ("pyramidLevels", summary.GetValueOrDefault("pyramidLevels")),
            ("maxDeformationPx", summary.GetValueOrDefault("maxDeformationPx")),
            ("clutterEnabled", summary.GetValueOrDefault("clutterEnabled")),
            ("polarityMode", summary.GetValueOrDefault("polarityMode")),
            ("anisotropicScale", anisotropic),
            ("angleRefineDeltaDeg", summary.GetValueOrDefault("angleRefineDeltaDeg")),
            ("scaleRefineDelta", summary.GetValueOrDefault("scaleRefineDelta")),
            ("xldSnapDeltaPx", summary.GetValueOrDefault("xldSnapDeltaPx")),
            ("modelMeanRadiusPx", summary.GetValueOrDefault("modelMeanRadiusPx")),
            ("subpixelMethod", summary.GetValueOrDefault("subpixelMethod")),
            ("suppressedCount", summary.GetValueOrDefault("suppressedCount")),
            ("overlapMetric", summary.GetValueOrDefault("overlapMetric")),
            ("duplicateOverlap", summary.GetValueOrDefault("duplicateOverlap")),
            ("minCenterDistanceUnit", summary.GetValueOrDefault("minCenterDistanceUnit")),
            ("limits", "native least_squares + deformation/clutter/aniso; managed chamfer is explicit opt-in only (no auto silent fallback); short of PatMax feature vectors / trained clutter"));

        outputs["diagnostics"] = VisionValue.String(diag);
        summary["diagnostics"] = diag;
        summary["warningCount"] = warn;
        summary["diagnosticsLevel"] = level;

        return ValueTask.FromResult(result with { Outputs = outputs, Summary = summary });
    }

    private static void ValidateShapePolicies(NodeDefinition node)
    {
        var engine = node.GetString("engine", "native").Trim().ToLowerInvariant();
        if (engine is not ("native" or "managedchamfer" or "chamfer" or "auto"))
            throw new InvalidOperationException("engine must be native|managedChamfer|auto.");
        var pyramid = node.GetInt("pyramidLevels", 0);
        if (pyramid is < 0 or > 8)
            throw new InvalidOperationException("pyramidLevels must be between 0 (auto) and 8.");
        var minScore = node.GetDouble("minScore", 0.6);
        if (!double.IsFinite(minScore) || minScore is < 0 or > 1)
            throw new InvalidOperationException("minScore must be finite in [0,1].");
        var maxDef = node.GetInt("maxDeformationPx", 0);
        if (maxDef is < 0 or > 32)
            throw new InvalidOperationException("maxDeformationPx must be in 0..32.");
        var maxClutter = node.GetDouble("maxClutterScore", 0.2);
        if (!double.IsFinite(maxClutter) || maxClutter is < 0 or > 1)
            throw new InvalidOperationException("maxClutterScore must be finite in [0,1].");
        var greediness = node.GetDouble("greediness", 0.8);
        if (!double.IsFinite(greediness) || greediness is < 0 or > 1)
            throw new InvalidOperationException("greediness must be finite in [0,1].");
        var maxOverlap = node.GetDouble("maxOverlap", 0.5);
        if (!double.IsFinite(maxOverlap) || maxOverlap is < 0 or > 1)
            throw new InvalidOperationException("maxOverlap must be finite in [0,1].");
        var scaleTolerance = node.GetDouble("scaleTolerancePercent", 0);
        var scaleToleranceX = node.GetDouble("scaleToleranceXPercent", 0);
        var scaleToleranceY = node.GetDouble("scaleToleranceYPercent", 0);
        if (!double.IsFinite(scaleTolerance) || scaleTolerance is < 0 or > 50 ||
            !double.IsFinite(scaleToleranceX) || scaleToleranceX is < 0 or > 50 ||
            !double.IsFinite(scaleToleranceY) || scaleToleranceY is < 0 or > 50)
            throw new InvalidOperationException("match.shape scale tolerances must be finite and within 0..50 percent; NaN/Infinity is rejected instead of clamped.");
        if (engine is "managedchamfer" or "chamfer" && (scaleToleranceX > 0 || scaleToleranceY > 0))
            throw new InvalidOperationException(
                "match.shape.anisotropicScaleUnsupported: the managed chamfer engine cannot evaluate independent X/Y scale tolerances; use engine=native or remove scaleToleranceXPercent/scaleToleranceYPercent.");
    }

    private static void EmitDouble(Dictionary<string, VisionValue> outputs, Dictionary<string, object?> summary, string outName, string key)
    {
        if (outputs.ContainsKey(outName)) return;
        if (!summary.TryGetValue(key, out var v) || v is null) return;
        var d = v switch { double x => x, float x => x, int x => x, long x => x, _ => double.NaN };
        if (!double.IsFinite(d)) return;
        outputs[outName] = VisionValue.Double(d);
    }

    private static void EmitString(Dictionary<string, VisionValue> outputs, Dictionary<string, object?> summary, string outName, string key)
    {
        if (outputs.ContainsKey(outName)) return;
        if (!summary.TryGetValue(key, out var v) || v is null) return;
        var s = Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
        if (string.IsNullOrEmpty(s)) return;
        outputs[outName] = VisionValue.String(s);
    }

    private static void EmitBool(Dictionary<string, VisionValue> outputs, Dictionary<string, object?> summary, string outName, string key)
    {
        if (outputs.ContainsKey(outName)) return;
        if (!summary.TryGetValue(key, out var v) || v is not bool b) return;
        outputs[outName] = VisionValue.Boolean(b);
    }
}

/// <summary>
/// 5C-2 · roi.transform：定位后 ROI 修正。以基准位姿（ROI  authored 时的位姿）与当前位姿
/// 计算刚体变换，使测量区域跟随工件移动/旋转：
///   · p' = R(θ)·(p - base) + current，θ = currentTheta - baseTheta；
///   · 矩形 ROI 在 θ=0 时平移保持矩形；θ≠0 时转为多边形（随工件旋转，掩膜语义保持）；
///   · 圆形 ROI 平移；多边形 ROI 整体刚体变换。
/// roi 输入端口优先于 roi 参数；currentPose 输入端口优先于 currentX/Y/θ 参数。
/// </summary>
public sealed class RoiTransformNode : IVisionNodeExecutor
{
    public string Type => "roi.transform";
    private const double MaxRoiCoordinate = 10_000_000;

    /// <summary>ROI 基线版本：同一份 ROI 参数得到稳定的短哈希，用于发现“新图配旧 ROI”。</summary>
    private static string StableRoiVersion(VisionRoi roi)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(roi);
        var digest = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json));
        return Convert.ToHexString(digest)[..16].ToLowerInvariant();
    }

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var debugImage = context.TryGetValue("debugImage", out _)
            ? context.RequireImage("debugImage")
            : null;

        var basePose = new VisionPose2D(node.GetDouble("baseX", 0), node.GetDouble("baseY", 0), node.GetDouble("baseThetaDeg", 0));
        var currentPose = new VisionPose2D(node.GetDouble("currentX", 0), node.GetDouble("currentY", 0), node.GetDouble("currentThetaDeg", 0));
        var poseConnected = context.TryGetValue("currentPose", out var poseValue);
        var poseSource = poseConnected ? "port" : "parameters";
        if (poseConnected)
        {
            try { currentPose = poseValue.Require<VisionPose2D>("currentPose"); }
            catch (Exception ex)
            {
                // 端口优先且失败即报错：绝不静默回退到参数里的零位姿。
                throw new InvalidOperationException(
                    "roi.transform.invalid-current-pose-port: currentPose is connected but could not be read as a finite Pose2D.", ex);
            }
        }
        if (new[] { basePose.X, basePose.Y, basePose.ThetaDeg, currentPose.X, currentPose.Y, currentPose.ThetaDeg }.Any(v => !double.IsFinite(v)))
            throw new InvalidOperationException($"roi.transform.non-finite-pose: base/current pose components must be finite (source={poseSource}).");
        if (Math.Abs(basePose.X) > MaxRoiCoordinate || Math.Abs(basePose.Y) > MaxRoiCoordinate
            || Math.Abs(currentPose.X) > MaxRoiCoordinate || Math.Abs(currentPose.Y) > MaxRoiCoordinate)
            throw new InvalidOperationException($"Base/current pose coordinates must be within ±{MaxRoiCoordinate:0} px.");
        var maxPoseAngleDeg = node.GetDouble("maxPoseAngleDeg", 0);
        if (!double.IsFinite(maxPoseAngleDeg) || maxPoseAngleDeg < 0 || maxPoseAngleDeg > 1e6)
            throw new InvalidOperationException("roi.transform maxPoseAngleDeg must be within 0..1000000 (0 disables).");
        // 有限大角度先按 AnglePeriod 归一化再相减；只有显式配置门限时才拒绝超大角度。
        if (maxPoseAngleDeg > 0 &&
            (Math.Abs(basePose.ThetaDeg) > maxPoseAngleDeg || Math.Abs(currentPose.ThetaDeg) > maxPoseAngleDeg))
            throw new InvalidOperationException($"roi.transform.pose-angle-out-of-range: |theta| must be <= {maxPoseAngleDeg:0.#} deg (source={poseSource}).");
        double? poseQuality = null;
        if (context.TryGetValue("poseQuality", out var qualityValue)) poseQuality = qualityValue.Require<double>("poseQuality");
        var minPoseQuality = node.GetDouble("minPoseQuality", 0);
        if (!double.IsFinite(minPoseQuality) || minPoseQuality is < 0 or > 1)
            throw new InvalidOperationException("roi.transform minPoseQuality must be within 0..1 (0 disables).");
        if (poseQuality is { } quality && (!double.IsFinite(quality) || quality < minPoseQuality))
            throw new InvalidOperationException($"roi.transform.pose-quality-insufficient: poseQuality={quality}, minPoseQuality={minPoseQuality}.");

        // A single node execution freezes pixels and the actual connected pose together.
        // This also works before any ROI exists, without fabricating a correction result.
        if (node.GetBool("captureReference", false))
        {
            if (debugImage is null || debugImage.Mat.Empty())
                throw new InvalidOperationException("Connect a non-empty debugImage before capturing the reference.");
            Cv2.ImEncode(".png", debugImage.Mat, out var bytes);
            // 原子捕获：图像字节、尺寸、哈希、base pose、ROI 版本和捕获时间在同一次结果里一起交付；
            // 任何一项校验失败都在写入前抛错，节点参数不会被部分更新，上一套完整参考保持不变。
            var referenceHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
            var captureRoi = context.TryGetValue("roi", out var roiForCapture)
                ? roiForCapture.Require<VisionRoi>("roi")
                : node.GetRoi();
            var referenceRoiVersion = captureRoi is null ? "none" : StableRoiVersion(captureRoi);
            var capturedAtUtc = DateTimeOffset.UtcNow.ToString("O");
            var captureDiag = CoordinateValidation.Diagnostics(Type,
                ("mode", "captureReference"), ("referenceWidth", debugImage.Width), ("referenceHeight", debugImage.Height),
                ("referenceHash", referenceHash), ("referenceRoiVersion", referenceRoiVersion), ("capturedAtUtc", capturedAtUtc),
                ("baseX", basePose.X), ("baseY", basePose.Y), ("baseThetaDeg", basePose.ThetaDeg),
                ("referenceX", currentPose.X), ("referenceY", currentPose.Y), ("referenceThetaDeg", currentPose.ThetaDeg),
                ("poseSource", poseSource));
            return ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue>
                {
                    ["image"] = VisionValue.Image(debugImage.CloneOwned()),
                    ["pose"] = VisionValue.Pose(currentPose),
                    ["referenceHash"] = VisionValue.String(referenceHash),
                    ["referenceBasePose"] = VisionValue.Pose(basePose),
                    ["referenceRoiVersion"] = VisionValue.String(referenceRoiVersion),
                    ["capturedAtUtc"] = VisionValue.String(capturedAtUtc),
                    ["poseSource"] = VisionValue.String(poseSource),
                    ["poseValid"] = VisionValue.Boolean(true),
                    ["referenceComplete"] = VisionValue.Boolean(true),
                    ["diagnostics"] = VisionValue.String(captureDiag)
                },
                new Dictionary<string, object?>
                {
                    ["referenceCaptured"] = true, ["referenceImage"] = Convert.ToBase64String(bytes),
                    ["referenceWidth"] = debugImage.Width, ["referenceHeight"] = debugImage.Height,
                    ["referenceHash"] = referenceHash, ["baseX"] = basePose.X, ["baseY"] = basePose.Y,
                    ["baseThetaDeg"] = basePose.ThetaDeg, ["referenceRoiVersion"] = referenceRoiVersion,
                    ["capturedAtUtc"] = capturedAtUtc, ["poseSource"] = poseSource,
                    ["referenceX"] = currentPose.X, ["referenceY"] = currentPose.Y, ["referenceThetaDeg"] = currentPose.ThetaDeg,
                    ["diagnostics"] = captureDiag
                }, []));
        }
        if (debugImage is not null && !string.IsNullOrEmpty(node.GetString("referenceImage", ""))
            && (node.GetInt("referenceWidth", 0) != debugImage.Width || node.GetInt("referenceHeight", 0) != debugImage.Height))
            throw new InvalidOperationException("Scene dimensions differ from the saved reference. Capture a new reference before correcting the ROI.");

        VisionRoi roi;
        if (context.TryGetValue("roi", out var roiValue))
            roi = roiValue.Require<VisionRoi>("roi");
        else
        {
            var parameterRoi = node.GetRoi();
            if (parameterRoi is null)
            {
                if (node.GetBool("debugImagePreviewOnly", false) && debugImage is not null)
                {
                    var previewDiag = CoordinateValidation.Diagnostics(Type, ("mode", "debugImagePreviewOnly"), ("debugImageConnected", true));
                    return ValueTask.FromResult(new NodeExecutorResult(
                        new Dictionary<string, VisionValue>
                        {
                            ["image"] = VisionValue.Image(debugImage.CloneOwned()),
                            ["diagnostics"] = VisionValue.String(previewDiag)
                        },
                        new Dictionary<string, object?>
                        {
                            ["debugImageConnected"] = true, ["debugImagePreviewReady"] = true, ["diagnostics"] = previewDiag
                        },
                        []));
                }
                throw new InvalidOperationException("ROI transform requires either a connected 'roi' input or a 'roi' parameter.");
            }
            roi = parameterRoi;
        }
        ValidateTransformRoi(roi, cancellationToken);

        var anglePeriodDeg = node.GetDouble("anglePeriodDeg", 360);
        if (!double.IsFinite(anglePeriodDeg) || anglePeriodDeg <= 0 || anglePeriodDeg > 360)
            throw new InvalidOperationException("Angle period must be greater than 0 and at most 360 degrees.");
        // Reduce each angle before subtracting so two finite upstream angles cannot overflow
        // their difference before the configured symmetry period is applied.
        var thetaDeg = ((currentPose.ThetaDeg % anglePeriodDeg) - (basePose.ThetaDeg % anglePeriodDeg)) % anglePeriodDeg;
        var halfPeriodDeg = anglePeriodDeg / 2;
        if (thetaDeg > halfPeriodDeg) thetaDeg -= anglePeriodDeg;
        else if (thetaDeg < -halfPeriodDeg) thetaDeg += anglePeriodDeg;
        var radians = thetaDeg * Math.PI / 180.0;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);

        VisionPoint2D Apply(VisionPoint2D p)
        {
            var dx = p.X - basePose.X;
            var dy = p.Y - basePose.Y;
            // 图像坐标系（y 向下）中的逆时针旋转矩阵：与 match.shape 的角度语义一致。
            return new VisionPoint2D(cos * dx + sin * dy + currentPose.X, -sin * dx + cos * dy + currentPose.Y);
        }

        VisionRoi transformed;
        List<VisionPoint2D> region;
        double regionPadding = 0;
        switch (roi.Type)
        {
            case VisionRoiType.Brush:
            {
                var strokes = roi.Strokes ?? [];
                if (strokes.Count is < 1 or > 10_000)
                    throw new InvalidOperationException("The brush ROI needs 1..10000 valid strokes.");
                var movedStrokes = new VisionRoiBrushStroke[strokes.Count];
                var regionPoints = new List<VisionPoint2D>();
                for (var strokeIndex = 0; strokeIndex < strokes.Count; strokeIndex++)
                {
                    if ((strokeIndex & 127) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var stroke = strokes[strokeIndex];
                    if (stroke.Mode is not (VisionRoiStrokeMode.Add or VisionRoiStrokeMode.Erase)
                        || !double.IsFinite(stroke.Width) || stroke.Width <= 0 || stroke.Width > 1024
                        || stroke.Points is null || stroke.Points.Count == 0)
                        throw new InvalidOperationException("Brush ROI strokes need a valid mode, positive width and points.");
                    var movedPoints = new VisionRoiPoint[stroke.Points.Count];
                    for (var pointIndex = 0; pointIndex < movedPoints.Length; pointIndex++)
                    {
                        if ((pointIndex & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                        var point = stroke.Points[pointIndex];
                        if (point is null || !double.IsFinite(point.X) || !double.IsFinite(point.Y))
                            throw new InvalidOperationException("The brush ROI needs finite points in at least one add stroke.");
                        var moved = Apply(new VisionPoint2D(point.X, point.Y));
                        movedPoints[pointIndex] = new VisionRoiPoint(moved.X, moved.Y);
                        if (stroke.Mode == VisionRoiStrokeMode.Add)
                        {
                            regionPoints.Add(moved);
                            regionPadding = Math.Max(regionPadding, stroke.Width / 2);
                        }
                    }
                    movedStrokes[strokeIndex] = stroke with { Points = movedPoints };
                }
                if (regionPoints.Count == 0)
                    throw new InvalidOperationException("The brush ROI needs finite points in at least one add stroke.");
                transformed = roi with { Strokes = movedStrokes };
                // Duplicate brush vertices do not change the convex bounds used below; keep the
                // original point stream to avoid allocating a large HashSet for dense strokes.
                region = regionPoints;
                break;
            }
            case VisionRoiType.Circle:
            {
                var radius = roi.Radius ?? 0;
                if (radius < 0) throw new InvalidOperationException("The circle ROI radius must be non-negative.");
                var translatedCenter = Apply(new VisionPoint2D(roi.X ?? 0, roi.Y ?? 0));
                transformed = roi with { X = translatedCenter.X, Y = translatedCenter.Y };
                region = [];
                break;
            }
            case VisionRoiType.Polygon:
            {
                var points = roi.Points ?? [];
                if (points.Count < 3) throw new InvalidOperationException("The polygon ROI needs at least 3 points.");
                var movedRoiPoints = new VisionRoiPoint[points.Count];
                region = new List<VisionPoint2D>(points.Count);
                for (var index = 0; index < points.Count; index++)
                {
                    if ((index & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var point = points[index];
                    var moved = Apply(new VisionPoint2D(point.X, point.Y));
                    movedRoiPoints[index] = new VisionRoiPoint(moved.X, moved.Y);
                    region.Add(moved);
                }
                transformed = roi with { Points = movedRoiPoints };
                break;
            }
            default:
            {
                var x = roi.X ?? 0;
                var y = roi.Y ?? 0;
                var width = roi.Width ?? 0;
                var height = roi.Height ?? 0;
                if (width < 0 || height < 0) throw new InvalidOperationException("The rectangle ROI width/height must be non-negative.");
                var corners = new[]
                {
                    new VisionPoint2D(x, y),
                    new VisionPoint2D(x + width, y),
                    new VisionPoint2D(x + width, y + height),
                    new VisionPoint2D(x, y + height)
                }.Select(Apply).ToArray();
                if (Math.Abs(thetaDeg) < 1e-9)
                {
                    var minX = corners.Min(c => c.X);
                    var minY = corners.Min(c => c.Y);
                    transformed = roi with { X = minX, Y = minY, Width = width, Height = height };
                }
                else
                {
                    // Rectangle masks use [ceil(start), ceil(end)) pixel bounds. Transform the
                    // selected pixel centers so the polygon mask does not gain an extra row/column
                    // from OpenCV's inclusive polygon edges. Keep `region` on the exact geometric
                    // corners above for the analytic rectangle/circle outputs.
                    var left = Math.Ceiling(x);
                    var top = Math.Ceiling(y);
                    var right = Math.Ceiling(x + width) - 1;
                    var bottom = Math.Ceiling(y + height) - 1;
                    if (right < left || bottom < top)
                        throw new InvalidOperationException("The rectangle ROI selects no image pixels and cannot be rotated. Increase its width and height before applying ROI correction.");
                    if (right == left || bottom == top)
                    {
                        // Pixel-center corners collapse for a one-pixel-wide ROI. Give
                        // the polygon a subpixel support (< half a pixel) so it remains
                        // valid while rasterizing back to the same single-pixel support.
                        const double halfSupport = 0.49;
                        if (right == left) { left -= halfSupport; right += halfSupport; }
                        if (bottom == top) { top -= halfSupport; bottom += halfSupport; }
                    }
                    var maskCorners = new[]
                    {
                        new VisionPoint2D(left, top),
                        new VisionPoint2D(right, top),
                        new VisionPoint2D(right, bottom),
                        new VisionPoint2D(left, bottom)
                    };
                    transformed = new VisionRoi(VisionRoiType.Polygon,
                        Points: maskCorners.Select(c => Apply(c)).Select(c => new VisionRoiPoint(c.X, c.Y)).ToArray());
                }
                region = corners.ToList();
                break;
            }
        }

        // Reject invalid coordinates here, before they reach image-mask rasterizers or measurement nodes.
        cancellationToken.ThrowIfCancellationRequested();
        ValidateTransformRoi(transformed, cancellationToken);
        VisionRectangle2D rectangle;
        VisionPoint2D center;
        VisionCircle circle;
        if (transformed.Type == VisionRoiType.Circle)
        {
            center = new VisionPoint2D(transformed.X ?? 0, transformed.Y ?? 0);
            var radius = transformed.Radius ?? 0;
            // Preserve the exact circle bounds instead of measuring an inscribed polygon approximation.
            rectangle = new VisionRectangle2D(center.X, center.Y, radius * 2, radius * 2);
            circle = new VisionCircle(center.X, center.Y, radius);
        }
        else
        {
            if (region.Count == 1)
            {
                center = region[0];
                rectangle = new VisionRectangle2D(center.X, center.Y, regionPadding * 2, regionPadding * 2);
            }
            else
            {
                var pointsF = new Point2f[region.Count];
                for (var index = 0; index < pointsF.Length; index++)
                {
                    if ((index & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                    pointsF[index] = new Point2f((float)region[index].X, (float)region[index].Y);
                }
                cancellationToken.ThrowIfCancellationRequested();
                var rect = JLVisionOperators.MinAreaRect(pointsF);
                cancellationToken.ThrowIfCancellationRequested();
                center = new VisionPoint2D(rect.Center.X, rect.Center.Y);
                rectangle = new VisionRectangle2D(
                    center.X, center.Y,
                    Math.Max(rect.Size.Width, rect.Size.Height) + regionPadding * 2,
                    Math.Min(rect.Size.Width, rect.Size.Height) + regionPadding * 2,
                    rect.Size.Width < rect.Size.Height ? VisionTransform2D.NormalizeAngleDeg(rect.Angle + 90) : rect.Angle);
            }
            var maximumRadius = 0d;
            for (var index = 0; index < region.Count; index++)
            {
                if ((index & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                var point = region[index];
                maximumRadius = Math.Max(maximumRadius, MeasurementMath.Hypot(point.X - center.X, point.Y - center.Y));
            }
            var boundingRadius = maximumRadius + regionPadding;
            circle = new VisionCircle(center.X, center.Y, boundingRadius);
        }

        var transform = new VisionTransform2D(
            "ReferenceImage", "CurrentImage", "px",
            cos, sin, currentPose.X - (cos * basePose.X + sin * basePose.Y),
            -sin, cos, currentPose.Y - (-sin * basePose.X + cos * basePose.Y),
            0, 0, 1);

        var storedReferenceImage = node.GetString("referenceImage", "");
        var storedReferenceHash = node.GetString("referenceHash", "");
        var storedReferenceRoiVersion = node.GetString("referenceRoiVersion", "");
        var currentRoiVersion = StableRoiVersion(roi);
        var referenceIntegrity = storedReferenceImage.Length == 0 ? "not-configured" : "complete";
        bool? referenceHashVerified = null;
        var referenceHashStatus = storedReferenceImage.Length == 0 ? "not-configured" : "hash-missing";
        if (storedReferenceImage.Length > 0)
        {
            if (node.GetInt("referenceWidth", 0) <= 0 || node.GetInt("referenceHeight", 0) <= 0)
                throw new InvalidOperationException(
                    "roi.transform.partial-reference: the saved reference lacks image dimensions. The previous complete reference is retained; capture the reference again.");
            byte[] referenceBytes;
            try { referenceBytes = Convert.FromBase64String(storedReferenceImage); }
            catch (FormatException ex)
            {
                throw new InvalidOperationException(
                    "roi.transform.partial-reference: the saved reference image bytes are not valid base64; capture the reference again.", ex);
            }
            var computedReferenceHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(referenceBytes)).ToLowerInvariant();
            if (storedReferenceHash.Length == 0)
                referenceIntegrity = "complete-hash-missing";
            else
            {
                referenceHashVerified = string.Equals(computedReferenceHash, storedReferenceHash, StringComparison.OrdinalIgnoreCase);
                if (referenceHashVerified == false)
                    throw new InvalidOperationException(
                        "roi.transform.reference-integrity-failed: the saved reference bytes do not match referenceHash. Capture the reference again before correcting the ROI.");
                referenceIntegrity = "hash-verified";
                referenceHashStatus = "verified";
            }
        }
        bool? referenceRoiVersionMatch = storedReferenceRoiVersion.Length == 0 ? null : storedReferenceRoiVersion == currentRoiVersion;
        var referenceRoiVersionStatus = referenceRoiVersionMatch is null ? "not-configured"
            : referenceRoiVersionMatch == true ? "match" : "mismatch";

        // 图内覆盖率：ROI 可能被位姿整体推出画面，此时几何仍“有效”但没有任何像素可测。
        double? imageCoverage = null;
        var roiPixelCount = 0;
        var poseValid = true;
        var poseValidityReason = "not-checked";
        if (debugImage is not null && !debugImage.Mat.Empty())
        {
            using var coverageMask = transformed.BuildMask(debugImage.Mat.Size(), cancellationToken);
            roiPixelCount = Cv2.CountNonZero(coverageMask);
            var fullArea = transformed.Type switch
            {
                VisionRoiType.Circle => Math.PI * (transformed.Radius ?? 0) * (transformed.Radius ?? 0),
                VisionRoiType.Rectangle => (transformed.Width ?? 0) * (transformed.Height ?? 0),
                VisionRoiType.Polygon => PolygonArea(transformed.Points ?? []),
                _ => double.NaN
            };
            if (double.IsFinite(fullArea) && fullArea > 0) imageCoverage = Math.Min(1d, roiPixelCount / fullArea);
            if (roiPixelCount == 0)
            {
                poseValid = false;
                poseValidityReason = "roi-outside-image";
            }
            else poseValidityReason = imageCoverage is { } coverage && coverage < 0.999 ? "partially-outside-image" : "inside-image";
        }

        var outputs = new Dictionary<string, VisionValue>
        {
            ["roi"] = VisionValue.Roi(transformed),
            ["rectangle"] = VisionValue.Rectangle(rectangle),
            ["circle"] = VisionValue.Circle(circle),
            ["center"] = VisionValue.Point(center),
            ["pose"] = VisionValue.Pose(currentPose),
            ["transform"] = VisionValue.Transform(transform),
            ["poseSource"] = VisionValue.String(poseSource),
            ["poseValid"] = VisionValue.Boolean(poseValid),
            ["poseValidityReason"] = VisionValue.String(poseValidityReason),
            ["poseThetaDeg"] = VisionValue.Double(currentPose.ThetaDeg),
            ["deltaThetaDeg"] = VisionValue.Double(thetaDeg),
            ["anglePeriodDeg"] = VisionValue.Double(anglePeriodDeg),
            ["normalizedAngleDifferenceDeg"] = VisionValue.Double(thetaDeg),
            ["referenceIntegrity"] = VisionValue.String(referenceIntegrity),
            ["referenceHashVerified"] = VisionValue.Boolean(referenceHashVerified == true),
            ["referenceHashStatus"] = VisionValue.String(referenceHashStatus),
            ["roiVersion"] = VisionValue.String(currentRoiVersion),
            ["referenceRoiVersion"] = VisionValue.String(storedReferenceRoiVersion),
            ["referenceRoiVersionMatch"] = VisionValue.Boolean(storedReferenceRoiVersion.Length > 0 && referenceRoiVersionMatch == true),
            ["referenceRoiVersionStatus"] = VisionValue.String(referenceRoiVersionStatus),
            ["roiPixelCount"] = VisionValue.Integer(roiPixelCount),
            ["basePose"] = VisionValue.Pose(basePose)
        };
        if (imageCoverage is { } coverageOut) outputs["imageCoverage"] = VisionValue.Double(coverageOut);
        if (poseQuality is { } qualityOut) outputs["poseQuality"] = VisionValue.Double(qualityOut);
        // 参考 ROI 与修正后 ROI 同时可见：非对称特征落错侧时能直接看出来，而不是只看 Δθ。
        List<VisionOverlay> overlays =
        [
            .. RoiDebugOverlays(roi, "roi-transform-base", "基准 ROI", "#faad14"),
            .. RoiDebugOverlays(transformed, "roi-transform-corrected", "修正后 ROI", "#13c2c2")
        ];
        if (debugImage is not null)
        {
            // A cloned pass-through image gives the run-image viewer the same coordinate space
            // in which both ROIs and the base/current poses are defined.
            outputs["image"] = VisionValue.Image(debugImage.CloneOwned());
            overlays.Add(new VisionOverlay("roi-transform-base-pose", VisionOverlayType.Point,
                Label: "基准位姿", X: basePose.X, Y: basePose.Y, Stroke: "#faad14", StrokeWidth: 3));
            overlays.Add(new VisionOverlay("roi-transform-base-pose-label", VisionOverlayType.Text,
                Label: $"基准 ({basePose.X:0.#}, {basePose.Y:0.#}, {basePose.ThetaDeg:0.#}°)",
                X: basePose.X + 8, Y: basePose.Y - 8, Stroke: "#ffd666"));
            overlays.Add(new VisionOverlay("roi-transform-pose-shift", VisionOverlayType.Line,
                X: basePose.X, Y: basePose.Y, X2: currentPose.X, Y2: currentPose.Y,
                Stroke: "#b37feb", StrokeWidth: 2));
            overlays.Add(new VisionOverlay("roi-transform-current-pose", VisionOverlayType.Point,
                Label: "当前位姿", X: currentPose.X, Y: currentPose.Y, Stroke: "#722ed1", StrokeWidth: 3));
            overlays.Add(new VisionOverlay("roi-transform-current-pose-label", VisionOverlayType.Text,
                Label: $"当前 ({currentPose.X:0.#}, {currentPose.Y:0.#}, {currentPose.ThetaDeg:0.#}°) · Δθ {thetaDeg:0.##}°",
                X: currentPose.X + 8, Y: currentPose.Y + 16, Stroke: "#d3adf7"));
        }

        return ValueTask.FromResult(new NodeExecutorResult(
            outputs,
            new Dictionary<string, object?>
            {
                ["roiType"] = transformed.Type.ToString(),
                ["thetaDeg"] = Math.Round(thetaDeg, 4),
                ["anglePeriodDeg"] = anglePeriodDeg,
                ["normalizedAngleDifferenceDeg"] = Math.Round(thetaDeg, 4),
                ["basePose"] = $"{basePose.X:0.##},{basePose.Y:0.##},{basePose.ThetaDeg:0.##}",
                ["currentPose"] = $"{currentPose.X:0.##},{currentPose.Y:0.##},{currentPose.ThetaDeg:0.##}",
                ["regionCenter"] = $"{center.X:0.##},{center.Y:0.##}",
                ["boundingRadius"] = Math.Round(circle.Radius, 2),
                ["poseValid"] = poseValid,
                ["poseValidityReason"] = poseValidityReason,
                ["imageCoverage"] = imageCoverage,
                ["roiPixelCount"] = roiPixelCount,
                ["referenceIntegrity"] = referenceIntegrity,
                ["referenceHashVerified"] = referenceHashVerified,
                ["referenceHashStatus"] = referenceHashStatus,
                ["roiVersion"] = currentRoiVersion,
                ["referenceRoiVersion"] = storedReferenceRoiVersion,
                ["referenceRoiVersionMatch"] = referenceRoiVersionMatch,
                ["referenceRoiVersionStatus"] = referenceRoiVersionStatus,
                ["debugImageConnected"] = outputs.ContainsKey("image")
            },
            overlays));
    }

    private static IReadOnlyList<VisionOverlay> RoiDebugOverlays(VisionRoi roi, string idPrefix, string label, string stroke)
    {
        switch (roi.Type)
        {
            case VisionRoiType.Circle:
            {
                var x = roi.X ?? 0;
                var y = roi.Y ?? 0;
                var radius = roi.Radius ?? 0;
                return
                [
                    new VisionOverlay($"{idPrefix}-shape", VisionOverlayType.Circle, X: x, Y: y, Radius: radius, Stroke: stroke, StrokeWidth: 2.5),
                    new VisionOverlay($"{idPrefix}-label", VisionOverlayType.Text, Label: label, X: x + radius + 4, Y: y - radius - 4, Stroke: stroke)
                ];
            }
            case VisionRoiType.Polygon:
            {
                var polygonPoints = roi.Points ?? [];
                var points = SampleBrushPoints(polygonPoints, 1024);
                if (points.Length == 0) return [];
                return
                [
                    new VisionOverlay($"{idPrefix}-shape", VisionOverlayType.Polygon, Points: points, Stroke: stroke, StrokeWidth: 2.5),
                    new VisionOverlay($"{idPrefix}-label", VisionOverlayType.Text, Label: label, X: points[0].X, Y: points[0].Y - 8, Stroke: stroke)
                ];
            }
            case VisionRoiType.Brush:
            {
                var overlays = new List<VisionOverlay>();
                foreach (var (brushStroke, index) in (roi.Strokes ?? []).Take(256).Select((item, index) => (item, index)))
                {
                    var points = SampleBrushPoints(brushStroke.Points, 96);
                    if (points.Length == 0) continue;
                    var brushColor = brushStroke.Mode == VisionRoiStrokeMode.Erase ? "#ff4d4f" : stroke;
                    var brushLabel = $"{label} · {(brushStroke.Mode == VisionRoiStrokeMode.Erase ? "擦除" : "添加")}";
                    if (points.Length == 1)
                        overlays.Add(new VisionOverlay($"{idPrefix}-stroke-{index}", VisionOverlayType.Circle,
                            Label: brushLabel, X: points[0].X, Y: points[0].Y, Radius: brushStroke.Width / 2,
                            Stroke: brushColor, StrokeWidth: 2));
                    else
                        overlays.Add(new VisionOverlay($"{idPrefix}-stroke-{index}", VisionOverlayType.Polyline,
                            Label: brushLabel, Points: points, Stroke: brushColor, StrokeWidth: brushStroke.Width));
                }
                return overlays;
            }
            default:
            {
                var x = roi.X ?? 0;
                var y = roi.Y ?? 0;
                var width = roi.Width ?? 0;
                var height = roi.Height ?? 0;
                return
                [
                    new VisionOverlay($"{idPrefix}-shape", VisionOverlayType.Rectangle,
                        X: x, Y: y, Width: width, Height: height, Stroke: stroke, StrokeWidth: 2.5),
                    new VisionOverlay($"{idPrefix}-label", VisionOverlayType.Text, Label: label, X: x, Y: y - 8, Stroke: stroke)
                ];
            }
        }
    }

    private static void ValidateTransformRoi(VisionRoi roi, CancellationToken cancellationToken)
    {
        static bool Finite(params double?[] values) => values.All(value => value.HasValue && double.IsFinite(value.Value));
        static bool Bounded(params double?[] values) => values.All(value => value.HasValue && Math.Abs(value.Value) <= MaxRoiCoordinate);
        cancellationToken.ThrowIfCancellationRequested();
        switch (roi.Type)
        {
            case VisionRoiType.Rectangle:
            {
                var x = roi.X ?? 0;
                var y = roi.Y ?? 0;
                var width = roi.Width ?? 0;
                var height = roi.Height ?? 0;
                if (!Finite(roi.X, roi.Y, roi.Width, roi.Height) || !Bounded(roi.X, roi.Y, roi.Width, roi.Height)
                    || width <= 0 || height <= 0 || !double.IsFinite(x + width) || !double.IsFinite(y + height)
                    || Math.Abs(x + width) > MaxRoiCoordinate || Math.Abs(y + height) > MaxRoiCoordinate)
                    throw new InvalidOperationException($"The rectangle ROI needs positive dimensions and coordinates within ±{MaxRoiCoordinate:0} px.");
                break;
            }
            case VisionRoiType.Circle:
                if (!Finite(roi.X, roi.Y, roi.Radius) || !Bounded(roi.X, roi.Y, roi.Radius) || roi.Radius <= 0)
                    throw new InvalidOperationException($"The circle ROI needs a positive radius and coordinates within ±{MaxRoiCoordinate:0} px.");
                break;
            case VisionRoiType.Polygon:
            {
                var points = roi.Points ?? [];
                if (points.Count > VisionRoiOpenCvExtensions.MaxPolygonPoints)
                    throw new InvalidOperationException($"Polygon ROI exceeds the {VisionRoiOpenCvExtensions.MaxPolygonPoints}-point limit.");
                if (points.Count < 3)
                    throw new InvalidOperationException($"The polygon ROI needs at least three finite points within ±{MaxRoiCoordinate:0} px.");
                var area2 = 0d;
                for (var index = 0; index < points.Count; index++)
                {
                    if ((index & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var point = points[index];
                    if (point is null || !double.IsFinite(point.X) || !double.IsFinite(point.Y)
                        || Math.Abs(point.X) > MaxRoiCoordinate || Math.Abs(point.Y) > MaxRoiCoordinate)
                        throw new InvalidOperationException($"The polygon ROI needs at least three finite points within ±{MaxRoiCoordinate:0} px.");
                    var next = points[(index + 1) % points.Count];
                    if (next is null)
                        throw new InvalidOperationException($"The polygon ROI needs at least three finite points within ±{MaxRoiCoordinate:0} px.");
                    area2 += point.X * next.Y - next.X * point.Y;
                }
                if (!double.IsFinite(area2) || Math.Abs(area2) < 1e-6)
                    throw new InvalidOperationException("The polygon ROI must enclose a finite non-zero area.");
                break;
            }
            case VisionRoiType.Brush:
            {
                var strokes = roi.Strokes ?? [];
                if (strokes.Count is < 1 or > 10_000)
                    throw new InvalidOperationException("The brush ROI needs 1..10000 strokes and at least one add stroke.");
                var totalPoints = 0;
                var hasAddStroke = false;
                for (var strokeIndex = 0; strokeIndex < strokes.Count; strokeIndex++)
                {
                    if ((strokeIndex & 127) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var stroke = strokes[strokeIndex];
                    if (stroke is null)
                        throw new InvalidOperationException("The brush ROI needs 1..10000 strokes and at least one add stroke.");
                    if (stroke.Mode is not (VisionRoiStrokeMode.Add or VisionRoiStrokeMode.Erase)
                        || !double.IsFinite(stroke.Width) || stroke.Width <= 0 || stroke.Width > 1024
                        || stroke.Points is null || stroke.Points.Count == 0)
                        throw new InvalidOperationException($"Brush ROI strokes need a valid mode, finite points within ±{MaxRoiCoordinate:0} px and a width between 0 and 1024 px.");
                    hasAddStroke |= stroke.Mode == VisionRoiStrokeMode.Add;
                    totalPoints = checked(totalPoints + stroke.Points.Count);
                    if (totalPoints > 500_000)
                        throw new InvalidOperationException("The brush ROI may contain at most 500000 points.");
                    for (var pointIndex = 0; pointIndex < stroke.Points.Count; pointIndex++)
                    {
                        if ((pointIndex & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                        var point = stroke.Points[pointIndex];
                        if (point is null || !double.IsFinite(point.X) || !double.IsFinite(point.Y)
                            || Math.Abs(point.X) > MaxRoiCoordinate || Math.Abs(point.Y) > MaxRoiCoordinate)
                            throw new InvalidOperationException($"Brush ROI strokes need a valid mode, finite points within ±{MaxRoiCoordinate:0} px and a width between 0 and 1024 px.");
                    }
                }
                if (!hasAddStroke)
                    throw new InvalidOperationException("The brush ROI needs 1..10000 strokes and at least one add stroke.");
                break;
            }
            default:
                throw new InvalidOperationException($"Unsupported ROI type '{roi.Type}'.");
        }
    }

    private static VisionOverlayPoint[] SampleBrushPoints(IReadOnlyList<VisionRoiPoint> points, int maximum)
    {
        if (points.Count <= maximum) return points.Select(point => new VisionOverlayPoint(point.X, point.Y)).ToArray();
        var stride = (points.Count - 1d) / (maximum - 1);
        return Enumerable.Range(0, maximum)
            .Select(index => points[(int)Math.Round(index * stride)])
            .Select(point => new VisionOverlayPoint(point.X, point.Y))
            .ToArray();
    }

    /// <summary>多边形面积（鞋带公式）：用于估算修正后 ROI 的完整面积，以便给出图内覆盖率。</summary>
    private static double PolygonArea(IReadOnlyList<VisionRoiPoint> points)
    {
        if (points.Count < 3) return 0;
        var sum = 0.0;
        for (var i = 0; i < points.Count; i++)
        {
            var current = points[i];
            var next = points[(i + 1) % points.Count];
            sum += current.X * next.Y - next.X * current.Y;
        }
        return Math.Abs(sum) / 2;
    }

}
