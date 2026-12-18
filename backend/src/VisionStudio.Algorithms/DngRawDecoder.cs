using System.Buffers.Binary;
using System.Runtime.InteropServices;
using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>
/// 基础 DNG 解码（image.load RAW 支持，2026-12-18 · 改进建议"工业相机 RAW 解码"）。
///
/// **边界**：只解 DNG（TIFF 容器 + CFA 马赛克）里的"未压缩 / PackBits 条带、8/16 位、单采样"
/// 子集，双线性去马赛克后按项目统一口径（16 位 → 8 位 1/257 线性）输出 8 位 BGR。
/// 不做白平衡 / 伽马 / 镜头校正——那是完整 RAW 管线（LibRaw 级）的活；厂商私有裸流
/// （.raw/.bin）需要宽度/高度/Bayer 顺序等外部参数，不在本解码器里猜。
/// 压缩方式、平铺（tiled）、多采样、JPEG 压缩 DNG 一律带原因码拒绝，不静默出错图。
/// </summary>
public static class DngRawDecoder
{
    public const string SupportedSummary = "DNG (TIFF-CFA) uncompressed/PackBits strips, 8/16-bit, single sample; bilinear demosaic";

    /// <summary>解码 DNG 字节为 8 位 BGR 去马赛克图；失败抛 InvalidOperationException（含 unsupported:* 原因码）。</summary>
    public static Mat DecodeBgr(byte[] bytes, string? bayerPatternHint = null, long maxPixels = 64_000_000)
    {
        if (bytes is null || bytes.Length < 8)
            throw new InvalidOperationException("image.load.dng: file too small to be a TIFF container.");

        var little = bytes[0] switch
        {
            (byte)'I' when bytes[1] == 'I' => true,
            (byte)'M' when bytes[1] == 'M' => false,
            _ => throw new InvalidOperationException("image.load.dng: not a TIFF container (bad byte-order marker).")
        };
        if (ReadU16(bytes, 2, little) != 42)
            throw new InvalidOperationException("image.load.dng: not a TIFF container (magic != 42).");

        var ifdOffset = ReadU32(bytes, 4, little);
        if (ifdOffset + 2 > bytes.Length)
            throw new InvalidOperationException("image.load.dng: first IFD offset is outside the file.");

        ushort bitsPerSample = 0, samplesPerPixel = 1, compression = 1, photometric = 0;
        uint width = 0, height = 0;
        uint[]? stripOffsets = null, stripByteCounts = null;
        byte[]? cfaPattern = null;
        var sawStripOffsets = false;

        var entryCount = ReadU16(bytes, (int)ifdOffset, little);
        var entryStart = (int)ifdOffset + 2;
        for (var index = 0; index < entryCount; index++)
        {
            var entry = entryStart + index * 12;
            if (entry + 12 > bytes.Length)
                throw new InvalidOperationException("image.load.dng: truncated IFD entry table.");
            var tag = ReadU16(bytes, entry, little);
            var type = ReadU16(bytes, entry + 2, little);
            var count = ReadU32(bytes, entry + 4, little);
            switch (tag)
            {
                case 254: // NewSubfileType：主图必须是 0（全分辨率）。预览/缩略图 IFD 不当 RAW 解。
                    if (ReadU32(bytes, entry + 8, little) != 0)
                        throw new InvalidOperationException("image.load.dng.unsupported: not the full-resolution IFD (NewSubfileType != 0).");
                    break;
                case 256: width = ReadScalarU32(bytes, entry, type, count, little); break;
                case 257: height = ReadScalarU32(bytes, entry, type, count, little); break;
                case 258: bitsPerSample = ReadScalarU16(bytes, entry, type, count, little); break;
                case 259: compression = ReadScalarU16(bytes, entry, type, count, little); break;
                case 262: photometric = ReadScalarU16(bytes, entry, type, count, little); break;
                case 273: stripOffsets = ReadU32Array(bytes, entry, type, count, little); sawStripOffsets = true; break;
                case 277: samplesPerPixel = ReadScalarU16(bytes, entry, type, count, little); break;
                case 278: break; // RowsPerStrip：按条带元数据读取，不强制单条带。
                case 279: stripByteCounts = ReadU32Array(bytes, entry, type, count, little); break;
                case 322: case 323: // TileWidth/TileLength
                    throw new InvalidOperationException("image.load.dng.unsupported: tiled TIFF layout; only strip storage is supported.");
                case 33422: // CFARepeatPatternDim
                    break;
                case 33423: // CFAPattern（字节数组，2x2 通道布局）
                    cfaPattern = ReadBytes(bytes, entry, type, count, little);
                    break;
            }
        }

        if (width == 0 || height == 0)
            throw new InvalidOperationException("image.load.dng: missing or zero image dimensions.");
        if ((long)width * height > maxPixels)
            throw new InvalidOperationException(
                $"image.load.pixelBudgetExceeded: DNG is {width}x{height} ({(long)width * height} px) above maxPixels={maxPixels}.");
        if (photometric is not (32803 or 0))
            throw new InvalidOperationException($"image.load.dng.unsupported: photometricInterpretation={photometric}; only CFA (32803) mosaics are supported.");
        if (samplesPerPixel != 1)
            throw new InvalidOperationException($"image.load.dng.unsupported: samplesPerPixel={samplesPerPixel}; only single-sample CFA mosaics are supported.");
        if (bitsPerSample is not (8 or 16))
            throw new InvalidOperationException($"image.load.dng.unsupported: bitsPerSample={bitsPerSample}; only 8/16-bit mosaics are supported.");
        if (compression is not (1 or 32773))
            throw new InvalidOperationException($"image.load.dng.unsupported: compression={compression}; only uncompressed (1) and PackBits (32773) strips are supported.");
        if (!sawStripOffsets || stripOffsets is null || stripByteCounts is null || stripOffsets.Length == 0)
            throw new InvalidOperationException("image.load.dng: missing strip offsets/byte counts.");
        if (stripOffsets.Length != stripByteCounts.Length)
            throw new InvalidOperationException("image.load.dng: strip offset/count arrays disagree.");

        var pattern = ResolvePattern(cfaPattern, bayerPatternHint);
        var bytesPerSample = bitsPerSample == 8 ? 1 : 2;
        var raw = new ushort[(int)((long)width * height)];
        var pixel = 0;
        for (var strip = 0; strip < stripOffsets.Length; strip++)
        {
            var offset = stripOffsets[strip];
            var byteCount = stripByteCounts[strip];
            if (offset + byteCount > bytes.Length)
                throw new InvalidOperationException("image.load.dng: strip extends past end of file (truncated).");
            var decoded = compression == 1
                ? new ReadOnlySpan<byte>(bytes, (int)offset, (int)byteCount)
                : PackBitsDecode(bytes.AsSpan((int)offset, (int)byteCount));
            var samples = decoded.Length / bytesPerSample;
            for (var sample = 0; sample < samples && pixel < raw.Length; sample++, pixel++)
                raw[pixel] = bytesPerSample == 1 ? decoded[sample] : ReadU16FromSpan(decoded, sample * 2, little);
        }
        if (pixel < raw.Length)
            throw new InvalidOperationException($"image.load.dng: only {pixel} of {raw.Length} pixels present in strips (truncated).");

        var bgr = new Mat((int)height, (int)width, MatType.CV_8UC3);
        try
        {
            // 项目统一 16→8 口径：1/257 线性（与 match.feature / image 链路一致），不做隐式归一。
            DemosaicBilinear(raw, (int)width, (int)height, pattern, bgr, bytesPerSample == 2 ? 1.0 / 257.0 : 1.0);
            return bgr;
        }
        catch
        {
            bgr.Dispose();
            throw;
        }
    }

