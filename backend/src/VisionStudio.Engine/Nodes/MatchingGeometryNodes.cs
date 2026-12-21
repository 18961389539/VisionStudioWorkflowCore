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
public sealed class HomographyRegistrationNode : IVisionNodeExecutor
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

    private static UncertaintyMetrics EstimateUncertainty(
        double[] h, IReadOnlyList<VisionPoint2D> sourcePoints, IReadOnlyList<VisionPoint2D> targetPoints,
        byte[] inlierMask, VisionPoint2D[] corners)
    {
        var inlierIndices = new List<int>();
        for (var index = 0; index < sourcePoints.Count; index++)
            if (inlierMask[index] != 0) inlierIndices.Add(index);
        var parameterStd = new double[8];
        var cornerStd = new double[4];
        var sigma2 = 0d;
        var dof = Math.Max(0, 2 * inlierIndices.Count - 8);
        if (inlierIndices.Count >= 5 && dof > 0)
        {
            var normal = new double[8, 8];
            var ssr = 0d;
            foreach (var index in inlierIndices)
            {
                var source = sourcePoints[index];
                var w = h[6] * source.X + h[7] * source.Y + h[8];
                if (!double.IsFinite(w) || Math.Abs(w) < 1e-12) continue;
                var u = (h[0] * source.X + h[1] * source.Y + h[2]) / w;
                var v = (h[3] * source.X + h[4] * source.Y + h[5]) / w;
                var dx = u - targetPoints[index].X;
                var dy = v - targetPoints[index].Y;
                ssr += dx * dx + dy * dy;
                AccumulateJacobian(normal, source.X, source.Y, u, v, w);
            }
            sigma2 = ssr / dof;
            var inverse = Invert8(normal);
            if (inverse is not null)
            {
                for (var index = 0; index < 8; index++)
                    parameterStd[index] = SafeStd(sigma2 * inverse[index, index]);

                var minX = sourcePoints.Min(point => point.X);
                var maxX = sourcePoints.Max(point => point.X);
                var minY = sourcePoints.Min(point => point.Y);
                var maxY = sourcePoints.Max(point => point.Y);
                var sourceCorners = new[]
                {
                    new VisionPoint2D(minX, minY), new VisionPoint2D(maxX, minY),
                    new VisionPoint2D(maxX, maxY), new VisionPoint2D(minX, maxY)
                };
                for (var cornerIndex = 0; cornerIndex < 4; cornerIndex++)
                {
                    var source = sourceCorners[cornerIndex];
                    var w = h[6] * source.X + h[7] * source.Y + h[8];
                    if (!double.IsFinite(w) || Math.Abs(w) < 1e-12) continue;
                    var u = (h[0] * source.X + h[1] * source.Y + h[2]) / w;
                    var v = (h[3] * source.X + h[4] * source.Y + h[5]) / w;
                    var invW = 1.0 / w;
                    var du = new[] { source.X * invW, source.Y * invW, invW, 0, 0, 0, -u * source.X * invW, -u * source.Y * invW };
                    var dv = new[] { 0, 0, 0, source.X * invW, source.Y * invW, invW, -v * source.X * invW, -v * source.Y * invW };
                    var variance = sigma2 * (Quadratic(du, inverse) + Quadratic(dv, inverse));
                    cornerStd[cornerIndex] = SafeStd(variance);
                }
            }
        }

        var maxCorner = cornerStd.Max();
        var meanCorner = cornerStd.Average();
        var reprojStd = SafeStd(sigma2);
        var roundedStd = parameterStd.Select(value => Math.Round(value, 10)).ToArray();
        var roundedCorners = cornerStd.Select(value => Math.Round(value, 10)).ToArray();
        var homographyStdJson = JsonSerializer.Serialize(roundedStd);
        var cornerUncertaintyJson = JsonSerializer.Serialize(roundedCorners);
        var uncertaintyJson = JsonSerializer.Serialize(new
        {
            inlierCount = inlierIndices.Count,
            dof,
            reprojStdPx = Math.Round(reprojStd, 10),
            homographyStd = roundedStd,
            cornerStdPx = roundedCorners,
            meanCornerStdPx = Math.Round(meanCorner, 10),
            maxCornerStdPx = Math.Round(maxCorner, 10)
        });
        return new UncertaintyMetrics(maxCorner, meanCorner, reprojStd, homographyStdJson, cornerUncertaintyJson, uncertaintyJson);
    }

    private static double Quadratic(double[] vector, double[,] matrix)
    {
        var sum = 0d;
        for (var row = 0; row < 8; row++)
        {
            if (Math.Abs(vector[row]) < 1e-18) continue;
            for (var column = 0; column < 8; column++)
                sum += vector[row] * matrix[row, column] * vector[column];
        }
        return sum;
    }

    private static double SafeStd(double variance)
    {
        if (!double.IsFinite(variance) || variance <= 0) return 0;
        return Math.Min(Math.Sqrt(variance), 1e12);
    }

    private static void AccumulateJacobian(double[,] normal, double x, double y, double u, double v, double w)
    {
        var invW = 1.0 / w;
        var du = new[] { x * invW, y * invW, invW, 0, 0, 0, -u * x * invW, -u * y * invW };
        var dv = new[] { 0, 0, 0, x * invW, y * invW, invW, -v * x * invW, -v * y * invW };
        for (var row = 0; row < 8; row++)
        {
            for (var column = 0; column < 8; column++)
                normal[row, column] += du[row] * du[column] + dv[row] * dv[column];
        }
    }

    private static double[,]? Invert8(double[,] matrix)
    {
        const int size = 8;
        var augmented = new double[size, size * 2];
        for (var row = 0; row < size; row++)
        {
            for (var column = 0; column < size; column++) augmented[row, column] = matrix[row, column];
            augmented[row, size + row] = 1;
        }
        for (var column = 0; column < size; column++)
        {
            var pivotRow = column;
            var pivotValue = Math.Abs(augmented[column, column]);
            for (var row = column + 1; row < size; row++)
            {
                var candidate = Math.Abs(augmented[row, column]);
                if (candidate > pivotValue) { pivotValue = candidate; pivotRow = row; }
            }
            if (pivotValue < 1e-14) return null;
            if (pivotRow != column)
            {
                for (var k = 0; k < size * 2; k++)
                    (augmented[column, k], augmented[pivotRow, k]) = (augmented[pivotRow, k], augmented[column, k]);
            }
            var pivot = augmented[column, column];
            for (var k = 0; k < size * 2; k++) augmented[column, k] /= pivot;
            for (var row = 0; row < size; row++)
            {
                if (row == column) continue;
                var factor = augmented[row, column];
                if (Math.Abs(factor) < 1e-18) continue;
                for (var k = 0; k < size * 2; k++) augmented[row, k] -= factor * augmented[column, k];
            }
        }
        var inverse = new double[size, size];
        for (var row = 0; row < size; row++)
            for (var column = 0; column < size; column++)
                inverse[row, column] = augmented[row, size + column];
        return inverse;
    }

    private static double MatrixConditionNumber(double[] matrix)
    {
        // Infinity-norm condition estimate for a normalized 3x3 matrix. Explicit inverse keeps
        // this deterministic and avoids relying on native SVD builds for a small fixed matrix.
        var a = matrix[0]; var b = matrix[1]; var c = matrix[2];
        var d = matrix[3]; var e = matrix[4]; var f = matrix[5];
        var g = matrix[6]; var h = matrix[7]; var i = matrix[8];
        var determinant = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
        if (!double.IsFinite(determinant) || Math.Abs(determinant) < 1e-15) return double.PositiveInfinity;
        var inverse = new[]
        {
            (e * i - f * h) / determinant, (c * h - b * i) / determinant, (b * f - c * e) / determinant,
            (f * g - d * i) / determinant, (a * i - c * g) / determinant, (c * d - a * f) / determinant,
            (d * h - e * g) / determinant, (b * g - a * h) / determinant, (a * e - b * d) / determinant
        };
        if (inverse.Any(value => !double.IsFinite(value))) return double.PositiveInfinity;
        static double Norm(double[] values) => Enumerable.Range(0, 3).Max(row =>
            Math.Abs(values[row * 3]) + Math.Abs(values[row * 3 + 1]) + Math.Abs(values[row * 3 + 2]));
        return Norm(matrix) * Norm(inverse);
    }

    private static void ValidatePoint(VisionPoint2D point, string port)
    {
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y)
            || Math.Abs(point.X) > 100_000_000 || Math.Abs(point.Y) > 100_000_000)
            throw new InvalidOperationException($"match.homography {port} contains a non-finite or out-of-range coordinate.");
    }

    private static NodeExecutorResult Missing(string reason, int pointCount, Stopwatch timer, bool planarityConfirmed = false,
        double? reprojectionRms = null, double? maxError = null, double? conditionNumber = null)
    {
        var diagnostics = CoordinateValidation.Diagnostics(
            "match.homography", ("found", false), ("reason", reason), ("pointCount", pointCount),
            ("reprojectionRms", reprojectionRms), ("maxError", maxError), ("conditionNumber", conditionNumber),
            ("planarityConfirmed", planarityConfirmed), ("robotSafe", false),
            ("elapsedMs", timer.Elapsed.TotalMilliseconds));
        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["found"] = VisionValue.Boolean(false),
            ["pointCount"] = VisionValue.Integer(pointCount),
            ["inlierCount"] = VisionValue.Integer(0),
            ["planarityConfirmed"] = VisionValue.Boolean(planarityConfirmed),
            ["robotSafe"] = VisionValue.Boolean(false),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        if (reprojectionRms is { } rms) outputs["reprojRms"] = VisionValue.Double(rms);
        if (maxError is { } error) outputs["maxError"] = VisionValue.Double(error);
        if (conditionNumber is { } condition) outputs["conditionNumber"] = VisionValue.Double(condition);
        return new NodeExecutorResult(outputs,
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["found"] = false, ["reason"] = reason, ["pointCount"] = pointCount,
                ["planarityConfirmed"] = planarityConfirmed, ["robotSafe"] = false,
                ["algorithmBackend"] = "opencv", ["diagnostics"] = diagnostics
            });
    }
}

