using System.Runtime.InteropServices;
using OpenCvSharp;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// zxing-cpp decode backend (native, Apache-2.0). Replaces the ZXing.Net multi-pass scan as the
/// primary path for <c>recognition.barcode</c>.
///
/// Why: ZXing.Net needs the host to build preprocessing variants (original / Otsu / adaptive),
/// retry inverted polarity, and tile the image to recover multiple DataMatrix symbols. On the
/// bundled samples that costs 321 ms median / 2111 ms worst case, while one zxing-cpp call —
/// which performs downscale, rotation and polarity retries internally — returns the same symbols
/// in 3.5 ms median. The old chain is kept as a fallback for frames where the native reader finds
/// nothing (see BarcodeDecodeNode).
///
/// Format names differ between the two libraries ("QR Code" vs "QR_CODE"), so results are mapped
/// back to the ZXing.Net enum names that recipes and downstream scripts already compare against.
/// </summary>
internal static class BarcodeCppDecoder
{
    static BarcodeCppDecoder()
    {
        NativeLibrary.SetDllImportResolver(typeof(ZXingCpp.BarcodeReader).Assembly, static (libraryName, assembly, searchPath) =>
        {
            if (OperatingSystem.IsWindows() && libraryName.Contains("ZXing", StringComparison.OrdinalIgnoreCase))
            {
                var rid = RuntimeInformation.ProcessArchitecture switch
                {
                    Architecture.Arm64 => "win-arm64",
                    Architecture.X86 => "win-x86",
                    _ => "win-x64"
                };
                var candidate = Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native", "ZXing.dll");
                if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out var handle))
                    return handle;
            }
            return IntPtr.Zero;
        });
    }

    internal sealed record CppBarcode(
        string Text,
        string Format,
        (double X, double Y)[] Points,
        bool Inverted,
        string SymbologyIdentifier);

    /// <summary>Project format name (ZXing.Net enum name) to the name zxing-cpp parses.</summary>
    private static readonly Dictionary<string, string> ToCppName = new(StringComparer.Ordinal)
    {
        ["QR_CODE"] = "QRCode",
        ["DATA_MATRIX"] = "DataMatrix",
        ["PDF_417"] = "PDF417",
        ["AZTEC"] = "Aztec",
        ["CODE_128"] = "Code128",
        ["CODE_39"] = "Code39",
        ["CODE_93"] = "Code93",
        ["EAN_8"] = "EAN8",
        ["EAN_13"] = "EAN13",
        ["UPC_A"] = "UPCA",
        ["UPC_E"] = "UPCE",
        ["ITF"] = "ITF",
        ["CODABAR"] = "Codabar"
    };

    /// <summary>zxing-cpp display name back to the ZXing.Net enum name the graph already uses.</summary>
    private static readonly Dictionary<string, string> FromCppName = new(StringComparer.OrdinalIgnoreCase)
    {
        ["QR Code"] = "QR_CODE",
        ["Micro QR Code"] = "QR_CODE",
        ["Data Matrix"] = "DATA_MATRIX",
        ["PDF417"] = "PDF_417",
        ["Aztec"] = "AZTEC",
        ["Code 128"] = "CODE_128",
        ["Code 39"] = "CODE_39",
        ["Code 93"] = "CODE_93",
        ["EAN-8"] = "EAN_8",
        ["EAN-13"] = "EAN_13",
        ["UPC-A"] = "UPC_A",
        ["UPC-E"] = "UPC_E",
        ["ITF"] = "ITF",
        ["Codabar"] = "CODABAR"
    };

    public static bool IsSupported(string projectFormat) => ToCppName.ContainsKey(projectFormat);

    /// <summary>
    /// Decode a contiguous 8-bit grayscale image. Returns an empty list (never throws for a decode
    /// miss) so the caller can fall back to the managed chain.
    /// </summary>
    public static IReadOnlyList<CppBarcode> Read(
        Mat gray, IReadOnlyCollection<string> projectFormats, bool tryHarder, bool multiple, bool tryInvert,
        string preprocess = "auto", bool tryDenoise = false)
    {
        if (gray.Empty() || gray.Depth() != MatType.CV_8U || gray.Channels() != 1) return [];

        var formats = new List<ZXingCpp.BarcodeFormat>();
        foreach (var name in projectFormats)
        {
            if (!ToCppName.TryGetValue(name, out var cppName)) continue;
            if (ZXingCpp.BarcodeFormat.TryParse(cppName, out var format)) formats.Add(format);
        }
        if (formats.Count == 0) return [];

        ZXingCpp.Barcode[] raw;
        try
        {
            var reader = new ZXingCpp.BarcodeReader
            {
                TryHarder = tryHarder,
                TryRotate = true,
                TryInvert = tryInvert,
                TryDownscale = true,
                // Denoise helps DPM/laser-etched marks but costs time on clean prints, so it stays
                // behind its own parameter. The node exposes it as tryDenoise.
                TryDenoise = tryDenoise,
                // The node's preprocess setting used to apply only to the managed fallback, which
                // made it a silent no-op on the default path. Map it onto the native global vs local
                // threshold choice so the parameter means the same thing on both backends.
                Binarizer = preprocess switch
                {
                    "otsu" => ZXingCpp.Binarizer.GlobalHistogram,
                    _ => ZXingCpp.Binarizer.LocalAverage
                },
                Formats = new ZXingCpp.BarcodeFormats(formats)
            };
            var stride = (int)gray.Step();
            var size = checked(stride * gray.Rows);
            raw = reader.Read(gray.Data, size, gray.Width, gray.Height, ZXingCpp.ImageFormat.Lum, stride, 1);
        }
        catch (Exception)
        {
            // A native failure must degrade to the managed path, not fail the inspection.
            return [];
        }

        if (raw.Length == 0) return [];

        var results = new List<CppBarcode>(multiple ? raw.Length : 1);
        foreach (var barcode in raw)
        {
            var text = barcode.Text;
            if (string.IsNullOrEmpty(text)) continue;
            var format = FromCppName.TryGetValue(barcode.Format.ToString(), out var mapped)
                ? mapped
                : barcode.Format.ToString().Replace(' ', '_').ToUpperInvariant();
            results.Add(new CppBarcode(text, format, ParsePosition(barcode.Position.ToString()), barcode.IsInverted,
                barcode.SymbologyIdentifier ?? string.Empty));
            if (!multiple) break;
        }
        return results;
    }

    /// <summary>
    /// zxing-cpp's managed binding exposes the quad only through Position.ToString()
    /// ("144x144 255x144 255x255 144x255"). BarcodeDecodingTests pins that shape so a package
    /// upgrade that changes it fails the build instead of silently dropping overlay geometry.
    /// </summary>
    internal static (double X, double Y)[] ParsePosition(string position)
    {
        if (string.IsNullOrWhiteSpace(position)) return [];
        var parts = position.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var points = new List<(double X, double Y)>(parts.Length);
        foreach (var part in parts)
        {
            var separator = part.IndexOf('x', StringComparison.Ordinal);
            if (separator <= 0 || separator == part.Length - 1) continue;
            if (double.TryParse(part.AsSpan(0, separator), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var x)
                && double.TryParse(part.AsSpan(separator + 1), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var y))
            {
                points.Add((x, y));
            }
        }
        return [.. points];
    }
}
