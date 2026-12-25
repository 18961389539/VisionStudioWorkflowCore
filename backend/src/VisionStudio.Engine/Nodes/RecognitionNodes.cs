using VisionStudio.Algorithms;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenCvSharp;
using VisionStudio.Abstractions;
using ZXing;
using ZXing.Common;

namespace VisionStudio.Engine.Nodes;

/// <summary>Decodes QR, DataMatrix/PDF417/Aztec and common one-dimensional formats from a real image.</summary>
public sealed class BarcodeDecodeNode : IVisionNodeExecutor
{
    // Identical payloads in different places are distinct parts (duplicate labels, repeated DPM
    // marks), so results merge on content plus position, not on content alone.
    private static readonly BarcodeFormat[] OneDimensionalFormats =
    [
        BarcodeFormat.CODE_128, BarcodeFormat.CODE_39, BarcodeFormat.CODE_93,
        BarcodeFormat.EAN_8, BarcodeFormat.EAN_13, BarcodeFormat.UPC_A,
        BarcodeFormat.UPC_E, BarcodeFormat.ITF, BarcodeFormat.CODABAR
    ];

    // Industrial 2D symbologies (HALCON find_data_code_2d / Cognex DataMan staples).
    // Previously only QR was offered, so ECC200 DataMatrix parts could not be read at all.
    private static readonly BarcodeFormat[] TwoDimensionalFormats =
    [
        BarcodeFormat.QR_CODE, BarcodeFormat.DATA_MATRIX,
        BarcodeFormat.PDF_417, BarcodeFormat.AZTEC
    ];

    public string Type => "recognition.barcode";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        var source = context.RequireImage("image").Mat;
        using var gray = RecognitionImageHelpers.ToGray8(source);
        var mode = node.GetString("mode", "all").Trim().ToLowerInvariant();
        if (mode is not ("all" or "qr" or "1d" or "2d"))
            throw new InvalidOperationException($"Unsupported barcode mode '{mode}'. Supported modes are 'all', 'qr', '1d', and '2d'.");
        var tryHarder = node.GetBool("tryHarder", true);
        var tryDenoise = node.GetBool("tryDenoise", false);
        var multiple = node.GetBool("multiple", true);
        var tryInverted = node.GetBool("tryInverted", true);
        var maxResults = node.GetInt("maxResults", 100);
        if (maxResults is < 1 or > 1000) throw new InvalidOperationException("Barcode maxResults must be between 1 and 1000.");
        var dedupRadius = node.GetDouble("dedupRadiusPx", 8);
        if (!double.IsFinite(dedupRadius) || dedupRadius is < 0 or > 512)
            throw new InvalidOperationException("Barcode dedupRadiusPx must be between 0 and 512 pixels.");
        var tileSearch = node.GetString("tileSearch", "auto").Trim().ToLowerInvariant();
        if (tileSearch is not ("auto" or "off"))
            throw new InvalidOperationException("Barcode tileSearch must be auto or off.");
        var preprocess = node.GetString("preprocess", "auto").Trim().ToLowerInvariant();
        if (preprocess is not ("auto" or "none" or "otsu" or "adaptive"))
            throw new InvalidOperationException("Barcode preprocess must be auto, none, otsu, or adaptive.");
        var adaptiveBlockSize = node.GetInt("adaptiveBlockSize", 31);
        if (adaptiveBlockSize is < 3 or > 101 || adaptiveBlockSize % 2 == 0)
            throw new InvalidOperationException("Barcode adaptiveBlockSize must be an odd number between 3 and 101.");
        var adaptiveConstant = node.GetDouble("adaptiveConstant", 10);
        if (!double.IsFinite(adaptiveConstant) || adaptiveConstant is < -100 or > 100)
            throw new InvalidOperationException("Barcode adaptiveConstant must be between -100 and 100.");
        var formats = mode switch
        {
            "qr" => [BarcodeFormat.QR_CODE],
            "1d" => OneDimensionalFormats,
            "2d" => TwoDimensionalFormats,
            "all" => [.. OneDimensionalFormats, .. TwoDimensionalFormats],
            _ => throw new InvalidOperationException($"Unsupported barcode mode '{mode}'.")
        };

        var roi = node.GetRoi();
        using var scanImage = ApplyRoi(gray, roi, cancellationToken);
        var variants = BuildVariants(scanImage, preprocess, adaptiveBlockSize, adaptiveConstant);
        var resultsFound = new List<BarcodeCandidate>();
        var rawCount = 0;
        var attempts = 0;
        var tileAttempts = 0;
        var recoveryTiles = new List<OpenCvSharp.Rect>();
        var engineName = node.GetString("engine", "auto").Trim().ToLowerInvariant();
        if (engineName is not ("auto" or "zxingcpp" or "zxingnet"))
            throw new InvalidOperationException("Barcode engine must be auto, zxingcpp, or zxingnet.");
        var usedBackend = "zxing";
        try
        {
            // Primary path: one zxing-cpp call handles downscale, rotation and polarity retries
            // internally, so no host-side variant loop is needed. Measured on the bundled samples:
            // 3.5 ms median versus 321 ms for the managed multi-pass chain.
            if (engineName is "auto" or "zxingcpp")
            {
                cancellationToken.ThrowIfCancellationRequested();
                attempts++;
                var projectFormats = formats.Select(format => format.ToString()).ToArray();
                foreach (var barcode in BarcodeCppDecoder.Read(
                             scanImage, projectFormats, tryHarder, multiple, tryInverted, preprocess, tryDenoise))
                    AddCpp(barcode);
                usedBackend = "zxingcpp";
            }

            // Fallback (auto) or explicit legacy path. Kept because host-side adaptive thresholding
            // can beat the native local binarizer on frames with heavy uneven lighting, and because
            // this branch still carries the tiled DataMatrix recovery for pathological layouts.
            if (resultsFound.Count == 0 && (engineName is "auto" or "zxingnet"))
            {
                usedBackend = "zxing";
                // In auto mode the native reader already tried the source frame with rotation,
                // downscale and both polarities. The only thing it cannot do is host-side global or
                // adaptive thresholding, so the fallback spends one extra pass on that instead of
                // replaying the full 6-pass sweep (which cost ~860 ms on a frame where the format
                // filter simply excluded the symbol). Explicit zxingnet keeps the complete chain.
                var fallbackVariants = engineName == "zxingnet"
                    ? variants
                    : variants.Where(variant => variant.Name != "original").Take(1).ToList();
                var fallbackInverted = engineName == "zxingnet" && tryInverted;

                foreach (var variant in fallbackVariants)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    attempts++;
                    AddDecoded(Decode(variant.Image, formats, tryHarder, multiple, cancellationToken), variant.Name, false);
                    if (resultsFound.Count > maxResults || !multiple && resultsFound.Count > 0) break;
                }

                // Search opposite polarity only when it can add value. A first successful
                // normal-polarity read is enough for single-result mode; multi mode still
                // checks inverted pixels because a frame can contain mixed code polarity.
                if (tryInverted && fallbackInverted && (multiple || resultsFound.Count == 0))
                {
                    foreach (var variant in variants)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        using var inverted = new Mat();
                        RecognitionImageAlgorithms.BitwiseNot(variant.Image, inverted);
                        attempts++;
                        AddDecoded(Decode(inverted, formats, tryHarder, multiple, cancellationToken), variant.Name, true);
                        if (resultsFound.Count > maxResults || !multiple && resultsFound.Count > 0) break;
                    }
                }

