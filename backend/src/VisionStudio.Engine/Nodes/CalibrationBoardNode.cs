using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed class CalibrationDetectBoardNode : IVisionNodeExecutor
{
    public string Type => "calibration.detectBoard";
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ExecuteCoreAsync(context, node, cancellationToken);
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private ValueTask<NodeExecutorResult> ExecuteCoreAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var source = context.RequireImage("image");
        var request = new CameraCalibrationRequest(source.Width, source.Height, []);
        if (context.TryGetValue("calibrationDataJson", out var previous))
        {
            try { request = JsonSerializer.Deserialize<CameraCalibrationRequest>(previous.Require<string>("calibrationDataJson"), Json) ?? throw new JsonException("empty request"); }
            catch (JsonException ex) { throw new InvalidOperationException("Invalid calibrationDataJson.", ex); }
            if (request.Views is null || request.Views.Count > 100)
                throw new InvalidOperationException("Accumulated board views must contain at most 100 views.");
            // Copy the list so callers' payloads are never mutated.
            request = request with { Views = request.Views.ToList() };
        }

        // Older callers append a view by supplying only the pattern (or no board parameters).
        // Omitted fields continue the accumulated board configuration; explicitly supplied
        // fields still go through the metadata mismatch gate below.
        var inheritedBoard = request.Views.Select(view => view.Board).OfType<CameraCalibrationBoardInfo>().LastOrDefault();
        var columns = node.GetInt("columns", inheritedBoard?.Columns ?? 7);
        var rows = node.GetInt("rows", inheritedBoard?.Rows ?? 6);
        var spacing = node.GetDouble("spacingMm", inheritedBoard?.SquareLengthMm ?? 10);
        var error = node.GetDouble("maxGridError", 2);
        var pattern = node.GetString("pattern", inheritedBoard?.Kind ?? "chessboard");
        var minBlur = node.GetDouble("minBlurVariance", 0); var minCoverage = node.GetDouble("minCoverage", 0);
        var rejectWeak = node.GetBool("rejectWeakViews", false);
        if (columns is < 2 or > 30 || rows is < 2 or > 30 || rows * columns < 6 || !double.IsFinite(spacing) || spacing <= 0 || spacing > 10000 || !double.IsFinite(error) || error is < .1 or > 20)
            throw new InvalidOperationException("Board needs 2..30 rows/columns, at least six points, positive spacing <=10000 mm and grid error 0.1..20 px.");
        if (pattern is not ("chessboard" or "circles")) throw new InvalidOperationException("Board pattern must be chessboard or circles.");
        if (!double.IsFinite(minBlur) || minBlur < 0) throw new InvalidOperationException("minBlurVariance must be finite and non-negative (0 disables).");
        if (!double.IsFinite(minCoverage) || minCoverage is < 0 or > 1) throw new InvalidOperationException("minCoverage must be in 0..1 (0 disables).");
        var boardInfo = new CameraCalibrationBoardInfo(pattern, columns, rows, spacing);
        var legacyBoardMetadata = false;
        if (context.TryGetValue("calibrationDataJson", out _))
            legacyBoardMetadata = CalibrationBoardMetadata.ValidatePrevious(request, boardInfo, source.Width, source.Height, Type);
        var candidateCount = 0;
        var points = new List<VisionPoint2D>();
        using var native = JLVisionImages.FromMat(source.Mat); using var channels = native.CountChannels();
        using var gray = channels.I == 1 ? native.CopyImage() : native.Rgb1ToGray();
        if (source.Mat.Channels() != 1 && source.Mat.Channels() != 3 && source.Mat.Channels() != 4)
            throw new InvalidOperationException("Board detection requires 1, 3, or 4 channel images.");
        using var blurGray = JLVisionImages.ToMat(gray);
        var blurVariance = CalibrationViewQuality.LaplacianVariance(blurGray);
        if (pattern == "chessboard")
        {
            var contrast = node.GetDouble("saddleThreshold", 10);
            if (!double.IsFinite(contrast) || contrast is < .1 or > 255) throw new InvalidOperationException("Saddle contrast must be 0.1..255.");
            gray.SaddlePointsSubPix("facet", 1, contrast, out var ys, out var xs);
            using (ys) using (xs)
            {
                candidateCount = ys.Length;
                if (ys.Length > 3600) return ValueTask.FromResult(Result(null, null, "too-many-candidates", CalibrationViewQuality.Evaluate(null, source.Width, source.Height, rows * columns, blurVariance, minBlur, minCoverage), legacyBoardMetadata, BoardLattice.Empty(points, rows * columns, "too-many-candidates")));
                for (var i = 0; i < ys.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var p = new VisionPoint2D(xs[i].D, ys[i].D);
                    points.Add(p);
                }
                // The native facet detector may report two subpixel extrema at the same
                // discrete chess intersection. Merge only these subpixel duplicates.
                var clusters = new List<List<VisionPoint2D>>();
                foreach (var p in points)
                {
                    var cluster = clusters.FirstOrDefault(c => MeasurementMath.Hypot(c[0].X - p.X, c[0].Y - p.Y) < 1.5);
                    if (cluster is null) clusters.Add([p]); else cluster.Add(p);
                }
                points = clusters.Select(c => new VisionPoint2D(c.Average(p => p.X), c.Average(p => p.Y))).ToList();
            }
        }
        else
        {
            var threshold = node.GetDouble("threshold", 128); var minimum = node.GetDouble("minArea", 20); var maximum = node.GetDouble("maxArea", 10000); var circularity = node.GetDouble("minCircularity", .6);
            if (new[] { threshold, minimum, maximum, circularity }.Any(v => !double.IsFinite(v)) || threshold is < 0 or > 255 || minimum < 1 || maximum < minimum || circularity is < 0 or > 1)
                throw new InvalidOperationException("Invalid circle grid threshold, area or circularity.");
            using var binary = gray.Threshold(node.GetBool("darkObjects", true) ? 0 : threshold, node.GetBool("darkObjects", true) ? threshold : 255);
            using var connected = binary.Connection(); using var byArea = connected.SelectShape("area", "and", minimum, maximum);
            using var dots = byArea.SelectShape("circularity", "and", circularity, 1);
            using var areas = dots.AreaCenter(out JlTuple ys, out JlTuple xs);
            using (ys) using (xs)
            {
                candidateCount = ys.Length;
                if (ys.Length > 900) return ValueTask.FromResult(Result(null, null, "too-many-candidates", CalibrationViewQuality.Evaluate(null, source.Width, source.Height, rows * columns, blurVariance, minBlur, minCoverage), legacyBoardMetadata, BoardLattice.Empty(points, rows * columns, "too-many-candidates")));
                for (var i = 0; i < ys.Length; i++) points.Add(new(xs[i].D, ys[i].D));
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        var analysis = BoardLattice.Analyze(points, columns, rows, error, cancellationToken);
        var ordered = analysis.Ordered;
        var boardLattice = analysis.Diagnostics;
        CameraCalibrationView? candidateView = null;
        CameraCalibrationView? acceptedView = null;
        string? reason = ordered is null ? boardLattice.Failure ?? "incomplete-or-inconsistent-grid" : null;
        CalibrationViewQuality.Report? quality = null;
        if (ordered is not null)
        {
            var objects = Enumerable.Range(0, rows * columns).Select(i => new List<double> { i % columns * spacing, i / columns * spacing, 0 }).ToList();
            candidateView = new CameraCalibrationView(objects, ordered.Select(p => new List<double> { p.X, p.Y }).ToList(), source.Width, source.Height, boardInfo);
            quality = CalibrationViewQuality.Evaluate(candidateView.ImagePoints, source.Width, source.Height, rows * columns, blurVariance, minBlur, minCoverage,
                gridErrorPx: boardLattice.GridErrorPx, maxGridErrorPx: error);
            if (rejectWeak && quality.Verdict == CalibrationViewQuality.Verdict.Fail)
            {
                reason = quality.Reason;
            }
            else
            {
                if (request.Views.Count >= 100) throw new InvalidOperationException("Calibration view budget exceeded (100).");
                request.Views.Add(candidateView);
                acceptedView = candidateView;
            }
        }
        else
        {
            quality = CalibrationViewQuality.Evaluate(null, source.Width, source.Height, rows * columns, blurVariance, minBlur, minCoverage,
                gridErrorPx: double.IsFinite(boardLattice.GridErrorPx) ? boardLattice.GridErrorPx : null, maxGridErrorPx: error);
        }
        return ValueTask.FromResult(Result(candidateView, acceptedView, reason, quality, legacyBoardMetadata, boardLattice));

        NodeExecutorResult Result(CameraCalibrationView? candidate, CameraCalibrationView? accepted, string? failReason, CalibrationViewQuality.Report? report,
            bool legacyMetadata, BoardOrderDiagnostics? board = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            board ??= BoardLattice.Empty(points, rows * columns, failReason ?? "");
            // found 表示“已接受并追加视图”，与 calibration.charuco 一致；识别到但被质量门限
            // 拒绝的弱视图只通过 candidateFound 暴露，不能让流程误以为标定视图已积累。
            var found = accepted is not null;
            var candidateFound = candidate is not null;
            var outputs = new Dictionary<string, VisionValue> { ["found"] = VisionValue.Boolean(found), ["candidateFound"] = VisionValue.Boolean(candidateFound), ["count"] = VisionValue.Integer(candidate?.ImagePoints.Count ?? 0),
                ["calibrationDataJson"] = VisionValue.String(JsonSerializer.Serialize(request)),
                ["blurVariance"] = VisionValue.Double(blurVariance) };
            if (candidate is not null) outputs["viewJson"] = VisionValue.String(JsonSerializer.Serialize(candidate));
            if (report is not null)
            {
                outputs["coverageX"] = VisionValue.Double(report.CoverageX);
                outputs["coverageY"] = VisionValue.Double(report.CoverageY);
                outputs["quality"] = VisionValue.String(report.Verdict.ToString());
                outputs["qualityIssues"] = VisionValue.String(JsonSerializer.Serialize(report.Issues, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            }
            outputs["boardAnalysis"] = VisionValue.String(board.ToJson());
            outputs["gridErrorPx"] = VisionValue.Double(double.IsFinite(board.GridErrorPx) ? board.GridErrorPx : 0);
            outputs["originConfirmed"] = VisionValue.Boolean(board.Origin is not null && !board.DirectionAmbiguous);
            var overlays = BoardOverlayFactory.Build(board, columns, rows);
            outputs["image"] = VisionValue.Image(source.CloneOwned());
            var boardDiag = CoordinateValidation.Diagnostics(Type,
                ("found", found), ("candidateFound", candidateFound), ("accepted", accepted is not null), ("count", candidate?.ImagePoints.Count ?? 0),
                ("views", request.Views.Count), ("pattern", pattern), ("blurVariance", blurVariance),
                ("coverageX", report?.CoverageX), ("coverageY", report?.CoverageY),
                ("quality", report?.Verdict.ToString()), ("qualityReason", report?.Reason), ("reason", failReason),
                ("gridErrorPx", double.IsFinite(board.GridErrorPx) ? board.GridErrorPx : null), ("winding", board.Winding),
                ("directionAmbiguous", board.DirectionAmbiguous), ("originX", board.Origin?.X), ("originY", board.Origin?.Y),
                ("missingPoints", board.Missing.Count), ("rejectedCandidates", board.Candidates.Count(m => m.Status is BoardPointStatus.Rejected or BoardPointStatus.OutOfGrid)),
                ("qualityIssues", report?.Issues.Count), ("boardMetadata", boardInfo), ("legacyBoardMetadata", legacyMetadata));
            outputs["diagnostics"] = VisionValue.String(boardDiag);
            return new(outputs, new Dictionary<string, object?> { ["found"] = found, ["candidateFound"] = candidateFound, ["accepted"] = accepted is not null, ["count"] = candidate?.ImagePoints.Count ?? 0,
                ["views"] = request.Views.Count, ["pattern"] = pattern, ["candidateCount"] = candidateCount, ["gridCandidates"] = points.Count,
                ["reason"] = failReason, ["blurVariance"] = blurVariance,
                ["coverageX"] = report?.CoverageX, ["coverageY"] = report?.CoverageY, ["quality"] = report?.Verdict.ToString(),
                ["qualityReason"] = report?.Reason, ["guidance"] = report?.Guidance,
                ["qualityIssues"] = report?.Issues, ["gridErrorPx"] = double.IsFinite(board.GridErrorPx) ? board.GridErrorPx : null,
                ["winding"] = board.Winding, ["directionAmbiguous"] = board.DirectionAmbiguous,
                ["originX"] = board.Origin?.X, ["originY"] = board.Origin?.Y,
                ["missingPoints"] = board.Missing.Count,
                ["rejectedCandidates"] = board.Candidates.Count(m => m.Status is BoardPointStatus.Rejected or BoardPointStatus.OutOfGrid),
                ["boardAnalysis"] = board.ToJson(),
                ["rejectWeakViews"] = rejectWeak, ["boardMetadata"] = boardInfo, ["legacyBoardMetadata"] = legacyMetadata,
                ["algorithmBackend"] = "jlvision", ["diagnostics"] = boardDiag }, overlays);
        }
    }

}

/// <summary>Order a complete isolated lattice, verifying every point against its projective position.</summary>
internal static class BoardLattice
{
    private sealed record Attempt(VisionPoint2D[] Assigned, BoardPointMark[] Marks, BoardGridGap[] Missing,
        double Maximum, bool Valid, int Winding, VisionPoint2D Origin, double[] ColumnAxis, double[] RowAxis);

    public static VisionPoint2D[]? Order(IReadOnlyList<VisionPoint2D> points, int columns, int rows, double tolerance, CancellationToken token)
        => Analyze(points, columns, rows, tolerance, token).Ordered;

    public static BoardOrderDiagnostics Empty(IReadOnlyList<VisionPoint2D> points, int slots, string reason)
        => new(points.Select((p, i) => new BoardPointMark(i, p.X, p.Y, -1, -1, double.PositiveInfinity, BoardPointStatus.Rejected)).ToArray(),
            [], double.PositiveInfinity, 0, 0, null, null, null, false, reason);

    /// <summary>
    /// Fit the lattice and return both the accepted ordering and the evidence behind it.
    /// The acceptance rule is unchanged: a complete, unique, residual-bounded assignment.
    /// Diagnostics come from the best-fitting attempt even when that rule fails, so a
    /// missing point or a rejected candidate is visible instead of a bare failure.
    /// </summary>
    public static BoardOrderResult Analyze(IReadOnlyList<VisionPoint2D> points, int columns, int rows, double tolerance, CancellationToken token)
    {
        var rejected = points.Select((p, i) => new BoardPointMark(i, p.X, p.Y, -1, -1, double.PositiveInfinity, BoardPointStatus.Rejected)).ToArray();
        BoardOrderResult Fail(string reason) => new(null, new(rejected, [], double.PositiveInfinity, tolerance, 0, null, null, null, false, reason));
        if (points.Count < 4 || points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y)))
            return Fail("insufficient-or-non-finite-candidates");
        var sorted = points.OrderBy(p => p.X).ThenBy(p => p.Y).Distinct().ToArray();
        if (sorted.Length != points.Count) return Fail("duplicate-candidate");
        var hull = ConvexHull(sorted, token);
        if (hull is null || hull.Count < 4) return Fail("insufficient-hull");
        var start = Enumerable.Range(0, 4).MinBy(i => hull[i].X + hull[i].Y);
        var attempts = new List<Attempt>();
        foreach (var winding in new[] { 1, -1 })
        {
            token.ThrowIfCancellationRequested();
            var attempt = EvaluateWinding(points, hull, start, winding, columns, rows, tolerance);
            if (attempt is not null) attempts.Add(attempt);
        }
        if (attempts.Count == 0) return Fail("degenerate-hull");

        var best = attempts.Where(a => a.Valid).Select(a => a.Maximum).DefaultIfEmpty(double.PositiveInfinity).Min();
        var tieBand = Math.Max(0.05, tolerance * 0.1);
        var equivalent = attempts.Where(a => a.Valid && a.Maximum <= best + tieBand).ToArray();
        // Prefer the first winding on a near-tie: symmetric boards then keep the same
        // row/column direction on every view instead of flipping between captures.
        var chosen = equivalent.OrderByDescending(a => a.Winding).ThenBy(a => a.Maximum).FirstOrDefault()
            ?? attempts.OrderByDescending(a => a.Marks.Count(m => m.Status is BoardPointStatus.Accepted or BoardPointStatus.NearLimit))
                       .ThenBy(a => a.Maximum).First();
        var ambiguous = equivalent.Select(a => a.Winding).Distinct().Count() > 1;
        var diagnostics = new BoardOrderDiagnostics(chosen.Marks, chosen.Missing, chosen.Maximum, tolerance,
            chosen.Winding, chosen.Origin, chosen.ColumnAxis, chosen.RowAxis, ambiguous,
            chosen.Valid ? null : "incomplete-or-inconsistent-grid");
        return new(chosen.Valid ? chosen.Assigned : null, diagnostics);
    }

    private static Attempt? EvaluateWinding(IReadOnlyList<VisionPoint2D> points, IReadOnlyList<VisionPoint2D> hull,
        int start, int winding, int columns, int rows, double tolerance)
    {
        var corners = Enumerable.Range(0, 4).Select(i => hull[(start + winding * i + 8) % 4]).ToArray();
        if (Math.Abs(Cross(corners[0], corners[1], corners[2])) < 1) return null;
        Point2f[] lattice = [new(0, 0), new(columns - 1, 0), new(columns - 1, rows - 1), new(0, rows - 1)];
        var imageCorners = corners.Select(p => new Point2f((float)p.X, (float)p.Y)).ToArray();
        using var toGrid = JLVisionOperators.GetPerspectiveTransform(imageCorners, lattice);
        using var toImage = JLVisionOperators.GetPerspectiveTransform(lattice, imageCorners);
        var assigned = new VisionPoint2D[rows * columns];
        var usedSlots = new bool[rows * columns];
        var marks = new BoardPointMark[points.Count];
        var maximum = 0d; var valid = true;
        foreach (var (point, i) in points.Select((p, i) => (p, i)))
        {
            var grid = Apply(toGrid, point);
            var col = (int)Math.Round(grid.X); var row = (int)Math.Round(grid.Y);
            var inGrid = double.IsFinite(grid.X) && double.IsFinite(grid.Y) && col >= 0 && col < columns && row >= 0 && row < rows;
            var slot = inGrid ? row * columns + col : -1;
            var predicted = inGrid ? Apply(toImage, new(col, row)) : new VisionPoint2D(double.PositiveInfinity, double.PositiveInfinity);
            var residual = MeasurementMath.Hypot(point.X - predicted.X, point.Y - predicted.Y);
            var status = !inGrid ? BoardPointStatus.OutOfGrid
                : usedSlots[slot] || !double.IsFinite(residual) || residual > tolerance ? BoardPointStatus.Rejected
                : residual > tolerance * 0.6 ? BoardPointStatus.NearLimit : BoardPointStatus.Accepted;
            if (status is BoardPointStatus.Accepted or BoardPointStatus.NearLimit)
            {
                usedSlots[slot] = true; assigned[slot] = point; maximum = Math.Max(maximum, residual);
            }
            else valid = false;
            marks[i] = new(i, point.X, point.Y, inGrid ? row : -1, inGrid ? col : -1, residual, status);
        }
        for (var slot = 0; slot < usedSlots.Length; slot++) if (!usedSlots[slot]) valid = false;
        var missing = Enumerable.Range(0, usedSlots.Length).Where(slot => !usedSlots[slot])
            .Select(slot => { var at = Apply(toImage, new(slot % columns, slot / columns)); return new BoardGridGap(slot / columns, slot % columns, at.X, at.Y); }).ToArray();
        var origin = Apply(toImage, new(0, 0));
        var colEnd = Apply(toImage, new(1, 0));
        var rowEnd = Apply(toImage, new(0, 1));
        return new(assigned, marks, missing, maximum, valid, winding, origin,
            [colEnd.X - origin.X, colEnd.Y - origin.Y], [rowEnd.X - origin.X, rowEnd.Y - origin.Y]);
    }

    private static List<VisionPoint2D>? ConvexHull(IReadOnlyList<VisionPoint2D> sorted, CancellationToken token)
    {
        var hull = new List<VisionPoint2D>();
        foreach (var p in sorted)
        {
            while (hull.Count >= 2 && Cross(hull[^2], hull[^1], p) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(p);
        }
        var lower = hull.Count;
        foreach (var p in sorted.Reverse().Skip(1))
        {
            while (hull.Count > lower && Cross(hull[^2], hull[^1], p) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(p);
        }
        if (hull.Count <= 1) return hull;
        hull.RemoveAt(hull.Count - 1);
        while (hull.Count > 4)
        {
            token.ThrowIfCancellationRequested();
            var remove = Enumerable.Range(0, hull.Count).MinBy(i => Math.Abs(Cross(hull[(i + hull.Count - 1) % hull.Count], hull[i], hull[(i + 1) % hull.Count])));
            hull.RemoveAt(remove);
        }
        return hull;
    }

    private static double Cross(VisionPoint2D a, VisionPoint2D b, VisionPoint2D c) => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
    private static VisionPoint2D Apply(Mat matrix, VisionPoint2D p)
    {
        var z = matrix.At<double>(2, 0) * p.X + matrix.At<double>(2, 1) * p.Y + matrix.At<double>(2, 2);
        return new((matrix.At<double>(0, 0) * p.X + matrix.At<double>(0, 1) * p.Y + matrix.At<double>(0, 2)) / z,
            (matrix.At<double>(1, 0) * p.X + matrix.At<double>(1, 1) * p.Y + matrix.At<double>(1, 2)) / z);
    }
}

internal static class CalibrationBoardMetadata
{
    public static bool ValidatePrevious(CameraCalibrationRequest request, CameraCalibrationBoardInfo expected,
        int imageWidth, int imageHeight, string nodeType)
        => ValidatePrevious(request, expected, imageWidth, imageHeight, nodeType, out _);

    public static bool ValidatePrevious(CameraCalibrationRequest request, CameraCalibrationBoardInfo expected,
        int imageWidth, int imageHeight, string nodeType, out int viewsWithoutFingerprint)
    {
        if (request.ImageWidth != imageWidth || request.ImageHeight != imageHeight)
            throw new InvalidOperationException($"{nodeType} accumulated image size {request.ImageWidth}x{request.ImageHeight} does not match {imageWidth}x{imageHeight}.");
        var legacyViews = 0;
        viewsWithoutFingerprint = 0;
        var expectFingerprint = !string.IsNullOrEmpty(expected.BoardFingerprint) || !string.IsNullOrEmpty(expected.DictionaryFingerprint);
        for (var i = 0; i < request.Views.Count; i++)
        {
            var view = request.Views[i];
            if (view.ImageWidth is { } width && width != imageWidth)
                throw new InvalidOperationException($"{nodeType} accumulated view {i} imageWidth {width} does not match {imageWidth}.");
            if (view.ImageHeight is { } height && height != imageHeight)
                throw new InvalidOperationException($"{nodeType} accumulated view {i} imageHeight {height} does not match {imageHeight}.");
            if (view.Board is not { } board) { legacyViews++; continue; }
            if (expectFingerprint && (string.IsNullOrEmpty(board.BoardFingerprint) || string.IsNullOrEmpty(board.DictionaryFingerprint)))
                viewsWithoutFingerprint++;
            var mismatch = DescribeMismatch(board, expected);
            if (mismatch is not null)
                throw new InvalidOperationException($"{nodeType} accumulated view {i} board metadata mismatch: {mismatch}.");
        }
        return legacyViews > 0;
    }

    private static string? DescribeMismatch(CameraCalibrationBoardInfo actual, CameraCalibrationBoardInfo expected)
    {
        if (!string.Equals(actual.Kind, expected.Kind, StringComparison.OrdinalIgnoreCase)) return $"kind expected {expected.Kind}, actual {actual.Kind}";
        if (actual.Columns != expected.Columns) return $"columns expected {expected.Columns}, actual {actual.Columns}";
        if (actual.Rows != expected.Rows) return $"rows expected {expected.Rows}, actual {actual.Rows}";
        if (Math.Abs(actual.SquareLengthMm - expected.SquareLengthMm) > 1e-9) return $"squareLengthMm expected {expected.SquareLengthMm}, actual {actual.SquareLengthMm}";
        if (actual.MarkerLengthMm != expected.MarkerLengthMm) return $"markerLengthMm expected {expected.MarkerLengthMm}, actual {actual.MarkerLengthMm}";
        if (!string.Equals(actual.Dictionary, expected.Dictionary, StringComparison.OrdinalIgnoreCase)) return $"dictionary expected {expected.Dictionary}, actual {actual.Dictionary}";
        if (actual.LegacyPattern != expected.LegacyPattern) return $"legacyPattern expected {expected.LegacyPattern}, actual {actual.LegacyPattern}";
        if (!string.IsNullOrEmpty(expected.DictionaryFingerprint) && !string.IsNullOrEmpty(actual.DictionaryFingerprint) &&
            !string.Equals(actual.DictionaryFingerprint, expected.DictionaryFingerprint, StringComparison.OrdinalIgnoreCase))
            return $"dictionaryFingerprint expected {expected.DictionaryFingerprint}, actual {actual.DictionaryFingerprint}";
        if (!string.IsNullOrEmpty(expected.BoardFingerprint) && !string.IsNullOrEmpty(actual.BoardFingerprint) &&
            !string.Equals(actual.BoardFingerprint, expected.BoardFingerprint, StringComparison.OrdinalIgnoreCase))
            return $"boardFingerprint expected {expected.BoardFingerprint}, actual {actual.BoardFingerprint}";
        return null;
    }
}
