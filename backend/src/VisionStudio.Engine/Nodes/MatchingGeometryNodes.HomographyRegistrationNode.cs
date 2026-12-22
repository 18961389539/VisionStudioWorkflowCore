using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 通用单应配准（match.homography）：从点对应求 3x3 投影变换。
/// 刚体配准表达不了"四条边不构成平行四边形"的工件，这正是单应的用武之地。
/// </summary>
public sealed partial class HomographyRegistrationNode : IVisionNodeExecutor
{
    public string Type => "match.homography";
    private const int MaxPairs = 20000;

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var sourcePoints = context.Require<IReadOnlyList<VisionPoint2D>>("sourcePoints");
        var targetPoints = context.Require<IReadOnlyList<VisionPoint2D>>("targetPoints");
        if (sourcePoints.Count != targetPoints.Count)
            throw new InvalidOperationException(
                $"match.homography needs one-to-one correspondences: source has {sourcePoints.Count} points, target has {targetPoints.Count}.");
        if (sourcePoints.Count > MaxPairs)
            throw new InvalidOperationException($"match.homography correspondence budget exceeded (max {MaxPairs}).");
        foreach (var point in sourcePoints) ValidatePoint(point, "sourcePoints");
        foreach (var point in targetPoints) ValidatePoint(point, "targetPoints");

        var methodName = (node.GetString("method", "ransac") ?? "ransac").Trim().ToLowerInvariant();
        var method = methodName switch
        {
            "ransac" => HomographyMethods.Ransac,
            "usac" or "usac-default" => HomographyMethods.USAC_DEFAULT,
            "usac-magsac" or "magsac" => HomographyMethods.USAC_MAGSAC,
            "usac-fast" => HomographyMethods.USAC_FAST,
            "usac-accurate" => HomographyMethods.USAC_ACCURATE,
            "usac-prosac" => HomographyMethods.USAC_PROSAC,
            "lmeds" => HomographyMethods.LMedS,
            "least-squares" or "dlt" or "normalized-dlt" => HomographyMethods.None,
            _ => throw new InvalidOperationException("match.homography method must be ransac, usac, usac-magsac, magsac, lmeds, least-squares or dlt.")
        };
        var normalizeDlt = node.GetBool("normalizeDlt", true);
        var threshold = node.GetDouble("ransacThresholdPx", 2);
        if (!double.IsFinite(threshold) || threshold is < 0.1 or > 100)
            throw new InvalidOperationException("match.homography ransacThresholdPx must be within 0.1..100.");
        var maxIterations = node.GetInt("maxIterations", 2000);
        if (maxIterations is < 50 or > 20000)
            throw new InvalidOperationException("match.homography maxIterations must be within 50..20000.");
        var confidence = node.GetDouble("confidence", 0.995);
        if (!double.IsFinite(confidence) || confidence is < 0.5 or > 0.9999)
            throw new InvalidOperationException("match.homography confidence must be within 0.5..0.9999.");
        var minInliers = node.GetInt("minInliers", 4);
        if (minInliers < 4)
            throw new InvalidOperationException("match.homography minInliers must be at least 4.");
        var minInlierRatio = node.GetDouble("minInlierRatio", 0.2);
        if (!double.IsFinite(minInlierRatio) || minInlierRatio is < 0 or > 1)
            throw new InvalidOperationException("match.homography minInlierRatio must be within 0..1 (0 disables the gate).");
        var maxErrorPx = node.GetDouble("maxErrorPx", 0);
        var maxConditionNumber = node.GetDouble("maxConditionNumber", 1e12);
        if (!double.IsFinite(maxErrorPx) || maxErrorPx is < 0 or > 100000)
            throw new InvalidOperationException("match.homography maxErrorPx must be within 0..100000 (0 disables the rejection gate).");
        if (!double.IsFinite(maxConditionNumber) || maxConditionNumber < 0 || maxConditionNumber > 1e15)
            throw new InvalidOperationException("match.homography maxConditionNumber must be within 0..1e15 (0 disables the gate).");
        var maxPerspectiveDistortion = node.GetDouble("maxPerspectiveDistortion", 0);
        if (!double.IsFinite(maxPerspectiveDistortion) || maxPerspectiveDistortion is < 0 or > 1e9)
            throw new InvalidOperationException("match.homography maxPerspectiveDistortion must be within 0..1e9 (0 disables the gate).");
        var maxCollinearity = node.GetDouble("maxCollinearity", 0.99);
        if (!double.IsFinite(maxCollinearity) || maxCollinearity is < 0 or > 1)
            throw new InvalidOperationException("match.homography maxCollinearity must be within 0..1 (0 disables the gate).");
        var allowFlippedQuad = node.GetBool("allowFlippedQuad", false);
        var rejectOutOfBounds = node.GetBool("rejectOutOfBounds", false);
        var maxOutOfBoundsRatio = node.GetDouble("maxOutOfBoundsRatio", 0);
        if (!double.IsFinite(maxOutOfBoundsRatio) || maxOutOfBoundsRatio is < 0 or > 1)
            throw new InvalidOperationException("match.homography maxOutOfBoundsRatio must be within 0..1 (0 disables the gate).");

        var warpImage = node.GetBool("warpImage", false);
        var robotUse = node.GetBool("robotUse", false);
        var planarityConfirmed = node.GetBool("planarityConfirmed", false);
        var riskGridCols = Math.Clamp(node.GetInt("riskGridCols", 8), 2, 64);
        var riskGridRows = Math.Clamp(node.GetInt("riskGridRows", 8), 2, 64);
        var requireVerifiedRegion = node.GetBool("requireVerifiedRegion", false);
        var allowInterpolationRegion = node.GetBool("allowInterpolationRegion", false);
        IReadOnlyList<VisionPoint2D>? queryPoints = context.TryGetValue("queryPoints", out var qpValue)
            ? qpValue.Require<IReadOnlyList<VisionPoint2D>>("queryPoints")
            : null;
        if (queryPoints is not null)
            foreach (var point in queryPoints) ValidatePoint(point, "queryPoints");
        var outputWidth = node.GetInt("outputWidth", 0);
        var outputHeight = node.GetInt("outputHeight", 0);
        if ((warpImage || outputWidth != 0 || outputHeight != 0)
            && (outputWidth is < 0 or > 16384 || outputHeight is < 0 or > 16384))
            throw new InvalidOperationException("match.homography output width/height must be within 0..16384 (0 = input size).");

