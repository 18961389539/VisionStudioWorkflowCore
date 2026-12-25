using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// Managed chamfer shape matching for match.shape engine=managedChamfer|chamfer (explicit opt-in; never auto).
/// Model: Canny contour points of the template (templateRoi rectangle crop if
/// given) with Sobel gradient normals for polarity. Scene: Canny edges → chamfer
/// distance transform + optional gradient maps → coarse-to-fine search.
/// Polarity: ignorePolarity=false requires scene gradient to agree with the
/// rotated model normal (Sobel direction); ignorePolarity=true matches either side.
/// Clutter: when clutterRoi is set, unexplained scene-edge fraction in that ROI
/// becomes clutterScore; maxClutterScore rejects; scoreUsingClutter multiplies.
/// Depth vs PatMax/HALCON: managed chamfer now includes pyramid coarse-to-fine,
/// continuous parabolic angle/scale refine, XLD-ish contour snap along normals,
/// Sobel polarity and unexplained-edge clutter. Still short of PatMax feature
/// vectors, trained clutter models, and full HALCON XLD least-squares deformation.
/// </summary>
internal static class ManagedShapeMatch
{
    public static NodeExecutorResult Execute(NodeExecutionContext context, NodeDefinition node, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var source = context.RequireImage("image");
        if (source.Mat.Empty()) throw new InvalidOperationException("Matching requires a non-empty scene image.");

        var low = Math.Clamp(node.GetDouble("chamferCannyLow", 50), 0, 255);
        var high = Math.Clamp(node.GetDouble("chamferCannyHigh", 150), 0, 255);
        if (low > high) throw new InvalidOperationException("chamferCannyLow must be <= chamferCannyHigh.");
        var maxPoints = Math.Clamp(node.GetInt("chamferMaxModelPoints", 240), 16, 2000);
        var templateRoi = node.GetRoi("templateRoi");

        // 模板特征按内容缓存（2026-12-01）：解码/Canny/Sobel/模型点构建此前每次执行都重做，
        // 而这些结果只取决于模板像素与 Canny 阈值、模型点数、templateRoi。
        ChamferTemplateModel template;
        if (context.TryGetValue("template", out _))
            template = ChamferTemplateModels.GetOrBuild(context.RequireImage("template").Mat, low, high, maxPoints, templateRoi);
        else
        {
            var path = node.GetString("templatePath", string.Empty).Trim();
            if (path.Length == 0)
                throw new InvalidOperationException("Managed chamfer matching requires a connected template or templatePath (trained native models are not used by this engine).");
            template = ChamferTemplateModels.GetOrBuildFromFile(path, low, high, maxPoints, templateRoi);
        }

        var polarityMode = JLVisionMatching.ResolveShapePolarityMode(node);
        var negativePolarity = polarityMode == "negative";
        var ignoreGlobalPolarity = polarityMode == "bidirectional";
        var ignorePolarity = polarityMode == "local";
        var polarityModeLabel = polarityMode switch
        {
            "negative" => "negative_polarity",
            "bidirectional" => "ignore_polarity",
            "local" => "ignore_local_polarity",
            _ => "use_polarity"
        };
        var model = negativePolarity
            ? template.Points.Select(point => point with { Nx = -point.Nx, Ny = -point.Ny }).ToArray()
            : template.Points;
        var orientedCount = template.OrientedPointCount;
        var modelMetrics = template.Metrics;
        var templateWidth = template.Width;
        var templateHeight = template.Height;
        var originX = (templateWidth - 1) / 2d;
        var originY = (templateHeight - 1) / 2d;

        using var sceneGray = Gray(source.Mat);
        using var sceneEdges = new Mat(); JLVisionOperators.Canny(sceneGray, sceneEdges, low, high);
        if (node.GetRoi("searchRoi") is { Type: VisionRoiType.Rectangle } searchRoi)
        {
            using var mask = new Mat(sceneEdges.Size(), MatType.CV_8UC1, Scalar.All(0));
            Cv2.Rectangle(mask, new Rect((int)(searchRoi.X ?? 0), (int)(searchRoi.Y ?? 0), (int)(searchRoi.Width ?? 0), (int)(searchRoi.Height ?? 0)), Scalar.All(255), -1);
            using var masked = new Mat(); sceneEdges.CopyTo(masked, mask); masked.CopyTo(sceneEdges);
        }

        var minContrast = Math.Clamp(node.GetDouble("minContrast", 5), 0, 255);
        var polarityCosine = Math.Clamp(node.GetDouble("chamferPolarityCosine", 0.0), -1, 1);
        var clutterRoi = node.GetRoi("clutterRoi");
        var clutterEnabled = clutterRoi is { Type: VisionRoiType.Rectangle };
        var clutterContrast = Math.Clamp(node.GetDouble("clutterContrast", minContrast), 1, 255);
        if (clutterEnabled && clutterContrast < minContrast)
            throw new InvalidOperationException("Clutter Contrast must be at least the Minimum Feature Contrast used for polarity gradients.");
        var maxClutterScore = Math.Clamp(node.GetDouble("maxClutterScore", .2), 0, 1);
        var scoreUsingClutter = node.GetBool("scoreUsingClutter", false);
        if (scoreUsingClutter && !clutterEnabled)
            throw new InvalidOperationException("Score Using Clutter requires a Clutter ROI for the managed chamfer engine.");

        using var sceneGx = new Mat(); using var sceneGy = new Mat();
        MatchingGeometryAlgorithms.ComputeSobelGradients32F(sceneGray, sceneGx, sceneGy);
        var gradX = ToDoubleGrid(sceneGx); var gradY = ToDoubleGrid(sceneGy);

        var edgeMask = EdgeMask(sceneEdges);
        token.ThrowIfCancellationRequested();
        var dist = ChamferShapeMatching.DistanceTransform(edgeMask, token);
        var angleMin = Math.Clamp(node.GetDouble("searchAngleStartDeg", -180), -180, 180);
        var angleMax = Math.Clamp(node.GetDouble("searchAngleEndDeg", 180), -180, 180);
        if (angleMin > angleMax) throw new InvalidOperationException("searchAngleStartDeg must be <= searchAngleEndDeg for managed chamfer matching.");
        var scaleMinPct = Math.Clamp(node.GetDouble("searchScaleMinPercent", 100), 10, 400);
        var scaleMaxPct = Math.Clamp(node.GetDouble("searchScaleMaxPercent", 100), 10, 400);
        if (scaleMinPct > scaleMaxPct) throw new InvalidOperationException("searchScaleMinPercent must be <= searchScaleMaxPercent for managed chamfer matching.");

        var clutterRect = clutterEnabled
            ? new Rect((int)(clutterRoi!.X ?? 0), (int)(clutterRoi.Y ?? 0), (int)(clutterRoi.Width ?? 0), (int)(clutterRoi.Height ?? 0))
            : default;
        var requestedPyramid = node.GetInt("pyramidLevels", 0);
        var pyramidLevels = Math.Clamp(requestedPyramid <= 0 ? 1 : requestedPyramid, 1, 4);
        // Extra pyramid levels only refine seeds (Search never coarsens CoarseStride).
        var subpixel = node.GetBool("subpixel", true);
        var continuousRefine = subpixel && node.GetBool("chamferContinuousRefine", true);
        var xldSnap = subpixel && node.GetBool("chamferXldSnap", true);
        var qualityTolerancePx = Math.Clamp(node.GetDouble("qualityTolerancePx", 2.5), 0.5, 20);
        var maxOcclusionRatio = Math.Clamp(node.GetDouble("maxOcclusionRatio", 1), 0, 1);
        var maxDeformationPx = Math.Clamp(node.GetInt("maxDeformationPx", 0), 0, 32);
        var rejectFalseMatches = node.GetBool("rejectFalseMatches", true);
        var minValidEdgeRatio = Math.Clamp(node.GetDouble("minValidEdgeRatio", 0.2), 0, 1);
        var minGradientConsistency = Math.Clamp(node.GetDouble("minGradientConsistency", 0.3), 0, 1);
        var maxBackgroundCompetition = Math.Clamp(node.GetDouble("maxBackgroundCompetition", 0.85), 0, 1);
        var sortBy = node.GetString("sortBy", "calibratedScore").Trim().ToLowerInvariant();
        var minScore = Math.Clamp(node.GetDouble("minScore", .6), 0, 1);
        var options = new ChamferShapeMatching.Options(
            AngleMinDeg: angleMin, AngleMaxDeg: angleMax,
            AngleStepDeg: Math.Clamp(node.GetDouble("chamferAngleStepDeg", 5), 0.5, 30),
            ScaleMin: scaleMinPct / 100,
            ScaleMax: scaleMaxPct / 100,
            ScaleStep: Math.Clamp(node.GetDouble("chamferScaleStepPercent", 10), 1, 50) / 100,
            MinScore: minScore,
            MaxTargets: Math.Clamp(node.GetInt("maxTargets", 5), 1, 100),
            MinCenterDistance: Math.Max(0, node.GetDouble("minCenterDistance", 20)),
            TolerancePx: Math.Clamp(node.GetDouble("chamferTolerancePx", 2.5), 0.5, 10),
            MaxModelPoints: maxPoints,
            IgnorePolarity: ignorePolarity,
            PolarityCosine: polarityCosine,
            MinGradient: ignorePolarity ? 0 : minContrast,
            IgnoreGlobalPolarity: ignoreGlobalPolarity,
            ClutterEnabled: clutterEnabled,
            MaxClutterScore: maxClutterScore,
            ScoreUsingClutter: scoreUsingClutter,
            ClutterTolerancePx: Math.Clamp(node.GetDouble("chamferTolerancePx", 2.5), 0.5, 10) * 1.5,
            ClutterRoiX: clutterRect.X, ClutterRoiY: clutterRect.Y,
            ClutterRoiWidth: clutterRect.Width, ClutterRoiHeight: clutterRect.Height,
            PyramidLevels: pyramidLevels,
            ContinuousPoseRefine: continuousRefine,
            XldContourSnap: xldSnap,
            SubpixelRefine: subpixel,
            MaxDeformationPx: maxDeformationPx);

        var suppressed = new List<ChamferShapeMatching.SuppressedHit>();
        var rawHits = ChamferShapeMatching.Search(dist, model, options, edgeMask, gradX, gradY, suppressed, token);
        var effectiveQualityTol = qualityTolerancePx + maxDeformationPx;
        var evaluated = new List<(ChamferShapeMatching.Hit Hit, ManagedShapeQuality Quality, double CalibratedScore, double Confidence)>(rawHits.Count);
        foreach (var rawHit in rawHits)
        {
            var quality = EvaluateQuality(template.Points, rawHit, edgeMask, dist, gradX, gradY,
                sceneGray.Width, sceneGray.Height, effectiveQualityTol, Math.Max(1d, minContrast),
                effectiveQualityTol * 1.5, token);
            if (maxOcclusionRatio < 1 && quality.OccludedPointRatio > maxOcclusionRatio)
            {
                suppressed.Add(new ChamferShapeMatching.SuppressedHit(rawHit, "max-occlusion-ratio"));
                continue;
            }
            if (rejectFalseMatches)
            {
                if (minContrast > 0 && quality.ValidEdgePointRatio < minValidEdgeRatio)
                {
                    suppressed.Add(new ChamferShapeMatching.SuppressedHit(rawHit, "low-contrast"));
                    continue;
                }
                if (!ignorePolarity && !ignoreGlobalPolarity && orientedCount >= 8 &&
                    (rawHit.PolarityMatchFraction < 0.6 || (rawHit.PolarityMatchFraction < 0.72 && quality.GradientConsistency < 0.80)))
                {
                    suppressed.Add(new ChamferShapeMatching.SuppressedHit(rawHit, "texture-only-false-match"));
                    continue;
                }
                if (orientedCount >= 8 && (quality.GradientConsistency < minGradientConsistency || (quality.LocalScore < 0.22 && quality.GradientConsistency < 0.75)))
                {
                    suppressed.Add(new ChamferShapeMatching.SuppressedHit(rawHit, "texture-only-false-match"));
                    continue;
                }
                if (quality.BackgroundCompetition > (clutterEnabled ? Math.Max(maxBackgroundCompetition, maxClutterScore) : maxBackgroundCompetition))
                {
                    suppressed.Add(new ChamferShapeMatching.SuppressedHit(rawHit, "high-clutter-false-match"));
                    continue;
                }
            }
            var qualityFactor = orientedCount >= 8
                ? Math.Clamp(0.45 * quality.EdgeCoverage + 0.30 * quality.GradientConsistency + 0.25 * (1d - quality.BackgroundCompetition), 0d, 1d)
                : Math.Clamp(0.65 * quality.EdgeCoverage + 0.35 * (1d - quality.BackgroundCompetition), 0d, 1d);
            var defPenalty = maxDeformationPx > 0
                ? Math.Exp(-0.15 * Math.Max(0d, rawHit.MeasuredDeformationPx - 1d) / Math.Max(1d, maxDeformationPx))
                : 1d;
            var calibratedScore = Math.Clamp(rawHit.Score * (0.7 + 0.3 * qualityFactor) * defPenalty, 0d, 1d);
            var confidence = minScore >= 1d - 1e-9
                ? (calibratedScore >= minScore ? 1d : 0d)
                : Math.Clamp((calibratedScore - minScore) / Math.Max(1e-9, 1d - minScore), 0d, 1d);
            var enrichedHit = rawHit with
            {
                OcclusionRatio = quality.OccludedPointRatio,
                CalibratedScore = calibratedScore,
                Confidence = confidence
            };
            evaluated.Add((enrichedHit, quality, calibratedScore, confidence));
        }

        var ranked = sortBy switch
        {
            "position" or "rowfirst" => evaluated
                .OrderBy(item => item.Hit.Y).ThenBy(item => item.Hit.X)
                .ThenByDescending(item => item.CalibratedScore).ToList(),
            "score" => evaluated
                .OrderByDescending(item => item.Hit.Score)
                .ThenBy(item => item.Hit.Y).ThenBy(item => item.Hit.X).ToList(),
            _ => evaluated
                .OrderByDescending(item => item.CalibratedScore)
                .ThenByDescending(item => item.Confidence)
                .ThenBy(item => item.Hit.Y).ThenBy(item => item.Hit.X).ToList()
        };

        var hits = ranked.Select(item => item.Hit).ToList();
        var qualityList = ranked.Select(item => item.Quality).ToList();
        var bestQuality = qualityList.Count > 0 ? qualityList[0] : default;
        var candidateList = new List<Dictionary<string, object?>>(hits.Count);
        for (var index = 0; index < hits.Count; index++)
        {
            var quality = qualityList[index];
            candidateList.Add(new Dictionary<string, object?>
            {
                ["index"] = index, ["rank"] = index + 1,
                ["x"] = hits[index].X, ["y"] = hits[index].Y,
                ["angle"] = hits[index].AngleDeg, ["scale"] = hits[index].Scale,
                ["score"] = hits[index].Score,
                ["calibratedScore"] = hits[index].CalibratedScore,
                ["confidence"] = hits[index].Confidence,
                ["occlusionRatio"] = quality.OccludedPointRatio,
                ["measuredDeformation"] = hits[index].MeasuredDeformationPx,
                ["reason"] = "accepted",
                ["edgeCoverage"] = quality.EdgeCoverage,
                ["validEdgePointRatio"] = quality.ValidEdgePointRatio,
                ["gradientConsistency"] = quality.GradientConsistency,
                ["shapeOverlap"] = quality.ShapeOverlap,
                ["occludedPointRatio"] = quality.OccludedPointRatio,
                ["backgroundCompetition"] = quality.BackgroundCompetition,
                ["localScore"] = quality.LocalScore
            });
        }
        var suppressedCandidates = new List<Dictionary<string, object?>>(suppressed.Count);
        for (var index = 0; index < suppressed.Count; index++)
            suppressedCandidates.Add(new Dictionary<string, object?>
            {
                ["candidateIndex"] = hits.Count + index, ["x"] = suppressed[index].Hit.X, ["y"] = suppressed[index].Hit.Y,
                ["angleDeg"] = suppressed[index].Hit.AngleDeg, ["scale"] = suppressed[index].Hit.Scale,
                ["score"] = suppressed[index].Hit.Score, ["reason"] = suppressed[index].Reason
            });
        var allCandidates = hits.Select((hit, index) => (Hit: hit, Index: index))
            .Concat(suppressed.Select((item, index) => (Hit: item.Hit, Index: hits.Count + index)))
            .OrderByDescending(item => item.Hit.Score).ThenBy(item => item.Index).ToList();
        var secondBestScore = 0d;
        if (allCandidates.Count > 0)
        {
            var best = allCandidates[0];
            foreach (var other in allCandidates.Skip(1))
            {
                if (other.Index == best.Index) continue;
                if (Math.Abs(other.Hit.X - best.Hit.X) <= 1.0 && Math.Abs(other.Hit.Y - best.Hit.Y) <= 1.0 &&
                    Math.Abs(VisionTransform2D.NormalizeAngleDeg(other.Hit.AngleDeg - best.Hit.AngleDeg)) <= 0.1 &&
                    Math.Abs(other.Hit.Scale - best.Hit.Scale) <= 0.01) continue;
                secondBestScore = other.Hit.Score;
                break;
            }
        }

        var outputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(source.CloneOwned()),
            ["found"] = VisionValue.Boolean(hits.Count > 0),
            ["score"] = VisionValue.Double(hits.Count > 0 ? hits[0].Score : 0),
            ["calibratedScore"] = VisionValue.Double(hits.Count > 0 ? hits[0].CalibratedScore : 0),
            ["measuredDeformation"] = VisionValue.Double(hits.Count > 0 ? hits[0].MeasuredDeformationPx : 0),
            ["maxDeformationPx"] = VisionValue.Double(maxDeformationPx),
            ["scale"] = VisionValue.Double(hits.Count > 0 ? hits[0].Scale : 1),
            ["scaleX"] = VisionValue.Double(hits.Count > 0 ? hits[0].Scale : 1),
            ["scaleY"] = VisionValue.Double(hits.Count > 0 ? hits[0].Scale : 1),
            ["count"] = VisionValue.Integer(hits.Count),
            ["detections"] = VisionValue.Detections(hits.Select((hit, i) => Detection(i, hit, templateWidth, templateHeight)).ToArray()),
            ["suppressedCount"] = VisionValue.Integer(suppressed.Count),
            ["suppressionReasonsJson"] = VisionValue.String(System.Text.Json.JsonSerializer.Serialize(suppressed)),
            ["modelPointCount"] = VisionValue.Integer(model.Length),
            ["orientedModelPointCount"] = VisionValue.Integer(orientedCount),
            ["polarityMode"] = VisionValue.String(polarityModeLabel),
            ["polarityModeResolved"] = VisionValue.String(polarityMode),
            ["subpixel"] = VisionValue.Boolean(subpixel),
            ["subpixelMethod"] = VisionValue.String(subpixel ? "parabolic_xy+continuous_angle_scale+xld_normal_snap" : "none"),
            ["edgeCoverage"] = VisionValue.Double(hits.Count > 0 ? bestQuality.EdgeCoverage : 0),
            ["validEdgePointRatio"] = VisionValue.Double(hits.Count > 0 ? bestQuality.ValidEdgePointRatio : 0),
            ["gradientConsistency"] = VisionValue.Double(hits.Count > 0 ? bestQuality.GradientConsistency : 0),
            ["shapeOverlap"] = VisionValue.Double(hits.Count > 0 ? bestQuality.ShapeOverlap : 0),
            ["occludedPointRatio"] = VisionValue.Double(hits.Count > 0 ? bestQuality.OccludedPointRatio : 0),
            ["occlusionRatio"] = VisionValue.Double(hits.Count > 0 ? bestQuality.OccludedPointRatio : 0),
            ["backgroundCompetition"] = VisionValue.Double(hits.Count > 0 ? bestQuality.BackgroundCompetition : 0),
            ["localScore"] = VisionValue.Double(hits.Count > 0 ? bestQuality.LocalScore : 0),
            ["globalScore"] = VisionValue.Double(hits.Count > 0 ? hits[0].Score : 0),
            ["coverageScore"] = VisionValue.Double(hits.Count > 0 ? hits[0].CoverageScore : 0),
            ["distanceScore"] = VisionValue.Double(hits.Count > 0 ? hits[0].DistanceScore : 0),
            ["pyramidLevels"] = VisionValue.Integer(pyramidLevels),
            ["angleRefineDeltaDeg"] = VisionValue.Double(hits.Count > 0 ? hits[0].AngleRefineDeltaDeg : 0),
            ["scaleRefineDelta"] = VisionValue.Double(hits.Count > 0 ? hits[0].ScaleRefineDelta : 0),
            ["xldSnapDeltaPx"] = VisionValue.Double(hits.Count > 0 ? hits[0].XldSnapDeltaPx : 0),
            ["modelMeanRadiusPx"] = VisionValue.Double(modelMetrics.MeanRadiusPx),
            ["modelMeanNormalMagnitude"] = VisionValue.Double(modelMetrics.MeanNormalMagnitude)
        };
        if (clutterEnabled)
        {
            outputs["clutterScore"] = VisionValue.Double(hits.Count > 0 ? hits[0].ClutterScore : 0);
            if (scoreUsingClutter) outputs["nativeScore"] = VisionValue.Double(hits.Count > 0 ? hits[0].NativeScore : 0);
        }
        if (hits.Count > 0)
        {
            var b = hits[0];
            outputs["x"] = VisionValue.Double(b.X); outputs["y"] = VisionValue.Double(b.Y);
            outputs["angle"] = VisionValue.Double(b.AngleDeg);
            outputs["center"] = VisionValue.Point(new(b.X, b.Y));
            outputs["pose"] = VisionValue.Pose(new(b.X, b.Y, b.AngleDeg));
            var det = Detection(0, b, templateWidth, templateHeight);
            outputs["rectangle"] = VisionValue.Rectangle(det.BoundingBox);
            outputs["polarityMatchFraction"] = VisionValue.Double(b.PolarityMatchFraction);
            outputs["coverageScore"] = VisionValue.Double(b.CoverageScore);
            outputs["distanceScore"] = VisionValue.Double(b.DistanceScore);
        }
        var overlays = new List<VisionOverlay>();
        foreach (var (hit, i) in hits.Select((h, i) => (h, i)))
        {
            var corners = Corners(hit, templateWidth, templateHeight, originX, originY);
            overlays.Add(new($"chamfer-match-{i}", VisionOverlayType.Polygon, Points: corners.Select(p => new VisionOverlayPoint(p.X, p.Y)).ToArray(),
                Label: $"chamfer s={hit.Score:0.###} cov={hit.Coverage:0.##} pol={hit.PolarityMatchFraction:0.##} clut={hit.ClutterScore:0.##}", Stroke: "#52c41a", StrokeWidth: 2));
            overlays.Add(new($"chamfer-match-{i}-center", VisionOverlayType.Point, X: hit.X, Y: hit.Y, Stroke: "#52c41a", StrokeWidth: 3));
        }
        if (clutterEnabled)
            overlays.Add(new("chamfer-clutter-roi", VisionOverlayType.Rectangle, X: clutterRect.X, Y: clutterRect.Y, Width: clutterRect.Width, Height: clutterRect.Height, Stroke: "#fa541c", StrokeWidth: 1));

