using System.Text.Json;
using System.Text.Json.Serialization;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// Pre-solve checks for <c>calibration.gridRectification</c>.
/// The rectified image still comes from the same bilinear lattice; these checks only
/// explain the source order and refuse a folded or duplicated mesh.
/// </summary>
internal static class GridRectificationAnalysis
{
    internal const string CoverageNote =
        "The rectified image contains only pixels inside the source grid boundary. Pixels outside that boundary are absent and are not covered by the correction.";

    private const double SevereSpacingRatio = 4;
    private const double CollapsedAreaFraction = 0.02;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal sealed record DuplicateMark(int IndexA, int IndexB, double Distance);
    internal sealed record FlippedCell(int Row, int Col, double SignedArea, string Reason);
    internal sealed record SpacingMark(int From, int To, int Row, int Col, string Direction, double Length, double Median, double Ratio);
    internal sealed record PointRow(int Index, int Row, int Col, double X, double Y, bool Retained, bool Duplicate, double? ErrorPx, double TargetSpacing);

    internal sealed record Report(
        int Rows,
        int Columns,
        int Spacing,
        bool OrderOk,
        string OrderHint,
        string OrderMessage,
        IReadOnlyList<DuplicateMark> Duplicates,
        IReadOnlyList<FlippedCell> FlippedCells,
        IReadOnlyList<SpacingMark> NonUniformEdges,
        IReadOnlyList<VisionPoint2D> Boundary,
        bool Solvable,
        string? BlockReason)
    {
        public string ToJson(IReadOnlyList<PointRow> points, string? mapBackend = null) => JsonSerializer.Serialize(new
        {
            Order = "row-major",
            OrderHint,
            OrderMessage,
            Solvable,
            BlockReason,
            Rows,
            Columns,
            TargetSpacing = Spacing,
            OutsideGridGuaranteed = false,
            CoverageNote,
            Duplicates,
            FlippedCells,
            NonUniformEdges,
            Boundary = Boundary.Select(p => new { p.X, p.Y }),
            MapBackend = mapBackend,
            Points = points
        }, JsonOptions);
    }

    internal static Report Analyze(VisionPoint2D[] points, int rows, int cols)
    {
        var orderOk = Increasing(points, rows, cols);
        var hint = orderOk ? "ok" : OrderHint(points, rows, cols);
        var edges = EdgeLengths(points, rows, cols);
        var median = Median(edges.Select(e => e.Length).ToArray());
        var horizontal = Median(edges.Where(e => e.Direction == "row").Select(e => e.Length).ToArray());
        var vertical = Median(edges.Where(e => e.Direction == "column").Select(e => e.Length).ToArray());
        var duplicates = FindDuplicates(points, Math.Max(0.5, 0.02 * median));
        var flipped = FindFlipped(points, rows, cols, median);
        var nonUniform = edges.Where(e =>
        {
            var reference = e.Direction == "row" ? horizontal : vertical;
            if (reference <= 1e-9) return true;
            var ratio = e.Length / reference;
            return ratio >= SevereSpacingRatio || ratio <= 1 / SevereSpacingRatio;
        }).Select(e =>
        {
            var reference = e.Direction == "row" ? horizontal : vertical;
            return new SpacingMark(e.From, e.To, e.Row, e.Col, e.Direction, e.Length, reference, reference <= 1e-9 ? 0 : e.Length / reference);
        }).ToArray();
        var reasons = new List<string>();
        if (!orderOk) reasons.Add("order");
        if (flipped.Length > 0) reasons.Add("flipped-cells");
        if (duplicates.Length > 0) reasons.Add("duplicate-points");
        return new Report(rows, cols, 0, orderOk, hint, OverlayHint(hint), duplicates, flipped, nonUniform,
            BoundaryOf(points, rows, cols), orderOk && flipped.Length == 0 && duplicates.Length == 0,
            reasons.Count == 0 ? null : string.Join("+", reasons));
    }

    internal static Report WithSpacing(Report report, int spacing) => report with { Spacing = spacing };

