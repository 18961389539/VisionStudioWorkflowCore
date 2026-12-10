using VisionStudio.Algorithms;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 5B-1 · feature.edgeSubpixel：沿搜索线做亚像素边缘定位。
/// 输出 found / point / strength / fitError / sampleCount / searchLine；
/// 未找到超过对比度阈值的边缘时 found=false（summary.reason 说明原因），不抛异常。
/// </summary>
public sealed class EdgeSubpixelNode : IVisionNodeExecutor, IVisionNodeDefinitionValidator
{
    public string Type => "feature.edgeSubpixel";

    void IVisionNodeDefinitionValidator.ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
        => MeasurementDefinitionValidation.SearchLine(node, catalog, connectedInputs);


    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        => CaliperNode.ExecuteShared(context, node, cancellationToken, "minContrast", 8, "parabolic");
}

/// <summary>
/// 5B-2 · measure.caliperLine：卡尺找线——沿搜索线定位最强（或指定方向）边缘，
/// 输出过边缘点且垂直于搜索方向的直线（搜索线横穿边缘时即工件边缘本身）。
/// </summary>
public sealed class CaliperLineNode : IVisionNodeExecutor, IVisionNodeDefinitionValidator
{
    public string Type => "measure.caliperLine";

    void IVisionNodeDefinitionValidator.ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
    {
        MeasurementDefinitionValidation.SearchLine(node, catalog, connectedInputs);
        MeasurementDefinitionValidation.CaliperSamples(node, catalog, 3);
    }


    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var sourceImage = context.RequireImage("image");
        if (sourceImage.Mat.Empty())
            throw new InvalidOperationException("Caliper line measurement requires a non-empty image.");

        var search = SubpixelEdgeCore.ResolveSearchLine(context, node);
        var common = CaliperSamplingSettings.Resolve(node, "direction", defaultSampleWidth: 5, defaultCaliperCount: 9, maxCaliperCount: 101);
        var sampleWidth = common.SampleWidth;
        var minContrast = common.MinContrast;
        var polarity = common.Polarity;
        var direction = common.Direction;
        var refine = SubpixelEdgeCore.ChoiceParameter(node, "refine", "parabolic", "parabolic", "none");
        var sigma = common.Sigma;
        var edgeLength = Math.Clamp(SubpixelEdgeCore.RequireFiniteParameter(node, "edgeLength", 0), 0, 10000);
        var caliperCount = common.CaliperCount;
        var minValidCalipers = common.MinValidCalipers;
        var maxFitOutliers = common.MaxFitOutliers;
        var fitOutlierThreshold = common.FitOutlierThreshold;
        var maxFitError = common.MaxFitError;
        var acceptanceMetric = SubpixelEdgeCore.ChoiceParameter(node, "acceptanceMetric", "all", "all", "robust");
        var minAxialCoverageRatio = SubpixelEdgeCore.RequireFiniteParameter(node, "minAxialCoverageRatio", 0);
        if (minAxialCoverageRatio is < 0 or > 1)
            throw new InvalidOperationException("measure.caliperLine minAxialCoverageRatio must be within 0..1 (0 disables).");
        var extrapolatePx = SubpixelEdgeCore.RequireFiniteParameter(node, "extrapolatePx", 0);
        if (extrapolatePx is < 0 or > 100000)
            throw new InvalidOperationException("measure.caliperLine extrapolatePx must be within 0..100000 (0 disables).");
        var roi = ContourNodesHelper.ResolveRoi(context, node);

