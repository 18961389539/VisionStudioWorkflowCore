using TesseractOCR;
using TesseractOCR.Enums;
using TesseractPixImage = TesseractOCR.Pix.Image;

namespace VisionStudio.Algorithms.Ocr;

public sealed class OcrAlgorithmPackage : IVisionAlgorithmPackage, IOcrRecognitionBackend
{
    public AlgorithmPackageDescriptor Descriptor { get; } = new(
        Id: AlgorithmPackageIds.Ocr,
        DisplayName: "VisionStudio Tesseract OCR",
        Version: "0.63.0",
        Tier: AlgorithmLicenseTier.Standard,
        RequiresCommercialLicense: false,
        SupportedPlatforms: ["*"],
        Description: "Tesseract 5 OCR engine pool with PSM/OEM modes, whitelist/blacklist and symbol layout extraction.");

    public void RegisterBackends(AlgorithmPackageRegistry registry) =>
        registry.SetBackend<IOcrRecognitionBackend>(AlgorithmPackageIds.Ocr, this);

    public string ProbeNativeRuntime() => GetVersionString();

    public string GetVersionString() =>
        typeof(TesseractOCR.Engine).Assembly.GetName().Version?.ToString() ?? "unknown";

    public OcrRecognitionResult Recognize(OcrRecognitionRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var psm = request.PsmMode.Trim().ToLowerInvariant() switch
        {
            "auto" => PageSegMode.Auto,
            "autoosd" => PageSegMode.AutoOsd,
            "singleblock" => PageSegMode.SingleBlock,
            "singleline" => PageSegMode.SingleLine,
            "singleword" => PageSegMode.SingleWord,
            "singlechar" => PageSegMode.SingleChar,
            "sparsetext" => PageSegMode.SparseText,
            _ => throw new InvalidOperationException($"Unsupported OCR psm '{request.PsmMode}'. Supported: auto, autoOsd, singleBlock, singleLine, singleWord, singleChar, sparseText.")
        };

        var oem = request.OemMode.Trim().ToLowerInvariant() switch
        {
            "default" => EngineMode.Default,
            "lstm" => EngineMode.LstmOnly,
            "legacy" => EngineMode.TesseractOnly,
            "combined" => EngineMode.TesseractAndLstm,
            _ => throw new InvalidOperationException($"Unsupported OCR oem '{request.OemMode}'. Supported: default, lstm, legacy, combined.")
        };

        var warnings = new List<string>();
        var engineLease = OcrEnginePool.Rent(request.DataPath, request.Language, oem);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var engine = engineLease.Engine;
            OcrEnginePool.ResetForRequest(engine, request.Whitelist, request.Blacklist, request.Dpi);
            using var image = TesseractPixImage.LoadFromMemory(request.EncodedPngBytes);
            using var page = engine.Process(image, psm);
            cancellationToken.ThrowIfCancellationRequested();

            OcrTextParsing.OcrChar[] layoutChars = [];
            try
            {
                layoutChars = ReadLayoutChars(page, request.Scale, request.OffsetX, request.OffsetY);
            }
            catch (Exception ex)
            {
                warnings.Add($"layout-characters: {ex.GetType().Name}: {ex.Message}");
                layoutChars = [];
            }

            return new OcrRecognitionResult(
                RawText: page.Text,
                TsvText: page.TsvText ?? string.Empty,
                BoxText: page.BoxText ?? string.Empty,
                MeanConfidence: page.MeanConfidence,
                EngineReused: engineLease.Reused,
                LayoutChars: layoutChars,
                Warnings: warnings);
        }
        catch (Exception ex) when (ex is not (InvalidOperationException or OperationCanceledException))
        {
            engineLease.Discard();
            throw new InvalidOperationException($"OCR failed using language '{request.Language}' and tessdata directory '{request.DataPath}': {ex.Message}", ex);
        }
        finally
        {
            engineLease.Dispose();
        }
    }

    private static OcrTextParsing.OcrChar[] ReadLayoutChars(Page page, double scale, double offsetX, double offsetY)
    {
        var chars = new List<OcrTextParsing.OcrChar>();
        foreach (var block in page.Layout)
        foreach (var paragraph in block.Paragraphs)
        foreach (var line in paragraph.TextLines)
        foreach (var word in line.Words)
        foreach (var symbol in word.Symbols)
        {
            var text = symbol.Text;
            if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(text)) continue;
            var box = symbol.BoundingBox;
            if (box is null) continue;
            chars.Add(new OcrTextParsing.OcrChar(
                text,
                box.Value.X1 / scale + offsetX,
                box.Value.Y1 / scale + offsetY,
                box.Value.Width / scale,
                box.Value.Height / scale,
                Math.Clamp(symbol.Confidence / 100d, 0, 1)));
        }
        return chars.ToArray();
    }
}
