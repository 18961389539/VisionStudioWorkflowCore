using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;
using static VisionStudio.Algorithms.FeatureMatchingAlgorithms;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 特征点匹配（match.feature，2026-10-27）。
///
/// 现场痛点：`match.shape`（灰边形状匹配）依赖梯度方向模板，在"大角度旋转 + 明显缩放、
/// 纹理丰富但边缘弱、局部被遮挡"的来料上会直接掉分；`match.template`（NCC）连旋转都不支持。
/// 成熟平台（VisionPro PatMax 的 fallback、HALCON 的 `proj_match_points_ransac`、
/// Adaptive Vision 的 Feature Matching）都提供描述子匹配作为兜底。
///
/// 本节点用 OpenCV 5 的 SIFT / ORB 提取关键点 + 二进制/浮点描述子，KNN + Lowe ratio test
/// 得到初始对应，再用 RANSAC 估计"模板像素坐标 → 场景像素坐标"的相似/仿射/单应变换，
/// 输出可被 `roi.transform`、`coordinate.*` 直接消费的 pose。
///
/// 关键取舍：
/// - maxTargets（2026-12-18）：默认 1 保持单目标口径；>1 时用多假设 RANSAC 逐目标提取
///   （估变换 → 收内点 → 剔除内点再估），targetsJson/targetCount/detections 输出全部目标，
///   主输出（x/y/angle/scale/pose/transformJson）= 内点最多的目标。极高重复纹理/超多实例
///   场景仍建议 match.shape（旋转训练 + 金字塔搜索），本节点做兜底与中等数量实例；
/// - SIFT 负责旋转 + 缩放 + 轻度透视，ORB 负责高节拍（二进制描述子，Hamming 距离）；
/// - 变换方向固定为"模板 → 场景"，因为下游需要的是"模板上的 ROI 跟随"而不是反向查表；
/// - 匹配不足不抛异常，返回 found=false 并在 diagnostics 里写明 reason（与 match.shape 一致），
///   只有配置错误（模板无特征、参数越界）才硬失败。
/// </summary>
public sealed class FeatureMatchNode : IVisionNodeExecutor, IVisionNodeDefinitionValidator
{
    public string Type => "match.feature";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var scene = context.RequireImage("image");
        if (scene.Mat.Empty())
            throw new InvalidOperationException("match.feature requires a non-empty scene image.");

        var options = ReadOptions(context, node);

        // 场景与模板都统一转成 8 位单通道：SIFT/ORB 只接受 8 位图，16 位按 1/257 线性压到 8 位
        // （与 image.threshold / measure.caliper 的 16 位处理口径保持一致，不做隐式截断）。
        using var sceneGray = ToGray8(scene.Mat, "scene");
        var (template, templateSource, templateAssetId, templateAssetVersion, templateWidth, templateHeight, templateFingerprint) = AcquireTemplateGray(context, node);
        using var templateGray = template;
        var expectedWidth = node.GetInt("templateAssetWidth", 0);
        var expectedHeight = node.GetInt("templateAssetHeight", 0);
        if (expectedWidth < 0 || expectedHeight < 0 || expectedWidth > 16384 || expectedHeight > 16384)
            throw new InvalidOperationException("match.feature templateAssetWidth/templateAssetHeight must be within 0..16384 (0 disables the check).");
        if (expectedWidth > 0 && expectedWidth != templateWidth || expectedHeight > 0 && expectedHeight != templateHeight)
            throw new InvalidOperationException(
                $"match.feature template size {templateWidth}x{templateHeight} does not match pinned {expectedWidth}x{expectedHeight}; refresh the template metadata or clear the size pins.");

