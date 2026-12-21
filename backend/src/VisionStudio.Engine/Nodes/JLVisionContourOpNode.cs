using System.Globalization;
using System.Text.RegularExpressions;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// JLVision 轮廓节点：对输入的每条轮廓执行 XLD 算子（平滑/分段/裁剪/筛选/并差交/生成），
/// 输出仍是平台轮廓列表，可直接接 contour.properties 或几何拟合节点。
/// </summary>
public sealed class JLVisionContourOpNode : IVisionNodeExecutor
{
    public string Type => "jlvision.contourOp";

    private const int MaxOutputPoints = 2000000;
    private const int MaxAggregateContours = 10000;
    private const int MaxAggregatePoints = 2000000;

    private static readonly Dictionary<string,string[]> EffectiveParameters = new(StringComparer.Ordinal)
    {
        ["genCircle"]=["row","column","size","phi"], ["genEllipse"]=["row","column","phi","size","length1"],
        ["genRectangle2"]=["row","column","phi","size","length1"], ["genCross"]=["row","column","size","phi"],
        ["genContourPolygonRoundedXld"]=["row","column","size"], ["closeContours"]=[], ["smoothContours"]=["count"],
        ["segmentContours"]=["count","size","length1"], ["genParallelContour"]=["size","mode"], ["clipContours"]=["row","column","size","length1"],
        ["cropContours"]=["row","column","size","length1","mode"], ["selectShapeXld"]=["mode","min","max"], ["selectContoursXld"]=["mode","min","max"],
        ["selectXldPoint"]=["row","column"], ["unionAdjacentContours"]=["size","length1","mode"], ["unionCollinearContours"]=["size","length1","min","max","mode"],
        ["unionCocircularContours"]=["size","length1","max"], ["regressContoursXld"]=["mode","count"], ["sortContoursXld"]=["mode"],
        ["clipEndPointsContoursXld"]=["mode","length1"], ["addNoiseWhiteContourXld"]=["count","size"],
        ["unionCollinearContoursExtXld"]=["size","length1","min"], ["unionCotangentialContoursXld"]=["size","length1","min"],
        ["unionStraightContoursHistoXld"]=["size"], ["removeXldCont"]=["count"], ["shapeTransXld"]=["mode"]
    };

    private static void ValidateOperatorContract(NodeDefinition node, JlContourOperator op)
    {
        var allowed=EffectiveParameters.GetValueOrDefault(op.Key,[]);
        var catalog=BuiltInNodeCatalog.Require(node.Type);
        var defaults=catalog.Parameters.Where(p=>p.Type=="number")
            .Select(p=>OperatorParameterForms.Resolve(node,catalog,p))
            .ToDictionary(p=>p.Name,p=>Convert.ToDouble(p.DefaultValue,CultureInfo.InvariantCulture));
        var irrelevant=defaults.Where(p=>!allowed.Contains(p.Key)&&node.GetDouble(p.Key,p.Value)!=p.Value).Select(p=>p.Key).ToArray();
        // contourGen 拆分后其目录不声明 mode（生成器不消费）；Single 会在这里炸，改为可缺省。
        var modeParameter = catalog.Parameters.SingleOrDefault(p => p.Name == "mode");
        if (modeParameter is not null)
        {
            var mode = OperatorParameterForms.Resolve(node, catalog, modeParameter);
            var modeDefault = Convert.ToString(mode.DefaultValue, CultureInfo.InvariantCulture) ?? "";
            if (!allowed.Contains("mode") && !string.IsNullOrWhiteSpace(node.GetString("mode", modeDefault))) irrelevant = [.. irrelevant, "mode"];
        }
        if(irrelevant.Length>0) throw new InvalidOperationException($"jlvision.contourOp operator='{op.Key}' rejects irrelevant non-default parameter(s): {string.Join(",",irrelevant)}; effective parameters: {string.Join(",",allowed)}.");
    }

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = node.GetString("operator", "smoothContours").Trim();
        JlContourOperator op;
        try
        {
            op = JlContourOperations.Resolve(key);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            throw new InvalidOperationException($"Unsupported jlvision.contourOp operator '{key}': {ex.Message}", ex);
        }
        var backendParam = node.GetString("backend", "auto").Trim().ToLowerInvariant();
        if (backendParam is not ("auto" or "jlvision" or "managed"))
            throw new InvalidOperationException("jlvision.contourOp backend must be auto, jlvision or managed.");
        var platformScope = op.IgnoresInput ? PortableContourOps.ScopeWindowsOnly : PortableContourOps.GetPlatformScope(key);
        var useManaged = !op.IgnoresInput && (backendParam == "managed" || (backendParam == "auto" && !OperatingSystem.IsWindows()));
        if (backendParam == "jlvision" && !OperatingSystem.IsWindows())
            throw new InvalidOperationException($"jlvision.contourOp operator='{key}' with backend='jlvision' requires Windows native JLVisionLib; use backend='managed' or 'auto' on Linux.");
        if (useManaged && platformScope == PortableContourOps.ScopeWindowsOnly)
            throw new InvalidOperationException($"jlvision.contourOp operator='{key}' is Windows/JLVision-only (platformScope={platformScope}) and has no managed/OpenCV equivalent.");