    internal static List<VisionOverlay> BuildOverlays(Report report, VisionPoint2D[] points)
    {
        var overlays = new List<VisionOverlay>();
        var duplicate = report.Duplicates.SelectMany(d => new[] { d.IndexA, d.IndexB }).ToHashSet();
        var flipped = new HashSet<int>();
        foreach (var cell in report.FlippedCells)
        {
            flipped.Add(cell.Row * report.Columns + cell.Col);
            flipped.Add(cell.Row * report.Columns + cell.Col + 1);
            flipped.Add((cell.Row + 1) * report.Columns + cell.Col);
            flipped.Add((cell.Row + 1) * report.Columns + cell.Col + 1);
        }
        var uneven = report.NonUniformEdges.SelectMany(e => new[] { e.From, e.To }).ToHashSet();
        for (int i = 0; i < points.Length; i++)
        {
            var point = points[i];
            var bad = duplicate.Contains(i) || flipped.Contains(i);
            var stroke = bad ? "#ff4d4f" : uneven.Contains(i) ? "#fa8c16" : "#1677ff";
            overlays.Add(new VisionOverlay($"grid-src-index-{i}", VisionOverlayType.Circle,
                X: point.X, Y: point.Y, Radius: 3, Stroke: stroke, StrokeWidth: 2));
            var label = duplicate.Contains(i) ? $"{i} 重复" : i.ToString();
            overlays.Add(new VisionOverlay($"grid-src-label-{i}", VisionOverlayType.Text,
                X: point.X + 5, Y: point.Y - 12, Label: label, Stroke: stroke, StrokeWidth: 1));
        }
        foreach (var cell in report.FlippedCells)
        {
            int i = cell.Row * report.Columns + cell.Col;
            var corners = new[] { points[i], points[i + 1], points[i + report.Columns + 1], points[i + report.Columns] };
            overlays.Add(new VisionOverlay($"grid-src-flip-r{cell.Row}c{cell.Col}", VisionOverlayType.Polygon,
                Points: corners.Select(p => new VisionOverlayPoint(p.X, p.Y)).ToArray(),
                Stroke: "#ff4d4f", Fill: "#ff4d4f33", StrokeWidth: 2));
            var cx = corners.Average(p => p.X);
            var cy = corners.Average(p => p.Y);
            overlays.Add(new VisionOverlay($"grid-src-flip-label-r{cell.Row}c{cell.Col}", VisionOverlayType.Text,
                X: cx, Y: cy, Label: cell.Reason == "collapsed" ? "压扁" : "翻转", Stroke: "#ff4d4f", StrokeWidth: 1));
        }
        foreach (var edge in report.NonUniformEdges)
        {
            var a = points[edge.From];
            var b = points[edge.To];
            overlays.Add(new VisionOverlay($"grid-src-spacing-{edge.From}-{edge.To}", VisionOverlayType.Line,
                X: a.X, Y: a.Y, X2: b.X, Y2: b.Y, Stroke: "#fa8c16", StrokeWidth: 2));
            overlays.Add(new VisionOverlay($"grid-src-spacing-label-{edge.From}-{edge.To}", VisionOverlayType.Text,
                X: (a.X + b.X) / 2 + 4, Y: (a.Y + b.Y) / 2 - 4,
                Label: $"间距 {edge.Ratio:0.1}×", Stroke: "#fa8c16", StrokeWidth: 1));
        }
        if (report.Boundary.Count >= 3)
        {
            overlays.Add(new VisionOverlay("grid-src-boundary", VisionOverlayType.Polygon,
                Points: report.Boundary.Select(p => new VisionOverlayPoint(p.X, p.Y)).ToArray(),
                Stroke: "#13c2c2", StrokeWidth: 2));
            var first = report.Boundary[0];
            overlays.Add(new VisionOverlay("grid-src-boundary-label", VisionOverlayType.Text,
                X: first.X, Y: first.Y + 16, Label: "覆盖边界 · 网格外不受校正保证", Stroke: "#13c2c2", StrokeWidth: 1));
        }
        if (points.Length > 0)
        {
            overlays.Add(new VisionOverlay("grid-src-legend", VisionOverlayType.Text,
                X: points[0].X, Y: points[0].Y - 28, Label: "行优先 0 起", Stroke: "#1677ff", StrokeWidth: 1));
        }
        if (report.OrderHint != "ok" && points.Length > 0)
        {
            var top = points.Min(p => p.Y);
            var left = points.Min(p => p.X);
            overlays.Add(new VisionOverlay("grid-src-order-hint", VisionOverlayType.Text,
                X: left, Y: top - 46, Label: report.OrderMessage, Stroke: "#faad14", StrokeWidth: 1));
        }
        return overlays;
    }

