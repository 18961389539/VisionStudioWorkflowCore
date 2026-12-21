using System.Buffers;
using System.Runtime.InteropServices;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 行业件补全批：超像素预分割 + 轮廓匹配。
///
/// 这两个是第十节的 P2 项——不是每台设备都用得上，但缺了就只能整体换工具链：
/// 纹理件没有规则预分割、低对比件没有形状匹配。两者都输出可直接接下游的类型
/// （Region / 数值），不引入新端口类型。
/// </summary>
public sealed class SuperpixelNode : IVisionNodeExecutor
{
    public string Type => "feature.superpixel";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var source = context.RequireImage("image");
        var sourceMat = source.Mat;
        if (sourceMat.Empty()) throw new InvalidOperationException("feature.superpixel requires a non-empty image.");
        if (sourceMat.Depth() != MatType.CV_8U)
            throw new InvalidOperationException("feature.superpixel requires an 8-bit image; convert 16-bit sources with image.depthScale first.");
        if (sourceMat.Channels() is not (1 or 3 or 4))
            throw new InvalidOperationException(
                $"feature.superpixel.unsupportedChannels: SLIC requires 1, 3 or 4 channels, got {sourceMat.Channels()}. Split or merge channels first.");
        var maxPixels = node.GetInt("maxPixels", 20_000_000);
        if (maxPixels is < 1 or > 200_000_000)
            throw new InvalidOperationException("feature.superpixel maxPixels must be within 1..200000000.");
        if ((long)sourceMat.Width * sourceMat.Height > maxPixels)
            throw new InvalidOperationException(
                $"feature.superpixel.pixelBudgetExceeded: image is {sourceMat.Width}x{sourceMat.Height} ({(long)sourceMat.Width * sourceMat.Height} pixels), above maxPixels={maxPixels}.");

        var regionSize = node.GetInt("regionSize", 10);
        if (regionSize is < 2 or > 200) throw new InvalidOperationException("feature.superpixel regionSize must be within 2..200.");
        var ruler = node.GetDouble("ruler", 10);
        if (!double.IsFinite(ruler) || ruler is < 1 or > 100) throw new InvalidOperationException("feature.superpixel ruler must be within 1..100.");
        var iterations = node.GetInt("iterations", 5);
        if (iterations is < 1 or > 20) throw new InvalidOperationException("feature.superpixel iterations must be within 1..20.");
        var enforce = node.GetBool("enforceConnectivity", true);

        var segmentation = SuperpixelAlgorithms.Segment(sourceMat, regionSize, ruler, iterations, enforce);
        using var labels = segmentation.Labels;
        using var boundary = segmentation.Boundary;

        var (components, pixelCount, labelCount, fragmentedLabelCount) = BuildComponentsByLabel(labels, enforce, cancellationToken);
        var region = new VisionRegion(labels.Width, labels.Height, components);
        var minimumSide = Math.Min(labels.Width, labels.Height);
        var degeneratePartition = regionSize * 2 >= minimumSide || (long)regionSize * regionSize * 4 >= (long)labels.Width * labels.Height;

