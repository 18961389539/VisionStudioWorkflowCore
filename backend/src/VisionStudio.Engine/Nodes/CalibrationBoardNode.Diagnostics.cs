using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// Per-candidate outcome of the board lattice fit. Kept as stable string codes so the JSON
/// output can be consumed without sharing C# enums with the UI.
/// </summary>
internal enum BoardPointStatus
{
    Accepted,
    NearLimit,
    Rejected,
    OutOfGrid
}

internal sealed record BoardPointMark(
    int Candidate,
    double X,
    double Y,
    int Row,
    int Col,
    double Residual,
    BoardPointStatus Status);

internal sealed record BoardGridGap(int Row, int Col, double X, double Y);

/// <summary>
/// Everything the operator needs to verify a detection: where the raw candidates were,
/// which ones made it into the lattice, which grid slots were left empty, and which corner
/// was chosen as (0,0) together with the row/column directions in image pixels.
/// </summary>
internal sealed record BoardOrderDiagnostics(
    IReadOnlyList<BoardPointMark> Candidates,
    IReadOnlyList<BoardGridGap> Missing,
    double GridErrorPx,
    double MaxGridErrorPx,
    int Winding,
    VisionPoint2D? Origin,
    double[]? ColumnAxis,
    double[]? RowAxis,
    bool DirectionAmbiguous,
    string? Failure)
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);
}

internal sealed record BoardOrderResult(VisionPoint2D[]? Ordered, BoardOrderDiagnostics Diagnostics);

/// <summary>
/// Builds viewer overlays from the raw candidates and the fitted lattice. The ImageViewer only
/// renders labels for Text overlays, so row/column numbers and the origin marker use Text
/// overlays while points/circles carry the geometry.
/// </summary>
internal static class BoardOverlayFactory
{
    private const string CandidateStroke = "#8c8c8c";
    private const string AcceptedStroke = "#52c41a";
    private const string NearLimitStroke = "#faad14";
    private const string RejectedStroke = "#ff4d4f";
    private const string MissingStroke = "#fa8c16";
    private const string OriginStroke = "#1890ff";
    private const string RowStroke = "#722ed1";
    private const string ColumnStroke = "#13c2c2";

    public static List<VisionOverlay> Build(BoardOrderDiagnostics diagnostics, int columns, int rows)
    {
        var overlays = new List<VisionOverlay>();
        // Raw candidates first: every detected point stays visible, even when the fit failed.
        foreach (var point in diagnostics.Candidates)
        {
            overlays.Add(new VisionOverlay($"board-candidate-{point.Candidate}", VisionOverlayType.Circle,
                X: point.X, Y: point.Y, Radius: 2, Stroke: CandidateStroke, StrokeWidth: 1));
            if (point.Status is BoardPointStatus.Rejected or BoardPointStatus.OutOfGrid)
            {
                overlays.Add(new VisionOverlay($"board-rejected-{point.Candidate}", VisionOverlayType.Point,
                    X: point.X, Y: point.Y, Stroke: RejectedStroke, StrokeWidth: 2.5));
            }
        }

        // Accepted points: green circle plus an explicit row/column number (0-based).
        foreach (var point in diagnostics.Candidates.Where(p => p.Status is BoardPointStatus.Accepted or BoardPointStatus.NearLimit))
        {
            var accepted = point.Status == BoardPointStatus.Accepted;
            overlays.Add(new VisionOverlay($"board-point-r{point.Row}c{point.Col}", VisionOverlayType.Circle,
                X: point.X, Y: point.Y, Radius: 3,
                Stroke: accepted ? AcceptedStroke : NearLimitStroke, StrokeWidth: 2));
            overlays.Add(new VisionOverlay($"board-label-r{point.Row}c{point.Col}", VisionOverlayType.Text,
                X: point.X + 5, Y: point.Y - 12, Label: $"r{point.Row}c{point.Col}",
                Stroke: accepted ? AcceptedStroke : NearLimitStroke, StrokeWidth: 1));
        }

        // Empty slots are drawn at their predicted image position: the missing point is visible.
        foreach (var gap in diagnostics.Missing)
        {
            overlays.Add(new VisionOverlay($"board-missing-r{gap.Row}c{gap.Col}", VisionOverlayType.Point,
                X: gap.X, Y: gap.Y, Stroke: MissingStroke, StrokeWidth: 2));
            overlays.Add(new VisionOverlay($"board-missing-label-r{gap.Row}c{gap.Col}", VisionOverlayType.Text,
                X: gap.X + 4, Y: gap.Y - 10, Label: $"?r{gap.Row}c{gap.Col}", Stroke: MissingStroke, StrokeWidth: 1));
        }

        if (diagnostics.Origin is { } origin && diagnostics.ColumnAxis is { } col && diagnostics.RowAxis is { } row)
        {
            overlays.Add(new VisionOverlay("board-origin", VisionOverlayType.Point,
                X: origin.X, Y: origin.Y, Stroke: OriginStroke, StrokeWidth: 3));
            overlays.Add(new VisionOverlay("board-origin-label", VisionOverlayType.Text,
                X: origin.X + 6, Y: origin.Y + 4, Label: "O(r0c0)", Stroke: OriginStroke, StrokeWidth: 1));
            overlays.Add(new VisionOverlay("board-column-axis", VisionOverlayType.Line,
                X: origin.X, Y: origin.Y, X2: origin.X + col[0] * Math.Min(2, columns - 1),
                Y2: origin.Y + col[1] * Math.Min(2, columns - 1), Stroke: ColumnStroke, StrokeWidth: 2));
            overlays.Add(new VisionOverlay("board-column-axis-label", VisionOverlayType.Text,
                X: origin.X + col[0] * Math.Min(2, columns - 1) + 4,
                Y: origin.Y + col[1] * Math.Min(2, columns - 1) - 4,
                Label: "col+", Stroke: ColumnStroke, StrokeWidth: 1));
            overlays.Add(new VisionOverlay("board-row-axis", VisionOverlayType.Line,
                X: origin.X, Y: origin.Y, X2: origin.X + row[0] * Math.Min(2, rows - 1),
                Y2: origin.Y + row[1] * Math.Min(2, rows - 1), Stroke: RowStroke, StrokeWidth: 2));
            overlays.Add(new VisionOverlay("board-row-axis-label", VisionOverlayType.Text,
                X: origin.X + row[0] * Math.Min(2, rows - 1) + 4,
                Y: origin.Y + row[1] * Math.Min(2, rows - 1) - 4,
                Label: "row+", Stroke: RowStroke, StrokeWidth: 1));
        }
        return overlays;
    }
}