                // The DataMatrix multi-detector can return zero or only some symbols. Recover
                // on overlapping 2D tiles even after partial success, keeping every enabled
                // preprocessing/polarity pass and mapping tile coordinates back to the source.
                //
                // Do NOT narrow this to "stop once a DataMatrix was found": a 3x3 grid where the
                // whole-frame pass returns 2 symbols looks successful and would silently drop the
                // other 7 (BarcodeRecoveryTests pins that case). Partial success is indistinguishable
                // from complete success without knowing the true count, so the managed chain always
                // pays for the tile sweep — which is exactly why the native backend is the default
                // path and returns every symbol in one pass without tiling.
                //
                // In auto mode the native reader has already reported "nothing here", so the sweep
                // only burns ~800 ms re-searching what the stronger multi-symbol detector missed.
                // Keep it for the explicitly requested managed backend.
                var effectiveTileSearch = engineName == "zxingnet" ? tileSearch : "off";
                if (multiple && effectiveTileSearch == "auto" && formats.Any(TwoDimensionalFormats.Contains)
                    && (resultsFound.Count == 0 || formats.Contains(BarcodeFormat.DATA_MATRIX)))
                {
                    var recoveryFormats = resultsFound.Count == 0 ? formats : new[] { BarcodeFormat.DATA_MATRIX };
                    foreach (var tile in BuildRecoveryTiles(variants[0].Image.Width, variants[0].Image.Height))
                    {
                        if (resultsFound.Count > maxResults) break;
                        foreach (var variant in variants)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            using var view = new Mat(variant.Image, tile);
                            tileAttempts++;
                            AddDecoded(Decode(view, recoveryFormats, tryHarder, false, cancellationToken), variant.Name, false, tile.X, tile.Y);
                            if (resultsFound.Count > maxResults) break;
                            if (!tryInverted) continue;
                            using var inverted = new Mat();
                            RecognitionImageAlgorithms.BitwiseNot(view, inverted);
                            tileAttempts++;
                            AddDecoded(Decode(inverted, recoveryFormats, tryHarder, false, cancellationToken), variant.Name, true, tile.X, tile.Y);
                            if (resultsFound.Count > maxResults) break;
                        }
                        if (resultsFound.Count > maxResults) break;
                    }
                }
            }
        }
        finally
        {
            foreach (var variant in variants) variant.Image.Dispose();
        }

        var truncated = resultsFound.Count > maxResults;
        // Located symbols sort top-to-bottom/left-to-right; unlocated ones go last and are marked
        // ambiguous because content-only merging cannot distinguish two physical symbols.
        var orderedFound = resultsFound
            .OrderBy(candidate => candidate.HasGeometry ? 0 : 1)
            .ThenBy(candidate => candidate.HasGeometry ? candidate.CenterY : double.MaxValue)
            .ThenBy(candidate => candidate.HasGeometry ? candidate.CenterX : double.MaxValue)
            .ThenBy(candidate => candidate.Result.Text, StringComparer.Ordinal)
            .ThenBy(candidate => candidate.Result.Format, StringComparer.Ordinal)
            .ToArray();
        var unlocatedCount = orderedFound.Count(candidate => !candidate.HasGeometry);
        var locationAmbiguous = unlocatedCount > 0;
        var results = orderedFound.Take(maxResults).Select(candidate => candidate.Result).ToArray();
        var json = JsonSerializer.Serialize(results);
        var outputs = new Dictionary<string, VisionValue>
        {
            ["found"] = VisionValue.Boolean(results.Length > 0),
            ["count"] = VisionValue.Integer(results.Length),
            ["unlocatedCount"] = VisionValue.Integer(unlocatedCount),
            ["locationAmbiguous"] = VisionValue.Boolean(locationAmbiguous),
            ["results"] = VisionValue.String(json)
        };
        // Always expose the first result: with multiple=true the optional
        // text/format ports previously vanished, breaking downstream text.match.
        if (results.Length >= 1)
        {
            outputs["text"] = VisionValue.String(results[0].Text);
            outputs["format"] = VisionValue.String(results[0].Format);
        }
        var overlays = results.Take(30).SelectMany((result, index) => result.Points.Take(8).Select((point, pointIndex) =>
            new VisionOverlay($"barcode-{index}-point-{pointIndex}", VisionOverlayType.Point,
                X: point.X, Y: point.Y, Label: pointIndex == 0 ? $"{result.Format}: {result.Text}" : null,
                Stroke: "#13c2c2", StrokeWidth: 3))).ToArray();
        timer.Stop();
        var barcodeDiag = CoordinateValidation.Diagnostics(Type,
            ("mode", mode), ("engine", engineName), ("backend", usedBackend),
            ("count", results.Length), ("rawCount", rawCount), ("truncated", truncated),
            ("unlocatedCount", unlocatedCount), ("locationAmbiguous", locationAmbiguous),
            ("tryHarder", tryHarder), ("multiple", multiple), ("attempts", attempts),
            ("tileAttempts", tileAttempts), ("elapsedMs", timer.Elapsed.TotalMilliseconds));
        outputs["diagnostics"] = VisionValue.String(barcodeDiag);
        return ValueTask.FromResult(new NodeExecutorResult(outputs, new Dictionary<string, object?>
        {
            ["diagnostics"] = barcodeDiag,
            ["mode"] = mode,
            ["tryHarder"] = tryHarder,
            ["multiple"] = multiple,
            ["tryInverted"] = tryInverted,
            ["preprocess"] = preprocess,
            ["roiApplied"] = roi is not null,
            ["attempts"] = attempts,
            ["count"] = results.Length,
            ["rawCount"] = rawCount,
            ["duplicatesMerged"] = rawCount - resultsFound.Count,
            ["dedupRadiusPx"] = dedupRadius,
            ["tileSearch"] = tileSearch,
            ["tileAttempts"] = tileAttempts,
            ["truncated"] = truncated,
            ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
            ["winningPass"] = results.FirstOrDefault()?.Preprocessing,
            ["inverted"] = results.FirstOrDefault()?.Inverted,
            ["recognitionBackend"] = usedBackend,
            ["algorithmBackend"] = usedBackend
        }, overlays));

        void TryAdd(string text, string format, BarcodePoint[] points, string variant, bool inverted, string symbology = "")
        {
            rawCount++;
            // Deduplicate by position, never by content alone: two physical symbols that carry
            // the same payload (duplicate labels, repeated DPM marks) must still be counted
            // twice, while the same symbol re-read from another preprocessing variant, from
            // inverted pixels or by the native backend lands within a few pixels of the first hit.
            if (points.Length > 0)
            {
                var centerX = points.Average(p => p.X);
                var centerY = points.Average(p => p.Y);
                var duplicate = resultsFound.Any(existing =>
                    existing.Result.Format == format
                    && existing.Result.Text == text
                    && (!existing.HasGeometry
                        || MeasurementMath.Hypot(existing.CenterX - centerX, existing.CenterY - centerY) <= dedupRadius));
                if (!duplicate)
                    resultsFound.Add(new BarcodeCandidate(new BarcodeResult(text, format, points, variant, inverted, symbology), centerX, centerY, true));
            }
            else if (!resultsFound.Any(existing => existing.Result.Format == format && existing.Result.Text == text))
            {
                // A decoder without result points cannot be located; fall back to content so
                // repeated variant passes do not inflate the count.
                resultsFound.Add(new BarcodeCandidate(new BarcodeResult(text, format, [], variant, inverted, symbology), double.NaN, double.NaN, false));
            }
        }

        void AddDecoded(IEnumerable<ZXing.Result> decoded, string variant, bool inverted, int offsetX = 0, int offsetY = 0)
        {
            foreach (var result in decoded)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!formats.Contains(result.BarcodeFormat)) continue;
                var points = result.ResultPoints?.Select(p => new BarcodePoint(p.X + offsetX, p.Y + offsetY)).ToArray() ?? [];
                TryAdd(result.Text, result.BarcodeFormat.ToString(), points, variant, inverted);
                if (resultsFound.Count > maxResults) return;
            }
        }

        void AddCpp(BarcodeCppDecoder.CppBarcode barcode)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var points = barcode.Points.Select(point => new BarcodePoint(point.X, point.Y)).ToArray();
            TryAdd(barcode.Text, barcode.Format, points, "zxingcpp", barcode.Inverted, barcode.SymbologyIdentifier);
        }
    }

    private static IEnumerable<ZXing.Result> Decode(Mat image, BarcodeFormat[] formats, bool tryHarder, bool multiple, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        image.GetArray(out byte[] pixels);
        var luminance = new RGBLuminanceSource(pixels, image.Width, image.Height, RGBLuminanceSource.BitmapFormat.Gray8);
        var reader = new BarcodeReaderGeneric { AutoRotate = true };
        reader.Options.PossibleFormats = formats.ToList();
        reader.Options.TryHarder = tryHarder;
        var decoded = multiple ? reader.DecodeMultiple(luminance) : Wrap(reader.Decode(luminance));
        token.ThrowIfCancellationRequested();
        return decoded ?? System.Array.Empty<ZXing.Result>();
    }

    private static List<(string Name, Mat Image)> BuildVariants(Mat source, string preprocess, int adaptiveBlockSize, double adaptiveConstant)
    {
        var variants = new List<(string Name, Mat Image)>();
        try
        {
            if (preprocess is "auto" or "none") variants.Add(("original", source.Clone()));
            if (preprocess is "auto" or "otsu")
            {
                var otsu = new Mat();
                try { RecognitionImageAlgorithms.ThresholdOtsu(source, otsu); variants.Add(("otsu", otsu)); }
                catch { otsu.Dispose(); throw; }
            }
            if (preprocess is "auto" or "adaptive")
            {
                // OpenCV requires the local window to fit the image. Shrink it for small
                // symbols while retaining an odd window size of at least three pixels.
                var largestOdd = Math.Min(source.Width, source.Height);
                if (largestOdd % 2 == 0) largestOdd--;
                var blockSize = Math.Min(adaptiveBlockSize, largestOdd);
                if (blockSize >= 3)
                {
                    var adaptive = new Mat();
                    try
                    {
                        RecognitionImageAlgorithms.AdaptiveThreshold(source, adaptive, 255, AdaptiveThresholdTypes.MeanC,
                            ThresholdTypes.Binary, blockSize, adaptiveConstant);
                        variants.Add(("adaptive", adaptive));
                    }
                    catch { adaptive.Dispose(); throw; }
                }
            }
            if (variants.Count == 0) throw new InvalidOperationException("Barcode preprocessing could not produce a usable image; image dimensions must be at least 3x3 for adaptive thresholding.");
            return variants;
        }
        catch { foreach (var variant in variants) variant.Image.Dispose(); throw; }
    }

    /// <summary>
    /// Strip tiles retain support for large symbols. Two levels of overlapping 2D tiles
    /// separate code arrays in both axes; centre offsets keep symbols crossing a split
    /// inside a tile. Exact quadrants avoid distracting partial neighbours in regular
    /// trays. The search is bounded to at most 4 + 4 + 9 + 81 distinct regions.
    /// </summary>
    private static IEnumerable<OpenCvSharp.Rect> BuildRecoveryTiles(int width, int height)
    {
        var seen = new HashSet<OpenCvSharp.Rect>();
        var pending = new Queue<(OpenCvSharp.Rect Region, int Depth)>();
        pending.Enqueue((new OpenCvSharp.Rect(0, 0, width, height), 0));
        var stripWidth = Math.Max(1, (int)Math.Ceiling(width * 0.6));
        var stripHeight = Math.Max(1, (int)Math.Ceiling(height * 0.6));
        foreach (var strip in new[]
        {
            new OpenCvSharp.Rect(0, 0, stripWidth, height),
            new OpenCvSharp.Rect(width - stripWidth, 0, stripWidth, height),
            new OpenCvSharp.Rect(0, 0, width, stripHeight),
            new OpenCvSharp.Rect(0, height - stripHeight, width, stripHeight)
        })
        {
            if (strip.Width >= 16 && strip.Height >= 16 && seen.Add(strip)) yield return strip;
        }

        var splitX = width / 2;
        var splitY = height / 2;
        foreach (var y in new[] { 0, splitY })
        foreach (var x in new[] { 0, splitX })
        {
            var quadrant = new OpenCvSharp.Rect(x, y, x == 0 ? splitX : width - splitX, y == 0 ? splitY : height - splitY);
            if (quadrant.Width >= 16 && quadrant.Height >= 16 && seen.Add(quadrant)) yield return quadrant;
        }

        while (pending.TryDequeue(out var current))
        {
            var tileWidth = Math.Max(1, (int)Math.Ceiling(current.Region.Width * 0.6));
            var tileHeight = Math.Max(1, (int)Math.Ceiling(current.Region.Height * 0.6));
            if (tileWidth < 16 || tileHeight < 16) continue;
            var maxX = current.Region.Width - tileWidth;
            var maxY = current.Region.Height - tileHeight;
            foreach (var y in new[] { 0, maxY / 2, maxY }.Distinct())
            foreach (var x in new[] { 0, maxX / 2, maxX }.Distinct())
            {
                var tile = new OpenCvSharp.Rect(current.Region.X + x, current.Region.Y + y, tileWidth, tileHeight);
                if (!seen.Add(tile)) continue;
                yield return tile;
                if (current.Depth == 0) pending.Enqueue((tile, 1));
            }
        }
    }

    private static Mat ApplyRoi(Mat source, VisionRoi? roi, CancellationToken token)
    {
        if (roi is null) return source.Clone();
        roi.ValidateForMeasurement(token);
        using var mask = roi.BuildMask(source.Size(), token);
        if (RecognitionImageAlgorithms.CountNonZero(mask) == 0)
            throw new InvalidOperationException("Barcode ROI does not overlap the input image.");
        var result = new Mat(source.Size(), source.Type(), Scalar.All(255));
        try { source.CopyTo(result, mask); return result; }
        catch { result.Dispose(); throw; }
    }

    private static ZXing.Result[]? Wrap(ZXing.Result? result) => result is null ? null : [result];
    private sealed record BarcodePoint(
        [property: System.Text.Json.Serialization.JsonPropertyName("x")] double X,
        [property: System.Text.Json.Serialization.JsonPropertyName("y")] double Y);
    private sealed record BarcodeResult(string Text, string Format, BarcodePoint[] Points, string Preprocessing, bool Inverted,
        string Symbology = "");
    private sealed record BarcodeCandidate(BarcodeResult Result, double CenterX, double CenterY, bool HasGeometry);
}

