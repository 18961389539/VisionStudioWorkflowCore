using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace VisionStudio.Algorithms.ThreeD;

public sealed record Parsed3DGeometry(PointCloud3D? PointCloud, TriangleMesh3D? Mesh, string Format, int InvalidPointCount = 0);

public static class PointCloudParsers
{
    public static PointCloud3D ParsePointCloud(string contentOrPath, string? format = null)
    {
        var parsed = ParseGeometry(contentOrPath, format);
        if (parsed.PointCloud is { Count: > 0 }) return parsed.PointCloud;
        if (parsed.Mesh is { IsEmpty: false }) return parsed.Mesh.ToVertexPointCloud();
        return PointCloud3D.Empty;
    }

    public static Parsed3DGeometry ParseGeometry(string contentOrPath, string? format = null)
    {
        if (string.IsNullOrWhiteSpace(contentOrPath))
            return new Parsed3DGeometry(PointCloud3D.Empty, null, "empty");

        var trimmed = contentOrPath.Trim();
        byte[]? rawBytes = null;
        string text;
        string? extHint = null;

        if (!trimmed.Contains('\n') && !trimmed.Contains('\r') && trimmed.Length < 512 && File.Exists(trimmed))
        {
            extHint = Path.GetExtension(trimmed).TrimStart('.').ToLowerInvariant();
            rawBytes = File.ReadAllBytes(trimmed);
            text = Encoding.UTF8.GetString(rawBytes);
        }
        else
        {
            text = contentOrPath;
        }

        var fmt = NormalizeFormat(format, extHint, text, rawBytes);
        return fmt switch
        {
            "ply" => rawBytes is not null ? ParsePly(rawBytes) : ParsePly(text),
            "stl" => rawBytes is not null ? ParseStl(rawBytes) : ParseStl(text),
            "obj" => ParseObj(text),
            "csv" => ParseCsvGeometry(text),
            "json" => ParseJson(text),
            _ => ParseCsvGeometry(text)
        };
    }

    private static string NormalizeFormat(string? format, string? extHint, string text, byte[]? rawBytes)
    {
        if (!string.IsNullOrWhiteSpace(format) && !format.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return format.Trim().ToLowerInvariant();

        if (!string.IsNullOrWhiteSpace(extHint) && extHint is "ply" or "stl" or "obj" or "csv" or "txt" or "xyz" or "json")
            return extHint is "txt" or "xyz" ? "csv" : extHint;

        var head = text.AsSpan().TrimStart();
        if (head.StartsWith("ply", StringComparison.OrdinalIgnoreCase)) return "ply";
        if (head.StartsWith("solid", StringComparison.OrdinalIgnoreCase)) return "stl";
        if (rawBytes is { Length: >= 84 } && LooksLikeBinaryStl(rawBytes)) return "stl";
        if (head.StartsWith("{") || head.StartsWith("[")) return "json";
        if (LooksLikeObj(text)) return "obj";
        return "csv";
    }

    private static bool LooksLikeBinaryStl(byte[] bytes)
    {
        if (bytes.Length < 84) return false;
        var triCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(80, 4));
        return 84L + triCount * 50L == bytes.Length;
    }

