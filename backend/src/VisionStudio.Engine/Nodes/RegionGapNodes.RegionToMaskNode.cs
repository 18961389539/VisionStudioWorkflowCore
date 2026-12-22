using System.Runtime.InteropServices;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed class RegionToMaskNode : IVisionNodeExecutor
{
    public string Type => "region.toMask";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var region = context.Require<VisionRegion>("region");
        if (region.Width < 1 || region.Height < 1)
            throw new InvalidOperationException("region.toMask requires positive canvas dimensions.");
        var maxPixels = node.GetInt("maxPixels", 64_000_000);
        if (maxPixels is < 1000 or > 500_000_000)
            throw new InvalidOperationException("region.toMask maxPixels must be within 1000..500000000.");
        if ((long)region.Width * region.Height > maxPixels)
            throw new InvalidOperationException(
                $"region.toMask.pixelBudgetExceeded: canvas is {region.Width}x{region.Height} ({(long)region.Width * region.Height} px), above maxPixels={maxPixels}.");
        var foreground = node.GetInt("foreground", 255);
        var background = node.GetInt("background", 0);
        if (foreground is < 0 or > 255 || background is < 0 or > 255)
            throw new InvalidOperationException("region.toMask foreground and background must be within 0..255.");
        if (foreground == background) throw new InvalidOperationException("region.toMask foreground and background must differ.");
        var emitLabels = node.GetBool("emitLabels", false);
        var roundTripSafe = foreground > 0;
        var warnings = new List<object>();
        if (!roundTripSafe) warnings.Add(new { code = "nonzero-roundtrip-impossible", foreground, background, message = "region.fromMask uses a non-zero threshold, so foreground=0 cannot be recovered." });

        var mask = new Mat(region.Height, region.Width, MatType.CV_8UC1, Scalar.All(background));
        var labels = emitLabels ? new Mat(region.Height, region.Width, MatType.CV_32SC1, Scalar.All(0)) : null;
        try
        {
            var step = (int)mask.Step();
            var buffer = new byte[step * region.Height];
            if (background != 0) Array.Fill(buffer, (byte)background);
            var labelStep = labels is null ? 0 : (int)labels.Step();
            var labelBuffer = labels is null ? Array.Empty<int>() : new int[labelStep / sizeof(int) * region.Height];
            long area = 0;
            long overlapPixels = 0;
            for (var componentIndex = 0; componentIndex < region.Components.Count; componentIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var run in region.Components[componentIndex].Runs)
                {
                    var length = run.EndColumn - run.StartColumn + 1;
                    var rowOffset = run.Row * step + run.StartColumn;
                    // 面积按像素并集统计：跨组件重叠像素只计一次，重叠数单独报告。
                    for (var offset = 0; offset < length; offset++)
                    {
                        if (buffer[rowOffset + offset] == (byte)background) area++;
                        else overlapPixels++;
                        buffer[rowOffset + offset] = (byte)foreground;
                    }
                    if (labels is not null) Array.Fill(labelBuffer, componentIndex + 1, run.Row * (labelStep / sizeof(int)) + run.StartColumn, length);
                }
            }
            if (overlapPixels > 0)
                warnings.Add(new
                {
                    code = "overlapping-components",
                    overlapPixels,
                    areaRule = "pixel-union",
                    labelRule = emitLabels ? "last-component-wins" : "not-applicable"
                });
            Marshal.Copy(buffer, 0, mask.Data, buffer.Length);
            if (labels is not null) Marshal.Copy(labelBuffer, 0, labels.Data, labelBuffer.Length);
            cancellationToken.ThrowIfCancellationRequested();

            var image = VisionImage.Own(mask);
            mask = null!;
            var labelImage = labels is null ? null : VisionImage.Own(labels);
            labels = null;
            return ValueTask.FromResult(NodeOutputContracts.CreateOwnedResult(image, () =>
            {
                var mappings = JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    labelZero = "background",
                    areaRule = "pixel-union",
                    overlapPixels,
                    labelOverlapPolicy = emitLabels ? "last-component-wins" : "not-applicable",
                    labels = region.Components.Select((component, index) => new { label = index + 1, objectIndex = index, runPixels = component.Runs.Sum(r => (long)r.EndColumn - r.StartColumn + 1) }).ToArray()
                });
                var warningsJson = JsonSerializer.Serialize(warnings);
                var diagnostics = CoordinateValidation.Diagnostics(Type, ("width", region.Width), ("height", region.Height),
                    ("count", region.Components.Count), ("area", area), ("overlapPixels", overlapPixels),
                    ("foreground", foreground), ("background", background),
                    ("roundTripSafe", roundTripSafe), ("warningCount", warnings.Count), ("labelsEmitted", labelImage is not null));
                var outputs = new Dictionary<string, VisionValue>
                {
                    ["image"] = VisionValue.Image(image), ["width"] = VisionValue.Integer(region.Width),
                    ["height"] = VisionValue.Integer(region.Height), ["area"] = VisionValue.Integer(area),
                    ["count"] = VisionValue.Integer(region.Components.Count), ["sourceMappings"] = VisionValue.String(mappings),
                    ["warningCount"] = VisionValue.Integer(warnings.Count), ["warningsJson"] = VisionValue.String(warningsJson),
                    ["diagnostics"] = VisionValue.String(diagnostics)
                };
                if (labelImage is not null) outputs["labelImage"] = VisionValue.Image(labelImage);
                return new NodeExecutorResult(outputs,
                    new Dictionary<string, object?>
                    {
                        ["width"] = region.Width, ["height"] = region.Height, ["count"] = region.Components.Count,
                        ["area"] = area, ["foreground"] = foreground, ["background"] = background,
                        ["roundTripSafe"] = roundTripSafe, ["warningCount"] = warnings.Count, ["warningsJson"] = warningsJson,
                        ["labelsEmitted"] = labelImage is not null, ["sourceMappings"] = mappings,
                        ["unit"] = "px", ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
                    });
            }, cancellationToken));
        }
        finally
        {
            mask?.Dispose();
            labels?.Dispose();
        }
    }
}
