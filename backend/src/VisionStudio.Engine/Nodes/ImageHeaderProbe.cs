using System.Buffers.Binary;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// Reads only the stored image dimensions so image.load can enforce a pixel budget before OpenCV
/// allocates the decoded Mat. Supports the formats accepted by image.load: PNG, JPEG, BMP and TIFF.
/// Returns false for unknown/truncated headers; callers must still re-check the decoded size.
/// </summary>
internal static class ImageHeaderProbe
{
    private const int MaxJpegHeaderBytes = 2 * 1024 * 1024;
    private const int MaxTiffEntries = 4096;

    public static bool TryRead(Stream stream, string extension, out int width, out int height)
    {
        width = 0;
        height = 0;
        try
        {
            stream.Seek(0, SeekOrigin.Begin);
            return extension.ToLowerInvariant() switch
            {
                ".png" => ReadPng(stream, out width, out height),
                ".jpg" or ".jpeg" => ReadJpeg(stream, out width, out height),
                ".bmp" => ReadBmp(stream, out width, out height),
                ".tif" or ".tiff" => ReadTiff(stream, out width, out height),
                _ => false
            };
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or EndOfStreamException)
        {
            width = 0;
            height = 0;
            return false;
        }
    }

    private static bool ReadPng(Stream stream, out int width, out int height)
    {
        width = 0;
        height = 0;
        Span<byte> header = stackalloc byte[24];
        stream.ReadExactly(header);
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (!header[..8].SequenceEqual(signature)) return false;
        width = BinaryPrimitives.ReadInt32BigEndian(header[16..20]);
        height = BinaryPrimitives.ReadInt32BigEndian(header[20..24]);
        return width > 0 && height > 0;
    }

