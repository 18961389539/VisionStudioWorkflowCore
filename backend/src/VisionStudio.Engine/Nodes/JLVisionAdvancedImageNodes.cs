using System.Text.Json;
using JLVisionLib;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Algorithms;
using OpenCvSharp;

namespace VisionStudio.Engine.Nodes;

internal static class JLVisionDxfOperations
{
    internal static NodeExecutorResult Import(NodeDefinition node, CancellationToken cancellationToken, string nodeType)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = RequirePath(node);
        if (!File.Exists(path)) throw new FileNotFoundException("DXF 文件不存在。", path);
        if (new FileInfo(path).Length > 100 * 1024 * 1024) throw new InvalidOperationException("DXF 文件超过 100 MB。");

        var unit = AdvancedJl.Choice(node, "unit", "unspecified", "unspecified", "px", "mm", "cm", "m", "um", "inch");
        var autoDetectUnit = node.GetBool("autoDetectUnit", false);
        var allowUnitMismatch = node.GetBool("allowUnitMismatch", false);
        var layerFilterRaw = node.GetString("layerFilter", string.Empty).Trim();
        var layerFilter = string.IsNullOrWhiteSpace(layerFilterRaw) || layerFilterRaw == "*"
            ? null
            : layerFilterRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var expandBlocks = node.GetBool("expandBlocks", true);
        var splineSamplesPerSpan = AdvancedJl.Integer(node, "splineSamplesPerSpan", 16, 4, 256);
        var arcStepDeg = AdvancedJl.Number(node, "arcStepDeg", 5, 0.5, 45);
        var chunkSize = AdvancedJl.Integer(node, "chunkSize", 4096, 128, 100000);
        var scale = AdvancedJl.Number(node, "scale", 1, 1e-9, 1e9);
        var flipY = node.GetBool("flipY", false);
        var signY = flipY ? -1d : 1d;
        var offsetX = AdvancedJl.Number(node, "offsetX", 0);
        var offsetY = AdvancedJl.Number(node, "offsetY", 0);

        var parsed = DxfStreamingParser.Parse(
            path,
            layerFilter,
            expandBlocks,
            splineSamplesPerSpan,
            arcStepDeg,
            chunkSize,
            cancellationToken);

        var effectiveUnit = unit;
        if (autoDetectUnit && effectiveUnit == "unspecified" &&
            parsed.DetectedUnit is "mm" or "cm" or "m" or "um" or "inch")
        {
            effectiveUnit = parsed.DetectedUnit;
        }

        if (!allowUnitMismatch && !parsed.IsEmpty &&
            effectiveUnit != "unspecified" &&
            parsed.DetectedUnit is "mm" or "cm" or "m" or "um" or "inch" &&
            !string.Equals(effectiveUnit, parsed.DetectedUnit, StringComparison.OrdinalIgnoreCase) &&
            Math.Abs(scale - 1d) < 1e-9)
        {
            throw new InvalidOperationException(
                $"jlvision.dxf.unitMismatch: DXF $INSUNITS='{parsed.DetectedUnit}' conflicts with declared unit='{effectiveUnit}' at scale=1; set explicit conversion scale or allowUnitMismatch=true to prevent mm/inch mixing.");
        }

        var coordFrame = $"cad:{node.Id}:{effectiveUnit}";
        var contours = new List<VisionContour>(parsed.Entities.Count);
        string status;
        if (parsed.IsEmpty)
        {
            status = "empty-file";
        }
        else
        {
            for (var i = 0; i < parsed.Entities.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var ent = parsed.Entities[i];
                var transformedPts = ent.Points
                    .Select(p => new VisionPoint2D(p.X * scale + offsetX, p.Y * scale * signY + offsetY))
                    .ToArray();
                var built = PortableContourOps.Rebuild(
                    new VisionContour(i, transformedPts, -1, false, 0, 0, 0, default, default)
                    {
                        ContourId = $"{node.Id}:dxf-{i}",
                        SourceId = $"{node.Id}:{ent.EntityType}:{ent.Layer}",
                        CoordinateFrame = coordFrame,
                        Unit = effectiveUnit,
                        PixelOrSubpixel = ContourPrecision.Subpixel
                    },
                    transformedPts,
                    ent.IsClosed,
                    i,
                    cancellationToken);
                contours.Add(built);
            }
            status = $"imported:{contours.Count}";
        }

