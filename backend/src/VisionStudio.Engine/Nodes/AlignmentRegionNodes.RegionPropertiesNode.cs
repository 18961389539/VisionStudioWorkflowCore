using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class RegionPropertiesNode : IVisionNodeExecutor
{
    public string Type => "region.properties";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var selectBy = node.GetString("selectBy", "index").Trim().ToLowerInvariant();
        if (selectBy is not ("index" or "largest")) throw new InvalidOperationException("region.properties selectBy must be index or largest.");
        var index = node.GetInt("index", 0);
        if (index < 0) throw new InvalidOperationException("region.properties index must be nonnegative.");
        var emptyPolicy = node.GetString("emptyPolicy", "empty").Trim().ToLowerInvariant();
        if (emptyPolicy is not ("empty" or "fail")) throw new InvalidOperationException("region.properties emptyPolicy must be empty or fail.");
        var region = context.Require<VisionRegion>("region");
        if (region.Width < 1 || region.Height < 1) throw new InvalidOperationException("region.properties requires a non-empty region canvas.");
        if (region.Components.Count > 100_000) throw new InvalidOperationException("region.properties refuses more than 100000 region objects.");
        var properties = RegionMeasurements.Read(region, cancellationToken);
        var requestedIndex = index;
        if (selectBy == "largest" && properties.Count > 0)
            index = properties.OrderByDescending(p => p.Area).ThenBy(p => p.Center.X).ThenBy(p => p.Center.Y).ThenBy(p => p.Index).First().Index;
        var found = index < properties.Count;
        if (!found && emptyPolicy == "fail")
            throw new InvalidOperationException($"region.properties found no object: requestedIndex={requestedIndex}, selectedIndex={index}, objectCount={properties.Count}, selectBy={selectBy}.");
        RegionObjectProperties? selected = found ? properties[index] : null;
        double aspect = 0, equiv = 0, rectW = 0, rectH = 0;
        if (selected is { } p0)
        {
            rectW = p0.Rectangle.Width; rectH = p0.Rectangle.Height;
            aspect = rectH > 1e-12 ? rectW / rectH : 0;
            equiv = Math.Sqrt(Math.Max(0, p0.Area) / Math.PI) * 2;
        }
        var diag = CoordinateValidation.Diagnostics(Type, ("count", properties.Count), ("requestedIndex", requestedIndex),
            ("selectedIndex", found ? index : -1), ("selectBy", selectBy), ("found", found), ("emptyPolicy", emptyPolicy),
            ("sourceRegionId", region.SourceRegionId), ("coordinateSystem", region.CoordinateSystem),
            ("width", region.Width), ("height", region.Height),
            ("area", selected?.Area ?? 0), ("orientation", selected?.Orientation ?? 0),
            ("aspectRatio", aspect), ("equivalentDiameter", equiv),
            ("invalidGeometryCount", properties.Count(p => !p.GeometryValid)),
            ("geometryValid", selected?.GeometryValid), ("invalidFields", selected?.InvalidFields));
        var outputs = new Dictionary<string, VisionValue>
        {
            ["propertiesJson"] = VisionValue.String(JsonSerializer.Serialize(properties)),
            ["count"] = VisionValue.Integer(properties.Count),
            ["found"] = VisionValue.Boolean(found),
            ["diagnostics"] = VisionValue.String(diag)
        };
        if (selected is { } p)
        {
            outputs["area"] = VisionValue.Double(p.Area); outputs["center"] = VisionValue.Point(p.Center);
            outputs["orientation"] = VisionValue.Double(p.Orientation); outputs["perimeter"] = VisionValue.Double(p.Perimeter);
            outputs["circularity"] = VisionValue.Double(p.Circularity); outputs["rectangularity"] = VisionValue.Double(p.Rectangularity);
            outputs["rectangle"] = VisionValue.Rectangle(p.Rectangle);
            outputs["rectWidth"] = VisionValue.Double(rectW); outputs["rectHeight"] = VisionValue.Double(rectH);
            outputs["aspectRatio"] = VisionValue.Double(aspect); outputs["equivalentDiameter"] = VisionValue.Double(equiv);
            outputs["selectedIndex"] = VisionValue.Integer(index);
        }
        var summary = new Dictionary<string, object?> { ["count"] = properties.Count, ["found"] = found, ["requestedIndex"] = requestedIndex, ["selectedIndex"] = found ? index : -1, ["selectBy"] = selectBy, ["emptyPolicy"] = emptyPolicy, ["sourceRegionId"] = region.SourceRegionId, ["properties"] = properties, ["diagnostics"] = diag };
        if (selected is { } s) { summary["area"] = s.Area; summary["orientation"] = s.Orientation; summary["aspectRatio"] = aspect; }
        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
    }
}