        ValidateOperatorContract(node, op);
        var input = op.IgnoresInput ? Array.Empty<VisionContour>() : context.Require<IReadOnlyList<VisionContour>>("contour");
        OperatorParameterForms.Validate(node);

        var pSize = CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "size", 5), "size");
        var pRow = CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "row", 0), "row");
        var pColumn = CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "column", 0), "column");
        CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "phi", 0), "phi");
        var pLength1 = CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "length1", 10), "length1");
        CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "length2", 10), "length2");
        var pMin = CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "min", 0), "min");
        var pMax = CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "max", 1e9), "max");
        var pCount = node.GetInt("count", 3);

        if (key is "smoothContours" or "segmentContours" && pCount < 1)
            throw new InvalidOperationException($"jlvision.contourOp operator='{key}' requires count >= 1.");
        if (key is "clipContours" or "cropContours" && (pSize <= 0 || pLength1 <= 0))
            throw new InvalidOperationException($"jlvision.contourOp operator='{key}' requires positive size (height) and length1 (width).");
        if (key is "selectShapeXld" or "selectContoursXld" && pMin > pMax)
            throw new InvalidOperationException($"jlvision.contourOp operator='{key}' requires min <= max.");

        if (op.NeedsSecond && !context.TryGetValue("contour2", out _))
            throw new InvalidOperationException($"JLVision contour operator '{key}' requires a contour2 input.");
        if (op.NeedsRegion && !context.TryGetValue("region", out _))
            throw new InvalidOperationException($"JLVision contour operator '{key}' requires a region input.");

        var source = op.IgnoresInput ? new List<VisionContour>() : [.. input];
        if (!op.IgnoresInput && source.Count == 0)
            throw new InvalidOperationException("jlvision.contourOp requires at least one input contour.");
        var generatedFrame=CoordinateValidation.RequireFrame(node.GetString("coordinateFrame","ImagePixel"),"coordinateFrame");
        var generatedUnit=CoordinateValidation.RequireUnit(node.GetString("unit","px"),"unit");
        if(op.NeedsSecond)
        {
            var secondInput=context.Require<IReadOnlyList<VisionContour>>("contour2");
            if(secondInput.Count==0) throw new InvalidOperationException($"JLVision contour operator '{key}' requires at least one contour in contour2.");
            var first=source[0];
            if(secondInput.Any(c=>!string.Equals(c.CoordinateFrame,first.CoordinateFrame,StringComparison.OrdinalIgnoreCase)||!string.Equals(c.Unit,first.Unit,StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"jlvision.contourOp operator='{key}' set-input coordinate contract mismatch: contour frame/unit must match contour2.");
        }

        JlXLDCont? second = null;
        JlRegion? region = null;
        var output = new List<VisionContour>();
        long aggregatePoints = 0;
        var secondContourCount = 0;
        try
        {
            if (op.NeedsSecond && context.TryGetValue("contour2", out var secondValue)
                && secondValue.Value is IReadOnlyList<VisionContour> secondContours && secondContours.Count > 0)
            {
                // 契约：contour2 只取首条，并应用到每个输入轮廓；不是逐条配对。诊断显式给出该策略。
                secondContourCount = secondContours.Count;
                second = ToXld(secondContours[0]);
            }
            if (op.NeedsSecond && second is null)
                throw new InvalidOperationException($"JLVision contour operator '{key}' requires at least one contour in contour2.");

            if (op.NeedsRegion && context.TryGetValue("region", out var regionValue) && regionValue.Value is VisionRegion visionRegion)
                region = JLVisionRegions.ToNative(visionRegion);

            var size = OperatorParameterForms.Number(node, "size", 5);
            var iterations = node.GetInt("count", 3);
            var row = OperatorParameterForms.Number(node, "row", 0);
            var column = OperatorParameterForms.Number(node, "column", 0);
            var phi = OperatorParameterForms.Number(node, "phi", 0);
            var length1 = OperatorParameterForms.Number(node, "length1", 10);
            var length2 = OperatorParameterForms.Number(node, "length2", 10);
            var min = OperatorParameterForms.Number(node, "min", 0);
            var max = OperatorParameterForms.Number(node, "max", 1e9);
            var mode = node.GetString("mode", string.Empty).Trim();

            var backendUsed = "jlvision";
            if (useManaged)
            {
                var secondList = op.NeedsSecond ? context.Require<IReadOnlyList<VisionContour>>("contour2") : Array.Empty<VisionContour>();
                IReadOnlyList<VisionContour> managedOutput = key switch
                {
                    "closeContours" => PortableContourOps.Close(source, cancellationToken),
                    "smoothContours" => PortableContourOps.Smooth(source, iterations, cancellationToken),
                    "segmentContours" => PortableContourOps.SegmentLines(source, iterations, size, Math.Max(size, length1), cancellationToken),
                    "genParallelContour" => PortableContourOps.Parallel(source, size, cancellationToken),
                    "clipContours" => PortableContourOps.ClipRect(source, column, row, length1, size, closeClipped: false, cancellationToken),
                    "cropContours" => PortableContourOps.ClipRect(source, column, row, length1, size, closeClipped: !string.Equals(mode, "false", StringComparison.OrdinalIgnoreCase), cancellationToken),
                    "selectShapeXld" => PortableContourOps.SelectByBound(source, string.IsNullOrWhiteSpace(mode) ? "contlength" : mode, min, max, cancellationToken),
                    "selectContoursXld" => PortableContourOps.SelectByBound(source, string.IsNullOrWhiteSpace(mode) ? "closed" : mode, min, max, cancellationToken),
                    "sortContoursXld" => PortableContourOps.Sort(source, mode, cancellationToken),
                    "shapeTransXld" => PortableContourOps.ShapeTrans(source, mode, cancellationToken),
                    "unionClosedContours" => PortableContourOps.BooleanOp(source, secondList, "union", cancellationToken),
                    "differenceClosedContours" => PortableContourOps.BooleanOp(source, secondList, "difference", cancellationToken),
                    "intersectionClosedContours" => PortableContourOps.BooleanOp(source, secondList, "intersection", cancellationToken),
                    _ => throw new InvalidOperationException($"jlvision.contourOp operator='{key}' is not supported on managed backend.")
                };
                output.AddRange(managedOutput);
                backendUsed = key is "segmentContours" or "unionClosedContours" or "differenceClosedContours" or "intersectionClosedContours"
                    ? "opencv"
                    : "managed";
            }
            else
            {
                var items = op.IgnoresInput ? new List<VisionContour?> { null } : [.. source.Select(item => (VisionContour?)item)];
                foreach (var contour in items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var owned = contour is null ? new JlXLDCont() : ToXld(contour);
                    var local = new JlContourArgs
                    {
                        Contour = owned,
                        Second = second,
                        Region = region,
                        Size = size,
                        Count = iterations,
                        Row = row,
                        Column = column,
                        Phi = phi,
                        Length1 = length1,
                        Length2 = length2,
                        Min = min,
                        Max = max,
                        Mode = mode
                    };
                    using var result = op.Run(local);
                    var firstOutput = output.Count;
                    aggregatePoints += AppendContours(result, output, cancellationToken);
                    if (output.Count > MaxAggregateContours || aggregatePoints > MaxAggregatePoints)
                        throw new InvalidOperationException(
                            $"jlvision.contourOp stage=aggregate-budget: operator='{key}', outputCount={output.Count}, aggregatePointCount={aggregatePoints}, contourLimit={MaxAggregateContours}, pointLimit={MaxAggregatePoints}. No partial contours were emitted; reduce the input set or split the operation.");
                    if (contour is not null)
                        for (var i = firstOutput; i < output.Count; i++) output[i] = output[i] with { Unit = contour.Unit, CoordinateFrame = contour.CoordinateFrame };
                    else
                        for (var i = firstOutput; i < output.Count; i++) output[i] = output[i] with { Unit = generatedUnit, CoordinateFrame = generatedFrame };
                }
            }

            var pointCount = output.Sum(item => item.Points.Count);
            var viewport = JLVisionNodeSupport.PreviewViewport(output.SelectMany(item => item.Points));
            using var overlaySurface = JLVisionNodeSupport.Canvas(viewport.Width, viewport.Height);
            JLVisionNodeSupport.DrawPreviewContours(overlaySurface, output, new Scalar(0, 255, 0), viewport);
            var outputs = new Dictionary<string, VisionValue>
            {
                ["contours"] = VisionValue.Contours(output),
                ["overlay"] = VisionValue.Image(VisionImage.Own(overlaySurface.Clone())),
                ["count"] = VisionValue.Integer(output.Count),
                ["pointCount"] = VisionValue.Integer(pointCount),
                ["operator"] = VisionValue.String(key),
                ["algorithmBackend"] = VisionValue.String(backendUsed),
                ["platformScope"] = VisionValue.String(platformScope),
                ["diagnostics"] = VisionValue.String(JLVisionNodeSupport.Diagnostics(
                    node.Type, "standard", 0, ("operator", key), ("algorithmBackend", backendUsed), ("platformScope", platformScope),
                    ("inputCount", source.Count),
                    ("outputCount", output.Count), ("outputPointCount", pointCount),
                    ("contour2Policy", op.NeedsSecond ? "first-contour-applied-to-every-input" : "not-used"),
                    ("contour2Count", secondContourCount), ("aggregateContourLimit", MaxAggregateContours),
                    ("aggregatePointLimit", MaxAggregatePoints), ("previewTransform", viewport)))
            };
            var summary = new Dictionary<string, object?>
            {
                ["algorithmBackend"] = backendUsed,
                ["platformScope"] = platformScope,
                ["operator"] = key,
                ["operatorLabel"] = op.Label,
                ["parametersUsed"] = op.Note,
                ["inputCount"] = source.Count,
                ["outputCount"] = output.Count,
                ["outputPointCount"] = pointCount,
                ["contour2Policy"] = op.NeedsSecond ? "first-contour-applied-to-every-input" : "not-used",
                ["contour2Count"] = secondContourCount
            };
            return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
        }
        catch (JlOperatorException ex)
        {
            var match = Regex.Match(ex.Message, @"\b(\d{4,5})\b");
            var nativeErrorCode = match.Success ? match.Groups[1].Value : $"0x{ex.HResult:X8}";
            throw new InvalidOperationException(
                $"JLVision contour operator '{key}' failed [nativeErrorCode={nativeErrorCode}]: {ex.Message} (parameters: {op.Note}).", ex);
        }
        finally
        {
            second?.Dispose();
            region?.Dispose();
        }
    }

    /// <summary>把结果 XLD 的每个对象拆成平台轮廓，保留多段结构；返回新增点数供聚合预算使用。</summary>
    private static int AppendContours(JlXLDCont source, List<VisionContour> output, CancellationToken token)
    {
        var added = 0;
        foreach (var contour in JlContourCodec.FromNative(source, token, MaxOutputPoints))
        {
            output.Add(contour with { Index = output.Count });
            added += contour.Points.Count;
        }
        return added;
    }

    private static JlXLDCont ToXld(VisionContour contour)
    {
        return JlContourCodec.ToNative(new[] { contour });
    }
}
