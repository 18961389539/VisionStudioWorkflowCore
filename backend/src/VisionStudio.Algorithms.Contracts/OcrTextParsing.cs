using System.Globalization;

namespace VisionStudio.Algorithms;

/// <summary>Pure OCR helpers: Tesseract TSV word extraction and whitelist validation.
/// Coordinates are converted from processed-image pixels back to source pixels.</summary>
public static class OcrTextParsing
{
    public sealed record OcrWord(string Text, double Confidence, double X, double Y, double Width, double Height);

    public static string ValidateWhitelist(string whitelist)
    {
        if (whitelist.Length == 0) return string.Empty;
        if (whitelist.Any(char.IsControl)) throw new InvalidOperationException("OCR whitelist must not contain control characters.");
        if (whitelist.Length > 256) throw new InvalidOperationException("OCR whitelist must be at most 256 characters.");
        return whitelist;
    }

    /// <summary>Character blacklist validation (mirror of the whitelist rules). A
    /// character cannot be both allowed and forbidden; that conflict is rejected by
    /// the caller so it fails before the engine starts.</summary>
    public static string ValidateBlacklist(string blacklist)
    {
        if (blacklist.Length == 0) return string.Empty;
        if (blacklist.Any(char.IsControl)) throw new InvalidOperationException("OCR blacklist must not contain control characters.");
        if (blacklist.Length > 256) throw new InvalidOperationException("OCR blacklist must be at most 256 characters.");
        return blacklist;
    }

    public static void EnsureNoWhitelistBlacklistConflict(string whitelist, string blacklist)
    {
        var conflict = whitelist.Intersect(blacklist).FirstOrDefault();
        if (conflict != default) throw new InvalidOperationException($"OCR character '{conflict}' cannot be in both whitelist and blacklist.");
    }

    /// <summary>Per-character box in source pixels. Confidence is 0-1, or 0 when the source
    /// (Tesseract box output) carries no per-character confidence.</summary>
    public sealed record OcrChar(string Text, double X, double Y, double Width, double Height, double Confidence = 0);

    /// <summary>
    /// Parse Tesseract box output (one line per character: char left bottom right top page,
    /// bottom-left origin) into source-pixel boxes. Malformed lines are skipped, never guessed.
    /// </summary>
    /// <param name="processedImageHeight">Height of the (possibly upscaled) image the box
    /// coordinates refer to; the Y axis is flipped from bottom-origin to top-origin there
    /// before dividing by <paramref name="scale"/>.</param>
    public static OcrChar[] ParseBoxChars(string? boxText, double scale, double offsetX, double offsetY, int processedImageHeight)
    {
        if (string.IsNullOrWhiteSpace(boxText) || !(scale > 0)) return [];
        var chars = new List<OcrChar>();
        foreach (var line in boxText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.TrimEnd('\r').Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 5) continue;
            if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var left) ||
                !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var bottom) ||
                !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var right) ||
                !double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var top)) continue;
            var y = (processedImageHeight - top) / scale + offsetY;
            chars.Add(new(parts[0], left / scale + offsetX, y, (right - left) / scale, (top - bottom) / scale));
        }
        return chars.ToArray();
    }

    /// <summary>A Tesseract TSV word that still knows which text line it belongs to.</summary>
    public sealed record OcrSourceWord(string Text, double Confidence, double X, double Y, double Width, double Height, int Block, int Paragraph, int Line);

    /// <summary>One text line in source pixels. Confidence is the mean of its words, in 0-1.</summary>
    public sealed record OcrLine(string Text, double Confidence, double X, double Y, double Width, double Height);

    public static OcrWord[] ParseTsvWords(string? tsv, double scale, double offsetX, double offsetY) =>
        ParseTsvSourceWords(tsv, scale, offsetX, offsetY)
            .Select(word => new OcrWord(word.Text, word.Confidence, word.X, word.Y, word.Width, word.Height))
            .ToArray();

    /// <summary>
    /// Level-5 TSV rows, mapped back to source pixels. Block/paragraph/line indexes are kept so
    /// <see cref="GroupIntoLines"/> can rebuild the same lines Tesseract laid out.
    /// </summary>
    public static OcrSourceWord[] ParseTsvSourceWords(string? tsv, double scale, double offsetX, double offsetY)
    {
        if (string.IsNullOrWhiteSpace(tsv) || !(scale > 0) || !double.IsFinite(scale)) return [];
        var words = new List<OcrSourceWord>();
        var lines = tsv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 1; i < lines.Length; i++)
        {
            var columns = lines[i].TrimEnd('\r').Split('\t');
            if (columns.Length < 12) continue;
            if (!int.TryParse(columns[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var level) || level != 5) continue;
            var text = columns[11];
            if (string.IsNullOrWhiteSpace(text)) continue;
            if (!double.TryParse(columns[10], NumberStyles.Float, CultureInfo.InvariantCulture, out var confidence) || confidence < 0) continue;
            if (!double.TryParse(columns[6], NumberStyles.Float, CultureInfo.InvariantCulture, out var left) ||
                !double.TryParse(columns[7], NumberStyles.Float, CultureInfo.InvariantCulture, out var top) ||
                !double.TryParse(columns[8], NumberStyles.Float, CultureInfo.InvariantCulture, out var width) ||
                !double.TryParse(columns[9], NumberStyles.Float, CultureInfo.InvariantCulture, out var height)) continue;
            _ = int.TryParse(columns[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var block);
            _ = int.TryParse(columns[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var paragraph);
            _ = int.TryParse(columns[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var line);
            words.Add(new(text, Math.Clamp(confidence / 100d, 0, 1),
                left / scale + offsetX, top / scale + offsetY, width / scale, height / scale,
                block, paragraph, line));
        }
        return words.ToArray();
    }

    /// <summary>
    /// Groups words that share a Tesseract block/paragraph/line into reading order.
    /// The line box is the union of its word boxes; confidence is the mean word confidence.
    /// </summary>
    public static OcrLine[] GroupIntoLines(IReadOnlyList<OcrSourceWord> words)
    {
        if (words.Count == 0) return [];
        var groups = new List<List<OcrSourceWord>>();
        var index = new Dictionary<(int Block, int Paragraph, int Line), List<OcrSourceWord>>();
        foreach (var word in words)
        {
            var key = (word.Block, word.Paragraph, word.Line);
            if (!index.TryGetValue(key, out var group))
            {
                group = [];
                index[key] = group;
                groups.Add(group);
            }
            group.Add(word);
        }

        var lines = new OcrLine[groups.Count];
        for (var i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            var x = group.Min(word => word.X);
            var y = group.Min(word => word.Y);
            var right = group.Max(word => word.X + word.Width);
            var bottom = group.Max(word => word.Y + word.Height);
            lines[i] = new OcrLine(
                string.Join(' ', group.Select(word => word.Text)),
                Math.Clamp(group.Average(word => word.Confidence), 0, 1),
                x, y, right - x, bottom - y);
        }
        return lines;
    }
}