/// <summary>
/// PnP 位姿（match.pose3d）：图像点 + 已知世界点 → 目标到相机的 SE(3)。
/// 这是 2D 检测与机器人抓取之间缺的那一环（ArUco 之外）。
/// </summary>
public sealed class PnpPoseNode : IVisionNodeExecutor
{
    public string Type => "match.pose3d";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var imagePoints = context.Require<IReadOnlyList<VisionPoint2D>>("imagePoints");
        foreach (var point in imagePoints)
        {
            if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
                throw new InvalidOperationException("match.pose3d imagePoints contains a non-finite coordinate.");
        }

        var objects = ParseObjectPoints(node.GetString("objectPointsJson", "[[0,0,0],[100,0,0],[100,60,0],[0,60,0]]"));
        if (objects.Length != imagePoints.Count)
            throw new InvalidOperationException(
                $"match.pose3d needs one object point per image point: object has {objects.Length}, image has {imagePoints.Count}. The correspondence order defines the pose.");
        if (objects.Length < 4)
        {
            timer.Stop();
            return ValueTask.FromResult(Missing(
                $"PnP needs at least 4 correspondences, got {objects.Length}", objects.Length, timer));
        }

        var calibration = ResolveCalibration(context, node);
        var camera = calibration.Camera;
        var distortion = calibration.Distortion;

        var solverName = (node.GetString("solver", "iterative") ?? "iterative").Trim().ToLowerInvariant();
        var ransacMethodName = (node.GetString("ransacMethod", "epnp") ?? "epnp").Trim().ToLowerInvariant();
        var solver = ParsePoseSolver(solverName, out var solverIsRansac);
        var ransacMethod = ParsePoseSolver(ransacMethodName, out var ransacMethodIsRansac);
        if (ransacMethodIsRansac)
            throw new InvalidOperationException("match.pose3d ransacMethod must be epnp, p3p, ap3p, iterative, sqpnp, ippe or ippe-square.");
        if (solverIsRansac) solver = ransacMethod;
        var useRansac = solverIsRansac || node.GetBool("useRansac", false);
        var ransacThresholdPx = node.GetDouble("ransacThresholdPx", 4);
        if (!double.IsFinite(ransacThresholdPx) || ransacThresholdPx is < 0.05 or > 1000)
            throw new InvalidOperationException("match.pose3d ransacThresholdPx must be within 0.05..1000.");
        var ransacMaxIterations = node.GetInt("ransacMaxIterations", 1000);
        if (ransacMaxIterations is < 10 or > 20000)
            throw new InvalidOperationException("match.pose3d ransacMaxIterations must be within 10..20000.");
        var ransacConfidence = node.GetDouble("ransacConfidence", 0.99);
        if (!double.IsFinite(ransacConfidence) || ransacConfidence is < 0.5 or > 0.9999)
            throw new InvalidOperationException("match.pose3d ransacConfidence must be within 0.5..0.9999.");
        var minInliers = node.GetInt("minInliers", 4);
        if (minInliers < 4)
            throw new InvalidOperationException("match.pose3d minInliers must be at least 4.");
        var minInlierRatio = node.GetDouble("minInlierRatio", 0.2);
        if (!double.IsFinite(minInlierRatio) || minInlierRatio is < 0 or > 1)
            throw new InvalidOperationException("match.pose3d minInlierRatio must be within 0..1 (0 disables the gate).");

        var useGuess = node.GetBool("useExtrinsicGuess", false);
        var guessRvec = ParseNumberGrid(node.GetString("guessRvecJson", "[0,0,0]"), "guessRvecJson");
        var guessTvec = ParseNumberGrid(node.GetString("guessTvecJson", "[0,0,1000]"), "guessTvecJson");
        if (guessRvec.Length != 3 || guessTvec.Length != 3)
            throw new InvalidOperationException("match.pose3d guessRvecJson / guessTvecJson must each contain 3 numbers.");