    internal static double[] NodeErrors(Mat sourceX, Mat sourceY, VisionPoint2D[] points, int rows, int cols, int spacing)
    {
        var errors = new double[points.Length];
        for (int i = 0; i < points.Length; i++)
        {
            int row = i / cols, col = i % cols;
            int x = col * spacing, y = row * spacing;
            if ((uint)x >= (uint)sourceX.Cols || (uint)y >= (uint)sourceY.Rows
                || sourceX.Cols != sourceY.Cols || sourceX.Rows != sourceY.Rows)
            {
                errors[i] = double.NaN;
                continue;
            }
            var residual = Hypot(Sample(sourceX, x, y) - points[i].X, Sample(sourceY, x, y) - points[i].Y);
            errors[i] = Math.Round(residual / LocalScale(points, rows, cols, row, col, spacing), 6);
        }
        return errors;
    }

    internal static Mat ValidMask(Mat sourceX, Mat sourceY, int sourceWidth, int sourceHeight, CancellationToken token)
    {
        if (sourceX.Rows != sourceY.Rows || sourceX.Cols != sourceY.Cols)
            throw new InvalidOperationException("Grid map axes do not have the same size.");
        var mask = new Mat(sourceX.Rows, sourceX.Cols, MatType.CV_8UC1, Scalar.All(0));
        var xMax = Math.Max(0, sourceWidth - 1);
        var yMax = Math.Max(0, sourceHeight - 1);
        for (int y = 0; y < mask.Rows; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < mask.Cols; x++)
            {
                var sx = Sample(sourceX, x, y);
                var sy = Sample(sourceY, x, y);
                if (sx >= 0 && sy >= 0 && sx <= xMax && sy <= yMax)
                    mask.Set(y, x, (byte)255);
            }
        }
        return mask;
    }

    internal static string OverlayHint(string code) => code switch
    {
        "ok" => "行优先：每行从左到右，逐行向下",
        "row-column-swapped" => "行列颠倒：行数与列数对调后才是从左到右、从上到下",
        "column-major" => "行列颠倒：点列更像列优先，请改成逐行从左到右",
        "row-reversed" => "行方向反了：每行应从左到右",
        "column-reversed" => "列方向反了：应从上到下",
        "both-axes-reversed" => "行和列方向都反了",
        _ => "点序不是递增的行优先"
    };

    private static string OrderHint(VisionPoint2D[] points, int rows, int cols)
    {
        if (Increasing(points, cols, rows)) return "row-column-swapped";
        if (Increasing(ColumnMajorToRowMajor(points, rows, cols), rows, cols)) return "column-major";
        var reversedRows = ReverseEachRow(points, rows, cols);
        if (Increasing(reversedRows, rows, cols)) return "row-reversed";
        if (Increasing(ReverseRowOrder(points, rows, cols), rows, cols)) return "column-reversed";
        if (Increasing(ReverseRowOrder(reversedRows, rows, cols), rows, cols)) return "both-axes-reversed";
        return "not-monotonic";
    }

    private static bool Increasing(VisionPoint2D[] points, int rows, int cols)
    {
        if (points.Length != rows * cols) return false;
        for (int i = 0; i < points.Length; i++)
        {
            if (i % cols != 0 && points[i].X <= points[i - 1].X) return false;
            if (i >= cols && points[i].Y <= points[i - cols].Y) return false;
        }
        return true;
    }

    private static VisionPoint2D[] ReverseEachRow(VisionPoint2D[] points, int rows, int cols)
    {
        var next = new VisionPoint2D[points.Length];
        for (int row = 0; row < rows; row++)
            for (int col = 0; col < cols; col++)
                next[row * cols + col] = points[row * cols + (cols - 1 - col)];
        return next;
    }

    private static VisionPoint2D[] ReverseRowOrder(VisionPoint2D[] points, int rows, int cols)
    {
        var next = new VisionPoint2D[points.Length];
        for (int row = 0; row < rows; row++)
            for (int col = 0; col < cols; col++)
                next[row * cols + col] = points[(rows - 1 - row) * cols + col];
        return next;
    }

    private static VisionPoint2D[] ColumnMajorToRowMajor(VisionPoint2D[] points, int rows, int cols)
    {
        var next = new VisionPoint2D[points.Length];
        for (int row = 0; row < rows; row++)
            for (int col = 0; col < cols; col++)
                next[row * cols + col] = points[col * rows + row];
        return next;
    }

    private readonly record struct Edge(int From, int To, int Row, int Col, string Direction, double Length);

    private static Edge[] EdgeLengths(VisionPoint2D[] points, int rows, int cols)
    {
        var edges = new List<Edge>(rows * (cols - 1) + cols * (rows - 1));
        for (int row = 0; row < rows; row++)
            for (int col = 0; col < cols - 1; col++)
            {
                int i = row * cols + col;
                edges.Add(new Edge(i, i + 1, row, col, "row", Distance(points[i], points[i + 1])));
            }
        for (int col = 0; col < cols; col++)
            for (int row = 0; row < rows - 1; row++)
            {
                int i = row * cols + col;
                edges.Add(new Edge(i, i + cols, row, col, "column", Distance(points[i], points[i + cols])));
            }
        return edges.ToArray();
    }

    private static FlippedCell[] FindFlipped(VisionPoint2D[] points, int rows, int cols, double medianEdge)
    {
        var cells = new List<FlippedCell>();
        var minArea = CollapsedAreaFraction * medianEdge * medianEdge;
        for (int row = 0; row < rows - 1; row++)
            for (int col = 0; col < cols - 1; col++)
            {
                int i = row * cols + col;
                var area = SignedArea(points[i], points[i + 1], points[i + cols + 1], points[i + cols]);
                if (area <= 1e-6) cells.Add(new FlippedCell(row, col, area, "flipped"));
                else if (area < minArea) cells.Add(new FlippedCell(row, col, area, "collapsed"));
            }
        return cells.ToArray();
    }

    private static DuplicateMark[] FindDuplicates(VisionPoint2D[] points, double threshold)
    {
        if (threshold <= 0 || points.Length < 2) return [];
        var cell = Math.Max(threshold, 1e-6);
        var buckets = new Dictionary<(int, int), List<int>>();
        for (int i = 0; i < points.Length; i++)
        {
            var key = ((int)Math.Floor(points[i].X / cell), (int)Math.Floor(points[i].Y / cell));
            if (!buckets.TryGetValue(key, out var list)) buckets[key] = list = [];
            list.Add(i);
        }
        var found = new List<DuplicateMark>();
        var seen = new HashSet<(int, int)>();
        for (int i = 0; i < points.Length; i++)
        {
            int cx = (int)Math.Floor(points[i].X / cell), cy = (int)Math.Floor(points[i].Y / cell);
            for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                {
                    if (!buckets.TryGetValue((cx + dx, cy + dy), out var list)) continue;
                    foreach (var j in list)
                    {
                        if (j <= i) continue;
                        var distance = Distance(points[i], points[j]);
                        if (distance <= threshold && seen.Add((i, j)))
                            found.Add(new DuplicateMark(i, j, distance));
                    }
                }
        }
        return found.ToArray();
    }

    private static VisionPoint2D[] BoundaryOf(VisionPoint2D[] points, int rows, int cols)
    {
        var boundary = new List<VisionPoint2D>(2 * (rows + cols) - 4);
        for (int col = 0; col < cols; col++) boundary.Add(points[col]);
        for (int row = 1; row < rows; row++) boundary.Add(points[row * cols + (cols - 1)]);
        for (int col = cols - 2; col >= 0; col--) boundary.Add(points[(rows - 1) * cols + col]);
        for (int row = rows - 2; row >= 1; row--) boundary.Add(points[row * cols]);
        return boundary.ToArray();
    }

    private static double LocalScale(VisionPoint2D[] points, int rows, int cols, int row, int col, int spacing)
    {
        int i = row * cols + col;
        double length = 0;
        var count = 0;
        if (col + 1 < cols) { length += Distance(points[i], points[i + 1]); count++; }
        else if (col > 0) { length += Distance(points[i], points[i - 1]); count++; }
        if (row + 1 < rows) { length += Distance(points[i], points[i + cols]); count++; }
        else if (row > 0) { length += Distance(points[i], points[i - cols]); count++; }
        return Math.Max((count == 0 ? 1 : length / count) / spacing, 1e-6);
    }

    private static double SignedArea(VisionPoint2D a, VisionPoint2D b, VisionPoint2D c, VisionPoint2D d) =>
        0.5 * (a.X * b.Y - b.X * a.Y + b.X * c.Y - c.X * b.Y + c.X * d.Y - d.X * c.Y + d.X * a.Y - a.X * d.Y);

    private static double Distance(VisionPoint2D a, VisionPoint2D b) => Hypot(a.X - b.X, a.Y - b.Y);

    private static double Hypot(double x, double y) => Math.Sqrt(x * x + y * y);

    private static double Median(double[] values)
    {
        if (values.Length == 0) return 0;
        Array.Sort(values);
        int mid = values.Length / 2;
        return values.Length % 2 == 1 ? values[mid] : 0.5 * (values[mid - 1] + values[mid]);
    }

    private static double Sample(Mat mat, int x, int y)
    {
        if (mat.Depth() == MatType.CV_32F) return mat.At<float>(y, x);
        if (mat.Depth() == MatType.CV_64F) return mat.At<double>(y, x);
        throw new InvalidOperationException($"Grid map depth {mat.Type()} is not a float image.");
    }
}