        var summary = new Dictionary<string, object?>
        {
            ["found"] = hits.Count > 0, ["accepted"] = hits.Count, ["algorithmBackend"] = "managed",
            ["suppressedCount"] = suppressed.Count, ["suppressionReasons"] = suppressed,
            ["suppressedCandidates"] = suppressedCandidates,
            ["candidateList"] = candidateList,
            ["rawCandidateCount"] = hits.Count + suppressed.Count,
            ["secondBestScore"] = secondBestScore,
            ["ambiguity"] = hits.Count > 0 && hits[0].Score > 1e-12 ? Math.Clamp(secondBestScore / hits[0].Score, 0, 1) : 0d,
            ["inlierCount"] = hits.Count > 0 ? (long)Math.Round(hits[0].CoverageScore * model.Length) : 0L,
            ["overlapMetric"] = "center-distance in scene pixels; maxOverlap is native-only",
            ["minCenterDistanceUnit"] = "scene-pixels",
            ["score"] = hits.Count > 0 ? hits[0].Score : 0d, ["bestScore"] = hits.Count > 0 ? hits[0].Score : 0d,
            ["calibratedScore"] = hits.Count > 0 ? hits[0].CalibratedScore : 0d,
            ["measuredDeformation"] = hits.Count > 0 ? hits[0].MeasuredDeformationPx : 0d,
            ["maxDeformationPx"] = (double)maxDeformationPx,
            ["reason"] = hits.Count > 0 ? "none" : (suppressed.Count > 0 ? suppressed[^1].Reason : "score-below-threshold"),
            ["modelPoints"] = model.Length, ["orientedModelPoints"] = orientedCount,
            ["templateEdgePoints"] = template.RawPointCount,
            ["polarityMode"] = polarityModeLabel,
            ["polarityModeResolved"] = polarityMode,
            ["ignorePolarity"] = ignorePolarity,
            ["polarityMatchFraction"] = hits.Count > 0 ? hits[0].PolarityMatchFraction : (double?)null,
            ["coverage"] = hits.Count > 0 ? hits[0].Coverage : 0d,
            ["coverageScore"] = hits.Count > 0 ? hits[0].CoverageScore : (double?)null,
            ["distanceScore"] = hits.Count > 0 ? hits[0].DistanceScore : (double?)null,
            ["edgeCoverage"] = hits.Count > 0 ? bestQuality.EdgeCoverage : (double?)null,
            ["validEdgePointRatio"] = hits.Count > 0 ? bestQuality.ValidEdgePointRatio : (double?)null,
            ["gradientConsistency"] = hits.Count > 0 ? bestQuality.GradientConsistency : (double?)null,
            ["shapeOverlap"] = hits.Count > 0 ? bestQuality.ShapeOverlap : (double?)null,
            ["occludedPointRatio"] = hits.Count > 0 ? bestQuality.OccludedPointRatio : (double?)null,
            ["occlusionRatio"] = hits.Count > 0 ? bestQuality.OccludedPointRatio : (double?)null,
            ["backgroundCompetition"] = hits.Count > 0 ? bestQuality.BackgroundCompetition : (double?)null,
            ["localScore"] = hits.Count > 0 ? bestQuality.LocalScore : (double?)null,
            ["globalScore"] = hits.Count > 0 ? hits[0].Score : (double?)null,
            ["meanEdgeDistancePx"] = hits.Count > 0 ? hits[0].MeanDistancePx : (double?)null,
            ["clutterEnabled"] = clutterEnabled,
            ["clutterScore"] = clutterEnabled && hits.Count > 0 ? hits[0].ClutterScore : (double?)null,
            ["scoreUsingClutter"] = scoreUsingClutter,
            ["maxClutterScore"] = clutterEnabled ? maxClutterScore : (double?)null,
            ["matchedAngle"] = hits.Count > 0 ? hits[0].AngleDeg : (double?)null,
            ["matchedScale"] = hits.Count > 0 ? hits[0].Scale : (double?)null,
            ["pyramidLevels"] = pyramidLevels,
            ["continuousPoseRefine"] = continuousRefine,
            ["xldContourSnap"] = xldSnap,
            ["angleRefineDeltaDeg"] = hits.Count > 0 ? hits[0].AngleRefineDeltaDeg : (double?)null,
            ["scaleRefineDelta"] = hits.Count > 0 ? hits[0].ScaleRefineDelta : (double?)null,
            ["xldSnapDeltaPx"] = hits.Count > 0 ? hits[0].XldSnapDeltaPx : (double?)null,
            ["modelMeanRadiusPx"] = modelMetrics.MeanRadiusPx,
            ["modelMeanNormalMagnitude"] = modelMetrics.MeanNormalMagnitude,
            ["subpixel"] = subpixel,
            ["subpixelMethod"] = subpixel ? "parabolic_xy+continuous_angle_scale+xld_normal_snap" : "none",
            ["maxOcclusionRatio"] = maxOcclusionRatio,
            ["qualityTolerancePx"] = qualityTolerancePx,
            ["limits"] = "pyramid+continuous angle/scale refine+XLD-ish normal snap; Sobel polarity (not PatMax features); unexplained-edge clutter (not native clutter model); no full HALCON XLD LS deformation"
        };
        return new(outputs, summary, overlays);
    }

    private static VisionDetection Detection(int index, ChamferShapeMatching.Hit hit, int tw, int th)
    {
        var corners = Corners(hit, tw, th, (tw - 1) / 2d, (th - 1) / 2d);
        var left = corners.Min(p => p.X); var top = corners.Min(p => p.Y);
        var w = Math.Max(1, corners.Max(p => p.X) - left); var h = Math.Max(1, corners.Max(p => p.Y) - top);
        var box = new VisionRectangle2D(left, top, w, h);
        return new(index, left, top, w, h, w * h, 2 * (w + h), 0, new(hit.X, hit.Y, Math.Sqrt(w * w + h * h) / 2), box, hit.Score);
    }

    private static (double X, double Y)[] Corners(ChamferShapeMatching.Hit hit, int tw, int th, double ox, double oy)
    {
        var rad = hit.AngleDeg * Math.PI / 180; var cos = Math.Cos(rad); var sin = Math.Sin(rad);
        return new[] { (0d, 0d), (tw - 1d, 0d), (tw - 1d, th - 1d), (0d, th - 1d) }
            .Select(p => (hit.X + (cos * (p.Item1 - ox) + sin * (p.Item2 - oy)) * hit.Scale,
                          hit.Y + (-sin * (p.Item1 - ox) + cos * (p.Item2 - oy)) * hit.Scale)).ToArray();
    }

    internal static Mat Gray(Mat source)
    {
        var gray = new Mat();
        if (source.Channels() == 1) source.CopyTo(gray); else JLVisionOperators.CvtColor(source, gray, source.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        return gray;
    }

    internal static List<ChamferShapeMatching.ModelPoint> OrientedEdgePoints(Mat edges, Mat gx, Mat gy, double originX, double originY)
    {
        edges.GetArray(out byte[] data);
        gx.GetArray(out float[] gxData); gy.GetArray(out float[] gyData);
        var points = new List<ChamferShapeMatching.ModelPoint>();
        var height = edges.Height; var width = edges.Width;
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            if (data[y * width + x] == 0) continue;
            var fx = gxData[y * width + x]; var fy = gyData[y * width + x];
            var mag = Math.Sqrt(fx * fx + fy * fy);
            var nx = mag > 1e-3 ? fx / mag : 0d;
            var ny = mag > 1e-3 ? fy / mag : 0d;
            points.Add(new(x - originX, y - originY, nx, ny));
        }
        return points;
    }

    private static double[,] ToDoubleGrid(Mat mat)
    {
        mat.GetArray(out float[] data);
        var height = mat.Height; var width = mat.Width;
        var grid = new double[height, width];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
            grid[y, x] = data[y * width + x];
        return grid;
    }

    private static bool[,] EdgeMask(Mat edges)
    {
        edges.GetArray(out byte[] data); var height = edges.Height; var width = edges.Width;
        var mask = new bool[height, width];
        for (var y = 0; y < height; y++) for (var x = 0; x < width; x++) mask[y, x] = data[y * width + x] > 0;
        return mask;
    }

    private readonly record struct ManagedShapeQuality(
        double EdgeCoverage,
        double ValidEdgePointRatio,
        double GradientConsistency,
        double ShapeOverlap,
        double OccludedPointRatio,
        double BackgroundCompetition,
        double LocalScore,
        double DistanceScore);

    /// <summary>
    /// 与原生引擎同口径的形状质量指标：edgeCoverage = 落在 qualityTolerancePx 内的模型点占比；
    /// validEdgePointRatio = 覆盖率内且场景梯度幅值有效的模型点占比；
    /// gradientConsistency = 有效点上模型法向与场景梯度方向 |cos| 的均值；
    /// shapeOverlap = 覆盖且 |cos| >= 0.5 的模型点占比；occludedPointRatio = 1 - edgeCoverage；
    /// backgroundCompetition = 匹配框附近无法被模型轮廓解释的场景边缘占比；
    /// localScore = 逐点 1-distance/tolerance 与方向一致性的均值。
    /// </summary>
    private static ManagedShapeQuality EvaluateQuality(
        IReadOnlyList<ChamferShapeMatching.ModelPoint> model,
        ChamferShapeMatching.Hit hit,
        bool[,] edgeMask,
        double[,] dist,
        double[,] gradX,
        double[,] gradY,
        int width,
        int height,
        double tolerancePx,
        double minGradient,
        double explanationTolerancePx,
        CancellationToken token)
    {
        if (model.Count == 0) return default;
        var rad = hit.AngleDeg * Math.PI / 180;
        var cos = Math.Cos(rad); var sin = Math.Sin(rad);
        var scale = Math.Max(1e-6, hit.Scale);
        var tolerance = Math.Max(0.1, tolerancePx);
        var gradientThreshold = Math.Max(1e-6, minGradient);
        double covered = 0, valid = 0, orientationSum = 0, orientationCount = 0, overlap = 0, localSum = 0, distanceSum = 0;
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        for (var index = 0; index < model.Count; index++)
        {
            if ((index & 0x3F) == 0) token.ThrowIfCancellationRequested();
            var point = model[index];
            var px = hit.X + (cos * point.X + sin * point.Y) * scale;
            var py = hit.Y + (-sin * point.X + cos * point.Y) * scale;
            if (px < minX) minX = px;
            if (px > maxX) maxX = px;
            if (py < minY) minY = py;
            if (py > maxY) maxY = py;
            var xi = (int)Math.Round(px);
            var yi = (int)Math.Round(py);
            if ((uint)xi >= (uint)width || (uint)yi >= (uint)height) continue;
            var distance = dist[yi, xi];
            var isCovered = distance <= tolerance;
            var proximity = isCovered ? Math.Clamp(1d - distance / tolerance, 0, 1) : 0d;
            if (isCovered)
            {
                covered++;
                distanceSum += distance;
            }
            var gx = gradX[yi, xi]; var gy = gradY[yi, xi];
            var gradientMagnitude = Math.Sqrt(gx * gx + gy * gy);
            var hasGradient = gradientMagnitude >= gradientThreshold;
            if (isCovered && hasGradient) valid++;
            var orientation = 0.5;
            if (isCovered && hasGradient && point.HasNormal && gradientMagnitude > 1e-6)
            {
                var nx = cos * point.Nx + sin * point.Ny;
                var ny = -sin * point.Nx + cos * point.Ny;
                var normalLength = Math.Sqrt(nx * nx + ny * ny);
                if (normalLength > 1e-9)
                {
                    nx /= normalLength; ny /= normalLength;
                    var absDot = Math.Abs((nx * gx + ny * gy) / gradientMagnitude);
                    orientation = absDot;
                    orientationSum += absDot;
                    orientationCount++;
                    if (absDot >= 0.5) overlap++;
                }
            }
            else if (isCovered && hasGradient)
            {
                overlap++;
            }
            localSum += proximity * (0.5 + 0.5 * orientation);
        }
        var count = model.Count;
        var edgeCoverage = covered / count;
        var validEdgePointRatio = valid / count;
        var gradientConsistency = orientationCount > 0 ? orientationSum / orientationCount : 0d;
        var shapeOverlap = overlap / count;
        var occludedPointRatio = Math.Clamp(1d - edgeCoverage, 0, 1);
        var localScore = localSum / count;
        var meanDistance = covered > 0 ? distanceSum / covered : tolerance * 4;
        var distanceScore = Math.Exp(-meanDistance / Math.Max(0.1, tolerance)) * edgeCoverage;
        var backgroundCompetition = 0d;
        if (double.IsFinite(minX) && double.IsFinite(minY) && explanationTolerancePx > 0)
        {
            var boxX = Math.Clamp((int)Math.Floor(minX - explanationTolerancePx), 0, width);
            var boxY = Math.Clamp((int)Math.Floor(minY - explanationTolerancePx), 0, height);
            var boxX1 = Math.Clamp((int)Math.Ceiling(maxX + explanationTolerancePx) + 1, 0, width);
            var boxY1 = Math.Clamp((int)Math.Ceiling(maxY + explanationTolerancePx) + 1, 0, height);
            var boxWidth = boxX1 - boxX;
            var boxHeight = boxY1 - boxY;
            if (boxWidth > 0 && boxHeight > 0)
                backgroundCompetition = ChamferShapeMatching.MeasureClutter(edgeMask, model, hit.X, hit.Y, hit.AngleDeg, scale,
                    explanationTolerancePx, boxX, boxY, boxWidth, boxHeight);
        }
        return new ManagedShapeQuality(edgeCoverage, validEdgePointRatio, gradientConsistency, shapeOverlap,
            occludedPointRatio, backgroundCompetition, localScore, distanceScore);
    }
}