    private static bool LooksLikeObj(string text)
    {
        using var reader = new StringReader(text);
        string? line;
        var checkedLines = 0;
        while ((line = reader.ReadLine()) is not null && checkedLines < 32)
        {
            var t = line.TrimStart();
            if (t.Length == 0 || t.StartsWith('#')) continue;
            checkedLines++;
            if (t.StartsWith("v ", StringComparison.Ordinal) ||
                t.StartsWith("vn ", StringComparison.Ordinal) ||
                t.StartsWith("vt ", StringComparison.Ordinal) ||
                t.StartsWith("f ", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static Parsed3DGeometry ParsePly(string text)
        => ParsePly(Encoding.UTF8.GetBytes(text));

    public static Parsed3DGeometry ParsePly(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return new Parsed3DGeometry(PointCloud3D.Empty, null, "ply");

        var headerEnd = FindPlyHeaderEnd(bytes, out var bodyOffset);
        if (headerEnd < 0)
            throw new FormatException("Invalid PLY header: missing 'end_header'.");

        var headerText = Encoding.ASCII.GetString(bytes[..headerEnd]);
        var lines = headerText.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0 || !lines[0].Trim().Equals("ply", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("Invalid PLY file: missing 'ply' magic.");

        var format = "ascii";
        var vertexCount = 0;
        var faceCount = 0;
        var currentElement = "";
        var vertexProps = new List<(string Name, string Type)>();

        foreach (var rawLine in lines.Skip(1))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("comment ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("obj_info ", StringComparison.OrdinalIgnoreCase))
                continue;

            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;

            if (parts[0].Equals("format", StringComparison.OrdinalIgnoreCase) && parts.Length >= 2)
            {
                format = parts[1].ToLowerInvariant();
            }
            else if (parts[0].Equals("element", StringComparison.OrdinalIgnoreCase) && parts.Length >= 3)
            {
                currentElement = parts[1].ToLowerInvariant();
                if (currentElement == "vertex") vertexCount = int.Parse(parts[2], CultureInfo.InvariantCulture);
                else if (currentElement == "face") faceCount = int.Parse(parts[2], CultureInfo.InvariantCulture);
            }
            else if (parts[0].Equals("property", StringComparison.OrdinalIgnoreCase) && currentElement == "vertex" && parts.Length >= 3)
            {
                vertexProps.Add((parts[^1].ToLowerInvariant(), parts[1].ToLowerInvariant()));
            }
        }

        var ix = vertexProps.FindIndex(p => p.Name == "x");
        var iy = vertexProps.FindIndex(p => p.Name == "y");
        var iz = vertexProps.FindIndex(p => p.Name == "z");
        if (ix < 0 || iy < 0 || iz < 0)
            throw new FormatException("PLY vertex element must define x, y, z properties.");

        var inx = vertexProps.FindIndex(p => p.Name == "nx");
        var iny = vertexProps.FindIndex(p => p.Name == "ny");
        var inz = vertexProps.FindIndex(p => p.Name == "nz");
        var hasNormals = inx >= 0 && iny >= 0 && inz >= 0;

        var ir = vertexProps.FindIndex(p => p.Name is "red" or "r");
        var ig = vertexProps.FindIndex(p => p.Name is "green" or "g");
        var ib = vertexProps.FindIndex(p => p.Name is "blue" or "b");
        var hasColors = ir >= 0 && ig >= 0 && ib >= 0;

        var vertices = new Vec3d[vertexCount];
        var normals = hasNormals ? new Vec3d[vertexCount] : null;
        var colors = hasColors ? new RgbColor[vertexCount] : null;
        var faces = new List<(int, int, int)>(faceCount);

        if (format == "ascii")
        {
            var body = Encoding.UTF8.GetString(bytes[bodyOffset..]);
            using var reader = new StringReader(body);
            for (var i = 0; i < vertexCount; i++)
            {
                var line = ReadNextNonEmptyLine(reader)
                    ?? throw new FormatException($"PLY ended prematurely at vertex {i}/{vertexCount}.");
                var tokens = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length < vertexProps.Count)
                    throw new FormatException($"PLY vertex {i} has fewer columns than declared.");

                vertices[i] = new Vec3d(
                    double.Parse(tokens[ix], CultureInfo.InvariantCulture),
                    double.Parse(tokens[iy], CultureInfo.InvariantCulture),
                    double.Parse(tokens[iz], CultureInfo.InvariantCulture));
                if (normals is not null)
                {
                    normals[i] = new Vec3d(
                        double.Parse(tokens[inx], CultureInfo.InvariantCulture),
                        double.Parse(tokens[iny], CultureInfo.InvariantCulture),
                        double.Parse(tokens[inz], CultureInfo.InvariantCulture)).Normalized();
                }
                if (colors is not null)
                {
                    colors[i] = new RgbColor(
                        (byte)Math.Clamp(int.Parse(tokens[ir], CultureInfo.InvariantCulture), 0, 255),
                        (byte)Math.Clamp(int.Parse(tokens[ig], CultureInfo.InvariantCulture), 0, 255),
                        (byte)Math.Clamp(int.Parse(tokens[ib], CultureInfo.InvariantCulture), 0, 255));
                }
            }

            for (var f = 0; f < faceCount; f++)
            {
                var line = ReadNextNonEmptyLine(reader);
                if (line is null) break;
                var tokens = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length < 4) continue;
                var count = int.Parse(tokens[0], CultureInfo.InvariantCulture);
                if (count < 3 || tokens.Length < count + 1) continue;
                var v0 = int.Parse(tokens[1], CultureInfo.InvariantCulture);
                for (var k = 1; k + 1 < count; k++)
                {
                    var v1 = int.Parse(tokens[1 + k], CultureInfo.InvariantCulture);
                    var v2 = int.Parse(tokens[2 + k], CultureInfo.InvariantCulture);
                    faces.Add((v0, v1, v2));
                }
            }
        }
        else if (format is "binary_little_endian" or "binary_big_endian")
        {
            var littleEndian = format == "binary_little_endian";
            var offset = bodyOffset;
            var propValues = new double[vertexProps.Count];
            for (var i = 0; i < vertexCount; i++)
            {
                for (var p = 0; p < vertexProps.Count; p++)
                    propValues[p] = ReadPlyScalar(bytes, ref offset, vertexProps[p].Type, littleEndian);

                vertices[i] = new Vec3d(propValues[ix], propValues[iy], propValues[iz]);
                if (normals is not null)
                    normals[i] = new Vec3d(propValues[inx], propValues[iny], propValues[inz]).Normalized();
                if (colors is not null)
                    colors[i] = new RgbColor(
                        (byte)Math.Clamp(propValues[ir], 0, 255),
                        (byte)Math.Clamp(propValues[ig], 0, 255),
                        (byte)Math.Clamp(propValues[ib], 0, 255));
            }

            for (var f = 0; f < faceCount && offset < bytes.Length; f++)
            {
                var count = bytes[offset++];
                if (count < 3) { offset += count * 4; continue; }
                var v0 = (int)ReadPlyScalar(bytes, ref offset, "int", littleEndian);
                var prev = (int)ReadPlyScalar(bytes, ref offset, "int", littleEndian);
                for (var k = 2; k < count; k++)
                {
                    var cur = (int)ReadPlyScalar(bytes, ref offset, "int", littleEndian);
                    faces.Add((v0, prev, cur));
                    prev = cur;
                }
            }
        }
        else
        {
            throw new NotSupportedException($"Unsupported PLY format '{format}'.");
        }

        var cloud = new PointCloud3D(vertices, normals, colors);
        var mesh = faces.Count > 0 ? new TriangleMesh3D(vertices, faces) : null;
        return new Parsed3DGeometry(cloud, mesh, "ply");
    }

    private static int FindPlyHeaderEnd(ReadOnlySpan<byte> bytes, out int bodyOffset)
    {
        ReadOnlySpan<byte> marker = "end_header"u8;
        var idx = bytes.IndexOf(marker);
        if (idx < 0) { bodyOffset = -1; return -1; }
        var after = idx + marker.Length;
        if (after < bytes.Length && bytes[after] == (byte)'\r') after++;
        if (after < bytes.Length && bytes[after] == (byte)'\n') after++;
        bodyOffset = after;
        return idx + marker.Length;
    }

    private static double ReadPlyScalar(ReadOnlySpan<byte> bytes, ref int offset, string type, bool littleEndian)
    {
        switch (type)
        {
            case "char" or "int8":
                return (sbyte)bytes[offset++];
            case "uchar" or "uint8":
                return bytes[offset++];
            case "short" or "int16":
            {
                var v = littleEndian ? BinaryPrimitives.ReadInt16LittleEndian(bytes[offset..]) : BinaryPrimitives.ReadInt16BigEndian(bytes[offset..]);
                offset += 2;
                return v;
            }
            case "ushort" or "uint16":
            {
                var v = littleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]) : BinaryPrimitives.ReadUInt16BigEndian(bytes[offset..]);
                offset += 2;
                return v;
            }
            case "int" or "int32":
            {
                var v = littleEndian ? BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]) : BinaryPrimitives.ReadInt32BigEndian(bytes[offset..]);
                offset += 4;
                return v;
            }
            case "uint" or "uint32":
            {
                var v = littleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]) : BinaryPrimitives.ReadUInt32BigEndian(bytes[offset..]);
                offset += 4;
                return v;
            }
            case "float" or "float32":
            {
                var v = littleEndian ? BinaryPrimitives.ReadSingleLittleEndian(bytes[offset..]) : BinaryPrimitives.ReadSingleBigEndian(bytes[offset..]);
                offset += 4;
                return v;
            }
            case "double" or "float64":
            {
                var v = littleEndian ? BinaryPrimitives.ReadDoubleLittleEndian(bytes[offset..]) : BinaryPrimitives.ReadDoubleBigEndian(bytes[offset..]);
                offset += 8;
                return v;
            }
            default:
                throw new NotSupportedException($"Unsupported PLY property type '{type}'.");
        }
    }

    public static Parsed3DGeometry ParseStl(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return ParseStl(bytes);
    }

    public static Parsed3DGeometry ParseStl(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return new Parsed3DGeometry(PointCloud3D.Empty, null, "stl");

        var textPrefix = Encoding.ASCII.GetString(bytes[..Math.Min(bytes.Length, 256)]).TrimStart();
        if (textPrefix.StartsWith("solid", StringComparison.OrdinalIgnoreCase) &&
            !LooksLikeBinaryStl(bytes.ToArray()))
        {
            var text = Encoding.UTF8.GetString(bytes);
            if (text.Contains("facet normal", StringComparison.OrdinalIgnoreCase))
                return ParseAsciiStl(text);
        }

        if (bytes.Length < 84)
            throw new FormatException("Invalid binary STL: shorter than 84-byte header.");

        var triCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(80, 4));
        var expectedLen = 84L + triCount * 50L;
        if (bytes.Length < expectedLen)
            throw new FormatException($"Invalid binary STL: expected {expectedLen} bytes for {triCount} triangles, got {bytes.Length}.");

        var triangles = new Triangle3D[triCount];
        var offset = 84;
        for (var i = 0; i < triCount; i++)
        {
            var nx = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(offset, 4));
            var ny = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(offset + 4, 4));
            var nz = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(offset + 8, 4));
            var ax = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(offset + 12, 4));
            var ay = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(offset + 16, 4));
            var az = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(offset + 20, 4));
            var bx = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(offset + 24, 4));
            var by = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(offset + 28, 4));
            var bz = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(offset + 32, 4));
            var cx = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(offset + 36, 4));
            var cy = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(offset + 40, 4));
            var cz = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(offset + 44, 4));
            offset += 50;

            triangles[i] = new Triangle3D(
                new Vec3d(ax, ay, az),
                new Vec3d(bx, by, bz),
                new Vec3d(cx, cy, cz),
                new Vec3d(nx, ny, nz));
        }

        var mesh = TriangleMesh3D.FromTriangles(triangles);
        return new Parsed3DGeometry(mesh.ToVertexPointCloud(), mesh, "stl");
    }

    private static Parsed3DGeometry ParseAsciiStl(string text)
    {
        var triangles = new List<Triangle3D>();
        Vec3d? currentNormal = null;
        var verts = new List<Vec3d>(3);

        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var t = line.Trim();
            if (t.StartsWith("facet normal", StringComparison.OrdinalIgnoreCase))
            {
                var p = t.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (p.Length >= 5)
                {
                    currentNormal = new Vec3d(
                        double.Parse(p[2], CultureInfo.InvariantCulture),
                        double.Parse(p[3], CultureInfo.InvariantCulture),
                        double.Parse(p[4], CultureInfo.InvariantCulture));
                }
                verts.Clear();
            }
            else if (t.StartsWith("vertex", StringComparison.OrdinalIgnoreCase))
            {
                var p = t.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (p.Length >= 4)
                {
                    verts.Add(new Vec3d(
                        double.Parse(p[1], CultureInfo.InvariantCulture),
                        double.Parse(p[2], CultureInfo.InvariantCulture),
                        double.Parse(p[3], CultureInfo.InvariantCulture)));
                }
            }
            else if (t.StartsWith("endfacet", StringComparison.OrdinalIgnoreCase))
            {
                if (verts.Count >= 3)
                    triangles.Add(new Triangle3D(verts[0], verts[1], verts[2], currentNormal));
                verts.Clear();
                currentNormal = null;
            }
        }

        var mesh = TriangleMesh3D.FromTriangles(triangles);
        return new Parsed3DGeometry(mesh.ToVertexPointCloud(), mesh, "stl");
    }

    public static Parsed3DGeometry ParseObj(string text)
    {
        var vertices = new List<Vec3d>();
        var faces = new List<(int, int, int)>();

        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var t = line.Trim();
            if (t.Length == 0 || t.StartsWith('#')) continue;
            var parts = t.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;

            if (parts[0] == "v" && parts.Length >= 4)
            {
                vertices.Add(new Vec3d(
                    double.Parse(parts[1], CultureInfo.InvariantCulture),
                    double.Parse(parts[2], CultureInfo.InvariantCulture),
                    double.Parse(parts[3], CultureInfo.InvariantCulture)));
            }
            else if (parts[0] == "f" && parts.Length >= 4)
            {
                var poly = new int[parts.Length - 1];
                for (var i = 1; i < parts.Length; i++)
                {
                    var slash = parts[i].IndexOf('/');
                    var idxStr = slash >= 0 ? parts[i][..slash] : parts[i];
                    var rawIdx = int.Parse(idxStr, CultureInfo.InvariantCulture);
                    poly[i - 1] = rawIdx < 0 ? vertices.Count + rawIdx : rawIdx - 1;
                }
                for (var k = 1; k + 1 < poly.Length; k++)
                    faces.Add((poly[0], poly[k], poly[k + 1]));
            }
        }

        var cloud = new PointCloud3D(vertices);
        var mesh = faces.Count > 0 ? new TriangleMesh3D(vertices, faces) : null;
        return new Parsed3DGeometry(cloud, mesh, "obj");
    }

    public static PointCloud3D ParseCsv(string text, char? delimiter = null)
        => ParseCsvGeometry(text, delimiter).PointCloud ?? PointCloud3D.Empty;

    private static Parsed3DGeometry ParseCsvGeometry(string text, char? delimiter = null)
    {
        var points = new List<Vec3d>();
        var normals = new List<Vec3d>();
        var hasNormals = false;
        var checkedHeader = false;
        var invalidCount = 0;

        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var t = line.Trim();
            if (t.Length == 0 || t.StartsWith('#')) continue;

            var seps = delimiter is { } d ? new[] { d } : new[] { ',', ';', '\t', ' ' };
            var tokens = t.Split(seps, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 3)
            {
                invalidCount++;
                continue;
            }

            if (!checkedHeader)
            {
                checkedHeader = true;
                if (!double.TryParse(tokens[0], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    continue; // header row
            }

            if (double.TryParse(tokens[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) &&
                double.TryParse(tokens[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) &&
                double.TryParse(tokens[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var z) &&
                double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z))
            {
                points.Add(new Vec3d(x, y, z));
                if (tokens.Length >= 6 &&
                    double.TryParse(tokens[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var nx) &&
                    double.TryParse(tokens[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var ny) &&
                    double.TryParse(tokens[5], NumberStyles.Float, CultureInfo.InvariantCulture, out var nz))
                {
                    hasNormals = true;
                    normals.Add(new Vec3d(nx, ny, nz).Normalized());
                }
            }
            else
            {
                invalidCount++;
            }
        }

        var cloud = new PointCloud3D(points, hasNormals && normals.Count == points.Count ? normals : null);
        return new Parsed3DGeometry(cloud, null, "csv", invalidCount);
    }

    public static Parsed3DGeometry ParseJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        JsonElement pointsEl;
        if (root.ValueKind == JsonValueKind.Array)
        {
            pointsEl = root;
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("vertices", out var vertsEl) && root.TryGetProperty("faces", out var facesEl))
            {
                var verts = ParseVecArray(vertsEl);
                var faces = new List<(int, int, int)>();
                foreach (var f in facesEl.EnumerateArray())
                {
                    if (f.GetArrayLength() >= 3)
                        faces.Add((f[0].GetInt32(), f[1].GetInt32(), f[2].GetInt32()));
                }
                var mesh = new TriangleMesh3D(verts, faces);
                return new Parsed3DGeometry(mesh.ToVertexPointCloud(), mesh, "json");
            }
            if (!root.TryGetProperty("points", out pointsEl))
                return new Parsed3DGeometry(PointCloud3D.Empty, null, "json");
        }
        else
        {
            return new Parsed3DGeometry(PointCloud3D.Empty, null, "json");
        }

        var invalidCount = 0;
        var rawPts = ParseVecArray(pointsEl, ref invalidCount);
        Vec3d[]? norms = null;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("normals", out var normsEl))
        {
            var dummy = 0;
            var parsedNorms = ParseVecArray(normsEl, ref dummy);
            if (parsedNorms.Count == rawPts.Count) norms = [.. parsedNorms];
        }

        return new Parsed3DGeometry(new PointCloud3D(rawPts, norms), null, "json", invalidCount);
    }

    private static List<Vec3d> ParseVecArray(JsonElement arrayEl)
    {
        var dummy = 0;
        return ParseVecArray(arrayEl, ref dummy);
    }

    private static List<Vec3d> ParseVecArray(JsonElement arrayEl, ref int invalidCount)
    {
        var list = new List<Vec3d>();
        foreach (var el in arrayEl.EnumerateArray())
        {
            if (el.ValueKind == JsonValueKind.Array && el.GetArrayLength() >= 3)
            {
                var p = new Vec3d(el[0].GetDouble(), el[1].GetDouble(), el[2].GetDouble());
                if (p.IsFinite()) list.Add(p);
                else invalidCount++;
            }
            else if (el.ValueKind == JsonValueKind.Object)
            {
                var x = GetPropDouble(el, "x", "X");
                var y = GetPropDouble(el, "y", "Y");
                var z = GetPropDouble(el, "z", "Z");
                var p = new Vec3d(x, y, z);
                if (p.IsFinite()) list.Add(p);
                else invalidCount++;
            }
            else
            {
                invalidCount++;
            }
        }
        return list;
    }

    private static double GetPropDouble(JsonElement el, string lower, string upper)
    {
        if (el.TryGetProperty(lower, out var v)) return v.GetDouble();
        if (el.TryGetProperty(upper, out v)) return v.GetDouble();
        return 0;
    }

    private static string? ReadNextNonEmptyLine(StringReader reader)
    {
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (!string.IsNullOrWhiteSpace(line)) return line.Trim();
        }
        return null;
    }
}
