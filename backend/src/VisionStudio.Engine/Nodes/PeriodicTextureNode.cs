using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Algorithms.OpenCv.Surface;

namespace VisionStudio.Engine.Nodes;

public sealed class PeriodicTextureNode : IVisionNodeExecutor
{
    public string Type => "defect.periodicTexture";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context,
        NodeDefinition node,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var image = context.RequireImage("image");
        if (image.Mat.Empty())
            throw new InvalidOperationException("defect.periodicTexture requires a non-empty image.");

        var minPeriodPx = node.GetDouble("minPeriodPx", 4.0);
        var maxPeriodPx = node.GetDouble("maxPeriodPx", 64.0);
        var minAngleDeg = node.GetDouble("minAngleDeg", -90.0);
        var maxAngleDeg = node.GetDouble("maxAngleDeg", 90.0);
        var minPeakRatio = node.GetDouble("minPeakRatio", 0.25);
        var residualThreshold = node.GetDouble("residualThreshold", 25.0);
        var minPeriodsRequired = node.GetInt("minPeriodsRequired", 4);

        var roi = ContourNodesHelper.ResolveRoi(context, node);
        using var roiMask = roi?.BuildMaskForMeasurement(image.Mat.Size(), cancellationToken);
        Mat? grayFloat = null;
        Mat? ownedGray = null;
        try
        {
            grayFloat = PreprocessImageHelpers.ToGrayFloat32(image.Mat, out _, out ownedGray, null);
            using var res = PeriodicTexture.Analyze(
                grayFloat,
                roiMask,
                minPeriodPx,
                maxPeriodPx,
                minAngleDeg,
                maxAngleDeg,
                minPeakRatio,
                residualThreshold,
                minPeriodsRequired,
                cancellationToken);

            var defectRegion = ImageDifferenceMetrics.RegionFromMask(res.DefectMask, image.Width, image.Height);
            var hasDefect = defectRegion.Components.Count > 0;
            var decision = !res.Reliable ? "REVIEW" : hasDefect ? "NG" : "OK";

            var diag = CoordinateValidation.Diagnostics(
                Type,
                ("periodPx", res.PeriodPx),
                ("orientationDeg", res.OrientationDeg),
                ("peakRatio", res.PeakRatio),
                ("periodCount", res.PeriodCountAlongAxis),
                ("reliable", res.Reliable),
                ("reason", res.Reason),
                ("defectCount", defectRegion.Components.Count),
                ("decision", decision));

            var outputs = new Dictionary<string, VisionValue>
            {
                ["periodPx"] = VisionValue.Double(res.PeriodPx),
                ["orientationDeg"] = VisionValue.Double(res.OrientationDeg),
                ["phaseMap"] = VisionValue.Image(VisionImage.Own(res.PhaseMap.Clone())),
                ["residualImage"] = VisionValue.Image(VisionImage.Own(res.ResidualImage.Clone())),
                ["defectRegion"] = VisionValue.Region(defectRegion),
                ["validMask"] = VisionValue.Image(VisionImage.Own(res.ValidMask.Clone())),
                ["reliable"] = VisionValue.Boolean(res.Reliable),
                ["decision"] = VisionValue.String(decision),
                ["diagnostics"] = VisionValue.String(diag)
            };

            var summary = new Dictionary<string, object?>
            {
                ["periodPx"] = res.PeriodPx,
                ["orientationDeg"] = res.OrientationDeg,
                ["peakRatio"] = res.PeakRatio,
                ["reliable"] = res.Reliable,
                ["decision"] = decision,
                ["defectCount"] = defectRegion.Components.Count,
                ["reason"] = res.Reason
            };

            return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
        }
        finally
        {
            ownedGray?.Dispose();
        }
    }
}
