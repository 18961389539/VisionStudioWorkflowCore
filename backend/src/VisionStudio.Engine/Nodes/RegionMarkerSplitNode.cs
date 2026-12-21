using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class MarkerSplitNode : IVisionNodeExecutor
{
    public string Type => "region.markerSplit";

    private sealed class OwnedImages(IDisposable first, IDisposable second) : IDisposable
    {
        public void Dispose()
        {
            first.Dispose();
            second.Dispose();
        }
    }

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var mode = node.GetString("mode", "gradient").Trim().ToLowerInvariant() switch
        {
            "gradient" => "gradient",
            "distancetransform" => "distanceTransform",
            _ => throw new InvalidOperationException("region.markerSplit mode must be gradient or distanceTransform.")
        };
        var foregroundThreshold = node.GetInt("foregroundThreshold", 0);
        if (foregroundThreshold is < 0 or > 255)
            throw new InvalidOperationException("region.markerSplit foregroundThreshold must be within 0..255.");
        var invertForeground = node.GetBool("invertForeground", false);
        var seedValidation = node.GetString("seedValidation", "reject").Trim().ToLowerInvariant();
        if (seedValidation is not ("reject" or "warn"))
            throw new InvalidOperationException("region.markerSplit seedValidation must be reject or warn.");
        var seedBoundaryMargin = node.GetInt("seedBoundaryMargin", 2);
        if (seedBoundaryMargin is < 0 or > 64)
            throw new InvalidOperationException("region.markerSplit seedBoundaryMargin must be within 0..64.");
        var minBoundaryContrast = node.GetDouble("minBoundaryContrast", 8);
        if (!double.IsFinite(minBoundaryContrast) || minBoundaryContrast is < 0 or > 255)
            throw new InvalidOperationException("region.markerSplit minBoundaryContrast must be within 0..255.");

        var source = context.RequireImage("image").Mat;
        if (source.Empty() || source.Depth() != MatType.CV_8U || source.Channels() is not (1 or 3 or 4) ||
            source.Total() > 16_000_000 || Math.Min(source.Width, source.Height) < 3)
            throw new ArgumentException("Expected an 8-bit image, at least 3x3 and at most 16 MP.");
        using var gray = RecognitionImageHelpers.ToGray8(source);

        var rawMarkers = context.RequireImage("markers").Mat;
        if (rawMarkers.Size() != gray.Size() || rawMarkers.Type() != MatType.CV_8UC1)
            throw new ArgumentException("Provide a matching single-channel byte mask.");
        using var mask = new Mat();
        SurfaceDetectionAlgorithms.BinarizeMask(rawMarkers, mask);

        Mat? foreground = null;
        if (context.TryGetValue("foreground", out var foregroundValue))
            foreground = foregroundValue.Require<VisionImage>("foreground").Mat;

        var options = new MarkerSplitOptions(mode, foregroundThreshold, invertForeground,
            seedValidation, seedBoundaryMargin, minBoundaryContrast);
        using var prepared = MarkerSplitOps.Prepare(gray, mask, foreground, options, cancellationToken);

        using var rawLabels = new Mat(gray.Height, gray.Width, MatType.CV_8UC1, Scalar.All(0));
        string backend;
        if (VisionAlgorithmRuntime.SupportsJLVision)
        {
            backend = "jlvision";
            using var image = JLVisionImages.FromMat(prepared.Elevation);
            using var binary = JLVisionImages.FromMat(prepared.MarkersMask);
            using var region = binary.Threshold(1d, 255d);
            using var parts = region.Connection();
            using var basins = image.WatershedsMarker(parts);
            var basinRegion = JLVisionRegions.FromNative(basins, gray.Width, gray.Height, cancellationToken);
            using var nativeLabels = MarkerSplitOps.RasterizeRegion(basinRegion, cancellationToken);
            nativeLabels.CopyTo(rawLabels);
        }
        else
        {
            backend = "opencv";
            using var openCvLabels = MarkerSplitOps.WatershedOpenCv(prepared, cancellationToken);
            openCvLabels.CopyTo(rawLabels);
        }

        using var analysis = MarkerSplitOps.Analyze(prepared, rawLabels, backend, options, cancellationToken);

        VisionImage? labelsImage = null;
        VisionImage? boundaryImage = null;
        try
        {
            labelsImage = VisionImage.Own(analysis.Labels.Clone());
            boundaryImage = VisionImage.Own(analysis.BoundaryMask.Clone());
            var labelsVision = labelsImage;
            var boundaryVision = boundaryImage;
            labelsImage = null;
            boundaryImage = null;
            var owner = new OwnedImages(labelsVision, boundaryVision);
            return ValueTask.FromResult(NodeOutputContracts.CreateOwnedResult(owner, () =>
            {
                var regions = analysis.Regions;
                var areas = regions.Select(r => (double)r.Area).ToArray();
                var centroids = new double[regions.Count * 2];
                for (var i = 0; i < regions.Count; i++)
                {
                    centroids[i * 2] = regions[i].CentroidX;
                    centroids[i * 2 + 1] = regions[i].CentroidY;
                }
                var regionRows = regions.Select(r => new
                {
                    seedIndex = r.SeedIndex,
                    label = r.Label,
                    area = r.Area,
                    centroidX = r.CentroidX,
                    centroidY = r.CentroidY,
                    bboxX = r.BboxX,
                    bboxY = r.BboxY,
                    width = r.Width,
                    height = r.Height,
                    seedPixels = r.SeedPixels,
                    quality = r.Quality,
                    touchesBorder = r.TouchesBorder,
                    targetIndex = r.TargetIndex,
                    nearBoundary = r.NearBoundary,
                    boundaryDistancePx = r.BoundaryDistancePx
                }).ToArray();
                var regionsJson = JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    mode = analysis.Mode,
                    backend = analysis.Backend,
                    foregroundSource = analysis.ForegroundSource,
                    seedCount = analysis.SeedCount,
                    splitCount = analysis.SplitCount,
                    quality = analysis.Quality,
                    underSegmentationRisk = analysis.UnderSegmentationRisk,
                    overSegmentationRisk = analysis.OverSegmentationRisk,
                    targetCount = analysis.TargetCount,
                    regions = regionRows
                });
                var warningRows = analysis.Warnings.Select(w => new
                {
                    type = w.Type,
                    seedIndex = w.SeedIndex,
                    label = w.Label,
                    reason = w.Reason,
                    distancePx = w.DistancePx,
                    margin = w.Margin,
                    targetIndex = w.TargetIndex,
                    seedIndices = w.SeedIndices,
                    area = w.Area,
                    pixelsOutsideForeground = w.PixelsOutsideForeground
                }).ToArray();
                var warningsJson = JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    warningCount = warningRows.Length,
                    warnings = warningRows
                });
                var diagnostics = CoordinateValidation.Diagnostics(Type,
                    ("mode", analysis.Mode), ("backend", analysis.Backend),
                    ("seedCount", analysis.SeedCount), ("splitCount", analysis.SplitCount),
                    ("foregroundSource", analysis.ForegroundSource), ("foregroundPixels", analysis.ForegroundPixels),
                    ("targetCount", analysis.TargetCount),
                    ("targetsWithMultipleSeeds", analysis.TargetsWithMultipleSeeds),
                    ("targetsWithoutSeed", analysis.TargetsWithoutSeed),
                    ("basinsSpanningMultipleTargets", analysis.BasinsSpanningMultipleTargets),
                    ("seedsOutsideForeground", analysis.SeedsOutsideForeground),
                    ("seedPixelsOutsideForeground", analysis.SeedPixelsOutsideForeground),
                    ("seedBoundaryMargin", seedBoundaryMargin),
                    ("minBoundaryContrast", minBoundaryContrast),
                    ("weakBoundaryBasins", analysis.WeakBoundaryBasins),
                    ("meanBoundaryStrength", analysis.MeanBoundaryStrength),
                    ("quality", analysis.Quality), ("boundaryPixels", analysis.BoundaryPixels),
                    ("unassignedPixels", analysis.UnassignedPixels),
                    ("underSegmentationRisk", analysis.UnderSegmentationRisk),
                    ("overSegmentationRisk", analysis.OverSegmentationRisk),
                    ("warningCount", warningRows.Length),
                    ("coordinateSystem", VisionRegion.ImagePixelCenterContract),
                    ("width", gray.Width), ("height", gray.Height));
                var outputs = new Dictionary<string, VisionValue>
                {
                    ["image"] = VisionValue.Image(labelsVision),
                    ["count"] = VisionValue.Integer(analysis.SplitCount),
                    ["region"] = VisionValue.Region(analysis.Region),
                    ["boundaryMask"] = VisionValue.Image(boundaryVision),
                    ["seedCount"] = VisionValue.Integer(analysis.SeedCount),
                    ["splitCount"] = VisionValue.Integer(analysis.SplitCount),
                    ["underSegmentationRisk"] = VisionValue.Boolean(analysis.UnderSegmentationRisk),
                    ["overSegmentationRisk"] = VisionValue.Boolean(analysis.OverSegmentationRisk),
                    ["quality"] = VisionValue.Double(analysis.Quality),
                    ["areas"] = VisionValue.NumberList(areas),
                    ["centroids"] = VisionValue.NumberList(centroids),
                    ["regionsJson"] = VisionValue.String(regionsJson),
                    ["warningsJson"] = VisionValue.String(warningsJson),
                    ["warningCount"] = VisionValue.Integer(warningRows.Length),
                    ["foregroundSource"] = VisionValue.String(analysis.ForegroundSource),
                    ["diagnostics"] = VisionValue.String(diagnostics)
                };
                var summary = new Dictionary<string, object?>
                {
                    [NodeSummaryKeys.AlgorithmBackend] = analysis.Backend,
                    ["count"] = analysis.SplitCount,
                    ["seedCount"] = analysis.SeedCount,
                    ["splitCount"] = analysis.SplitCount,
                    ["quality"] = analysis.Quality,
                    ["underSegmentationRisk"] = analysis.UnderSegmentationRisk,
                    ["overSegmentationRisk"] = analysis.OverSegmentationRisk,
                    ["foregroundSource"] = analysis.ForegroundSource,
                    ["warningCount"] = warningRows.Length,
                    ["diagnostics"] = diagnostics
                };
                return new NodeExecutorResult(outputs, summary);
            }, cancellationToken));
        }
        catch
        {
            labelsImage?.Dispose();
            boundaryImage?.Dispose();
            throw;
        }
    }
}