/// <summary>模板特征（Canny 边缘点 + Sobel 法向 + 缩放后的模型点）的只读结果，可在多次执行间共享。</summary>
internal sealed record ChamferTemplateModel(
    ChamferShapeMatching.ModelPoint[] Points,
    int Width,
    int Height,
    int RawPointCount,
    int OrientedPointCount,
    (int PointCount, int OrientedCount, double MeanRadiusPx, double MeanNormalMagnitude) Metrics);

/// <summary>
/// 模板特征缓存（2026-12-01）。模板解码、Canny、Sobel 与模型点构建此前每次执行都重做，
/// 但这些结果只取决于模板像素 + Canny 阈值 + 模型点数 + templateRoi：
/// <list type="bullet">
/// <item>文件模板按 (完整路径, 最后写入时间, 长度) 记忆，命中时连读盘和解码都省掉；</item>
/// <item>连接模板按 (尺寸, 类型, 像素 SHA-256) 记忆，同一 Mat 实例的指纹另有弱引用记忆，避免循环里重复哈希；</item>
/// <item>参数变化自然生成新 key；LRU 限制常驻模型数量。</item>
/// </list>
/// </summary>
internal static class ChamferTemplateModels
{
    private const int Capacity = 8;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, LinkedListNode<Entry>> Entries = new(StringComparer.Ordinal);
    private static readonly LinkedList<Entry> Order = new();
    private static readonly ConditionalWeakTable<Mat, string> MatIdentities = new();