        var selfIntersectingCount = contours.Count(c => ContourCanonicalizer.FindSelfIntersection(c.Points, c.IsClosed, cancellationToken) is not null);
        var unsupportedJson = JsonSerializer.Serialize(parsed.UnsupportedEntityCounts);
        var importSummary = new
        {
            schemaVersion = 1,
            result = parsed.IsEmpty ? "empty" : "imported",
            nativeStatus = parsed.IsEmpty ? null : status,
            contourCount = contours.Count,
            entityCount = parsed.Entities.Count,
            duplicateEntityCount = parsed.DuplicateEntityCount,
            selfIntersectingCount,
            unsupportedEntities = parsed.UnsupportedEntityCounts,
            fileHash = parsed.FileHash,
            dxfVersion = parsed.DxfVersion,
            detectedUnit = parsed.DetectedUnit,
            unit = effectiveUnit,
            coordinateFrame = coordFrame,
            coordinateOrientation = flipY ? "y-down-flipped" : "cad-native",
            expandBlocks,
            chunksRead = parsed.TotalChunksRead,
            transform = new { x = $"x*{scale}+{offsetX}", y = $"y*{scale}*{signY}+{offsetY}" },
            nativeUnitHeaderUsed = autoDetectUnit && unit == "unspecified" && effectiveUnit != "unspecified"
        };
        var importSummaryJson = JsonSerializer.Serialize(importSummary);
        var diagnostics = CoordinateValidation.Diagnostics(nodeType,
            ("path", path), ("unit", effectiveUnit), ("detectedUnit", parsed.DetectedUnit),
            ("dxfVersion", parsed.DxfVersion), ("fileHash", parsed.FileHash),
            ("count", contours.Count), ("entityCount", parsed.Entities.Count),
            ("duplicateEntityCount", parsed.DuplicateEntityCount),
            ("selfIntersectingCount", selfIntersectingCount),
            ("chunksRead", parsed.TotalChunksRead),
            ("expandBlocks", expandBlocks), ("flipY", flipY),
            ("importChain", $"x'=(x*{scale})+{offsetX}; y'=(y*{scale}*{signY})+{offsetY}"),
            ("coordinateFrame", coordFrame));

        var outputs = new Dictionary<string, VisionValue>
        {
            ["contours"] = VisionValue.Contours(contours),
            ["count"] = VisionValue.Integer(contours.Count),
            ["found"] = VisionValue.Boolean(contours.Count > 0),
            ["path"] = VisionValue.String(path),
            ["status"] = VisionValue.String(status),
            ["unit"] = VisionValue.String(effectiveUnit),
            ["importSummary"] = VisionValue.String(importSummaryJson),
            ["entityCount"] = VisionValue.Integer(parsed.Entities.Count),
            ["unsupportedEntitiesJson"] = VisionValue.String(unsupportedJson),
            ["duplicateEntityCount"] = VisionValue.Integer(parsed.DuplicateEntityCount),
            ["selfIntersectingCount"] = VisionValue.Integer(selfIntersectingCount),
            ["fileHash"] = VisionValue.String(parsed.FileHash),
            ["dxfVersion"] = VisionValue.String(parsed.DxfVersion),
            ["detectedUnit"] = VisionValue.String(parsed.DetectedUnit),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        return new NodeExecutorResult(outputs, new Dictionary<string, object?>
        {
            ["algorithmBackend"] = "managed",
            ["diagnostics"] = diagnostics,
            ["importSummary"] = importSummaryJson,
            ["dxfVersion"] = parsed.DxfVersion,
            ["detectedUnit"] = parsed.DetectedUnit,
            ["fileHash"] = parsed.FileHash
        });
    }

    internal static NodeExecutorResult Export(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken, string nodeType)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = RequirePath(node);
        var contours = context.Require<IReadOnlyList<VisionContour>>("contours");
        if (contours.Count == 0) throw new InvalidOperationException("不能导出空轮廓集合。");
        var unit = contours[0].Unit;
        string[] knownUnits = ["px", "mm", "cm", "m", "um", "inch"];
        for (var i = 0; i < contours.Count; i++)
            if (!knownUnits.Contains(contours[i].Unit, StringComparer.Ordinal) || string.IsNullOrWhiteSpace(contours[i].CoordinateFrame))
                throw new InvalidOperationException($"jlvision.dxf.unknownUnit: contour[{i}] unit='{contours[i].Unit}' frame='{contours[i].CoordinateFrame}'; export requires px, mm, cm, m, um or inch and a coordinate frame on every contour.");
        if (contours.Any(c => c.Unit != unit || c.CoordinateFrame != contours[0].CoordinateFrame))
            throw new InvalidOperationException("jlvision.dxf.mixedUnits: export requires identical units and coordinate frames on every contour; convert coordinates before export.");