        var unit = CoordinateValidation.RequireUnit(
            node.GetString("unit", "mm"), "match.pose3d unit", "mm", "cm", "m", "um", "in");
        var objectFrame = CoordinateValidation.RequireFrame(node.GetString("objectFrame", "object"), "match.pose3d objectFrame");
        var cameraFrame = CoordinateValidation.RequireFrame(node.GetString("cameraFrame", "camera"), "match.pose3d cameraFrame");
        var robotBaseFrame = CoordinateValidation.RequireFrame(node.GetString("robotBaseFrame", "robot_base"), "match.pose3d robotBaseFrame");
        var toolFrameRaw = node.GetString("toolFrame", "").Trim();
        var toolFrame = toolFrameRaw.Length == 0 ? objectFrame : CoordinateValidation.RequireFrame(toolFrameRaw, "match.pose3d toolFrame");
        if (string.Equals(objectFrame, cameraFrame, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("match.pose3d objectFrame and cameraFrame must be different coordinate frames.");
        var coordinateSystemConfirmed = node.GetBool("coordinateSystemConfirmed", false);
        if (!coordinateSystemConfirmed)
        {
            timer.Stop();
            return ValueTask.FromResult(Missing(
                "coordinate system/unit correspondence is not confirmed; object unit and object/camera frames must be commissioned before pose output",
                objects.Length, timer));
        }
        var allowUnverifiedPose = node.GetBool("allowUnverifiedPose", false);
        var maxRms = node.GetDouble("maxReprojectionRms", 2);
        if (!double.IsFinite(maxRms) || maxRms is < 0 or > 1000)
            throw new InvalidOperationException("match.pose3d maxReprojectionRms must be within 0..1000 (0 requires allowUnverifiedPose=true).");
        if (maxRms <= 0 && !allowUnverifiedPose)
            throw new InvalidOperationException("match.pose3d maxReprojectionRms=0 disables the correspondence gate; set a positive threshold or explicitly allow an unverified pose.");

        var holdoutCountParam = node.GetInt("holdoutCount", 0);
        if (holdoutCountParam is < 0 or > 10000)
            throw new InvalidOperationException("match.pose3d holdoutCount must be within 0..10000.");
        var holdoutFraction = node.GetDouble("holdoutFraction", 0);
        if (!double.IsFinite(holdoutFraction) || holdoutFraction is < 0 or > 0.9)
            throw new InvalidOperationException("match.pose3d holdoutFraction must be within 0..0.9.");
        var maxHoldoutRms = node.GetDouble("maxHoldoutRms", 0);
        if (!double.IsFinite(maxHoldoutRms) || maxHoldoutRms is < 0 or > 1000)
            throw new InvalidOperationException("match.pose3d maxHoldoutRms must be within 0..1000 (0 reuses maxReprojectionRms).");
        var requireNonCoplanar = node.GetBool("requireNonCoplanar", false);
        var rejectAmbiguousPlanar = node.GetBool("rejectAmbiguousPlanar", false);
        var qualityGate = maxRms <= 0 ? "disabled" : "enforced";

        var totalCount = objects.Length;
        var holdoutCount = holdoutCountParam > 0
            ? holdoutCountParam
            : holdoutFraction > 0 ? (int)Math.Ceiling(totalCount * holdoutFraction) : 0;
        if (holdoutCount > 0 && totalCount - holdoutCount < 4)
            throw new InvalidOperationException(
                $"match.pose3d holdout leaves fewer than 4 training correspondences (total={totalCount}, holdout={holdoutCount}).");
        var trainingCount = totalCount - holdoutCount;
        var trainingObjects = trainingCount == totalCount ? objects : objects.Take(trainingCount).ToArray();
        var trainingImages = trainingCount == totalCount ? imagePoints : imagePoints.Take(trainingCount).ToArray();

        ValidateDistribution(objects, imagePoints);
        if (holdoutCount > 0) ValidateDistribution(trainingObjects, trainingImages);

        var planarity = ComputePlanarity(objects);
        var baseMetrics = BasePoseMetrics(totalCount, trainingCount, calibration, objectFrame, cameraFrame, robotBaseFrame, toolFrame,
            solverName, useRansac, ransacMethodName, planarity, maxRms, maxHoldoutRms, minInliers, minInlierRatio,
            coordinateSystemConfirmed, allowUnverifiedPose, requireNonCoplanar, rejectAmbiguousPlanar, qualityGate);
        if (requireNonCoplanar && planarity.Planar)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                "object points are coplanar (planar point set); requireNonCoplanar=true demands a non-coplanar 3D distribution",
                timer, baseMetrics));
        }

        var effectiveSolver = solver;
        if (effectiveSolver == SolvePnPMethod.Iterative && trainingObjects.Length < 6)
        {
            if (holdoutCount > 0)
            {
                effectiveSolver = SolvePnPMethod.EPNP;
            }
            else
            {
                // ITERATIVE 内部先用 DLT 求初值，少于 6 点会抛出难懂的断言；提前给出可操作的提示。
                throw new InvalidOperationException(
                    $"match.pose3d iterative solver needs at least 6 points (got {trainingObjects.Length}) because OpenCV seeds it with DLT; use solver=ippe for a planar target or solver=ap3p for exactly 4.");
            }
        }

        var solution = MatchingGeometryAlgorithms.Pose(trainingObjects, trainingImages, camera, distortion,
            effectiveSolver, useGuess, guessRvec, guessTvec, useRansac, ransacMethod, ransacMaxIterations, ransacThresholdPx, ransacConfidence);
        if (solution is null)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail("PnP solver did not converge (degenerate or collinear object points)", timer, baseMetrics));
        }
        var (matrix, rvecValues, rx, ry, rz, _, _, _, _, _, _, _, _, _, _, _) = solution;
        var x = matrix[3];
        var y = matrix[7];
        var z = matrix[11];
        var tvecValues = new[] { x, y, z };
        var allProjected = MatchingGeometryAlgorithms.ProjectPoints(objects, camera, distortion, rvecValues, tvecValues);
        var residuals = new double[totalCount];
        var residualDx = new double[totalCount];
        var residualDy = new double[totalCount];
        for (var index = 0; index < totalCount; index++)
        {
            residualDx[index] = allProjected[index].X - imagePoints[index].X;
            residualDy[index] = allProjected[index].Y - imagePoints[index].Y;
            residuals[index] = Math.Sqrt(residualDx[index] * residualDx[index] + residualDy[index] * residualDy[index]);
        }
        var inlierMask = new byte[totalCount];
        if (useRansac)
        {
            for (var index = 0; index < totalCount; index++)
                inlierMask[index] = residuals[index] <= ransacThresholdPx + 1e-6 ? (byte)1 : (byte)0;
        }
        else
        {
            Array.Fill(inlierMask, (byte)1);
        }
        var inlierCount = inlierMask.Count(value => value != 0);
        var inlierRatio = totalCount > 0 ? (double)inlierCount / totalCount : 0;
        var inlierSumSquares = 0d;
        var inlierMax = 0d;
        for (var index = 0; index < totalCount; index++)
        {
            if (inlierMask[index] == 0) continue;
            inlierSumSquares += residuals[index] * residuals[index];
            if (residuals[index] > inlierMax) inlierMax = residuals[index];
        }
        var inlierRms = inlierCount > 0 ? Math.Sqrt(inlierSumSquares / inlierCount) : 0;
        var allRms = Math.Sqrt(residuals.Sum(error => error * error) / totalCount);
        var allMax = residuals.Length > 0 ? residuals.Max() : 0;
        var qualityRms = useRansac ? inlierRms : allRms;
        var qualityMax = useRansac ? inlierMax : allMax;
        var outlierIndices = useRansac
            ? Enumerable.Range(0, totalCount).Where(index => inlierMask[index] == 0).ToArray()
            : maxRms <= 0 ? Array.Empty<int>() : residuals.Select((error, index) => (error, index))
                .Where(item => item.error > maxRms + 1e-9).Select(item => item.index).ToArray();

        var holdoutErrors = holdoutCount > 0 ? residuals.Skip(trainingCount).ToArray() : Array.Empty<double>();
        var holdoutRms = holdoutErrors.Length > 0 ? Math.Sqrt(holdoutErrors.Sum(error => error * error) / holdoutErrors.Length) : 0;
        var holdoutMax = holdoutErrors.Length > 0 ? holdoutErrors.Max() : 0;
        var holdoutThreshold = maxHoldoutRms > 0 ? maxHoldoutRms : maxRms;
        var holdoutGateEnabled = holdoutCount > 0 && holdoutThreshold > 0;
        var holdoutPassed = !holdoutGateEnabled || holdoutRms <= holdoutThreshold + 1e-9;

        var depths = new double[totalCount];
        for (var index = 0; index < totalCount; index++)
        {
            depths[index] = matrix[8] * objects[index].X + matrix[9] * objects[index].Y + matrix[10] * objects[index].Z + matrix[11];
        }
        var positiveDepthCount = depths.Count(depth => depth > 0);
        var positiveDepthRatio = totalCount > 0 ? (double)positiveDepthCount / totalCount : 0;
        var minCameraDepth = depths.Min();
        var maxCameraDepth = depths.Max();
        var depthRange = maxCameraDepth - minCameraDepth;
        var rotationDeterminant = matrix[0] * (matrix[5] * matrix[10] - matrix[6] * matrix[9])
            - matrix[1] * (matrix[4] * matrix[10] - matrix[6] * matrix[8])
            + matrix[2] * (matrix[4] * matrix[9] - matrix[5] * matrix[8]);
        var cheiralityOk = double.IsFinite(rotationDeterminant) && rotationDeterminant > 1e-9
            && double.IsFinite(minCameraDepth) && minCameraDepth > 0;
        var withinGate = maxRms <= 0 || qualityRms <= maxRms;

        var uncertainty = MatchingGeometryAlgorithms.EstimatePoseUncertainty(
            objects, imagePoints, camera, distortion, rvecValues, tvecValues, inlierMask);
        var ambiguity = planarity.Planar
            ? MatchingGeometryAlgorithms.EvaluatePlanarAmbiguity(objects, imagePoints, camera, distortion, rvecValues, tvecValues, qualityRms)
            : null;
        var poseAmbiguous = ambiguity?.Ambiguous ?? false;

        var residualsJson = JsonSerializer.Serialize(residuals.Select(value => Math.Round(value, 6)).ToArray());
        var pointResidualsJson = JsonSerializer.Serialize(Enumerable.Range(0, totalCount).Select(index => new
        {
            index,
            errorPx = Math.Round(residuals[index], 6),
            dxPx = Math.Round(residualDx[index], 6),
            dyPx = Math.Round(residualDy[index], 6),
            inlier = inlierMask[index] != 0,
            depth = Math.Round(depths[index], 6)
        }).ToArray());
        var inlierMaskJson = JsonSerializer.Serialize(inlierMask.Select(value => value != 0 ? 1 : 0).ToArray());

        var metrics = new PoseMetrics
        {
            PointCount = totalCount,
            TrainingPointCount = trainingCount,
            InlierCount = inlierCount,
            InlierRatio = inlierRatio,
            InlierMaskJson = inlierMaskJson,
            ResidualsJson = residualsJson,
            PointResidualsJson = pointResidualsJson,
            ReprojectionRms = qualityRms,
            MaxReprojectionError = qualityMax,
            AllReprojectionRms = allRms,
            AllMaxReprojectionError = allMax,
            PositiveDepthCount = positiveDepthCount,
            PositiveDepthRatio = positiveDepthRatio,
            MinDepth = minCameraDepth,
            MaxDepth = maxCameraDepth,
            DepthRange = depthRange,
            RotationDeterminant = rotationDeterminant,
            CheiralityPassed = cheiralityOk,
            TranslationUncertainty = uncertainty.TranslationUncertainty,
            RotationUncertainty = uncertainty.RotationUncertaintyDeg,
            TranslationStdJson = JsonSerializer.Serialize(uncertainty.TranslationStd.Select(value => Math.Round(value, 10)).ToArray()),
            RotationStdJson = JsonSerializer.Serialize(uncertainty.RotationStdRad.Select(value => Math.Round(value, 10)).ToArray()),
            PoseUncertaintyJson = JsonSerializer.Serialize(new
            {
                translationStd = uncertainty.TranslationStd.Select(value => Math.Round(value, 10)).ToArray(),
                rotationStdRad = uncertainty.RotationStdRad.Select(value => Math.Round(value, 10)).ToArray(),
                translationUncertainty = Math.Round(uncertainty.TranslationUncertainty, 10),
                rotationUncertaintyDeg = Math.Round(uncertainty.RotationUncertaintyDeg, 10),
                reprojStdPx = Math.Round(uncertainty.ReprojStdPx, 10),
                inlierCount = uncertainty.InlierCount,
                dof = uncertainty.Dof
            }),
            CalibrationAssetId = calibration.Binding.Asset,
            CalibrationVersion = calibration.Binding.Version,
            CalibrationStatus = calibration.Binding.Status,
            CalibrationHash = calibration.Hash,
            CameraIntrinsicsVersion = calibration.IntrinsicsVersion,
            CalibrationLensModel = calibration.LensModel,
            CameraFrame = cameraFrame,
            ObjectFrame = objectFrame,
            RobotBaseFrame = robotBaseFrame,
            ToolFrame = toolFrame,
            PlanarPointSet = planarity.Planar,
            NonCoplanar = !planarity.Planar,
            PlanarityRms = planarity.Rms,
            PlanarityRatio = planarity.Ratio,
            PoseAmbiguous = poseAmbiguous,
            AlternativeSolutionCount = ambiguity?.AlternativeSolutionCount ?? 0,
            SecondBestReprojectionRms = ambiguity?.SecondBestRms ?? 0,
            PlanarAmbiguityRatio = ambiguity?.AmbiguityRatio ?? 0,
            PlanarAmbiguityRotationDeg = ambiguity?.RotationDifferenceDeg ?? 0,
            HoldoutEnabled = holdoutCount > 0,
            HoldoutCount = holdoutCount,
            HoldoutIndicesJson = JsonSerializer.Serialize(Enumerable.Range(trainingCount, holdoutCount).ToArray()),
            HoldoutRms = holdoutRms,
            HoldoutMaxError = holdoutMax,
            HoldoutPassed = holdoutPassed,
            UsedRansac = useRansac,
            Solver = solverName,
            RansacMethod = ransacMethodName,
            MaxReprojectionRms = maxRms,
            MaxHoldoutRms = maxHoldoutRms,
            MinInliers = minInliers,
            MinInlierRatio = minInlierRatio,
            QualityGate = qualityGate,
            CoordinateSystemConfirmed = coordinateSystemConfirmed,
            AllowUnverifiedPose = allowUnverifiedPose,
            RequireNonCoplanar = requireNonCoplanar,
            RejectAmbiguousPlanar = rejectAmbiguousPlanar,
            OutlierIndices = outlierIndices
        };

        if (inlierCount < minInliers)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail($"only {inlierCount} inliers survived (minInliers={minInliers})", timer, metrics));
        }
        if (minInlierRatio > 0 && inlierRatio + 1e-12 < minInlierRatio)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                $"inlier ratio {inlierRatio:0.####} is below minInlierRatio={minInlierRatio:0.####}",
                timer, metrics));
        }
        if (!holdoutPassed)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                $"holdout validation RMS {holdoutRms:0.####} px exceeds threshold {holdoutThreshold:0.####} px; held-out points disagree with the fitted pose",
                timer, metrics));
        }
        if (!withinGate)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                $"reprojection RMS {qualityRms:0.####} px exceeds maxReprojectionRms={maxRms} px (max error {qualityMax:0.####} px); correspondence order/unit/frame is unsafe",
                timer, metrics));
        }
        if (!cheiralityOk)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                $"PnP pose rejected by cheirality/direction check: minCameraDepth={minCameraDepth:0.####} {unit}, rotationDeterminant={rotationDeterminant:0.######}; object points must lie in front of the camera and the rotation must be right-handed",
                timer, metrics));
        }
        if (poseAmbiguous && rejectAmbiguousPlanar)
        {
            timer.Stop();
            return ValueTask.FromResult(Fail(
                $"planar pose ambiguity: alternative solution RMS {ambiguity!.SecondBestRms:0.####} px is within tolerance of chosen RMS {qualityRms:0.####} px (rotation difference {ambiguity.RotationDifferenceDeg:0.##} deg); add non-coplanar points or disable rejectAmbiguousPlanar",
                timer, metrics));
        }

        var pose = new VisionTransform3D(objectFrame, cameraFrame, unit, [.. matrix]);
        var diagnostics = BuildPoseDiagnostics(metrics, timer, true, null, x, y, z, rx, ry, rz);
        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["pose"] = VisionValue.Transform3D(pose),
            ["x"] = VisionValue.Double(x),
            ["y"] = VisionValue.Double(y),
            ["z"] = VisionValue.Double(z),
            ["rxDeg"] = VisionValue.Double(rx),
            ["ryDeg"] = VisionValue.Double(ry),
            ["rzDeg"] = VisionValue.Double(rz),
            ["eulerOrder"] = VisionValue.String("ZYX"),
            ["eulerConvention"] = VisionValue.String("intrinsic"),
            ["eulerComposition"] = VisionValue.String(VisionRotation3D.Composition("ZYX", "intrinsic")),
            ["rvecJson"] = VisionValue.String(JsonSerializer.Serialize(new[]
            {
                Math.Round(rvecValues[0], 8), Math.Round(rvecValues[1], 8), Math.Round(rvecValues[2], 8)
            })),
            ["tvecJson"] = VisionValue.String(JsonSerializer.Serialize(new[]
            {
                Math.Round(x, 6), Math.Round(y, 6), Math.Round(z, 6)
            })),
            ["pointCount"] = VisionValue.Integer(totalCount),
            ["found"] = VisionValue.Boolean(true),
            ["qualityGatePassed"] = VisionValue.Boolean(withinGate),
            ["qualityGate"] = VisionValue.String(qualityGate),
            ["outlierIndices"] = VisionValue.String(JsonSerializer.Serialize(outlierIndices)),
            ["coordinateSystemConfirmed"] = VisionValue.Boolean(coordinateSystemConfirmed),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        AddPoseOutputs(outputs, metrics);

        var summary = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["solver"] = solverName, ["pointCount"] = totalCount, ["unit"] = unit,
            ["x"] = Math.Round(x, 5), ["y"] = Math.Round(y, 5), ["z"] = Math.Round(z, 5),
            ["rxDeg"] = Math.Round(rx, 4), ["ryDeg"] = Math.Round(ry, 4), ["rzDeg"] = Math.Round(rz, 4),
            ["eulerOrder"] = "ZYX", ["eulerConvention"] = "intrinsic",
            ["eulerComposition"] = VisionRotation3D.Composition("ZYX", "intrinsic"),
            ["withinGate"] = withinGate,
            ["qualityGate"] = qualityGate, ["maxReprojectionRms"] = maxRms, ["outlierIndices"] = outlierIndices,
            ["coordinateSystemConfirmed"] = coordinateSystemConfirmed,
            ["allowUnverifiedPose"] = allowUnverifiedPose,
            ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
            ["algorithmBackend"] = "opencv", ["diagnostics"] = diagnostics
        };
        AddPoseSummary(summary, metrics);
        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
    }

    private static void ValidateDistribution(Point3f[] objects, IReadOnlyList<VisionPoint2D> imagePoints)
    {
        var objectScale = Math.Max(1e-6,
            Math.Max(objects.Max(p => p.X) - objects.Min(p => p.X),
                Math.Max(objects.Max(p => p.Y) - objects.Min(p => p.Y),
                    objects.Max(p => p.Z) - objects.Min(p => p.Z))));
        var objectTolerance = objectScale * 1e-7;
        var objectKeys = new HashSet<(long, long, long)>();
        foreach (var point in objects)
        {
            if (!objectKeys.Add((Quantize(point.X, objectTolerance), Quantize(point.Y, objectTolerance), Quantize(point.Z, objectTolerance))))
                throw new InvalidOperationException("match.pose3d objectPointsJson contains duplicate or near-duplicate points.");
        }
        if (objectKeys.Count < 4)
            throw new InvalidOperationException("match.pose3d needs at least four distinct object points.");

        var imageScale = Math.Max(1e-6,
            Math.Max(imagePoints.Max(p => p.X) - imagePoints.Min(p => p.X),
                imagePoints.Max(p => p.Y) - imagePoints.Min(p => p.Y)));
        var imageTolerance = imageScale * 1e-7;
        var imageKeys = new HashSet<(long, long)>();
        foreach (var point in imagePoints)
        {
            if (!imageKeys.Add((Quantize(point.X, imageTolerance), Quantize(point.Y, imageTolerance))))
                throw new InvalidOperationException("match.pose3d imagePoints contains duplicate or near-duplicate points.");
        }
        if (imageKeys.Count < 4)
            throw new InvalidOperationException("match.pose3d needs at least four distinct image points.");

        if (IsCollinear3D(objects, objectTolerance))
            throw new InvalidOperationException("match.pose3d object points are collinear or nearly collinear; pose is degenerate.");
        if (IsCollinear2D(imagePoints, imageTolerance))
            throw new InvalidOperationException("match.pose3d image points are collinear or nearly collinear; pose is degenerate.");
    }

    private static bool IsCollinear3D(Point3f[] points, double tolerance)
    {
        var origin = points[0];
        var direction = new double[3];
        var farthest = 0d;
        for (var index = 1; index < points.Length; index++)
        {
            var dx = points[index].X - origin.X;
            var dy = points[index].Y - origin.Y;
            var dz = points[index].Z - origin.Z;
            var length = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (length <= farthest) continue;
            farthest = length;
            direction = [dx / length, dy / length, dz / length];
        }
        if (farthest <= tolerance) return true;
        for (var index = 1; index < points.Length; index++)
        {
            var dx = points[index].X - origin.X;
            var dy = points[index].Y - origin.Y;
            var dz = points[index].Z - origin.Z;
            var crossX = dy * direction[2] - dz * direction[1];
            var crossY = dz * direction[0] - dx * direction[2];
            var crossZ = dx * direction[1] - dy * direction[0];
            if (Math.Sqrt(crossX * crossX + crossY * crossY + crossZ * crossZ) > tolerance) return false;
        }
        return true;
    }

    private static bool IsCollinear2D(IReadOnlyList<VisionPoint2D> points, double tolerance)
    {
        var origin = points[0];
        var direction = new double[2];
        var farthest = 0d;
        for (var index = 1; index < points.Count; index++)
        {
            var dx = points[index].X - origin.X;
            var dy = points[index].Y - origin.Y;
            var length = Math.Sqrt(dx * dx + dy * dy);
            if (length <= farthest) continue;
            farthest = length;
            direction = [dx / length, dy / length];
        }
        if (farthest <= tolerance) return true;
        for (var index = 1; index < points.Count; index++)
        {
            var dx = points[index].X - origin.X;
            var dy = points[index].Y - origin.Y;
            if (Math.Abs(dx * direction[1] - dy * direction[0]) > tolerance) return false;
        }
        return true;
    }

    private static long Quantize(double value, double tolerance)
        => (long)Math.Round(value / tolerance, MidpointRounding.AwayFromZero);

    private static double[] ParseNumberGrid(string? json, string parameter)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException($"match.pose3d {parameter} is required.");
        try
        {
            var values = JsonSerializer.Deserialize<double[]>(json);
            if (values is null)
                throw new InvalidOperationException($"match.pose3d {parameter} must be a JSON array of numbers.");
            if (values.Any(value => !double.IsFinite(value)))
                throw new InvalidOperationException($"match.pose3d {parameter} contains a non-finite number.");
            return values;
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"match.pose3d {parameter} is not valid JSON: {exception.Message}", exception);
        }
    }

    private static Point3f[] ParseObjectPoints(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException("match.pose3d objectPointsJson is required.");
        double[][]? rows;
        try
        {
            rows = JsonSerializer.Deserialize<double[][]>(json);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"match.pose3d objectPointsJson is not valid JSON: {exception.Message}", exception);
        }
        if (rows is null || rows.Length == 0)
            throw new InvalidOperationException("match.pose3d objectPointsJson must contain at least one point.");
        if (rows.Length > 10000)
            throw new InvalidOperationException("match.pose3d objectPointsJson budget exceeded (max 10000 points).");

        var result = new Point3f[rows.Length];
        for (var index = 0; index < rows.Length; index++)
        {
            var row = rows[index];
            if (row is null || row.Length != 3)
                throw new InvalidOperationException($"match.pose3d objectPointsJson row {index} must contain exactly 3 numbers (x,y,z).");
            if (row.Any(value => !double.IsFinite(value) || Math.Abs(value) > 1e9))
                throw new InvalidOperationException($"match.pose3d objectPointsJson row {index} contains a non-finite or out-of-range coordinate.");
            result[index] = new Point3f((float)row[0], (float)row[1], (float)row[2]);
        }
        return result;
    }

    private sealed record PoseCalibration(
        double[] Camera, double[] Distortion, CalibrationBinding Binding, string Hash, string LensModel, string IntrinsicsVersion);

    private sealed record PlanarityMetrics(bool Planar, double Rms, double Ratio, double Scale);

    private sealed class PoseMetrics
    {
        public int PointCount { get; init; }
        public int TrainingPointCount { get; init; }
        public int InlierCount { get; init; }
        public double InlierRatio { get; init; }
        public string InlierMaskJson { get; init; } = "[]";
        public string ResidualsJson { get; init; } = "[]";
        public string PointResidualsJson { get; init; } = "[]";
        public double ReprojectionRms { get; init; }
        public double MaxReprojectionError { get; init; }
        public double AllReprojectionRms { get; init; }
        public double AllMaxReprojectionError { get; init; }
        public int PositiveDepthCount { get; init; }
        public double PositiveDepthRatio { get; init; }
        public double MinDepth { get; init; }
        public double MaxDepth { get; init; }
        public double DepthRange { get; init; }
        public double RotationDeterminant { get; init; }
        public bool CheiralityPassed { get; init; }
        public double TranslationUncertainty { get; init; }
        public double RotationUncertainty { get; init; }
        public string TranslationStdJson { get; init; } = "[]";
        public string RotationStdJson { get; init; } = "[]";
        public string PoseUncertaintyJson { get; init; } = "{}";
        public string CalibrationAssetId { get; init; } = "";
        public string CalibrationVersion { get; init; } = "";
        public string CalibrationStatus { get; init; } = "unbound";
        public string CalibrationHash { get; init; } = "";
        public string CameraIntrinsicsVersion { get; init; } = "";
        public string CalibrationLensModel { get; init; } = "brown_conrady";
        public string CameraFrame { get; init; } = "camera";
        public string ObjectFrame { get; init; } = "object";
        public string RobotBaseFrame { get; init; } = "robot_base";
        public string ToolFrame { get; init; } = "object";
        public bool PlanarPointSet { get; init; }
        public bool NonCoplanar { get; init; }
        public double PlanarityRms { get; init; }
        public double PlanarityRatio { get; init; }
        public bool PoseAmbiguous { get; init; }
        public int AlternativeSolutionCount { get; init; }
        public double SecondBestReprojectionRms { get; init; }
        public double PlanarAmbiguityRatio { get; init; }
        public double PlanarAmbiguityRotationDeg { get; init; }
        public bool HoldoutEnabled { get; init; }
        public int HoldoutCount { get; init; }
        public string HoldoutIndicesJson { get; init; } = "[]";
        public double HoldoutRms { get; init; }
        public double HoldoutMaxError { get; init; }
        public bool HoldoutPassed { get; init; } = true;
        public bool UsedRansac { get; init; }
        public string Solver { get; init; } = "iterative";
        public string RansacMethod { get; init; } = "epnp";
        public double MaxReprojectionRms { get; init; }
        public double MaxHoldoutRms { get; init; }
        public int MinInliers { get; init; }
        public double MinInlierRatio { get; init; }
        public string QualityGate { get; init; } = "enforced";
        public bool CoordinateSystemConfirmed { get; init; }
        public bool AllowUnverifiedPose { get; init; }
        public bool RequireNonCoplanar { get; init; }
        public bool RejectAmbiguousPlanar { get; init; }
        public int[] OutlierIndices { get; init; } = [];
    }

    private static PoseCalibration ResolveCalibration(NodeExecutionContext context, NodeDefinition node)
    {
        var json = context.TryGetValue("calibrationJson", out var calibrationValue)
            ? calibrationValue.Require<string>("calibrationJson").Trim()
            : node.GetString("calibrationJson", "{}").Trim();
        var pinnedAsset = node.GetString("calibrationAsset", "").Trim();
        var pinnedVersion = node.GetString("calibrationVersion", "").Trim();
        if ((pinnedAsset.Length == 0) != (pinnedVersion.Length == 0))
            throw new InvalidOperationException(
                "match.pose3d.calibrationAssetIncomplete: calibrationAsset and calibrationVersion must be provided together so a calibration version cannot be silently ignored.");
        if (!string.IsNullOrWhiteSpace(json) && json != "{}")
        {
            var loaded = TransformPointCalibration.Load(json);
            var binding = TransformPointCalibration.ResolveBinding(loaded, pinnedAsset, pinnedVersion);
            if (loaded.LensModel is not (null or "brown_conrady"))
                throw new InvalidOperationException(
                    $"match.pose3d calibrationJson lens model '{loaded.LensModel}' is not supported for PnP; use a Brown-Conrady perspective model.");
            var modelCamera = loaded.Model.CameraMatrix.SelectMany(row => row).ToArray();
            var modelDistortion = loaded.Model.DistCoeffs.ToArray();
            var version = binding.Version.Length > 0 ? binding.Version : "inline-" + loaded.Hash[..12];
            return new PoseCalibration(modelCamera, modelDistortion, binding, loaded.Hash, loaded.LensModel ?? "brown_conrady", version);
        }

        var camera = ParseNumberGrid(node.GetString("cameraMatrixJson", "[1000,0,640,0,1000,360,0,0,1]"), "cameraMatrixJson");
        if (camera.Length != 9)
            throw new InvalidOperationException("match.pose3d cameraMatrixJson must contain exactly 9 numbers (row-major 3x3).");
        if (camera[0] <= 0 || camera[4] <= 0 || Math.Abs(camera[8]) < 1e-12)
            throw new InvalidOperationException("match.pose3d cameraMatrixJson must have positive fx/fy and a non-zero homogeneous scale.");
        var distortion = ParseNumberGrid(node.GetString("distortionJson", "[]"), "distortionJson");
        // OpenCV accepts 0, 4 (k1,k2,p1,p2), 5 (+k3), 8 (+k4..k6), 12 (+p3,s1..s4) or 14 (+tauX,tauY).
        if (distortion.Length is not (0 or 4 or 5 or 8 or 12 or 14))
            throw new InvalidOperationException(
                $"match.pose3d distortionJson must contain 0, 4, 5, 8, 12 or 14 numbers; got {distortion.Length}.");
        var inlineBinding = new CalibrationBinding(pinnedAsset, pinnedVersion, pinnedAsset.Length == 0 ? "unbound" : "bound");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new { camera, distortion })))).ToLowerInvariant();
        var intrinsicsVersion = inlineBinding.Version.Length > 0 ? inlineBinding.Version : "inline-" + hash[..12];
        return new PoseCalibration(camera, distortion, inlineBinding, hash, "brown_conrady", intrinsicsVersion);
    }

    private static SolvePnPMethod ParsePoseSolver(string name, out bool isRansac)
    {
        isRansac = false;
        switch (name)
        {
            case "iterative": return SolvePnPMethod.Iterative;
            case "p3p": return SolvePnPMethod.P3P;
            case "ap3p": return SolvePnPMethod.AP3P;
            case "epnp": return SolvePnPMethod.EPNP;
            case "sqpnp": return SolvePnPMethod.SQPNP;
            case "ippe": return SolvePnPMethod.IPPE;
            case "ippe-square" or "ippesquare": return SolvePnPMethod.IPPESquare;
            case "ransac" or "ransac-pnp" or "pnp-ransac":
                isRansac = true;
                return SolvePnPMethod.EPNP;
            default:
                throw new InvalidOperationException(
                    "match.pose3d solver must be iterative, p3p, ap3p, epnp, sqpnp, ippe, ippe-square, ransac or ransac-pnp.");
        }
    }

    private static PlanarityMetrics ComputePlanarity(Point3f[] objects)
    {
        var count = objects.Length;
        if (count == 0) return new PlanarityMetrics(true, 0, 0, 0);
        double meanX = 0, meanY = 0, meanZ = 0;
        foreach (var point in objects) { meanX += point.X; meanY += point.Y; meanZ += point.Z; }
        meanX /= count; meanY /= count; meanZ /= count;
        double sxx = 0, syy = 0, szz = 0, sxy = 0, sxz = 0, syz = 0;
        foreach (var point in objects)
        {
            var dx = point.X - meanX;
            var dy = point.Y - meanY;
            var dz = point.Z - meanZ;
            sxx += dx * dx; syy += dy * dy; szz += dz * dz;
            sxy += dx * dy; sxz += dx * dz; syz += dy * dz;
        }
        var matrix = new double[3, 3];
        matrix[0, 0] = sxx; matrix[0, 1] = matrix[1, 0] = sxy; matrix[0, 2] = matrix[2, 0] = sxz;
        matrix[1, 1] = syy; matrix[1, 2] = matrix[2, 1] = syz; matrix[2, 2] = szz;
        for (var iteration = 0; iteration < 50; iteration++)
        {
            var p = 0; var q = 1; var maxOffDiagonal = Math.Abs(matrix[0, 1]);
            if (Math.Abs(matrix[0, 2]) > maxOffDiagonal) { p = 0; q = 2; maxOffDiagonal = Math.Abs(matrix[0, 2]); }
            if (Math.Abs(matrix[1, 2]) > maxOffDiagonal) { p = 1; q = 2; maxOffDiagonal = Math.Abs(matrix[1, 2]); }
            if (maxOffDiagonal < 1e-15) break;
            var angle = 0.5 * Math.Atan2(2 * matrix[p, q], matrix[q, q] - matrix[p, p]);
            var cosine = Math.Cos(angle);
            var sine = Math.Sin(angle);
            var app = matrix[p, p];
            var aqq = matrix[q, q];
            var apq = matrix[p, q];
            matrix[p, p] = cosine * cosine * app - 2 * sine * cosine * apq + sine * sine * aqq;
            matrix[q, q] = sine * sine * app + 2 * sine * cosine * apq + cosine * cosine * aqq;
            matrix[p, q] = matrix[q, p] = 0;
            for (var k = 0; k < 3; k++)
            {
                if (k == p || k == q) continue;
                var akp = matrix[k, p];
                var akq = matrix[k, q];
                matrix[k, p] = matrix[p, k] = cosine * akp - sine * akq;
                matrix[k, q] = matrix[q, k] = sine * akp + cosine * akq;
            }
        }
        var minEigen = Math.Max(0, Math.Min(matrix[0, 0], Math.Min(matrix[1, 1], matrix[2, 2])));
        var rms = Math.Sqrt(minEigen / count);
        var scale = Math.Max(1e-9, Math.Max(
            objects.Max(point => point.X) - objects.Min(point => point.X),
            Math.Max(objects.Max(point => point.Y) - objects.Min(point => point.Y),
                objects.Max(point => point.Z) - objects.Min(point => point.Z))));
        var ratio = rms / scale;
        var planar = rms <= Math.Max(scale * 1e-5, 1e-6);
        return new PlanarityMetrics(planar, rms, ratio, scale);
    }

    private static PoseMetrics BasePoseMetrics(
        int pointCount, int trainingPointCount, PoseCalibration calibration,
        string objectFrame, string cameraFrame, string robotBaseFrame, string toolFrame,
        string solver, bool usedRansac, string ransacMethod, PlanarityMetrics planarity,
        double maxRms, double maxHoldoutRms, int minInliers, double minInlierRatio,
        bool coordinateSystemConfirmed, bool allowUnverifiedPose, bool requireNonCoplanar,
        bool rejectAmbiguousPlanar, string qualityGate)
        => new()
        {
            PointCount = pointCount,
            TrainingPointCount = trainingPointCount,
            InlierMaskJson = JsonSerializer.Serialize(new int[pointCount]),
            ResidualsJson = "[]",
            PointResidualsJson = "[]",
            CalibrationAssetId = calibration.Binding.Asset,
            CalibrationVersion = calibration.Binding.Version,
            CalibrationStatus = calibration.Binding.Status,
            CalibrationHash = calibration.Hash,
            CameraIntrinsicsVersion = calibration.IntrinsicsVersion,
            CalibrationLensModel = calibration.LensModel,
            CameraFrame = cameraFrame,
            ObjectFrame = objectFrame,
            RobotBaseFrame = robotBaseFrame,
            ToolFrame = toolFrame,
            PlanarPointSet = planarity.Planar,
            NonCoplanar = !planarity.Planar,
            PlanarityRms = planarity.Rms,
            PlanarityRatio = planarity.Ratio,
            HoldoutEnabled = trainingPointCount != pointCount,
            HoldoutCount = pointCount - trainingPointCount,
            HoldoutIndicesJson = JsonSerializer.Serialize(Enumerable.Range(trainingPointCount, pointCount - trainingPointCount).ToArray()),
            HoldoutPassed = true,
            UsedRansac = usedRansac,
            Solver = solver,
            RansacMethod = ransacMethod,
            MaxReprojectionRms = maxRms,
            MaxHoldoutRms = maxHoldoutRms,
            MinInliers = minInliers,
            MinInlierRatio = minInlierRatio,
            QualityGate = qualityGate,
            CoordinateSystemConfirmed = coordinateSystemConfirmed,
            AllowUnverifiedPose = allowUnverifiedPose,
            RequireNonCoplanar = requireNonCoplanar,
            RejectAmbiguousPlanar = rejectAmbiguousPlanar
        };

    private static void AddPoseOutputs(Dictionary<string, VisionValue> outputs, PoseMetrics m)
    {
        outputs["pointCount"] = VisionValue.Integer(m.PointCount);
        outputs["trainingPointCount"] = VisionValue.Integer(m.TrainingPointCount);
        outputs["inlierCount"] = VisionValue.Integer(m.InlierCount);
        outputs["inlierRatio"] = VisionValue.Double(m.InlierRatio);
        outputs["inlierMask"] = VisionValue.String(m.InlierMaskJson);
        outputs["inlierMaskJson"] = VisionValue.String(m.InlierMaskJson);
        outputs["residualsJson"] = VisionValue.String(m.ResidualsJson);
        outputs["pointResidualsJson"] = VisionValue.String(m.PointResidualsJson);
        outputs["reprojectionRms"] = VisionValue.Double(m.ReprojectionRms);
        outputs["reprojectionError"] = VisionValue.Double(m.ReprojectionRms);
        outputs["maxReprojectionError"] = VisionValue.Double(m.MaxReprojectionError);
        outputs["maxError"] = VisionValue.Double(m.MaxReprojectionError);
        outputs["allReprojectionRms"] = VisionValue.Double(m.AllReprojectionRms);
        outputs["allMaxReprojectionError"] = VisionValue.Double(m.AllMaxReprojectionError);
        outputs["positiveDepthCount"] = VisionValue.Integer(m.PositiveDepthCount);
        outputs["positiveDepthRatio"] = VisionValue.Double(m.PositiveDepthRatio);
        outputs["depthMin"] = VisionValue.Double(m.MinDepth);
        outputs["depthMax"] = VisionValue.Double(m.MaxDepth);
        outputs["depthRange"] = VisionValue.Double(m.DepthRange);
        outputs["rotationDeterminant"] = VisionValue.Double(m.RotationDeterminant);
        outputs["cheiralityPassed"] = VisionValue.Boolean(m.CheiralityPassed);
        outputs["translationUncertainty"] = VisionValue.Double(m.TranslationUncertainty);
        outputs["rotationUncertainty"] = VisionValue.Double(m.RotationUncertainty);
        outputs["rotationUncertaintyDeg"] = VisionValue.Double(m.RotationUncertainty);
        outputs["translationUncertaintyJson"] = VisionValue.String(m.TranslationStdJson);
        outputs["rotationUncertaintyJson"] = VisionValue.String(m.RotationStdJson);
        outputs["translationStdJson"] = VisionValue.String(m.TranslationStdJson);
        outputs["rotationStdJson"] = VisionValue.String(m.RotationStdJson);
        outputs["poseUncertaintyJson"] = VisionValue.String(m.PoseUncertaintyJson);
        outputs["calibrationAssetId"] = VisionValue.String(m.CalibrationAssetId);
        outputs["calibrationAsset"] = VisionValue.String(m.CalibrationAssetId);
        outputs["calibrationVersion"] = VisionValue.String(m.CalibrationVersion);
        outputs["calibrationStatus"] = VisionValue.String(m.CalibrationStatus);
        outputs["calibrationHash"] = VisionValue.String(m.CalibrationHash);
        outputs["cameraIntrinsicsVersion"] = VisionValue.String(m.CameraIntrinsicsVersion);
        outputs["calibrationLensModel"] = VisionValue.String(m.CalibrationLensModel);
        outputs["cameraFrame"] = VisionValue.String(m.CameraFrame);
        outputs["objectFrame"] = VisionValue.String(m.ObjectFrame);
        outputs["robotBaseFrame"] = VisionValue.String(m.RobotBaseFrame);
        outputs["baseFrame"] = VisionValue.String(m.RobotBaseFrame);
        outputs["toolFrame"] = VisionValue.String(m.ToolFrame);
        outputs["cameraAxisConvention"] = VisionValue.String("opencv-optical: +X right, +Y down, +Z forward");
        outputs["robotAxisConvention"] = VisionValue.String("right-handed (axes declared by robotBaseFrame/toolFrame)");
        outputs["frameConventionJson"] = VisionValue.String(JsonSerializer.Serialize(new
        {
            cameraFrame = m.CameraFrame,
            objectFrame = m.ObjectFrame,
            robotBaseFrame = m.RobotBaseFrame,
            toolFrame = m.ToolFrame,
            cameraAxisConvention = "opencv-optical: +X right, +Y down, +Z forward",
            robotAxisConvention = "right-handed"
        }));
        outputs["planarPointSet"] = VisionValue.Boolean(m.PlanarPointSet);
        outputs["coplanar"] = VisionValue.Boolean(m.PlanarPointSet);
        outputs["nonCoplanar"] = VisionValue.Boolean(m.NonCoplanar);
        outputs["planarityRms"] = VisionValue.Double(m.PlanarityRms);
        outputs["planarityRatio"] = VisionValue.Double(m.PlanarityRatio);
        outputs["poseAmbiguous"] = VisionValue.Boolean(m.PoseAmbiguous);
        outputs["planarPoseAmbiguous"] = VisionValue.Boolean(m.PoseAmbiguous);
        outputs["alternativeSolutionCount"] = VisionValue.Integer(m.AlternativeSolutionCount);
        outputs["secondBestReprojectionRms"] = VisionValue.Double(m.SecondBestReprojectionRms);
        outputs["planarAmbiguityRatio"] = VisionValue.Double(m.PlanarAmbiguityRatio);
        outputs["planarAmbiguityRotationDeg"] = VisionValue.Double(m.PlanarAmbiguityRotationDeg);
        outputs["holdoutEnabled"] = VisionValue.Boolean(m.HoldoutEnabled);
        outputs["holdoutCount"] = VisionValue.Integer(m.HoldoutCount);
        outputs["holdoutIndices"] = VisionValue.String(m.HoldoutIndicesJson);
        outputs["holdoutRms"] = VisionValue.Double(m.HoldoutRms);
        outputs["holdoutMaxError"] = VisionValue.Double(m.HoldoutMaxError);
        outputs["holdoutPassed"] = VisionValue.Boolean(m.HoldoutPassed);
        outputs["solver"] = VisionValue.String(m.Solver);
        outputs["useRansac"] = VisionValue.Boolean(m.UsedRansac);
        outputs["ransacMethod"] = VisionValue.String(m.RansacMethod);
    }

    private static void AddPoseSummary(Dictionary<string, object?> summary, PoseMetrics m)
    {
        summary["solver"] = m.Solver;
        summary["usedRansac"] = m.UsedRansac;
        summary["ransacMethod"] = m.RansacMethod;
        summary["pointCount"] = m.PointCount;
        summary["trainingPointCount"] = m.TrainingPointCount;
        summary["inlierCount"] = m.InlierCount;
        summary["inlierRatio"] = Math.Round(m.InlierRatio, 6);
        summary["inlierMask"] = m.InlierMaskJson;
        summary["residualsJson"] = m.ResidualsJson;
        summary["pointResidualsJson"] = m.PointResidualsJson;
        summary["reprojectionRms"] = Math.Round(m.ReprojectionRms, 5);
        summary["reprojectionError"] = Math.Round(m.ReprojectionRms, 5);
        summary["maxReprojectionError"] = Math.Round(m.MaxReprojectionError, 5);
        summary["maxError"] = Math.Round(m.MaxReprojectionError, 5);
        summary["allReprojectionRms"] = Math.Round(m.AllReprojectionRms, 5);
        summary["allMaxReprojectionError"] = Math.Round(m.AllMaxReprojectionError, 5);
        summary["positiveDepthCount"] = m.PositiveDepthCount;
        summary["positiveDepthRatio"] = Math.Round(m.PositiveDepthRatio, 6);
        summary["depthMin"] = Math.Round(m.MinDepth, 5);
        summary["depthMax"] = Math.Round(m.MaxDepth, 5);
        summary["depthRange"] = Math.Round(m.DepthRange, 5);
        summary["rotationDeterminant"] = m.RotationDeterminant;
        summary["cheiralityPassed"] = m.CheiralityPassed;
        summary["translationUncertainty"] = Math.Round(m.TranslationUncertainty, 8);
        summary["rotationUncertainty"] = Math.Round(m.RotationUncertainty, 8);
        summary["translationUncertaintyJson"] = m.TranslationStdJson;
        summary["rotationUncertaintyJson"] = m.RotationStdJson;
        summary["poseUncertaintyJson"] = m.PoseUncertaintyJson;
        summary["calibrationAssetId"] = m.CalibrationAssetId;
        summary["calibrationVersion"] = m.CalibrationVersion;
        summary["calibrationStatus"] = m.CalibrationStatus;
        summary["calibrationHash"] = m.CalibrationHash;
        summary["cameraIntrinsicsVersion"] = m.CameraIntrinsicsVersion;
        summary["calibrationLensModel"] = m.CalibrationLensModel;
        summary["cameraFrame"] = m.CameraFrame;
        summary["objectFrame"] = m.ObjectFrame;
        summary["robotBaseFrame"] = m.RobotBaseFrame;
        summary["toolFrame"] = m.ToolFrame;
        summary["cameraAxisConvention"] = "opencv-optical: +X right, +Y down, +Z forward";
        summary["robotAxisConvention"] = "right-handed";
        summary["planarPointSet"] = m.PlanarPointSet;
        summary["coplanar"] = m.PlanarPointSet;
        summary["nonCoplanar"] = m.NonCoplanar;
        summary["planarityRms"] = Math.Round(m.PlanarityRms, 8);
        summary["planarityRatio"] = Math.Round(m.PlanarityRatio, 10);
        summary["poseAmbiguous"] = m.PoseAmbiguous;
        summary["alternativeSolutionCount"] = m.AlternativeSolutionCount;
        summary["secondBestReprojectionRms"] = Math.Round(m.SecondBestReprojectionRms, 5);
        summary["planarAmbiguityRatio"] = Math.Round(m.PlanarAmbiguityRatio, 6);
        summary["planarAmbiguityRotationDeg"] = Math.Round(m.PlanarAmbiguityRotationDeg, 4);
        summary["holdoutEnabled"] = m.HoldoutEnabled;
        summary["holdoutCount"] = m.HoldoutCount;
        summary["holdoutIndices"] = m.HoldoutIndicesJson;
        summary["holdoutRms"] = Math.Round(m.HoldoutRms, 5);
        summary["holdoutMaxError"] = Math.Round(m.HoldoutMaxError, 5);
        summary["holdoutPassed"] = m.HoldoutPassed;
        summary["maxReprojectionRms"] = m.MaxReprojectionRms;
        summary["maxHoldoutRms"] = m.MaxHoldoutRms;
        summary["qualityGate"] = m.QualityGate;
        summary["outlierIndices"] = m.OutlierIndices;
        summary["coordinateSystemConfirmed"] = m.CoordinateSystemConfirmed;
        summary["allowUnverifiedPose"] = m.AllowUnverifiedPose;
        summary["algorithmBackend"] = "opencv";
    }

    private string BuildPoseDiagnostics(
        PoseMetrics m, Stopwatch timer, bool found, string? reason,
        double? x, double? y, double? z, double? rx, double? ry, double? rz)
        => CoordinateValidation.Diagnostics(
            Type, ("found", found), ("reason", reason), ("solver", m.Solver),
            ("usedRansac", m.UsedRansac), ("ransacMethod", m.RansacMethod),
            ("pointCount", m.PointCount), ("trainingPointCount", m.TrainingPointCount),
            ("inlierCount", m.InlierCount), ("inlierRatio", m.InlierRatio), ("inlierMask", m.InlierMaskJson),
            ("residualsJson", m.ResidualsJson), ("pointResidualsJson", m.PointResidualsJson),
            ("reprojectionRms", m.ReprojectionRms), ("reprojectionError", m.ReprojectionRms),
            ("maxReprojectionError", m.MaxReprojectionError), ("maxError", m.MaxReprojectionError),
            ("allReprojectionRms", m.AllReprojectionRms), ("allMaxReprojectionError", m.AllMaxReprojectionError),
            ("positiveDepthCount", m.PositiveDepthCount), ("positiveDepthRatio", m.PositiveDepthRatio),
            ("minCameraDepth", m.MinDepth), ("depthMin", m.MinDepth), ("depthMax", m.MaxDepth), ("depthRange", m.DepthRange),
            ("rotationDeterminant", m.RotationDeterminant), ("cheiralityPassed", m.CheiralityPassed),
            ("translationUncertainty", m.TranslationUncertainty), ("rotationUncertainty", m.RotationUncertainty),
            ("translationUncertaintyJson", m.TranslationStdJson), ("rotationUncertaintyJson", m.RotationStdJson),
            ("poseUncertaintyJson", m.PoseUncertaintyJson),
            ("calibrationAssetId", m.CalibrationAssetId), ("calibrationVersion", m.CalibrationVersion),
            ("calibrationStatus", m.CalibrationStatus), ("calibrationHash", m.CalibrationHash),
            ("cameraIntrinsicsVersion", m.CameraIntrinsicsVersion), ("calibrationLensModel", m.CalibrationLensModel),
            ("cameraFrame", m.CameraFrame), ("objectFrame", m.ObjectFrame), ("robotBaseFrame", m.RobotBaseFrame),
            ("toolFrame", m.ToolFrame), ("cameraAxisConvention", "opencv-optical: +X right, +Y down, +Z forward"),
            ("robotAxisConvention", "right-handed"),
            ("planarPointSet", m.PlanarPointSet), ("coplanar", m.PlanarPointSet), ("nonCoplanar", m.NonCoplanar),
            ("planarityRms", m.PlanarityRms), ("planarityRatio", m.PlanarityRatio),
            ("poseAmbiguous", m.PoseAmbiguous), ("alternativeSolutionCount", m.AlternativeSolutionCount),
            ("secondBestReprojectionRms", m.SecondBestReprojectionRms), ("planarAmbiguityRatio", m.PlanarAmbiguityRatio),
            ("planarAmbiguityRotationDeg", m.PlanarAmbiguityRotationDeg),
            ("holdoutEnabled", m.HoldoutEnabled), ("holdoutCount", m.HoldoutCount), ("holdoutIndices", m.HoldoutIndicesJson),
            ("holdoutRms", m.HoldoutRms), ("holdoutMaxError", m.HoldoutMaxError), ("holdoutPassed", m.HoldoutPassed),
            ("x", x), ("y", y), ("z", z), ("rxDeg", rx), ("ryDeg", ry), ("rzDeg", rz),
            ("eulerOrder", "ZYX"), ("eulerConvention", "intrinsic"),
            ("eulerComposition", VisionRotation3D.Composition("ZYX", "intrinsic")), ("angleUnit", "deg"),
            ("qualityGatePassed", m.QualityGate == "disabled" || m.ReprojectionRms <= m.MaxReprojectionRms + 1e-9),
            ("qualityGate", m.QualityGate), ("maxReprojectionRms", m.MaxReprojectionRms),
            ("maxHoldoutRms", m.MaxHoldoutRms), ("minInliers", m.MinInliers), ("minInlierRatio", m.MinInlierRatio),
            ("outlierIndices", m.OutlierIndices), ("coordinateSystemConfirmed", m.CoordinateSystemConfirmed),
            ("allowUnverifiedPose", m.AllowUnverifiedPose), ("requireNonCoplanar", m.RequireNonCoplanar),
            ("rejectAmbiguousPlanar", m.RejectAmbiguousPlanar), ("elapsedMs", timer.Elapsed.TotalMilliseconds));

    private NodeExecutorResult Fail(string reason, Stopwatch timer, PoseMetrics metrics)
    {
        var diagnostics = BuildPoseDiagnostics(metrics, timer, false, reason, null, null, null, null, null, null);
        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["found"] = VisionValue.Boolean(false),
            ["pointCount"] = VisionValue.Integer(metrics.PointCount),
            ["qualityGatePassed"] = VisionValue.Boolean(false),
            ["qualityGate"] = VisionValue.String(metrics.QualityGate),
            ["outlierIndices"] = VisionValue.String(JsonSerializer.Serialize(metrics.OutlierIndices)),
            ["coordinateSystemConfirmed"] = VisionValue.Boolean(metrics.CoordinateSystemConfirmed),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        AddPoseOutputs(outputs, metrics);
        var summary = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["found"] = false, ["reason"] = reason, ["solver"] = metrics.Solver,
            ["pointCount"] = metrics.PointCount, ["reprojectionRms"] = Math.Round(metrics.ReprojectionRms, 5),
            ["maxError"] = Math.Round(metrics.MaxReprojectionError, 5),
            ["qualityGate"] = metrics.QualityGate, ["qualityGatePassed"] = false,
            ["outlierIndices"] = metrics.OutlierIndices,
            ["coordinateSystemConfirmed"] = metrics.CoordinateSystemConfirmed,
            ["allowUnverifiedPose"] = metrics.AllowUnverifiedPose,
            ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
            ["algorithmBackend"] = "opencv", ["diagnostics"] = diagnostics
        };
        AddPoseSummary(summary, metrics);
        return new NodeExecutorResult(outputs, summary);
    }

    private static NodeExecutorResult Missing(string reason, int pointCount, Stopwatch timer,
        double? reprojectionRms = null, double? maxError = null, string qualityGate = "enforced", IReadOnlyList<int>? outlierIndices = null)
    {
        var diagnostics = CoordinateValidation.Diagnostics(
            "match.pose3d", ("found", false), ("reason", reason), ("pointCount", pointCount),
            ("reprojectionRms", reprojectionRms), ("maxError", maxError), ("qualityGatePassed", false),
            ("qualityGate", qualityGate), ("outlierIndices", outlierIndices ?? Array.Empty<int>()),
            ("elapsedMs", timer.Elapsed.TotalMilliseconds));
        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["found"] = VisionValue.Boolean(false),
            ["pointCount"] = VisionValue.Integer(pointCount),
            ["qualityGatePassed"] = VisionValue.Boolean(false),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        if (reprojectionRms is { } rms) outputs["reprojectionRms"] = VisionValue.Double(rms);
        if (maxError is { } error) outputs["maxError"] = VisionValue.Double(error);
        outputs["qualityGate"] = VisionValue.String(qualityGate);
        outputs["outlierIndices"] = VisionValue.String(JsonSerializer.Serialize(outlierIndices ?? Array.Empty<int>()));
        return new NodeExecutorResult(outputs,
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["found"] = false, ["reason"] = reason, ["pointCount"] = pointCount,
                ["reprojectionRms"] = reprojectionRms, ["maxError"] = maxError,
                ["qualityGate"] = qualityGate, ["outlierIndices"] = outlierIndices ?? Array.Empty<int>(),
                ["qualityGatePassed"] = false,
                ["algorithmBackend"] = "opencv", ["diagnostics"] = diagnostics
            });
    }
}