    public static ChamferTemplateModel GetOrBuild(Mat template, double low, double high, int maxPoints, VisionRoi? roi)
    {
        var content = MatIdentities.GetValue(template, static mat => ContentIdentity(mat));
        var identity = $"{content}|{low:R}|{high:R}|{maxPoints}|{RoiKey(roi)}";
        return GetOrBuild(identity, () => Build(template, low, high, maxPoints, roi));
    }

    public static ChamferTemplateModel GetOrBuildFromFile(string path, double low, double high, int maxPoints, VisionRoi? roi)
    {
        var fullPath = Path.GetFullPath(path);
        var file = new FileInfo(fullPath);
        if (!file.Exists) throw new InvalidOperationException($"Template image '{fullPath}' could not be loaded.");
        var identity = FormattableString.Invariant(
            $"file|{fullPath}|{file.LastWriteTimeUtc.Ticks}|{file.Length}|{low:R}|{high:R}|{maxPoints}|{RoiKey(roi)}");
        return GetOrBuild(identity, () =>
        {
            using var image = Cv2.ImRead(fullPath, ImreadModes.Grayscale);
            if (image.Empty()) throw new InvalidOperationException($"Template image '{fullPath}' could not be loaded.");
            return Build(image, low, high, maxPoints, roi);
        });
    }