    private static bool ReadBmp(Stream stream, out int width, out int height)
    {
        width = 0;
        height = 0;
        Span<byte> header = stackalloc byte[26];
        stream.ReadExactly(header);
        if (header[0] != (byte)'B' || header[1] != (byte)'M') return false;
        var dibSize = BinaryPrimitives.ReadInt32LittleEndian(header[14..18]);
        if (dibSize == 12)
        {
            // BITMAPCOREHEADER: 16-bit unsigned dimensions.
            width = BinaryPrimitives.ReadUInt16LittleEndian(header[18..20]);
            height = BinaryPrimitives.ReadUInt16LittleEndian(header[20..22]);
        }
        else if (dibSize >= 40)
        {
            // BITMAPINFOHEADER and later: signed 32-bit; a negative height means top-down rows.
            width = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(header[18..22]));
            height = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(header[22..26]));
        }
        else return false;
        return width > 0 && height > 0;
    }

    private static bool ReadJpeg(Stream stream, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (stream.ReadByte() != 0xFF || stream.ReadByte() != 0xD8) return false;
        var consumed = 2;
        var lengthBytes = new byte[2];
        var frame = new byte[5];
        while (consumed < MaxJpegHeaderBytes)
        {
            var marker = stream.ReadByte();
            if (marker < 0) return false;
            if (marker != 0xFF) continue;
            do { marker = stream.ReadByte(); consumed++; } while (marker == 0xFF && consumed < MaxJpegHeaderBytes);
            if (marker < 0) return false;
            consumed++;
            if (marker is 0xD8 or 0xD9 or 0x01 || marker is >= 0xD0 and <= 0xD7) continue;
            Span<byte> lengthSpan = lengthBytes;
            stream.ReadExactly(lengthSpan);
            consumed += 2;
            var length = BinaryPrimitives.ReadUInt16BigEndian(lengthSpan);
            if (length < 2) return false;
            if (IsStartOfFrame((byte)marker))
            {
                Span<byte> frameSpan = frame;
                stream.ReadExactly(frameSpan);
                height = BinaryPrimitives.ReadUInt16BigEndian(frameSpan[1..3]);
                width = BinaryPrimitives.ReadUInt16BigEndian(frameSpan[3..5]);
                return width > 0 && height > 0;
            }
            var skip = length - 2;
            if (consumed + skip >= MaxJpegHeaderBytes) return false;
            stream.Seek(skip, SeekOrigin.Current);
            consumed += skip;
        }
        return false;
    }

    private static bool IsStartOfFrame(byte marker)
        => marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7
            or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF;

    private static bool ReadTiff(Stream stream, out int width, out int height)
    {
        width = 0;
        height = 0;
        Span<byte> header = stackalloc byte[16];
        stream.ReadExactly(header[..8]);
        var littleEndian = header[0] == 0x49 && header[1] == 0x49;
        var bigEndian = header[0] == 0x4D && header[1] == 0x4D;
        if (!littleEndian && !bigEndian) return false;
        var magic = ReadUInt(header[2..4], 2, littleEndian);
        var bigTiff = magic == 43;
        if (magic != 42 && !bigTiff) return false;
        if (bigTiff) stream.ReadExactly(header[8..16]);
        var headerOffset = bigTiff ? 8 : 4;
        var offsetLength = bigTiff ? 8 : 4;
        var countLength = bigTiff ? 8 : 2;
        var entryLength = bigTiff ? 20 : 12;

        var directory = ReadUInt(header[headerOffset..(headerOffset + offsetLength)], offsetLength, littleEndian);
        if (directory == 0 || directory > long.MaxValue) return false;
        stream.Seek((long)directory, SeekOrigin.Begin);
        Span<byte> countBytes = stackalloc byte[8];
        stream.ReadExactly(countBytes[..countLength]);
        var count = ReadUInt(countBytes[..countLength], countLength, littleEndian);
        if (count == 0 || count > MaxTiffEntries) return false;

        var entry = new byte[20];
        for (var index = 0UL; index < count; index++)
        {
            stream.ReadExactly(entry.AsSpan(0, entryLength));
            var tag = ReadUInt(entry[..2], 2, littleEndian);
            if (tag is not (256 or 257)) continue;
            var type = ReadUInt(entry[2..4], 2, littleEndian);
            var valueCount = bigTiff
                ? ReadUInt(entry[4..12], 8, littleEndian)
                : ReadUInt(entry[4..8], 4, littleEndian);
            if (valueCount != 1) continue;
            var valueField = bigTiff ? entry[12..20] : entry[8..12];
            var value = ReadTiffValue(stream, type, valueField, littleEndian, bigTiff);
            if (value is not > 0 or > int.MaxValue) continue;
            if (tag == 256) width = (int)value;
            else height = (int)value;
            if (width > 0 && height > 0) return true;
        }
        return false;
    }

    private static ulong ReadTiffValue(Stream stream, ulong type, ReadOnlySpan<byte> inlineValue, bool littleEndian, bool bigTiff)
    {
        var size = type switch { 3 => 2, 4 or 9 => 4, 16 => 8, _ => 0 };
        if (size == 0) return 0;
        if (size <= inlineValue.Length)
            return ReadUInt(inlineValue[..size], size, littleEndian);
        // A single dimension value is always inline; an out-of-line value is unsupported.
        var offset = ReadUInt(inlineValue, bigTiff ? 8 : 4, littleEndian);
        if (offset > long.MaxValue) return 0;
        var external = new byte[size];
        stream.Seek((long)offset, SeekOrigin.Begin);
        stream.ReadExactly(external);
        return ReadUInt(external, size, littleEndian);
    }

    private static ulong ReadUInt(ReadOnlySpan<byte> bytes, int length, bool littleEndian) => (length, littleEndian) switch
    {
        (2, true) => BinaryPrimitives.ReadUInt16LittleEndian(bytes),
        (2, false) => BinaryPrimitives.ReadUInt16BigEndian(bytes),
        (4, true) => BinaryPrimitives.ReadUInt32LittleEndian(bytes),
        (4, false) => BinaryPrimitives.ReadUInt32BigEndian(bytes),
        (8, true) => BinaryPrimitives.ReadUInt64LittleEndian(bytes),
        _ => BinaryPrimitives.ReadUInt64BigEndian(bytes)
    };
}