        Mat? mask = null;
        try
        {
            if (roi is not null)
                mask = roi.BuildMaskForMeasurement(sourceImage.Mat.Size(), cancellationToken);
            var gray = PreprocessImageHelpers.ToGray8(sourceImage.Mat, out var autoGray, out var owned);
            try
            {
                var (start, end, baseClamped, baseIntersects) = SubpixelEdgeCore.ClampLine(search.Start, search.End, gray.Cols, gray.Rows);
                var length = MeasurementMath.Hypot(search.End.X - search.Start.X, search.End.Y - search.Start.Y);
                if (length < 2)
                    throw new InvalidOperationException("The search line is too short (minimum 2 px).");
                var span = edgeLength > 0 ? edgeLength : length;
                var tangentX = -(search.End.Y - search.Start.Y) / length;
                var tangentY = (search.End.X - search.Start.X) / length;
                var points = new List<VisionPoint2D>(caliperCount);
                var pointStations = new List<int>(caliperCount);
                var strengths = new List<double>(caliperCount);
                // 逐卡尺有界诊断：状态/强度/拟合误差/裁剪长度/候选数，局部遮挡可定位。
                const int maxStationDiagnostics = 256;
                var stationDiagnostics = new List<object>(Math.Min(caliperCount, maxStationDiagnostics));
                void RecordStation(int index, string status, double profileLength, bool clipped,
                    double? strength = null, double? fitError = null, int candidateCount = 0)
                {
                    if (stationDiagnostics.Count >= maxStationDiagnostics) return;
                    stationDiagnostics.Add(new { index, status, profileLength, clipped, strength, fitError, candidateCount });
                }
                var failures = 0;
                var outsideImage = 0;
                var shortAfterClip = 0;
                var profilesWithoutFiniteSamples = 0;
                var profilesWithInsufficientContiguousSamples = 0;
                var profilesClipped = 0;
                var anyProfileClipped = false;
                var overlays = new List<VisionOverlay>();
                if (baseIntersects)
                    overlays.Add(new("caliper-line-search", VisionOverlayType.Line, X: start.X, Y: start.Y, X2: end.X, Y2: end.Y, Stroke: "#597ef7", StrokeWidth: 1.5));
                for (var i = 0; i < caliperCount; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var offset = caliperCount == 1 ? 0 : (i / (double)(caliperCount - 1) - 0.5) * span;
                    var offsetX = tangentX * offset;
                    var offsetY = tangentY * offset;
                    var requestedStart = new VisionPoint2D(search.Start.X + offsetX, search.Start.Y + offsetY);
                    var requestedEnd = new VisionPoint2D(search.End.X + offsetX, search.End.Y + offsetY);
                    if (SubpixelEdgeCore.SegmentBoundsOutsideImage(requestedStart, requestedEnd, gray.Cols, gray.Rows))
                    { failures++; outsideImage++; RecordStation(i, "search-region-outside-image", 0, false); continue; }
                    var (profileStart, profileEnd, profileClamped, profileIntersects) =
                        SubpixelEdgeCore.ClampLine(requestedStart, requestedEnd, gray.Cols, gray.Rows, 10_005_000);
                    if (profileClamped) { profilesClipped++; anyProfileClipped = true; }
                    if (!profileIntersects) { failures++; outsideImage++; RecordStation(i, "search-region-outside-image", 0, profileClamped); continue; }
                    var profileLength = MeasurementMath.Hypot(profileEnd.X - profileStart.X, profileEnd.Y - profileStart.Y);
                    if (profileLength < 2)
                    { failures++; shortAfterClip++; RecordStation(i, "clipped-too-short", profileLength, profileClamped); continue; }
                    overlays.Add(new($"caliper-line-profile-{i}", VisionOverlayType.Line,
                        X: profileStart.X, Y: profileStart.Y, X2: profileEnd.X, Y2: profileEnd.Y,
                        Stroke: "#91d5ff", StrokeWidth: 0.8));
                    var profile = SubpixelEdgeCore.SampleProfile(gray, mask, profileStart, profileEnd, sampleWidth, out _, out var lineSpacing, cancellationToken);
                    var stationCandidates = new List<CaliperEdgeCandidate>();
                    var edge = SubpixelEdgeCore.FindEdge(profile, lineSpacing, polarity, minContrast, direction, refine, sigma, cancellationToken, stationCandidates);
                    if (!edge.Found)
                    {
                        failures++;
                        if (edge.Reason == "profile-has-no-finite-samples") profilesWithoutFiniteSamples++;
                        if (edge.Reason == "profile-has-insufficient-contiguous-samples") profilesWithInsufficientContiguousSamples++;
                        RecordStation(i, edge.Reason, profileLength, profileClamped, candidateCount: stationCandidates.Count);
                        continue;
                    }
                    points.Add(SubpixelEdgeCore.Locate(profileStart, profileEnd, edge.Position));
                    pointStations.Add(i);
                    strengths.Add(edge.Strength);
                    RecordStation(i, "ok", profileLength, profileClamped, edge.Strength,
                        double.IsFinite(edge.FitError) && edge.FitError >= 0 ? edge.FitError : null, stationCandidates.Count);
                }
                var fit = FitCaliperLine(points, maxFitOutliers, fitOutlierThreshold);
                var fitSpan = fit?.Line.Length ?? 0;
                var lineSpan = fitSpan + 2 * extrapolatePx;
                var angleUncertaintyDeg = FitAngleUncertaintyDeg(fit, points);
                var allResiduals = fit is not null ? LineResiduals(Enumerable.Range(0, points.Count).ToArray(), points, fit.Line) : [];
                var allRms = allResiduals.Length > 0 ? Math.Sqrt(allResiduals.Sum(r => r * r) / allResiduals.Length) : (double?)null;
                var allMax = allResiduals.Length > 0 ? allResiduals.Max() : (double?)null;
                var acceptanceError = acceptanceMetric == "all" ? allMax : fit?.Error;
                var fitErrorExceedsLimit = acceptanceError is not null && maxFitError > 0 && acceptanceError > maxFitError;

                // 数量够不代表空间覆盖够：3 个聚在一起的站点也能拟合出一条直线。
                var usedStations = fit is not null ? fit.UsedIndices.Select(index => pointStations[index]).ToArray() : [];
                var axialSpanUsed = 0d;
                var axialCoverageRatio = 1d;
                if (caliperCount >= 2 && usedStations.Length > 0)
                {
                    var offsets = usedStations.Select(station => (station / (double)(caliperCount - 1) - 0.5) * span).ToArray();
                    axialSpanUsed = offsets.Max() - offsets.Min();
                    axialCoverageRatio = span > 1e-12 ? Math.Clamp(axialSpanUsed / span, 0, 1) : 0;
                }
                var axialCoverageOk = minAxialCoverageRatio <= 0 || axialCoverageRatio >= minAxialCoverageRatio - 1e-9;
                var geometryFound = fit is not null && fit.UsedIndices.Length >= minValidCalipers && !fitErrorExceedsLimit;
                var found = geometryFound && axialCoverageOk;
                var reportedSearchLine = baseIntersects ? new VisionLine2D(start, end) : search;

                var outputs = new Dictionary<string, VisionValue>
                {
                    ["image"] = VisionValue.Image(sourceImage.CloneOwned()),
                    ["found"] = VisionValue.Boolean(found),
                    ["searchLine"] = VisionValue.Line(reportedSearchLine),
                    ["sampleCount"] = VisionValue.Integer(fit?.UsedIndices.Length ?? points.Count),
                    ["ignoredCount"] = VisionValue.Integer(fit?.IgnoredIndices.Length ?? 0),
                    ["acceptanceMetric"] = VisionValue.String(acceptanceMetric),
                    ["axialSpanUsed"] = VisionValue.Double(axialSpanUsed),
                    ["axialCoverageRatio"] = VisionValue.Double(axialCoverageRatio),
                    ["minAxialCoverageRatio"] = VisionValue.Double(minAxialCoverageRatio),
                    // 拟合线只覆盖保留点的投影范围：把请求跨度和实际跨度分开，避免下游把外推段当真实量测。
                    ["requestedSpan"] = VisionValue.Double(span),
                    ["fitSpan"] = VisionValue.Double(fitSpan),
                    ["lineSpan"] = VisionValue.Double(lineSpan),
                    ["extrapolatePx"] = VisionValue.Double(extrapolatePx),
                    ["caliperDiagnosticsJson"] = VisionValue.String(System.Text.Json.JsonSerializer.Serialize(stationDiagnostics)),
                    ["caliperDiagnosticsTruncated"] = VisionValue.Boolean(caliperCount > stationDiagnostics.Count),
                    ["angleUncertaintyAvailable"] = VisionValue.Boolean(angleUncertaintyDeg is not null),
                    ["angleUncertaintyKind"] = VisionValue.String("conditional-standard-error; degenerate support returns null")
                };
                if (angleUncertaintyDeg is { } uncertainty) outputs["angleUncertaintyDeg"] = VisionValue.Double(uncertainty);

                if (fit is not null)
                {
                    var usedPoints = fit.UsedIndices.Select(index => points[index]).ToArray();
                    var usedStrengths = fit.UsedIndices.Select(index => strengths[index]).ToArray();
                    // Keep the computed fit-quality metric available for downstream diagnostics
                    // even when the acceptance gate rejects the geometry.
                    outputs["fitError"] = VisionValue.Double(fit.Error);
                    outputs["allRms"] = VisionValue.Double(allRms!.Value);
                    outputs["allMaxResidual"] = VisionValue.Double(allMax!.Value);
                    outputs["robustRms"] = VisionValue.Double(fit.Error);
                    outputs["robustMaxResidual"] = VisionValue.Double(LineResiduals(fit.UsedIndices, points, fit.Line).Max());
                    outputs["ignoredStationsJson"] = VisionValue.String(System.Text.Json.JsonSerializer.Serialize(fit.IgnoredIndices.Select(index => pointStations[index])));
                    if (found)
                    {
                        outputs["point"] = VisionValue.Point(fit.Point);
                        outputs["line"] = VisionValue.Line(fit.Line);
                        outputs["strength"] = VisionValue.Double(usedStrengths.Average());
                        if (extrapolatePx > 0)
                        {
                            var ux = (fit.Line.End.X - fit.Line.Start.X) / fit.Line.Length;
                            var uy = (fit.Line.End.Y - fit.Line.Start.Y) / fit.Line.Length;
                            var extended = new VisionLine2D(
                                new(fit.Line.Start.X - ux * extrapolatePx, fit.Line.Start.Y - uy * extrapolatePx),
                                new(fit.Line.End.X + ux * extrapolatePx, fit.Line.End.Y + uy * extrapolatePx));
                            outputs["extrapolatedLine"] = VisionValue.Line(extended);
                            overlays.Add(new VisionOverlay("caliper-line-extrapolated", VisionOverlayType.Line,
                                Label: $"extrapolated ±{extrapolatePx:0.##} px",
                                X: extended.Start.X, Y: extended.Start.Y, X2: extended.End.X, Y2: extended.End.Y,
                                Stroke: "#faad14", StrokeWidth: 1.5));
                        }
                    }
                    overlays.AddRange(usedPoints.Select((point, index) => new VisionOverlay(
                        $"caliper-line-fit-point-{index}", VisionOverlayType.Point, X: point.X, Y: point.Y, Stroke: "#52c41a", StrokeWidth: 2.5)));
                    overlays.AddRange(fit.IgnoredIndices.Select((index, ignoredIndex) => new VisionOverlay(
                        $"caliper-line-ignored-point-{ignoredIndex}", VisionOverlayType.Point, X: points[index].X, Y: points[index].Y, Stroke: "#fa541c", StrokeWidth: 3)));
                    overlays.Add(new VisionOverlay("caliper-line-edge", VisionOverlayType.Line,
                        Label: $"N={usedPoints.Length} RMS={fit.Error:0.###}",
                        X: fit.Line.Start.X, Y: fit.Line.Start.Y, X2: fit.Line.End.X, Y2: fit.Line.End.Y,
                        Stroke: "#f5222d", StrokeWidth: 2.5));
                    overlays.Add(new VisionOverlay("caliper-line-point", VisionOverlayType.Point, X: fit.Point.X, Y: fit.Point.Y, Stroke: "#f5222d", StrokeWidth: 3));
                }
                else
                {
                    outputs["ignoredCount"] = VisionValue.Integer(0);
                    overlays.AddRange(points.Select((point, index) => new VisionOverlay(
                        $"caliper-line-candidate-point-{index}", VisionOverlayType.Point,
                        X: point.X, Y: point.Y, Stroke: "#faad14", StrokeWidth: 2.5)));
                }

                var reason = found ? "ok"
                    : geometryFound && !axialCoverageOk ? "insufficient-axial-coverage"
                    : points.Count > 0 && points.Count < 3 ? "too-few-edge-points"
                    : points.Count >= 3 && (points.Count < minValidCalipers
                        || fit is not null && fit.UsedIndices.Length < minValidCalipers) ? "insufficient-valid-calipers"
                    : fitErrorExceedsLimit ? "fit-error-exceeds-tolerance"
                    : points.Count > 0 ? "degenerate-line-fit"
                    : outsideImage == caliperCount ? "search-region-outside-image"
                    : outsideImage + shortAfterClip == caliperCount && shortAfterClip > 0 ? "search-region-clipped-too-short"
                    : profilesWithoutFiniteSamples == caliperCount - outsideImage - shortAfterClip && profilesWithoutFiniteSamples > 0
                        ? "profile-has-no-finite-samples"
                    : profilesWithoutFiniteSamples + profilesWithInsufficientContiguousSamples == caliperCount - outsideImage - shortAfterClip
                        && profilesWithInsufficientContiguousSamples > 0 ? "profile-has-insufficient-contiguous-samples"
                    : "no-edge-above-threshold";

                return ValueTask.FromResult(new NodeExecutorResult(
                    outputs,
                    new Dictionary<string, object?>
                    {
                        ["found"] = found,
                        ["reason"] = reason,
                        ["edgeX"] = fit is not null ? Math.Round(fit.Point.X, 3) : null,
                        ["edgeY"] = fit is not null ? Math.Round(fit.Point.Y, 3) : null,
                        ["strength"] = fit is not null ? Math.Round(fit.UsedIndices.Select(index => strengths[index]).Average(), 3) : null,
                        ["fitError"] = fit is not null ? Math.Round(fit.Error, 4) : null,
                        ["sampleCount"] = fit?.UsedIndices.Length ?? points.Count,
                        ["fitPoints"] = fit?.UsedIndices.Length ?? 0,
                        ["ignoredByFit"] = fit?.IgnoredIndices.Length ?? 0,
                        ["caliperCount"] = caliperCount,
                        ["minContrast"] = minContrast,
                        ["edgeLength"] = edgeLength,
                        ["effectiveCaliperSpan"] = span,
                        ["requestedSpan"] = span,
                        ["fitSpan"] = fitSpan,
                        ["lineSpan"] = lineSpan,
                        ["extrapolatePx"] = extrapolatePx,
                        ["angleUncertaintyDeg"] = angleUncertaintyDeg,
                        ["angleUncertaintyAvailable"] = angleUncertaintyDeg is not null,
                        ["angleUncertaintyKind"] = "conditional-standard-error; degenerate support returns null",
                        ["caliperDiagnosticsJson"] = System.Text.Json.JsonSerializer.Serialize(stationDiagnostics),
                        ["caliperDiagnosticsTruncated"] = caliperCount > stationDiagnostics.Count,
                        ["rejectedCalipers"] = failures,
                        ["maxFitOutliers"] = maxFitOutliers,
                        ["fitOutlierThreshold"] = fitOutlierThreshold,
                        ["maxFitError"] = maxFitError,
                        ["acceptanceMetric"] = acceptanceMetric,
                        ["axialSpanUsed"] = Math.Round(axialSpanUsed, 4),
                        ["axialCoverageRatio"] = Math.Round(axialCoverageRatio, 4),
                        ["minAxialCoverageRatio"] = minAxialCoverageRatio,
                        ["allRms"] = allRms, ["allMaxResidual"] = allMax,
                        ["robustRms"] = fit?.Error,
                        ["robustMaxResidual"] = fit is not null ? LineResiduals(fit.UsedIndices, points, fit.Line).Max() : null,
                        ["minValidCalipers"] = minValidCalipers,
                        ["sampleWidth"] = sampleWidth,
                        ["polarity"] = polarity,
                        ["direction"] = direction,
                        ["refine"] = refine,
                        ["sigma"] = sigma,
                        ["lineClampedToImage"] = baseClamped || anyProfileClipped,
                        ["profilesIntersectingImage"] = caliperCount - outsideImage,
                        ["profilesOutsideImage"] = outsideImage,
                        ["profilesClippedToImage"] = profilesClipped,
                        ["profilesTooShortAfterClip"] = shortAfterClip,
                        ["profilesWithoutFiniteSamples"] = profilesWithoutFiniteSamples,
                        ["profilesWithInsufficientContiguousSamples"] = profilesWithInsufficientContiguousSamples,
                        ["autoGray"] = autoGray,
                        ["roi"] = roi?.Type.ToString() ?? "FullImage"
                    },
                    overlays));
            }
            finally
            {
                owned?.Dispose();
            }
        }
        finally
        {
            mask?.Dispose();
        }
    }

    /// <summary>斜率标准误 → 角度不确定度（度）。支撑点过少或跨度退化时返回 null，而不是伪造 0。</summary>
    private static double? FitAngleUncertaintyDeg(CaliperLineFitResult? fit, IReadOnlyList<VisionPoint2D> points)
    {
        if (fit is null || fit.UsedIndices.Length < 3 || fit.Line.Length < 1e-9) return null;
        var used = fit.UsedIndices.Select(index => points[index]).ToArray();
        var ux = (fit.Line.End.X - fit.Line.Start.X) / fit.Line.Length;
        var uy = (fit.Line.End.Y - fit.Line.Start.Y) / fit.Line.Length;
        var cx = used.Average(point => point.X);
        var cy = used.Average(point => point.Y);
        var positions = used.Select(point => (point.X - cx) * ux + (point.Y - cy) * uy).ToArray();
        var mean = positions.Average();
        var sxx = positions.Sum(value => (value - mean) * (value - mean));
        var dof = used.Length - 2;
        if (dof <= 0 || sxx <= 1e-12) return null;
        var residuals = LineResiduals(fit.UsedIndices, points, fit.Line);
        var standardError = Math.Sqrt(residuals.Sum(value => value * value) / dof / sxx);
        return double.IsFinite(standardError) ? Math.Atan(standardError) * 180 / Math.PI : null;
    }

    private sealed record CaliperLineFitResult(VisionPoint2D Point, VisionLine2D Line, double Error, int[] UsedIndices, int[] IgnoredIndices);

    private static CaliperLineFitResult? FitCaliperLine(IReadOnlyList<VisionPoint2D> points, int maxOutliers, double threshold)
    {
        var used = Enumerable.Range(0, points.Count).ToList();
        var ignored = new List<int>();
        var fit = FitCaliperLineCore(used.Select(index => points[index]).ToArray());
        if (fit is null) return null;
        var residuals = LineResiduals(used, points, fit.Value.Line);
        for (var i = 0; i < maxOutliers && used.Count > 3; i++)
        {
            var worst = Array.IndexOf(residuals, residuals.Max());
            if (residuals[worst] <= threshold) break;
            var removedIndex = used[worst];
            var candidateUsed = used.Where((_, index) => index != worst).ToList();
            var candidateFit = FitCaliperLineCore(candidateUsed.Select(index => points[index]).ToArray());
            if (candidateFit is null) break;
            used = candidateUsed;
            ignored.Add(removedIndex);
            fit = candidateFit;
            residuals = LineResiduals(used, points, fit.Value.Line);
        }
        return new(fit.Value.Point, fit.Value.Line, fit.Value.Error, used.ToArray(), ignored.ToArray());
    }

    private static (VisionPoint2D Point, VisionLine2D Line, double Error)? FitCaliperLineCore(IReadOnlyList<VisionPoint2D> points)
    {
        if (points.Count < 3) return null;
        var cx = points.Average(p => p.X);
        var cy = points.Average(p => p.Y);
        var xx = points.Sum(p => (p.X - cx) * (p.X - cx));
        var yy = points.Sum(p => (p.Y - cy) * (p.Y - cy));
        if (xx + yy < 1e-8) return null;
        var fitted = JLVisionPointFitting.Line(points.ToArray());
        var ux = (fitted.End.X - fitted.Start.X) / fitted.Length;
        var uy = (fitted.End.Y - fitted.Start.Y) / fitted.Length;
        var nx = -uy;
        var ny = ux;
        var residuals = points.Select(p => (p.X - cx) * nx + (p.Y - cy) * ny).ToArray();
        var error = Math.Sqrt(residuals.Sum(r => r * r) / residuals.Length);
        var half = (points.Max(p => (p.X - cx) * ux + (p.Y - cy) * uy) - points.Min(p => (p.X - cx) * ux + (p.Y - cy) * uy)) / 2;
        if (!double.IsFinite(error) || half < 1e-4) return null;
        return (new VisionPoint2D(cx, cy), new VisionLine2D(new(cx - ux * half, cy - uy * half), new(cx + ux * half, cy + uy * half)), error);
    }

    private static double[] LineResiduals(IReadOnlyList<int> indices, IReadOnlyList<VisionPoint2D> points, VisionLine2D line)
    {
        var length = line.Length;
        if (length < 1e-9) return Enumerable.Repeat(double.PositiveInfinity, indices.Count).ToArray();
        var nx = -(line.End.Y - line.Start.Y) / length;
        var ny = (line.End.X - line.Start.X) / length;
        return indices.Select(index => Math.Abs((points[index].X - line.Start.X) * nx + (points[index].Y - line.Start.Y) * ny)).ToArray();
    }
}