    private static ChamferTemplateModel GetOrBuild(string identity, Func<ChamferTemplateModel> build)
    {
        lock (Gate)
        {
            if (Entries.TryGetValue(identity, out var cached))
            {
                Touch(cached);
                return cached.Value.Model;
            }
        }

        // 构建放在锁外：Canny/Sobel 是确定性的，并发重复构建只会产生等价结果（后写覆盖先写）。
        var model = build();

        lock (Gate)
        {
            if (Entries.TryGetValue(identity, out var raced))
            {
                Touch(raced);
                return raced.Value.Model;
            }

            var node = Order.AddLast(new Entry(identity, model));
            Entries[identity] = node;
            while (Order.Count > Capacity && Order.First is { } oldest)
            {
                Order.RemoveFirst();
                Entries.Remove(oldest.Value.Key);
            }
            return model;
        }
    }

    private static void Touch(LinkedListNode<Entry> node)
    {
        Order.Remove(node);
        Order.AddLast(node);
    }

    private static ChamferTemplateModel Build(Mat template, double low, double high, int maxPoints, VisionRoi? roi)
    {
        using var grayFull = ManagedShapeMatch.Gray(template);
        var crop = new Rect(0, 0, grayFull.Width, grayFull.Height);
        if (roi is { Type: VisionRoiType.Rectangle })
        {
            var r = new Rect((int)(roi.X ?? 0), (int)(roi.Y ?? 0), (int)(roi.Width ?? 0), (int)(roi.Height ?? 0)) & crop;
            if (r.Width <= 0 || r.Height <= 0) throw new InvalidOperationException("templateRoi does not overlap the template image.");
            crop = r;
        }

        using var gray = new Mat(grayFull, crop);
        using var edges = new Mat(); JLVisionOperators.Canny(gray, edges, low, high);
        var originX = (gray.Width - 1) / 2d; var originY = (gray.Height - 1) / 2d;
        using var gx = new Mat(); using var gy = new Mat();
        MatchingGeometryAlgorithms.ComputeSobelGradients32F(gray, gx, gy);
        var rawPoints = ManagedShapeMatch.OrientedEdgePoints(edges, gx, gy, originX, originY);
        var model = ChamferShapeMatching.BuildModel(rawPoints, maxPoints);
        if (model.Length < 8)
            throw new InvalidOperationException($"Managed chamfer model needs at least 8 template edge points, found {model.Length}. Lower the Canny thresholds or use a template with stronger contours.");

        var orientedCount = model.Count(p => p.HasNormal);
        var metrics = ChamferShapeMatching.ModelMetrics(model);
        return new ChamferTemplateModel(model, gray.Width, gray.Height, rawPoints.Count, orientedCount, metrics);
    }

    private static string RoiKey(VisionRoi? roi)
    {
        if (roi is not { Type: VisionRoiType.Rectangle } rectangle) return "roi:none";
        return FormattableString.Invariant($"roi:{rectangle.X}:{rectangle.Y}:{rectangle.Width}:{rectangle.Height}");
    }

    private static string ContentIdentity(Mat mat)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(header, mat.Width);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], mat.Height);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], mat.Type().Value);
        hash.AppendData(header);

        using var packed = mat.IsContinuous() ? null : mat.Clone();
        var buffer = packed ?? mat;
        var bytes = new byte[checked((int)(buffer.Total() * buffer.ElemSize()))];
        Marshal.Copy(buffer.Data, bytes, 0, bytes.Length);
        hash.AppendData(bytes);
        return "mat|" + Convert.ToHexString(hash.GetHashAndReset());
    }

    private sealed record Entry(string Key, ChamferTemplateModel Model);
}
