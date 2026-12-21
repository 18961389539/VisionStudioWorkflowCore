using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class RegionFillHolesNode : IVisionNodeExecutor
{
    public string Type => "region.fillHoles";

    private sealed class OwnedImages(IDisposable first, IDisposable second) : IDisposable
    {
        public void Dispose() { first.Dispose(); second.Dispose(); }
    }

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var region = context.Require<VisionRegion>("region");
        if (region.Width < 1 || region.Height < 1)
            throw new InvalidOperationException("region.fillHoles requires positive canvas dimensions.");
        if (region.Components is null)
            throw new InvalidOperationException("region.fillHoles region.Components must be non-null.");
        if (region.Width > 16384 || region.Height > 16384)
            throw new InvalidOperationException("region.fillHoles canvas must be at most 16384 per axis.");
        if (region.Components.Count > 100_000)
            throw new InvalidOperationException("region.fillHoles refuses more than 100000 input objects.");
        var emptyPolicy = CoordinateValidation.RequireNonEmpty(node.GetString("emptyPolicy", "empty"), "emptyPolicy").ToLowerInvariant();
        if (emptyPolicy is not ("empty" or "fail")) throw new InvalidOperationException("region.fillHoles emptyPolicy must be empty or fail.");
        var maxPixels = node.GetInt("maxPixels", 64_000_000);
        if (maxPixels is < 1000 or > 500_000_000)
            throw new InvalidOperationException("region.fillHoles maxPixels must be within 1000..500000000.");
        if ((long)region.Width * region.Height > maxPixels)
            throw new InvalidOperationException(
                $"region.fillHoles.pixelBudgetExceeded: canvas is {region.Width}x{region.Height} ({(long)region.Width * region.Height} px), above maxPixels={maxPixels}.");
        var maxHolesReported = node.GetInt("maxHolesReported", 2000);
        if (maxHolesReported is < 0 or > 100_000)
            throw new InvalidOperationException("region.fillHoles maxHolesReported must be within 0..100000.");
        var maxHoleArea = node.GetInt("maxHoleArea", 0);
        if (maxHoleArea is < 0 or > 100_000_000)
            throw new InvalidOperationException("region.fillHoles maxHoleArea must be 0 (unlimited) or 1..100000000.");
        var processMode = node.GetString("processMode", "union").Trim().ToLowerInvariant() switch
        {
            "union" => "union",
            "perobject" => "perObject",
            _ => throw new InvalidOperationException("region.fillHoles processMode must be union or perObject.")
        };
        var fillMode = node.GetString("fillMode", "all").Trim().ToLowerInvariant();
        if (fillMode is not ("all" or "level"))
            throw new InvalidOperationException("region.fillHoles fillMode must be all or level.");
        var holeLevel = node.GetInt("holeLevel", 1);
        if (holeLevel is < 1 or > 16)
            throw new InvalidOperationException("region.fillHoles holeLevel must be within 1..16.");
        var preserveLargeHoles = node.GetBool("preserveLargeHoles", true);

        var options = new HoleFillOptions(Type, processMode, fillMode, holeLevel, maxHoleArea, preserveLargeHoles);
        using var fill = HoleFillOps.Fill(region, options, cancellationToken);
        var filledRegion = fill.Region;
        var result = RegionNodeHelpers.Result(filledRegion, cancellationToken);
        var baseImage = result.Outputs["image"].Require<VisionImage>("image");
        VisionImage? changedImage = null;
        try
        {
            changedImage = VisionImage.Own(fill.ChangedMask.Clone());
            var changedVision = changedImage;
            changedImage = null;
            var owner = new OwnedImages(baseImage, changedVision);
            return ValueTask.FromResult(NodeOutputContracts.CreateOwnedResult(owner, () =>
            {
                var outCount = result.Summary.TryGetValue("count", out var countValue) ? Convert.ToInt32(countValue) : 0;
                if (outCount == 0 && emptyPolicy == "fail")
                    throw new InvalidOperationException("region.fillHoles produced an empty region and emptyPolicy=fail.");
                var areaBefore = fill.AreaBefore;
                var areaAfter = fill.AreaAfter;
                var areaDiff = areaAfter - areaBefore;
                var holesReported = fill.Holes.Take(maxHolesReported).Select(h => new
                {
                    holeIndex = h.HoleIndex,
                    kind = h.Kind,
                    objectIndex = h.ObjectIndex < 0 ? (int?)null : h.ObjectIndex,
                    label = h.Label,
                    area = h.Area,
                    x = h.X,
                    y = h.Y,
                    open = h.Open,
                    level = h.Level,
                    filled = h.Filled,
                    preservedLarge = h.PreservedLarge,
                    reason = h.Reason
                }).ToArray();
                var diagnosticsTruncated = fill.Holes.Count > holesReported.Length;
                var holesJson = JsonSerializer.Serialize(holesReported);
                var diagnostics = CoordinateValidation.Diagnostics(Type,
                    ("inputComponentCount", region.Components.Count), ("outputCount", outCount),
                    ("width", region.Width), ("height", region.Height), ("emptyPolicy", emptyPolicy),
                    ("processMode", processMode), ("fillMode", fillMode), ("holeLevel", holeLevel),
                    ("maxHoleArea", maxHoleArea), ("preserveLargeHoles", preserveLargeHoles),
                    ("areaBefore", areaBefore), ("areaAfter", areaAfter), ("areaDiff", areaDiff),
                    ("filledPixels", fill.FilledPixels), ("internalHoleCount", fill.InternalHoleCount),
                    ("holeCount", fill.InternalHoleCount), ("filledHoleCount", fill.FilledHoleCount),
                    ("unfilledHoleCount", fill.UnfilledHoleCount), ("preservedLargeHoleCount", fill.PreservedLargeHoleCount),
                    ("externalBackgroundCount", fill.ExternalBackgroundCount),
                    ("externalBackgroundPixels", fill.ExternalBackgroundPixels),
                    ("holesReported", holesReported.Length), ("diagnosticsTruncated", diagnosticsTruncated),
                    ("holes", holesReported));
                var outputs = new Dictionary<string, VisionValue>(result.Outputs)
                {
                    ["diagnostics"] = VisionValue.String(diagnostics),
                    ["holesJson"] = VisionValue.String(holesJson),
                    ["holeCount"] = VisionValue.Integer(fill.InternalHoleCount),
                    ["diagnosticsTruncated"] = VisionValue.Boolean(diagnosticsTruncated),
                    ["filledPixels"] = VisionValue.Integer(fill.FilledPixels),
                    ["areaBefore"] = VisionValue.Integer(areaBefore),
                    ["areaAfter"] = VisionValue.Integer(areaAfter),
                    ["areaDiff"] = VisionValue.Integer(areaDiff),
                    ["internalHoleCount"] = VisionValue.Integer(fill.InternalHoleCount),
                    ["filledHoleCount"] = VisionValue.Integer(fill.FilledHoleCount),
                    ["unfilledHoleCount"] = VisionValue.Integer(fill.UnfilledHoleCount),
                    ["preservedLargeHoleCount"] = VisionValue.Integer(fill.PreservedLargeHoleCount),
                    ["externalBackgroundCount"] = VisionValue.Integer(fill.ExternalBackgroundCount),
                    ["externalBackgroundPixels"] = VisionValue.Integer(fill.ExternalBackgroundPixels),
                    ["changedMask"] = VisionValue.Image(changedVision)
                };
                var summary = new Dictionary<string, object?>(result.Summary)
                {
                    ["inputComponentCount"] = region.Components.Count,
                    ["diagnostics"] = diagnostics, ["emptyPolicy"] = emptyPolicy,
                    ["processMode"] = processMode, ["fillMode"] = fillMode, ["holeLevel"] = holeLevel,
                    ["maxPixels"] = maxPixels, ["maxHoleArea"] = maxHoleArea, ["preserveLargeHoles"] = preserveLargeHoles,
                    ["areaBefore"] = areaBefore, ["areaAfter"] = areaAfter, ["areaDiff"] = areaDiff,
                    ["filledPixels"] = fill.FilledPixels, ["holeCount"] = fill.InternalHoleCount,
                    ["internalHoleCount"] = fill.InternalHoleCount, ["filledHoleCount"] = fill.FilledHoleCount,
                    ["unfilledHoleCount"] = fill.UnfilledHoleCount, ["preservedLargeHoleCount"] = fill.PreservedLargeHoleCount,
                    ["externalBackgroundCount"] = fill.ExternalBackgroundCount,
                    ["externalBackgroundPixels"] = fill.ExternalBackgroundPixels,
                    ["holesReported"] = holesReported.Length, ["diagnosticsTruncated"] = diagnosticsTruncated,
                    ["holes"] = holesReported
                };
                return result with { Outputs = outputs, Summary = summary };
            }, cancellationToken));
        }
        catch
        {
            baseImage.Dispose();
            changedImage?.Dispose();
            throw;
        }
    }
}
