using System.Buffers;
using System.Runtime.InteropServices;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed class ContourMatchXldNode : IVisionNodeExecutor
{
    public string Type => "contour.matchXld";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var samples = node.GetInt("samples", 256);
        if (samples is < 64 or > 2048) throw new InvalidOperationException("contour.matchXld samples must be within 64..2048.");
        var minScore = node.GetDouble("minScore", .7);
        if (!double.IsFinite(minScore) || minScore is < 0 or > 1) throw new InvalidOperationException("contour.matchXld minScore must be within 0..1.");
        var allowRotation = node.GetBool("allowRotation", true);
        var angleStart = node.GetDouble("angleStartDeg", -180);
        var angleEnd = node.GetDouble("angleEndDeg", 180);
        var angleStep = node.GetDouble("angleStepDeg", 360d / samples);
        if (!double.IsFinite(angleStart) || !double.IsFinite(angleEnd) || !double.IsFinite(angleStep)
            || angleStart < -180 || angleEnd > 180 || angleStart > angleEnd || angleStep <= 0 || angleStep > 360)
            throw new InvalidOperationException("contour.matchXld angleStartDeg/angleEndDeg must be ordered within [-180,180] and angleStepDeg must be in (0,360].");
        var scaleMinPercent = node.GetDouble("scaleMinPercent", 0);
        var scaleMaxPercent = node.GetDouble("scaleMaxPercent", 0);
        if (!double.IsFinite(scaleMinPercent) || scaleMinPercent is < 0 or > 1000)
            throw new InvalidOperationException("contour.matchXld scaleMinPercent must be within 0..1000 (0 disables the lower bound).");
        if (!double.IsFinite(scaleMaxPercent) || scaleMaxPercent is < 0 or > 1000)
            throw new InvalidOperationException("contour.matchXld scaleMaxPercent must be within 0..1000 (0 disables the upper bound).");
        if (scaleMinPercent > 0 && scaleMaxPercent > 0 && scaleMinPercent > scaleMaxPercent)
            throw new InvalidOperationException("contour.matchXld scaleMinPercent must not exceed scaleMaxPercent when both bounds are enabled.");
        var coordinateFrame = node.GetString("coordinateFrame", "CurrentImage").Trim();
        if (string.IsNullOrWhiteSpace(coordinateFrame)) coordinateFrame = "CurrentImage";
        var operation = node.GetString("operation", "match").Trim().ToLowerInvariant();
        if (operation is not ("match" or "createmodel"))
            throw new InvalidOperationException("contour.matchXld operation must be match or createModel.");
        var modelVersion = node.GetString("modelVersion", "1.0").Trim();
        if (string.IsNullOrWhiteSpace(modelVersion) || modelVersion.Length > 64)
            throw new InvalidOperationException("contour.matchXld modelVersion must be a non-empty string up to 64 characters.");
        var smoothIterations = node.GetInt("smoothIterations", 0);
        if (smoothIterations is < 0 or > 20)
            throw new InvalidOperationException("contour.matchXld smoothIterations must be within 0..20.");
        var resampleStepPx = node.GetDouble("resampleStepPx", 1);
        if (!double.IsFinite(resampleStepPx) || resampleStepPx is < 0.1 or > 20)
            throw new InvalidOperationException("contour.matchXld resampleStepPx must be finite and within 0.1..20.");
        var polarityMode = node.GetString("polarityMode", "any").Trim().ToLowerInvariant();
        if (polarityMode is not ("any" or "positive" or "negative"))
            throw new InvalidOperationException("contour.matchXld polarityMode must be any, positive, or negative.");
        var partialMatch = node.GetBool("partialMatch", false);
        var inlierTolerance = node.GetDouble("inlierTolerance", 0.1);
        if (!double.IsFinite(inlierTolerance) || inlierTolerance is < 0.001 or > 1)
            throw new InvalidOperationException("contour.matchXld inlierTolerance must be finite and within 0.001..1.");
        var maxOcclusionRatio = node.GetDouble("maxOcclusionRatio", 1);
        if (!double.IsFinite(maxOcclusionRatio) || maxOcclusionRatio is < 0 or > 1)
            throw new InvalidOperationException("contour.matchXld maxOcclusionRatio must be finite and within 0..1.");
        var minSubpixelQuality = node.GetDouble("minSubpixelQuality", 0);
        if (!double.IsFinite(minSubpixelQuality) || minSubpixelQuality is < 0 or > 1)
            throw new InvalidOperationException("contour.matchXld minSubpixelQuality must be finite and within 0..1.");

        using var budget = MatchingBudget.Start(node, cancellationToken);
        var matchToken = budget.Token;

        // 模型创建与运行时匹配分离：operation=createModel 只消费 templateContours 并输出 modelJson；
        // operation=match 可通过 modelJson 输入端口加载已训练模型，无需再次提供 templateContours。
        if (operation == "createmodel")
        {
            var createTemplate = ProfileMath.SelectContour(context, node, closed: true, "templateContours", "templateIndex");
            if (createTemplate.Length < 3)
                return ValueTask.FromResult(EnrichMissing(
                    ToleranceGeometry.Missing(createTemplate.Length, "insufficient-points", nodeType: Type),
                    "insufficient-points", minScore, samples, budget, coordinateFrame, scaleMinPercent, scaleMaxPercent));
            if (!allowRotation) createTemplate = CanonicalizeStart(createTemplate);
            if (!ContourSignature.TryCreate(createTemplate, samples, out var createdSignature, out var createdError,
                    smoothIterations, resampleStepPx))
                return ValueTask.FromResult(EnrichMissing(
                    ToleranceGeometry.Missing(createTemplate.Length, createdError, nodeType: Type),
                    createdError, minScore, samples, budget, coordinateFrame, scaleMinPercent, scaleMaxPercent));
            return ValueTask.FromResult(BuildCreateModelResult(createdSignature, modelVersion, samples, smoothIterations,
                resampleStepPx, polarityMode, minScore, budget, coordinateFrame, scaleMinPercent, scaleMaxPercent));
        }

        var modelJsonInput = context.TryGetValue("modelJson", out var modelJsonValue)
            && modelJsonValue.Value is string modelText && !string.IsNullOrWhiteSpace(modelText)
            ? modelText : null;
        ContourModelDocument? loadedModel = null;
        if (modelJsonInput is not null)
        {
            if (!TryDeserializeModel(modelJsonInput, out loadedModel, out var modelError))
                return ValueTask.FromResult(EnrichMissing(
                    ToleranceGeometry.Missing(0, modelError, nodeType: Type),
                    modelError, minScore, samples, budget, coordinateFrame, scaleMinPercent, scaleMaxPercent));
            if (!string.Equals(loadedModel.Version, modelVersion, StringComparison.Ordinal))
                return ValueTask.FromResult(EnrichMissing(
                    ToleranceGeometry.Missing(0, "model-version-mismatch", nodeType: Type),
                    "model-version-mismatch", minScore, loadedModel.Samples, budget, coordinateFrame, scaleMinPercent, scaleMaxPercent));
        }

        var scene = ProfileMath.SelectContour(context, node, closed: true);
        var template = loadedModel is null
            ? ProfileMath.SelectContour(context, node, closed: true, "templateContours", "templateIndex")
            : [];
        // 顶点数少的多边形（三角形、矩形）同样合法：签名会在等弧长重采样时被加密
        if (scene.Length < 3 || (loadedModel is null && template.Length < 3))
            return ValueTask.FromResult(EnrichMissing(
                ToleranceGeometry.Missing(Math.Min(scene.Length, template.Length), "insufficient-points", nodeType: Type),
                "insufficient-points", minScore, samples, budget, coordinateFrame, scaleMinPercent, scaleMaxPercent));
        var effectiveSamples = loadedModel?.Samples ?? samples;
        var effectiveSmoothIterations = loadedModel?.SmoothIterations ?? smoothIterations;
        var effectiveResampleStepPx = loadedModel?.ResampleStepPx ?? resampleStepPx;
        if (!allowRotation)
        {
            // 禁止旋转时，起点必须由形状本身决定；否则同一条轮廓只要移动首点就会掉分。
            scene = CanonicalizeStart(scene);
            if (loadedModel is null) template = CanonicalizeStart(template);
        }

        if (!ContourSignature.TryCreate(scene, effectiveSamples, out var sceneSignature, out var sceneError,
                effectiveSmoothIterations, effectiveResampleStepPx))
            return ValueTask.FromResult(EnrichMissing(
                ToleranceGeometry.Missing(scene.Length, sceneError, nodeType: Type),
                sceneError, minScore, effectiveSamples, budget, coordinateFrame, scaleMinPercent, scaleMaxPercent));
        ContourSignature templateSignature;
        string modelSource;
        if (loadedModel is not null)
        {
            templateSignature = new ContourSignature(loadedModel.Normalized, loadedModel.Angles,
                new VisionPoint2D(loadedModel.CenterX, loadedModel.CenterY), loadedModel.MeanRadius,
                loadedModel.ContourPointCount, loadedModel.SourcePointCount, loadedModel.ValidPointRatio,
                loadedModel.SubpixelQuality, loadedModel.Polarity);
            modelSource = "loaded";
        }
        else
        {
            if (!ContourSignature.TryCreate(template, effectiveSamples, out templateSignature, out var templateError,
                    effectiveSmoothIterations, effectiveResampleStepPx))
                return ValueTask.FromResult(EnrichMissing(
                    ToleranceGeometry.Missing(template.Length, templateError, nodeType: Type),
                    templateError, minScore, effectiveSamples, budget, coordinateFrame, scaleMinPercent, scaleMaxPercent));
            modelSource = "inline";
        }
        var activeModel = loadedModel ?? CreateModelDocument(modelVersion, effectiveSamples, effectiveSmoothIterations,
            effectiveResampleStepPx, polarityMode, templateSignature, template.Length, templateSignature.ResampledPointCount);
        var polarityMismatch = polarityMode != "any"
            && (sceneSignature.Polarity != polarityMode || templateSignature.Polarity != polarityMode);

        // 半径签名：以质心为原点、按平均半径归一化，天然对平移与缩放不变；
        // 旋转等价于签名循环移位。只搜索配置的角度窗口，避免全圆周期对称造成错误最优角。
        var bestShift = 0; var bestCost = double.MaxValue;
        var firstShift = allowRotation ? (int)Math.Ceiling(angleStart / 360d * effectiveSamples) : 0;
        var lastShift = allowRotation ? (int)Math.Floor(angleEnd / 360d * effectiveSamples) : 0;
        var shiftStep = allowRotation ? Math.Max(1, (int)Math.Round(angleStep / 360d * effectiveSamples)) : 1;
        if (lastShift < firstShift) lastShift = firstShift;
        var searchedShifts = 0;
        var toleranceSquared = inlierTolerance * inlierTolerance;
        try
        {
            for (var shift = firstShift; shift <= lastShift; shift += shiftStep)
            {
                matchToken.ThrowIfCancellationRequested();
                searchedShifts++;
                var normalizedShift = ((shift % effectiveSamples) + effectiveSamples) % effectiveSamples;
                var cost = 0.0;
                for (var i = 0; i < effectiveSamples; i++)
                {
                    var delta = sceneSignature.Normalized[i] - templateSignature.Normalized[(i + normalizedShift) % effectiveSamples];
                    cost += partialMatch ? Math.Min(delta * delta, toleranceSquared) : delta * delta;
                    if (cost >= bestCost) break;
                }
                if (cost < bestCost) { bestCost = cost; bestShift = normalizedShift; }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            var reason = budget.ResolveExceededReason() ?? "timeout";
            return ValueTask.FromResult(BuildBudgetFailure(sceneSignature.Center, effectiveSamples, minScore, reason, budget,
                coordinateFrame, scaleMinPercent, scaleMaxPercent));
        }
        var actualAngleStart = allowRotation ? firstShift * 360d / effectiveSamples : 0;
        var actualAngleEnd = allowRotation ? (firstShift + (searchedShifts - 1) * shiftStep) * 360d / effectiveSamples : 0;
        var actualAngleStep = allowRotation ? shiftStep * 360d / effectiveSamples : 0;
        double totalSquared = 0, inlierSquared = 0;
        var inlierSampleCount = 0;
        for (var i = 0; i < effectiveSamples; i++)
        {
            var delta = sceneSignature.Normalized[i] - templateSignature.Normalized[(i + bestShift) % effectiveSamples];
            totalSquared += delta * delta;
            if (Math.Abs(delta) <= inlierTolerance)
            {
                inlierSampleCount++;
                inlierSquared += delta * delta;
            }
        }
        var rms = Math.Sqrt(totalSquared / effectiveSamples);
        var inlierRms = inlierSampleCount > 0 ? Math.Sqrt(inlierSquared / inlierSampleCount) : 1d;
        var contourCoverage = inlierSampleCount / (double)effectiveSamples;
        var occludedPointRatio = Math.Clamp(1d - contourCoverage, 0, 1);
        var score = partialMatch
            ? Math.Clamp(contourCoverage * (1 - inlierRms), 0, 1)
            : Math.Clamp(1 - rms, 0, 1);
        var failureReason = polarityMismatch
            ? "polarity-mismatch"
            : minSubpixelQuality > 0 && sceneSignature.SubpixelQuality < minSubpixelQuality
                ? "subpixel-quality-below-threshold"
                : score < minScore
                    ? "score-below-threshold"
                    : "none";
        var found = failureReason == "none";
        var scale = templateSignature.MeanRadius > 1e-9 ? sceneSignature.MeanRadius / templateSignature.MeanRadius : 0;
        var scalePercent = scale * 100d;
        if (found && scaleMinPercent > 0 && scalePercent < scaleMinPercent - 1e-9)
        {
            found = false;
            failureReason = "scale-out-of-range";
        }
        if (found && scaleMaxPercent > 0 && scalePercent > scaleMaxPercent + 1e-9)
        {
            found = false;
            failureReason = "scale-out-of-range";
        }
        if (found && maxOcclusionRatio < 1 && occludedPointRatio > maxOcclusionRatio)
        {
            found = false;
            failureReason = "max-occlusion-ratio";
        }
        // 半径签名对旋转不敏感（弧长参数化本身随形状一起转），所以转角要从**切线角差**取：
        // 刚体旋转时每个样本的切线方向都恰好差 θ，圆周均值即可反解出 θ。
        var rotation = 0.0;
        if (allowRotation)
        {
            double sin = 0, cos = 0;
            for (var i = 0; i < effectiveSamples; i++)
            {
                var delta = (sceneSignature.Angles[i] - templateSignature.Angles[(i + bestShift) % effectiveSamples]) * Math.PI / 180;
                sin += Math.Sin(delta); cos += Math.Cos(delta);
            }
            rotation = Math.Atan2(sin, cos) * 180 / Math.PI;
        }
        var modelInfoJson = BuildModelInfoJson(activeModel, modelSource);
        var backendInfo = BuildBackendInfoJson();
        var diagnostics = CoordinateValidation.Diagnostics(Type, ("found", found), ("score", score),
            ("rotationDeg", rotation), ("scale", scale), ("samples", effectiveSamples), ("minScore", minScore),
            ("scaleMinPercent", scaleMinPercent), ("scaleMaxPercent", scaleMaxPercent),
            ("allowRotation", allowRotation), ("angleStartDeg", angleStart), ("angleEndDeg", angleEnd),
            ("angleStepDeg", angleStep), ("searchAngleStartDeg", actualAngleStart),
            ("searchAngleEndDeg", actualAngleEnd), ("searchAngleStepDeg", actualAngleStep),
            ("startNormalized", !allowRotation), ("searchShiftCount", searchedShifts),
            ("operation", operation), ("modelVersion", activeModel.Version), ("modelSource", modelSource),
            ("polarityMode", polarityMode), ("edgePolarity", sceneSignature.Polarity),
            ("contourPointCount", sceneSignature.ResampledPointCount), ("matchedPointCount", inlierSampleCount),
            ("validPointRatio", sceneSignature.ValidPointRatio), ("subpixelQuality", sceneSignature.SubpixelQuality),
            ("contourCoverage", contourCoverage), ("occludedPointRatio", occludedPointRatio),
            ("partialMatch", partialMatch), ("inlierTolerance", inlierTolerance),
            ("timeoutMs", budget.TimeoutMs), ("computeBudgetMs", budget.ComputeBudgetMs),
            ("elapsedMs", budget.ElapsedMs), ("reason", failureReason));
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(found), ["score"] = VisionValue.Double(score),
            ["rotationDeg"] = VisionValue.Double(rotation), ["scale"] = VisionValue.Double(scale),
            ["center"] = VisionValue.Point(sceneSignature.Center), ["sampleCount"] = VisionValue.Integer(effectiveSamples),
            ["contourPointCount"] = VisionValue.Integer(sceneSignature.ResampledPointCount),
            ["matchedPointCount"] = VisionValue.Integer(inlierSampleCount),
            ["validPointRatio"] = VisionValue.Double(sceneSignature.ValidPointRatio),
            ["contourCoverage"] = VisionValue.Double(contourCoverage),
            ["occludedPointRatio"] = VisionValue.Double(occludedPointRatio),
            ["edgePolarity"] = VisionValue.String(sceneSignature.Polarity),
            ["subpixelQuality"] = VisionValue.Double(sceneSignature.SubpixelQuality),
            ["modelVersion"] = VisionValue.String(activeModel.Version),
            ["modelSchema"] = VisionValue.String(activeModel.Schema),
            ["modelBackend"] = VisionValue.String(activeModel.Backend),
            ["modelSource"] = VisionValue.String(modelSource),
            ["modelInfoJson"] = VisionValue.String(modelInfoJson),
            ["backendInfo"] = VisionValue.String(backendInfo),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        var summary = new Dictionary<string, object?>
        {
            ["found"] = found, ["score"] = score, ["reason"] = failureReason,
            ["rotationDeg"] = rotation, ["scale"] = scale,
            ["center"] = sceneSignature.Center, ["rms"] = rms, ["inlierRms"] = inlierRms,
            ["samples"] = effectiveSamples,
            ["contourPointCount"] = sceneSignature.ResampledPointCount,
            ["matchedPointCount"] = inlierSampleCount,
            ["validPointRatio"] = sceneSignature.ValidPointRatio,
            ["contourCoverage"] = contourCoverage,
            ["occludedPointRatio"] = occludedPointRatio,
            ["edgePolarity"] = sceneSignature.Polarity,
            ["subpixelQuality"] = sceneSignature.SubpixelQuality,
            ["modelVersion"] = activeModel.Version, ["modelSchema"] = activeModel.Schema,
            ["modelBackend"] = activeModel.Backend, ["modelSource"] = modelSource,
            ["modelInfoJson"] = modelInfoJson, ["backendInfo"] = backendInfo,
            ["minScore"] = minScore, ["scaleMinPercent"] = scaleMinPercent, ["scaleMaxPercent"] = scaleMaxPercent,
            ["allowRotation"] = allowRotation,
            ["angleStartDeg"] = angleStart, ["angleEndDeg"] = angleEnd, ["angleStepDeg"] = angleStep,
            ["searchAngleStartDeg"] = actualAngleStart, ["searchAngleEndDeg"] = actualAngleEnd,
            ["searchAngleStepDeg"] = actualAngleStep, ["searchShiftCount"] = searchedShifts,
            ["coordinateFrame"] = coordinateFrame,
            ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
        };
        MatchingContract.Apply(outputs, summary, new MatchingContractReport
        {
            NodeType = Type,
            AlgorithmBackend = "managed",
            ScoreSemantics = partialMatch
                ? "contourCoverage * (1 - inlierRms(radius signature difference)) (0..1, higher is better)"
                : "1 - rms(radius signature difference) (0..1, higher is better)",
            AmbiguitySemantics = "not-applicable: single selected scene/template contour pair (0)",
            CandidateCountSemantics = "selected contour pair evaluated (1)",
            InlierCountSemantics = "signature samples within inlierTolerance (contribute to contourCoverage/partial score; legacy RMS score uses all samples)",
            OverlapSemantics = "not-applicable: contour matching has no candidate boxes (0)",
            OcclusionRatioSemantics = "1 - contourCoverage (fraction of signature samples whose radius residual exceeds inlierTolerance); 0 when not found",
            ScoreThreshold = minScore,
            CandidateCount = 1,
            InlierCount = inlierSampleCount,
            OcclusionRatio = found ? occludedPointRatio : 0d,
            FailureReason = failureReason,
            Candidates = [new MatchingCandidateInfo(0, sceneSignature.Center.X, sceneSignature.Center.Y, rotation, scale, score, found, failureReason)],
            CoordinateFrame = coordinateFrame,
            Unit = "px",
            ElapsedMs = budget.ElapsedMs,
            TimeoutMs = budget.TimeoutMs,
            ComputeBudgetMs = budget.ComputeBudgetMs,
            BudgetExceededReason = budget.ResolveExceededReason(),
            Position = sceneSignature.Center,
            Angle = rotation,
            Scale = scale,
            Parameters = new Dictionary<string, object?>
            {
                ["operation"] = operation, ["samples"] = effectiveSamples, ["minScore"] = minScore, ["allowRotation"] = allowRotation,
                ["angleStartDeg"] = angleStart, ["angleEndDeg"] = angleEnd, ["angleStepDeg"] = angleStep,
                ["scaleMinPercent"] = scaleMinPercent, ["scaleMaxPercent"] = scaleMaxPercent,
                ["modelVersion"] = modelVersion, ["modelSource"] = modelSource,
                ["smoothIterations"] = effectiveSmoothIterations, ["resampleStepPx"] = effectiveResampleStepPx,
                ["polarityMode"] = polarityMode, ["partialMatch"] = partialMatch, ["inlierTolerance"] = inlierTolerance,
                ["maxOcclusionRatio"] = maxOcclusionRatio, ["minSubpixelQuality"] = minSubpixelQuality,
                ["coordinateFrame"] = coordinateFrame, ["timeoutMs"] = budget.TimeoutMs,
                ["computeBudgetMs"] = budget.ComputeBudgetMs
            },
            ExtraDiagnostics = new Dictionary<string, object?>
            {
                ["rms"] = rms, ["inlierRms"] = inlierRms, ["searchShiftCount"] = searchedShifts,
                ["searchAngleStartDeg"] = actualAngleStart, ["searchAngleEndDeg"] = actualAngleEnd,
                ["searchAngleStepDeg"] = actualAngleStep,
                ["contourPointCount"] = sceneSignature.ResampledPointCount,
                ["matchedPointCount"] = inlierSampleCount,
                ["validPointRatio"] = sceneSignature.ValidPointRatio,
                ["contourCoverage"] = contourCoverage,
                ["occludedPointRatio"] = occludedPointRatio,
                ["edgePolarity"] = sceneSignature.Polarity,
                ["subpixelQuality"] = sceneSignature.SubpixelQuality,
                ["polarityMismatch"] = polarityMismatch,
                ["partialMatch"] = partialMatch, ["inlierTolerance"] = inlierTolerance,
                ["modelVersion"] = activeModel.Version, ["modelSchema"] = activeModel.Schema,
                ["modelBackend"] = activeModel.Backend, ["modelSource"] = modelSource,
                ["modelFingerprint"] = activeModel.Fingerprint,
                ["backendInfo"] = backendInfo
            },
            OverlayCount = 1,
            Capabilities = BuildCapabilities()
        });
        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary,
            [new("match-centre", VisionOverlayType.Point, X: sceneSignature.Center.X, Y: sceneSignature.Center.Y,
                Label: $"score {score:0.###}")]));
    }

    private const string ContourModelSchema = "contour-xld-model-v1";
    private const string ContourBackendName = "managed";
    private static readonly JsonSerializerOptions ModelJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private NodeExecutorResult BuildCreateModelResult(ContourSignature signature, string modelVersion, int samples,
        int smoothIterations, double resampleStepPx, string polarityMode, double minScore, MatchingBudget budget,
        string coordinateFrame, double scaleMinPercent, double scaleMaxPercent)
    {
        var document = CreateModelDocument(modelVersion, samples, smoothIterations, resampleStepPx, polarityMode,
            signature, signature.SourcePointCount, signature.ResampledPointCount);
        var modelJson = JsonSerializer.Serialize(document, ModelJsonOptions);
        var modelInfoJson = BuildModelInfoJson(document, "created");
        var backendInfo = BuildBackendInfoJson();
        var diagnostics = CoordinateValidation.Diagnostics(Type, ("found", true), ("score", 1d),
            ("operation", "createModel"), ("modelVersion", modelVersion), ("modelSchema", document.Schema),
            ("samples", samples), ("smoothIterations", smoothIterations), ("resampleStepPx", resampleStepPx),
            ("polarityMode", polarityMode), ("edgePolarity", signature.Polarity),
            ("contourPointCount", signature.ResampledPointCount), ("validPointRatio", signature.ValidPointRatio),
            ("subpixelQuality", signature.SubpixelQuality), ("timeoutMs", budget.TimeoutMs),
            ("computeBudgetMs", budget.ComputeBudgetMs), ("elapsedMs", budget.ElapsedMs));
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(true), ["score"] = VisionValue.Double(1d),
            ["rotationDeg"] = VisionValue.Double(0d), ["scale"] = VisionValue.Double(1d),
            ["center"] = VisionValue.Point(signature.Center), ["sampleCount"] = VisionValue.Integer(samples),
            ["contourPointCount"] = VisionValue.Integer(signature.ResampledPointCount),
            ["matchedPointCount"] = VisionValue.Integer(signature.ResampledPointCount),
            ["validPointRatio"] = VisionValue.Double(signature.ValidPointRatio),
            ["contourCoverage"] = VisionValue.Double(1d),
            ["occludedPointRatio"] = VisionValue.Double(0d),
            ["edgePolarity"] = VisionValue.String(signature.Polarity),
            ["subpixelQuality"] = VisionValue.Double(signature.SubpixelQuality),
            ["modelJson"] = VisionValue.String(modelJson),
            ["modelVersion"] = VisionValue.String(modelVersion),
            ["modelSchema"] = VisionValue.String(ContourModelSchema),
            ["modelBackend"] = VisionValue.String(ContourBackendName),
            ["modelSource"] = VisionValue.String("created"),
            ["modelInfoJson"] = VisionValue.String(modelInfoJson),
            ["backendInfo"] = VisionValue.String(backendInfo),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        var summary = new Dictionary<string, object?>
        {
            ["found"] = true, ["score"] = 1d, ["reason"] = "none", ["operation"] = "createModel",
            ["rotationDeg"] = 0d, ["scale"] = 1d, ["center"] = signature.Center, ["samples"] = samples,
            ["contourPointCount"] = signature.ResampledPointCount, ["validPointRatio"] = signature.ValidPointRatio,
            ["subpixelQuality"] = signature.SubpixelQuality, ["edgePolarity"] = signature.Polarity,
            ["modelVersion"] = modelVersion, ["modelSchema"] = ContourModelSchema, ["modelBackend"] = ContourBackendName,
            ["modelSource"] = "created", ["modelInfoJson"] = modelInfoJson, ["backendInfo"] = backendInfo,
            ["minScore"] = minScore, ["scaleMinPercent"] = scaleMinPercent, ["scaleMaxPercent"] = scaleMaxPercent,
            ["coordinateFrame"] = coordinateFrame, ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
        };
        MatchingContract.Apply(outputs, summary, new MatchingContractReport
        {
            NodeType = Type,
            AlgorithmBackend = "managed",
            ScoreSemantics = "model creation operation (score=1 on success)",
            AmbiguitySemantics = "not-applicable: model creation has no match ambiguity (0)",
            CandidateCountSemantics = "model creation evaluates no match candidate (0)",
            InlierCountSemantics = "not-applicable: model creation has no match inliers (0)",
            OverlapSemantics = "not-applicable: model creation has no match boxes (0)",
            OcclusionRatioSemantics = "not-applicable: model creation reports 0 occlusion",
            ScoreThreshold = minScore,
            CandidateCount = 0,
            InlierCount = 0,
            OcclusionRatio = 0,
            FailureReason = "none",
            Candidates = [],
            CoordinateFrame = coordinateFrame,
            Unit = "px",
            ElapsedMs = budget.ElapsedMs,
            TimeoutMs = budget.TimeoutMs,
            ComputeBudgetMs = budget.ComputeBudgetMs,
            BudgetExceededReason = budget.ResolveExceededReason(),
            Parameters = new Dictionary<string, object?>
            {
                ["operation"] = "createModel", ["modelVersion"] = modelVersion, ["samples"] = samples,
                ["smoothIterations"] = smoothIterations, ["resampleStepPx"] = resampleStepPx, ["polarityMode"] = polarityMode,
                ["coordinateFrame"] = coordinateFrame, ["timeoutMs"] = budget.TimeoutMs,
                ["computeBudgetMs"] = budget.ComputeBudgetMs
            },
            ExtraDiagnostics = new Dictionary<string, object?>
            {
                ["operation"] = "createModel", ["modelVersion"] = modelVersion, ["modelSchema"] = ContourModelSchema,
                ["modelFingerprint"] = document.Fingerprint, ["contourPointCount"] = signature.ResampledPointCount,
                ["validPointRatio"] = signature.ValidPointRatio, ["subpixelQuality"] = signature.SubpixelQuality,
                ["edgePolarity"] = signature.Polarity, ["backendInfo"] = backendInfo
            },
            OverlayCount = 0,
            Capabilities = BuildCapabilities()
        });
        return new NodeExecutorResult(outputs, summary, []);
    }

    private static ContourModelDocument CreateModelDocument(string version, int samples, int smoothIterations,
        double resampleStepPx, string polarityMode, ContourSignature signature, int sourcePointCount, int contourPointCount)
        => new()
        {
            Schema = ContourModelSchema,
            Version = version,
            Backend = ContourBackendName,
            Samples = samples,
            SmoothIterations = smoothIterations,
            ResampleStepPx = resampleStepPx,
            PolarityMode = polarityMode,
            Polarity = signature.Polarity,
            SourcePointCount = sourcePointCount,
            ContourPointCount = contourPointCount,
            ValidPointRatio = signature.ValidPointRatio,
            SubpixelQuality = signature.SubpixelQuality,
            MeanRadius = signature.MeanRadius,
            CenterX = signature.Center.X,
            CenterY = signature.Center.Y,
            Normalized = signature.Normalized,
            Angles = signature.Angles,
            Fingerprint = ComputeFingerprint(signature.Normalized, signature.Angles)
        };

    private static bool TryDeserializeModel(string json, out ContourModelDocument model, out string error)
    {
        model = new ContourModelDocument();
        error = string.Empty;
        try
        {
            var parsed = JsonSerializer.Deserialize<ContourModelDocument>(json, ModelJsonOptions);
            if (parsed is null)
            {
                error = "invalid-model-json";
                return false;
            }
            model = parsed;
        }
        catch (JsonException)
        {
            error = "invalid-model-json";
            return false;
        }
        if (!string.Equals(model.Schema, ContourModelSchema, StringComparison.Ordinal))
        {
            error = "unsupported-model-schema";
            return false;
        }
        if (string.IsNullOrWhiteSpace(model.Version) || model.Samples is < 64 or > 2048
            || model.Normalized is null || model.Angles is null
            || model.Normalized.Length != model.Samples || model.Angles.Length != model.Samples
            || model.Normalized.Any(value => !double.IsFinite(value))
            || model.Angles.Any(value => !double.IsFinite(value))
            || !double.IsFinite(model.MeanRadius) || model.MeanRadius <= 1e-9
            || model.SmoothIterations is < 0 or > 20
            || !double.IsFinite(model.ResampleStepPx) || model.ResampleStepPx <= 0
            || string.IsNullOrWhiteSpace(model.Polarity))
        {
            error = "invalid-model-json";
            return false;
        }
        if (string.IsNullOrWhiteSpace(model.Fingerprint))
            model.Fingerprint = ComputeFingerprint(model.Normalized, model.Angles);
        return true;
    }

    private static string ComputeFingerprint(double[] normalized, double[] angles)
    {
        var bytes = new byte[(normalized.Length + angles.Length) * 8];
        var offset = 0;
        foreach (var value in normalized.Concat(angles))
        {
            System.Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(offset, 8), value);
            offset += 8;
        }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static string BuildModelInfoJson(ContourModelDocument model, string source)
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["source"] = source, ["schema"] = model.Schema, ["version"] = model.Version,
            ["backend"] = model.Backend, ["samples"] = model.Samples,
            ["smoothIterations"] = model.SmoothIterations, ["resampleStepPx"] = model.ResampleStepPx,
            ["polarityMode"] = model.PolarityMode, ["polarity"] = model.Polarity,
            ["sourcePointCount"] = model.SourcePointCount, ["contourPointCount"] = model.ContourPointCount,
            ["validPointRatio"] = model.ValidPointRatio, ["subpixelQuality"] = model.SubpixelQuality,
            ["meanRadius"] = model.MeanRadius, ["fingerprint"] = model.Fingerprint
        }, ModelJsonOptions);

    private static string BuildBackendInfoJson()
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["backend"] = ContourBackendName,
            ["algorithm"] = "radius-signature-contour-v1",
            ["version"] = "1.0",
            ["platform"] = "cross-platform-managed",
            ["os"] = RuntimeInformation.OSDescription,
            ["xldAvailable"] = false,
            ["deterministic"] = true,
            ["crossPlatformConsistent"] = true,
            ["benchmarkSuite"] = "ContourMatchCrossPlatformBenchmark",
            ["thresholdProfile"] = "normalized-radius-rms"
        }, ModelJsonOptions);

    private NodeExecutorResult EnrichMissing(NodeExecutorResult result, string fallbackReason, double minScore, int samples,
        MatchingBudget budget, string coordinateFrame, double scaleMinPercent, double scaleMaxPercent)
    {
        var outputs = new Dictionary<string, VisionValue>(result.Outputs);
        var summary = new Dictionary<string, object?>(result.Summary);
        var reason = MatchingContract.TryGetString(summary, "reason");
        if (string.IsNullOrWhiteSpace(reason)) reason = fallbackReason;
        MatchingContract.Apply(outputs, summary, new MatchingContractReport
        {
            NodeType = Type,
            AlgorithmBackend = "managed",
            ScoreSemantics = "1 - rms(radius signature difference) (0..1, higher is better); partialMatch uses coverage * (1 - inlierRms)",
            AmbiguitySemantics = "not-applicable: single selected scene/template contour pair (0)",
            CandidateCountSemantics = "selected contour pair evaluated (0 when signature creation failed)",
            InlierCountSemantics = "signature samples within inlierTolerance (contribute to contourCoverage/partial score; legacy RMS score uses all samples)",
            OverlapSemantics = "not-applicable: contour matching has no candidate boxes (0)",
            OcclusionRatioSemantics = "1 - contourCoverage (fraction of signature samples whose radius residual exceeds inlierTolerance); 0 when not found",
            ScoreThreshold = minScore,
            CandidateCount = 0,
            InlierCount = 0,
            OcclusionRatio = 0,
            FailureReason = reason,
            Candidates = [],
            CoordinateFrame = coordinateFrame,
            Unit = "px",
            ElapsedMs = budget.ElapsedMs,
            TimeoutMs = budget.TimeoutMs,
            ComputeBudgetMs = budget.ComputeBudgetMs,
            BudgetExceededReason = budget.ResolveExceededReason(),
            Parameters = new Dictionary<string, object?>
            {
                ["samples"] = samples, ["minScore"] = minScore,
                ["scaleMinPercent"] = scaleMinPercent, ["scaleMaxPercent"] = scaleMaxPercent,
                ["coordinateFrame"] = coordinateFrame, ["timeoutMs"] = budget.TimeoutMs,
                ["computeBudgetMs"] = budget.ComputeBudgetMs
            },
            OverlayCount = result.Overlays?.Count ?? 0,
            Capabilities = BuildCapabilities()
        });
        return result with { Outputs = outputs, Summary = summary };
    }

    private NodeExecutorResult BuildBudgetFailure(VisionPoint2D center, int samples, double minScore, string reason,
        MatchingBudget budget, string coordinateFrame, double scaleMinPercent, double scaleMaxPercent)
    {
        var diagnostics = CoordinateValidation.Diagnostics(Type, ("found", false), ("score", 0d), ("reason", reason),
            ("timeoutMs", budget.TimeoutMs), ("computeBudgetMs", budget.ComputeBudgetMs), ("elapsedMs", budget.ElapsedMs));
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(false), ["score"] = VisionValue.Double(0),
            ["rotationDeg"] = VisionValue.Double(0), ["scale"] = VisionValue.Double(1),
            ["center"] = VisionValue.Point(center), ["sampleCount"] = VisionValue.Integer(samples),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        var summary = new Dictionary<string, object?>
        {
            ["found"] = false, ["score"] = 0d, ["reason"] = reason, ["rotationDeg"] = 0d, ["scale"] = 1d,
            ["center"] = center, ["samples"] = samples, ["minScore"] = minScore,
            ["scaleMinPercent"] = scaleMinPercent, ["scaleMaxPercent"] = scaleMaxPercent,
            ["coordinateFrame"] = coordinateFrame, ["algorithmBackend"] = "managed",
            ["diagnostics"] = diagnostics, ["timeoutMs"] = budget.TimeoutMs,
            ["computeBudgetMs"] = budget.ComputeBudgetMs, ["elapsedMs"] = budget.ElapsedMs
        };
        MatchingContract.Apply(outputs, summary, new MatchingContractReport
        {
            NodeType = Type,
            AlgorithmBackend = "managed",
            ScoreSemantics = "1 - rms(radius signature difference) (0..1, higher is better); partialMatch uses coverage * (1 - inlierRms)",
            AmbiguitySemantics = "not-applicable: single selected scene/template contour pair (0)",
            CandidateCountSemantics = "selected contour pair evaluated (0 when aborted by budget)",
            InlierCountSemantics = "signature samples within inlierTolerance (contribute to contourCoverage/partial score; legacy RMS score uses all samples)",
            OverlapSemantics = "not-applicable: contour matching has no candidate boxes (0)",
            OcclusionRatioSemantics = "1 - contourCoverage (fraction of signature samples whose radius residual exceeds inlierTolerance); 0 when not found",
            ScoreThreshold = minScore,
            CandidateCount = 0,
            InlierCount = 0,
            OcclusionRatio = 0,
            FailureReason = reason,
            Candidates = [],
            CoordinateFrame = coordinateFrame,
            Unit = "px",
            ElapsedMs = budget.ElapsedMs,
            TimeoutMs = budget.TimeoutMs,
            ComputeBudgetMs = budget.ComputeBudgetMs,
            BudgetExceededReason = reason,
            Parameters = new Dictionary<string, object?>
            {
                ["samples"] = samples, ["minScore"] = minScore,
                ["scaleMinPercent"] = scaleMinPercent, ["scaleMaxPercent"] = scaleMaxPercent,
                ["coordinateFrame"] = coordinateFrame, ["timeoutMs"] = budget.TimeoutMs,
                ["computeBudgetMs"] = budget.ComputeBudgetMs
            },
            OverlayCount = 0,
            Capabilities = BuildCapabilities()
        });
        return new NodeExecutorResult(outputs, summary, []);
    }

    private static Dictionary<string, object?> BuildCapabilities() => new()
    {
        ["roi"] = false, ["mask"] = false, ["angleRange"] = true, ["scaleRange"] = true,
        ["pyramidLevels"] = false, ["minScore"] = true, ["multiCandidate"] = false, ["nms"] = false,
        ["timeout"] = true, ["computeBudget"] = true, ["visualization"] = true,
        ["failureReason"] = true, ["coordinateFrame"] = true,
        ["inlierCount"] = true, ["occlusionRatio"] = true,
        ["modelCreateSeparated"] = true, ["modelVersioning"] = true,
        ["smoothing"] = true, ["resampling"] = true, ["subpixelQuality"] = true,
        ["edgePolarity"] = true, ["partialMatch"] = true, ["occlusion"] = true,
        ["modelInfo"] = true, ["backendInfo"] = true
    };

    private static bool TryCreateSignature(VisionPoint2D[] points, int samples,
        out ContourSignature signature, out string error)
        => ContourSignature.TryCreate(points, samples, out signature, out error);

    /// <summary>
    /// Rotation-disabled matching needs a shape-defined first point. The farthest contour point from
    /// the centroid is stable under start-point changes; ties are broken by the normalized angle so
    /// regular polygons (all corners equal radius) still pick one deterministic corner.
    /// </summary>
    private static VisionPoint2D[] CanonicalizeStart(VisionPoint2D[] points)
    {
        if (points.Length < 3) return points;
        var cx = points.Average(point => point.X);
        var cy = points.Average(point => point.Y);
        var bestIndex = 0;
        var bestRadius = double.NegativeInfinity;
        var bestAngle = double.MaxValue;
        for (var i = 0; i < points.Length; i++)
        {
            var dx = points[i].X - cx; var dy = points[i].Y - cy;
            var radius = MeasurementMath.Hypot(dx, dy);
            var angle = Math.Atan2(dy, dx) * 180 / Math.PI;
            if (angle < 0) angle += 360;
            if (radius > bestRadius + 1e-9 || Math.Abs(radius - bestRadius) <= 1e-9 && angle < bestAngle)
            {
                bestRadius = Math.Max(bestRadius, radius);
                bestAngle = angle;
                bestIndex = i;
            }
        }
        if (bestIndex == 0) return points;
        return [.. points[bestIndex..], .. points[..bestIndex]];
    }
}
