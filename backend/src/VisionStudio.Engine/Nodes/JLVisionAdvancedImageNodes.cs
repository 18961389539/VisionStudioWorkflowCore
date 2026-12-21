using System.Text.Json;
using JLVisionLib;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Algorithms;
using OpenCvSharp;

namespace VisionStudio.Engine.Nodes;

public sealed class JLVisionDxfImportNode : IVisionNodeExecutor
{
    public string Type => "jlvision.dxfImport";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken) =>
        ValueTask.FromResult(JLVisionDxfOperations.Import(node, cancellationToken, Type));
}

public sealed class JLVisionDxfExportNode : IVisionNodeExecutor
{
    public string Type => "jlvision.dxfExport";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken) =>
        ValueTask.FromResult(JLVisionDxfOperations.Export(context, node, cancellationToken, Type));
}

/// <summary>
/// 旧版 jlvision.dxf 别名执行器：只服务拆分前保存的流程，按 operator 分发到导入/导出实现。
/// 新文档在编译/加载入口由 NodeTypeMigration 改写为 jlvision.dxfImport / jlvision.dxfExport。
/// </summary>
public sealed class JLVisionDxfNode : IVisionNodeExecutor
{
    public string Type => "jlvision.dxf";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var operation = AdvancedJl.Choice(node, "operator", "read", "read", "write");
        return ValueTask.FromResult(operation == "write"
            ? JLVisionDxfOperations.Export(context, node, cancellationToken, Type)
            : JLVisionDxfOperations.Import(node, cancellationToken, Type));
    }
}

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

public sealed class JLVisionRestorationNode : IVisionNodeExecutor
{
    public string Type => "jlvision.restoration";

    private static readonly string SupportedAlgorithmsJson = JsonSerializer.Serialize(new
    {
        deblur = new[] { "wiener", "wienerNi" },
        denoise = new[] { "denoiseBilateral", "denoiseNlm" },
        inpaint = new[] { "harmonic", "inpaintingCt", "inpaintingMcf", "inpaintingCed", "inpaintingAniso" },
        psf = new[] { "psfMotion", "psfDefocus" }
    });

    private const string TraceabilityWarningText =
        "Restored image is a synthetic/filtered derivative and must NOT replace the original raw image for audit or metrology traceability.";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var operation = AdvancedJl.Choice(node, "operator", "harmonic",
            "harmonic", "inpaintingCt", "inpaintingMcf", "inpaintingCed", "inpaintingAniso",
            "wiener", "wienerNi", "denoiseBilateral", "denoiseNlm", "psfMotion", "psfDefocus");