internal sealed partial class InspectionRun
{
    internal void Grid(Mat gray, Mat source)
    {
        var points = Points("points");
        int cols = Int("columns"), rows = Int("rows"), step = Int("spacing");
        int width = (cols - 1) * step + 1, height = (rows - 1) * step + 1;
        if (points.Length != rows * cols || points.Any(q => q.X < 0 || q.Y < 0 || q.X > gray.Cols - 1 || q.Y > gray.Rows - 1)
            || (long)width * height > 16_000_000 || Math.Max(width, height) >= 32767)
            throw new ArgumentException("Invalid grid dimensions, image coordinates or output size.");

        var report = GridRectificationAnalysis.WithSpacing(GridRectificationAnalysis.Analyze(points, rows, cols), step);
        overlays.AddRange(GridRectificationAnalysis.BuildOverlays(report, points));
        if (!report.Solvable)
        {
            Publish(report, points, errors: null, validPixels: 0, totalPixels: 0);
            Found(false);
            return;
        }

        // Keep the original JLVision call, including the 5.5px neighbor limit.
        // A uniform or widely spaced grid makes gen_grid_rectification_map fail with HALCON 8391
        // and used to abort the node. The piecewise bilinear lattice is the map other platforms
        // already publish, so a failed native map falls through to it.
        if (Native)
        {
            try
            {
                using var image = JLVisionImages.FromMat(gray);
                using var input = JLVisionImages.FromMat(source);
                using var y = new JlTuple(points.Select(q => q.Y).ToArray());
                using var x = new JlTuple(points.Select(q => q.X).ToArray());
                using var lines = image.ConnectGridPoints(y, x, 1, 5.5);
                using var map = image.GenGridRectificationMap(lines, out var meshes, step, "auto", y, x, "bilinear");
                using (meshes)
                using (var rowsImage = map.VectorFieldToReal(out var columnsImage))
                using (columnsImage)
                using (var corrected = input.MapImage(map))
                using (var mat = JLVisionImages.ToMat(corrected))
                using (var rowsMat = JLVisionImages.ToMat(rowsImage))
                using (var columnsMat = JLVisionImages.ToMat(columnsImage))
                    PublishSolved(report, points, columnsMat, rowsMat, mat, gray.Cols, gray.Rows, "jlvision");
                return;
            }
            catch (JlOperatorException)
            {
                // JLVision 原生网格求解不可用或失败时回退到下方双线性插值实现，保留可观测输出。
            }
        }

        PublishBilinear(source, points, report, rows, cols, step, width, height, gray.Cols, gray.Rows);
    }