        using var budget = MatchingBudget.Start(node, cancellationToken);
        var matchToken = budget.Token;
        try
        {
            using var detector = CreateDetector(options);
            using var sceneMask = options.SceneRoi?.BuildMask(sceneGray.Size(), matchToken);
            using var templateMask = options.TemplateRoi?.BuildMask(templateGray.Size(), matchToken);
            matchToken.ThrowIfCancellationRequested();

            using var sceneDescriptors = new Mat();
            using var templateDescriptors = new Mat();
            Detect(detector, sceneGray, sceneMask, sceneDescriptors, out var sceneKeypoints, "scene");
            matchToken.ThrowIfCancellationRequested();
            Detect(detector, templateGray, templateMask, templateDescriptors, out var templateKeypoints, "template");
            matchToken.ThrowIfCancellationRequested();

            var coordinateFrame = scene.CoordinateFrame;
            var descriptorType = DescriptorTypeName(options.Detector);
            var sceneKeypointCount = sceneKeypoints.Length;
            var templateKeypointCount = templateKeypoints.Length;

            // 描述子类型检查：SIFT 必须是 FP32/L2，ORB/AKAZE 必须是 8U/Hamming；不匹配时不进入匹配器。
            if (!templateDescriptors.Empty() && !MatchesDescriptorType(templateDescriptors, options.Detector, out var actualTemplateDescriptor))
                return ValueTask.FromResult(BuildEarlyFailureResult(scene.Mat, node, options, budget, timer.Elapsed.TotalMilliseconds,
                    coordinateFrame, "descriptor-type-mismatch", "none", descriptorType, sceneKeypointCount, templateKeypointCount,
                    templateSource, templateAssetId, templateAssetVersion, templateWidth, templateHeight, templateFingerprint,
                    $"template={actualTemplateDescriptor}", matchToken));
            if (!sceneDescriptors.Empty() && !MatchesDescriptorType(sceneDescriptors, options.Detector, out var actualSceneDescriptor))
                return ValueTask.FromResult(BuildEarlyFailureResult(scene.Mat, node, options, budget, timer.Elapsed.TotalMilliseconds,
                    coordinateFrame, "descriptor-type-mismatch", "none", descriptorType, sceneKeypointCount, templateKeypointCount,
                    templateSource, templateAssetId, templateAssetVersion, templateWidth, templateHeight, templateFingerprint,
                    $"scene={actualSceneDescriptor}", matchToken));

            if (templateDescriptors.Empty())
                return ValueTask.FromResult(BuildEarlyFailureResult(scene.Mat, node, options, budget, timer.Elapsed.TotalMilliseconds,
                    coordinateFrame, "feature-insufficient:no-template-keypoints", "no-template-keypoints", descriptorType,
                    sceneKeypointCount, templateKeypointCount, templateSource, templateAssetId, templateAssetVersion,
                    templateWidth, templateHeight, templateFingerprint, null, matchToken));
            if (sceneDescriptors.Empty())
                return ValueTask.FromResult(BuildEarlyFailureResult(scene.Mat, node, options, budget, timer.Elapsed.TotalMilliseconds,
                    coordinateFrame, "feature-insufficient:no-scene-keypoints", "no-scene-keypoints", descriptorType,
                    sceneKeypointCount, templateKeypointCount, templateSource, templateAssetId, templateAssetVersion,
                    templateWidth, templateHeight, templateFingerprint, null, matchToken));
            if (options.MinFeatures > 0 && (sceneKeypointCount < options.MinFeatures || templateKeypointCount < options.MinFeatures))
            {
                var belowMinReason = sceneKeypointCount < options.MinFeatures
                    ? "scene-keypoints-below-min"
                    : "template-keypoints-below-min";
                return ValueTask.FromResult(BuildEarlyFailureResult(scene.Mat, node, options, budget, timer.Elapsed.TotalMilliseconds,
                    coordinateFrame, "low-texture:too-few-keypoints", belowMinReason, descriptorType,
                    sceneKeypointCount, templateKeypointCount, templateSource, templateAssetId, templateAssetVersion,
                    templateWidth, templateHeight, templateFingerprint, null, matchToken));
            }

            var maxTargets = node.GetInt("maxTargets", 1);
            if (maxTargets is < 1 or > 20)
                throw new InvalidOperationException("match.feature maxTargets must be within 1..20.");
            var multi = MatchMulti(options, sceneGray, templateGray, sceneDescriptors, templateDescriptors,
                sceneKeypoints, templateKeypoints, maxTargets, matchToken);
            var duplicateOverlapThreshold = node.GetDouble("duplicateOverlapThreshold", 0);
            IReadOnlyList<MatchOutcome> targets = multi.Targets;
            var nmsSuppressed = 0;
            if (duplicateOverlapThreshold > 0 && targets.Count > 1)
            {
                var kept = new List<MatchOutcome>();
                foreach (var target in targets)
                {
                    if (kept.Any(prior => MatchingContract.BoxIoU(prior.BoundingBox, target.BoundingBox) > duplicateOverlapThreshold))
                    {
                        nmsSuppressed++;
                        continue;
                    }
                    kept.Add(target);
                }
                targets = kept;
            }
            var outcome = targets.Count > 0 ? targets[0] : multi.Primary;
            var overlayTargets = targets.Count > 0 ? targets : new[] { outcome };
            var overlays = BuildOverlays(overlayTargets);
            var keypointCount = sceneKeypointCount + templateKeypointCount;
            var (repeatedTextureWarning, repeatedTextureReason) = DetectRepeatedTexture(options, outcome, targets);
            var lowTextureReason = ComputeLowTextureReason(options, outcome, sceneKeypointCount, templateKeypointCount);
            var lowTexture = lowTextureReason != "none";
            var keypointsJson = BuildKeypointsJson(sceneKeypoints);

            // 叠加图在 BuildOverlayImage 内部完成 Mat → VisionImage 的所有权移交；
            // 结果组装失败时由 CreateOwnedResult 负责释放，这里不再需要 try/finally。
            var image = BuildOverlayImage(scene.Mat, overlayTargets, matchToken, sceneKeypoints, templateKeypoints);
            timer.Stop();

            return ValueTask.FromResult(NodeOutputContracts.CreateOwnedResult(image, () =>
            {
                var scoreThreshold = Math.Max(options.MinInlierRatio, options.MinScore);
                var candidateInfos = BuildCandidateInfos(targets, outcome, out var secondBestScore);
                var occlusionRatio = outcome.Found ? Math.Clamp(1d - outcome.InlierRatio, 0, 1) : 0d;
                var diagnostics = CoordinateValidation.Diagnostics(
                    Type,
                    ("detector", options.Detector),
                    ("descriptorType", descriptorType),
                    ("descriptorCheck", "ok"),
                    ("templateSource", templateSource),
                    ("templateAssetId", templateAssetId),
                    ("templateAssetVersion", templateAssetVersion),
                    ("templateWidth", templateWidth), ("templateHeight", templateHeight),
                    ("templateFingerprint", templateFingerprint),
                    ("templatePriority", "input-port>templateAssetId>templatePath"),
                    ("acceptanceGate", $"inliers>={options.MinInliers};ratio>={options.MinInlierRatio};rms<={options.MaxReprojErrorPx}"),
                    ("minScore", options.MinScore),
                    ("minFeatures", options.MinFeatures),
                    ("crossCheck", options.CrossCheck),
                    ("ransacMaxIterations", options.RansacMaxIterations),
                    ("ransacConfidence", options.RansacConfidence),
                    ("pyramidLevels", options.PyramidLevels),
                    ("duplicateOverlapThreshold", duplicateOverlapThreshold),
                    ("nmsSuppressedCount", nmsSuppressed),
                    ("timeoutMs", budget.TimeoutMs),
                    ("computeBudgetMs", budget.ComputeBudgetMs),
                    ("transformType", options.TransformType),
                    ("found", outcome.Found),
                    ("reason", outcome.Reason),
                    ("sceneKeypoints", outcome.SceneKeypointCount),
                    ("templateKeypoints", outcome.TemplateKeypointCount),
                    ("keypointCount", keypointCount),
                    ("matchCount", outcome.MatchCount),
                    ("candidateMatchCount", outcome.CandidateMatchCount),
                    ("inlierCount", outcome.InlierCount),
                    ("inlierRatio", outcome.InlierRatio),
                    ("repeatability", outcome.Repeatability),
                    ("reprojRmsPx", double.IsFinite(outcome.ReprojRmsPx) ? outcome.ReprojRmsPx : (double?)null),
                    ("angleDeg", double.IsFinite(outcome.AngleDeg) ? outcome.AngleDeg : (double?)null),
                    ("scale", double.IsFinite(outcome.Scale) ? outcome.Scale : (double?)null),
                    ("scaleX", double.IsFinite(outcome.ScaleX) ? outcome.ScaleX : (double?)null),
                    ("scaleY", double.IsFinite(outcome.ScaleY) ? outcome.ScaleY : (double?)null),
                    ("repeatedTextureWarning", repeatedTextureWarning),
                    ("repeatedTextureReason", repeatedTextureReason),
                    ("lowTexture", lowTexture),
                    ("lowTextureReason", lowTextureReason),
                    ("maxTargets", maxTargets),
                    ("targetCount", targets.Count),
                    ("rejectedAttempts", multi.RejectedAttempts),
                    ("roiApplied", options.SceneRoi is not null),
                    ("elapsedMs", timer.Elapsed.TotalMilliseconds));

                var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
                {
                    ["image"] = VisionValue.Image(image),
                    ["found"] = VisionValue.Boolean(outcome.Found),
                    ["score"] = VisionValue.Double(outcome.Found ? outcome.InlierRatio : 0d),
                    ["matchCount"] = VisionValue.Integer(outcome.MatchCount),
                    ["candidateMatchCount"] = VisionValue.Integer(outcome.CandidateMatchCount),
                    ["inlierCount"] = VisionValue.Integer(outcome.InlierCount),
                    ["inlierRatio"] = VisionValue.Double(outcome.InlierRatio),
                    ["templateKeypoints"] = VisionValue.Integer(outcome.TemplateKeypointCount),
                    ["sceneKeypoints"] = VisionValue.Integer(outcome.SceneKeypointCount),
                    ["keypointCount"] = VisionValue.Integer(keypointCount),
                    ["descriptorType"] = VisionValue.String(descriptorType),
                    ["repeatability"] = VisionValue.Double(outcome.Repeatability),
                    ["repeatedTextureWarning"] = VisionValue.Boolean(repeatedTextureWarning),
                    ["repeatedTextureReason"] = VisionValue.String(repeatedTextureReason),
                    ["lowTexture"] = VisionValue.Boolean(lowTexture),
                    ["lowTextureReason"] = VisionValue.String(lowTextureReason),
                    ["keypointsJson"] = VisionValue.String(keypointsJson),
                    ["targetCount"] = VisionValue.Integer(targets.Count),
                    ["targetsJson"] = VisionValue.String(BuildTargetsJson(targets)),
                    ["diagnostics"] = VisionValue.String(diagnostics)
                };

                // 几何端口只在真的估出变换时输出：没估出变换就塞 NaN 会污染下游 JSON 与数值节点，
                // 与 match.template 把 x/y/angle/scale 标记为可选端口的口径一致。
                if (outcome.HasGeometry)
                {
                    if (double.IsFinite(outcome.ReprojRmsPx))
                    {
                        outputs["reprojErrorPx"] = VisionValue.Double(outcome.ReprojRmsPx);
                        outputs["reprojectionError"] = VisionValue.Double(outcome.ReprojRmsPx);
                    }
                    outputs["x"] = VisionValue.Double(outcome.X);
                    outputs["y"] = VisionValue.Double(outcome.Y);
                    outputs["angle"] = VisionValue.Double(outcome.AngleDeg);
                    outputs["rotationDeg"] = VisionValue.Double(outcome.AngleDeg);
                    outputs["scale"] = VisionValue.Double(outcome.Scale);
                    outputs["scaleX"] = VisionValue.Double(outcome.ScaleX);
                    outputs["scaleY"] = VisionValue.Double(outcome.ScaleY);
                    outputs["center"] = VisionValue.Point(outcome.Center);
                    outputs["pose"] = VisionValue.Pose(new VisionPose2D(outcome.X, outcome.Y, outcome.AngleDeg));
                    outputs["transformJson"] = VisionValue.String(JsonSerializer.Serialize(new
                    {
                        type = options.TransformType,
                        templateToScene = new[]
                        {
                            new[] { outcome.Matrix[0], outcome.Matrix[1], outcome.Matrix[2] },
                            new[] { outcome.Matrix[3], outcome.Matrix[4], outcome.Matrix[5] },
                            new[] { outcome.Matrix[6], outcome.Matrix[7], outcome.Matrix[8] }
                        },
                        scaleX = outcome.ScaleX,
                        scaleY = outcome.ScaleY,
                        descriptorType,
                        templateAssetId = templateAssetId,
                        templateAssetVersion = templateAssetVersion,
                        templateWidth = templateWidth,
                        templateHeight = templateHeight,
                        templateFingerprint = templateFingerprint
                    }));
                    outputs["inlierPoints"] = VisionValue.PointList(outcome.InlierScenePoints);
                    outputs["detections"] = VisionValue.Detections(BuildDetections(
                        targets.Count > 0 ? targets : new[] { outcome }));
                }

                var summary = new Dictionary<string, object?>
                {
                    ["detector"] = options.Detector,
                    ["descriptorType"] = descriptorType,
                    ["templateSource"] = templateSource,
                    ["templateAssetId"] = templateAssetId,
                    ["templateAssetVersion"] = templateAssetVersion,
                    ["templateWidth"] = templateWidth, ["templateHeight"] = templateHeight,
                    ["templateFingerprint"] = templateFingerprint,
                    ["templatePriority"] = "input-port>templateAssetId>templatePath",
                    ["acceptanceGate"] = $"inliers>={options.MinInliers};ratio>={options.MinInlierRatio};rms<={options.MaxReprojErrorPx}",
                    ["minScore"] = options.MinScore,
                    ["minFeatures"] = options.MinFeatures,
                    ["crossCheck"] = options.CrossCheck,
                    ["ransacMaxIterations"] = options.RansacMaxIterations,
                    ["ransacConfidence"] = options.RansacConfidence,
                    ["pyramidLevels"] = options.PyramidLevels,
                    ["duplicateOverlapThreshold"] = duplicateOverlapThreshold,
                    ["nmsSuppressedCount"] = nmsSuppressed,
                    ["transformType"] = options.TransformType,
                    ["found"] = outcome.Found,
                    ["reason"] = outcome.Reason,
                    ["sceneKeypoints"] = outcome.SceneKeypointCount,
                    ["templateKeypoints"] = outcome.TemplateKeypointCount,
                    ["keypointCount"] = keypointCount,
                    ["matchCount"] = outcome.MatchCount,
                    ["candidateMatchCount"] = outcome.CandidateMatchCount,
                    ["inlierCount"] = outcome.InlierCount,
                    ["inlierRatio"] = outcome.InlierRatio,
                    ["repeatability"] = outcome.Repeatability,
                    ["reprojRmsPx"] = double.IsFinite(outcome.ReprojRmsPx) ? outcome.ReprojRmsPx : (double?)null,
                    ["angleDeg"] = double.IsFinite(outcome.AngleDeg) ? outcome.AngleDeg : (double?)null,
                    ["scale"] = double.IsFinite(outcome.Scale) ? outcome.Scale : (double?)null,
                    ["repeatedTextureWarning"] = repeatedTextureWarning,
                    ["repeatedTextureReason"] = repeatedTextureReason,
                    ["lowTexture"] = lowTexture,
                    ["lowTextureReason"] = lowTextureReason,
                    ["maxTargets"] = maxTargets,
                    ["targetCount"] = targets.Count,
                    ["rejectedAttempts"] = multi.RejectedAttempts,
                    ["roiApplied"] = options.SceneRoi is not null,
                    ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
                    ["algorithmBackend"] = "opencv",
                    ["matchingBackend"] = "opencv",
                    ["diagnostics"] = diagnostics
                };
                MatchingContract.Apply(outputs, summary, BuildContractReport(
                    node, options, "opencv", coordinateFrame, timer.Elapsed.TotalMilliseconds, budget,
                    scoreThreshold, outcome.MatchCount, outcome.InlierCount, occlusionRatio,
                    outcome.Found ? "none" : outcome.Reason, candidateInfos, secondBestScore,
                    overlays.Count, "image",
                    new Dictionary<string, object?>
                    {
                        ["templateFingerprint"] = templateFingerprint,
                        ["descriptorType"] = descriptorType,
                        ["descriptorCheck"] = "ok",
                        ["rejectedAttempts"] = multi.RejectedAttempts,
                        ["nmsSuppressedCount"] = nmsSuppressed,
                        ["rawTargetCount"] = multi.Targets.Count,
                        ["observedInlierRatio"] = outcome.InlierRatio,
                        ["templateKeypoints"] = outcome.TemplateKeypointCount,
                        ["sceneKeypoints"] = outcome.SceneKeypointCount,
                        ["keypointCount"] = keypointCount,
                        ["candidateMatchCount"] = outcome.CandidateMatchCount,
                        ["repeatability"] = outcome.Repeatability,
                        ["repeatedTextureWarning"] = repeatedTextureWarning,
                        ["repeatedTextureReason"] = repeatedTextureReason,
                        ["lowTexture"] = lowTexture,
                        ["lowTextureReason"] = lowTextureReason,
                        ["crossCheck"] = options.CrossCheck,
                        ["minFeatures"] = options.MinFeatures
                    }));
                return new NodeExecutorResult(outputs, summary, overlays);
            }, matchToken));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            var reason = budget.ResolveExceededReason() ?? "timeout";
            return ValueTask.FromResult(BuildBudgetFailureResult(scene, node, options, reason, budget,
                timer.Elapsed.TotalMilliseconds, templateSource, templateAssetId, templateAssetVersion,
                templateWidth, templateHeight, templateFingerprint, cancellationToken));
        }
    }

    // ---------------------------------------------------------------- 参数

    private static MatchingContractReport BuildContractReport(
        NodeDefinition node, Options options, string algorithmBackend, string coordinateFrame, double elapsedMs,
        MatchingBudget budget, double scoreThreshold, long candidateCount, long inlierCount, double occlusionRatio,
        string failureReason, IReadOnlyList<MatchingCandidateInfo> candidates, double secondBestScore,
        int overlayCount, string? annotatedImagePort, IDictionary<string, object?>? extra = null)
    {
        var duplicateOverlapThreshold = node.GetDouble("duplicateOverlapThreshold", 0);
        return new MatchingContractReport
        {
            NodeType = "match.feature",
            AlgorithmBackend = algorithmBackend,
            ScoreSemantics = "inlierRatio = RANSAC inliers / ratio-test (+optional cross-check) matches (0..1, higher is better); acceptance also requires minInliers/minInlierRatio and maxReprojErrorPx",
            AmbiguitySemantics = "second-best distinct target inlierRatio / best target inlierRatio (0 = unique or no runner-up, 1 = tie)",
            CandidateCountSemantics = "ratio-test (+optional cross-check) match pairs entering RANSAC",
            InlierCountSemantics = "RANSAC inliers of the best accepted transform",
            OverlapSemantics = "max axis-aligned IoU of the best match box with other accepted targets (0 when single target)",
            OcclusionRatioSemantics = "1 - inlierRatio (fraction of ratio-test matches not explained by the accepted model); 0 when not found",
            ScoreThreshold = scoreThreshold,
            CandidateCount = candidateCount,
            InlierCount = inlierCount,
            OcclusionRatio = occlusionRatio,
            SecondBestScore = secondBestScore,
            FailureReason = failureReason,
            Candidates = candidates,
            CoordinateFrame = coordinateFrame,
            Unit = "px",
            ElapsedMs = elapsedMs,
            TimeoutMs = budget.TimeoutMs,
            ComputeBudgetMs = budget.ComputeBudgetMs,
            BudgetExceededReason = budget.ResolveExceededReason(),
            Parameters = new Dictionary<string, object?>
            {
                ["detector"] = options.Detector,
                ["maxFeatures"] = options.MaxFeatures,
                ["minFeatures"] = options.MinFeatures,
                ["contrastThreshold"] = options.ContrastThreshold,
                ["matchRatio"] = options.MatchRatio,
                ["crossCheck"] = options.CrossCheck,
                ["transformType"] = options.TransformType,
                ["ransacReprojThresholdPx"] = options.RansacReprojThresholdPx,
                ["ransacMaxIterations"] = options.RansacMaxIterations,
                ["ransacConfidence"] = options.RansacConfidence,
                ["minMatches"] = options.MinMatches,
                ["minInliers"] = options.MinInliers,
                ["minInlierRatio"] = options.MinInlierRatio,
                ["minScore"] = options.MinScore,
                ["maxReprojErrorPx"] = options.MaxReprojErrorPx,
                ["angleRangeDeg"] = options.AngleRangeDeg,
                ["scaleMinPercent"] = options.ScaleMinPercent,
                ["scaleMaxPercent"] = options.ScaleMaxPercent,
                ["pyramidLevels"] = options.PyramidLevels,
                ["maxTargets"] = node.GetInt("maxTargets", 1),
                ["duplicateOverlapThreshold"] = duplicateOverlapThreshold,
                ["timeoutMs"] = budget.TimeoutMs,
                ["computeBudgetMs"] = budget.ComputeBudgetMs,
                ["roiApplied"] = options.SceneRoi is not null,
                ["templateRoiApplied"] = options.TemplateRoi is not null
            },
            ExtraDiagnostics = extra,
            OverlayCount = overlayCount,
            AnnotatedImagePort = annotatedImagePort,
            Capabilities = new Dictionary<string, object?>
            {
                ["roi"] = true, ["mask"] = true, ["angleRange"] = true, ["scaleRange"] = true,
                ["pyramidLevels"] = true, ["minScore"] = true, ["multiCandidate"] = true, ["nms"] = true,
                ["timeout"] = true, ["computeBudget"] = true, ["visualization"] = true,
                ["failureReason"] = true, ["coordinateFrame"] = true,
                ["inlierCount"] = true, ["occlusionRatio"] = true,
                ["descriptorCheck"] = true, ["crossCheck"] = true, ["lowTextureDiagnostics"] = true,
                ["repeatedTextureWarning"] = true, ["repeatability"] = true,
                ["featureVisualization"] = true, ["featureBounds"] = true
            }
        };
    }

    private static IReadOnlyList<MatchingCandidateInfo> BuildCandidateInfos(
        IReadOnlyList<MatchOutcome> targets, MatchOutcome outcome, out double secondBestScore)
    {
        secondBestScore = 0;
        var list = new List<MatchingCandidateInfo>();
        if (targets.Count > 0)
        {
            for (var index = 0; index < targets.Count; index++)
            {
                var target = targets[index];
                list.Add(new MatchingCandidateInfo(index, target.X, target.Y, target.AngleDeg, target.Scale,
                    target.InlierRatio, Accepted: true, Reason: "accepted",
                    Extra: new Dictionary<string, object?>
                    {
                        ["inlierCount"] = target.InlierCount,
                        ["inlierRatio"] = target.InlierRatio,
                        ["reprojRmsPx"] = target.ReprojRmsPx,
                        ["repeatability"] = target.Repeatability,
                        ["hasGeometry"] = target.HasGeometry
                    }));
            }
            if (targets.Count > 1)
                secondBestScore = targets.Skip(1).Max(target => target.InlierRatio);
        }
        else if (outcome.HasGeometry)
        {
            list.Add(new MatchingCandidateInfo(0, outcome.X, outcome.Y, outcome.AngleDeg, outcome.Scale,
                outcome.InlierRatio, Accepted: false, Reason: outcome.Reason,
                Extra: new Dictionary<string, object?>
                {
                    ["inlierCount"] = outcome.InlierCount,
                    ["inlierRatio"] = outcome.InlierRatio,
                    ["reprojRmsPx"] = outcome.ReprojRmsPx,
                    ["repeatability"] = outcome.Repeatability
                }));
        }
        return list;
    }

    private static List<VisionOverlay> BuildOverlays(IReadOnlyList<MatchOutcome> targets)
    {
        var overlays = new List<VisionOverlay>();
        for (var index = 0; index < targets.Count; index++)
        {
            var target = targets[index];
            if (!target.HasGeometry) continue;
            overlays.Add(new($"feature-match-{index}", VisionOverlayType.Polygon,
                Points: target.Quad.Select(point => new VisionOverlayPoint(point.X, point.Y)).ToArray(),
                Label: $"s={target.InlierRatio:0.###} in={target.InlierCount}", Stroke: "#52c41a", StrokeWidth: 2));
            overlays.Add(new($"feature-match-{index}-center", VisionOverlayType.Point,
                X: target.X, Y: target.Y, Stroke: "#52c41a", StrokeWidth: 3));
        }
        return overlays;
    }

    private static NodeExecutorResult BuildBudgetFailureResult(
        VisionImage scene, NodeDefinition node, Options options, string reason, MatchingBudget budget,
        double elapsedMs, string templateSource, string? templateAssetId, int? templateAssetVersion,
        int templateWidth, int templateHeight, string templateFingerprint, CancellationToken cancellationToken)
    {
        var coordinateFrame = scene.CoordinateFrame;
        var descriptorType = DescriptorTypeName(options.Detector);
        var image = VisionImage.Own(scene.Mat.Clone());
        return NodeOutputContracts.CreateOwnedResult(image, () =>
        {
            var diagnostics = CoordinateValidation.Diagnostics("match.feature",
                ("detector", options.Detector), ("descriptorType", descriptorType),
                ("templateSource", templateSource),
                ("templateAssetId", templateAssetId), ("templateAssetVersion", templateAssetVersion),
                ("templateWidth", templateWidth), ("templateHeight", templateHeight),
                ("templateFingerprint", templateFingerprint), ("found", false), ("reason", reason),
                ("lowTexture", false), ("lowTextureReason", "none"),
                ("timeoutMs", budget.TimeoutMs), ("computeBudgetMs", budget.ComputeBudgetMs),
                ("elapsedMs", elapsedMs));
            var outputs = new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(image),
                ["found"] = VisionValue.Boolean(false), ["score"] = VisionValue.Double(0),
                ["matchCount"] = VisionValue.Integer(0), ["candidateMatchCount"] = VisionValue.Integer(0),
                ["inlierCount"] = VisionValue.Integer(0), ["inlierRatio"] = VisionValue.Double(0),
                ["templateKeypoints"] = VisionValue.Integer(0), ["sceneKeypoints"] = VisionValue.Integer(0),
                ["keypointCount"] = VisionValue.Integer(0), ["descriptorType"] = VisionValue.String(descriptorType),
                ["repeatability"] = VisionValue.Double(0),
                ["repeatedTextureWarning"] = VisionValue.Boolean(false),
                ["repeatedTextureReason"] = VisionValue.String("none"),
                ["lowTexture"] = VisionValue.Boolean(false), ["lowTextureReason"] = VisionValue.String("none"),
                ["keypointsJson"] = VisionValue.String("[]"),
                ["targetCount"] = VisionValue.Integer(0), ["targetsJson"] = VisionValue.String("[]"),
                ["diagnostics"] = VisionValue.String(diagnostics)
            };
            var summary = new Dictionary<string, object?>
            {
                ["detector"] = options.Detector, ["descriptorType"] = descriptorType,
                ["templateSource"] = templateSource,
                ["templateAssetId"] = templateAssetId, ["templateAssetVersion"] = templateAssetVersion,
                ["templateWidth"] = templateWidth, ["templateHeight"] = templateHeight,
                ["templateFingerprint"] = templateFingerprint,
                ["found"] = false, ["reason"] = reason,
                ["keypointCount"] = 0, ["candidateMatchCount"] = 0, ["repeatability"] = 0d,
                ["repeatedTextureWarning"] = false, ["repeatedTextureReason"] = "none",
                ["lowTexture"] = false, ["lowTextureReason"] = "none",
                ["timeoutMs"] = budget.TimeoutMs, ["computeBudgetMs"] = budget.ComputeBudgetMs,
                ["elapsedMs"] = elapsedMs, ["algorithmBackend"] = "opencv", ["matchingBackend"] = "opencv",
                ["diagnostics"] = diagnostics
            };
            MatchingContract.Apply(outputs, summary, BuildContractReport(node, options, "opencv", coordinateFrame,
                elapsedMs, budget, Math.Max(options.MinInlierRatio, options.MinScore), 0, 0, 0, reason, [], 0,
                0, "image", new Dictionary<string, object?>
                {
                    ["templateFingerprint"] = templateFingerprint,
                    ["descriptorType"] = descriptorType,
                    ["keypointCount"] = 0,
                    ["candidateMatchCount"] = 0,
                    ["repeatability"] = 0d,
                    ["repeatedTextureWarning"] = false,
                    ["repeatedTextureReason"] = "none",
                    ["lowTexture"] = false,
                    ["lowTextureReason"] = "none"
                }));
            return new NodeExecutorResult(outputs, summary, []);
        }, cancellationToken);
    }

    private static NodeExecutorResult BuildEarlyFailureResult(
        Mat sceneMat, NodeDefinition node, Options options, MatchingBudget budget, double elapsedMs,
        string coordinateFrame, string reason, string lowTextureReason, string descriptorType,
        int sceneKeypointCount, int templateKeypointCount,
        string templateSource, string? templateAssetId, int? templateAssetVersion,
        int templateWidth, int templateHeight, string templateFingerprint,
        string? descriptorDetail, CancellationToken cancellationToken)
    {
        var image = VisionImage.Own(sceneMat.Clone());
        return NodeOutputContracts.CreateOwnedResult(image, () =>
        {
            var lowTexture = lowTextureReason != "none";
            var keypointCount = sceneKeypointCount + templateKeypointCount;
            var diagnostics = CoordinateValidation.Diagnostics("match.feature",
                ("detector", options.Detector),
                ("descriptorType", descriptorType),
                ("descriptorCheck", reason == "descriptor-type-mismatch" ? "mismatch" : "ok"),
                ("descriptorDetail", descriptorDetail),
                ("templateSource", templateSource),
                ("templateAssetId", templateAssetId),
                ("templateAssetVersion", templateAssetVersion),
                ("templateWidth", templateWidth), ("templateHeight", templateHeight),
                ("templateFingerprint", templateFingerprint),
                ("acceptanceGate", $"inliers>={options.MinInliers};ratio>={options.MinInlierRatio};rms<={options.MaxReprojErrorPx}"),
                ("minFeatures", options.MinFeatures),
                ("crossCheck", options.CrossCheck),
                ("ransacMaxIterations", options.RansacMaxIterations),
                ("ransacConfidence", options.RansacConfidence),
                ("found", false),
                ("reason", reason),
                ("sceneKeypoints", sceneKeypointCount),
                ("templateKeypoints", templateKeypointCount),
                ("keypointCount", keypointCount),
                ("lowTexture", lowTexture),
                ("lowTextureReason", lowTextureReason),
                ("timeoutMs", budget.TimeoutMs), ("computeBudgetMs", budget.ComputeBudgetMs),
                ("elapsedMs", elapsedMs));
            var outputs = new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(image),
                ["found"] = VisionValue.Boolean(false), ["score"] = VisionValue.Double(0),
                ["matchCount"] = VisionValue.Integer(0), ["candidateMatchCount"] = VisionValue.Integer(0),
                ["inlierCount"] = VisionValue.Integer(0), ["inlierRatio"] = VisionValue.Double(0),
                ["templateKeypoints"] = VisionValue.Integer(templateKeypointCount),
                ["sceneKeypoints"] = VisionValue.Integer(sceneKeypointCount),
                ["keypointCount"] = VisionValue.Integer(keypointCount),
                ["descriptorType"] = VisionValue.String(descriptorType),
                ["repeatability"] = VisionValue.Double(0),
                ["repeatedTextureWarning"] = VisionValue.Boolean(false),
                ["repeatedTextureReason"] = VisionValue.String("none"),
                ["lowTexture"] = VisionValue.Boolean(lowTexture),
                ["lowTextureReason"] = VisionValue.String(lowTextureReason),
                ["keypointsJson"] = VisionValue.String("[]"),
                ["targetCount"] = VisionValue.Integer(0), ["targetsJson"] = VisionValue.String("[]"),
                ["diagnostics"] = VisionValue.String(diagnostics)
            };
            var summary = new Dictionary<string, object?>
            {
                ["detector"] = options.Detector,
                ["descriptorType"] = descriptorType,
                ["templateSource"] = templateSource,
                ["templateAssetId"] = templateAssetId, ["templateAssetVersion"] = templateAssetVersion,
                ["templateWidth"] = templateWidth, ["templateHeight"] = templateHeight,
                ["templateFingerprint"] = templateFingerprint,
                ["acceptanceGate"] = $"inliers>={options.MinInliers};ratio>={options.MinInlierRatio};rms<={options.MaxReprojErrorPx}",
                ["minFeatures"] = options.MinFeatures,
                ["crossCheck"] = options.CrossCheck,
                ["ransacMaxIterations"] = options.RansacMaxIterations,
                ["ransacConfidence"] = options.RansacConfidence,
                ["found"] = false, ["reason"] = reason,
                ["sceneKeypoints"] = sceneKeypointCount,
                ["templateKeypoints"] = templateKeypointCount,
                ["keypointCount"] = keypointCount,
                ["candidateMatchCount"] = 0,
                ["repeatability"] = 0d,
                ["repeatedTextureWarning"] = false,
                ["repeatedTextureReason"] = "none",
                ["lowTexture"] = lowTexture,
                ["lowTextureReason"] = lowTextureReason,
                ["timeoutMs"] = budget.TimeoutMs, ["computeBudgetMs"] = budget.ComputeBudgetMs,
                ["elapsedMs"] = elapsedMs, ["algorithmBackend"] = "opencv", ["matchingBackend"] = "opencv",
                ["diagnostics"] = diagnostics
            };
            MatchingContract.Apply(outputs, summary, BuildContractReport(node, options, "opencv", coordinateFrame,
                elapsedMs, budget, Math.Max(options.MinInlierRatio, options.MinScore), 0, 0, 0, reason, [], 0,
                0, "image", new Dictionary<string, object?>
                {
                    ["templateFingerprint"] = templateFingerprint,
                    ["descriptorType"] = descriptorType,
                    ["descriptorCheck"] = reason == "descriptor-type-mismatch" ? "mismatch" : "ok",
                    ["descriptorDetail"] = descriptorDetail,
                    ["keypointCount"] = keypointCount,
                    ["candidateMatchCount"] = 0,
                    ["repeatability"] = 0d,
                    ["repeatedTextureWarning"] = false,
                    ["repeatedTextureReason"] = "none",
                    ["lowTexture"] = lowTexture,
                    ["lowTextureReason"] = lowTextureReason,
                    ["sceneKeypoints"] = sceneKeypointCount,
                    ["templateKeypoints"] = templateKeypointCount
                }));
            return new NodeExecutorResult(outputs, summary, []);
        }, cancellationToken);
    }

    private static (bool Warning, string Reason) DetectRepeatedTexture(
        Options options, MatchOutcome outcome, IReadOnlyList<MatchOutcome> targets)
    {
        if (targets.Count > 1 && outcome.InlierRatio > 0)
        {
            var runnerUp = targets.Skip(1).Max(target => target.InlierRatio);
            if (runnerUp >= outcome.InlierRatio * 0.8)
                return (true, "similar-multiple-targets");
        }
        if (outcome.MatchCount >= Math.Max(options.MinMatches, 30) && outcome.InlierRatio < 0.3)
            return (true, "low-inlier-ratio");
        if (!outcome.Found && outcome.MatchCount >= Math.Max(options.MinMatches, 30)
            && outcome.Reason is "ratio-test-failed" or "ransac-unreliable:inlier-ratio-low" or "ransac-unreliable:too-few-inliers")
            return (true, "ambiguous-matches");
        if (outcome.Found && outcome.MatchCount >= 60 && outcome.InlierRatio < 0.5
            && outcome.ReprojRmsPx > options.RansacReprojThresholdPx * 1.2)
            return (true, "noisy-inlier-distribution");
        return (false, "none");
    }

    private static string ComputeLowTextureReason(Options options, MatchOutcome outcome,
        int sceneKeypointCount, int templateKeypointCount)
    {
        if (outcome.Reason.Contains("no-scene-keypoints", StringComparison.Ordinal)) return "no-scene-keypoints";
        if (outcome.Reason.Contains("no-template-keypoints", StringComparison.Ordinal)) return "no-template-keypoints";
        if (options.MinFeatures > 0 && sceneKeypointCount < options.MinFeatures) return "scene-keypoints-below-min";
        if (options.MinFeatures > 0 && templateKeypointCount < options.MinFeatures) return "template-keypoints-below-min";
        if (outcome.Reason.StartsWith("feature-insufficient", StringComparison.Ordinal)) return "insufficient-features";
        if (!outcome.Found && outcome.Reason == "ratio-test-failed"
            && Math.Min(sceneKeypointCount, templateKeypointCount) < Math.Max(options.MinFeatures, 50))
            return "too-few-matches";
        return "none";
    }

    private static string BuildKeypointsJson(KeyPoint[] keypoints)
    {
        var capped = keypoints.Length > 5000 ? keypoints.Take(5000).ToArray() : keypoints;
        return JsonSerializer.Serialize(capped.Select(keypoint => new
        {
            x = keypoint.Pt.X,
            y = keypoint.Pt.Y,
            size = keypoint.Size,
            angle = keypoint.Angle,
            response = keypoint.Response
        }));
    }

    private static Options ReadOptions(NodeExecutionContext context, NodeDefinition node)
    {
        var detector = node.GetString("detector", "sift").Trim().ToLowerInvariant();
        if (detector is not ("sift" or "orb" or "akaze"))
            throw new InvalidOperationException("match.feature detector must be sift, orb or akaze.");

        var maxFeatures = node.GetInt("maxFeatures", 2000);
        if (maxFeatures is < 100 or > 20000)
            throw new InvalidOperationException("match.feature maxFeatures must be within 100..20000.");

        var minFeatures = node.GetInt("minFeatures", 0);
        if (minFeatures is < 0 or > 20000)
            throw new InvalidOperationException("match.feature minFeatures must be within 0..20000; 0 disables the lower bound.");
        if (minFeatures > maxFeatures)
            throw new InvalidOperationException(
                $"match.feature minFeatures ({minFeatures}) must not exceed maxFeatures ({maxFeatures}).");

        var crossCheck = node.GetBool("crossCheck", false);

        var ransacMaxIterations = node.GetInt("ransacMaxIterations", 2000);
        if (ransacMaxIterations is < 100 or > 20000)
            throw new InvalidOperationException("match.feature ransacMaxIterations must be within 100..20000.");

        var ransacConfidence = node.GetDouble("ransacConfidence", 0.99);
        if (!double.IsFinite(ransacConfidence) || ransacConfidence is < 0.5 or > 0.9999)
            throw new InvalidOperationException("match.feature ransacConfidence must be finite and within 0.5..0.9999.");

        var contrastThreshold = node.GetDouble("contrastThreshold", 0.04);
        if (!double.IsFinite(contrastThreshold) || contrastThreshold is < 0.001 or > 1)
            throw new InvalidOperationException("match.feature contrastThreshold must be finite and within 0.001..1.");

        var matchRatio = node.GetDouble("matchRatio", 0.75);
        if (!double.IsFinite(matchRatio) || matchRatio is < 0 or > 0.95)
            throw new InvalidOperationException("match.feature matchRatio must be finite and within 0..0.95; 0 disables the ratio test.");

        var transformType = node.GetString("transformType", "similarity").Trim().ToLowerInvariant();
        if (transformType is not ("similarity" or "affine" or "homography"))
            throw new InvalidOperationException("match.feature transformType must be similarity, affine or homography.");

        var ransacReprojThresholdPx = node.GetDouble("ransacReprojThresholdPx", 3);
        if (!double.IsFinite(ransacReprojThresholdPx) || ransacReprojThresholdPx is < 0.1 or > 50)
            throw new InvalidOperationException("match.feature ransacReprojThresholdPx must be finite and within 0.1..50.");

        var minMatches = node.GetInt("minMatches", 8);
        if (minMatches is < 3 or > 500)
            throw new InvalidOperationException("match.feature minMatches must be within 3..500.");

        var minInliers = node.GetInt("minInliers", 6);
        if (minInliers is < 3 or > 500)
            throw new InvalidOperationException("match.feature minInliers must be within 3..500.");

        var minInlierRatio = node.GetDouble("minInlierRatio", 0.2);
        if (!double.IsFinite(minInlierRatio) || minInlierRatio is < 0 or > 1)
            throw new InvalidOperationException("match.feature minInlierRatio must be finite and within 0..1.");

        var maxReprojErrorPx = node.GetDouble("maxReprojErrorPx", 5);
        if (!double.IsFinite(maxReprojErrorPx) || maxReprojErrorPx is < 0 or > 100)
            throw new InvalidOperationException("match.feature maxReprojErrorPx must be finite and within 0..100 (0 disables the RMS gate).");

        var angleRangeDeg = node.GetDouble("angleRangeDeg", 180);
        if (!double.IsFinite(angleRangeDeg) || angleRangeDeg is < 0 or > 180)
            throw new InvalidOperationException("match.feature angleRangeDeg must be finite and within 0..180; 180 disables the gate.");

        var scaleMinPercent = node.GetDouble("scaleMinPercent", 50);
        var scaleMaxPercent = node.GetDouble("scaleMaxPercent", 200);
        if (!double.IsFinite(scaleMinPercent) || scaleMinPercent is < 10 or > 400)
            throw new InvalidOperationException("match.feature scaleMinPercent must be finite and within 10..400.");
        if (!double.IsFinite(scaleMaxPercent) || scaleMaxPercent is < 10 or > 400)
            throw new InvalidOperationException("match.feature scaleMaxPercent must be finite and within 10..400.");
        if (scaleMinPercent > scaleMaxPercent)
            throw new InvalidOperationException(
                $"match.feature scaleMinPercent ({scaleMinPercent}) must not exceed scaleMaxPercent ({scaleMaxPercent}).");

        var pyramidLevels = node.GetInt("pyramidLevels", 0);
        if (pyramidLevels is < 0 or > 8)
            throw new InvalidOperationException("match.feature pyramidLevels must be within 0 (detector default) and 8.");

        var minScore = node.GetDouble("minScore", 0);
        if (!double.IsFinite(minScore) || minScore is < 0 or > 1)
            throw new InvalidOperationException("match.feature minScore must be finite and within 0..1.");

        var duplicateOverlapThreshold = node.GetDouble("duplicateOverlapThreshold", 0);
        if (!double.IsFinite(duplicateOverlapThreshold) || duplicateOverlapThreshold is < 0 or > 1)
            throw new InvalidOperationException("match.feature duplicateOverlapThreshold must be finite and within 0..1.");

        var sceneRoi = context.TryGetValue("roi", out var roiValue)
            ? roiValue.Require<VisionRoi>("roi")
            : node.GetRoi("roi");
        var templateRoi = node.GetRoi("templateRoi");

        return new Options(detector, maxFeatures, contrastThreshold, matchRatio, transformType,
            ransacReprojThresholdPx, minMatches, minInliers, minInlierRatio, maxReprojErrorPx, angleRangeDeg,
            scaleMinPercent, scaleMaxPercent, pyramidLevels, minScore, sceneRoi, templateRoi,
            minFeatures, crossCheck, ransacMaxIterations, ransacConfidence);
    }

    // ---------------------------------------------------------------- 图像准备

    public void ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
    {
        if (!connectedInputs.Contains("template") && !string.IsNullOrWhiteSpace(node.GetString("templateAssetId", "")))
            _ = ReadPinnedTemplateVersion(node);
    }

    private static int ReadPinnedTemplateVersion(NodeDefinition node)
    {
        var version = node.GetInt("templateAssetVersion", 0);
        if (version <= 0)
            throw new InvalidOperationException("match.feature requires a positive templateAssetVersion when using a template asset.");
        return version;
    }

    private static (Mat Image, string Source, string? AssetId, int? AssetVersion, int Width, int Height, string Fingerprint) AcquireTemplateGray(NodeExecutionContext context, NodeDefinition node)
    {
        Mat gray;
        string source;
        string? assetId = null;
        int? assetVersion = null;
        if (context.TryGetValue("template", out _))
        {
            // RequireImage 同时兼容引擎自有 VisionImage 与插件传入的 IVisionImage（借出 Mat）。
            var template = context.RequireImage("template");
            gray = ToGray8(template.Mat, "template");
            source = "input-port";
        }
        else if (!string.IsNullOrWhiteSpace(node.GetString("templateAssetId", "")))
        {
            assetId = node.GetString("templateAssetId", "").Trim();
            assetVersion = ReadPinnedTemplateVersion(node);
            using var assetImage = MatchingTemplateAsset.Load(context, node, assetId, assetVersion.Value, ImreadModes.Unchanged);
            gray = ToGray8(assetImage, "template");
            source = "asset";
        }
        else
        {
            var path = node.GetString("templatePath", string.Empty).Trim();
            if (path.Length == 0)
                throw new InvalidOperationException("match.feature requires a connected template image or templatePath.");
            using var fileImage = Cv2.ImRead(System.IO.Path.GetFullPath(path), ImreadModes.Grayscale);
            if (fileImage.Empty())
                throw new InvalidOperationException($"match.feature could not read templatePath '{path}'.");
            gray = ToGray8(fileImage, "template");
            source = "file";
        }

        var width = gray.Width;
        var height = gray.Height;
        var bytes = new byte[checked((int)(gray.Total() * gray.ElemSize()))];
        Marshal.Copy(gray.Data, bytes, 0, bytes.Length);
        var identity = source == "asset" ? $"{source}:{assetId}:v{assetVersion}:{width}x{height}" : $"{source}:{width}x{height}";
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity + ":" + Convert.ToHexString(SHA256.HashData(bytes)))));
        return (gray, source, assetId, assetVersion, width, height, fingerprint);
    }

    // ---------------------------------------------------------------- 匹配

    // ---------------------------------------------------------------- 输出组装

    /// <summary>逐目标位姿/变换/得分的结构化列表（targetsJson），供下游循环与统计消费。</summary>
    private static string BuildTargetsJson(IReadOnlyList<MatchOutcome> targets)
        => JsonSerializer.Serialize(targets.Select((target, index) => new
        {
            index,
            x = target.X,
            y = target.Y,
            angle = target.AngleDeg,
            scale = target.Scale,
            score = target.InlierRatio,
            inlierCount = target.InlierCount,
            inlierRatio = target.InlierRatio,
            candidateMatchCount = target.CandidateMatchCount,
            repeatability = target.Repeatability,
            reprojRmsPx = target.ReprojRmsPx,
            boundingBox = new
            {
                x = target.BoundingBox.X,
                y = target.BoundingBox.Y,
                width = target.BoundingBox.Width,
                height = target.BoundingBox.Height
            },
            templateToScene = new[]
            {
                new[] { target.Matrix[0], target.Matrix[1], target.Matrix[2] },
                new[] { target.Matrix[3], target.Matrix[4], target.Matrix[5] },
                new[] { target.Matrix[6], target.Matrix[7], target.Matrix[8] }
            }
        }));

    private static IReadOnlyList<VisionDetection> BuildDetections(IReadOnlyList<MatchOutcome> outcomes)
    {
        var detections = new List<VisionDetection>(outcomes.Count);
        foreach (var outcome in outcomes) detections.AddRange(BuildDetections(outcome));
        return detections;
    }

    private static IReadOnlyList<VisionDetection> BuildDetections(MatchOutcome outcome)
    {
        if (!outcome.HasGeometry) return [];

        var box = outcome.BoundingBox;
        var area = outcome.RotatedArea;
        var perimeter = outcome.RotatedPerimeter;
        var circularity = perimeter > 0 && area > 0 ? 4 * Math.PI * area / (perimeter * perimeter) : 0;
        var centreX = box.X + box.Width / 2;
        var centreY = box.Y + box.Height / 2;
        return
        [
            new VisionDetection(
                0, box.X, box.Y, box.Width, box.Height, area, perimeter, circularity,
                new VisionCircle(centreX, centreY, Math.Sqrt(box.Width * box.Width + box.Height * box.Height) / 2),
                box,
                outcome.Found ? outcome.InlierRatio : null,
                null)
        ];
    }


}
