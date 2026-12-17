using System.Buffers.Binary;
using OpenCvSharp;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// EXIF 方向标签读取与像素校正。image.load 的 auto 模式沿用 OpenCV 默认行为
///（color/gray 解码会应用方向，IMREAD_UNCHANGED 忽略方向）；显式的 apply/ignore
/// 统一以忽略方向的标志解码后再由这里按标签旋转/翻转，保证各 colorMode 行为一致。
/// 支持 JPEG APP1 Exif、TIFF IFD0 与 PNG eXIf 块。
/// </summary>
internal static class ImageExifOrientation
{
    private const int MaxJpegScanBytes = 4 * 1024 * 1024;
    private const int MaxPngExifBytes = 1024 * 1024;
    private const int MaxTiffEntries = 4096;

    public static int? Read(byte[] bytes, string extension)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        return Read(stream, extension);
    }

    public static int? Read(Stream stream, string extension)
    {
        try
        {
            if (!stream.CanSeek) return null;
            stream.Seek(0, SeekOrigin.Begin);
            return extension.ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => ReadJpeg(stream),
                ".tif" or ".tiff" => ReadTiff(stream, 0, stream.Length),
                ".png" => ReadPng(stream),
                _ => null
            };
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or EndOfStreamException or NotSupportedException)
        {
            return null;
        }
    }

    public static Mat ApplyOrientation(Mat source, int orientation)
    {
        if (orientation is <= 1 or > 8 || source.Empty()) return source;
        var result = new Mat();
        switch (orientation)
        {
            case 2: Cv2.Flip(source, result, FlipMode.Y); break;
            case 3: Cv2.Rotate(source, result, RotateFlags.Rotate180); break;
            case 4: Cv2.Flip(source, result, FlipMode.X); break;
            case 5: Cv2.Transpose(source, result); break;
            case 6: Cv2.Rotate(source, result, RotateFlags.Rotate90Clockwise); break;
            case 7:
                Cv2.Transpose(source, result);
                using (var transposed = result)
                {
                    result = new Mat();
                    Cv2.Flip(transposed, result, FlipMode.XY);
                }
                break;
            case 8: Cv2.Rotate(source, result, RotateFlags.Rotate90Counterclockwise); break;
        }
        source.Dispose();
        return result;
    }

    private static int? ReadJpeg(Stream stream)
    {
        if (stream.ReadByte() != 0xFF || stream.ReadByte() != 0xD8) return null;
        long consumed = 2;
        Span<byte> lengthBytes = stackalloc byte[2];
        Span<byte> exifHeader = stackalloc byte[6];
        while (consumed < MaxJpegScanBytes && stream.Position < stream.Length)
        {
            var marker = stream.ReadByte();
            consumed++;
            if (marker < 0) return null;
            if (marker != 0xFF) continue;
            do
            {
                marker = stream.ReadByte();
                consumed++;
            } while (marker == 0xFF && consumed < MaxJpegScanBytes);
            if (marker < 0) return null;
            if (marker is 0xD8 or 0x01 || marker is >= 0xD0 and <= 0xD7) continue;
            if (marker is 0xD9 or 0xDA) return null;
            if (stream.Position + 2 > stream.Length) return null;
            stream.ReadExactly(lengthBytes);
            consumed += 2;
            var length = BinaryPrimitives.ReadUInt16BigEndian(lengthBytes);
            if (length < 2) return null;
            var payloadLength = length - 2;
            var payloadStart = stream.Position;
            if (payloadStart + payloadLength > stream.Length) return null;
            if (marker == 0xE1 && payloadLength >= 6)
            {
                stream.ReadExactly(exifHeader);
                if (exifHeader.SequenceEqual("Exif\0\0"u8))
                    return ReadTiff(stream, payloadStart + 6, payloadStart + payloadLength);
                stream.Seek(payloadStart + payloadLength, SeekOrigin.Begin);
            }
            else
            {
                stream.Seek(payloadLength, SeekOrigin.Current);
            }
            consumed += payloadLength;
        }
        return null;
    }

    private static int? ReadPng(Stream stream)
    {
        Span<byte> signature = stackalloc byte[8];
        stream.ReadExactly(signature);
        ReadOnlySpan<byte> expected = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (!signature.SequenceEqual(expected)) return null;
        Span<byte> header = stackalloc byte[8];
        while (stream.Position + 8 <= stream.Length)
        {
            stream.ReadExactly(header);
            var length = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
            if (length > int.MaxValue) return null;
            if (header[4..8].SequenceEqual("eXIf"u8))
            {
                if (length is 0 or > MaxPngExifBytes) return null;
                var data = new byte[(int)length];
                stream.ReadExactly(data);
                var offset = data.Length >= 6 && data[0] == (byte)'E' && data[1] == (byte)'x' && data[2] == (byte)'i'
                    && data[3] == (byte)'f' && data[4] == 0 && data[5] == 0 ? 6 : 0;
                using var memory = new MemoryStream(data, offset, data.Length - offset, writable: false);
                return ReadTiff(memory, 0, memory.Length);
            }
            if (header[4..8].SequenceEqual("IEND"u8)) return null;
            var skip = (long)length + 4;
            if (stream.Position + skip > stream.Length) return null;
            stream.Seek(skip, SeekOrigin.Current);
        }
        return null;
    }

    private static int? ReadTiff(Stream stream, long start, long limit)
    {
        if (limit - start < 8) return null;
        stream.Seek(start, SeekOrigin.Begin);
        Span<byte> header = stackalloc byte[8];
        stream.ReadExactly(header);
        var littleEndian = header[0] == 0x49 && header[1] == 0x49;
        var bigEndian = header[0] == 0x4D && header[1] == 0x4D;
        if (!littleEndian && !bigEndian) return null;
        if (ReadUInt16(header[2..4], littleEndian) != 42) return null;
        var ifdOffset = ReadUInt32(header[4..8], littleEndian);
        if (ifdOffset > limit - start - 2) return null;
        stream.Seek(start + ifdOffset, SeekOrigin.Begin);
        Span<byte> countBytes = stackalloc byte[2];
        stream.ReadExactly(countBytes);
        var count = ReadUInt16(countBytes, littleEndian);
        if (count is 0 or > MaxTiffEntries) return null;
        var entries = new byte[count * 12];
        if (stream.Position + entries.Length > limit) return null;
        stream.ReadExactly(entries);
        for (var index = 0; index < count; index++)
        {
            var entry = entries.AsSpan(index * 12, 12);
            if (ReadUInt16(entry[0..2], littleEndian) != 0x0112) continue;
            var type = ReadUInt16(entry[2..4], littleEndian);
            if (ReadUInt32(entry[4..8], littleEndian) < 1) return null;
            if (type == 3)
            {
                var value = ReadUInt16(entry[8..10], littleEndian);
                return value is >= 1 and <= 8 ? value : null;
            }
            if (type == 4)
            {
                var value = ReadUInt32(entry[8..12], littleEndian);
                return value is >= 1 and <= 8 ? (int)value : null;
            }
            return null;
        }
        return null;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> bytes, bool littleEndian)
        => littleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(bytes) : BinaryPrimitives.ReadUInt16BigEndian(bytes);

    private static uint ReadUInt32(ReadOnlySpan<byte> bytes, bool littleEndian)
        => littleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : BinaryPrimitives.ReadUInt32BigEndian(bytes);
}
