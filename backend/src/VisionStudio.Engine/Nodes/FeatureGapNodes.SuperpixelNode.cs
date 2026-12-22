using System.Buffers;
using System.Runtime.InteropServices;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 行业件补全批：超像素预分割 + 轮廓匹配。
///
/// 这两个是第十节的 P2 项——不是每台设备都用得上，但缺了就只能整体换工具链：
/// 纹理件没有规则预分割、低对比件没有形状匹配。两者都输出可直接接下游的类型
/// （Region / 数值），不引入新端口类型。
/// </summary>
public sealed class SuperpixelNode : IVisionNodeExecutor
{
    public string Type => "feature.superpixel";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var source = context.RequireImage("image");
        var sourceMat = source.Mat;
        if (sourceMat.Empty()) throw new InvalidOperationException("feature.superpixel requires a non-empty image.");
        if (sourceMat.Depth() != MatType.CV_8U)
            throw new InvalidOperationException("feature.superpixel requires an 8-bit image; convert 16-bit sources with image.depthScale first.");
        if (sourceMat.Channels() is not (1 or 3 or 4))
            throw new InvalidOperationException(
                $"feature.superpixel.unsupportedChannels: SLIC requires 1, 3 or 4 channels, got {sourceMat.Channels()}. Split or merge channels first.");
        var maxPixels = node.GetInt("maxPixels", 20_000_000);
        if (maxPixels is < 1 or > 200_000_000)
            throw new InvalidOperationException("feature.superpixel maxPixels must be within 1..200000000.");
        if ((long)sourceMat.Width * sourceMat.Height > maxPixels)
            throw new InvalidOperationException(
                $"feature.superpixel.pixelBudgetExceeded: image is {sourceMat.Width}x{sourceMat.Height} ({(long)sourceMat.Width * sourceMat.Height} pixels), above maxPixels={maxPixels}.");

        var regionSize = node.GetInt("regionSize", 10);
        if (regionSize is < 2 or > 200) throw new InvalidOperationException("feature.superpixel regionSize must be within 2..200.");
        var ruler = node.GetDouble("ruler", 10);
        if (!double.IsFinite(ruler) || ruler is < 1 or > 100) throw new InvalidOperationException("feature.superpixel ruler must be within 1..100.");
        var iterations = node.GetInt("iterations", 5);
        if (iterations is < 1 or > 20) throw new InvalidOperationException("feature.superpixel iterations must be within 1..20.");
        var enforce = node.GetBool("enforceConnectivity", true);

        var segmentation = SuperpixelAlgorithms.Segment(sourceMat, regionSize, ruler, iterations, enforce);
        using var labels = segmentation.Labels;
        using var boundary = segmentation.Boundary;

        var (components, pixelCount, labelCount, fragmentedLabelCount) = BuildComponentsByLabel(labels, enforce, cancellationToken);
        var region = new VisionRegion(labels.Width, labels.Height, components);
        var minimumSide = Math.Min(labels.Width, labels.Height);
        var degeneratePartition = regionSize * 2 >= minimumSide || (long)regionSize * regionSize * 4 >= (long)labels.Width * labels.Height;

