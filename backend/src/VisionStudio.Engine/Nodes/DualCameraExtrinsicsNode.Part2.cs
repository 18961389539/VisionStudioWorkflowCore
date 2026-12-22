using System.Globalization;
using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

public sealed partial class DualCameraExtrinsicsNode
{

    private static object BuildExclusionComparison(
        HashSet<int> excluded,
        FitResult? before,
        string? beforeError,
        FitResult after,
        IReadOnlyList<Observation> observations,
        IReadOnlyList<int> beforeIndices,
        IReadOnlyList<int> afterIndices)
    {
        if (excluded.Count == 0)
        {
            return new
            {
                applied = false,
                excludedPairIndices = Array.Empty<int>(),
                before = (object?)null,
                beforeError = (string?)null,
                after = (object?)null,
                baselineDelta = (double?)null,
                translationRmsDelta = (double?)null,
                rotationRmsDelta = (double?)null,
                rawBaselineBefore = (double?)null,
                rawBaselineAfter = (double?)null,
                rawBaselineDelta = (double?)null
            };
        }

        object Side(FitResult result, IReadOnlyList<int> indices) => new
        {
            baseline = BaselineOf(result.Mean),
            translationRms = result.Residuals.TranslationRms,
            rotationRmsDeg = result.Residuals.RotationRmsDeg,
            pairCount = indices.Count,
            inlierCount = result.InlierIndices.Length,
            removedPairCount = result.OutlierIndices.Length,
            rawBaseline = RawBaseline(observations, indices)
        };
        var afterSide = Side(after, afterIndices);
        var beforeSide = before is null ? null : Side(before, beforeIndices);
        var rawBefore = RawBaseline(observations, beforeIndices);
        var rawAfter = RawBaseline(observations, afterIndices);
        return new
        {
            applied = true,
            excludedPairIndices = excluded.OrderBy(index => index).ToArray(),
            before = beforeSide,
            beforeError,
            after = afterSide,
            baselineDelta = before is null ? (double?)null : BaselineOf(after.Mean) - BaselineOf(before.Mean),
            translationRmsDelta = before is null ? (double?)null : after.Residuals.TranslationRms - before.Residuals.TranslationRms,
            rotationRmsDelta = before is null ? (double?)null : after.Residuals.RotationRmsDeg - before.Residuals.RotationRmsDeg,
            rawBaselineBefore = rawBefore,
            rawBaselineAfter = rawAfter,
            rawBaselineDelta = rawAfter - rawBefore
        };
    }

    private static double RawBaseline(IReadOnlyList<Observation> observations, IReadOnlyList<int> indices)
        => BaselineOf(MeanRigid(indices.Select(index => observations[index].Relative).ToArray()));

