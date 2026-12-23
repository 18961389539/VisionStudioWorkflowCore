using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class RegionConnectedComponentsNode : IVisionNodeExecutor
{
    public string Type => "region.connectedComponents";

    private const int MaxDetailRows = 1000;

    private sealed record Candidate(int Id, long Area, int MinRow, int MinCol, int MaxRow, int MaxCol, int OriginalIndex, double MeanGray);
    private sealed record FilteredRow(int OriginalIndex, long Area, string Reason);

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ExecuteCoreAsync(context, node, cancellationToken);
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private ValueTask<NodeExecutorResult> ExecuteCoreAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var hasRegion = context.TryGetValue("region", out var regionValue);
        var hasLabelImage = context.TryGetValue("labelImage", out var labelValue);
        if (hasRegion == hasLabelImage)
            throw new InvalidOperationException("region.connectedComponents requires exactly one of region or labelImage.");
        var imageInput = context.TryGetValue("image", out var imageValue) ? imageValue.Require<VisionImage>("image") : null;

        var emptyPolicy = CoordinateValidation.RequireNonEmpty(node.GetString("emptyPolicy", "empty"), "emptyPolicy").ToLowerInvariant();
        if (emptyPolicy is not ("empty" or "fail")) throw new InvalidOperationException("region.connectedComponents emptyPolicy must be empty or fail.");
        var maxPixels = node.GetInt("maxPixels", 64_000_000);
        if (maxPixels is < 1000 or > 500_000_000)
            throw new InvalidOperationException("region.connectedComponents maxPixels must be within 1000..500000000.");
        var maxSourceMappings = node.GetInt("maxSourceMappings", 20_000);
        if (maxSourceMappings is < 0 or > 200_000)
            throw new InvalidOperationException("region.connectedComponents maxSourceMappings must be within 0..200000 (0 disables the mapping output).");
        var connectivity = node.GetString("connectivity", "8").Trim().ToLowerInvariant();
        if (connectivity is not ("4" or "8")) throw new InvalidOperationException("region.connectedComponents connectivity must be 4 or 8.");
        var connectivityValue = int.Parse(connectivity);

        var minArea = node.GetInt("minArea", 0);
        if (minArea is < 0 or > 1_000_000_000) throw new InvalidOperationException("region.connectedComponents minArea must be within 0..1000000000 pixels.");
        var maxArea = node.GetInt("maxArea", 0);
        if (maxArea is < 0 or > 1_000_000_000) throw new InvalidOperationException("region.connectedComponents maxArea must be 0 (unlimited) or 1..1000000000 pixels.");
        if (maxArea > 0 && maxArea < minArea)
            throw new InvalidOperationException($"region.connectedComponents area range is invalid: maxArea={maxArea} < minArea={minArea} (use maxArea=0 for no upper bound).");
        var maxRegions = node.GetInt("maxRegions", 10_000);
        if (maxRegions is < 1 or > VisionRegion.MaxComponents)
            throw new InvalidOperationException($"region.connectedComponents maxRegions must be within 1..{VisionRegion.MaxComponents}.");
        var sortBy = node.GetString("sortBy", "none").Trim().ToLowerInvariant();
        if (sortBy is not ("none" or "area" or "position" or "gray"))
            throw new InvalidOperationException("region.connectedComponents sortBy must be none, area, position or gray.");
        var sortDirection = node.GetString("sortDirection", "asc").Trim().ToLowerInvariant();
        if (sortDirection is not ("asc" or "desc"))
            throw new InvalidOperationException("region.connectedComponents sortDirection must be asc or desc.");
        if (sortBy == "gray" && imageInput is null)
            throw new InvalidOperationException("region.connectedComponents sortBy=gray requires the optional image input (same canvas size) to compute per-region mean gray.");

        VisionRegion? inputRegion = null;
        VisionImage? labelImage = null;
        int width, height;
        string inputKind;
        if (hasRegion)
        {
            inputKind = "region";
            inputRegion = regionValue.Require<VisionRegion>("region");
            if (inputRegion.Width < 1 || inputRegion.Height < 1)
                throw new InvalidOperationException("region.connectedComponents requires positive canvas dimensions.");
            if (inputRegion.Components is null)
                throw new InvalidOperationException("region.connectedComponents region.Components must be non-null.");
            if (inputRegion.Components.Count > 100_000)
                throw new InvalidOperationException("region.connectedComponents refuses more than 100000 input objects.");
            width = inputRegion.Width; height = inputRegion.Height;
        }
        else
        {
            inputKind = "labelImage";
            labelImage = labelValue.Require<VisionImage>("labelImage");
            if (labelImage.Mat.Empty()) throw new InvalidOperationException("region.connectedComponents labelImage must be non-empty.");
            if (labelImage.Mat.Channels() != 1 || labelImage.Mat.Depth() is not (MatType.CV_8U or MatType.CV_16U or MatType.CV_32S))
                throw new InvalidOperationException($"region.connectedComponents labelImage must be a single-channel 8U/16U/32S integer image; got channels={labelImage.Mat.Channels()}, depth={labelImage.Mat.Depth()}.");
            width = labelImage.Mat.Width; height = labelImage.Mat.Height;
        }
        if (width > 16384 || height > 16384)
            throw new InvalidOperationException("region.connectedComponents canvas must be at most 16384 per axis.");
        if ((long)width * height > maxPixels)
            throw new InvalidOperationException(
                $"region.connectedComponents.pixelBudgetExceeded: canvas is {width}x{height} ({(long)width * height} px), above maxPixels={maxPixels}.");
        if (imageInput is not null)
        {
            if (imageInput.Mat.Empty()) throw new InvalidOperationException("region.connectedComponents image input must be non-empty.");
            if (imageInput.Mat.Width != width || imageInput.Mat.Height != height)
                throw new InvalidOperationException($"region.connectedComponents image size mismatch: canvas={width}x{height}, image={imageInput.Mat.Width}x{imageInput.Mat.Height}.");
        }

        ComponentLabelMap? map = null;
        Mat? gray8 = null;
        try
        {
            if (hasRegion)
            {
                using var mask = JLVisionRegions.Mask(inputRegion!);
                map = ComponentLabelOps.FromBinaryMask(mask,
                    connectivityValue == 4 ? PixelConnectivity.Connectivity4 : PixelConnectivity.Connectivity8, cancellationToken);
            }
            else
            {
                map = ComponentLabelOps.FromLabelImage(labelImage!.Mat, cancellationToken);
            }

            var componentCount = map.Count;
            ComponentGraySums? graySums = null;
            if (imageInput is not null)
            {
                gray8 = RecognitionImageHelpers.ToGray8(imageInput.Mat);
                if (map.Labels is not null && componentCount > 0)
                    graySums = ComponentLabelOps.MeasureGray(gray8, map.Labels, componentCount, cancellationToken);
            }

            var candidates = new List<Candidate>(componentCount);
            var filteredRows = new List<FilteredRow>();
            var filteredCount = 0;
            for (var id = 1; id <= componentCount; id++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var area = map.Areas[id];
                if (area < minArea || maxArea > 0 && area > maxArea)
                {
                    filteredCount++;
                    if (filteredRows.Count < MaxDetailRows)
                        filteredRows.Add(new(map.OriginalIndices[id], area, area < minArea ? "belowMinArea" : "aboveMaxArea"));
                    continue;
                }
                var meanGray = graySums is null ? 0d : graySums.Value.Sum[id] / (double)Math.Max(1, area);
                candidates.Add(new Candidate(id, area, map.MinRows[id], map.MinCols[id], map.MaxRows[id], map.MaxCols[id], map.OriginalIndices[id], meanGray));
            }

            Comparison<Candidate> Compare = (a, b) =>
            {
                var primary = sortBy switch
                {
                    "area" => a.Area.CompareTo(b.Area),
                    "position" => a.MinRow != b.MinRow ? a.MinRow.CompareTo(b.MinRow) : a.MinCol.CompareTo(b.MinCol),
                    "gray" => a.MeanGray.CompareTo(b.MeanGray),
                    _ => 0
                };
                if (sortBy != "none" && sortDirection == "desc") primary = -primary;
                return primary != 0 ? primary : a.OriginalIndex.CompareTo(b.OriginalIndex);
            };
            if (sortBy != "none") candidates.Sort(Compare);
            else candidates.Sort((a, b) => a.OriginalIndex.CompareTo(b.OriginalIndex));

            var truncatedCount = Math.Max(0, candidates.Count - maxRegions);
            var truncated = truncatedCount > 0;
            var kept = candidates.Take(maxRegions).ToList();
            var truncatedRows = candidates.Skip(maxRegions).Take(MaxDetailRows)
                .Select(c => new FilteredRow(c.OriginalIndex, c.Area, "maxRegions")).ToList();

            var components = ComponentLabelOps.ExtractComponents(map.Labels, kept.Select(c => c.Id).ToList(), width, height, cancellationToken);
            var emittedRegion = new VisionRegion(width, height, components,
                hasRegion ? inputRegion!.CoordinateSystem : VisionRegion.ImagePixelCenterContract,
                hasRegion ? inputRegion!.SchemaVersion : 1,
                hasRegion ? inputRegion!.SourceRegionId : null);

            var holes = new ComponentHoleStats[emittedRegion.Components.Count];
            for (var i = 0; i < holes.Length; i++)
                holes[i] = ComponentLabelOps.MeasureHoles(emittedRegion.Components[i], cancellationToken);

            double[] qualities;
            string qualityModel;
            if (graySums is not null)
            {
                qualityModel = "otsu-eta-squared";
                qualities = new double[kept.Count];
                var sums = graySums.Value;
                for (var i = 0; i < kept.Count; i++)
                {
                    var id = kept[i].Id;
                    qualities[i] = EtaSquared(map.Areas[id], sums.Sum[id], sums.SumSquares[id],
                        sums.TotalSum, sums.TotalSquares, sums.TotalPixels);
                }
            }
            else
            {
                qualityModel = "circularity";
                var properties = RegionMeasurements.Read(emittedRegion, cancellationToken);
                qualities = new double[kept.Count];
                for (var i = 0; i < kept.Count && i < properties.Count; i++)
                    qualities[i] = Math.Clamp(double.IsFinite(properties[i].Circularity) ? properties[i].Circularity : 0d, 0d, 1d);
            }

            var result = Finish(emittedRegion, inputRegion, inputKind, map.IndexBasis, connectivityValue, emptyPolicy,
                maxPixels, maxSourceMappings, minArea, maxArea, maxRegions, sortBy, sortDirection,
                componentCount, filteredCount, truncated, truncatedCount, kept, filteredRows, truncatedRows,
                holes, qualities, qualityModel, graySums is not null, cancellationToken);
            return ValueTask.FromResult(result);
        }
        finally
        {
            gray8?.Dispose();
            map?.Dispose();
        }
    }

    private NodeExecutorResult Finish(
        VisionRegion emittedRegion, VisionRegion? inputRegion, string inputKind, string indexBasis,
        int connectivity, string emptyPolicy, int maxPixels, int maxSourceMappings,
        int minArea, int maxArea, int maxRegions, string sortBy, string sortDirection,
        int componentCount, int filteredCount, bool truncated, int truncatedCount,
        List<Candidate> kept, List<FilteredRow> filteredRows, List<FilteredRow> truncatedRows,
        ComponentHoleStats[] holes, double[] qualities, string qualityModel, bool hasGray,
        CancellationToken cancellationToken)
    {
        var baseResult = RegionNodeHelpers.Result(emittedRegion, cancellationToken);
        return RegionNodeHelpers.Complete(baseResult, cancellationToken, () =>
        {
            var emittedCount = emittedRegion.Components.Count;
            if (emittedCount == 0 && emptyPolicy == "fail")
                throw new InvalidOperationException("region.connectedComponents produced no components and emptyPolicy=fail.");
            var mappingsTruncated = maxSourceMappings == 0 || emittedCount > maxSourceMappings;
            string mappings;
            if (mappingsTruncated) mappings = "[]";
            else if (inputRegion is not null)
                mappings = RegionNodeHelpers.SourceMappings(emittedRegion, inputRegion, null, "connectedComponents", cancellationToken);
            else
                mappings = JsonSerializer.Serialize(new
                {
                    schemaVersion = 1, operation = "connectedComponents", sourceKind = "labelImage", indexBasis = "label-value",
                    coordinateSystem = emittedRegion.CoordinateSystem,
                    outputs = kept.Select((c, i) => new { outputIndex = i, originalIndex = c.OriginalIndex, labelValue = c.OriginalIndex })
                });

            var originalIndices = kept.Select(c => (double)c.OriginalIndex).ToArray();
            var qualitiesJson = JsonSerializer.Serialize(qualities);
            var holeCount = holes.Sum(h => (long)h.Count);
            var holeArea = holes.Sum(h => h.Area);
            var holeRows = kept.Select((c, i) => new
            {
                emittedIndex = i, originalIndex = c.OriginalIndex,
                holeCount = holes[i].Count, holeArea = holes[i].Area, largestHoleArea = holes[i].LargestArea
            }).ToArray();
            var holesJson = JsonSerializer.Serialize(new { schemaVersion = 1, holeCount, holeArea, components = holeRows });

            var emittedRows = kept.Select((c, i) => new
            {
                emittedIndex = i, originalIndex = c.OriginalIndex, area = c.Area,
                minRow = c.MinRow, minCol = c.MinCol, maxRow = c.MaxRow, maxCol = c.MaxCol,
                meanGray = hasGray ? c.MeanGray : (double?)null, quality = qualities[i],
                holeCount = holes[i].Count, holeArea = holes[i].Area
            }).ToArray();
            var filterDetails = JsonSerializer.Serialize(new
            {
                schemaVersion = 1, inputKind, indexBasis, connectivity, minArea, maxArea, maxRegions, sortBy, sortDirection,
                qualityModel, componentCount, emittedCount, filteredCount, truncated, truncatedCount,
                emitted = emittedRows,
                filtered = filteredRows.Select(r => new { originalIndex = r.OriginalIndex, area = r.Area, reason = r.Reason }).ToArray(),
                filteredDetailsTruncated = filteredCount > filteredRows.Count,
                truncatedComponents = truncatedRows.Select(r => new { originalIndex = r.OriginalIndex, area = r.Area, reason = r.Reason }).ToArray(),
                truncatedDetailsTruncated = truncatedCount > truncatedRows.Count
            });

            var diagnostics = CoordinateValidation.Diagnostics(Type,
                ("inputKind", inputKind), ("indexBasis", indexBasis), ("componentCount", componentCount),
                ("emittedCount", emittedCount), ("filteredCount", filteredCount), ("truncated", truncated),
                ("truncatedCount", truncatedCount), ("inputComponentCount", inputRegion?.Components.Count ?? 0),
                ("width", emittedRegion.Width), ("height", emittedRegion.Height), ("emptyPolicy", emptyPolicy),
                ("maxPixels", maxPixels), ("maxSourceMappings", maxSourceMappings), ("sourceMappingsTruncated", mappingsTruncated),
                ("connectivity", connectivity), ("minArea", minArea), ("maxArea", maxArea), ("maxRegions", maxRegions),
                ("sortBy", sortBy), ("sortDirection", sortDirection), ("qualityModel", qualityModel),
                ("holeCount", holeCount), ("coordinateSystem", emittedRegion.CoordinateSystem));

            var outputs = new Dictionary<string, VisionValue>(baseResult.Outputs)
            {
                ["diagnostics"] = VisionValue.String(diagnostics),
                ["componentCount"] = VisionValue.Integer(componentCount),
                ["emittedCount"] = VisionValue.Integer(emittedCount),
                ["filteredCount"] = VisionValue.Integer(filteredCount),
                ["truncated"] = VisionValue.Boolean(truncated),
                ["truncatedCount"] = VisionValue.Integer(truncatedCount),
                ["originalIndices"] = VisionValue.NumberList(originalIndices),
                ["qualitiesJson"] = VisionValue.String(qualitiesJson),
                ["holeCount"] = VisionValue.Integer(holeCount),
                ["sourceMappings"] = VisionValue.String(mappings),
                ["filterDetails"] = VisionValue.String(filterDetails),
                ["holesJson"] = VisionValue.String(holesJson),
                ["connectivity"] = VisionValue.Integer(connectivity)
            };
            var summary = new Dictionary<string, object?>(baseResult.Summary)
            {
                ["inputKind"] = inputKind, ["indexBasis"] = indexBasis,
                ["componentCount"] = componentCount, ["emittedCount"] = emittedCount, ["filteredCount"] = filteredCount,
                ["truncated"] = truncated, ["truncatedCount"] = truncatedCount,
                ["originalIndices"] = originalIndices, ["qualityModel"] = qualityModel, ["holeCount"] = holeCount,
                ["connectivity"] = connectivity, ["sortBy"] = sortBy, ["sortDirection"] = sortDirection,
                ["emptyPolicy"] = emptyPolicy, ["maxPixels"] = maxPixels, ["maxSourceMappings"] = maxSourceMappings,
                ["sourceMappingsTruncated"] = mappingsTruncated, ["sourceMappings"] = mappings,
                ["filterDetails"] = filterDetails, ["holesJson"] = holesJson, ["diagnostics"] = diagnostics
            };
            return baseResult with { Outputs = outputs, Summary = summary };
        });
    }

    private static double EtaSquared(long area, long sum, long sumSquares, long totalSum, long totalSquares, long totalPixels)
    {
        if (area <= 0 || totalPixels <= area) return 0;
        var n1 = (double)area; var n2 = totalPixels - n1;
        var mean1 = sum / n1; var mean2 = (totalSum - sum) / n2;
        var totalMean = totalSum / (double)totalPixels;
        var totalVariance = totalSquares / (double)totalPixels - totalMean * totalMean;
        if (!(totalVariance > 1e-12)) return 0;
        var between = (n1 / totalPixels) * (n2 / totalPixels) * (mean1 - mean2) * (mean1 - mean2);
        var eta = between / totalVariance;
        return double.IsFinite(eta) ? Math.Clamp(eta, 0d, 1d) : 0d;
    }
}