        var boundaryImage = VisionImage.Own(boundary.Clone());
        var labelsImage = VisionImage.Own(labels.Clone());
        return ValueTask.FromResult(NodeOutputContracts.CreateOwnedResult(labelsImage, () =>
        {
            var diagnostics = CoordinateValidation.Diagnostics(Type, ("regionSize", regionSize), ("ruler", ruler),
                ("iterations", iterations), ("enforceConnectivity", enforce), ("count", components.Count),
                ("labelCount", labelCount), ("fragmentedLabelCount", fragmentedLabelCount),
                ("warningCodes", degeneratePartition ? "degeneratePartition" : "none"),
                ("pixelCount", pixelCount), ("width", labels.Width), ("height", labels.Height));
            return new NodeExecutorResult(
                new Dictionary<string, VisionValue>
                {
                    ["region"] = VisionValue.Region(region), ["labels"] = VisionValue.Image(labelsImage),
                    ["boundary"] = VisionValue.Image(boundaryImage),
                    ["count"] = VisionValue.Integer(components.Count),
                    ["labelCount"] = VisionValue.Integer(labelCount),
                    ["fragmentedLabelCount"] = VisionValue.Integer(fragmentedLabelCount),
                    ["meanSize"] = VisionValue.Double(components.Count > 0 ? pixelCount / (double)components.Count : 0),
                    ["diagnostics"] = VisionValue.String(diagnostics)
                },
                new Dictionary<string, object?>
                {
                    ["count"] = components.Count, ["meanSize"] = components.Count > 0 ? pixelCount / (double)components.Count : 0,
                    ["labelCount"] = labelCount, ["fragmentedLabelCount"] = fragmentedLabelCount,
                    ["degeneratePartition"] = degeneratePartition, ["pixelCount"] = pixelCount, ["regionSize"] = regionSize,
                    ["ruler"] = ruler, ["iterations"] = iterations, ["enforceConnectivity"] = enforce,
                    ["width"] = labels.Width, ["height"] = labels.Height,
                    ["algorithmBackend"] = "opencv", ["diagnostics"] = diagnostics
                });
        }, cancellationToken));
    }

    private static (List<VisionRegionComponent> Components, long PixelCount, int LabelCount, int FragmentedLabelCount)
        BuildComponentsByLabel(Mat labels, bool enforceConnectivity, CancellationToken cancellationToken)
    {
        var runsByLabel = new SortedDictionary<int, List<VisionRegionRun>>();
        var width = labels.Width;
        var height = labels.Height;
        if (width <= 0 || height <= 0) return ([], 0, 0, 0);
        long pixelCount = 0;
        var rowBuffer = ArrayPool<int>.Shared.Rent(width);
        var previousRuns = new List<(int Label, int Start, int End, int RunIndex)>();
        var parents = new List<int>();
        int Find(int index) { while (parents[index] != index) { parents[index] = parents[parents[index]]; index = parents[index]; } return index; }
        void Union(int left, int right) { left = Find(left); right = Find(right); if (left != right) parents[right] = left; }
        try
        {
            for (var y = 0; y < height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Marshal.Copy(labels.Ptr(y), rowBuffer, 0, width);
                var currentRuns = new List<(int Label, int Start, int End, int RunIndex)>();
                var runStart = 0;
                var runLabel = rowBuffer[0];
                for (var x = 1; x <= width; x++)
                {
                    var label = x < width ? rowBuffer[x] : int.MinValue;
                    if (label == runLabel) continue;
                    if (!runsByLabel.TryGetValue(runLabel, out var runs)) runsByLabel[runLabel] = runs = [];
                    runs.Add(new VisionRegionRun(y, runStart, x - 1));
                    pixelCount += x - runStart;
                    var runIndex = parents.Count;
                    parents.Add(runIndex);
                    currentRuns.Add((runLabel, runStart, x - 1, runIndex));
                    if (!enforceConnectivity)
                    {
                        foreach (var prior in previousRuns)
                        {
                            if (prior.Label == runLabel && prior.End >= runStart && prior.Start <= x - 1)
                                Union(runIndex, prior.RunIndex);
                        }
                    }
                    runLabel = label;
                    runStart = x;
                }
                previousRuns = currentRuns;
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(rowBuffer);
        }

        var componentRuns = new Dictionary<int, List<VisionRegionRun>>();
        if (enforceConnectivity)
        {
            foreach (var pair in runsByLabel)
            {
                cancellationToken.ThrowIfCancellationRequested();
                componentRuns[componentRuns.Count] = pair.Value;
            }
        }
        else
        {
            // Rebuild grouped runs from the original per-label rows using each run's root.
            var cursor = 0;
            foreach (var pair in runsByLabel)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var run in pair.Value)
                {
                    var root = Find(cursor++);
                    if (!componentRuns.TryGetValue(root, out var runs)) componentRuns[root] = runs = [];
                    runs.Add(run);
                }
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        var components = componentRuns.OrderBy(pair => pair.Key).Select(pair => new VisionRegionComponent(pair.Value)).ToList();
        var connectedCount = components.Count;
        return (components, pixelCount, runsByLabel.Count, Math.Max(0, runsByLabel.Count - connectedCount));
    }
}