    // ---------------------------------------------------------------- TIFF 小工具

    private static ushort ReadU16(byte[] bytes, int offset, bool little)
    {
        if (offset + 2 > bytes.Length) throw new InvalidOperationException("image.load.dng: truncated TIFF header.");
        return little ? BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset)) : BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset));
    }

    private static uint ReadU32(byte[] bytes, int offset, bool little)
    {
        if (offset + 4 > bytes.Length) throw new InvalidOperationException("image.load.dng: truncated TIFF field.");
        return little ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset)) : BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset));
    }

    private static ushort ReadU16FromSpan(ReadOnlySpan<byte> span, int offset, bool little)
        => little ? BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(offset)) : BinaryPrimitives.ReadUInt16BigEndian(span.Slice(offset));

    private static ushort ReadScalarU16(byte[] bytes, int entry, ushort type, uint count, bool little)
    {
        // SHORT 内联在 value 字段（低 2 字节）；LONG 内联 4 字节。
        return type switch
        {
            3 when count == 1 => ReadU16(bytes, entry + 8, little),
            4 when count == 1 => (ushort)ReadU32(bytes, entry + 8, little),
            _ => throw new InvalidOperationException($"image.load.dng.unsupported: scalar tag type={type} count={count} at IFD entry {entry}.")
        };
    }

    private static uint ReadScalarU32(byte[] bytes, int entry, ushort type, uint count, bool little)
    {
        return type switch
        {
            3 when count == 1 => ReadU16(bytes, entry + 8, little),
            4 when count == 1 => ReadU32(bytes, entry + 8, little),
            _ => throw new InvalidOperationException($"image.load.dng.unsupported: scalar tag type={type} count={count} at IFD entry {entry}.")
        };
    }

    private static uint[] ReadU32Array(byte[] bytes, int entry, ushort type, uint count, bool little)
    {
        if (count == 0) return [];
        var values = new uint[count];
        if (type == 3 && count == 1)
        {
            values[0] = ReadU16(bytes, entry + 8, little);
            return values;
        }
        if (type == 4 && count == 1)
        {
            values[0] = ReadU32(bytes, entry + 8, little);
            return values;
        }
        var elementSize = type == 3 ? 2 : type == 4 ? 4 : 0;
        if (elementSize == 0)
            throw new InvalidOperationException($"image.load.dng.unsupported: array tag type={type} at IFD entry {entry}.");
        var dataOffset = (int)ReadU32(bytes, entry + 8, little);
        if (dataOffset + count * elementSize > bytes.Length)
            throw new InvalidOperationException("image.load.dng: tag array extends past end of file.");
        for (var i = 0; i < count; i++)
            values[i] = type == 3 ? ReadU16(bytes, dataOffset + i * 2, little) : ReadU32(bytes, dataOffset + i * 4, little);
        return values;
    }

    private static byte[]? ReadBytes(byte[] bytes, int entry, ushort type, uint count, bool little)
    {
        if (count == 0 || count > 16) return null;
        if (type != 1) return null;
        if (count <= 4)
        {
            var inline = new byte[count];
            Array.Copy(bytes, entry + 8, inline, 0, (int)count);
            return inline;
        }
        var dataOffset = (int)ReadU32(bytes, entry + 8, little);
        if (dataOffset + count > bytes.Length) return null;
        var result = new byte[count];
        Array.Copy(bytes, dataOffset, result, 0, (int)count);
        return result;
    }

    // ---------------------------------------------------------------- PackBits

    private static byte[] PackBitsDecode(ReadOnlySpan<byte> input)
    {
        var output = new List<byte>(input.Length * 2);
        var index = 0;
        while (index < input.Length)
        {
            var header = (sbyte)input[index++];
            if (header >= 0)
            {
                var literal = header + 1;
                if (index + literal > input.Length)
                    throw new InvalidOperationException("image.load.dng: PackBits literal run exceeds strip.");
                for (var i = 0; i < literal; i++) output.Add(input[index++]);
            }
            else if (header != -128)
            {
                if (index >= input.Length)
                    throw new InvalidOperationException("image.load.dng: PackBits repeat run exceeds strip.");
                var value = input[index++];
                var repeat = 1 - header;
                for (var i = 0; i < repeat; i++) output.Add(value);
            }
        }
        return output.ToArray();
    }

    // ---------------------------------------------------------------- Bayer 去马赛克

    internal enum BayerPattern
    {
        Rggb, Gbrg, Grbg, Bggr
    }

    /// <summary>CFAPattern(33423) 2x2 通道码（0=R,1=G,2=B）→ 排列；缺省/无法识别时按提示或 RGGB。</summary>
    internal static BayerPattern ResolvePattern(byte[]? cfaPattern, string? hint)
    {
        if (cfaPattern is { Length: >= 4 })
        {
            var code = $"{cfaPattern[0]}{cfaPattern[1]}{cfaPattern[2]}{cfaPattern[3]}";
            switch (code)
            {
                case "0112": return BayerPattern.Rggb;
                case "1021": return BayerPattern.Gbrg;
                case "1201": return BayerPattern.Grbg;
                case "2110": return BayerPattern.Bggr;
            }
        }
        return (hint ?? "rggb").Trim().ToLowerInvariant() switch
        {
            "rggb" => BayerPattern.Rggb,
            "gbrg" => BayerPattern.Gbrg,
            "grbg" => BayerPattern.Grbg,
            "bggr" => BayerPattern.Bggr,
            _ => throw new InvalidOperationException("image.load bayerPattern must be rggb, gbrg, grbg or bggr.")
        };
    }

    /// <summary>双线性去马赛克：已知通道直取，缺失通道在同色邻域上平均（2x2 平铺奇偶性决定通道归属）。</summary>
    internal static void DemosaicBilinear(ushort[] raw, int width, int height, BayerPattern pattern, Mat bgr, double scale = 1.0)
    {
        if (width < 2 || height < 2)
            throw new InvalidOperationException("image.load.dng: image smaller than one Bayer tile (2x2).");
        // 直接写 Mat.Data：GetArray/SetArray 在多通道 CV_8UC3 上按元素数校验，会误伤 byte 缓冲。
        var pixels = new byte[height * width * 3];

        // 平铺 2x2 的通道布局：index = (y%2)*2 + (x%2) → 0..3。
        Span<byte> tile = stackalloc byte[4];
        switch (pattern)
        {
            case BayerPattern.Rggb: tile[0] = 0; tile[1] = 1; tile[2] = 1; tile[3] = 2; break;
            case BayerPattern.Gbrg: tile[0] = 1; tile[1] = 0; tile[2] = 2; tile[3] = 1; break;
            case BayerPattern.Grbg: tile[0] = 1; tile[1] = 2; tile[2] = 0; tile[3] = 1; break;
            default: tile[0] = 2; tile[1] = 1; tile[2] = 1; tile[3] = 0; break;
        }

        int At(int x, int y) => raw[Math.Clamp(y, 0, height - 1) * width + Math.Clamp(x, 0, width - 1)];

        for (var y = 0; y < height; y++)
        {
            var row = y * width * 3;
            for (var x = 0; x < width; x++)
            {
                var channel = tile[(y % 2) * 2 + (x % 2)];
                double r, g, b;
                switch (channel)
                {
                    case 0: // R 位：G 取上下左右，B 取四角
                        r = At(x, y);
                        g = (At(x - 1, y) + At(x + 1, y) + At(x, y - 1) + At(x, y + 1)) / 4.0;
                        b = (At(x - 1, y - 1) + At(x + 1, y - 1) + At(x - 1, y + 1) + At(x + 1, y + 1)) / 4.0;
                        break;
                    case 2: // B 位：与 R 对称
                        b = At(x, y);
                        g = (At(x - 1, y) + At(x + 1, y) + At(x, y - 1) + At(x, y + 1)) / 4.0;
                        r = (At(x - 1, y - 1) + At(x + 1, y - 1) + At(x - 1, y + 1) + At(x + 1, y + 1)) / 4.0;
                        break;
                    default: // G 位：R/B 按同行或同列同色邻居平均（2x2 平铺下水平/垂直各一侧）
                        g = At(x, y);
                        if (tile[(y % 2) * 2] == 0) // 同行左侧是 R → R 在水平方向，B 在垂直方向
                        {
                            r = (At(x - 1, y) + At(x + 1, y)) / 2.0;
                            b = (At(x, y - 1) + At(x, y + 1)) / 2.0;
                        }
                        else
                        {
                            b = (At(x - 1, y) + At(x + 1, y)) / 2.0;
                            r = (At(x, y - 1) + At(x, y + 1)) / 2.0;
                        }
                        break;
                }
                // 16 位按 scale（1/257）压到 8 位；8 位原样。
                var offset = row + x * 3;
                pixels[offset] = ToByte(b * scale);
                pixels[offset + 1] = ToByte(g * scale);
                pixels[offset + 2] = ToByte(r * scale);
            }
        }
        Marshal.Copy(pixels, 0, bgr.Data, pixels.Length);
    }

    private static byte ToByte(double value)
        => (byte)Math.Clamp((int)Math.Round(value), 0, 255);
}
