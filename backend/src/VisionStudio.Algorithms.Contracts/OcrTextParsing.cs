using System.Globalization;
using System.Text.RegularExpressions;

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

    public sealed record OcrExpectedPosition(double X, double Y);

    public sealed record OcrCharAnalysis(
        int Index,
        string Text,
        double X,
        double Y,
        double Width,
        double Height,
        double Confidence,
        double CharQualityScore,
        double Dx,
        double Dy,
        double PositionDeviationPx,
        bool Uncertain,
        string[] UncertainReasons);

    public sealed record OcrValidationOptions(
        string AllowedCharset = "",
        string RegexPattern = "",
        string PositionalPattern = "",
        int ExpectedLength = 0,
        string ExpectedText = "",
        IReadOnlyList<OcrExpectedPosition>? ExpectedPositions = null,
        double UncertainCharThreshold = 0.75,
        double MinCharQuality = 0,
        double MaxPositionDeviationPx = 0,
        double SlotTolerancePx = 0,
        double MaxSpacingDeviationPx = 0,
        double TouchingCharWidthRatio = 1.65);

    public sealed record OcrCharAnalysisReport(
        OcrCharAnalysis[] Chars,
        OcrCharAnalysis[] UncertainChars,
        int[] MissingCharIndices,
        int MissingCount,
        bool ConstraintPassed,
        string[] ConstraintViolations,
        double MeanCharQualityScore,
        double MinCharQualityScore,
        double MaxPositionDeviationPx,
        bool PatternMatched = true,
        bool ExpectedLengthMatched = true,
        double MaxSpacingDeviationPx = 0);

    public static double ComputeCharQualityScore(OcrChar ch, double medianWidth, double medianHeight, double? localContrast = null)
    {
        var confidence = double.IsFinite(ch.Confidence) ? Math.Clamp(ch.Confidence, 0, 1) : 0d;
        if (ch.Width <= 0 || ch.Height <= 0 || !double.IsFinite(ch.Width) || !double.IsFinite(ch.Height))
            return 0d;

        var heightFactor = 1.0;
        if (medianHeight > 0 && double.IsFinite(medianHeight))
        {
            heightFactor = Math.Min(ch.Height, medianHeight) / Math.Max(ch.Height, medianHeight);
        }

        var aspect = ch.Width / ch.Height;
        var aspectFactor = aspect switch
        {
            > 4.0 => Math.Clamp(4.0 / aspect, 0.2, 1.0),
            < 0.12 => Math.Clamp(aspect / 0.12, 0.3, 1.0),
            _ => 1.0
        };

        var geomFactor = Math.Clamp(0.65 * heightFactor + 0.35 * aspectFactor, 0, 1);
        var score = confidence * (0.75 + 0.25 * geomFactor);
        if (localContrast.HasValue && double.IsFinite(localContrast.Value))
        {
            var contrast = Math.Clamp(localContrast.Value, 0, 1);
            score += 0.10 * (contrast - 0.5) * confidence;
        }
        return Math.Clamp(score, 0, 1);
    }

    public static OcrCharAnalysisReport AnalyzeChars(
        IReadOnlyList<OcrChar> chars,
        string recognizedText,
        OcrValidationOptions? options = null)
    {
        options ??= new OcrValidationOptions();
        var validDims = chars.Where(c => c.Width > 0 && c.Height > 0 && double.IsFinite(c.Width) && double.IsFinite(c.Height)).ToArray();
        var medianWidth = Median(validDims.Select(c => c.Width));
        var medianHeight = Median(validDims.Select(c => c.Height));
        var medianBaselineY = Median(validDims.Select(c => c.Y + c.Height));

        var pitches = new List<double>();
        for (var i = 1; i < chars.Count; i++)
        {
            var step = (chars[i].X + chars[i].Width / 2d) - (chars[i - 1].X + chars[i - 1].Width / 2d);
            if (step > 0 && (medianWidth <= 0 || step <= 2.0 * medianWidth))
                pitches.Add(step);
        }
        var medianPitch = pitches.Count > 0 ? Median(pitches) : (medianWidth > 0 ? medianWidth * 1.15 : 0d);

        var dxArr = new double[chars.Count];
        var dyArr = new double[chars.Count];
        var spacingDevArr = new double[chars.Count];
        var missingList = new List<int>();

        if (options.ExpectedPositions is { Count: > 0 } expectedPositions)
        {
            var slotTol = options.SlotTolerancePx > 0
                ? options.SlotTolerancePx
                : Math.Max(medianWidth * 1.25, 12.0);
            var assignedChars = new HashSet<int>();
            for (var s = 0; s < expectedPositions.Count; s++)
            {
                var exp = expectedPositions[s];
                var bestIdx = -1;
                var bestDist = double.MaxValue;
                for (var c = 0; c < chars.Count; c++)
                {
                    if (assignedChars.Contains(c)) continue;
                    var dx = chars[c].X - exp.X;
                    var dy = chars[c].Y - exp.Y;
                    var dist = Math.Sqrt(dx * dx + dy * dy);
                    if (dist <= slotTol && dist < bestDist)
                    {
                        bestDist = dist;
                        bestIdx = c;
                    }
                }
                if (bestIdx >= 0)
                {
                    assignedChars.Add(bestIdx);
                    dxArr[bestIdx] = chars[bestIdx].X - exp.X;
                    dyArr[bestIdx] = chars[bestIdx].Y - exp.Y;
                }
                else
                {
                    missingList.Add(s);
                }
            }
            for (var c = 0; c < chars.Count; c++)
            {
                if (assignedChars.Contains(c)) continue;
                if (c < expectedPositions.Count)
                {
                    dxArr[c] = chars[c].X - expectedPositions[c].X;
                    dyArr[c] = chars[c].Y - expectedPositions[c].Y;
                }
            }
        }
        else
        {
            for (var i = 0; i < chars.Count; i++)
            {
                dyArr[i] = validDims.Length > 0 ? (chars[i].Y + chars[i].Height) - medianBaselineY : 0d;
                if (i > 0 && medianPitch > 0)
                {
                    var step = (chars[i].X + chars[i].Width / 2d) - (chars[i - 1].X + chars[i - 1].Width / 2d);
                    spacingDevArr[i] = Math.Abs(step - medianPitch);
                    dxArr[i] = (medianWidth <= 0 || step <= 1.8 * Math.Max(medianWidth, medianPitch))
                        ? step - medianPitch
                        : 0d;
                }
            }

            var targetLen = options.ExpectedLength > 0
                ? options.ExpectedLength
                : !string.IsNullOrEmpty(options.ExpectedText)
                    ? options.ExpectedText.Count(c => !char.IsWhiteSpace(c))
                    : !string.IsNullOrEmpty(options.PositionalPattern)
                        ? options.PositionalPattern.Length
                        : 0;

            if (targetLen > 0 && chars.Count < targetLen)
            {
                var needed = targetLen - chars.Count;
                if (medianPitch > 0)
                {
                    for (var i = 1; i < chars.Count && missingList.Count < needed; i++)
                    {
                        var step = (chars[i].X + chars[i].Width / 2d) - (chars[i - 1].X + chars[i - 1].Width / 2d);
                        if (step >= 1.65 * medianPitch)
                            missingList.Add(i + missingList.Count);
                    }
                }
                while (missingList.Count < needed)
                    missingList.Add(chars.Count + missingList.Count);
                missingList.Sort();
            }
        }

        // Ensure spacing deviation is always measured across consecutive characters
        if (medianPitch > 0)
        {
            for (var i = 1; i < chars.Count; i++)
            {
                if (spacingDevArr[i] == 0d)
                {
                    var step = (chars[i].X + chars[i].Width / 2d) - (chars[i - 1].X + chars[i - 1].Width / 2d);
                    spacingDevArr[i] = Math.Abs(step - medianPitch);
                }
            }
        }

        // Constraint validation
        var violations = new List<string>();
        var violatedCharIndices = new HashSet<int>();
        var trimmedText = (recognizedText ?? string.Empty).Trim();
        var patternMatched = true;
        var expectedLengthMatched = true;

        var nonWhitespaceCount = chars.Count > 0
            ? chars.Count(c => !string.IsNullOrWhiteSpace(c.Text))
            : trimmedText.Count(c => !char.IsWhiteSpace(c));
        var targetExpectedLength = options.ExpectedLength > 0
            ? options.ExpectedLength
            : !string.IsNullOrEmpty(options.ExpectedText)
                ? options.ExpectedText.Count(c => !char.IsWhiteSpace(c))
                : 0;
        if (options.ExpectedLength > 0)
        {
            expectedLengthMatched = nonWhitespaceCount == options.ExpectedLength;
            if (!expectedLengthMatched)
                violations.Add($"length-mismatch:expected={options.ExpectedLength},actual={nonWhitespaceCount}");
        }
        else if (targetExpectedLength > 0)
        {
            expectedLengthMatched = nonWhitespaceCount == targetExpectedLength;
        }

        if (!string.IsNullOrEmpty(options.AllowedCharset))
        {
            if (chars.Count > 0)
            {
                for (var i = 0; i < chars.Count; i++)
                {
                    foreach (var ch in chars[i].Text)
                    {
                        if (char.IsWhiteSpace(ch)) continue;
                        if (!options.AllowedCharset.Contains(ch))
                        {
                            violations.Add($"charset-violation:index={i},char='{ch}'");
                            violatedCharIndices.Add(i);
                        }
                    }
                }
            }
            else
            {
                for (var i = 0; i < trimmedText.Length; i++)
                {
                    var ch = trimmedText[i];
                    if (char.IsWhiteSpace(ch)) continue;
                    if (!options.AllowedCharset.Contains(ch))
                        violations.Add($"charset-violation:index={i},char='{ch}'");
                }
            }
        }

        if (!string.IsNullOrEmpty(options.RegexPattern))
        {
            if (!Regex.IsMatch(trimmedText, options.RegexPattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)))
            {
                violations.Add("regex-mismatch");
                patternMatched = false;
            }
        }

        if (!string.IsNullOrEmpty(options.PositionalPattern))
        {
            var actual = chars.Count > 0
                ? chars.SelectMany(c => c.Text.Where(ch => !char.IsWhiteSpace(ch))).ToArray()
                : trimmedText.Where(ch => !char.IsWhiteSpace(ch)).ToArray();

            if (actual.Length != options.PositionalPattern.Length)
            {
                violations.Add($"positional-length-mismatch:expected={options.PositionalPattern.Length},actual={actual.Length}");
                patternMatched = false;
                if (options.ExpectedLength <= 0) expectedLengthMatched = false;
            }

            var checkLen = Math.Min(actual.Length, options.PositionalPattern.Length);
            for (var i = 0; i < checkLen; i++)
            {
                var p = options.PositionalPattern[i];
                var a = actual[i];
                if (!MatchesPositionalMask(p, a))
                {
                    violations.Add($"positional-mismatch:index={i},expected='{p}',actual='{a}'");
                    violatedCharIndices.Add(i);
                    patternMatched = false;
                }
            }
        }

        var analyzed = new OcrCharAnalysis[chars.Count];
        for (var i = 0; i < chars.Count; i++)
        {
            var ch = chars[i];
            var quality = ComputeCharQualityScore(ch, medianWidth, medianHeight);
            var posDev = Math.Sqrt(dxArr[i] * dxArr[i] + dyArr[i] * dyArr[i]);
            var reasons = new List<string>();
            if (options.UncertainCharThreshold > 0 && ch.Confidence < options.UncertainCharThreshold)
                reasons.Add("low-confidence");
            if (options.MinCharQuality > 0 && quality < options.MinCharQuality)
                reasons.Add("low-quality");
            if (options.MaxPositionDeviationPx > 0 && posDev > options.MaxPositionDeviationPx)
                reasons.Add("position-deviation");
            if (options.MaxSpacingDeviationPx > 0 && spacingDevArr[i] > options.MaxSpacingDeviationPx)
                reasons.Add("spacing-anomaly");
            if (options.TouchingCharWidthRatio > 0 && validDims.Length >= 2 && medianWidth > 0 &&
                (ch.Width >= options.TouchingCharWidthRatio * medianWidth || ch.Text.Trim().Length > 1))
                reasons.Add("touching-character");
            if (validDims.Length >= 3 && medianHeight > 0 && medianWidth > 0 &&
                (ch.Height < 0.55 * medianHeight || ch.Width < 0.30 * medianWidth))
                reasons.Add("defective-character");
            if (violatedCharIndices.Contains(i))
                reasons.Add("constraint-violation");

            analyzed[i] = new OcrCharAnalysis(
                Index: i,
                Text: ch.Text,
                X: ch.X,
                Y: ch.Y,
                Width: ch.Width,
                Height: ch.Height,
                Confidence: Math.Clamp(ch.Confidence, 0, 1),
                CharQualityScore: quality,
                Dx: dxArr[i],
                Dy: dyArr[i],
                PositionDeviationPx: posDev,
                Uncertain: reasons.Count > 0,
                UncertainReasons: reasons.ToArray());
        }

        var uncertainChars = analyzed.Where(c => c.Uncertain).ToArray();
        var meanQuality = analyzed.Length > 0 ? analyzed.Average(c => c.CharQualityScore) : 0d;
        var minQuality = analyzed.Length > 0 ? analyzed.Min(c => c.CharQualityScore) : 0d;
        var maxDev = analyzed.Length > 0 ? analyzed.Max(c => c.PositionDeviationPx) : 0d;
        var maxSpacingDev = spacingDevArr.Length > 0 ? spacingDevArr.Max() : 0d;

        return new OcrCharAnalysisReport(
            Chars: analyzed,
            UncertainChars: uncertainChars,
            MissingCharIndices: missingList.ToArray(),
            MissingCount: missingList.Count,
            ConstraintPassed: violations.Count == 0,
            ConstraintViolations: violations.ToArray(),
            MeanCharQualityScore: meanQuality,
            MinCharQualityScore: minQuality,
            MaxPositionDeviationPx: maxDev,
            PatternMatched: patternMatched,
            ExpectedLengthMatched: expectedLengthMatched,
            MaxSpacingDeviationPx: maxSpacingDev);
    }

    private static bool MatchesPositionalMask(char mask, char actual) => mask switch
    {
        'A' or 'L' => char.IsAsciiLetter(actual),
        '9' or 'D' or '#' => char.IsAsciiDigit(actual),
        'X' or '*' => char.IsAsciiLetterOrDigit(actual),
        '?' => !char.IsWhiteSpace(actual),
        _ => mask == actual
    };

    public sealed record OcrAccuracyStats(
        int TotalStrings,
        int ExactMatchedStrings,
        double StringAccuracy,
        int TotalCharacters,
        int EditDistance,
        double CharacterAccuracy);

    /// <summary>Computes both character-level accuracy (1 - CER via Levenshtein distance) and string-level exact-match accuracy.</summary>
    public static OcrAccuracyStats ComputeAccuracyStats(IReadOnlyList<(string Expected, string Actual)> samples)
    {
        if (samples is null || samples.Count == 0)
            return new OcrAccuracyStats(0, 0, 0d, 0, 0, 0d);

        var exactMatches = 0;
        var totalChars = 0;
        var totalDistance = 0;
        foreach (var (expectedRaw, actualRaw) in samples)
        {
            var expected = (expectedRaw ?? string.Empty).Trim();
            var actual = (actualRaw ?? string.Empty).Trim();
            if (string.Equals(expected, actual, StringComparison.Ordinal))
                exactMatches++;
            totalChars += Math.Max(expected.Length, actual.Length);
            totalDistance += LevenshteinDistance(expected, actual);
        }

        var stringAcc = Math.Round((double)exactMatches / samples.Count, 4);
        var charAcc = totalChars == 0 ? 1d : Math.Round(Math.Clamp(1d - (double)totalDistance / totalChars, 0d, 1d), 4);
        return new OcrAccuracyStats(samples.Count, exactMatches, stringAcc, totalChars, totalDistance, charAcc);
    }

    private static int LevenshteinDistance(string s, string t)
    {
        if (s.Length == 0) return t.Length;
        if (t.Length == 0) return s.Length;
        var prev = new int[t.Length + 1];
        var curr = new int[t.Length + 1];
        for (var j = 0; j <= t.Length; j++) prev[j] = j;
        for (var i = 1; i <= s.Length; i++)
        {
            curr[0] = i;
            for (var j = 1; j <= t.Length; j++)
            {
                var cost = s[i - 1] == t[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[t.Length];
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Where(double.IsFinite).OrderBy(v => v).ToArray();
        if (sorted.Length == 0) return 0d;
        var mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2d;
    }
}