    private void PublishBilinear(Mat source, VisionPoint2D[] points, GridRectificationAnalysis.Report report, int rows, int cols, int step, int width, int height, int sourceWidth, int sourceHeight)
    {
        using var mx = new Mat(height, width, MatType.CV_32FC1);
        using var my = new Mat(height, width, MatType.CV_32FC1);
        static double Blend(double a, double b, double t) => a + (b - a) * t;
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            var r = Math.Min(y / step, rows - 2);
            var v = (double)y / step - r;
            for (int x = 0; x < width; x++)
            {
                var c = Math.Min(x / step, cols - 2);
                var u = (double)x / step - c;
                int i = r * cols + c;
                var a = points[i]; var b = points[i + 1];
                var d = points[i + cols]; var e = points[i + cols + 1];
                mx.Set(y, x, (float)Blend(Blend(a.X, b.X, u), Blend(d.X, e.X, u), v));
                my.Set(y, x, (float)Blend(Blend(a.Y, b.Y, u), Blend(d.Y, e.Y, u), v));
            }
        }
        using var result = new Mat();
        VisionStudio.Algorithms.ImageTransformNodeAlgorithms.RemapLinear(source, result, mx, my);
        PublishSolved(report, points, mx, my, result, sourceWidth, sourceHeight, "bilinear");
    }

    private void PublishSolved(GridRectificationAnalysis.Report report, VisionPoint2D[] points, Mat sourceX, Mat sourceY, Mat corrected, int sourceWidth, int sourceHeight, string mapBackend)
    {
        if (corrected.Width != sourceX.Width || corrected.Height != sourceX.Height)
            throw new InvalidOperationException("Grid map size does not match the rectified image.");
        var errors = GridRectificationAnalysis.NodeErrors(sourceX, sourceY, points, report.Rows, report.Columns, report.Spacing);
        using var mask = GridRectificationAnalysis.ValidMask(sourceX, sourceY, sourceWidth, sourceHeight, token);
        var valid = (int)VisionStudio.Algorithms.OpenCvNodeAlgorithms.CountNonZero(mask);
        Image(corrected);
        output["validMask"] = VisionValue.Image(VisionImage.Own(mask.Clone()));
        Publish(report, points, errors, valid, mask.Rows * mask.Cols, mapBackend);
        Found(true);
    }

    private void Publish(GridRectificationAnalysis.Report report, VisionPoint2D[] points, double[]? errors, int validPixels, int totalPixels, string? mapBackend = null)
    {
        var duplicate = report.Duplicates.SelectMany(d => new[] { d.IndexA, d.IndexB }).ToHashSet();
        var measured = errors is not null && errors.All(double.IsFinite);
        var rows = new GridRectificationAnalysis.PointRow[points.Length];
        for (int i = 0; i < points.Length; i++)
        {
            int row = i / report.Columns, col = i % report.Columns;
            var retained = measured && !duplicate.Contains(i);
            rows[i] = new(i, row, col, points[i].X, points[i].Y, retained, duplicate.Contains(i),
                retained ? errors![i] : null, report.Spacing);
        }
        output["validRatio"] = VisionValue.Double(totalPixels == 0 ? 0 : validPixels / (double)totalPixels);
        output["validPixelCount"] = VisionValue.Integer(validPixels);
        output["invalidPixelCount"] = VisionValue.Integer(Math.Max(0, totalPixels - validPixels));
        output["targetSpacing"] = VisionValue.Double(report.Spacing);
        output["retainedCount"] = VisionValue.Integer(measured ? points.Length : 0);
        output["duplicateCount"] = VisionValue.Integer(report.Duplicates.Count);
        output["flippedCellCount"] = VisionValue.Integer(report.FlippedCells.Count);
        output["nonUniformEdgeCount"] = VisionValue.Integer(report.NonUniformEdges.Count);
        output["orderHint"] = VisionValue.String(report.OrderHint);
        output["outsideGridGuaranteed"] = VisionValue.Boolean(false);
        output["coverageNote"] = VisionValue.String(GridRectificationAnalysis.CoverageNote);
        output["diagnosticsJson"] = VisionValue.String(report.ToJson(rows, mapBackend));
        if (mapBackend is not null)
        {
            summaryExtra["mapBackend"] = mapBackend;
            summaryExtra["algorithmBackend"] = mapBackend == "jlvision" ? "jlvision" : "opencv";
        }
        summaryExtra["orderHint"] = report.OrderHint;
        summaryExtra["orderMessage"] = report.OrderMessage;
        summaryExtra["targetSpacing"] = (double)report.Spacing;
        summaryExtra["gridRows"] = report.Rows;
        summaryExtra["gridColumns"] = report.Columns;
        summaryExtra["duplicateCount"] = report.Duplicates.Count;
        summaryExtra["flippedCellCount"] = report.FlippedCells.Count;
        summaryExtra["nonUniformEdgeCount"] = report.NonUniformEdges.Count;
        summaryExtra["outsideGridGuaranteed"] = false;
        summaryExtra["solvable"] = report.Solvable;
        if (report.BlockReason is not null) summaryExtra["blockReason"] = report.BlockReason;
        summaryExtra["validRatio"] = totalPixels == 0 ? 0 : validPixels / (double)totalPixels;
        if (!measured || errors is null) return;
        output["pointErrors"] = VisionValue.NumberList(errors);
        output["maxPointError"] = VisionValue.Double(errors.Max());
        output["rmsPointError"] = VisionValue.Double(Math.Sqrt(errors.Average(e => e * e)));
        summaryExtra["pointErrors"] = errors;
        summaryExtra["maxPointError"] = errors.Max();
        summaryExtra["rmsPointError"] = Math.Sqrt(errors.Average(e => e * e));
    }
}
