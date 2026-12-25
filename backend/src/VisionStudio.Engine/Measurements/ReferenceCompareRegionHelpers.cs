using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

internal static class ReferenceCompareRegionHelpers
{
    internal static VisionRegion MergeRegionComponents(VisionRegion region, int width, int height, int distance)
    {
        var components = region.Components.ToList();
        if (components.Count <= 1) return region;
        var count = components.Count;
        var parent = Enumerable.Range(0, count).ToArray();
        int Find(int index) => parent[index] == index ? index : parent[index] = Find(parent[index]);
        var bounds = components.Select(component =>
        {
            var minX = component.Runs.Min(run => run.StartColumn);
            var maxX = component.Runs.Max(run => run.EndColumn);
            var minY = component.Runs[0].Row;
            var maxY = component.Runs[^1].Row;
            return (minX, maxX, minY, maxY);
        }).ToArray();
        for (var i = 0; i < count; i++)
        for (var j = i + 1; j < count; j++)
        {
            var dx = Math.Max(0, Math.Max(bounds[i].minX - bounds[j].maxX - 1, bounds[j].minX - bounds[i].maxX - 1));
            var dy = Math.Max(0, Math.Max(bounds[i].minY - bounds[j].maxY - 1, bounds[j].minY - bounds[i].maxY - 1));
            if (Math.Max(dx, dy) > distance) continue;
            var a = Find(i); var b = Find(j);
            if (a != b) parent[b] = a;
        }
        var groups = new Dictionary<int, List<VisionRegionRun>>();
        for (var i = 0; i < count; i++)
        {
            var root = Find(i);
            if (!groups.TryGetValue(root, out var runs)) { runs = []; groups[root] = runs; }
            runs.AddRange(components[i].Runs);
        }
        var merged = new List<VisionRegionComponent>();
        foreach (var runs in groups.Values)
        {
            var ordered = runs.OrderBy(run => run.Row).ThenBy(run => run.StartColumn).ToArray();
            merged.Add(new VisionRegionComponent(ordered));
        }
        return new VisionRegion(width, height, merged, region.CoordinateSystem, region.SchemaVersion, region.SourceRegionId);
    }
}