/// <summary>
/// Runs Tesseract 5 against the configured tessdata language model with OCRMax-style
/// controls: page-segmentation/engine modes, character whitelist, DPI hint, upscale and
/// binarization preprocessing, optional rectangular ROI, per-word boxes/confidences and
/// a minimum-confidence filter. Invalid configuration fails deterministically.
/// </summary>
public sealed class OcrNode : IVisionNodeExecutor
{
    public string Type => "recognition.ocr";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var source = context.RequireImage("image").Mat;
        var packagePath = node.GetString("packagePath", string.Empty).Trim();
        var dataPath = node.GetString("dataPath", string.Empty).Trim();
        var language = node.GetString("language", "eng").Trim();
        if (packagePath.Length > 0)
        {
            var resolved = VisionStudio.Engine.ExternalTrain.ExternalTrainPackage.ResolveRuntimePaths(packagePath);
            if (resolved.DataPath is null)
                throw new InvalidOperationException("recognition.ocr packagePath must point to an OCR external-train package.");
            dataPath = resolved.DataPath;
            var manifest = VisionStudio.Engine.ExternalTrain.ExternalTrainPackage.ReadManifest(packagePath);
            if (manifest.Languages is { Count: > 0 } && (language.Length == 0 || language == "eng"))
                language = string.Join('+', manifest.Languages);
        }
        if (dataPath.Length == 0)
            throw new InvalidOperationException("OCR requires dataPath to a directory containing Tesseract .traineddata language files.");
        if (language.Length == 0 || language.StartsWith('+') || language.EndsWith('+') || language.Contains("++", StringComparison.Ordinal))
            throw new InvalidOperationException("OCR requires a non-empty language code (for example 'eng' or 'eng+chi_sim').");
        var languageCodes = language.Split('+', StringSplitOptions.None);
        if (languageCodes.Any(code => code.Length == 0 || code.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch != '_')))
            throw new InvalidOperationException("OCR language must contain valid language codes separated by single '+' characters (for example 'eng+chi_sim').");
        var psmName = node.GetString("psm", "auto").Trim().ToLowerInvariant();
        if (psmName is not ("auto" or "autoosd" or "singleblock" or "singleline" or "singleword" or "singlechar" or "sparsetext"))
            throw new InvalidOperationException($"Unsupported OCR psm '{psmName}'. Supported: auto, autoOsd, singleBlock, singleLine, singleWord, singleChar, sparseText.");
        var oemName = node.GetString("oem", "default").Trim().ToLowerInvariant();
        if (oemName is not ("default" or "lstm" or "legacy" or "combined"))
            throw new InvalidOperationException($"Unsupported OCR oem '{oemName}'. Supported: default, lstm, legacy, combined.");
        var whitelist = OcrTextParsing.ValidateWhitelist(node.GetString("whitelist", string.Empty));
        var blacklist = OcrTextParsing.ValidateBlacklist(node.GetString("blacklist", string.Empty));
        OcrTextParsing.EnsureNoWhitelistBlacklistConflict(whitelist, blacklist);
        var dpi = node.GetInt("dpi", 0);
        if (dpi is not 0 && dpi is < 70 or > 1200) throw new InvalidOperationException("OCR dpi must be 0 (auto) or between 70 and 1200.");
        var scale = node.GetDouble("upscale", 1);
        if (!double.IsFinite(scale) || scale is < 0.5 or > 4) throw new InvalidOperationException("OCR upscale must be between 0.5 and 4.");
        var binarize = node.GetString("binarize", "none").Trim().ToLowerInvariant();
        if (binarize is not ("none" or "otsu" or "adaptive")) throw new InvalidOperationException("OCR binarize must be none, otsu, or adaptive.");
        var invert = node.GetBool("invert", false);
        var preprocessPreset = node.GetString("preprocessPreset", "none").Trim().ToLowerInvariant();
        if (preprocessPreset is not ("none" or "lowcontrast" or "dotmatrix" or "lasermarked"))
            throw new InvalidOperationException("OCR preprocessPreset must be none, lowContrast, dotMatrix, or laserMarked.");
        var claheClipLimit = node.GetDouble("claheClipLimit", 2.5);
        if (!double.IsFinite(claheClipLimit) || claheClipLimit is < 0.5 or > 20)
            throw new InvalidOperationException("OCR claheClipLimit must be between 0.5 and 20.");
        var rotationMode = node.GetString("rotationMode", "none").Trim().ToLowerInvariant();
        if (rotationMode is not ("none" or "auto" or "fixed"))
            throw new InvalidOperationException("OCR rotationMode must be none, auto, or fixed.");
        var rotationAngleDeg = node.GetDouble("rotationAngleDeg", 0);
        if (!double.IsFinite(rotationAngleDeg) || rotationAngleDeg is < -180 or > 180)
            throw new InvalidOperationException("OCR rotationAngleDeg must be between -180 and 180.");
        var arcMode = node.GetString("arcMode", "none").Trim().ToLowerInvariant();
        if (arcMode is not ("none" or "polar"))
            throw new InvalidOperationException("OCR arcMode must be none or polar.");
        var arcCenterX = node.GetDouble("arcCenterX", 0);
        var arcCenterY = node.GetDouble("arcCenterY", 0);
        var arcInnerRadius = node.GetDouble("arcInnerRadius", 20);
        var arcOuterRadius = node.GetDouble("arcOuterRadius", 80);
        var arcStartAngleDeg = node.GetDouble("arcStartAngleDeg", 0);
        var arcEndAngleDeg = node.GetDouble("arcEndAngleDeg", 360);
        if (arcMode == "polar")
        {
            if (!double.IsFinite(arcCenterX) || !double.IsFinite(arcCenterY) ||
                !double.IsFinite(arcStartAngleDeg) || !double.IsFinite(arcEndAngleDeg))
                throw new InvalidOperationException("OCR arc parameters must be finite numbers.");
            if (!double.IsFinite(arcOuterRadius) || arcOuterRadius <= 1)
                throw new InvalidOperationException("OCR arcOuterRadius must be > 1.");
            if (!double.IsFinite(arcInnerRadius) || arcInnerRadius < 0 || arcInnerRadius >= arcOuterRadius)
                throw new InvalidOperationException("OCR arcInnerRadius must be >= 0 and < arcOuterRadius.");
        }
        var separateTouchingChars = node.GetBool("separateTouchingChars", false);
        var touchingKernelSize = node.GetInt("touchingKernelSize", 2);
        if (touchingKernelSize is < 2 or > 7)
            throw new InvalidOperationException("OCR touchingKernelSize must be between 2 and 7.");
        var minConfidence = node.GetDouble("minConfidence", 0);
        if (!double.IsFinite(minConfidence) || minConfidence is < 0 or > 1) throw new InvalidOperationException("OCR minConfidence must be between 0 and 1.");

        var templateVersion = node.GetString("templateVersion", string.Empty).Trim();
        var expectedText = node.GetString("expectedText", string.Empty);
        var expectedLength = node.GetInt("expectedLength", 0);
        if (expectedLength is < 0 or > 256) throw new InvalidOperationException("OCR expectedLength must be between 0 and 256.");
        var expectedPositionsRaw = node.GetString("expectedPositions", string.Empty).Trim();
        var expectedPositions = ParseExpectedPositions(expectedPositionsRaw);
        var allowedCharset = node.GetString("allowedCharset", string.Empty);
        var regexPattern = node.GetString("regexPattern", string.Empty);
        if (regexPattern.Length > 0)
        {
            try { _ = new Regex(regexPattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)); }
            catch (ArgumentException ex) { throw new InvalidOperationException($"OCR regexPattern is invalid: {ex.Message}", ex); }
        }
        var positionalPattern = node.GetString("positionalPattern", string.Empty);
        var uncertainCharThreshold = node.GetDouble("uncertainCharThreshold", 0.75);
        if (!double.IsFinite(uncertainCharThreshold) || uncertainCharThreshold is < 0 or > 1)
            throw new InvalidOperationException("OCR uncertainCharThreshold must be between 0 and 1.");
        var minCharQuality = node.GetDouble("minCharQuality", 0);
        if (!double.IsFinite(minCharQuality) || minCharQuality is < 0 or > 1)
            throw new InvalidOperationException("OCR minCharQuality must be between 0 and 1.");
        var maxPositionDeviationPx = node.GetDouble("maxPositionDeviationPx", 0);
        if (!double.IsFinite(maxPositionDeviationPx) || maxPositionDeviationPx is < 0 or > 1000)
            throw new InvalidOperationException("OCR maxPositionDeviationPx must be between 0 and 1000.");
        var maxSpacingDeviationPx = node.GetDouble("maxSpacingDeviationPx", 0);
        if (!double.IsFinite(maxSpacingDeviationPx) || maxSpacingDeviationPx is < 0 or > 1000)
            throw new InvalidOperationException("OCR maxSpacingDeviationPx must be between 0 and 1000.");
        var reviewConfidenceThreshold = node.GetDouble("reviewConfidenceThreshold", 0.75);
        if (!double.IsFinite(reviewConfidenceThreshold) || reviewConfidenceThreshold is < 0 or > 1)
            throw new InvalidOperationException("OCR reviewConfidenceThreshold must be between 0 and 1.");
        var ngConfidenceThreshold = node.GetDouble("ngConfidenceThreshold", 0);
        if (!double.IsFinite(ngConfidenceThreshold) || ngConfidenceThreshold is < 0 or > 1)
            throw new InvalidOperationException("OCR ngConfidenceThreshold must be between 0 and 1.");

        var resolvedDataPath = Path.GetFullPath(dataPath);
        if (!Directory.Exists(resolvedDataPath))
            throw new InvalidOperationException($"OCR tessdata directory '{resolvedDataPath}' does not exist.");
        foreach (var code in languageCodes)
        {
            var trainedData = Path.Combine(resolvedDataPath, $"{code}.traineddata");
            if (!File.Exists(trainedData))
                throw new InvalidOperationException($"OCR language model '{trainedData}' is missing; configure the required .traineddata file.");
        }

        // Optional rectangular ROI only: cropping other ROI shapes would silently change
        // the text layout, so reject them instead of guessing.
        var offsetX = 0d; var offsetY = 0d;
        Mat? cropped = null;
        var workSource = source;
        var roi = node.GetRoi();
        if (roi is not null)
        {
            if (roi.Type != VisionRoiType.Rectangle || roi.X is null || roi.Y is null || roi.Width is null || roi.Height is null)
                throw new InvalidOperationException("OCR ROI must be a rectangle with X, Y, Width and Height.");
            var x = Math.Clamp((int)Math.Floor(roi.X.Value), 0, Math.Max(0, source.Width - 1));
            var y = Math.Clamp((int)Math.Floor(roi.Y.Value), 0, Math.Max(0, source.Height - 1));
            var width = Math.Clamp((int)Math.Ceiling(roi.Width.Value), 1, source.Width - x);
            var height = Math.Clamp((int)Math.Ceiling(roi.Height.Value), 1, source.Height - y);
            cropped = new Mat(source, new OpenCvSharp.Rect(x, y, width, height)).Clone();
            workSource = cropped; offsetX = x; offsetY = y;
        }

        var warnings = new List<string>();
        var ocrBackend = AlgorithmPackageRegistry.Default.RequireBackend<IOcrRecognitionBackend>(AlgorithmPackageIds.Ocr);
        try
        {
            using var gray = RecognitionImageHelpers.ToGray8(workSource);
            using var processed = Preprocess(
                gray, scale, preprocessPreset, claheClipLimit, binarize, invert,
                rotationMode, rotationAngleDeg,
                arcMode, arcCenterX, arcCenterY, arcInnerRadius, arcOuterRadius, arcStartAngleDeg, arcEndAngleDeg,
                separateTouchingChars, touchingKernelSize);
            Cv2.ImEncode(".png", processed, out var encoded);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var ocrResult = ocrBackend.Recognize(
                    new OcrRecognitionRequest(encoded, processed.Width, processed.Height, scale, offsetX, offsetY,
                        resolvedDataPath, language, psmName, oemName, whitelist, blacklist, dpi),
                    cancellationToken);
                warnings.AddRange(ocrResult.Warnings);
                var allWords = OcrTextParsing.ParseTsvSourceWords(ocrResult.TsvText, scale, offsetX, offsetY);
                var chars = ocrResult.LayoutChars.ToArray();
                if (chars.Length == 0)
                {
                    try { chars = OcrTextParsing.ParseBoxChars(ocrResult.BoxText, scale, offsetX, offsetY, (int)Math.Round(workSource.Height * scale)); }
                    catch (Exception ex)
                    {
                        warnings.Add($"box-characters: {ex.GetType().Name}: {ex.Message}");
                        chars = [];
                    }
                }
                var words = minConfidence > 0 ? allWords.Where(w => w.Confidence >= minConfidence).ToArray() : allWords;
                var filteredChars = minConfidence > 0 ? chars.Where(ch => ch.Confidence >= minConfidence).ToArray() : chars;
                var text = minConfidence > 0 ? string.Join(" ", words.Select(w => w.Text)) : ocrResult.RawText.Trim();
                var found = text.Length > 0;
                var confidence = words.Length > 0
                    ? Math.Clamp(words.Average(w => w.Confidence), 0, 1)
                    : Math.Clamp(double.IsFinite(ocrResult.MeanConfidence) ? ocrResult.MeanConfidence : 0, 0, 1);

                var analysis = OcrTextParsing.AnalyzeChars(
                    filteredChars,
                    text,
                    new OcrTextParsing.OcrValidationOptions(
                        AllowedCharset: allowedCharset,
                        RegexPattern: regexPattern,
                        PositionalPattern: positionalPattern,
                        ExpectedLength: expectedLength,
                        ExpectedText: expectedText,
                        ExpectedPositions: expectedPositions,
                        UncertainCharThreshold: uncertainCharThreshold,
                        MinCharQuality: minCharQuality,
                        MaxPositionDeviationPx: maxPositionDeviationPx,
                        MaxSpacingDeviationPx: maxSpacingDeviationPx));

                var hasPositionViolation = maxPositionDeviationPx > 0 && analysis.MaxPositionDeviationPx > maxPositionDeviationPx;
                var hasMissingChars = analysis.MissingCount > 0;
                var hasConstraintFailure = !analysis.ConstraintPassed;
                var belowNgThreshold = ngConfidenceThreshold > 0 && confidence < ngConfidenceThreshold;
                var belowReviewThreshold = reviewConfidenceThreshold > 0 && confidence < reviewConfidenceThreshold;
                var belowCharQuality = minCharQuality > 0 && analysis.Chars.Length > 0 && analysis.MinCharQualityScore < minCharQuality;
                var hasUncertainChars = analysis.UncertainChars.Length > 0;

                string decision;
                AlgorithmOutcome verdict;
                bool releaseBlocked;
                bool requiresManualReview;
                string reason;
                if (!found)
                {
                    decision = MeasurementResultContract.DecisionNg;
                    verdict = AlgorithmOutcome.Fail;
                    releaseBlocked = true;
                    requiresManualReview = false;
                    reason = minConfidence > 0 ? "all-below-min-confidence" : "empty-result";
                }
                else if (belowNgThreshold || hasMissingChars || hasConstraintFailure || hasPositionViolation)
                {
                    decision = MeasurementResultContract.DecisionNg;
                    verdict = AlgorithmOutcome.Fail;
                    releaseBlocked = true;
                    requiresManualReview = false;
                    reason = hasMissingChars
                        ? "missing-characters"
                        : hasConstraintFailure
                            ? "constraint-violation"
                            : hasPositionViolation
                                ? "position-deviation-exceeded"
                                : "below-ng-confidence";
                }
                else if (belowReviewThreshold || hasUncertainChars || belowCharQuality)
                {
                    decision = MeasurementResultContract.DecisionReview;
                    verdict = AlgorithmOutcome.Uncertain;
                    releaseBlocked = true;
                    requiresManualReview = true;
                    reason = belowReviewThreshold
                        ? "below-review-confidence"
                        : belowCharQuality
                            ? "low-char-quality"
                            : "uncertain-characters";
                }
                else
                {
                    decision = MeasurementResultContract.DecisionOk;
                    verdict = AlgorithmOutcome.Pass;
                    releaseBlocked = false;
                    requiresManualReview = false;
                    reason = "recognized";
                }

                var wordPayload = words.Select(w => new { text = w.Text, confidence = w.Confidence, x = w.X, y = w.Y, width = w.Width, height = w.Height }).ToArray();
                var wordsJson = JsonSerializer.Serialize(wordPayload);
                var charsPayload = analysis.Chars.Select(ch => new
                {
                    index = ch.Index,
                    text = ch.Text,
                    confidence = ch.Confidence,
                    charQualityScore = ch.CharQualityScore,
                    x = ch.X,
                    y = ch.Y,
                    width = ch.Width,
                    height = ch.Height,
                    dx = ch.Dx,
                    dy = ch.Dy,
                    positionDeviationPx = ch.PositionDeviationPx,
                    uncertain = ch.Uncertain,
                    uncertainReasons = ch.UncertainReasons
                }).ToArray();
                var charsJson = JsonSerializer.Serialize(charsPayload);
                var characterResultsPayload = analysis.Chars.Select(ch => new
                {
                    @char = ch.Text,
                    confidence = Math.Round(ch.Confidence, 4),
                    box = new[] { Math.Round(ch.X, 2), Math.Round(ch.Y, 2), Math.Round(ch.Width, 2), Math.Round(ch.Height, 2) },
                    reviewRequired = ch.Uncertain,
                    reasons = ch.UncertainReasons
                }).ToArray();
                var characterResultsJson = JsonSerializer.Serialize(characterResultsPayload);
                var uncertainCharsJson = JsonSerializer.Serialize(analysis.UncertainChars.Select(ch => new
                {
                    index = ch.Index,
                    text = ch.Text,
                    confidence = ch.Confidence,
                    charQualityScore = ch.CharQualityScore,
                    reasons = ch.UncertainReasons
                }).ToArray());
                var missingCharIndicesJson = JsonSerializer.Serialize(analysis.MissingCharIndices);
                var textLines = OcrTextParsing.GroupIntoLines(words)
                    .Select(line => OcrTextLineContract.FromAxisAligned(line.Text, line.Confidence, line.X, line.Y, line.Width, line.Height))
                    .ToArray();
                var linesJson = OcrTextLineContract.Serialize(textLines);
                var ocrDiag = CoordinateValidation.Diagnostics(Type,
                    ("language", language), ("psm", psmName), ("oem", oemName), ("preprocessPreset", preprocessPreset),
                    ("confidence", confidence), ("charQualityScore", analysis.MeanCharQualityScore),
                    ("found", found), ("decision", decision), ("verdict", verdict.ToString()),
                    ("releaseBlocked", releaseBlocked), ("requiresManualReview", requiresManualReview),
                    ("reason", reason), ("minConfidence", minConfidence),
                    ("uncertainCount", analysis.UncertainChars.Length), ("missingCount", analysis.MissingCount),
                    ("constraintPassed", analysis.ConstraintPassed), ("maxPositionDeviationPx", analysis.MaxPositionDeviationPx),
                    ("templateVersion", templateVersion.Length > 0 ? templateVersion : null),
                    ("rawWordCount", allWords.Length), ("filteredCharCount", chars.Length - filteredChars.Length),
                    ("wordCount", words.Length), ("lineCount", textLines.Length), ("charCount", analysis.Chars.Length), ("textLength", text.Length),
                    ("engineReused", ocrResult.EngineReused), ("warningCount", warnings.Count),
                    ("warnings", JsonSerializer.Serialize(warnings)));

                var outputs = new Dictionary<string, VisionValue>
                {
                    ["text"] = VisionValue.String(text),
                    ["found"] = VisionValue.Boolean(found),
                    ["reason"] = VisionValue.String(reason),
                    ["confidence"] = VisionValue.Double(confidence),
                    ["decision"] = VisionValue.String(decision),
                    ["requiresManualReview"] = VisionValue.Boolean(requiresManualReview),
                    ["releaseBlocked"] = VisionValue.Boolean(releaseBlocked),
                    ["charQualityScore"] = VisionValue.Double(analysis.MeanCharQualityScore),
                    ["uncertainChars"] = VisionValue.String(uncertainCharsJson),
                    ["uncertainCount"] = VisionValue.Integer(analysis.UncertainChars.Length),
                    ["missingCharIndices"] = VisionValue.String(missingCharIndicesJson),
                    ["missingCount"] = VisionValue.Integer(analysis.MissingCount),
                    ["constraintPassed"] = VisionValue.Boolean(analysis.ConstraintPassed),
                    ["patternMatched"] = VisionValue.Boolean(analysis.PatternMatched),
                    ["expectedLengthMatched"] = VisionValue.Boolean(analysis.ExpectedLengthMatched),
                    [OcrTextLineContract.CountPort] = VisionValue.Integer(textLines.Length),
                    [OcrTextLineContract.LinesPort] = VisionValue.String(linesJson),
                    ["wordCount"] = VisionValue.Integer(words.Length),
                    ["words"] = VisionValue.String(wordsJson),
                    ["chars"] = VisionValue.String(charsJson),
                    ["characterResults"] = VisionValue.String(characterResultsJson),
                    ["result"] = VisionValue.String(JsonSerializer.Serialize(new
                    {
                        text,
                        found,
                        decision,
                        verdict = verdict.ToString(),
                        releaseBlocked,
                        requiresManualReview,
                        reason,
                        confidence,
                        charQualityScore = analysis.MeanCharQualityScore,
                        minCharQualityScore = analysis.MinCharQualityScore,
                        maxPositionDeviationPx = analysis.MaxPositionDeviationPx,
                        maxSpacingDeviationPx = analysis.MaxSpacingDeviationPx,
                        uncertainCount = analysis.UncertainChars.Length,
                        uncertainChars = analysis.UncertainChars,
                        missingCount = analysis.MissingCount,
                        missingCharIndices = analysis.MissingCharIndices,
                        constraintPassed = analysis.ConstraintPassed,
                        constraintViolations = analysis.ConstraintViolations,
                        patternMatched = analysis.PatternMatched,
                        expectedLengthMatched = analysis.ExpectedLengthMatched,
                        characterResults = characterResultsPayload,
                        templateVersion = templateVersion.Length > 0 ? templateVersion : null,
                        preprocessPreset,
                        rotationMode,
                        arcMode,
                        separateTouchingChars,
                        language,
                        psm = psmName,
                        oem = oemName,
                        wordCount = words.Length,
                        lineCount = textLines.Length,
                        words = wordPayload
                    })),
                    ["diagnostics"] = VisionValue.String(ocrDiag)
                };
                if (templateVersion.Length > 0)
                    outputs["templateVersion"] = VisionValue.String(templateVersion);

                return ValueTask.FromResult(new NodeExecutorResult(
                    outputs,
                    new Dictionary<string, object?>
                    {
                        ["language"] = language,
                        ["psm"] = psmName,
                        ["oem"] = oemName,
                        ["preprocessPreset"] = preprocessPreset,
                        ["confidence"] = confidence,
                        ["charQualityScore"] = analysis.MeanCharQualityScore,
                        ["minCharQualityScore"] = analysis.MinCharQualityScore,
                        ["maxPositionDeviationPx"] = analysis.MaxPositionDeviationPx,
                        ["found"] = found,
                        ["decision"] = decision,
                        ["verdict"] = verdict.ToString(),
                        ["releaseBlocked"] = releaseBlocked,
                        ["requiresManualReview"] = requiresManualReview,
                        ["reason"] = reason,
                        ["characters"] = text.Length,
                        ["wordCount"] = words.Length,
                        ["lineCount"] = textLines.Length,
                        ["charCount"] = analysis.Chars.Length,
                        ["uncertainCount"] = analysis.UncertainChars.Length,
                        ["missingCount"] = analysis.MissingCount,
                        ["constraintPassed"] = analysis.ConstraintPassed,
                        ["templateVersion"] = templateVersion.Length > 0 ? templateVersion : null,
                        ["lowConfidenceWordCount"] = allWords.Length - words.Length,
                        ["blacklist"] = blacklist.Length > 0,
                        ["engineReused"] = ocrResult.EngineReused,
                        ["warnings"] = warnings,
                        ["diagnostics"] = ocrDiag,
                        ["recognitionBackend"] = "tesseract",
                        ["algorithmBackend"] = "tesseract"
                    }));
            }
            finally
            {
                System.Array.Clear(encoded);
            }
        }
        finally
        {
            cropped?.Dispose();
        }
    }

    private static IReadOnlyList<OcrTextParsing.OcrExpectedPosition>? ParseExpectedPositions(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("OCR expectedPositions must be a JSON array of {x, y} objects.");
            var list = new List<OcrTextParsing.OcrExpectedPosition>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("x", out var xProp) || !xProp.TryGetDouble(out var x) || !double.IsFinite(x) ||
                    !item.TryGetProperty("y", out var yProp) || !yProp.TryGetDouble(out var y) || !double.IsFinite(y))
                    throw new InvalidOperationException("Each item in OCR expectedPositions must have finite numeric 'x' and 'y' fields.");
                list.Add(new OcrTextParsing.OcrExpectedPosition(x, y));
            }
            return list;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"OCR expectedPositions is not valid JSON: {ex.Message}", ex);
        }
    }

    internal static Mat Preprocess(Mat gray, double scale, string preprocessPreset, double claheClipLimit, string binarize, bool invert) =>
        Preprocess(gray, scale, preprocessPreset, claheClipLimit, binarize, invert,
            "none", 0, "none", 0, 0, 20, 80, 0, 360, false, 2);

    internal static Mat Preprocess(
        Mat gray,
        double scale,
        string preprocessPreset,
        double claheClipLimit,
        string binarize,
        bool invert,
        string rotationMode,
        double rotationAngleDeg,
        string arcMode,
        double arcCenterX,
        double arcCenterY,
        double arcInnerRadius,
        double arcOuterRadius,
        double arcStartAngleDeg,
        double arcEndAngleDeg,
        bool separateTouchingChars,
        int touchingKernelSize)
    {
        Mat current = gray.Clone();
        try
        {
            if (arcMode == "polar")
            {
                var unwrapped = new Mat();
                RecognitionImageAlgorithms.UnwarpArcText(
                    current, unwrapped, arcCenterX, arcCenterY,
                    arcInnerRadius, arcOuterRadius, arcStartAngleDeg, arcEndAngleDeg);
                current.Dispose(); current = unwrapped;
            }
            if (Math.Abs(scale - 1) > 1e-9)
            {
                var resized = new Mat();
                RecognitionImageAlgorithms.ResizeCubic(current, resized, new Size(Math.Max(1, (int)Math.Round(current.Width * scale)), Math.Max(1, (int)Math.Round(current.Height * scale))));
                current.Dispose(); current = resized;
            }
            if (invert)
            {
                var inverted = new Mat();
                RecognitionImageAlgorithms.BitwiseNot(current, inverted);
                current.Dispose(); current = inverted;
            }
            if (rotationMode == "fixed" && Math.Abs(rotationAngleDeg) > 1e-6)
            {
                var rotated = new Mat();
                RecognitionImageAlgorithms.RotateImage(current, rotated, rotationAngleDeg);
                current.Dispose(); current = rotated;
            }
            else if (rotationMode == "auto")
            {
                var skewAngle = RecognitionImageAlgorithms.EstimateTextSkewAngleDeg(current);
                if (Math.Abs(skewAngle) >= 0.5)
                {
                    var rotated = new Mat();
                    RecognitionImageAlgorithms.RotateImage(current, rotated, skewAngle);
                    current.Dispose(); current = rotated;
                }
            }
            if (preprocessPreset != "none")
            {
                var enhanced = new Mat();
                switch (preprocessPreset)
                {
                    case "lowcontrast":
                        RecognitionImageAlgorithms.ApplyClahe(current, enhanced, claheClipLimit);
                        break;
                    case "dotmatrix":
                        RecognitionImageAlgorithms.ApplyDotMatrixPreprocess(current, enhanced);
                        break;
                    case "lasermarked":
                        RecognitionImageAlgorithms.ApplyLaserMarkedPreprocess(current, enhanced, claheClipLimit);
                        break;
                    default:
                        enhanced.Dispose();
                        throw new InvalidOperationException($"Unsupported OCR preprocessPreset '{preprocessPreset}'.");
                }
                current.Dispose(); current = enhanced;
            }
            if (separateTouchingChars)
            {
                var separated = new Mat();
                RecognitionImageAlgorithms.SeparateTouchingChars(current, separated, touchingKernelSize);
                current.Dispose(); current = separated;
            }
            if (binarize != "none")
            {
                var binary = new Mat();
                if (binarize == "otsu") RecognitionImageAlgorithms.ThresholdOtsu(current, binary);
                else RecognitionImageAlgorithms.AdaptiveThreshold(current, binary, 255, AdaptiveThresholdTypes.GaussianC, ThresholdTypes.Binary, 31, 10);
                current.Dispose(); current = binary;
            }
            return current;
        }
        catch { current.Dispose(); throw; }
    }
}

internal static class RecognitionImageHelpers
{
    /// <summary>灰度/位深归一化内核已迁到算法层 RecognitionImageAlgorithms（节点层只留稳定调用入口）。</summary>
    public static Mat ToGray8(Mat source) => RecognitionImageAlgorithms.ToGray8(source);
}
