using System.Collections.Concurrent;
using OpenCvSharp;

namespace VisionStudio.Algorithms.OpenCv.Surface;

public static partial class PhotometricStereo
{
    public static PhotometricStereoResult Reconstruct(
        IReadOnlyDictionary<string, Mat> frames,
        IReadOnlyList<PhotometricLight> lights,
        Mat? darkField = null,
        Mat? roiMask = null,
        double saturationThreshold = 250.0,
        double shadowThreshold = 5.0,
        double maxResidual = 0.20,
        int minValidDirections = 3,
        double maxConditionNumber = 50.0,
        CancellationToken cancellationToken = default,
        int bitDepth = 0,
        bool enableRobustRefinement = true,
        bool highBitAligned = false)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (lights.Count < 3)
            throw new ArgumentException("PhotometricStereo requires at least 3 calibrated light directions.");
        if (minValidDirections < 3)
            throw new ArgumentException("minValidDirections must be at least 3.");
        if (bitDepth != 0 && bitDepth is not (8 or 10 or 12 or 16))
            throw new ArgumentOutOfRangeException(nameof(bitDepth), "bitDepth must be 0 (auto), 8, 10, 12, or 16.");

        var kCount = lights.Count;
        var (orderedMats, normLights, cond) = PhotometricLightModel.ValidateAndNormalizeLights(
            frames, lights, maxConditionNumber);

        var rows = orderedMats[0].Rows;
        var cols = orderedMats[0].Cols;

        if (roiMask is not null && !roiMask.Empty() && (roiMask.Rows != rows || roiMask.Cols != cols))
            throw new ArgumentException("roiMask size must match frames.");

        var (effSat, effShadow, effectiveBitDepth, effectiveMaxValue) =
            PhotometricLightModel.ResolveDynamicThresholds(orderedMats, saturationThreshold, shadowThreshold, bitDepth, highBitAligned);

        var fFrames = new List<Mat>(kCount);
        Mat? darkF32 = null;
        Mat? ownedRoiMask = null;
        Mat? nxMat = null;
        Mat? nyMat = null;
        Mat? nzMat = null;
        Mat? albedoMat = null;
        Mat? resMat = null;
        Mat? validMask = null;
        Mat? confMat = null;
        var success = false;

        try
        {
            darkF32 = PrepareDarkField(darkField, rows, cols);
            PrepareFloatFrames(orderedMats, darkF32, rows, cols, fFrames, cancellationToken);
            var effectiveRoi = PrepareRoiMask(roiMask, out ownedRoiMask);

            nxMat = new Mat(rows, cols, MatType.CV_32FC1, Scalar.All(0));
            nyMat = new Mat(rows, cols, MatType.CV_32FC1, Scalar.All(0));
            nzMat = new Mat(rows, cols, MatType.CV_32FC1, Scalar.All(0));
            albedoMat = new Mat(rows, cols, MatType.CV_32FC1, Scalar.All(0));
            resMat = new Mat(rows, cols, MatType.CV_32FC1, Scalar.All(0));
            validMask = new Mat(rows, cols, MatType.CV_8UC1, Scalar.All(0));
            confMat = new Mat(rows, cols, MatType.CV_32FC1, Scalar.All(0));

            long totalRoiCount = 0;
            long totalValidCount = 0;

            var useBitmaskCache = kCount <= 64;
            var fullMask = kCount == 64 ? ulong.MaxValue : ((1UL << kCount) - 1UL);
            var sharedSubsetCache = useBitmaskCache ? new ConcurrentDictionary<ulong, LightSubsetModel>() : null;
            var fullModel = useBitmaskCache
                ? PhotometricLightModel.BuildSubsetModel(fullMask, normLights, maxConditionNumber)
                : LightSubsetModel.Invalid;
            if (useBitmaskCache && sharedSubsetCache is not null)
                sharedSubsetCache[fullMask] = fullModel;

            var chunkSize = Math.Max(8, Math.Min(32, rows / Math.Max(1, Environment.ProcessorCount * 2)));
            var parallelOptions = new ParallelOptions { CancellationToken = cancellationToken };

            Parallel.ForEach(
                Partitioner.Create(0, rows, chunkSize),
                parallelOptions,
                () => new WorkerState(kCount, useBitmaskCache ? new Dictionary<ulong, LightSubsetModel>() : null),
                (range, _, state) =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    PhotometricNormalSolver.ProcessRowRange(
                        range.Item1,
                        range.Item2,
                        cols,
                        kCount,
                        fFrames,
                        effectiveRoi,
                        nxMat,
                        nyMat,
                        nzMat,
                        albedoMat,
                        resMat,
                        validMask,
                        confMat,
                        normLights,
                        effSat,
                        effShadow,
                        maxResidual,
                        minValidDirections,
                        maxConditionNumber,
                        enableRobustRefinement,
                        useBitmaskCache,
                        fullModel,
                        sharedSubsetCache,
                        state);
                    return state;
                },
                state =>
                {
                    Interlocked.Add(ref totalRoiCount, state.RoiCount);
                    Interlocked.Add(ref totalValidCount, state.ValidCount);
                });

