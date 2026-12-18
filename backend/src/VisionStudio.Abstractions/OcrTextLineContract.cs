using System.Text.Json;

namespace VisionStudio.Abstractions;

/// <summary>
/// Shared text-line contract for <c>recognition.ocr</c> (Tesseract) and <c>recognition.ppocr</c> (PP-OCR).
/// Both nodes emit <see cref="TextPort"/>, <see cref="FoundPort"/>, <see cref="ConfidencePort"/>,
/// <see cref="CountPort"/> and <see cref="LinesPort"/> so a workflow can switch engines without rewiring
/// text, confidence or coordinates.
/// </summary>
/// <remarks>
/// <see cref="LinesPort"/> is a JSON array. Each element is
/// <c>{ text, confidence, score, x, y, width, height, quad }</c>.
/// <c>confidence</c> and <c>score</c> are the same 0-1 value (<c>score</c> keeps older PP-OCR readers working).
/// <c>x/y/width/height</c> is the axis-aligned box in source pixels.
/// <c>quad</c> is four <c>[x, y]</c> points in TL, TR, BR, BL order. Tesseract lines use the rectangle
/// corners; PP-OCR lines use the detected quadrilateral, and the box is its axis-aligned bounds.
/// </remarks>
public static class OcrTextLineContract
{
    public const string TextPort = "text";
    public const string FoundPort = "found";
    public const string ConfidencePort = "confidence";
    public const string CountPort = "count";
    public const string LinesPort = "lines";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    /// <summary>One recognized text line in source-image pixels. Confidence is 0-1.</summary>
    public readonly record struct Line(
        string Text,
        double Confidence,
        double X,
        double Y,
        double Width,
        double Height,
        IReadOnlyList<(double X, double Y)> Quad);

    public static Line FromAxisAligned(string text, double confidence, double x, double y, double width, double height)
    {
        var left = Round(x);
        var top = Round(y);
        var right = Round(x + width);
        var bottom = Round(y + height);
        if (right < left) right = left;
        if (bottom < top) bottom = top;
        (double X, double Y)[] quad = [(left, top), (right, top), (right, bottom), (left, bottom)];
        return new Line(text ?? string.Empty, Clamp(confidence), left, top, Round(right - left), Round(bottom - top), quad);
    }

    public static Line FromQuad(string text, double confidence, IReadOnlyList<(double X, double Y)> quad)
    {
        if (quad.Count == 0)
            return new Line(text ?? string.Empty, Clamp(confidence), 0, 0, 0, 0, []);

        var points = new (double X, double Y)[quad.Count];
        for (var i = 0; i < quad.Count; i++)
            points[i] = (Round(quad[i].X), Round(quad[i].Y));

        var minX = points.Min(point => point.X);
        var minY = points.Min(point => point.Y);
        var maxX = points.Max(point => point.X);
        var maxY = points.Max(point => point.Y);
        return new Line(text ?? string.Empty, Clamp(confidence), minX, minY, Round(maxX - minX), Round(maxY - minY), points);
    }

    public static string Serialize(IEnumerable<Line> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var payload = lines.Select(line => new
        {
            text = line.Text,
            confidence = Math.Round(Clamp(line.Confidence), 4),
            score = Math.Round(Clamp(line.Confidence), 4),
            x = line.X,
            y = line.Y,
            width = line.Width,
            height = line.Height,
            quad = line.Quad.Select(point => new[] { point.X, point.Y }).ToArray()
        });
        return JsonSerializer.Serialize(payload, Json);
    }

    private static double Clamp(double value) => double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;

    private static double Round(double value) => double.IsFinite(value) ? Math.Round(value, 4) : 0;
}