        VisionImage? inputImage = context.TryGetValue("image", out var imageValue) ? imageValue.Require<VisionImage>("image") : null;
        int? canvasWidth = null, canvasHeight = null;
        if (inputImage is not null)
        {
            canvasWidth = outputWidth > 0 ? outputWidth : inputImage.Width;
            canvasHeight = outputHeight > 0 ? outputHeight : inputImage.Height;
        }
        else if (outputWidth > 0 && outputHeight > 0)
        {
            canvasWidth = outputWidth;
            canvasHeight = outputHeight;
        }

        var sourceCollinearity = ComputeCollinearity(sourcePoints);
        var targetCollinearity = ComputeCollinearity(targetPoints);
        var collinearity = Math.Max(sourceCollinearity, targetCollinearity);
        var exactCollinear = IsNearlyCollinear(sourcePoints) || IsNearlyCollinear(targetPoints);
        var collinear = exactCollinear || (maxCollinearity > 0 && collinearity >= maxCollinearity - 1e-12);
        var duplicate = HasDuplicatePoints(sourcePoints) || HasDuplicatePoints(targetPoints);
        var boundsKnown = canvasWidth.HasValue && canvasHeight.HasValue;

        if (robotUse && !planarityConfirmed)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                "robot use requires explicit planarityConfirmed=true; 2D low residual cannot prove correspondences share one depth plane",
                timer,
                BaseMetrics(sourcePoints.Count, methodName, normalizeDlt, sourceCollinearity, targetCollinearity, collinearity,
                    collinear, collinear || duplicate, collinear ? "collinear-points" : duplicate ? "duplicate-points" : "none", boundsKnown),
                planarityConfirmed));
        }
        if (sourcePoints.Count < 4)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                $"homography needs at least 4 correspondences, got {sourcePoints.Count}",
                timer,
                BaseMetrics(sourcePoints.Count, methodName, normalizeDlt, sourceCollinearity, targetCollinearity, collinearity,
                    collinear, true, "too-few-points", boundsKnown),
                planarityConfirmed));
        }
        if (sourcePoints.Count < minInliers)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                $"only {sourcePoints.Count} correspondences are available (minInliers={minInliers})",
                timer,
                BaseMetrics(sourcePoints.Count, methodName, normalizeDlt, sourceCollinearity, targetCollinearity, collinearity,
                    collinear, false, "insufficient-valid-points", boundsKnown),
                planarityConfirmed));
        }
        if (duplicate)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                "duplicate or near-duplicate correspondences (degenerate point set)",
                timer,
                BaseMetrics(sourcePoints.Count, methodName, normalizeDlt, sourceCollinearity, targetCollinearity, collinearity,
                    collinear, true, "duplicate-points", boundsKnown),
                planarityConfirmed));
        }
        if (collinear)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                $"source or target points are collinear or nearly collinear (sourceCollinearity={sourceCollinearity:0.######}, targetCollinearity={targetCollinearity:0.######}, maxCollinearity={maxCollinearity:0.###})",
                timer,
                BaseMetrics(sourcePoints.Count, methodName, normalizeDlt, sourceCollinearity, targetCollinearity, collinearity,
                    true, true, "collinear-points", boundsKnown),
                planarityConfirmed));
        }

        var solution = MatchingGeometryAlgorithms.Homography(sourcePoints, targetPoints, method, threshold,
            maxIterations, confidence, minInliers, normalizeDlt, cancellationToken, out var failureReason);
        if (solution is null)
        {
            timer.Stop();
            var reason = string.IsNullOrWhiteSpace(failureReason) ? "homography solver failed" : failureReason;
            var degenerate = reason.Contains("degenerate", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("collinear", StringComparison.OrdinalIgnoreCase);
            return ValueTask.FromResult(Fail(
                reason,
                timer,
                BaseMetrics(sourcePoints.Count, methodName, normalizeDlt, sourceCollinearity, targetCollinearity, collinearity,
                    collinear, degenerate, degenerate ? "solver-degenerate" : "solver-failed", boundsKnown),
                planarityConfirmed));
        }
        var (h, inlierCount, rms, maxError, allRms, allMaxError, scaleX, scaleY, rotationDeg, skewDeg, corners, inlierMask, _) = solution;
        var inlierRatio = sourcePoints.Count > 0 ? (double)inlierCount / sourcePoints.Count : 0;
        var inlierMaskJson = JsonSerializer.Serialize(inlierMask.Select(value => value != 0 ? 1 : 0).ToArray());
        var rawConditionNumber = MatrixConditionNumber(h);
        var conditionNumber = double.IsFinite(rawConditionNumber) ? rawConditionNumber : 1e300;
        var determinant = Determinant3x3(h);
        var matrixNorm = MatrixNorm(h);
        var normalizedDet = matrixNorm > 1e-12 ? Math.Abs(determinant) / Math.Pow(matrixNorm, 3) : 0;
        var nearSingular = !double.IsFinite(rawConditionNumber) || !double.IsFinite(determinant) || normalizedDet < 1e-12;

        var minX = sourcePoints.Min(point => point.X);
        var maxX = sourcePoints.Max(point => point.X);
        var minY = sourcePoints.Min(point => point.Y);
        var maxY = sourcePoints.Max(point => point.Y);
        var sourceQuad = new[]
        {
            new VisionPoint2D(minX, minY), new VisionPoint2D(maxX, minY),
            new VisionPoint2D(maxX, maxY), new VisionPoint2D(minX, maxY)
        };
        var sourceSignedArea = SignedArea(sourceQuad);
        var targetSignedArea = SignedArea(corners);
        var sourceQuadArea = Math.Abs(sourceSignedArea);
        var targetQuadArea = Math.Abs(targetSignedArea);
        var quadrilateralFlipped = sourceSignedArea * targetSignedArea <= 0 || targetQuadArea < 1e-12;

        var wValues = sourceQuad.Select(point => h[6] * point.X + h[7] * point.Y + h[8]).ToArray();
        var minW = wValues.Min();
        var maxW = wValues.Max();
        var minAbsW = wValues.Min(value => Math.Abs(value));
        var perspectiveDistortion = minAbsW < 1e-9 || !double.IsFinite(minW) || !double.IsFinite(maxW)
            ? 1e12
            : (maxW - minW) / minAbsW;
        if (!double.IsFinite(perspectiveDistortion)) perspectiveDistortion = 1e12;
        perspectiveDistortion = Math.Min(perspectiveDistortion, 1e12);

        var overlap = ComputeOverlap(corners, canvasWidth, canvasHeight);
        var uncertainty = EstimateUncertainty(h, sourcePoints, targetPoints, inlierMask, corners);
        var spatial = ComputeSpatialCoverage(sourcePoints, targetPoints, inlierMask, canvasWidth, canvasHeight, riskGridCols, riskGridRows);
        var bidirectional = ComputeBidirectionalErrors(h, sourcePoints, targetPoints, inlierMask, out var perPointLocalErrors);
        var riskMap = BuildRiskMap(h, sourcePoints, targetPoints, inlierMask, perPointLocalErrors, threshold, canvasWidth, canvasHeight, riskGridCols, riskGridRows);
        var queryEval = queryPoints is { Count: > 0 }
            ? EvaluateQueryPoints(queryPoints, riskMap, h, sourcePoints, targetPoints, inlierMask, allowInterpolationRegion)
            : (AllVerified: true, Results: Array.Empty<QueryPointRisk>(), Json: "[]");
        var metrics = new HomographyMetrics
        {
            PointCount = sourcePoints.Count,
            InlierCount = inlierCount,
            InlierRatio = inlierRatio,
            InlierMaskJson = inlierMaskJson,
            InlierRms = rms,
            InlierMaxError = maxError,
            AllRms = allRms,
            AllMaxError = allMaxError,
            ConditionNumber = conditionNumber,
            Determinant = determinant,
            NearSingular = nearSingular,
            ScaleX = scaleX,
            ScaleY = scaleY,
            RotationDeg = rotationDeg,
            SkewDeg = skewDeg,
            PerspectiveX = h[6],
            PerspectiveY = h[7],
            PerspectiveDistortion = perspectiveDistortion,
            SourceCollinearity = sourceCollinearity,
            TargetCollinearity = targetCollinearity,
            Collinearity = collinearity,
            Collinear = collinear,
            DegeneratePointSet = false,
            DegenerateReason = "none",
            QuadrilateralFlipped = quadrilateralFlipped,
            SourceQuadArea = sourceQuadArea,
            TargetQuadArea = targetQuadArea,
            TargetQuadSignedArea = targetSignedArea,
            ImageBoundsKnown = overlap.Known,
            ValidOverlapArea = overlap.Area,
            ValidOverlapRatio = overlap.Ratio,
            OutOfBounds = overlap.OutOfBounds,
            OutOfBoundsRatio = overlap.OutOfBoundsRatio,
            ValidOverlapPolygon = overlap.PolygonJson,
            UncertaintyPx = uncertainty.MaxCornerStdPx,
            MeanCornerUncertaintyPx = uncertainty.MeanCornerStdPx,
            MaxCornerUncertaintyPx = uncertainty.MaxCornerStdPx,
            ReprojStdPx = uncertainty.ReprojStdPx,
            HomographyStdJson = uncertainty.HomographyStdJson,
            CornerUncertaintyJson = uncertainty.CornerUncertaintyJson,
            UncertaintyJson = uncertainty.UncertaintyJson,
            SourceInlierHullCoverage = spatial.SourceInlierHullCoverage,
            TargetInlierHullCoverage = spatial.TargetInlierHullCoverage,
            OccupiedGridRatio = spatial.OccupiedGridRatio,
            MaxEmptyGridRatio = spatial.MaxEmptyGridRatio,
            ExtrapolationDistance = spatial.ExtrapolationDistance,
            ForwardReprojRms = bidirectional.ForwardReprojRms,
            ForwardMaxError = bidirectional.ForwardMaxError,
            BackwardReprojRms = bidirectional.BackwardReprojRms,
            BackwardMaxError = bidirectional.BackwardMaxError,
            SymmetricTransferRms = bidirectional.SymmetricTransferRms,
            SymmetricTransferMaxError = bidirectional.SymmetricTransferMaxError,
            MaxLocalError = bidirectional.MaxLocalError,
            VerifiedRegionRatio = riskMap.VerifiedRegionRatio,
            InterpolationRegionRatio = riskMap.InterpolationRegionRatio,
            ExtrapolationRegionRatio = riskMap.ExtrapolationRegionRatio,
            HighRiskRegionRatio = riskMap.HighRiskRegionRatio,
            RiskMapJson = riskMap.RiskMapJson,
            QueryPointsInVerifiedRegion = queryEval.AllVerified,
            QueryPointsRiskJson = queryEval.Json,
            Method = methodName,
            NormalizedDlt = normalizeDlt
        };

        if (inlierCount < minInliers)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail($"only {inlierCount} inliers survived (minInliers={minInliers})", timer, metrics, planarityConfirmed));
        }
        if (minInlierRatio > 0 && inlierRatio + 1e-12 < minInlierRatio)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                $"inlier ratio {inlierRatio:0.####} is below minInlierRatio={minInlierRatio:0.####}",
                timer, metrics, planarityConfirmed));
        }
        if (!double.IsFinite(rawConditionNumber) || maxConditionNumber > 0 && rawConditionNumber > maxConditionNumber)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                $"homography matrix is near-singular or ill-conditioned: condition number {conditionNumber:0.###E+0} exceeds maxConditionNumber={maxConditionNumber:0.###E+0}",
                timer, metrics, planarityConfirmed));
        }
        if (maxErrorPx > 0 && maxError > maxErrorPx + 1e-9)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                $"maximum reprojection error {maxError:0.####} px exceeds maxErrorPx={maxErrorPx} px",
                timer, metrics, planarityConfirmed));
        }
        if (maxPerspectiveDistortion > 0 && perspectiveDistortion > maxPerspectiveDistortion + 1e-9)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                $"perspective distortion {perspectiveDistortion:0.####} exceeds maxPerspectiveDistortion={maxPerspectiveDistortion:0.####}",
                timer, metrics, planarityConfirmed));
        }
        if (quadrilateralFlipped && !allowFlippedQuad)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                $"transformed quadrilateral is flipped (sourceSignedArea={sourceSignedArea:0.###}, targetSignedArea={targetSignedArea:0.###})",
                timer, metrics, planarityConfirmed));
        }
        if (overlap.Known && rejectOutOfBounds && overlap.OutOfBounds)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                $"transformed region extends outside target image (validOverlapRatio={overlap.Ratio:0.####}, outOfBoundsRatio={overlap.OutOfBoundsRatio:0.####})",
                timer, metrics, planarityConfirmed));
        }
        if (overlap.Known && maxOutOfBoundsRatio > 0 && overlap.OutOfBoundsRatio > maxOutOfBoundsRatio + 1e-9)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                $"out-of-bounds ratio {overlap.OutOfBoundsRatio:0.####} exceeds maxOutOfBoundsRatio={maxOutOfBoundsRatio:0.####} (validOverlapRatio={overlap.Ratio:0.####})",
                timer, metrics, planarityConfirmed));
        }
        if (requireVerifiedRegion)
        {
            if (queryPoints is null || queryPoints.Count == 0)
            {
                timer.Stop();
                return ValueTask.FromResult(Fail(
                    "requireVerifiedRegion=true requires queryPoints input to validate target points inside the verified region",
                    timer, metrics, planarityConfirmed));
            }
            if (!queryEval.AllVerified)
            {
                timer.Stop();
                return ValueTask.FromResult(Fail(
                    "one or more queryPoints lie outside the verified region",
                    timer, metrics, planarityConfirmed));
            }
        }

        var transform = new VisionTransform2D(
            "source", "target", "px",
            h[0], h[1], h[2],
            h[3], h[4], h[5],
            h[6], h[7], h[8]);

        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["transform"] = VisionValue.Transform(transform),
            ["maxErrorPx"] = VisionValue.Double(maxErrorPx),
            ["corners"] = VisionValue.String(JsonSerializer.Serialize(corners.Select(point => new
            {
                x = Math.Round(point.X, 4),
                y = Math.Round(point.Y, 4)
            }))),
            ["found"] = VisionValue.Boolean(true),
            ["planarityConfirmed"] = VisionValue.Boolean(planarityConfirmed),
            ["robotSafe"] = VisionValue.Boolean(planarityConfirmed),
            ["diagnostics"] = VisionValue.String(string.Empty)
        };
        AddMetricOutputs(outputs, metrics);

        if (warpImage)
        {
            var sourceImage = inputImage ?? context.RequireImage("image");
            var width = outputWidth > 0 ? outputWidth : sourceImage.Width;
            var height = outputHeight > 0 ? outputHeight : sourceImage.Height;
            var warped = MatchingGeometryAlgorithms.Warp(sourceImage.Mat, h, width, height);
            outputs["warped"] = VisionValue.Image(VisionImage.Own(warped));
        }

        timer.Stop();
        var diagnostics = BuildDiagnostics(metrics, maxErrorPx, maxConditionNumber, warpImage, robotUse, planarityConfirmed, timer, true, null);
        outputs["diagnostics"] = VisionValue.String(diagnostics);

        var summary = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["maxErrorPx"] = maxErrorPx,
            ["maxConditionNumber"] = maxConditionNumber,
            ["robotUse"] = robotUse,
            ["planarityConfirmed"] = planarityConfirmed,
            ["robotSafe"] = planarityConfirmed,
            ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
            ["algorithmBackend"] = "opencv",
            ["diagnostics"] = diagnostics
        };
        AddMetricSummary(summary, metrics);
        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
    }

    private sealed record OverlapMetrics(bool Known, double Area, double Ratio, bool OutOfBounds, double OutOfBoundsRatio, string PolygonJson);

    private sealed record UncertaintyMetrics(
        double MaxCornerStdPx, double MeanCornerStdPx, double ReprojStdPx,
        string HomographyStdJson, string CornerUncertaintyJson, string UncertaintyJson);

    private sealed class HomographyMetrics
    {
        public int PointCount { get; init; }
        public int InlierCount { get; init; }
        public double InlierRatio { get; init; }
        public string InlierMaskJson { get; init; } = "[]";
        public double InlierRms { get; init; }
        public double InlierMaxError { get; init; }
        public double AllRms { get; init; }
        public double AllMaxError { get; init; }
        public double ConditionNumber { get; init; }
        public double Determinant { get; init; }
        public bool NearSingular { get; init; }
        public double ScaleX { get; init; }
        public double ScaleY { get; init; }
        public double RotationDeg { get; init; }
        public double SkewDeg { get; init; }
        public double PerspectiveX { get; init; }
        public double PerspectiveY { get; init; }
        public double PerspectiveDistortion { get; init; }
        public double SourceCollinearity { get; init; }
        public double TargetCollinearity { get; init; }
        public double Collinearity { get; init; }
        public bool Collinear { get; init; }
        public bool DegeneratePointSet { get; init; }
        public string DegenerateReason { get; init; } = "none";
        public bool QuadrilateralFlipped { get; init; }
        public double SourceQuadArea { get; init; }
        public double TargetQuadArea { get; init; }
        public double TargetQuadSignedArea { get; init; }
        public bool ImageBoundsKnown { get; init; }
        public double ValidOverlapArea { get; init; }
        public double ValidOverlapRatio { get; init; }
        public bool OutOfBounds { get; init; }
        public double OutOfBoundsRatio { get; init; }
        public string ValidOverlapPolygon { get; init; } = "[]";
        public double UncertaintyPx { get; init; }
        public double MeanCornerUncertaintyPx { get; init; }
        public double MaxCornerUncertaintyPx { get; init; }
        public double ReprojStdPx { get; init; }
        public string HomographyStdJson { get; init; } = "[]";
        public string CornerUncertaintyJson { get; init; } = "[]";
        public string UncertaintyJson { get; init; } = "{}";
        public double SourceInlierHullCoverage { get; init; }
        public double TargetInlierHullCoverage { get; init; }
        public double OccupiedGridRatio { get; init; }
        public double MaxEmptyGridRatio { get; init; } = 1d;
        public double ExtrapolationDistance { get; init; }
        public double ForwardReprojRms { get; init; }
        public double ForwardMaxError { get; init; }
        public double BackwardReprojRms { get; init; }
        public double BackwardMaxError { get; init; }
        public double SymmetricTransferRms { get; init; }
        public double SymmetricTransferMaxError { get; init; }
        public double MaxLocalError { get; init; }
        public double VerifiedRegionRatio { get; init; }
        public double InterpolationRegionRatio { get; init; }
        public double ExtrapolationRegionRatio { get; init; }
        public double HighRiskRegionRatio { get; init; }
        public string RiskMapJson { get; init; } = "{}";
        public bool QueryPointsInVerifiedRegion { get; init; } = true;
        public string QueryPointsRiskJson { get; init; } = "[]";
        public string Method { get; init; } = "ransac";
        public bool NormalizedDlt { get; init; }
    }

    private static bool HasDuplicatePoints(IReadOnlyList<VisionPoint2D> points)
    {
        if (points.Count < 2) return false;
        var scale = Math.Max(1e-6, Math.Max(points.Max(p => p.X) - points.Min(p => p.X), points.Max(p => p.Y) - points.Min(p => p.Y)));
        var tolerance = scale * 1e-7;
        return points.Select(point => ((long)Math.Round(point.X / tolerance), (long)Math.Round(point.Y / tolerance)))
            .GroupBy(key => key).Any(group => group.Count() > 1);
    }

    private static bool IsNearlyCollinear(IReadOnlyList<VisionPoint2D> points)
    {
        if (points.Count < 3) return true;
        var origin = points[0];
        var scale = Math.Max(1e-6, Math.Max(points.Max(p => p.X) - points.Min(p => p.X), points.Max(p => p.Y) - points.Min(p => p.Y)));
        var tolerance = scale * 1e-7;
        var direction = points.Select(point => new { X = point.X - origin.X, Y = point.Y - origin.Y })
            .OrderByDescending(vector => vector.X * vector.X + vector.Y * vector.Y).First();
        var length = Math.Sqrt(direction.X * direction.X + direction.Y * direction.Y);
        if (length <= tolerance) return true;
        // The origin defines the line and therefore always has zero distance. Only the
        // remaining points can prove that the whole set is (nearly) collinear.
        return points.Skip(1).All(point =>
            Math.Abs((point.X - origin.X) * direction.Y - (point.Y - origin.Y) * direction.X) / length <= tolerance);
    }

    private static double ComputeCollinearity(IReadOnlyList<VisionPoint2D> points)
    {
        if (points.Count < 3) return 1;
        double cx = 0, cy = 0;
        foreach (var point in points) { cx += point.X; cy += point.Y; }
        cx /= points.Count; cy /= points.Count;
        double sxx = 0, syy = 0, sxy = 0;
        foreach (var point in points)
        {
            var dx = point.X - cx;
            var dy = point.Y - cy;
            sxx += dx * dx;
            syy += dy * dy;
            sxy += dx * dy;
        }
        var trace = sxx + syy;
        var discriminant = Math.Sqrt(Math.Max(0, (sxx - syy) * (sxx - syy) + 4 * sxy * sxy));
        var maxEigen = (trace + discriminant) / 2;
        var minEigen = Math.Max(0, (trace - discriminant) / 2);
        if (!double.IsFinite(maxEigen) || maxEigen <= 1e-18) return 1;
        var ratio = Math.Sqrt(minEigen / maxEigen);
        return Math.Clamp(1 - ratio, 0, 1);
    }

    private static HomographyMetrics BaseMetrics(
        int pointCount, string methodName, bool normalizedDlt,
        double sourceCollinearity, double targetCollinearity, double collinearity,
        bool collinear, bool degenerate, string degenerateReason, bool imageBoundsKnown)
        => new()
        {
            PointCount = pointCount,
            InlierCount = 0,
            InlierRatio = 0,
            InlierMaskJson = JsonSerializer.Serialize(new int[pointCount]),
            SourceCollinearity = sourceCollinearity,
            TargetCollinearity = targetCollinearity,
            Collinearity = collinearity,
            Collinear = collinear,
            DegeneratePointSet = degenerate,
            DegenerateReason = degenerateReason,
            ImageBoundsKnown = imageBoundsKnown,
            Method = methodName,
            NormalizedDlt = normalizedDlt
        };

    private static void AddMetricOutputs(Dictionary<string, VisionValue> outputs, HomographyMetrics m)
    {
        outputs["pointCount"] = VisionValue.Integer(m.PointCount);
        outputs["validPointCount"] = VisionValue.Integer(m.PointCount);
        outputs["inlierCount"] = VisionValue.Integer(m.InlierCount);
        outputs["inlierRatio"] = VisionValue.Double(m.InlierRatio);
        outputs["inlierMask"] = VisionValue.String(m.InlierMaskJson);
        outputs["inlierMaskJson"] = VisionValue.String(m.InlierMaskJson);
        outputs["reprojRms"] = VisionValue.Double(m.InlierRms);
        outputs["reprojectionError"] = VisionValue.Double(m.InlierRms);
        outputs["reprojectionRms"] = VisionValue.Double(m.InlierRms);
        outputs["inlierReprojRms"] = VisionValue.Double(m.InlierRms);
        outputs["maxError"] = VisionValue.Double(m.InlierMaxError);
        outputs["reprojectionMaxError"] = VisionValue.Double(m.InlierMaxError);
        outputs["inlierMaxError"] = VisionValue.Double(m.InlierMaxError);
        outputs["allReprojRms"] = VisionValue.Double(m.AllRms);
        outputs["allMaxError"] = VisionValue.Double(m.AllMaxError);
        outputs["conditionNumber"] = VisionValue.Double(m.ConditionNumber);
        outputs["determinant"] = VisionValue.Double(m.Determinant);
        outputs["nearSingular"] = VisionValue.Boolean(m.NearSingular);
        outputs["scaleX"] = VisionValue.Double(m.ScaleX);
        outputs["scaleY"] = VisionValue.Double(m.ScaleY);
        outputs["rotationDeg"] = VisionValue.Double(m.RotationDeg);
        outputs["skewDeg"] = VisionValue.Double(m.SkewDeg);
        outputs["perspectiveX"] = VisionValue.Double(m.PerspectiveX);
        outputs["perspectiveY"] = VisionValue.Double(m.PerspectiveY);
        outputs["perspectiveDistortion"] = VisionValue.Double(m.PerspectiveDistortion);
        outputs["sourceCollinearity"] = VisionValue.Double(m.SourceCollinearity);
        outputs["targetCollinearity"] = VisionValue.Double(m.TargetCollinearity);
        outputs["collinearity"] = VisionValue.Double(m.Collinearity);
        outputs["collinear"] = VisionValue.Boolean(m.Collinear);
        outputs["degeneratePointSet"] = VisionValue.Boolean(m.DegeneratePointSet);
        outputs["degenerateReason"] = VisionValue.String(m.DegenerateReason);
        outputs["quadrilateralFlipped"] = VisionValue.Boolean(m.QuadrilateralFlipped);
        outputs["orientationFlipped"] = VisionValue.Boolean(m.QuadrilateralFlipped);
        outputs["sourceQuadArea"] = VisionValue.Double(m.SourceQuadArea);
        outputs["targetQuadArea"] = VisionValue.Double(m.TargetQuadArea);
        outputs["targetQuadSignedArea"] = VisionValue.Double(m.TargetQuadSignedArea);
        outputs["imageBoundsKnown"] = VisionValue.Boolean(m.ImageBoundsKnown);
        outputs["validOverlapArea"] = VisionValue.Double(m.ValidOverlapArea);
        outputs["validOverlapRatio"] = VisionValue.Double(m.ValidOverlapRatio);
        outputs["outOfBounds"] = VisionValue.Boolean(m.OutOfBounds);
        outputs["outOfBoundsRatio"] = VisionValue.Double(m.OutOfBoundsRatio);
        outputs["validOverlapPolygon"] = VisionValue.String(m.ValidOverlapPolygon);
        outputs["uncertaintyPx"] = VisionValue.Double(m.UncertaintyPx);
        outputs["meanCornerUncertaintyPx"] = VisionValue.Double(m.MeanCornerUncertaintyPx);
        outputs["maxCornerUncertaintyPx"] = VisionValue.Double(m.MaxCornerUncertaintyPx);
        outputs["reprojStdPx"] = VisionValue.Double(m.ReprojStdPx);
        outputs["homographyStdJson"] = VisionValue.String(m.HomographyStdJson);
        outputs["cornerUncertaintyJson"] = VisionValue.String(m.CornerUncertaintyJson);
        outputs["uncertaintyJson"] = VisionValue.String(m.UncertaintyJson);
        outputs["sourceInlierHullCoverage"] = VisionValue.Double(m.SourceInlierHullCoverage);
        outputs["targetInlierHullCoverage"] = VisionValue.Double(m.TargetInlierHullCoverage);
        outputs["occupiedGridRatio"] = VisionValue.Double(m.OccupiedGridRatio);
        outputs["maxEmptyGridRatio"] = VisionValue.Double(m.MaxEmptyGridRatio);
        outputs["extrapolationDistance"] = VisionValue.Double(m.ExtrapolationDistance);
        outputs["forwardReprojRms"] = VisionValue.Double(m.ForwardReprojRms);
        outputs["forwardMaxError"] = VisionValue.Double(m.ForwardMaxError);
        outputs["backwardReprojRms"] = VisionValue.Double(m.BackwardReprojRms);
        outputs["backwardMaxError"] = VisionValue.Double(m.BackwardMaxError);
        outputs["symmetricTransferRms"] = VisionValue.Double(m.SymmetricTransferRms);
        outputs["symmetricTransferMaxError"] = VisionValue.Double(m.SymmetricTransferMaxError);
        outputs["maxLocalError"] = VisionValue.Double(m.MaxLocalError);
        outputs["verifiedRegionRatio"] = VisionValue.Double(m.VerifiedRegionRatio);
        outputs["interpolationRegionRatio"] = VisionValue.Double(m.InterpolationRegionRatio);
        outputs["extrapolationRegionRatio"] = VisionValue.Double(m.ExtrapolationRegionRatio);
        outputs["highRiskRegionRatio"] = VisionValue.Double(m.HighRiskRegionRatio);
        outputs["riskMapJson"] = VisionValue.String(m.RiskMapJson);
        outputs["queryPointsInVerifiedRegion"] = VisionValue.Boolean(m.QueryPointsInVerifiedRegion);
        outputs["queryPointsRiskJson"] = VisionValue.String(m.QueryPointsRiskJson);
        outputs["method"] = VisionValue.String(m.Method);
        outputs["normalizedDlt"] = VisionValue.Boolean(m.NormalizedDlt);
    }

    private static void AddMetricSummary(Dictionary<string, object?> summary, HomographyMetrics m)
    {
        summary["method"] = m.Method;
        summary["normalizedDlt"] = m.NormalizedDlt;
        summary["pointCount"] = m.PointCount;
        summary["validPointCount"] = m.PointCount;
        summary["inlierCount"] = m.InlierCount;
        summary["inlierRatio"] = Math.Round(m.InlierRatio, 6);
        summary["inlierMask"] = m.InlierMaskJson;
        summary["reprojRms"] = Math.Round(m.InlierRms, 5);
        summary["reprojectionError"] = Math.Round(m.InlierRms, 5);
        summary["maxError"] = Math.Round(m.InlierMaxError, 5);
        summary["allReprojRms"] = Math.Round(m.AllRms, 5);
        summary["allMaxError"] = Math.Round(m.AllMaxError, 5);
        summary["conditionNumber"] = m.ConditionNumber;
        summary["determinant"] = m.Determinant;
        summary["nearSingular"] = m.NearSingular;
        summary["scaleX"] = Math.Round(m.ScaleX, 6);
        summary["scaleY"] = Math.Round(m.ScaleY, 6);
        summary["rotationDeg"] = Math.Round(m.RotationDeg, 4);
        summary["skewDeg"] = Math.Round(m.SkewDeg, 4);
        summary["perspectiveX"] = Math.Round(m.PerspectiveX, 8);
        summary["perspectiveY"] = Math.Round(m.PerspectiveY, 8);
        summary["perspectiveDistortion"] = Math.Round(m.PerspectiveDistortion, 8);
        summary["sourceCollinearity"] = Math.Round(m.SourceCollinearity, 8);
        summary["targetCollinearity"] = Math.Round(m.TargetCollinearity, 8);
        summary["collinearity"] = Math.Round(m.Collinearity, 8);
        summary["collinear"] = m.Collinear;
        summary["degeneratePointSet"] = m.DegeneratePointSet;
        summary["degenerateReason"] = m.DegenerateReason;
        summary["quadrilateralFlipped"] = m.QuadrilateralFlipped;
        summary["orientationFlipped"] = m.QuadrilateralFlipped;
        summary["sourceQuadArea"] = Math.Round(m.SourceQuadArea, 6);
        summary["targetQuadArea"] = Math.Round(m.TargetQuadArea, 6);
        summary["targetQuadSignedArea"] = Math.Round(m.TargetQuadSignedArea, 6);
        summary["imageBoundsKnown"] = m.ImageBoundsKnown;
        summary["validOverlapArea"] = Math.Round(m.ValidOverlapArea, 6);
        summary["validOverlapRatio"] = Math.Round(m.ValidOverlapRatio, 8);
        summary["outOfBounds"] = m.OutOfBounds;
        summary["outOfBoundsRatio"] = Math.Round(m.OutOfBoundsRatio, 8);
        summary["validOverlapPolygon"] = m.ValidOverlapPolygon;
        summary["uncertaintyPx"] = m.UncertaintyPx;
        summary["meanCornerUncertaintyPx"] = m.MeanCornerUncertaintyPx;
        summary["maxCornerUncertaintyPx"] = m.MaxCornerUncertaintyPx;
        summary["reprojStdPx"] = m.ReprojStdPx;
        summary["homographyStdJson"] = m.HomographyStdJson;
        summary["cornerUncertaintyJson"] = m.CornerUncertaintyJson;
        summary["uncertaintyJson"] = m.UncertaintyJson;
        summary["sourceInlierHullCoverage"] = Math.Round(m.SourceInlierHullCoverage, 6);
        summary["targetInlierHullCoverage"] = Math.Round(m.TargetInlierHullCoverage, 6);
        summary["occupiedGridRatio"] = Math.Round(m.OccupiedGridRatio, 6);
        summary["maxEmptyGridRatio"] = Math.Round(m.MaxEmptyGridRatio, 6);
        summary["extrapolationDistance"] = Math.Round(m.ExtrapolationDistance, 4);
        summary["forwardReprojRms"] = Math.Round(m.ForwardReprojRms, 5);
        summary["backwardReprojRms"] = Math.Round(m.BackwardReprojRms, 5);
        summary["symmetricTransferRms"] = Math.Round(m.SymmetricTransferRms, 5);
        summary["maxLocalError"] = Math.Round(m.MaxLocalError, 5);
        summary["verifiedRegionRatio"] = Math.Round(m.VerifiedRegionRatio, 6);
        summary["interpolationRegionRatio"] = Math.Round(m.InterpolationRegionRatio, 6);
        summary["extrapolationRegionRatio"] = Math.Round(m.ExtrapolationRegionRatio, 6);
        summary["highRiskRegionRatio"] = Math.Round(m.HighRiskRegionRatio, 6);
        summary["queryPointsInVerifiedRegion"] = m.QueryPointsInVerifiedRegion;
        summary["algorithmBackend"] = "opencv";
    }

    private string BuildDiagnostics(
        HomographyMetrics m, double maxErrorPx, double maxConditionNumber, bool warpImage,
        bool robotUse, bool planarityConfirmed, Stopwatch timer, bool found, string? reason)
        => CoordinateValidation.Diagnostics(
            Type, ("found", found), ("reason", reason), ("method", m.Method), ("normalizedDlt", m.NormalizedDlt),
            ("pointCount", m.PointCount), ("validPointCount", m.PointCount), ("inlierCount", m.InlierCount),
            ("inlierRatio", m.InlierRatio), ("inlierMask", m.InlierMaskJson),
            ("reprojRms", m.InlierRms), ("reprojectionError", m.InlierRms), ("maxError", m.InlierMaxError),
            ("allReprojRms", m.AllRms), ("allMaxError", m.AllMaxError),
            ("conditionNumber", m.ConditionNumber), ("determinant", m.Determinant), ("nearSingular", m.NearSingular),
            ("maxErrorPx", maxErrorPx), ("maxConditionNumber", maxConditionNumber),
            ("scaleX", m.ScaleX), ("scaleY", m.ScaleY), ("rotationDeg", m.RotationDeg), ("skewDeg", m.SkewDeg),
            ("perspectiveX", m.PerspectiveX), ("perspectiveY", m.PerspectiveY), ("perspectiveDistortion", m.PerspectiveDistortion),
            ("sourceCollinearity", m.SourceCollinearity), ("targetCollinearity", m.TargetCollinearity),
            ("collinearity", m.Collinearity), ("collinear", m.Collinear),
            ("degeneratePointSet", m.DegeneratePointSet), ("degenerateReason", m.DegenerateReason),
            ("quadrilateralFlipped", m.QuadrilateralFlipped), ("sourceQuadArea", m.SourceQuadArea),
            ("targetQuadArea", m.TargetQuadArea), ("targetQuadSignedArea", m.TargetQuadSignedArea),
            ("imageBoundsKnown", m.ImageBoundsKnown), ("validOverlapArea", m.ValidOverlapArea),
            ("validOverlapRatio", m.ValidOverlapRatio), ("outOfBounds", m.OutOfBounds), ("outOfBoundsRatio", m.OutOfBoundsRatio),
            ("validOverlapPolygon", m.ValidOverlapPolygon),
            ("uncertaintyPx", m.UncertaintyPx), ("meanCornerUncertaintyPx", m.MeanCornerUncertaintyPx),
            ("maxCornerUncertaintyPx", m.MaxCornerUncertaintyPx), ("reprojStdPx", m.ReprojStdPx),
            ("homographyStdJson", m.HomographyStdJson), ("cornerUncertaintyJson", m.CornerUncertaintyJson),
            ("uncertaintyJson", m.UncertaintyJson),
            ("sourceInlierHullCoverage", m.SourceInlierHullCoverage),
            ("targetInlierHullCoverage", m.TargetInlierHullCoverage),
            ("occupiedGridRatio", m.OccupiedGridRatio),
            ("maxEmptyGridRatio", m.MaxEmptyGridRatio),
            ("extrapolationDistance", m.ExtrapolationDistance),
            ("forwardReprojRms", m.ForwardReprojRms),
            ("backwardReprojRms", m.BackwardReprojRms),
            ("symmetricTransferRms", m.SymmetricTransferRms),
            ("maxLocalError", m.MaxLocalError),
            ("verifiedRegionRatio", m.VerifiedRegionRatio),
            ("highRiskRegionRatio", m.HighRiskRegionRatio),
            ("queryPointsInVerifiedRegion", m.QueryPointsInVerifiedRegion),
            ("warpImage", warpImage), ("robotUse", robotUse), ("planarityConfirmed", planarityConfirmed),
            ("robotSafe", found && planarityConfirmed),
            ("planarityWarning", planarityConfirmed ? null : "2D correspondences cannot prove a single depth plane; do not use as a robot grasp transform"),
            ("elapsedMs", timer.Elapsed.TotalMilliseconds));

    private NodeExecutorResult Fail(string reason, Stopwatch timer, HomographyMetrics metrics, bool planarityConfirmed)
    {
        var diagnostics = BuildDiagnostics(metrics, 0, 0, false, false, planarityConfirmed, timer, false, reason);
        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["found"] = VisionValue.Boolean(false),
            ["planarityConfirmed"] = VisionValue.Boolean(planarityConfirmed),
            ["robotSafe"] = VisionValue.Boolean(false),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        AddMetricOutputs(outputs, metrics);
        var summary = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["found"] = false,
            ["reason"] = reason,
            ["planarityConfirmed"] = planarityConfirmed,
            ["robotSafe"] = false,
            ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
            ["algorithmBackend"] = "opencv",
            ["diagnostics"] = diagnostics
        };
        AddMetricSummary(summary, metrics);
        return new NodeExecutorResult(outputs, summary);
    }

    private static double Determinant3x3(double[] matrix)
    {
        var a = matrix[0]; var b = matrix[1]; var c = matrix[2];
        var d = matrix[3]; var e = matrix[4]; var f = matrix[5];
        var g = matrix[6]; var h = matrix[7]; var i = matrix[8];
        return a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
    }

    private static double MatrixNorm(double[] matrix)
        => Enumerable.Range(0, 3).Max(row =>
            Math.Abs(matrix[row * 3]) + Math.Abs(matrix[row * 3 + 1]) + Math.Abs(matrix[row * 3 + 2]));

    private static double SignedArea(IReadOnlyList<VisionPoint2D> points)
    {
        if (points.Count < 3) return 0;
        var sum = 0d;
        for (var index = 0; index < points.Count; index++)
        {
            var current = points[index];
            var next = points[(index + 1) % points.Count];
            sum += current.X * next.Y - next.X * current.Y;
        }
        return sum / 2;
    }

    private static double SignedArea(IReadOnlyList<(double X, double Y)> points)
    {
        if (points.Count < 3) return 0;
        var sum = 0d;
        for (var index = 0; index < points.Count; index++)
        {
            var current = points[index];
            var next = points[(index + 1) % points.Count];
            sum += current.X * next.Y - next.X * current.Y;
        }
        return sum / 2;
    }

    private static OverlapMetrics ComputeOverlap(VisionPoint2D[] corners, int? width, int? height)
    {
        if (width is not { } canvasWidth || height is not { } canvasHeight || canvasWidth <= 0 || canvasHeight <= 0)
            return new OverlapMetrics(false, 0, 0, false, 0, "[]");
        var polygon = corners.Select(point => (point.X, point.Y)).ToList();
        polygon = ClipPolygon(polygon, point => point.X >= 0, (a, b) => IntersectX(a, b, 0));
        polygon = ClipPolygon(polygon, point => point.X <= canvasWidth, (a, b) => IntersectX(a, b, canvasWidth));
        polygon = ClipPolygon(polygon, point => point.Y >= 0, (a, b) => IntersectY(a, b, 0));
        polygon = ClipPolygon(polygon, point => point.Y <= canvasHeight, (a, b) => IntersectY(a, b, canvasHeight));
        var area = Math.Abs(SignedArea(polygon));
        var totalArea = Math.Abs(SignedArea(corners));
        var ratio = totalArea > 1e-12 ? Math.Clamp(area / totalArea, 0, 1) : 0;
        var outOfBoundsRatio = 1 - ratio;
        var outOfBounds = ratio < 1 - 1e-6;
        var polygonJson = JsonSerializer.Serialize(polygon.Select(point => new
        {
            x = Math.Round(point.X, 4),
            y = Math.Round(point.Y, 4)
        }));
        return new OverlapMetrics(true, area, ratio, outOfBounds, outOfBoundsRatio, polygonJson);
    }

    private static List<(double X, double Y)> ClipPolygon(
        List<(double X, double Y)> polygon,
        Func<(double X, double Y), bool> inside,
        Func<(double X, double Y), (double X, double Y), (double X, double Y)> intersect)
    {
        var result = new List<(double X, double Y)>();
        if (polygon.Count == 0) return result;
        for (var index = 0; index < polygon.Count; index++)
        {
            var current = polygon[index];
            var previous = polygon[(index + polygon.Count - 1) % polygon.Count];
            var currentInside = inside(current);
            var previousInside = inside(previous);
            if (currentInside)
            {
                if (!previousInside) result.Add(intersect(previous, current));
                result.Add(current);
            }
            else if (previousInside)
            {
                result.Add(intersect(previous, current));
            }
        }
        return result;
    }

    private static (double X, double Y) IntersectX((double X, double Y) a, (double X, double Y) b, double x)
    {
        var dx = b.X - a.X;
        if (Math.Abs(dx) < 1e-15) return (x, a.Y);
        var t = (x - a.X) / dx;
        return (x, a.Y + t * (b.Y - a.Y));
    }

    private static (double X, double Y) IntersectY((double X, double Y) a, (double X, double Y) b, double y)
    {
        var dy = b.Y - a.Y;
        if (Math.Abs(dy) < 1e-15) return (a.X, y);
        var t = (y - a.Y) / dy;
        return (a.X + t * (b.X - a.X), y);
    }
}
