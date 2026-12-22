using JLVisionLib;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Algorithms;

internal static partial class JLVisionMatching
{
    // 2026-11-12 从单文件 JLVisionMatching.cs（2809 行）按域拆出，纯移动、未改方法体。
    // 本文件只保留入口与编排（Execute）；其余按域在同名 partial 里：
    //   Types 类型与常量 / Training + TrainingFusion 训练 / Search 搜索 /
    //   Model 序列化与训练指纹 / Roi 掩码与软忽略 / Scoring 打分与算子包装 /
    //   Parameters 参数解析 / Orchestration 搜索预处理、候选收集、score map。
    public static NodeExecutorResult Execute(NodeExecutionContext context, NodeDefinition node, bool shape, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var source = context.RequireImage("image");
        if (source.Mat.Empty()) throw new InvalidOperationException("Matching requires a non-empty scene image.");
        using var scene = JLVisionImages.FromMat(source.Mat);
        using var channels = scene.CountChannels();
        using var gray = channels.I == 1 ? scene.CopyImage() : scene.Rgb1ToGray();
        Mat? fileImage = null;
        Mat? savedModelPlaceholder = null;
        JlImage? searchScene = null;
        JlImage? ignoreReducedScene = null;
        JlImage? softIgnoreScene = null;
        Mat? edgeSceneMat = null;
        Mat? edgeTemplateMat = null;
        JlImage? edgeSceneImage = null;
        JlImage? edgeTemplateImage = null;
        Mat? shapeQualityGray = null;
        try
        {
            var fromPort = context.TryGetValue("template", out _);
            var legacyMode = shape && node.GetString("modelMode", string.Empty).Equals("legacy", StringComparison.OrdinalIgnoreCase);
            var savedModel = shape && !legacyMode ? node.GetString("trainedModelData", string.Empty).Trim() : string.Empty;
            // P0：modelAssetId 优先于内联模型。资产缺失/哈希不符必须失败——静默退回内联等于偷偷换模型。
            var modelSource = savedModel.Length > 0 ? "workflow-asset" : string.Empty;
            var assetDisabledFallback = false;
            if (shape && !legacyMode)
            {
                var assetId = node.GetString("modelAssetId", string.Empty).Trim();
                if (assetId.Length > 0)
                {
                    var assetVersion = node.GetInt("modelAssetVersion", 0);
                    if (assetVersion < 0)
                        throw new InvalidOperationException($"Shape node '{node.Id}' modelAssetVersion must be >= 0 (0 means the asset's latest version).");
                    var assetSource = context.ModelAssets
                        ?? throw new InvalidOperationException(
                            $"Shape node '{node.Id}' references model asset '{assetId}', but this host did not provide a model asset source. " +
                            "Run the node through a host that registers IModelAssetSource, or clear modelAssetId to use the inline trained model.");
                    if (!assetSource.IsEnabled)
                    {
                        // 运维回滚开关：显式关闭时用内联模型并标注，不当作"资产缺失"。
                        if (savedModel.Length == 0)
                            throw new InvalidOperationException(
                                $"Shape node '{node.Id}' has modelAssets disabled (ModelAssets:Enabled=false) and no inline trained model. " +
                                "Enable model assets or restore an inline model before running.");
                        modelSource = "inline-fallback";
                        assetDisabledFallback = true;
                    }
                    else
                    {
                    var assetBytes = assetSource.TryRead(assetId, assetVersion)
                        ?? throw new InvalidOperationException(
                            $"Shape node '{node.Id}' references model asset '{assetId}' v{(assetVersion == 0 ? "latest" : assetVersion.ToString())}, " +
                            "which does not exist or was deleted. Repoint the node or restore the asset.");
                    if (assetBytes.Length == 0)
                        throw new InvalidOperationException($"Shape node '{node.Id}' model asset '{assetId}' contains no model bytes.");
                    if (assetBytes.Length > 16 * 1024 * 1024)
                        throw new InvalidOperationException($"Shape node '{node.Id}' model asset '{assetId}' is {assetBytes.Length} bytes, above the 16 MB limit.");
                    var assetSha = Convert.ToHexString(SHA256.HashData(assetBytes));
                    var expectedSha = node.GetString("modelAssetSha256", string.Empty).Trim();
                    if (expectedSha.Length > 0 && !string.Equals(expectedSha, assetSha, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException(
                            $"Shape node '{node.Id}' model asset '{assetId}' hash mismatch: pinned {expectedSha}, loaded {assetSha}. " +
                            "The asset bytes changed; repin the node or restore the expected version.");
                    savedModel = Convert.ToBase64String(assetBytes);
                    modelSource = "model-asset";
                    }
                }
            }
            if (shape && node.GetBool("searchPreviewOnly", false))
                return new NodeExecutorResult(
                    new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(source.CloneOwned()), ["found"] = VisionValue.Boolean(false), ["score"] = VisionValue.Double(0), ["scale"] = VisionValue.Double(1), ["count"] = VisionValue.Integer(0) },
                    new Dictionary<string, object?> { ["searchPreviewReady"] = true, ["sceneWidth"] = source.Width, ["sceneHeight"] = source.Height }, []);
            if (shape && node.GetBool("trainingMode", false))
                return TrainShape(context, node, source, fromPort, token);
            if (shape && savedModel.Length == 0 && node.GetString("modelMode", "legacy").Equals("trained", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("This shape node requires a trained model. Select a training image and train the model before running.");

            var modelSet = shape ? DeserializeShapeModelSet(savedModel) : null;
            if (shape && savedModel.Length > 0)
            {
                // A legacy model set is a JSON envelope, not one base64 native model. Parse it
                // before the single-model base64/hash gate and hash its canonical representation
                // (including every sample's geometry) so tampering still fails closed.
                byte[] modelBytes;
                if (modelSet is not null)
                    modelBytes = JsonSerializer.SerializeToUtf8Bytes(modelSet);
                else
                {
                    try { modelBytes = Convert.FromBase64String(savedModel); }
                    catch (FormatException ex) { throw new InvalidOperationException("Shape trainedModelData is not valid base64; retrain the model.", ex); }
                }
                if (modelBytes.Length == 0 || modelBytes.Length > 16 * 1024 * 1024)
                    throw new InvalidOperationException("Shape trainedModelData must decode to 1..16 MB of model bytes.");
                var expectedModelHash = node.GetString("trainedModelHash", string.Empty).Trim();
                if (expectedModelHash.Length > 0)
                {
                    var actualModelHash = Convert.ToHexString(SHA256.HashData(modelBytes));
                    if (!string.Equals(expectedModelHash, actualModelHash, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException(
                            $"Shape trained model hash mismatch: pinned {expectedModelHash}, loaded {actualModelHash}. Retrain or restore the expected model bytes.");
                }
                var trainingConfig = ShapeTrainingConfig(node);
                var savedConfig = node.GetString("trainedModelConfig", string.Empty);
                if (!string.Equals(trainingConfig, savedConfig, StringComparison.Ordinal) && !IsCompatibleLegacyShapeConfig(node, savedConfig))
                    throw new InvalidOperationException("Shape model training parameters changed. Train the model again before matching.");
            }
            Mat templateBuffer;
            var templateCacheIdentity = fromPort ? "input-port" : "file";
            if (shape && savedModel.Length > 0) templateBuffer = savedModelPlaceholder = new Mat(1, 1, MatType.CV_8UC1); // geometry metadata is restored below
            else if (fromPort) templateBuffer = context.RequireImage("template").Mat;
            else if (!string.IsNullOrWhiteSpace(node.GetString("templateAssetId", string.Empty)))
            {
                var templateAssetId = node.GetString("templateAssetId", string.Empty).Trim();
                var templateAssetVersion = node.GetInt("templateAssetVersion", 0);
                if (templateAssetVersion < 0)
                    throw new InvalidOperationException($"Match node '{node.Id}' templateAssetVersion must be >= 0 (0 means latest).");
                var assetSource = context.ModelAssets
                    ?? throw new InvalidOperationException($"Match node '{node.Id}' references template asset '{templateAssetId}', but the host did not provide an asset source.");
                var bytes = assetSource.TryReadTemplate(templateAssetId, templateAssetVersion)
                    ?? throw new InvalidOperationException($"Match node '{node.Id}' references template asset '{templateAssetId}' v{(templateAssetVersion == 0 ? "latest" : templateAssetVersion.ToString())}, which does not exist or is not a template image.");
                fileImage = Cv2.ImDecode(bytes, ImreadModes.Grayscale);
                if (fileImage.Empty())
                {
                    fileImage.Dispose();
                    throw new InvalidOperationException($"Match node '{node.Id}' template asset '{templateAssetId}' ({bytes.Length} bytes) could not be decoded as an image.");
                }
                templateBuffer = fileImage;
                templateCacheIdentity = $"asset:{templateAssetId}:v{templateAssetVersion}";
            }
            else
            {
                var path = node.GetString("templatePath", string.Empty).Trim();
                if (path.Length == 0) throw new InvalidOperationException("Matching requires a connected template or templatePath.");
                fileImage = Cv2.ImRead(Path.GetFullPath(path), ImreadModes.Grayscale); templateBuffer = fileImage;
                templateCacheIdentity = "file:" + Path.GetFullPath(path);
                if (fileImage.Empty()) throw new InvalidOperationException($"Template image '{Path.GetFullPath(path)}' could not be loaded.");
            }
            if (templateBuffer.Empty()) throw new InvalidOperationException("Matching requires a non-empty template image.");
            if (shape && savedModel.Length == 0 && (templateBuffer.Width > source.Width || templateBuffer.Height > source.Height)) throw new InvalidOperationException("Template is larger than the scene image.");
            using var templateColor = JLVisionImages.FromMat(templateBuffer);
            using var templateChannels = templateColor.CountChannels();
            using var template = templateChannels.I == 1 ? templateColor.CopyImage() : templateColor.Rgb1ToGray();
            var p = ParseMatchParameters(context, node, shape, savedModel.Length > 0, templateBuffer);
            var matchingGray = gray;
            var matchingTemplate = template;
            var matchingTemplateBuffer = templateBuffer;
            if (!shape && p.TemplateMode == "edge")
            {
                using var sceneGrayMat = JLVisionImages.ToMat(gray);
                edgeSceneMat = new Mat();
                JLVisionOperators.Canny(sceneGrayMat, edgeSceneMat, p.EdgeLowThreshold, p.EdgeHighThreshold);
                edgeTemplateMat = new Mat();
                JLVisionOperators.Canny(templateBuffer, edgeTemplateMat, p.EdgeLowThreshold, p.EdgeHighThreshold);
                edgeSceneImage = JLVisionImages.FromMat(edgeSceneMat);
                edgeTemplateImage = JLVisionImages.FromMat(edgeTemplateMat);
                matchingGray = edgeSceneImage;
                matchingTemplate = edgeTemplateImage;
                matchingTemplateBuffer = edgeTemplateMat;
            }
            var templateRoiForStats = !shape
                ? (context.TryGetValue("templateRoi", out var templateRoiInput)
                    ? templateRoiInput.Require<VisionRoi>("templateRoi")
                    : node.GetRoi("templateRoi"))
                : null;
            var templateVariance = 0d;
            var validMaskRatio = 1d;
            var templateValidPixels = 0;
            if (!shape)
            {
                var stats = TemplateMaskStatistics(matchingTemplateBuffer, templateRoiForStats, token);
                templateVariance = stats.Variance;
                validMaskRatio = stats.ValidMaskRatio;
                templateValidPixels = stats.ValidPixels;
            }
            using var contrastSceneImage = p.ContrastEnabled ? JLVisionImages.ToMat(gray) : null;
            var contrastMap = p.ContrastEnabled ? GradientContrastMap.Build(contrastSceneImage!) : null;
            var templateSource = shape && savedModel.Length > 0 ? "trained-model" : fromPort ? "input-port" : templateCacheIdentity.StartsWith("asset:", StringComparison.Ordinal) ? "asset" : "file";
            var (outputs, summary) = BuildInitialOutputs(p, shape, savedModel.Length > 0, templateSource);
            summary["templateSource"] = templateSource;
            summary["templatePriority"] = "input-port>templateAssetId>templatePath";
            summary["templateCacheIdentity"] = templateCacheIdentity;
            var degenerateTemplate = !shape && templateVariance <= 1e-9;
            var belowMinTexture = !shape && p.MinTemplateVariance > 0 && templateVariance < p.MinTemplateVariance;
            if (!shape)
            {
                outputs["scoringMode"] = VisionValue.String(p.ScoringMode);
                outputs["scoreRangeMin"] = VisionValue.Double(0);
                outputs["scoreRangeMax"] = VisionValue.Double(1);
                outputs["scoreDirection"] = VisionValue.String("higher-is-better");
                outputs["subpixelMethod"] = VisionValue.String(p.Subpixel ? "jlvision-find_ncc_model" : "none");
                outputs["templateVariance"] = VisionValue.Double(templateVariance);
                outputs["validMaskRatio"] = VisionValue.Double(validMaskRatio);
                summary["templateVariance"] = templateVariance;
                summary["validMaskRatio"] = validMaskRatio;
                summary["templateValidPixels"] = templateValidPixels;
                summary["templateMode"] = p.TemplateMode;
                summary["degenerateTemplate"] = degenerateTemplate;
            }
            if (!shape && p.LowTexturePolicy == "error" && (degenerateTemplate || belowMinTexture))
            {
                throw new InvalidOperationException(degenerateTemplate
                    ? $"Template variance is zero inside the valid mask (validMaskRatio={validMaskRatio:0.###}); normalized correlation scoring is degenerate for solid-color templates. Set lowTexturePolicy=downgrade or allow, or supply a textured template/mask."
                    : $"Template variance {templateVariance:0.###} is below minTemplateVariance {p.MinTemplateVariance:0.###} (validMaskRatio={validMaskRatio:0.###}).");
            }
            var texturePenalty = 1d;
            if (!shape && !degenerateTemplate && belowMinTexture && p.LowTexturePolicy == "downgrade")
                texturePenalty = Math.Clamp(templateVariance / p.MinTemplateVariance, 0, 1);
            summary["texturePenaltyFactor"] = texturePenalty;
            var overlays = new List<VisionOverlay>();
            var detections = new List<VisionDetection>();
            if (p.ContrastEnabled && modelSet is { Models.Length: > 0 })
                throw new InvalidOperationException("Runtime contrast checks require one fused native shape model; retrain this legacy model set as a composite model first.");
            if (p.ClutterEnabled && modelSet is { Models.Length: > 0 })
                throw new InvalidOperationException("Clutter scoring requires one fused native shape model; retrain this legacy model set as a composite model first.");
            var prepared = PrepareSearchScene(node, p, shape, savedModel.Length > 0, modelSet, matchingTemplateBuffer, matchingGray, source, outputs, summary, overlays, token);
            if (prepared.EarlyResult is { } emptyRegion) return emptyRegion;
            searchScene = prepared.SearchScene;
            ignoreReducedScene = prepared.IgnoreReducedScene;
            softIgnoreScene = prepared.SoftIgnoreScene;
            var matchingScene = prepared.MatchingScene;
            var collected = CollectCandidates(context, node, p, shape, savedModel, modelSource, assetDisabledFallback, modelSet,
                matchingTemplate, matchingTemplateBuffer, matchingScene, source, prepared.SearchMatchLimit, prepared.TemplateBox, prepared.OriginX, prepared.OriginY,
                texturePenalty, outputs, summary, overlays, token);
            if (collected.EarlyResult is { } contourless) return contourless;
            var matchedCandidates = collected.Candidates;
            if (!shape && degenerateTemplate && p.LowTexturePolicy == "downgrade")
            {
                summary["degenerateResponseCount"] = Math.Max(1, matchedCandidates.Count);
                summary["degenerateTemplateAction"] = "rejected";
                summary["reason"] = "template-variance-zero";
                matchedCandidates.Clear();
            }
            else if (!shape && degenerateTemplate)
                summary["degenerateTemplateAction"] = "allowed";
            var nmsAccepted = new List<(VisionRectangle2D Box, double Cx, double Cy, double AngleDeg)>();
            var nmsSuppressedCount = 0;
            var nmsSoftDecayedCount = 0;
            var suppressed = new List<Dictionary<string, object?>>();
            var acceptedCandidates = new List<Dictionary<string, object?>>();
            var hardIgnoredCount = 0;
            var softIgnoredCount = 0;
            var softWeightSum = 0d;
            var softWeightMin = 1d;
            // maxOverlap 控制原生搜索阶段能否返回重叠候选；后置去重针对“同一目标的重复命中”，
            // 沿用更严的 0.3 并单独暴露，避免把相邻角度/尺度的重复命中当成两个目标。
            var duplicateOverlap = Math.Clamp(node.GetDouble("duplicateOverlap", .3), 0, 1);
            IEnumerable<ShapeMatchCandidate> rankedCandidates = shape
                ? matchedCandidates
                    .OrderByDescending(candidate => CandidateScore(candidate, p.ScoreUsingClutter))
                    .ThenBy(candidate => Math.Abs(VisionTransform2D.NormalizeAngleDeg(candidate.Angle * 180 / Math.PI)))
                    .ThenBy(candidate => Math.Abs(candidate.Scale - 1d))
                    .ThenBy(candidate => candidate.X).ThenBy(candidate => candidate.Y)
                    .ThenBy(candidate => candidate.Index)
                : matchedCandidates.OrderByDescending(candidate => CandidateScore(candidate, p.ScoreUsingClutter));
            if (!shape)
            {
                rankedCandidates = p.NmsSortKey switch
                {
                    "scorethenabsangle" => matchedCandidates
                        .OrderByDescending(candidate => CandidateScore(candidate, p.ScoreUsingClutter))
                        .ThenBy(candidate => Math.Abs(VisionTransform2D.NormalizeAngleDeg(candidate.Angle * 180 / Math.PI)))
                        .ThenBy(candidate => candidate.X).ThenBy(candidate => candidate.Y).ThenBy(candidate => candidate.Index),
                    "scorethenscale" => matchedCandidates
                        .OrderByDescending(candidate => CandidateScore(candidate, p.ScoreUsingClutter))
                        .ThenBy(candidate => Math.Abs(candidate.Scale - 1d))
                        .ThenBy(candidate => candidate.X).ThenBy(candidate => candidate.Y).ThenBy(candidate => candidate.Index),
                    _ => matchedCandidates
                        .OrderByDescending(candidate => CandidateScore(candidate, p.ScoreUsingClutter))
                        .ThenBy(candidate => candidate.Index)
                };
            }
            var searchRoi = p.SearchRoi;
            var ignoreRoi = p.IgnoreRoi;
            var shapeQualityReference = shape ? collected.QualityReference : null;
            ShapeSceneQualityContext? shapeQualityContext = null;
            if (shape && shapeQualityReference is { Points.Length: > 0 })
            {
                shapeQualityGray = JLVisionImages.ToMat(gray);
                shapeQualityContext = BuildShapeSceneQualityContext(shapeQualityGray, p.MinContrast, token);
            }
            ShapeQualityMetrics bestShapeQuality = default;
            var hasBestShapeQuality = false;
            ShapeMatchCandidate? bestCandidate = null;
            var bestSceneX = 0d;
            var bestSceneY = 0d;
            var bestLeft = 0d;
            var bestTop = 0d;
            var bestWidth = 0d;
            var bestHeight = 0d;
            foreach (var candidate in rankedCandidates)
            {
                token.ThrowIfCancellationRequested();
                var x = candidate.X + prepared.SearchOffsetX; var y = candidate.Y + prepared.SearchOffsetY;
                var radians = candidate.Angle; var scale = candidate.Scale; var nativeScore = candidate.Score;
                var score = CandidateScore(candidate, p.ScoreUsingClutter);
                if (!shape && ignoreRoi is not null && p.IgnoreMode == "soft")
                {
                    var softW = SampleIgnoreWeight(ignoreRoi, x, y, p.IgnoreSoftWeight, p.IgnoreFeatherPx);
                    if (softW < 1d - 1e-9)
                    {
                        softIgnoredCount++;
                        softWeightSum += softW;
                        softWeightMin = Math.Min(softWeightMin, softW);
                    }
                    score *= softW;
                    if (score < p.MinScore) continue;
                }
                var poseOffsetX = shape && savedModel.Length > 0 ? node.GetDouble("trainedPoseOffsetX", 0) : 0;
                var poseOffsetY = shape && savedModel.Length > 0 ? node.GetDouble("trainedPoseOffsetY", 0) : 0;
                if (poseOffsetX != 0 || poseOffsetY != 0)
                {
                    var correctionCos = Math.Cos(radians); var correctionSin = Math.Sin(radians);
                    x -= correctionCos * candidate.ScaleX * poseOffsetX + correctionSin * candidate.ScaleY * poseOffsetY;
                    y -= -correctionSin * candidate.ScaleX * poseOffsetX + correctionCos * candidate.ScaleY * poseOffsetY;
                }
                var candidateBox = new Rect(0, 0, candidate.Width, candidate.Height);
                // Some native builds return poses outside the requested angular window. Keep the
                // runtime contract exact even when the matcher supplies such a candidate.
                if ((!shape || savedModel.Length > 0) && (radians < p.SearchStart - 1e-9 || radians > p.SearchEnd + 1e-9)) continue;
                if (shape && savedModel.Length > 0 && (candidate.ScaleX < p.SearchScaleXMin - 1e-9 || candidate.ScaleX > p.SearchScaleXMax + 1e-9
                    || candidate.ScaleY < p.SearchScaleYMin - 1e-9 || candidate.ScaleY > p.SearchScaleYMax + 1e-9)) continue;
                if (searchRoi is not null && !Contains(searchRoi, x, y)) continue;
                if (!shape && ignoreRoi is not null && p.IgnoreMode == "hard" && Contains(ignoreRoi, x, y))
                {
                    hardIgnoredCount++;
                    suppressed.Add(new Dictionary<string, object?> { ["candidateIndex"] = candidate.Index, ["x"] = x, ["y"] = y, ["angleDeg"] = radians * 180 / Math.PI, ["scale"] = scale, ["score"] = score, ["reason"] = "hard-ignore-roi" });
                    continue;
                }
                double? contrast = null;
                double? contrastFraction = null;
                if (p.ContrastEnabled)
                {
                    var reference = candidate.ContrastReference
                        ?? throw new InvalidOperationException("The shape model has no contrast reference points.");
                    contrast = MeasureCandidateContrast(contrastMap!, reference,
                        candidate.X + prepared.SearchOffsetX, candidate.Y + prepared.SearchOffsetY, radians, candidate.ScaleX, candidate.ScaleY);
                    if (contrast.Value < p.RuntimeContrastThreshold) continue;
                    if (p.ContrastFractionThreshold > 0)
                    {
                        contrastFraction = Math.Clamp(contrast.Value / reference.TrainingMeanContrast, 0, 1);
                        if (contrastFraction.Value < p.ContrastFractionThreshold) continue;
                    }
                }
                // Soft-NMS must see candidates below the final gate so decay can drop them;
                // hard NMS / shape keep the early reject for speed.
                if (score < p.MinScore && (shape || p.NmsMode != "soft")) continue;
                var cos = Math.Cos(radians); var sin = Math.Sin(radians);
                var corners = new[] { (candidateBox.Left, candidateBox.Top), (candidateBox.Right - 1, candidateBox.Top), (candidateBox.Right - 1, candidateBox.Bottom - 1), (candidateBox.Left, candidateBox.Bottom - 1) }
                    .Select(pt => new VisionPoint2D(x + cos * candidate.ScaleX * (pt.Item1 - candidate.OriginX) + sin * candidate.ScaleY * (pt.Item2 - candidate.OriginY),
                        y - sin * candidate.ScaleX * (pt.Item1 - candidate.OriginX) + cos * candidate.ScaleY * (pt.Item2 - candidate.OriginY))).ToArray();
                var left = corners.Min(pt => pt.X); var top = corners.Min(pt => pt.Y); var width = corners.Max(pt => pt.X) - left + 1; var height = corners.Max(pt => pt.Y) - top + 1;
                if (shape && candidateBox.Width * candidateBox.Height * candidate.ScaleX * candidate.ScaleY < p.MinArea) continue;
                ShapeQualityMetrics? candidateQuality = null;
                if (shape && shapeQualityContext is not null && shapeQualityReference is not null)
                {
                    var nativePoseX = candidate.X + prepared.SearchOffsetX;
                    var nativePoseY = candidate.Y + prepared.SearchOffsetY;
                    var metrics = EvaluateShapeQuality(shapeQualityContext, shapeQualityReference, nativePoseX, nativePoseY,
                        radians, candidate.ScaleX, candidate.ScaleY, p.QualityTolerancePx, p.MinContrast, p.PolarityMode, token);
                    if (p.MaxOcclusionRatio < 1 && metrics.OccludedPointRatio > p.MaxOcclusionRatio)
                    {
                        suppressed.Add(new Dictionary<string, object?> { ["candidateIndex"] = candidate.Index, ["x"] = x, ["y"] = y, ["angleDeg"] = radians * 180 / Math.PI, ["scale"] = scale, ["score"] = score, ["occludedPointRatio"] = metrics.OccludedPointRatio, ["reason"] = "max-occlusion-ratio" });
                        continue;
                    }
                    candidateQuality = metrics;
                }
                var distance = Math.Max(0, node.GetDouble("minCenterDistance", shape ? 20 : 0));
                if (distance > 0 && detections.Any(d => Math.Sqrt(Math.Pow(d.Circle.X - x, 2) + Math.Pow(d.Circle.Y - y, 2)) < distance))
                {
                    suppressed.Add(new Dictionary<string, object?> { ["candidateIndex"] = candidate.Index, ["x"] = x, ["y"] = y, ["angleDeg"] = radians * 180 / Math.PI, ["scale"] = scale, ["score"] = score, ["reason"] = "min-center-distance" });
                    continue;
                }
                if (shape)
                {
                    var duplicateIoU = detections.Count == 0 ? 0d : detections.Max(d => Overlap(d.BoundingBox, new(left, top, width, height)));
                    if (duplicateIoU > duplicateOverlap)
                    {
                        if (p.NmsMode == "soft")
                        {
                            score *= Math.Max(0d, 1d - duplicateIoU);
                            nmsSoftDecayedCount++;
                            if (score < p.MinScore)
                            {
                                nmsSuppressedCount++;
                                suppressed.Add(new Dictionary<string, object?> { ["candidateIndex"] = candidate.Index, ["x"] = x, ["y"] = y, ["angleDeg"] = radians * 180 / Math.PI, ["scale"] = scale, ["score"] = score, ["reason"] = "nms-soft-decayed" });
                                continue;
                            }
                        }
                        else
                        {
                            suppressed.Add(new Dictionary<string, object?> { ["candidateIndex"] = candidate.Index, ["x"] = x, ["y"] = y, ["angleDeg"] = radians * 180 / Math.PI, ["scale"] = scale, ["score"] = score, ["reason"] = "max-overlap" });
                            continue;
                        }
                    }
                }
                var degrees = VisionTransform2D.NormalizeAngleDeg(radians * 180 / Math.PI);
                if (!shape && p.DuplicateOverlapThreshold > 0)
                {
                    var candidateBox2d = new VisionRectangle2D(left, top, width, height);
                    var softDecayed = false;
                    var hardReject = false;
                    foreach (var prior in nmsAccepted)
                    {
                        var iou = Overlap(prior.Box, candidateBox2d);
                        if (iou < p.DuplicateOverlapThreshold) continue;
                        if (p.NmsAngleToleranceDeg > 0)
                        {
                            var delta = Math.Abs(VisionTransform2D.NormalizeAngleDeg(degrees - prior.AngleDeg));
                            delta = Math.Min(delta, 360d - delta);
                            if (delta > p.NmsAngleToleranceDeg) continue; // different orientation — keep both
                        }
                        if (p.NmsMode == "soft")
                        {
                            score *= Math.Max(0d, 1d - iou); // linear Soft-NMS
                            softDecayed = true;
                        }
                        else
                        {
                            hardReject = true;
                            break;
                        }
                    }
                    if (hardReject)
                    {
                        nmsSuppressedCount++;
                        suppressed.Add(new Dictionary<string, object?> { ["candidateIndex"] = candidate.Index, ["x"] = x, ["y"] = y, ["angleDeg"] = degrees, ["scale"] = scale, ["score"] = score, ["reason"] = "nms-hard" });
                        continue;
                    }
                    if (softDecayed)
                    {
                        nmsSoftDecayedCount++;
                        if (score < p.MinScore)
                        {
                            nmsSuppressedCount++;
                            suppressed.Add(new Dictionary<string, object?> { ["candidateIndex"] = candidate.Index, ["x"] = x, ["y"] = y, ["angleDeg"] = degrees, ["scale"] = scale, ["score"] = score, ["reason"] = "nms-soft-decayed" });
                            continue;
                        }
                    }
                }
                if (!shape && p.NmsMode == "soft" && score < p.MinScore) continue;
                if (detections.Count >= p.AcceptLimit) continue;
                if (!outputs["found"].Require<bool>("found"))
                {
                    bestCandidate = candidate;
                    bestSceneX = x;
                    bestSceneY = y;
                    bestLeft = left;
                    bestTop = top;
                    bestWidth = width;
                    bestHeight = height;
                    outputs["found"] = VisionValue.Boolean(true); outputs["score"] = VisionValue.Double(score);
                    if (shape)
                    {
                        if (candidateQuality is { } bestQuality)
                        {
                            bestShapeQuality = bestQuality;
                            hasBestShapeQuality = true;
                        }
                        outputs["scale"] = VisionValue.Double(scale);
                        outputs["scaleX"] = VisionValue.Double(candidate.ScaleX);
                        outputs["scaleY"] = VisionValue.Double(candidate.ScaleY);
                        if (p.ClutterEnabled) outputs["clutterScore"] = VisionValue.Double(candidate.ClutterScore ?? 0);
                        if (p.ScoreUsingClutter) outputs["nativeScore"] = VisionValue.Double(nativeScore);
                        if (contrast is { } measuredContrast) outputs["contrast"] = VisionValue.Double(measuredContrast);
                        if (contrastFraction is { } measuredFraction) outputs["contrastFraction"] = VisionValue.Double(measuredFraction);
                    }
                    if (!shape)
                    {
                        outputs["scale"] = VisionValue.Double(scale);
                        summary["matchedScale"] = scale;
                    }
                    outputs["x"] = VisionValue.Double(shape ? x : left); outputs["y"] = VisionValue.Double(shape ? y : top);
                    outputs["angle"] = VisionValue.Double(degrees); outputs["center"] = VisionValue.Point(shape ? new(x, y) : new(left + width / 2, top + height / 2));
                    outputs["rectangle"] = VisionValue.Rectangle(new(shape ? x : left, shape ? y : top, width, height, shape ? -degrees : degrees));
                    if (shape) outputs["pose"] = VisionValue.Pose(new(x, y, degrees));
                    summary["found"] = true; summary["bestScore"] = score; summary["score"] = score; summary["matchedAngle"] = degrees; summary["angle"] = degrees;
                    if (shape)
                    {
                        summary["matchedScale"] = scale;
                        summary["matchedScaleX"] = candidate.ScaleX;
                        summary["matchedScaleY"] = candidate.ScaleY;
                        if (p.ClutterEnabled) summary["matchedClutterScore"] = candidate.ClutterScore;
                        if (p.ScoreUsingClutter) summary["matchedNativeScore"] = nativeScore;
                        if (contrast is { } measuredContrast) summary["matchedContrast"] = measuredContrast;
                        if (contrastFraction is { } measuredFraction) summary["matchedContrastFraction"] = measuredFraction;
                    }
                }
                var box = new VisionRectangle2D(left, top, width, height);
                detections.Add(new(detections.Count, left, top, width, height, candidateBox.Width * candidateBox.Height * candidate.ScaleX * candidate.ScaleY, 2 * (width + height), 0, new(x, y, Math.Sqrt(width * width + height * height) / 2), box, score));
                var acceptedEntry = new Dictionary<string, object?>
                {
                    ["index"] = detections.Count - 1, ["x"] = x, ["y"] = y, ["angle"] = degrees,
                    ["scale"] = scale, ["score"] = score, ["reason"] = "accepted"
                };
                if (candidateQuality is { } acceptedQuality)
                {
                    acceptedEntry["edgeCoverage"] = acceptedQuality.EdgeCoverage;
                    acceptedEntry["validEdgePointRatio"] = acceptedQuality.ValidEdgePointRatio;
                    acceptedEntry["gradientConsistency"] = acceptedQuality.GradientConsistency;
                    acceptedEntry["shapeOverlap"] = acceptedQuality.ShapeOverlap;
                    acceptedEntry["occludedPointRatio"] = acceptedQuality.OccludedPointRatio;
                    acceptedEntry["backgroundCompetition"] = acceptedQuality.BackgroundCompetition;
                    acceptedEntry["localScore"] = acceptedQuality.LocalScore;
                    acceptedEntry["polarityMatchFraction"] = acceptedQuality.PolarityMatchFraction;
                }
                acceptedCandidates.Add(acceptedEntry);
                if (!shape) nmsAccepted.Add((box, x, y, degrees));
                var scaleLabel = p.AnisotropicScale ? $" ×{candidate.ScaleX:0.###}/{candidate.ScaleY:0.###}" : $" ×{scale:0.###}";
                var clutterLabel = p.ClutterEnabled ? $" c={candidate.ClutterScore ?? 0:0.###}" : string.Empty;
                var templateLabel = Math.Abs(scale - 1d) < 1e-6 ? $"s={score:0.###} a={degrees:0.#}" : $"s={score:0.###} a={degrees:0.#} ×{scale:0.###}";
                overlays.Add(new($"match-{candidate.Index}", VisionOverlayType.Polygon, Points: corners.Select(pt => new VisionOverlayPoint(pt.X, pt.Y)).ToArray(), Label: shape ? $"s={score:0.###} a={degrees:0.#}{scaleLabel}{clutterLabel}" : templateLabel, Stroke: "#52c41a", StrokeWidth: 2));
            }
            token.ThrowIfCancellationRequested();
            if (shape)
            {
                var edgeCoverage = hasBestShapeQuality ? bestShapeQuality.EdgeCoverage : 0d;
                var validEdgePointRatio = hasBestShapeQuality ? bestShapeQuality.ValidEdgePointRatio : 0d;
                var gradientConsistency = hasBestShapeQuality ? bestShapeQuality.GradientConsistency : 0d;
                var shapeOverlap = hasBestShapeQuality ? bestShapeQuality.ShapeOverlap : 0d;
                var occludedPointRatio = hasBestShapeQuality ? bestShapeQuality.OccludedPointRatio : 0d;
                var backgroundCompetition = hasBestShapeQuality ? bestShapeQuality.BackgroundCompetition : 0d;
                var localScore = hasBestShapeQuality ? bestShapeQuality.LocalScore : 0d;
                var polarityMatchFraction = hasBestShapeQuality ? bestShapeQuality.PolarityMatchFraction : 0d;
                var distanceScore = hasBestShapeQuality ? bestShapeQuality.DistanceScore : 0d;
                var globalScore = outputs["found"].Require<bool>("found") ? outputs["score"].Require<double>("score") : 0d;
                outputs["edgeCoverage"] = VisionValue.Double(edgeCoverage);
                outputs["validEdgePointRatio"] = VisionValue.Double(validEdgePointRatio);
                outputs["gradientConsistency"] = VisionValue.Double(gradientConsistency);
                outputs["shapeOverlap"] = VisionValue.Double(shapeOverlap);
                outputs["occludedPointRatio"] = VisionValue.Double(occludedPointRatio);
                outputs["backgroundCompetition"] = VisionValue.Double(backgroundCompetition);
                outputs["localScore"] = VisionValue.Double(localScore);
                outputs["globalScore"] = VisionValue.Double(globalScore);
                outputs["polarityMatchFraction"] = VisionValue.Double(polarityMatchFraction);
                outputs["coverageScore"] = VisionValue.Double(edgeCoverage);
                outputs["distanceScore"] = VisionValue.Double(distanceScore);
                outputs["modelPointCount"] = VisionValue.Integer(shapeQualityReference?.ModelPointCount ?? 0);
                outputs["occlusionRatio"] = VisionValue.Double(occludedPointRatio);
                summary["edgeCoverage"] = edgeCoverage;
                summary["validEdgePointRatio"] = validEdgePointRatio;
                summary["gradientConsistency"] = gradientConsistency;
                summary["shapeOverlap"] = shapeOverlap;
                summary["occludedPointRatio"] = occludedPointRatio;
                summary["occlusionRatio"] = occludedPointRatio;
                summary["backgroundCompetition"] = backgroundCompetition;
                summary["localScore"] = localScore;
                summary["globalScore"] = globalScore;
                summary["polarityMatchFraction"] = polarityMatchFraction;
                summary["coverageScore"] = edgeCoverage;
                summary["distanceScore"] = distanceScore;
                summary["modelPointCount"] = shapeQualityReference?.ModelPointCount ?? 0;
                summary["polarityMode"] = p.PolarityMode switch
                {
                    "negative" => "negative_polarity",
                    "bidirectional" => "ignore_global_polarity",
                    "local" => "ignore_local_polarity",
                    _ => "use_polarity"
                };
                summary["polarityModeResolved"] = p.PolarityMode;
                summary["subpixelMethod"] = p.Subpixel ? "jlvision_least_squares" : "none";
            }
            if (shape) outputs["image"] = VisionValue.Image(source.CloneOwned());
            EmitScoreMap(context, node, p, shape, matchingGray, matchingTemplateBuffer, source, outputs, summary, token);
            outputs["count"] = VisionValue.Integer(detections.Count);
            outputs["detections"] = VisionValue.Detections(detections);
            outputs["suppressionReasonsJson"] = VisionValue.String(JsonSerializer.Serialize(suppressed));
            outputs["suppressedCount"] = VisionValue.Integer(suppressed.Count);
            summary["accepted"] = detections.Count;
            summary["suppressedCount"] = suppressed.Count;
            summary["suppressionReasons"] = suppressed;
            summary["overlapMetric"] = "axis-aligned IoU in scene pixels";
            summary["duplicateOverlap"] = duplicateOverlap;
            summary["minCenterDistanceUnit"] = "scene-pixels";
            summary["hardIgnoredCount"] = hardIgnoredCount;
            summary["softIgnoredCount"] = softIgnoredCount;
            summary["softIgnoreMeanWeight"] = softIgnoredCount == 0 ? 1d : softWeightSum / softIgnoredCount;
            summary["softIgnoreMinWeight"] = softIgnoredCount == 0 ? 1d : softWeightMin;
            outputs["hardIgnoredCount"] = VisionValue.Integer(hardIgnoredCount);
            outputs["softIgnoredCount"] = VisionValue.Integer(softIgnoredCount);
            outputs["softIgnoreMeanWeight"] = VisionValue.Double(softIgnoredCount == 0 ? 1d : softWeightSum / softIgnoredCount);
            summary["nmsSuppressedCount"] = nmsSuppressedCount;
            summary["nmsSoftDecayedCount"] = nmsSoftDecayedCount;
            if (!shape)
            {
                var matchRegionArea = bestCandidate is null ? 0d : bestWidth * bestHeight;
                var validOverlapRatio = 0d;
                if (bestCandidate is not null)
                {
                    var clipLeft = 0d; var clipTop = 0d;
                    var clipRight = (double)source.Width; var clipBottom = (double)source.Height;
                    if (searchRoi is not null)
                    {
                        var roiBox = RoiBounds(searchRoi);
                        clipLeft = Math.Max(clipLeft, roiBox.X);
                        clipTop = Math.Max(clipTop, roiBox.Y);
                        clipRight = Math.Min(clipRight, roiBox.X + roiBox.Width);
                        clipBottom = Math.Min(clipBottom, roiBox.Y + roiBox.Height);
                    }
                    var interWidth = Math.Max(0d, Math.Min(bestLeft + bestWidth, clipRight) - Math.Max(bestLeft, clipLeft));
                    var interHeight = Math.Max(0d, Math.Min(bestTop + bestHeight, clipBottom) - Math.Max(bestTop, clipTop));
                    if (bestWidth > 0 && bestHeight > 0)
                        validOverlapRatio = Math.Clamp(interWidth * interHeight / (bestWidth * bestHeight), 0, 1);
                }
                var occlusionRatio = 0d;
                var occlusionResidualRms = 0d;
                var occlusionValidPixels = 0;
                if (bestCandidate is { } best)
                {
                    using var sceneGrayMat = JLVisionImages.ToMat(gray);
                    var estimate = EstimateTemplateOcclusion(sceneGrayMat, templateBuffer, templateRoiForStats, best,
                        bestSceneX, bestSceneY, p.OcclusionThreshold, token);
                    occlusionRatio = estimate.OcclusionRatio;
                    occlusionResidualRms = estimate.ResidualRms;
                    occlusionValidPixels = estimate.ValidPixels;
                }
                summary["matchRegionArea"] = matchRegionArea;
                summary["validOverlapRatio"] = validOverlapRatio;
                summary["occlusionRatio"] = occlusionRatio;
                summary["occlusionResidualRms"] = occlusionResidualRms;
                summary["occlusionValidPixels"] = occlusionValidPixels;
                outputs["matchRegionArea"] = VisionValue.Double(matchRegionArea);
                outputs["validOverlapRatio"] = VisionValue.Double(validOverlapRatio);
                outputs["occlusionRatio"] = VisionValue.Double(occlusionRatio);
            }
            // 统一匹配契约指标（2026-12-18）：原始候选数、次优候选分数（歧义度）、
            // 已接受候选框与最优框的最大 IoU，以及供 candidatesJson 使用的候选字典。
            if (!summary.ContainsKey("rawCandidateCount"))
                summary["rawCandidateCount"] = matchedCandidates.Count;
            var orderedByScore = matchedCandidates
                .OrderByDescending(candidate => CandidateScore(candidate, p.ScoreUsingClutter))
                .ThenBy(candidate => candidate.Index)
                .ToList();
            var secondBestScore = 0d;
            var bestCandidateScore = orderedByScore.Count > 0 ? CandidateScore(orderedByScore[0], p.ScoreUsingClutter) : 0d;
            if (orderedByScore.Count > 0)
            {
                var topScoredCandidate = orderedByScore[0];
                for (var index = 1; index < orderedByScore.Count; index++)
                {
                    var other = orderedByScore[index];
                    if (other.Index == topScoredCandidate.Index) continue;
                    if (Math.Abs(other.X - topScoredCandidate.X) <= 1e-6 && Math.Abs(other.Y - topScoredCandidate.Y) <= 1e-6 &&
                        Math.Abs(other.Angle - topScoredCandidate.Angle) <= 1e-6 &&
                        Math.Abs(other.ScaleX - topScoredCandidate.ScaleX) <= 1e-6 && Math.Abs(other.ScaleY - topScoredCandidate.ScaleY) <= 1e-6)
                        continue;
                    secondBestScore = CandidateScore(other, p.ScoreUsingClutter);
                    break;
                }
            }
            summary["secondBestScore"] = secondBestScore;
            summary["ambiguity"] = bestCandidateScore > 1e-12 ? Math.Clamp(secondBestScore / bestCandidateScore, 0, 1) : 0d;
            if (!shape)
            {
                var scoreGap = Math.Max(0d, bestCandidateScore - secondBestScore);
                var peakToSecondPeakRatio = secondBestScore > 1e-9
                    ? Math.Clamp(bestCandidateScore / secondBestScore, 0, 1000)
                    : (bestCandidateScore > 1e-9 ? 1000d : 0d);
                var degenerateResponseCount = 0;
                if (bestCandidateScore > 1e-12)
                {
                    for (var index = 1; index < orderedByScore.Count; index++)
                    {
                        var other = orderedByScore[index];
                        var otherScore = CandidateScore(other, p.ScoreUsingClutter);
                        if (Math.Abs(otherScore - bestCandidateScore) <= 1e-6) degenerateResponseCount++;
                    }
                }
                if (!summary.ContainsKey("degenerateResponseCount"))
                    summary["degenerateResponseCount"] = degenerateResponseCount;
                summary["scoreGap"] = scoreGap;
                summary["peakToSecondPeakRatio"] = peakToSecondPeakRatio;
                outputs["scoreGap"] = VisionValue.Double(scoreGap);
                outputs["peakToSecondPeakRatio"] = VisionValue.Double(peakToSecondPeakRatio);
                outputs["degenerateResponseCount"] = VisionValue.Integer(Convert.ToInt32(summary["degenerateResponseCount"] ?? 0));
            }
            var candidateOverlap = 0d;
            if (detections.Count > 1)
            {
                var bestBox = detections[0].BoundingBox;
                for (var index = 1; index < detections.Count; index++)
                    candidateOverlap = Math.Max(candidateOverlap, Overlap(bestBox, detections[index].BoundingBox));
            }
            summary["candidateOverlap"] = candidateOverlap;
            summary["candidateList"] = acceptedCandidates;
            return new(outputs, summary, overlays);
        }
        finally
        {
            shapeQualityGray?.Dispose();
            edgeTemplateImage?.Dispose();
            edgeSceneImage?.Dispose();
            edgeTemplateMat?.Dispose();
            edgeSceneMat?.Dispose();
            softIgnoreScene?.Dispose();
            ignoreReducedScene?.Dispose();
            searchScene?.Dispose();
            fileImage?.Dispose();
            savedModelPlaceholder?.Dispose();
        }
    }
}