        var boundaryImage = VisionImage.Own(boundary.Clone());
        var labelsImage = VisionImage.Own(labels.Clone());
        return ValueTask.FromResult(NodeOutputContracts.CreateOwnedResult(labelsImage, () =>
        {
            var diagnostics = CoordinateValidation.Diagnostics(Type, ("regionSize", regionSize), ("ruler", ruler),
                ("iterations", iterations), ("enforceConnectivity", enforce), ("count", components.Count),
                ("labelCount", labelCount), ("fragmentedLabelCount", fragmentedLabelCount),
                ("warningCodes", degeneratePartition ? "degeneratePartition" : "none"),
                ("pixelCount", pixelCount), ("width", labels.Width), ("height", labels.Height));
            return new NodeExecutorResult(
                new Dictionary<string, VisionValue>
                {
                    ["region"] = VisionValue.Region(region), ["labels"] = VisionValue.Image(labelsImage),
                    ["boundary"] = VisionValue.Image(boundaryImage),
                    ["count"] = VisionValue.Integer(components.Count),
                    ["labelCount"] = VisionValue.Integer(labelCount),
                    ["fragmentedLabelCount"] = VisionValue.Integer(fragmentedLabelCount),
                    ["meanSize"] = VisionValue.Double(components.Count > 0 ? pixelCount / (double)components.Count : 0),
                    ["diagnostics"] = VisionValue.String(diagnostics)
                },
                new Dictionary<string, object?>
                {
                    ["count"] = components.Count, ["meanSize"] = components.Count > 0 ? pixelCount / (double)components.Count : 0,
                    ["labelCount"] = labelCount, ["fragmentedLabelCount"] = fragmentedLabelCount,
                    ["degeneratePartition"] = degeneratePartition, ["pixelCount"] = pixelCount, ["regionSize"] = regionSize,
                    ["ruler"] = ruler, ["iterations"] = iterations, ["enforceConnectivity"] = enforce,
                    ["width"] = labels.Width, ["height"] = labels.Height,
                    ["algorithmBackend"] = "opencv", ["diagnostics"] = diagnostics
                });
        }, cancellationToken));
    }

    private static (List<VisionRegionComponent> Components, long PixelCount, int LabelCount, int FragmentedLabelCount)
        BuildComponentsByLabel(Mat labels, bool enforceConnectivity, CancellationToken cancellationToken)
    {
        var runsByLabel = new SortedDictionary<int, List<VisionRegionRun>>();
        var width = labels.Width;
        var height = labels.Height;
        if (width <= 0 || height <= 0) return ([], 0, 0, 0);
        long pixelCount = 0;
        var rowBuffer = ArrayPool<int>.Shared.Rent(width);
        var previousRuns = new List<(int Label, int Start, int End, int RunIndex)>();
        var parents = new List<int>();
        int Find(int index) { while (parents[index] != index) { parents[index] = parents[parents[index]]; index = parents[index]; } return index; }
        void Union(int left, int right) { left = Find(left); right = Find(right); if (left != right) parents[right] = left; }
        try
        {
            for (var y = 0; y < height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Marshal.Copy(labels.Ptr(y), rowBuffer, 0, width);
                var currentRuns = new List<(int Label, int Start, int End, int RunIndex)>();
                var runStart = 0;
                var runLabel = rowBuffer[0];
                for (var x = 1; x <= width; x++)
                {
                    var label = x < width ? rowBuffer[x] : int.MinValue;
                    if (label == runLabel) continue;
                    if (!runsByLabel.TryGetValue(runLabel, out var runs)) runsByLabel[runLabel] = runs = [];
                    runs.Add(new VisionRegionRun(y, runStart, x - 1));
                    pixelCount += x - runStart;
                    var runIndex = parents.Count;
                    parents.Add(runIndex);
                    currentRuns.Add((runLabel, runStart, x - 1, runIndex));
                    if (!enforceConnectivity)
                    {
                        foreach (var prior in previousRuns)
                        {
                            if (prior.Label == runLabel && prior.End >= runStart && prior.Start <= x - 1)
                                Union(runIndex, prior.RunIndex);
                        }
                    }
                    runLabel = label;
                    runStart = x;
                }
                previousRuns = currentRuns;
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(rowBuffer);
        }

        var componentRuns = new Dictionary<int, List<VisionRegionRun>>();
        if (enforceConnectivity)
        {
            foreach (var pair in runsByLabel)
            {
                cancellationToken.ThrowIfCancellationRequested();
                componentRuns[componentRuns.Count] = pair.Value;
            }
        }
        else
        {
            // Rebuild grouped runs from the original per-label rows using each run's root.
            var cursor = 0;
            foreach (var pair in runsByLabel)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var run in pair.Value)
                {
                    var root = Find(cursor++);
                    if (!componentRuns.TryGetValue(root, out var runs)) componentRuns[root] = runs = [];
                    runs.Add(run);
                }
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        var components = componentRuns.OrderBy(pair => pair.Key).Select(pair => new VisionRegionComponent(pair.Value)).ToList();
        var connectedCount = components.Count;
        return (components, pixelCount, runsByLabel.Count, Math.Max(0, runsByLabel.Count - connectedCount));
    }
}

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