        var exportMode = AdvancedJl.Choice(node, "exportMode", "geometryOnly", "geometryOnly", "geometryWithMeasurementAnnotations");
        var exportUnitParam = AdvancedJl.Choice(node, "exportUnit", "source", "source", "px", "mm", "cm", "m", "um", "inch");
        var effectiveExportUnit = exportUnitParam == "source" ? unit : exportUnitParam;
        var dxfVersion = AdvancedJl.Choice(node, "dxfVersion", "AC1015", "AC1009", "AC1015", "AC1027");
        var layerPolicy = AdvancedJl.Choice(node, "layerPolicy", "byContourRole", "byContourRole", "byContourId", "single");
        var defaultLayer = SanitizeLayerName(node.GetString("defaultLayer", "CONTOURS"));
        var colorIndex = AdvancedJl.Integer(node, "colorIndex", 7, 1, 255);
        var lineType = AdvancedJl.Choice(node, "lineType", "CONTINUOUS", "CONTINUOUS", "DASHED", "CENTER", "DOT");
        var validateBeforeExport = node.GetBool("validateBeforeExport", true);
        var annotationsJson = node.GetString("annotationsJson", string.Empty).Trim();

        if (validateBeforeExport)
        {
            for (var i = 0; i < contours.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var c = contours[i];
                if (!c.IsValid)
                    throw new InvalidOperationException($"jlvision.dxf.invalidContour: contour[{i}] (contourId='{c.ContourId}') has IsValid=false.");
                if (c.Points.Count < (c.IsClosed ? 3 : 2) || c.Points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y)))
                    throw new InvalidOperationException($"jlvision.dxf.invalidContour: contour[{i}] (contourId='{c.ContourId}') has insufficient or non-finite points.");
                if (c.IsClosed && ContourCanonicalizer.FindSelfIntersection(c.Points, isClosed: true, cancellationToken) is { } pair)
                    throw new InvalidOperationException($"jlvision.dxf.invalidContour: contour[{i}] (contourId='{c.ContourId}') self-intersects at edges ({pair.FirstEdge},{pair.SecondEdge}).");
            }
        }

        var overwrite = node.GetBool("overwrite", false);
        if (!overwrite && File.Exists(path)) throw new IOException("DXF 文件已存在；启用覆盖或更改路径。");

        VisionCircle? fittedCircle = context.TryGetValue("fittedCircle", out var fcVal) ? fcVal.Require<VisionCircle>("fittedCircle") : null;
        VisionLine2D? fittedLine = context.TryGetValue("fittedLine", out var flVal) ? flVal.Require<VisionLine2D>("fittedLine") : null;
        IReadOnlyList<VisionDetection>? detections = context.TryGetValue("detections", out var detVal) ? detVal.Require<IReadOnlyList<VisionDetection>>("detections") : null;

        SaveImageNode.EnsureDirectory(path);
        var temporary = SaveImageNode.CreateTempPath(path);
        int entityCount;
        string fileHash;
        try
        {
            entityCount = WriteDxfFile(
                temporary,
                contours,
                effectiveExportUnit,
                dxfVersion,
                exportMode,
                layerPolicy,
                defaultLayer,
                colorIndex,
                lineType,
                fittedCircle,
                fittedLine,
                detections,
                annotationsJson,
                cancellationToken);
            using (var sha = System.Security.Cryptography.SHA256.Create())
            using (var fs = File.OpenRead(temporary))
                fileHash = Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
            cancellationToken.ThrowIfCancellationRequested();
            SaveImageNode.Commit(temporary, path, overwrite);
        }
        finally { SaveImageNode.TryDelete(temporary); }

        var diagnostics = CoordinateValidation.Diagnostics(nodeType,
            ("path", path), ("unit", effectiveExportUnit), ("sourceUnit", unit), ("count", contours.Count),
            ("entityCount", entityCount), ("fileHash", fileHash), ("dxfVersion", dxfVersion),
            ("exportMode", exportMode), ("layerPolicy", layerPolicy), ("colorIndex", colorIndex), ("lineType", lineType),
            ("writePolicy", "temporary file + atomic replace; preserve original on failure"),
            ("coordinateFrame", contours[0].CoordinateFrame));

        var outputs = new Dictionary<string, VisionValue>
        {
            ["contours"] = VisionValue.Contours(contours),
            ["count"] = VisionValue.Integer(contours.Count),
            ["found"] = VisionValue.Boolean(contours.Count > 0),
            ["path"] = VisionValue.String(path),
            ["status"] = VisionValue.String("written"),
            ["unit"] = VisionValue.String(effectiveExportUnit),
            ["entityCount"] = VisionValue.Integer(entityCount),
            ["fileHash"] = VisionValue.String(fileHash),
            ["dxfVersion"] = VisionValue.String(dxfVersion),
            ["exportMode"] = VisionValue.String(exportMode),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        return new NodeExecutorResult(outputs, new Dictionary<string, object?>
        {
            ["algorithmBackend"] = "managed",
            ["entityCount"] = entityCount,
            ["fileHash"] = fileHash,
            ["dxfVersion"] = dxfVersion,
            ["exportMode"] = exportMode,
            ["diagnostics"] = diagnostics
        });
    }

    private static string SanitizeLayerName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "CONTOURS";
        var cleaned = new string(raw.Trim().Select(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-' ? ch : '_').ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "CONTOURS" : cleaned;
    }

    private static int WriteDxfFile(
        string filePath,
        IReadOnlyList<VisionContour> contours,
        string exportUnit,
        string dxfVersion,
        string exportMode,
        string layerPolicy,
        string defaultLayer,
        int colorIndex,
        string lineType,
        VisionCircle? fittedCircle,
        VisionLine2D? fittedLine,
        IReadOnlyList<VisionDetection>? detections,
        string annotationsJson,
        CancellationToken ct)
    {
        var insUnits = exportUnit switch
        {
            "inch" => 1,
            "mm" => 4,
            "cm" => 5,
            "m" => 6,
            "um" => 13,
            _ => 0
        };

        var layers = new Dictionary<string, (int Color, string LineType)>(StringComparer.OrdinalIgnoreCase);
        string ResolveContourLayer(VisionContour c) => layerPolicy switch
        {
            "single" => defaultLayer,
            "byContourId" => SanitizeLayerName($"CONTOUR_{c.ContourId}"),
            _ => !c.IsClosed ? "OPEN_CONTOUR" : (c.IsHole ? "HOLE_CONTOUR" : "OUTER_CONTOUR")
        };

        int ResolveContourColor(VisionContour c) => layerPolicy switch
        {
            "byContourRole" when c.IsHole => 1, // red for holes
            "byContourRole" when !c.IsClosed => 4, // cyan for open
            _ => colorIndex
        };

        foreach (var c in contours)
            layers.TryAdd(ResolveContourLayer(c), (ResolveContourColor(c), lineType));

        if (exportMode == "geometryWithMeasurementAnnotations")
        {
            layers.TryAdd("ANNOTATIONS", (3, "CONTINUOUS"));
            if (fittedCircle is not null || fittedLine is not null || detections is { Count: > 0 })
                layers.TryAdd("FITTED_GEOMETRY", (5, lineType));
        }

        var sb = new System.Text.StringBuilder(4096);
        void Pair(int code, object value)
        {
            sb.Append(code.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
            sb.Append(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        }

        // HEADER
        Pair(0, "SECTION"); Pair(2, "HEADER");
        Pair(9, "$ACADVER"); Pair(1, dxfVersion);
        Pair(9, "$INSUNITS"); Pair(70, insUnits);
        Pair(0, "ENDSEC");

        // TABLES (LTYPE + LAYER)
        Pair(0, "SECTION"); Pair(2, "TABLES");
        Pair(0, "TABLE"); Pair(2, "LTYPE"); Pair(70, 4);
        foreach (var lt in new[] { "CONTINUOUS", "DASHED", "CENTER", "DOT" })
        {
            Pair(0, "LTYPE"); Pair(2, lt); Pair(70, 0); Pair(3, lt); Pair(72, 65); Pair(73, 0); Pair(40, 0.0);
        }
        Pair(0, "ENDTAB");
        Pair(0, "TABLE"); Pair(2, "LAYER"); Pair(70, layers.Count);
        foreach (var (layerName, style) in layers)
        {
            Pair(0, "LAYER"); Pair(2, layerName); Pair(70, 0); Pair(62, style.Color); Pair(6, style.LineType);
        }
        Pair(0, "ENDTAB");
        Pair(0, "ENDSEC");

        // ENTITIES
        Pair(0, "SECTION"); Pair(2, "ENTITIES");
        var entityCount = 0;

        foreach (var c in contours)
        {
            ct.ThrowIfCancellationRequested();
            var layer = ResolveContourLayer(c);
            var col = ResolveContourColor(c);
            Pair(0, "LWPOLYLINE");
            Pair(8, layer);
            Pair(6, lineType);
            Pair(62, col);
            Pair(90, c.Points.Count);
            Pair(70, c.IsClosed ? 1 : 0);
            foreach (var pt in c.Points)
            {
                Pair(10, pt.X.ToString("G17", System.Globalization.CultureInfo.InvariantCulture));
                Pair(20, pt.Y.ToString("G17", System.Globalization.CultureInfo.InvariantCulture));
            }
            entityCount++;

            if (exportMode == "geometryWithMeasurementAnnotations")
            {
                var cx = c.BoundingBox.X + c.BoundingBox.Width * 0.5d;
                var cy = c.BoundingBox.Y + c.BoundingBox.Height * 0.5d;
                if (!double.IsFinite(cx) || !double.IsFinite(cy)) { cx = c.Points[0].X; cy = c.Points[0].Y; }
                var label = $"ID={c.ContourId};A={c.Area:0.##};P={c.Perimeter:0.##};ORI={c.Orientation}";
                Pair(0, "TEXT");
                Pair(8, "ANNOTATIONS");
                Pair(62, 3);
                Pair(10, cx.ToString("G17", System.Globalization.CultureInfo.InvariantCulture));
                Pair(20, cy.ToString("G17", System.Globalization.CultureInfo.InvariantCulture));
                Pair(40, 2.5);
                Pair(1, label);
                entityCount++;
            }
        }

        if (exportMode == "geometryWithMeasurementAnnotations")
        {
            if (fittedCircle is { } fc)
            {
                Pair(0, "CIRCLE");
                Pair(8, "FITTED_GEOMETRY");
                Pair(6, lineType);
                Pair(62, 5);
                Pair(10, fc.X.ToString("G17", System.Globalization.CultureInfo.InvariantCulture));
                Pair(20, fc.Y.ToString("G17", System.Globalization.CultureInfo.InvariantCulture));
                Pair(40, fc.Radius.ToString("G17", System.Globalization.CultureInfo.InvariantCulture));
                entityCount++;
            }
            if (fittedLine is { } fl)
            {
                Pair(0, "LINE");
                Pair(8, "FITTED_GEOMETRY");
                Pair(6, lineType);
                Pair(62, 5);
                Pair(10, fl.Start.X.ToString("G17", System.Globalization.CultureInfo.InvariantCulture));
                Pair(20, fl.Start.Y.ToString("G17", System.Globalization.CultureInfo.InvariantCulture));
                Pair(11, fl.End.X.ToString("G17", System.Globalization.CultureInfo.InvariantCulture));
                Pair(21, fl.End.Y.ToString("G17", System.Globalization.CultureInfo.InvariantCulture));
                entityCount++;
            }
            if (detections is { Count: > 0 })
            {
                foreach (var det in detections)
                {
                    Pair(0, "TEXT");
                    Pair(8, "ANNOTATIONS");
                    Pair(62, 3);
                    Pair(10, det.X.ToString("G17", System.Globalization.CultureInfo.InvariantCulture));
                    Pair(20, det.Y.ToString("G17", System.Globalization.CultureInfo.InvariantCulture));
                    Pair(40, 2.5);
                    Pair(1, $"DET#{det.Index};A={det.Area:0.##};C={det.Circularity:0.###}");
                    entityCount++;
                }
            }
            if (!string.IsNullOrWhiteSpace(annotationsJson))
            {
                using var doc = JsonDocument.Parse(annotationsJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in doc.RootElement.EnumerateArray())
                    {
                        var ax = item.TryGetProperty("x", out var px) ? px.GetDouble() : 0d;
                        var ay = item.TryGetProperty("y", out var py) ? py.GetDouble() : 0d;
                        var text = item.TryGetProperty("text", out var pt) ? (pt.GetString() ?? "") : "";
                        Pair(0, "TEXT");
                        Pair(8, "ANNOTATIONS");
                        Pair(62, 3);
                        Pair(10, ax.ToString("G17", System.Globalization.CultureInfo.InvariantCulture));
                        Pair(20, ay.ToString("G17", System.Globalization.CultureInfo.InvariantCulture));
                        Pair(40, 2.5);
                        Pair(1, text);
                        entityCount++;
                    }
                }
            }
        }

        Pair(0, "ENDSEC");
        Pair(0, "EOF");
        File.WriteAllText(filePath, sb.ToString(), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return entityCount;
    }

    private static string RequirePath(NodeDefinition node)
    {
        var path = SaveImageNode.RequirePath(node, "");
        if (!string.Equals(Path.GetExtension(path), ".dxf", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("轮廓文件必须使用 .dxf 扩展名。");
        if (Directory.Exists(path)) throw new InvalidOperationException("DXF path must name a file, not a directory.");
        return path;
    }

    internal static InvalidDataException DxfCorrupt(string reason) =>
        new($"jlvision.dxf.corruptFile: {reason}. The file was not passed to the native DXF reader.");
}