    private static SupportReport BuildSupportReport(
        IReadOnlyList<Observation> observations,
        IReadOnlyList<int> fitIndices,
        IReadOnlyList<int> influenceIndices,
        double[] publishedMean,
        double minSupportRatio,
        CancellationToken ct)
    {
        var relatives = fitIndices.Select(index => observations[index].Relative).ToArray();
        var count = relatives.Length;
        var nearestTranslation = new double[count];
        var nearestRotation = new double[count];
        Array.Fill(nearestTranslation, double.PositiveInfinity);
        Array.Fill(nearestRotation, double.PositiveInfinity);
        var parent = Enumerable.Range(0, count).ToArray();
        int Find(int index)
        {
            while (parent[index] != index)
            {
                parent[index] = parent[parent[index]];
                index = parent[index];
            }
            return index;
        }
        void Union(int left, int right)
        {
            left = Find(left);
            right = Find(right);
            if (left != right) parent[right] = left;
        }
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            for (var j = i + 1; j < count; j++)
            {
                var translation = TranslationDistance(relatives[i], relatives[j]);
                var rotation = RotationDistanceDeg(relatives[i], relatives[j]);
                if (translation < nearestTranslation[i]) { nearestTranslation[i] = translation; nearestRotation[i] = rotation; }
                if (translation < nearestTranslation[j]) { nearestTranslation[j] = translation; nearestRotation[j] = rotation; }
            }
        }
        var translationThreshold = Math.Max(3 * Median(nearestTranslation.Select(value => double.IsFinite(value) ? value : 0).ToArray()), 1e-3);
        var rotationThreshold = Math.Max(3 * Median(nearestRotation.Select(value => double.IsFinite(value) ? value : 0).ToArray()), 0.05);
        for (var i = 0; i < count; i++)
        for (var j = i + 1; j < count; j++)
        {
            if (TranslationDistance(relatives[i], relatives[j]) <= translationThreshold
                && RotationDistanceDeg(relatives[i], relatives[j]) <= rotationThreshold)
                Union(i, j);
        }
        var groups = Enumerable.Range(0, count)
            .GroupBy(Find)
            .Select(group => group.OrderBy(index => index).ToArray())
            .OrderByDescending(group => group.Length)
            .ThenBy(group => group[0])
            .ToArray();
        var publishedBaseline = BaselineOf(publishedMean);
        var clusters = groups.Select((group, ordinal) =>
        {
            var members = group.Select(index => relatives[index]).ToArray();
            var clusterMean = MeanRigid(members);
            var translation = members.Select(pose => TranslationDistance(pose, clusterMean)).ToArray();
            var rotation = members.Select(pose => RotationDistanceDeg(pose, clusterMean)).ToArray();
            var baseline = BaselineOf(clusterMean);
            return new
            {
                majority = ordinal == 0,
                minoritySolution = ordinal > 0 && group.Length >= 3,
                pairCount = group.Length,
                pairIndices = group.Select(index => fitIndices[index]).OrderBy(index => index).ToArray(),
                baseline,
                internalTranslationRms = Math.Sqrt(translation.Average(value => value * value)),
                internalRotationRmsDeg = Math.Sqrt(rotation.Average(value => value * value)),
                baselineDeltaFromPublished = baseline - publishedBaseline
            };
        }).ToArray();
        var supporting = clusters[0].pairIndices;
        var ratio = (double)supporting.Length / count;
        var influenceRelatives = influenceIndices.Select(index => observations[index].Relative).ToArray();
        var rawMean = MeanRigid(influenceRelatives);
        var rawBaseline = BaselineOf(rawMean);
        var rawTranslation = influenceRelatives.Select(pose => TranslationDistance(pose, rawMean)).ToArray();
        var rawRotation = influenceRelatives.Select(pose => RotationDistanceDeg(pose, rawMean)).ToArray();
        var rawTranslationRms = Math.Sqrt(rawTranslation.Average(value => value * value));
        var rawRotationRms = Math.Sqrt(rawRotation.Average(value => value * value));
        var influences = new List<(int Index, double Baseline, double BaselineDelta, double TranslationRms, double TranslationRmsDelta, double RotationRms, double RotationRmsDelta)>();
        if (influenceRelatives.Length >= 4)
        {
            for (var i = 0; i < influenceRelatives.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var kept = influenceRelatives.Where((_, index) => index != i).ToArray();
                var mean = MeanRigid(kept);
                var translation = kept.Select(pose => TranslationDistance(pose, mean)).ToArray();
                var rotation = kept.Select(pose => RotationDistanceDeg(pose, mean)).ToArray();
                var baseline = BaselineOf(mean);
                var translationRms = Math.Sqrt(translation.Average(value => value * value));
                var rotationRms = Math.Sqrt(rotation.Average(value => value * value));
                influences.Add((influenceIndices[i], baseline, baseline - rawBaseline, translationRms, translationRms - rawTranslationRms, rotationRms, rotationRms - rawRotationRms));
            }
            influences.Sort((left, right) => Math.Abs(right.BaselineDelta).CompareTo(Math.Abs(left.BaselineDelta)));
        }
        var influencePayload = influences.Select(item => new
        {
            index = item.Index,
            baseline = item.Baseline,
            baselineDelta = item.BaselineDelta,
            translationRms = item.TranslationRms,
            translationRmsDelta = item.TranslationRmsDelta,
            rotationRmsDeg = item.RotationRms,
            rotationRmsDelta = item.RotationRmsDelta
        }).ToArray();
        var payload = new
        {
            basis = "relative-pose-average",
            fitPairCount = count,
            supportingPairIndices = supporting,
            supportingPairCount = supporting.Length,
            supportRatio = ratio,
            minSupportRatio,
            minoritySupported = ratio < minSupportRatio,
            ambiguousSupport = groups.Count(group => group.Length >= 3) >= 2,
            publishedBaseline,
            majorityBaseline = clusters[0].baseline,
            translationThreshold,
            rotationThresholdDeg = rotationThreshold,
            influenceNote = influenceRelatives.Length >= 4 ? null : "At least 4 candidate pairs are required to compare removing one pair.",
            clusters,
            influences = influencePayload
        };
        return new SupportReport(payload, ratio < minSupportRatio, supporting.Length, ratio, supporting);
    }

    private static HeldOutReport BuildHeldOutReport(
        DualCameraRequest request,
        IReadOnlyList<DualCameraPair> pairs,
        IReadOnlyList<Observation> observations,
        HashSet<int> heldOut,
        int trainPairCount,
        double[] mean,
        string inputMode,
        CancellationToken ct)
    {
        var indices = heldOut.OrderBy(index => index).ToArray();
        if (indices.Length == 0)
        {
            return new HeldOutReport(new
            {
                heldOutPairIndices = indices,
                heldOutPairCount = 0,
                trainPairCount,
                reprojectionAvailable = false,
                reprojectionRms = (double?)null,
                reprojectionRmsA = (double?)null,
                reprojectionRmsB = (double?)null,
                scaleDeviation = (double?)null,
                scaleDeviationMax = (double?)null,
                scaleBasis = "none",
                pairs = Array.Empty<object>()
            }, null, null, null, null);
        }

        double[]? cameraA = null;
        double[]? cameraB = null;
        double[]? distA = null;
        double[]? distB = null;
        var pointsMode = inputMode == "points";
        if (pointsMode)
        {
            cameraA = RequireCameraMatrix(request.CameraMatrixA, "cameraMatrixA");
            cameraB = RequireCameraMatrix(request.CameraMatrixB, "cameraMatrixB");
            distA = RequireDistCoeffs(request.DistCoeffsA, "distCoeffsA");
            distB = RequireDistCoeffs(request.DistCoeffsB, "distCoeffsB");
        }
        var fittedBaseline = BaselineOf(mean);
        var inverse = Inverse(mean);
        var pairPayloads = new List<object>();
        var dualViews = new List<double>();
        var rmsA = new List<double>();
        var rmsB = new List<double>();
        var scales = new List<double>();
        var triangulatedCount = 0;
        int? worstReprojectionIndex = null;
        double worstReprojection = double.NegativeInfinity;
        int? worstScaleIndex = null;
        double worstScale = double.NegativeInfinity;
        foreach (var index in indices)
        {
            ct.ThrowIfCancellationRequested();
            var observation = observations[index];
            var pairBaseline = BaselineOf(observation.Relative);
            double? baselineScale = fittedBaseline > 1e-9 ? Math.Abs(pairBaseline - fittedBaseline) / fittedBaseline : null;
            double? reprojectionA = null;
            double? reprojectionB = null;
            double? dualView = null;
            double? triangulated = null;
            string? triangulationError = null;
            if (pointsMode)
            {
                var pair = pairs[index] ?? throw new InvalidOperationException($"Pair {index} is null.");
                var objects = RequireObjectPoints(pair.ObjectPoints, index);
                var imageA = RequireImagePoints(pair.ImagePointsA, objects.Length, index, "A");
                var imageB = RequireImagePoints(pair.ImagePointsB, objects.Length, index, "B");
                reprojectionB = ProjectRms(objects, imageB, Multiply(mean, observation.PoseA), cameraB!, distB!);
                reprojectionA = ProjectRms(objects, imageA, Multiply(inverse, observation.PoseB), cameraA!, distA!);
                dualView = Math.Sqrt((reprojectionA.Value * reprojectionA.Value + reprojectionB.Value * reprojectionB.Value) / 2);
                dualViews.Add(dualView.Value);
                rmsA.Add(reprojectionA.Value);
                rmsB.Add(reprojectionB.Value);
                if (dualView > worstReprojection) { worstReprojection = dualView.Value; worstReprojectionIndex = index; }
                try { triangulated = TriangulatedScaleDeviation(objects, imageA, imageB, mean, cameraA!, distA!, cameraB!, distB!); }
                catch (Exception ex) when (ex is not OperationCanceledException) { triangulationError = ex.Message; }
            }
            var scale = triangulated ?? baselineScale;
            var basis = triangulated is not null ? "triangulated" : baselineScale is not null ? "baseline" : "none";
            if (triangulated is not null) triangulatedCount++;
            if (scale is { } finiteScale)
            {
                scales.Add(finiteScale);
                if (finiteScale > worstScale) { worstScale = finiteScale; worstScaleIndex = index; }
            }
            pairPayloads.Add(new
            {
                index,
                reprojectionAvailable = pointsMode,
                reprojectionRmsA = reprojectionA,
                reprojectionRmsB = reprojectionB,
                dualViewRms = dualView,
                triangulatedScaleDeviation = triangulated,
                baselineScaleDeviation = baselineScale,
                scaleDeviation = scale,
                scaleBasis = basis,
                triangulationError,
                pairBaseline,
                translationError = TranslationDistance(observation.Relative, mean),
                rotationErrorDeg = RotationDistanceDeg(observation.Relative, mean)
            });
        }
        double? Rms(List<double> values) => values.Count == 0 ? null : Math.Sqrt(values.Average(value => value * value));
        var scaleBasis = triangulatedCount == indices.Length ? "triangulated"
            : triangulatedCount > 0 ? "mixed"
            : scales.Count > 0 ? "baseline" : "none";
        return new HeldOutReport(new
        {
            heldOutPairIndices = indices,
            heldOutPairCount = indices.Length,
            trainPairCount,
            reprojectionAvailable = pointsMode,
            reprojectionRms = Rms(dualViews),
            reprojectionRmsA = Rms(rmsA),
            reprojectionRmsB = Rms(rmsB),
            scaleDeviation = Rms(scales),
            scaleDeviationMax = scales.Count == 0 ? (double?)null : scales.Max(),
            scaleBasis,
            pairs = pairPayloads
        }, Rms(dualViews), Rms(scales), worstReprojectionIndex, worstScaleIndex);
    }

    private static double ProjectRms(double[][] objects, double[][] observed, double[] pose, double[] camera, double[] distortion) =>
        AlgorithmPackageRegistry.Default.RequireBackend<IThreeDAlgorithmBackend>(AlgorithmPackageIds.ThreeD)
            .ProjectRms(objects, observed, pose, camera, distortion);

    private static double TriangulatedScaleDeviation(
        double[][] objects,
        double[][] imageA,
        double[][] imageB,
        double[] aToB,
        double[] cameraA,
        double[] distA,
        double[] cameraB,
        double[] distB) =>
        AlgorithmPackageRegistry.Default.RequireBackend<IThreeDAlgorithmBackend>(AlgorithmPackageIds.ThreeD)
            .TriangulatedScaleDeviation(objects, imageA, imageB, aToB, cameraA, distA, cameraB, distB);

    private readonly record struct Observation(int Index, double[] Relative, double[] PoseA, double[] PoseB);
    private sealed record ResidualStats(
        object Samples,
        double TranslationRms,
        double RotationRmsDeg,
        double MaxTranslationError,
        double MaxRotationErrorDeg,
        int WorstSampleIndex,
        int WorstTranslationIndex,
        int WorstRotationIndex);
    private sealed record FitResult(
        double[] Mean,
        string SolvePath,
        int[] OutlierIndices,
        int[] InlierIndices,
        object PoseDistribution,
        ResidualStats Residuals,
        double PoseOutlierRatio);
    private readonly record struct PairRow(object Payload, bool SuspectedMismatch);
    private sealed record HeldOutReport(object Payload, double? ReprojectionRms, double? ScaleDeviation, int? WorstReprojectionIndex, int? WorstScaleIndex);
    private sealed record SupportReport(object Payload, bool MinoritySupported, int SupportingPairCount, double SupportRatio, int[] SupportingPairIndices);

    private sealed record DualCameraRequest(
        List<DualCameraPair>? Pairs,
        double[]? CameraMatrixA = null,
        double[]? CameraMatrixB = null,
        double[]? DistCoeffsA = null,
        double[]? DistCoeffsB = null,
        int? ImageWidth = null,
        int? ImageHeight = null,
        string? IntrinsicsVersion = null,
        string? CameraModelA = null,
        string? CameraModelB = null);

    private sealed record DualCameraPair(
        double[]? TargetToCameraA = null,
        double[]? TargetToCameraB = null,
        List<List<double>>? ObjectPoints = null,
        List<List<double>>? ImagePointsA = null,
        List<List<double>>? ImagePointsB = null,
        double? TimestampA = null,
        double? TimestampB = null,
        long? FrameA = null,
        long? FrameB = null);
}