        var category = operation switch
        {
            "wiener" or "wienerNi" => "deblur",
            "denoiseBilateral" or "denoiseNlm" => "denoise",
            "psfMotion" or "psfDefocus" => "psf",
            _ => "inpaint"
        };
        var requestedCategory = AdvancedJl.Choice(node, "restorationCategory", "auto", "auto", "deblur", "denoise", "inpaint", "psf");
        if (requestedCategory != "auto" && !string.Equals(requestedCategory, category, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"jlvision.restoration operator '{operation}' belongs to category '{category}', not '{requestedCategory}'.");

        var strengthBlend = AdvancedJl.Number(node, "strengthBlend", 1.0, 0.0, 1.0);
        var maxTextureGain = AdvancedJl.Number(node, "maxTextureGain", 3.0, 1.0, 100.0);
        var hallucinationPolicy = AdvancedJl.Choice(node, "hallucinationPolicy", "warn", "warn", "clamp", "fail");
        var denoiseStrength = AdvancedJl.Number(node, "denoiseStrength", 10.0, 0.1, 100.0);

        var maxIterationsBudget = node.GetInt("maxIterations", 0);
        if (maxIterationsBudget is < 0 or > 100000)
            throw new InvalidOperationException("jlvision.restoration maxIterations must be 0 (operator value) or within 1..100000.");
        var requestedIterations = node.GetInt("iterations", 10);
        if (maxIterationsBudget > 0 && requestedIterations > maxIterationsBudget)
            throw new InvalidOperationException(
                $"jlvision.restoration.iterationBudgetExceeded: iterations={requestedIterations} exceeds maxIterations={maxIterationsBudget}.");
        var timeBudgetMs = node.GetDouble("timeBudgetMs", 0);
        if (!double.IsFinite(timeBudgetMs) || timeBudgetMs is < 0 or > 3_600_000)
            throw new InvalidOperationException("jlvision.restoration timeBudgetMs must be 0 (off) or within 1..3600000.");

        JlImage? image = null; JlImage? second = null; JlImage? third = null; JlRegion? region = null; JlImage? result = null;
        Mat? managedMat = null;
        VisionImage? source = null;
        PreprocessContext? ctx = null;
        var warnings = new List<string>();
        try
        {
            if (operation is "psfMotion" or "psfDefocus")
            {
                result = new JlImage();
                var reference = context.TryGetValue("image", out _) ? context.RequireImage("image") : null;
                var width = reference?.Width ?? AdvancedJl.Integer(node, "width", 31, 1, 4095);
                var height = reference?.Height ?? AdvancedJl.Integer(node, "height", 31, 1, 4095);
                if ((long)width * height > 100000000) throw new InvalidOperationException("模糊核最多支持 100 MP，请降低参考图尺寸。");
                var blur = AdvancedJl.Number(node, "blur", 3, .01, 1000);
                if (operation == "psfMotion") result.GenPsfMotion(width, height, blur, AdvancedJl.Integer(node, "angle", 0, -180, 180), AdvancedJl.Integer(node, "psfType", 3, 1, 5));
                else result.GenPsfDefocus(width, height, blur);
                using var domain = result.GetDomain();
                var energy = domain.Intensity(result, out double _) * width * height;
                if (!double.IsFinite(energy) || energy <= 0) throw new InvalidOperationException("原生模糊核能量无效。");
                var normalized = result.ScaleImage(1 / energy, 0); result.Dispose(); result = normalized;
                managedMat = JLVisionImages.ToMat(result);
            }
            else
            {
                source = context.RequireImage("image");
                if (source.Mat.Empty())
                    throw new InvalidOperationException("jlvision.restoration requires a non-empty image.");
                ctx = PreprocessContract.PrepareFromImage(context, node, Type, source,
                    new PreprocessOptions(AllowRoi: true, DefaultBackend: operation is "denoiseBilateral" or "denoiseNlm" ? "opencv" : "jlvision"),
                    cancellationToken: cancellationToken);

                if (operation is "denoiseBilateral" or "denoiseNlm")
                {
                    managedMat = RunManagedDenoise(source.Mat, operation, denoiseStrength);
                }
                else
                {
                    image = JLVisionImages.FromMat(source.Mat);
                    if (operation != "wiener")
                    {
                        var mask = context.Require<VisionRegion>("region");
                        if (mask.Width != source.Width || mask.Height != source.Height || mask.Components.Count == 0)
                            throw new InvalidOperationException("修复或噪声区域必须非空并与图像尺寸一致。");
                        using var components = JLVisionRegions.ToNative(mask);
                        region = components.Union1();
                    }
                    if (operation is "wiener" or "wienerNi")
                    {
                        var psf = context.RequireImage("psf");
                        if (psf.Width != source.Width || psf.Height != source.Height || psf.Mat.Type() != MatType.CV_32FC1)
                            throw new InvalidOperationException("维纳复原需要与原图尺寸相同的单通道实数 PSF；请将原图接到模糊核生成节点的 image 输入以自动匹配尺寸。");
                        if (!AdvancedImageValidation.FiniteFloatImage(psf.Mat))
                            throw new InvalidOperationException("模糊核包含 NaN 或无穷值，请重新生成有效的实数 PSF。");
                        second = JLVisionImages.FromMat(psf.Mat);
                    }
                    switch (operation)
                    {
                        case "harmonic": result = image.HarmonicInterpolation(region!, AdvancedJl.Number(node, "precision", .01, 1e-9, 100)); break;
                        case "inpaintingCt": result = image.InpaintingCt(region!, AdvancedJl.Number(node, "epsilon", 5, 1, 20), AdvancedJl.Number(node, "kappa", 25, 0, 100), AdvancedJl.Number(node, "sigma", 1, 0), AdvancedJl.Number(node, "rho", 2, .01), AdvancedJl.Number(node, "channelCoefficient", 1, 1e-9)); break;
                        case "inpaintingMcf": result = image.InpaintingMcf(region!, AdvancedJl.Number(node, "sigma", 1, 0), AdvancedJl.Number(node, "theta", .5, .001, 1), AdvancedJl.Integer(node, "iterations", 10, 1, 10000)); break;
                        case "inpaintingCed": result = image.InpaintingCed(region!, AdvancedJl.Number(node, "sigma", 1, 0), AdvancedJl.Number(node, "rho", 2, .01), AdvancedJl.Number(node, "theta", .5, .001, 1), AdvancedJl.Integer(node, "iterations", 10, 1, 10000)); break;
                        case "inpaintingAniso": result = image.InpaintingAniso(region!, node.GetString("mode", "perona-malik"), AdvancedJl.Number(node, "contrast", 5, .01), AdvancedJl.Number(node, "theta", .5, .001, 1), AdvancedJl.Integer(node, "iterations", 10, 1, 10000), AdvancedJl.Number(node, "rho", 2, .01)); break;
                        case "wienerNi": result = image.WienerFilterNi(second!, region!, AdvancedJl.Integer(node, "maskWidth", 5, 1, 511), AdvancedJl.Integer(node, "maskHeight", 5, 1, 511)); break;
                        case "wiener":
                            var filtered = context.RequireImage("filteredImage");
                            if (filtered.Width != source.Width || filtered.Height != source.Height || filtered.Mat.Type() != source.Mat.Type())
                                throw new InvalidOperationException("平滑参考图必须与原图尺寸、通道数和像素类型一致。");
                            third = JLVisionImages.FromMat(filtered.Mat);
                            result = image.WienerFilter(second!, third);
                            break;
                    }
                    managedMat = JLVisionImages.ToMat(result!);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (timeBudgetMs > 0 && timer.Elapsed.TotalMilliseconds > timeBudgetMs)
                throw new InvalidOperationException(
                    $"jlvision.restoration.timeBudgetExceeded: operator '{operation}' took {timer.Elapsed.TotalMilliseconds:0} ms, above timeBudgetMs={timeBudgetMs:0}. Reduce iterations or the ROI.");

            if (!AdvancedImageValidation.FiniteFloatImage(managedMat))
                throw new InvalidOperationException(
                    $"jlvision.restoration.invalidRestorationResult: operator '{operation}' produced NaN or infinite pixels; the input may not satisfy this model's assumptions.");

            double restorationStrength = 0.0;
            double qualityChange = 0.0;
            double textureGain = 1.0;
            double confidence = 1.0;

            if (source is not null && managedMat.Size() == source.Mat.Size() && managedMat.Type() == source.Mat.Type())
            {
                // Apply strengthBlend if < 1.0
                if (strengthBlend < 1.0 - 1e-9)
                {
                    using var blended = new Mat();
                    Cv2.AddWeighted(source.Mat, 1.0 - strengthBlend, managedMat, strengthBlend, 0.0, blended);
                    blended.CopyTo(managedMat);
                }

                // Apply ROI mask if provided
                if (ctx?.RoiMask is not null)
                {
                    using var composited = source.Mat.Clone();
                    managedMat.CopyTo(composited, ctx.RoiMask);
                    composited.CopyTo(managedMat);
                }

                // Measure texture gain (spurious texture / hallucination guard)
                var lapBefore = MeasureLaplacianEnergy(source.Mat, ctx?.RoiMask);
                var lapAfter = MeasureLaplacianEnergy(managedMat, ctx?.RoiMask);
                textureGain = lapAfter / Math.Max(lapBefore, 1e-6);

                if (textureGain > maxTextureGain)
                {
                    var msg = $"jlvision.restoration.spuriousTextureDetected: textureGain={textureGain:F2} exceeds maxTextureGain={maxTextureGain:F2}.";
                    if (hallucinationPolicy == "fail")
                        throw new InvalidOperationException(msg);
                    if (hallucinationPolicy == "clamp")
                    {
                        var atten = Math.Clamp(maxTextureGain / textureGain, 0.05, 1.0);
                        using var clamped = new Mat();
                        Cv2.AddWeighted(source.Mat, 1.0 - atten, managedMat, atten, 0.0, clamped);
                        clamped.CopyTo(managedMat);
                        textureGain = MeasureLaplacianEnergy(managedMat, ctx?.RoiMask) / Math.Max(lapBefore, 1e-6);
                    }
                    warnings.Add(msg);
                }

                // Measure restorationStrength & qualityChange
                using var diff = new Mat();
                Cv2.Absdiff(source.Mat, managedMat, diff);
                var meanDiff = ctx?.RoiMask is not null ? Cv2.Mean(diff, ctx.RoiMask) : Cv2.Mean(diff);
                var ch = managedMat.Channels();
                var avgDiff = ch == 1 ? meanDiff.Val0 : (meanDiff.Val0 + meanDiff.Val1 + meanDiff.Val2) / 3.0;
                var scale = managedMat.Depth() == MatType.CV_16U ? 65535.0 : managedMat.Depth() == MatType.CV_32F ? 1.0 : 255.0;
                restorationStrength = Math.Clamp(avgDiff / scale, 0.0, 1.0);
                qualityChange = lapAfter - lapBefore;
                confidence = Math.Clamp(1.0 - (textureGain > maxTextureGain ? 0.35 : 0.0) - (restorationStrength > 0.5 ? 0.2 : 0.0), 0.1, 1.0);
            }

            var outVisionImage = VisionImage.Own(managedMat.Clone());
            outVisionImage.SetMetadata([
                new KeyValuePair<string, string>("isRestoredDerivative", "true"),
                new KeyValuePair<string, string>("notForRawTraceability", "true"),
                new KeyValuePair<string, string>("restorationOperator", operation),
                new KeyValuePair<string, string>("restorationCategory", category)
            ]);

            using var outputs = new AdvancedJl.OwnedOutputs
            {
                ["image"] = VisionValue.Image(outVisionImage)
            };
            outputs["width"] = VisionValue.Integer(outVisionImage.Width);
            outputs["height"] = VisionValue.Integer(outVisionImage.Height);
            outputs["elapsedMs"] = VisionValue.Double(timer.Elapsed.TotalMilliseconds);
            outputs["iterationBudget"] = VisionValue.Integer(maxIterationsBudget);
            outputs["restorationCategory"] = VisionValue.String(category);
            outputs["supportedAlgorithmsJson"] = VisionValue.String(SupportedAlgorithmsJson);
            outputs["restorationStrength"] = VisionValue.Double(restorationStrength);
            outputs["qualityChange"] = VisionValue.Double(qualityChange);
            outputs["confidence"] = VisionValue.Double(confidence);
            outputs["textureGain"] = VisionValue.Double(textureGain);
            outputs["isRestoredDerivative"] = VisionValue.Boolean(true);
            outputs["traceabilityWarning"] = VisionValue.String(TraceabilityWarningText);

            var rawResult = AdvancedJl.Result(node, operation, outputs);
            if (ctx is not null)
            {
                var validMaskImg = ctx.RoiMask is not null ? VisionImage.Own(ctx.RoiMask.Clone()) : null;
                return ValueTask.FromResult(PreprocessContract.Finish(
                    ctx, rawResult, outputImage: outVisionImage, validMaskImage: validMaskImg,
                    algorithmBackend: operation is "denoiseBilateral" or "denoiseNlm" ? "opencv" : "jlvision",
                    warnings: warnings.Count > 0 ? warnings : null));
            }
            return ValueTask.FromResult(rawResult);
        }
        finally
        {
            ctx?.Dispose();
            managedMat?.Dispose();
            result?.Dispose();
            region?.Dispose();
            third?.Dispose();
            second?.Dispose();
            image?.Dispose();
        }
    }

    private static Mat RunManagedDenoise(Mat src, string operation, double strength)
    {
        var dst = new Mat();
        try
        {
            if (operation == "denoiseBilateral")
            {
                if (src.Depth() != MatType.CV_8U && src.Depth() != MatType.CV_32F)
                {
                    using var f = new Mat();
                    src.ConvertTo(f, MatType.CV_32F);
                    using var d = new Mat();
                    Cv2.BilateralFilter(f, d, 5, strength * 2.0, strength);
                    d.ConvertTo(dst, src.Type());
                }
                else
                {
                    Cv2.BilateralFilter(src, dst, 5, strength * 2.0, strength);
                }
            }
            else // denoiseNlm
            {
                if (src.Depth() != MatType.CV_8U)
                {
                    using var u8 = new Mat();
                    src.ConvertTo(u8, MatType.CV_8U);
                    using var d8 = new Mat();
                    if (u8.Channels() == 3) Cv2.FastNlMeansDenoisingColored(u8, d8, (float)strength, (float)strength, 7, 21);
                    else Cv2.FastNlMeansDenoising(u8, d8, (float)strength, 7, 21);
                    d8.ConvertTo(dst, src.Type());
                }
                else
                {
                    if (src.Channels() == 3) Cv2.FastNlMeansDenoisingColored(src, dst, (float)strength, (float)strength, 7, 21);
                    else Cv2.FastNlMeansDenoising(src, dst, (float)strength, 7, 21);
                }
            }
            return dst;
        }
        catch
        {
            dst.Dispose();
            throw;
        }
    }

    private static double MeasureLaplacianEnergy(Mat mat, Mat? mask)
    {
        using var gray = new Mat();
        if (mat.Channels() == 1) mat.ConvertTo(gray, MatType.CV_32F);
        else
        {
            using var g = new Mat();
            Cv2.CvtColor(mat, g, mat.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
            g.ConvertTo(gray, MatType.CV_32F);
        }
        using var lap = new Mat();
        Cv2.Laplacian(gray, lap, MatType.CV_32F);
        Cv2.Multiply(lap, lap, lap);
        var mean = mask is not null ? Cv2.Mean(lap, mask) : Cv2.Mean(lap);
        return Math.Sqrt(Math.Max(0.0, mean.Val0));
    }
}

public sealed class JLVisionSurfaceNode : IVisionNodeExecutor
{
    public string Type => "jlvision.surface";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var operation = AdvancedJl.Choice(node, "operator", "sfsPentland", "sfsPentland", "sfsOrigLr", "sfsModLr", "shadeHeightField", "reconstructGradient");
        var source = context.RequireImage("image");
        if (operation.StartsWith("sfs", StringComparison.Ordinal) && source.Mat.Type() != MatType.CV_8UC1)
            throw new InvalidOperationException("明暗重建需要单通道 8 位灰度图；请先进行灰度与像素类型转换。");
        if (!operation.StartsWith("sfs", StringComparison.Ordinal) && source.Mat.Type() != MatType.CV_32FC1)
            throw new InvalidOperationException("高度场渲染和梯度重建需要单通道实数图，请先转换为 real 像素类型。");

        var invalidPolicy = AdvancedJl.Choice(node, "invalidInputPolicy", "fail", "fail", "sanitize");
        var heightUnit = AdvancedJl.Choice(node, "heightUnit", "auto", "auto", "relative", "um", "mm", "m", "px");
        var calibrationCurveJson = node.GetString("calibrationCurveJson", "").Trim();
        var calibrationScale = AdvancedJl.Number(node, "calibrationScale", 1.0);
        var calibrationOffset = AdvancedJl.Number(node, "calibrationOffset", 0.0);
        var calibrationVersion = node.GetString("calibrationVersion", "").Trim();
        var enableHeightClamp = node.GetBool("enableHeightClamp", false);
        var minHeightClamp = AdvancedJl.Number(node, "minHeight", -1000.0);
        var maxHeightClamp = AdvancedJl.Number(node, "maxHeight", 1000.0);
        if (enableHeightClamp && minHeightClamp >= maxHeightClamp)
            throw new InvalidOperationException("jlvision.surface minHeight must be < maxHeight when enableHeightClamp=true.");
        var exportPath = node.GetString("exportPath", "").Trim();
        var exportFormat = AdvancedJl.Choice(node, "exportFormat", "csv", "csv", "xyz", "json");

        var curve = ParseCalibrationCurve(calibrationCurveJson);
        var hasCalibration = curve is not null || Math.Abs(calibrationScale - 1.0) > 1e-12 || Math.Abs(calibrationOffset) > 1e-12;

        // Invalid pixel detection (non-finite for float, or 0/255 saturation for 8U)
        using var preparedInput = source.Mat.Clone();
        using var validMaskMat = new Mat(source.Height, source.Width, MatType.CV_8UC1, Scalar.All(255));
        long invalidCount = 0;
        if (preparedInput.Depth() == MatType.CV_32F)
        {
            preparedInput.GetArray(out float[] vals);
            var maskBytes = new byte[vals.Length];
            for (var i = 0; i < vals.Length; i++)
            {
                if (!float.IsFinite(vals[i]))
                {
                    if (invalidPolicy == "fail")
                        throw new InvalidOperationException("高度场或梯度图包含 NaN 或无穷值。");
                    vals[i] = 0f;
                    maskBytes[i] = 0;
                    invalidCount++;
                }
                else maskBytes[i] = 255;
            }
            if (invalidCount > 0)
            {
                preparedInput.SetArray(vals);
                validMaskMat.SetArray(maskBytes);
            }
        }
        else if (preparedInput.Depth() == MatType.CV_8U)
        {
            preparedInput.GetArray(out byte[] vals);
            var maskBytes = new byte[vals.Length];
            for (var i = 0; i < vals.Length; i++)
            {
                if (vals[i] == 0 || vals[i] == 255)
                {
                    maskBytes[i] = 0;
                    invalidCount++;
                }
                else maskBytes[i] = 255;
            }
            if (invalidCount > 0)
                validMaskMat.SetArray(maskBytes);
        }
        var totalPixels = (long)source.Width * source.Height;
        var invalidRatio = totalPixels > 0 ? (double)invalidCount / totalPixels : 0.0;

        // Optional flat-field correction for SfS
        var flatFieldApplied = false;
        if (operation.StartsWith("sfs", StringComparison.Ordinal) && context.TryGetValue("flatField", out var ffVal))
        {
            var ffImg = ffVal.Require<VisionImage>("flatField");
            if (ffImg.Width != source.Width || ffImg.Height != source.Height)
                throw new InvalidOperationException("jlvision.surface flatField size must match input image size.");
            using var ffGray = new Mat();
            if (ffImg.Mat.Channels() == 1) ffImg.Mat.CopyTo(ffGray);
            else Cv2.CvtColor(ffImg.Mat, ffGray, ColorConversionCodes.BGR2GRAY);
            using var ffF = new Mat();
            ffGray.ConvertTo(ffF, MatType.CV_32F);
            var meanFf = Math.Max(1e-3, Cv2.Mean(ffF).Val0);
            Cv2.Max(ffF, new Scalar(1e-3), ffF);
            using var srcF = new Mat();
            preparedInput.ConvertTo(srcF, MatType.CV_32F);
            using var correctedF = new Mat();
            Cv2.Divide(srcF, ffF, correctedF, meanFf);
            correctedF.ConvertTo(preparedInput, MatType.CV_8UC1);
            flatFieldApplied = true;
        }

        if (operation == "reconstructGradient")
        {
            var columns = context.RequireImage("gradientColumns");
            if (columns.Width != source.Width || columns.Height != source.Height || columns.Mat.Type() != MatType.CV_32FC1)
                throw new InvalidOperationException("行、列梯度必须为同尺寸的单通道实数图；不接受彩色图或隐式灰度转换。");
            if (!AdvancedImageValidation.FiniteFloatImage(columns.Mat)) throw new InvalidOperationException("列梯度图包含 NaN 或无穷值。");
        }

        using var ctx = PreprocessContract.PrepareFromImage(context, node, Type, source,
            new PreprocessOptions(AllowRoi: false, DefaultBackend: "jlvision"),
            cancellationToken: cancellationToken);

        using var image = JLVisionImages.FromMat(preparedInput);
        var slant = operation == "reconstructGradient" ? 0 : AdvancedJl.Number(node, "slant", .5, 0, Math.PI / 2);
        var tilt = operation == "reconstructGradient" ? 0 : AdvancedJl.Number(node, "tilt", 0, -Math.PI * 2, Math.PI * 2);
        var albedo = operation == "reconstructGradient" ? 1 : AdvancedJl.Number(node, "albedo", 1, .000001);
        var ambient = operation == "reconstructGradient" ? 0 : AdvancedJl.Number(node, "ambient", 0, 0);
        JlImage? result = null;
        try
        {
            switch (operation)
            {
                case "sfsPentland": result = image.SfsPentland(slant, tilt, albedo, ambient); break;
                case "sfsOrigLr": result = image.SfsOrigLr(slant, tilt, albedo, ambient); break;
                case "sfsModLr": result = image.SfsModLr(slant, tilt, albedo, ambient); break;
                case "shadeHeightField":
                    using (var s = new JlTuple(slant)) using (var t = new JlTuple(tilt)) using (var a = new JlTuple(albedo)) using (var b = new JlTuple(ambient))
                        result = image.ShadeHeightField(s, t, a, b, node.GetBool("shadows", false) ? "true" : "false"); break;
                case "reconstructGradient":
                    using (var second = JLVisionImages.FromMat(context.RequireImage("gradientColumns").Mat))
                    using (var vector = image.RealToVectorField(second, "vector_field_relative"))
                    using (var names = new JlTuple()) using (var values = new JlTuple())
                        result = vector.ReconstructHeightFieldFromGradient(node.GetString("method", "poisson"), names, values);
                    break;
            }
            var isShading = operation == "shadeHeightField";
            using var resultMat = JLVisionImages.ToMat(result!);
            if (!AdvancedImageValidation.FiniteFloatImage(resultMat))
                throw new InvalidOperationException(
                    $"jlvision.surface.invalidSurfaceResult: operator '{operation}' produced NaN or infinite values; the gradient field or lighting model may be inconsistent.");

            long clippedHeightCount = 0;
            if (!isShading && resultMat.Depth() == MatType.CV_32F && (hasCalibration || enableHeightClamp))
            {
                resultMat.GetArray(out float[] heights);
                for (var i = 0; i < heights.Length; i++)
                {
                    double h = heights[i] * calibrationScale + calibrationOffset;
                    if (curve is not null) h = EvalCalibrationCurve(curve, h);
                    if (enableHeightClamp)
                    {
                        if (h < minHeightClamp) { h = minHeightClamp; clippedHeightCount++; }
                        else if (h > maxHeightClamp) { h = maxHeightClamp; clippedHeightCount++; }
                    }
                    heights[i] = (float)h;
                }
                resultMat.SetArray(heights);
            }

            var zeroHeightRatio = 0d;
            var heightMin = 0d;
            var heightMax = 0d;
            var surfaceNoise = 0d;
            if (!isShading)
            {
                Cv2.MinMaxLoc(resultMat, out heightMin, out heightMax);
                if (resultMat.Depth() == MatType.CV_32F)
                {
                    resultMat.GetArray(out float[] heights);
                    zeroHeightRatio = heights.Length == 0 ? 0 : heights.LongCount(value => Math.Abs(value) <= 1e-9) / (double)heights.Length;
                }
                using var blurred = new Mat();
                Cv2.GaussianBlur(resultMat, blurred, new Size(3, 3), 0);
                using var residual = new Mat();
                Cv2.Subtract(resultMat, blurred, residual);
                Cv2.Multiply(residual, residual, residual);
                surfaceNoise = Math.Sqrt(Math.Max(0.0, Cv2.Mean(residual).Val0));
            }

            var resolvedUnit = heightUnit != "auto"
                ? heightUnit
                : isShading ? "intensity" : hasCalibration ? "mm" : "relative";
            var relation = isShading
                ? $"Forward Lambertian rendering: Z(x,y) -> I = albedo({albedo:G3})*cos(theta_i) + ambient({ambient:G3}), slant={slant:F3}rad, tilt={tilt:F3}rad."
                : operation == "reconstructGradient"
                    ? $"Gradient integration ({node.GetString("method", "poisson")}): (dZ/dx, dZ/dy) -> Z(x,y)" + (hasCalibration ? $" -> calibrated({resolvedUnit})." : " (relative height).")
                    : $"Lambertian SfS ({operation}): I = albedo({albedo:G3})*cos(theta_i) + ambient({ambient:G3}) -> integrated Z(x,y)" + (hasCalibration ? $" -> calibrated({resolvedUnit})." : " (relative height).") + (flatFieldApplied ? " [flatField applied]" : "");

            string? exportedFile = null;
            if (!isShading && !string.IsNullOrWhiteSpace(exportPath))
            {
                ExportSurfaceData(resultMat, exportPath, exportFormat, cancellationToken);
                exportedFile = exportPath;
            }

            var outImg = VisionImage.Own(resultMat.Clone());
            if (!string.IsNullOrEmpty(calibrationVersion))
                outImg.SetMetadata([new KeyValuePair<string, string>("surfaceCalibrationVersion", calibrationVersion)]);

            using var outputs = new AdvancedJl.OwnedOutputs
            {
                ["image"] = VisionValue.Image(outImg),
                ["resultKind"] = VisionValue.String(isShading ? "shading" : hasCalibration ? "calibratedHeight" : "relativeHeight"),
                ["unit"] = VisionValue.String(resolvedUnit),
                ["surfaceNoise"] = VisionValue.Double(surfaceNoise),
                ["invalidPixelCount"] = VisionValue.Integer(invalidCount),
                ["invalidPixelRatio"] = VisionValue.Double(invalidRatio),
                ["clippedHeightCount"] = VisionValue.Integer(clippedHeightCount),
                ["intensityToHeightRelation"] = VisionValue.String(relation),
                ["calibrationVersion"] = VisionValue.String(calibrationVersion)
            };
            outputs[isShading ? "shadingImage" : "heightField"] = outputs["image"];
            if (!isShading)
            {
                outputs["heightMin"] = VisionValue.Double(heightMin);
                outputs["heightMax"] = VisionValue.Double(heightMax);
                outputs["heightRange"] = VisionValue.Double(heightMax - heightMin);
                outputs["zeroHeightRatio"] = VisionValue.Double(zeroHeightRatio);
            }
            if (exportedFile is not null)
                outputs["exportedPath"] = VisionValue.String(exportedFile);

            var rawResult = AdvancedJl.Result(node, operation, outputs);
            return ValueTask.FromResult(PreprocessContract.Finish(
                ctx, rawResult, outputImage: outImg,
                validMaskImage: VisionImage.Own(validMaskMat.Clone()),
                algorithmBackend: "jlvision"));
        }
        finally { result?.Dispose(); }
    }

    private static (double X, double Y)[]? ParseCalibrationCurve(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        double[][]? raw;
        try { raw = JsonSerializer.Deserialize<double[][]>(json); }
        catch (JsonException ex) { throw new InvalidOperationException($"jlvision.surface invalid calibrationCurveJson: {ex.Message}"); }
        if (raw is null || raw.Length < 2)
            throw new InvalidOperationException("jlvision.surface calibrationCurveJson requires at least 2 [x, y] points.");
        var pts = new (double X, double Y)[raw.Length];
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] is null || raw[i].Length != 2 || !double.IsFinite(raw[i][0]) || !double.IsFinite(raw[i][1]))
                throw new InvalidOperationException("jlvision.surface calibrationCurveJson entries must be finite [x, y] pairs.");
            pts[i] = (raw[i][0], raw[i][1]);
        }
        Array.Sort(pts, (a, b) => a.X.CompareTo(b.X));
        return pts;
    }

    private static double EvalCalibrationCurve((double X, double Y)[] pts, double x)
    {
        if (x <= pts[0].X) return pts[0].Y;
        if (x >= pts[^1].X) return pts[^1].Y;
        for (var i = 1; i < pts.Length; i++)
        {
            if (x <= pts[i].X)
            {
                var dx = pts[i].X - pts[i - 1].X;
                if (dx <= 1e-12) return pts[i].Y;
                var t = (x - pts[i - 1].X) / dx;
                return pts[i - 1].Y + t * (pts[i].Y - pts[i - 1].Y);
            }
        }
        return pts[^1].Y;
    }

    private static void ExportSurfaceData(Mat mat, string path, string format, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var f32 = mat.Depth() == MatType.CV_32F ? null : new Mat();
        if (f32 is not null) mat.ConvertTo(f32, MatType.CV_32F);
        var src = f32 ?? mat;
        src.GetArray(out float[] vals);
        var w = src.Cols;
        var h = src.Rows;

        using var writer = new StreamWriter(path, false, System.Text.Encoding.UTF8);
        if (format == "json")
        {
            writer.Write(JsonSerializer.Serialize(new { width = w, height = h, values = vals }));
        }
        else if (format == "xyz")
        {
            for (var y = 0; y < h; y++)
            {
                ct.ThrowIfCancellationRequested();
                for (var x = 0; x < w; x++)
                    writer.WriteLine(FormattableString.Invariant($"{x} {y} {vals[y * w + x]:G6}"));
            }
        }
        else // csv
        {
            for (var y = 0; y < h; y++)
            {
                ct.ThrowIfCancellationRequested();
                var row = new string[w];
                for (var x = 0; x < w; x++)
                    row[x] = vals[y * w + x].ToString("G6", System.Globalization.CultureInfo.InvariantCulture);
                writer.WriteLine(string.Join(',', row));
            }
        }
    }
}

internal static class AdvancedImageValidation
{
    public static bool FiniteFloatImage(Mat mat)
    {
        if (mat.Empty()) return false;
        if (mat.Depth() == MatType.CV_32F)
        {
            using var copy = mat.IsContinuous() ? null : mat.Clone();
            var source = copy ?? mat;
            source.GetArray(out float[] values);
            foreach (var value in values)
                if (!float.IsFinite(value)) return false;
        }
        else if (mat.Depth() == MatType.CV_64F)
        {
            using var copy = mat.IsContinuous() ? null : mat.Clone();
            var source = copy ?? mat;
            source.GetArray(out double[] values);
            foreach (var value in values)
                if (!double.IsFinite(value)) return false;
        }
        return true;
    }
}