            var validRatio = totalRoiCount > 0 ? (double)totalValidCount / totalRoiCount : 0.0;
            var result = new PhotometricStereoResult(
                nxMat, nyMat, nzMat, albedoMat, resMat, validMask, confMat, cond, validRatio,
                effectiveBitDepth, effectiveMaxValue, highBitAligned);
            success = true;
            return result;
        }
        finally
        {
            darkF32?.Dispose();
            ownedRoiMask?.Dispose();
            foreach (var f in fFrames) f.Dispose();
            if (!success)
            {
                nxMat?.Dispose();
                nyMat?.Dispose();
                nzMat?.Dispose();
                albedoMat?.Dispose();
                resMat?.Dispose();
                validMask?.Dispose();
                confMat?.Dispose();
            }
        }
    }

    private static Mat? PrepareDarkField(Mat? darkField, int rows, int cols)
    {
        if (darkField is null || darkField.Empty()) return null;
        if (darkField.Rows != rows || darkField.Cols != cols)
            throw new ArgumentException("darkField size must match frames.");

        var darkF32 = new Mat();
        if (darkField.Channels() == 1)
        {
            darkField.ConvertTo(darkF32, MatType.CV_32FC1);
        }
        else
        {
            using var darkGray = new Mat();
            Cv2.CvtColor(darkField, darkGray, darkField.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
            darkGray.ConvertTo(darkF32, MatType.CV_32FC1);
        }
        return darkF32;
    }

    private static void PrepareFloatFrames(
        List<Mat> orderedMats,
        Mat? darkF32,
        int rows,
        int cols,
        List<Mat> fFrames,
        CancellationToken cancellationToken)
    {
        for (var k = 0; k < orderedMats.Count; k++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var m = orderedMats[k];
            if (m.Rows != rows || m.Cols != cols)
                throw new ArgumentException("All PhotometricStereo frames must have identical dimensions.");

            var f32 = new Mat();
            if (m.Channels() == 1)
            {
                m.ConvertTo(f32, MatType.CV_32FC1);
            }
            else
            {
                using var gray = new Mat();
                Cv2.CvtColor(m, gray, m.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
                gray.ConvertTo(f32, MatType.CV_32FC1);
            }
            if (darkF32 is not null)
                Cv2.Subtract(f32, darkF32, f32);
            fFrames.Add(f32);
        }
    }

    private static Mat? PrepareRoiMask(Mat? roiMask, out Mat? ownedRoiMask)
    {
        ownedRoiMask = null;
        if (roiMask is null || roiMask.Empty()) return null;
        if (roiMask.Type() == MatType.CV_8UC1) return roiMask;

        ownedRoiMask = new Mat();
        if (roiMask.Channels() == 1)
            roiMask.ConvertTo(ownedRoiMask, MatType.CV_8UC1);
        else
            Cv2.CvtColor(roiMask, ownedRoiMask, roiMask.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        return ownedRoiMask;
    }
}