internal sealed class ContourModelDocument
{
    public string Schema { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Backend { get; set; } = "managed";
    public int Samples { get; set; }
    public int SmoothIterations { get; set; }
    public double ResampleStepPx { get; set; } = 1d;
    public string PolarityMode { get; set; } = "any";
    public string Polarity { get; set; } = "positive";
    public int SourcePointCount { get; set; }
    public int ContourPointCount { get; set; }
    public double ValidPointRatio { get; set; } = 1d;
    public double SubpixelQuality { get; set; } = 1d;
    public double MeanRadius { get; set; }
    public double CenterX { get; set; }
    public double CenterY { get; set; }
    public double[] Normalized { get; set; } = [];
    public double[] Angles { get; set; } = [];
    public string Fingerprint { get; set; } = string.Empty;
}

internal readonly record struct ContourSignature(
    double[] Normalized, double[] Angles, VisionPoint2D Center, double MeanRadius,
    int ResampledPointCount = 0, int SourcePointCount = 0, double ValidPointRatio = 1d,
    double SubpixelQuality = 1d, string Polarity = "positive")
{
    public static bool TryCreate(VisionPoint2D[] points, int samples,
        out ContourSignature signature, out string error,
        int smoothIterations = 0, double resampleStepPx = 1d)
    {
        signature = default;
        error = string.Empty;
        if (points is null || points.Length < 3)
        {
            error = "degenerate-contour: at least three distinct points are required";
            return false;
        }
        if (points.Any(point => !double.IsFinite(point.X) || !double.IsFinite(point.Y)))
        {
            error = "degenerate-contour: coordinates must be finite";
            return false;
        }
        if (!double.IsFinite(resampleStepPx) || resampleStepPx <= 0)
        {
            error = "degenerate-contour: resampleStepPx must be finite and positive";
            return false;
        }
        if (smoothIterations < 0 || smoothIterations > 20)
        {
            error = "degenerate-contour: smoothIterations must be within 0..20";
            return false;
        }
        // 去除重复点并统计有效点比例：参与建模/匹配的原始点中非重复且有限的点占比。
        var filtered = new List<VisionPoint2D>(points.Length);
        var distinct = new HashSet<(long, long)>();
        foreach (var point in points)
        {
            if (!distinct.Add(((long)Math.Round(point.X * 1e9), (long)Math.Round(point.Y * 1e9)))) continue;
            filtered.Add(point);
        }
        var validPointRatio = Math.Clamp(filtered.Count / (double)points.Length, 0, 1);
        if (filtered.Count < 3)
        {
            error = "degenerate-contour: fewer than three distinct points";
            return false;
        }
        var working = filtered.ToArray();
        for (var iteration = 0; iteration < smoothIterations; iteration++)
        {
            var count = working.Length;
            if (count < 3) break;
            var smoothed = new VisionPoint2D[count];
            for (var index = 0; index < count; index++)
            {
                var previous = working[(index - 1 + count) % count];
                var current = working[index];
                var next = working[(index + 1) % count];
                smoothed[index] = new VisionPoint2D(
                    (previous.X + 2d * current.X + next.X) / 4d,
                    (previous.Y + 2d * current.Y + next.Y) / 4d);
            }
            working = smoothed;
        }

        VisionPoint2D[] resampled;
        try { resampled = ProfileMath.Resample(working, closed: true, step: resampleStepPx, budget: 200000); }
        catch (InvalidOperationException ex)
        {
            error = "degenerate-contour: " + ex.Message;
            return false;
        }
        if (resampled.Length < 4)
        {
            error = "degenerate-contour: resampling produced too few points";
            return false;
        }
        // 亚像素轮廓质量：有效点比例 × 轮廓平滑度（等弧长重采样后的平均转角越小越平滑）。
        double turnSum = 0;
        var turnCount = 0;
        for (var index = 0; index < resampled.Length; index++)
        {
            var previous = resampled[(index - 1 + resampled.Length) % resampled.Length];
            var current = resampled[index];
            var next = resampled[(index + 1) % resampled.Length];
            var ax = current.X - previous.X; var ay = current.Y - previous.Y;
            var bx = next.X - current.X; var by = next.Y - current.Y;
            var al = MeasurementMath.Hypot(ax, ay); var bl = MeasurementMath.Hypot(bx, by);
            if (al <= 1e-9 || bl <= 1e-9) continue;
            var dot = Math.Clamp((ax * bx + ay * by) / (al * bl), -1d, 1d);
            turnSum += Math.Acos(dot);
            turnCount++;
        }
        var meanTurn = turnCount > 0 ? turnSum / turnCount : 0d;
        var smoothness = Math.Clamp(1d - meanTurn / Math.PI, 0, 1);
        var subpixelQuality = Math.Clamp(validPointRatio * smoothness, 0, 1);
        double twiceArea = 0;
        for (var index = 0; index < working.Length; index++)
        {
            var current = working[index];
            var next = working[(index + 1) % working.Length];
            twiceArea += current.X * next.Y - next.X * current.Y;
        }
        var polarity = twiceArea >= 0 ? "positive" : "negative";

        // closed resampling excludes the duplicated endpoint; the cyclic last->first edge must
        // remain comparable to the mean edge. A jump indicates broken/non-closed input geometry.
        var path = resampled.Append(resampled[0]).ToArray();
        var cumulative = new double[path.Length];
        for (var i = 1; i < path.Length; i++)
            cumulative[i] = cumulative[i - 1] + MeasurementMath.Hypot(path[i].X - path[i - 1].X, path[i].Y - path[i - 1].Y);
        var length = cumulative[^1];
        if (!double.IsFinite(length) || length < 1e-6)
        {
            error = "degenerate-contour: perimeter is zero or non-finite";
            return false;
        }
        var meanEdge = length / resampled.Length;
        var closingEdge = MeasurementMath.Hypot(resampled[^1].X - resampled[0].X, resampled[^1].Y - resampled[0].Y);
        if (closingEdge > Math.Max(1e-6, meanEdge * 4))
        {
            error = "degenerate-contour: resampled contour is not continuous at the closing edge";
            return false;
        }

        var centerX = resampled.Average(p => p.X); var centerY = resampled.Average(p => p.Y);
        var radii = new double[samples];
        var xs = new double[samples]; var ys = new double[samples];
        var segment = 1;
        for (var i = 0; i < samples; i++)
        {
            var target = length * i / samples;
            while (segment < path.Length - 1 && cumulative[segment] < target) segment++;
            var span = cumulative[segment] - cumulative[segment - 1];
            var fraction = span > 1e-12 ? (target - cumulative[segment - 1]) / span : 0;
            var x = path[segment - 1].X + fraction * (path[segment].X - path[segment - 1].X);
            var y = path[segment - 1].Y + fraction * (path[segment].Y - path[segment - 1].Y);
            radii[i] = MeasurementMath.Hypot(x - centerX, y - centerY);
            xs[i] = x; ys[i] = y;
        }
        var mean = radii.Average();
        if (!double.IsFinite(mean) || mean < 1e-9)
        {
            error = "degenerate-contour: non-zero extent is required";
            return false;
        }
        var angles = new double[samples];
        for (var i = 0; i < samples; i++)
        {
            var prev = (i - 1 + samples) % samples; var next = (i + 1) % samples;
            angles[i] = Math.Atan2(ys[next] - ys[prev], xs[next] - xs[prev]) * 180 / Math.PI;
        }
        signature = new ContourSignature(radii.Select(r => r / mean).ToArray(), angles,
            new VisionPoint2D(centerX, centerY), mean,
            resampled.Length, points.Length, validPointRatio, subpixelQuality, polarity);
        return true;
    }
}
