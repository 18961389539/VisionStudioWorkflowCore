using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using OpenCvSharp;

namespace VisionStudio.Algorithms.OpenCv.Surface;

public sealed record PhotometricLight(
    string FrameKey,
    double Lx,
    double Ly,
    double Lz,
    double Intensity = 1.0);

public sealed record PhotometricStereoResult(
    Mat NormalX,
    Mat NormalY,
    Mat NormalZ,
    Mat Albedo,
    Mat Residual,
    Mat ValidMask,
    Mat ConfidenceMap,
    double ConditionNumber,
    double ValidRatio,
    int EffectiveBitDepth,
    double EffectiveMaxValue,
    bool HighBitAligned) : IDisposable
{
    private int _ownedMask = 0x7F;
    private bool _disposed;

    public Mat TakeNormalX() => TakeMat(0, NormalX);
    public Mat TakeNormalY() => TakeMat(1, NormalY);
    public Mat TakeNormalZ() => TakeMat(2, NormalZ);
    public Mat TakeAlbedo() => TakeMat(3, Albedo);
    public Mat TakeResidual() => TakeMat(4, Residual);
    public Mat TakeValidMask() => TakeMat(5, ValidMask);
    public Mat TakeConfidenceMap() => TakeMat(6, ConfidenceMap);

    private Mat TakeMat(int bit, Mat mat)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var mask = 1 << bit;
        if ((_ownedMask & mask) == 0)
            throw new InvalidOperationException("Mat ownership has already been transferred.");
        _ownedMask &= ~mask;
        return mat;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if ((_ownedMask & (1 << 0)) != 0) NormalX.Dispose();
        if ((_ownedMask & (1 << 1)) != 0) NormalY.Dispose();
        if ((_ownedMask & (1 << 2)) != 0) NormalZ.Dispose();
        if ((_ownedMask & (1 << 3)) != 0) Albedo.Dispose();
        if ((_ownedMask & (1 << 4)) != 0) Residual.Dispose();
        if ((_ownedMask & (1 << 5)) != 0) ValidMask.Dispose();
        if ((_ownedMask & (1 << 6)) != 0) ConfidenceMap.Dispose();
        _ownedMask = 0;
    }
}

public static class PhotometricStereo
{
    private readonly record struct LightVec(double X, double Y, double Z, double InvIntensity);

    private sealed class LightSubsetModel
    {
        public readonly bool IsValid;
        public readonly double[]? PseudoInvD;
        public readonly float[]? PseudoInvF;

        public LightSubsetModel(bool isValid, double[]? pseudoInvD, float[]? pseudoInvF)
        {
            IsValid = isValid;
            PseudoInvD = pseudoInvD;
            PseudoInvF = pseudoInvF;
        }

        public static readonly LightSubsetModel Invalid = new(false, null, null);
    }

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
        var orderedMats = new List<Mat>(kCount);
        var normLights = new LightVec[kCount];

        for (var i = 0; i < kCount; i++)
        {
            var l = lights[i];
            if (!frames.TryGetValue(l.FrameKey, out var mat) || mat.Empty())
                throw new InvalidOperationException($"PhotometricStereo missing frame '{l.FrameKey}'.");
            if (!double.IsFinite(l.Lx) || !double.IsFinite(l.Ly) || !double.IsFinite(l.Lz) || !double.IsFinite(l.Intensity) || l.Intensity <= 0)
                throw new ArgumentException($"Invalid light calibration for '{l.FrameKey}'.");
            var len = Math.Sqrt(l.Lx * l.Lx + l.Ly * l.Ly + l.Lz * l.Lz);
            if (len < 1e-6)
                throw new ArgumentException($"Zero-length light vector for '{l.FrameKey}'.");
            orderedMats.Add(mat);
            normLights[i] = new LightVec(l.Lx / len, l.Ly / len, l.Lz / len, 1.0 / l.Intensity);
        }

        for (var i = 0; i < kCount; i++)
        {
            for (var j = i + 1; j < kCount; j++)
            {
                var dot = normLights[i].X * normLights[j].X + normLights[i].Y * normLights[j].Y + normLights[i].Z * normLights[j].Z;
                if (dot > 0.9998)
                    throw new InvalidOperationException($"PhotometricStereo rejected: light directions {i} and {j} are nearly identical.");
            }
        }

        var cond = ComputeLightMatrixConditionNumber(normLights);
        if (!double.IsFinite(cond) || cond > maxConditionNumber)
            throw new InvalidOperationException($"PhotometricStereo rejected: light matrix condition number {cond:F2} exceeds {maxConditionNumber}.");

        var rows = orderedMats[0].Rows;
        var cols = orderedMats[0].Cols;

        if (roiMask is not null && !roiMask.Empty())
        {
            if (roiMask.Rows != rows || roiMask.Cols != cols)
                throw new ArgumentException("roiMask size must match frames.");
        }

        var (effSat, effShadow, effectiveBitDepth, effectiveMaxValue) =
            ResolveDynamicThresholds(orderedMats, saturationThreshold, shadowThreshold, bitDepth, highBitAligned);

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
            if (darkField is not null && !darkField.Empty())
            {
                if (darkField.Rows != rows || darkField.Cols != cols)
                    throw new ArgumentException("darkField size must match frames.");
                darkF32 = new Mat();
                if (darkField.Channels() == 1)
                    darkField.ConvertTo(darkF32, MatType.CV_32FC1);
                else
                {
                    using var darkGray = new Mat();
                    Cv2.CvtColor(darkField, darkGray, darkField.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
                    darkGray.ConvertTo(darkF32, MatType.CV_32FC1);
                }
            }

            for (var k = 0; k < kCount; k++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var m = orderedMats[k];
                if (m.Rows != rows || m.Cols != cols)
                    throw new ArgumentException("All PhotometricStereo frames must have identical dimensions.");
                var f32 = new Mat();
                if (m.Channels() == 1)
                    m.ConvertTo(f32, MatType.CV_32FC1);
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

            Mat? effectiveRoi = null;
            if (roiMask is not null && !roiMask.Empty())
            {
                if (roiMask.Type() == MatType.CV_8UC1)
                    effectiveRoi = roiMask;
                else
                {
                    ownedRoiMask = new Mat();
                    if (roiMask.Channels() == 1)
                        roiMask.ConvertTo(ownedRoiMask, MatType.CV_8UC1);
                    else
                        Cv2.CvtColor(roiMask, ownedRoiMask, roiMask.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
                    effectiveRoi = ownedRoiMask;
                }
            }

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
            var fullModel = useBitmaskCache ? BuildSubsetModel(fullMask, normLights, maxConditionNumber) : LightSubsetModel.Invalid;
            if (useBitmaskCache && sharedSubsetCache is not null)
                sharedSubsetCache[fullMask] = fullModel;

            var chunkSize = Math.Max(8, Math.Min(32, rows / Math.Max(1, Environment.ProcessorCount * 2)));
            var parallelOptions = new ParallelOptions
            {
                CancellationToken = cancellationToken
            };

            Parallel.ForEach(
                Partitioner.Create(0, rows, chunkSize),
                parallelOptions,
                () => new WorkerState(kCount, useBitmaskCache ? new Dictionary<ulong, LightSubsetModel>() : null),
                (range, _, state) =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ProcessRowRange(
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
                        fullMask,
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

    private sealed class WorkerState(int kCount, Dictionary<ulong, LightSubsetModel>? localCache)
    {
        public readonly nint[] FrameRowPtrs = new nint[kCount];
        public readonly Dictionary<ulong, LightSubsetModel>? LocalCache = localCache;
        public long RoiCount;
        public long ValidCount;
    }

    private static (double Saturation, double Shadow, int EffectiveBitDepth, double EffectiveMaxValue) ResolveDynamicThresholds(
        List<Mat> orderedMats,
        double saturationThreshold,
        double shadowThreshold,
        int bitDepth,
        bool highBitAligned)
    {
        var maxDepth = orderedMats[0].Depth();
        for (var i = 1; i < orderedMats.Count; i++)
        {
            var d = orderedMats[i].Depth();
            if (d > maxDepth) maxDepth = d;
        }

        double maxScale;
        int effectiveBitDepth;
        if (bitDepth > 0)
        {
            effectiveBitDepth = bitDepth;
            maxScale = highBitAligned && bitDepth < 16 ? 65535.0 : (1 << bitDepth) - 1;
        }
        else if (maxDepth == MatType.CV_8U)
        {
            maxScale = 255.0;
            effectiveBitDepth = 8;
        }
        else if (maxDepth == MatType.CV_16U)
        {
            // Without camera/metadata, a 16-bit container has no brightness-dependent effective depth.
            // Inferring 10/12/16 bit from the current maximum makes thresholds jump at code-value boundaries.
            effectiveBitDepth = 16;
            maxScale = 65535.0;
        }
        else if (maxDepth == MatType.CV_32F || maxDepth == MatType.CV_64F)
        {
            var globalMax = 0.0;
            foreach (var m in orderedMats)
            {
                Cv2.MinMaxLoc(m, out double _, out double mMax);
                if (mMax > globalMax) globalMax = mMax;
            }
            maxScale = globalMax <= 1.05 ? 1.0 : (globalMax <= 255.0 ? 255.0 : (globalMax <= 1023.0 ? 1023.0 : (globalMax <= 4095.0 ? 4095.0 : 65535.0)));
            effectiveBitDepth = maxScale <= 1.05 ? 0 : maxScale <= 255.0 ? 8 : maxScale <= 1023.0 ? 10 : maxScale <= 4095.0 ? 12 : 16;
        }
        else
        {
            maxScale = 255.0;
            effectiveBitDepth = 8;
        }

        double effSat;
        double effShadow;
        if (maxScale > 255.0)
        {
            effSat = saturationThreshold <= 255.0 ? saturationThreshold / 255.0 * maxScale : saturationThreshold;
            effShadow = shadowThreshold <= 255.0 ? shadowThreshold / 255.0 * maxScale : shadowThreshold;
        }
        else if (maxScale <= 1.05)
        {
            effSat = saturationThreshold > 1.0 && saturationThreshold <= 255.0 ? saturationThreshold / 255.0 : saturationThreshold;
            effShadow = shadowThreshold > 1.0 && shadowThreshold <= 255.0 ? shadowThreshold / 255.0 : shadowThreshold;
        }
        else
        {
            effSat = saturationThreshold;
            effShadow = shadowThreshold;
        }

        return (effSat, effShadow, effectiveBitDepth, maxScale);
    }

    [SkipLocalsInit]
    private static unsafe void ProcessRowRange(
        int startY,
        int endY,
        int cols,
        int kCount,
        List<Mat> fFrames,
        Mat? roiMask,
        Mat nxMat,
        Mat nyMat,
        Mat nzMat,
        Mat albedoMat,
        Mat resMat,
        Mat validMask,
        Mat confMat,
        LightVec[] normLights,
        double satThresh,
        double shadowThresh,
        double maxResidual,
        int minValidDirections,
        double maxConditionNumber,
        bool enableRobustRefinement,
        bool useBitmaskCache,
        ulong fullMask,
        LightSubsetModel fullModel,
        ConcurrentDictionary<ulong, LightSubsetModel>? sharedCache,
        WorkerState state)
    {
        var frameRowPtrs = state.FrameRowPtrs;
        var localCache = state.LocalCache;

        double* obsI = stackalloc double[kCount];
        int* obsIdx = stackalloc int[kCount];
        double* weights = stackalloc double[kCount];

        var canSimd = Vector.IsHardwareAccelerated && useBitmaskCache && fullModel.IsValid && Vector<float>.Count <= 16;
        var vecWidth = Vector<float>.Count;
        var satF = (float)satThresh;
        var shadowF = (float)shadowThresh;
        var maxResF = (float)maxResidual;
        var invMaxResF = (float)(1.0 / maxResidual);
        var outlierRelThreshold = (float)ResolveOutlierTriggerThreshold(maxResidual);
        var vSat = new Vector<float>(satF);
        var vShadow = new Vector<float>(shadowF);
        var vMaxRes = new Vector<float>(maxResF);
        var vInvMaxRes = new Vector<float>(invMaxResF);
        var vOutlierRel = new Vector<float>(outlierRelThreshold);
        var vMinAlb = new Vector<float>(1e-6f);
        var vEps = new Vector<float>(1e-9f);
        var vOne = Vector<float>.One;
        var vZero = Vector<float>.Zero;

        var pFullF = fullModel.PseudoInvF;

        for (var y = startY; y < endY; y++)
        {
            for (var k = 0; k < kCount; k++)
                frameRowPtrs[k] = fFrames[k].Ptr(y);

            var roiPtr = roiMask is not null ? (byte*)roiMask.Ptr(y) : null;
            var nxPtr = (float*)nxMat.Ptr(y);
            var nyPtr = (float*)nyMat.Ptr(y);
            var nzPtr = (float*)nzMat.Ptr(y);
            var albPtr = (float*)albedoMat.Ptr(y);
            var resPtr = (float*)resMat.Ptr(y);
            var confPtr = (float*)confMat.Ptr(y);
            var vmPtr = (byte*)validMask.Ptr(y);

            var x = 0;

            if (canSimd && roiPtr is null && pFullF is not null)
            {
                for (; x <= cols - vecWidth; x += vecWidth)
                {
                    var allValid = Vector<int>.AllBitsSet;
                    for (var k = 0; k < kCount; k++)
                    {
                        var rawV = Unsafe.ReadUnaligned<Vector<float>>((float*)frameRowPtrs[k] + x);
                        var gtShadow = Vector.GreaterThan(rawV, vShadow);
                        var ltSat = Vector.LessThan(rawV, vSat);
                        allValid = Vector.BitwiseAnd(allValid, Vector.BitwiseAnd(gtShadow, ltSat));
                    }

                    if (!Vector.EqualsAll(allValid, Vector<int>.AllBitsSet))
                    {
                        ProcessScalarSpan(
                            x, x + vecWidth, kCount, frameRowPtrs, roiPtr,
                            nxPtr, nyPtr, nzPtr, albPtr, resPtr, confPtr, vmPtr,
                            normLights, satThresh, shadowThresh, maxResidual,
                            minValidDirections, maxConditionNumber, enableRobustRefinement,
                            useBitmaskCache, localCache, sharedCache,
                            obsI, obsIdx, weights, ref state.RoiCount, ref state.ValidCount);
                        continue;
                    }

                    var gx = Vector<float>.Zero;
                    var gy = Vector<float>.Zero;
                    var gz = Vector<float>.Zero;

                    for (var k = 0; k < kCount; k++)
                    {
                        var rawV = Unsafe.ReadUnaligned<Vector<float>>((float*)frameRowPtrs[k] + x);
                        var iv = rawV * new Vector<float>((float)normLights[k].InvIntensity);
                        gx += iv * pFullF[k];
                        gy += iv * pFullF[kCount + k];
                        gz += iv * pFullF[2 * kCount + k];
                    }

                    var alb = Vector.SquareRoot(gx * gx + gy * gy + gz * gz);
                    var albOk = Vector.GreaterThanOrEqual(alb, vMinAlb);
                    if (!Vector.EqualsAll(albOk, Vector<int>.AllBitsSet))
                    {
                        ProcessScalarSpan(
                            x, x + vecWidth, kCount, frameRowPtrs, roiPtr,
                            nxPtr, nyPtr, nzPtr, albPtr, resPtr, confPtr, vmPtr,
                            normLights, satThresh, shadowThresh, maxResidual,
                            minValidDirections, maxConditionNumber, enableRobustRefinement,
                            useBitmaskCache, localCache, sharedCache,
                            obsI, obsIdx, weights, ref state.RoiCount, ref state.ValidCount);
                        continue;
                    }

                    var errSq = Vector<float>.Zero;
                    var iSq = Vector<float>.Zero;
                    for (var k = 0; k < kCount; k++)
                    {
                        var rawV = Unsafe.ReadUnaligned<Vector<float>>((float*)frameRowPtrs[k] + x);
                        var iv = rawV * new Vector<float>((float)normLights[k].InvIntensity);
                        var pred = gx * (float)normLights[k].X + gy * (float)normLights[k].Y + gz * (float)normLights[k].Z;
                        var diff = iv - pred;
                        errSq += diff * diff;
                        iSq += iv * iv;
                    }

                    var relRes = Vector.SquareRoot(errSq / Vector.Max(vEps, iSq));
                    var resOk = Vector.LessThanOrEqual(relRes, vMaxRes);
                    var robustCheckRequired = enableRobustRefinement &&
                        !Vector.EqualsAll(Vector.LessThanOrEqual(relRes, vOutlierRel), Vector<int>.AllBitsSet);
                    if (!Vector.EqualsAll(resOk, Vector<int>.AllBitsSet) || robustCheckRequired)
                    {
                        ProcessScalarSpan(
                            x, x + vecWidth, kCount, frameRowPtrs, roiPtr,
                            nxPtr, nyPtr, nzPtr, albPtr, resPtr, confPtr, vmPtr,
                            normLights, satThresh, shadowThresh, maxResidual,
                            minValidDirections, maxConditionNumber, enableRobustRefinement,
                            useBitmaskCache, localCache, sharedCache,
                            obsI, obsIdx, weights, ref state.RoiCount, ref state.ValidCount);
                        continue;
                    }

                    var invAlb = vOne / alb;
                    var nx = gx * invAlb;
                    var ny = gy * invAlb;
                    var nz = gz * invAlb;
                    var conf = Vector.Min(vOne, Vector.Max(vZero, vOne - relRes * vInvMaxRes));

                    Unsafe.WriteUnaligned(nxPtr + x, nx);
                    Unsafe.WriteUnaligned(nyPtr + x, ny);
                    Unsafe.WriteUnaligned(nzPtr + x, nz);
                    Unsafe.WriteUnaligned(albPtr + x, alb);
                    Unsafe.WriteUnaligned(resPtr + x, relRes);
                    Unsafe.WriteUnaligned(confPtr + x, conf);
                    for (var j = 0; j < vecWidth; j++)
                        vmPtr[x + j] = 255;

                    state.RoiCount += vecWidth;
                    state.ValidCount += vecWidth;
                }
            }

            if (x < cols)
            {
                ProcessScalarSpan(
                    x, cols, kCount, frameRowPtrs, roiPtr,
                    nxPtr, nyPtr, nzPtr, albPtr, resPtr, confPtr, vmPtr,
                    normLights, satThresh, shadowThresh, maxResidual,
                    minValidDirections, maxConditionNumber, enableRobustRefinement,
                    useBitmaskCache, localCache, sharedCache,
                    obsI, obsIdx, weights, ref state.RoiCount, ref state.ValidCount);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void ProcessScalarSpan(
        int startX,
        int endX,
        int kCount,
        nint[] frameRowPtrs,
        byte* roiPtr,
        float* nxPtr,
        float* nyPtr,
        float* nzPtr,
        float* albPtr,
        float* resPtr,
        float* confPtr,
        byte* vmPtr,
        LightVec[] normLights,
        double satThresh,
        double shadowThresh,
        double maxResidual,
        int minValidDirections,
        double maxConditionNumber,
        bool enableRobustRefinement,
        bool useBitmaskCache,
        Dictionary<ulong, LightSubsetModel>? localCache,
        ConcurrentDictionary<ulong, LightSubsetModel>? sharedCache,
        double* obsI,
        int* obsIdx,
        double* weights,
        ref long roiCount,
        ref long validCount)
    {
        for (var x = startX; x < endX; x++)
        {
            if (roiPtr is not null && roiPtr[x] == 0) continue;
            roiCount++;

            var nValid = 0;
            ulong mask = 0;
            for (var k = 0; k < kCount; k++)
            {
                var raw = (double)((float*)frameRowPtrs[k])[x];
                if (raw >= satThresh || raw <= shadowThresh) continue;
                obsI[k] = raw * normLights[k].InvIntensity;
                obsIdx[nValid] = k;
                if (useBitmaskCache) mask |= 1UL << k;
                nValid++;
            }

            if (nValid < minValidDirections) continue;

            double gx = 0, gy = 0, gz = 0, alb = 0, relRes = 0;
            var solved = false;

            if (useBitmaskCache && localCache is not null && sharedCache is not null)
            {
                var model = GetOrBuildSubsetModel(mask, normLights, maxConditionNumber, localCache, sharedCache);
                if (!model.IsValid || model.PseudoInvD is null) continue;

                EvaluateSubset(mask, kCount, model.PseudoInvD, normLights, obsI, out gx, out gy, out gz, out alb, out relRes);
                if (!double.IsFinite(alb) || alb < 1e-6) continue;
                solved = true;

                if (enableRobustRefinement && nValid > minValidDirections)
                {
                    TryRefineOutlierSubsets(
                        mask, nValid, kCount, normLights, obsI, maxResidual, minValidDirections,
                        maxConditionNumber, localCache, sharedCache,
                        ref gx, ref gy, ref gz, ref alb, ref relRes);

                    if (relRes > maxResidual && nValid >= 4)
                    {
                        if (TrySolveIirlsStack(nValid, obsIdx, normLights, obsI, weights, maxResidual, out var rgx, out var rgy, out var rgz, out var ralb, out var rRelRes))
                        {
                            gx = rgx; gy = rgy; gz = rgz; alb = ralb; relRes = rRelRes;
                        }
                    }
                }
            }
            else
            {
                if (!TrySolveUnweightedStack(nValid, obsIdx, normLights, obsI, maxConditionNumber, out gx, out gy, out gz, out alb, out relRes))
                    continue;
                solved = true;

                if (enableRobustRefinement && relRes > maxResidual && nValid >= 4)
                {
                    if (TrySolveIirlsStack(nValid, obsIdx, normLights, obsI, weights, maxResidual, out var rgx, out var rgy, out var rgz, out var ralb, out var rRelRes))
                    {
                        gx = rgx; gy = rgy; gz = rgz; alb = ralb; relRes = rRelRes;
                    }
                }
            }

            if (!solved) continue;

            resPtr[x] = (float)relRes;
            if (relRes > maxResidual) continue;

            var invAlb = 1.0 / alb;
            validCount++;
            vmPtr[x] = 255;
            nxPtr[x] = (float)(gx * invAlb);
            nyPtr[x] = (float)(gy * invAlb);
            nzPtr[x] = (float)(gz * invAlb);
            albPtr[x] = (float)alb;
            confPtr[x] = (float)Math.Clamp(1.0 - relRes / maxResidual, 0.0, 1.0);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static LightSubsetModel GetOrBuildSubsetModel(
        ulong mask,
        LightVec[] lights,
        double maxConditionNumber,
        Dictionary<ulong, LightSubsetModel> localCache,
        ConcurrentDictionary<ulong, LightSubsetModel> sharedCache)
    {
        if (localCache.TryGetValue(mask, out var model))
            return model;

        model = sharedCache.GetOrAdd(mask, static (m, arg) => BuildSubsetModel(m, arg.lights, arg.maxConditionNumber), (lights, maxConditionNumber));
        localCache[mask] = model;
        return model;
    }

    private static LightSubsetModel BuildSubsetModel(ulong mask, LightVec[] lights, double maxConditionNumber)
    {
        var kCount = lights.Length;
        double ltl00 = 0, ltl01 = 0, ltl02 = 0, ltl11 = 0, ltl12 = 0, ltl22 = 0;

        var m = mask;
        while (m != 0)
        {
            var k = BitOperations.TrailingZeroCount(m);
            m &= m - 1;
            var l = lights[k];
            ltl00 += l.X * l.X;
            ltl01 += l.X * l.Y;
            ltl02 += l.X * l.Z;
            ltl11 += l.Y * l.Y;
            ltl12 += l.Y * l.Z;
            ltl22 += l.Z * l.Z;
        }

        var cond = ComputeConditionNumber3x3(ltl00, ltl01, ltl02, ltl11, ltl12, ltl22);
        if (!double.IsFinite(cond) || cond > maxConditionNumber)
            return LightSubsetModel.Invalid;

        var c00 = ltl11 * ltl22 - ltl12 * ltl12;
        var c01 = ltl02 * ltl12 - ltl01 * ltl22;
        var c02 = ltl01 * ltl12 - ltl02 * ltl11;
        var c11 = ltl00 * ltl22 - ltl02 * ltl02;
        var c12 = ltl01 * ltl02 - ltl00 * ltl12;
        var c22 = ltl00 * ltl11 - ltl01 * ltl01;

        var det = ltl00 * c00 + ltl01 * c01 + ltl02 * c02;
        if (!double.IsFinite(det) || Math.Abs(det) < 1e-18)
            return LightSubsetModel.Invalid;

        var invDet = 1.0 / det;
        var inv00 = c00 * invDet;
        var inv01 = c01 * invDet;
        var inv02 = c02 * invDet;
        var inv11 = c11 * invDet;
        var inv12 = c12 * invDet;
        var inv22 = c22 * invDet;

        var pD = new double[3 * kCount];
        var pF = new float[3 * kCount];

        m = mask;
        while (m != 0)
        {
            var k = BitOperations.TrailingZeroCount(m);
            m &= m - 1;
            var l = lights[k];
            var px = inv00 * l.X + inv01 * l.Y + inv02 * l.Z;
            var py = inv01 * l.X + inv11 * l.Y + inv12 * l.Z;
            var pz = inv02 * l.X + inv12 * l.Y + inv22 * l.Z;
            pD[k] = px;
            pD[kCount + k] = py;
            pD[2 * kCount + k] = pz;
            pF[k] = (float)px;
            pF[kCount + k] = (float)py;
            pF[2 * kCount + k] = (float)pz;
        }

        return new LightSubsetModel(true, pD, pF);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void EvaluateSubset(
        ulong mask,
        int kCount,
        double[] pseudoInv,
        LightVec[] lights,
        double* obsI,
        out double gx,
        out double gy,
        out double gz,
        out double alb,
        out double relRes)
    {
        gx = 0; gy = 0; gz = 0;
        var m = mask;
        while (m != 0)
        {
            var k = BitOperations.TrailingZeroCount(m);
            m &= m - 1;
            var iv = obsI[k];
            gx += pseudoInv[k] * iv;
            gy += pseudoInv[kCount + k] * iv;
            gz += pseudoInv[2 * kCount + k] * iv;
        }

        alb = Math.Sqrt(gx * gx + gy * gy + gz * gz);
        if (!double.IsFinite(alb) || alb < 1e-6)
        {
            relRes = double.PositiveInfinity;
            return;
        }

        var errSq = 0.0;
        var iSq = 0.0;
        m = mask;
        while (m != 0)
        {
            var k = BitOperations.TrailingZeroCount(m);
            m &= m - 1;
            var l = lights[k];
            var iv = obsI[k];
            var diff = iv - (l.X * gx + l.Y * gy + l.Z * gz);
            errSq += diff * diff;
            iSq += iv * iv;
        }

        relRes = Math.Sqrt(errSq / Math.Max(1e-9, iSq));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double ResolveOutlierTriggerThreshold(double maxResidual)
        => Math.Clamp(maxResidual * 0.2, 0.02, 0.05);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void TryRefineOutlierSubsets(
        ulong mask,
        int nValid,
        int kCount,
        LightVec[] lights,
        double* obsI,
        double maxResidual,
        int minValidDirections,
        double maxConditionNumber,
        Dictionary<ulong, LightSubsetModel> localCache,
        ConcurrentDictionary<ulong, LightSubsetModel> sharedCache,
        ref double gx,
        ref double gy,
        ref double gz,
        ref double alb,
        ref double relRes)
    {
        var outlierThreshold = ResolveOutlierTriggerThreshold(maxResidual);
        if (relRes <= outlierThreshold) return;

        var minSubsetSupport = Math.Max(minValidDirections, (int)Math.Ceiling(nValid * 2.0 / 3.0));
        var maxRemovals = Math.Min(2, nValid - minSubsetSupport);
        if (maxRemovals <= 0) return;

        ulong suspectMask = 0;
        var scan = mask;
        while (scan != 0)
        {
            var k = BitOperations.TrailingZeroCount(scan);
            scan &= scan - 1;
            if (k >= kCount) break;

            var light = lights[k];
            var diff = obsI[k] - (light.X * gx + light.Y * gy + light.Z * gz);
            var lightRel = Math.Abs(diff) / Math.Max(1e-6, Math.Abs(obsI[k]));
            if (lightRel > outlierThreshold) suspectMask |= 1UL << k;
        }
        if (suspectMask == 0) return;

        var singleValid = false;
        var singleInliers = 0;
        var singleGx = gx;
        var singleGy = gy;
        var singleGz = gz;
        var singleAlb = alb;
        var singleRelRes = relRes;
        if (nValid - 1 >= minSubsetSupport)
        {
            var candidates = suspectMask;
            while (candidates != 0)
            {
                var k = BitOperations.TrailingZeroCount(candidates);
                candidates &= candidates - 1;
                if (k >= kCount) break;

                var candidateMask = mask & ~(1UL << k);
                if (!TryEvaluateCandidate(
                    candidateMask, mask, kCount, lights, obsI, outlierThreshold, maxConditionNumber, localCache, sharedCache,
                    out var candidateGx, out var candidateGy, out var candidateGz,
                    out var candidateAlb, out var candidateRelRes, out var candidateInliers))
                    continue;

                if (!singleValid || candidateRelRes < singleRelRes)
                {
                    singleValid = true;
                    singleInliers = candidateInliers;
                    singleGx = candidateGx;
                    singleGy = candidateGy;
                    singleGz = candidateGz;
                    singleAlb = candidateAlb;
                    singleRelRes = candidateRelRes;
                }
            }
        }

        var requiredGain = Math.Max(0.01, relRes * 0.25);
        var acceptanceThreshold = Math.Max(0.01, outlierThreshold * 0.5);
        var singleSufficient = singleValid &&
            singleRelRes <= acceptanceThreshold &&
            relRes - singleRelRes >= requiredGain;
        if (singleSufficient)
        {
            gx = singleGx;
            gy = singleGy;
            gz = singleGz;
            alb = singleAlb;
            relRes = singleRelRes;
            return;
        }

        var accepted = false;
        var acceptedGx = singleGx;
        var acceptedGy = singleGy;
        var acceptedGz = singleGz;
        var acceptedAlb = singleAlb;
        var acceptedRelRes = singleValid ? singleRelRes : relRes;

        if (maxRemovals >= 2 && nValid - 2 >= minSubsetSupport)
        {
            var pairValid = false;
            var pairInliers = -1;
            var pairAlb = double.PositiveInfinity;
            var pairGx = 0.0;
            var pairGy = 0.0;
            var pairGz = 0.0;
            var pairRelRes = double.PositiveInfinity;

            var first = mask;
            while (first != 0)
            {
                var a = BitOperations.TrailingZeroCount(first);
                first &= first - 1;
                var second = first;
                while (second != 0)
                {
                    var b = BitOperations.TrailingZeroCount(second);
                    second &= second - 1;
                    var candidateMask = mask & ~((1UL << a) | (1UL << b));
                    if (!TryEvaluateCandidate(
                        candidateMask, mask, kCount, lights, obsI, outlierThreshold, maxConditionNumber, localCache, sharedCache,
                        out var candidateGx, out var candidateGy, out var candidateGz,
                        out var candidateAlb, out var candidateRelRes, out var candidateInliers))
                        continue;
                    if (candidateRelRes > acceptanceThreshold) continue;

                    if (!pairValid ||
                        candidateInliers > pairInliers ||
                        candidateInliers == pairInliers && candidateAlb < pairAlb)
                    {
                        pairValid = true;
                        pairInliers = candidateInliers;
                        pairAlb = candidateAlb;
                        pairGx = candidateGx;
                        pairGy = candidateGy;
                        pairGz = candidateGz;
                        pairRelRes = candidateRelRes;
                    }
                }
            }

            var pairBeatsSingle = !singleValid ||
                pairInliers > singleInliers ||
                pairInliers == singleInliers && pairAlb < singleAlb;
            if (pairValid && pairBeatsSingle && relRes - pairRelRes >= requiredGain)
            {
                accepted = true;
                acceptedGx = pairGx;
                acceptedGy = pairGy;
                acceptedGz = pairGz;
                acceptedAlb = pairAlb;
                acceptedRelRes = pairRelRes;
            }
        }

        if (!accepted)
        {
            accepted = singleValid;
            acceptedGx = singleGx;
            acceptedGy = singleGy;
            acceptedGz = singleGz;
            acceptedAlb = singleAlb;
            acceptedRelRes = singleRelRes;
        }

        if (!accepted || relRes - acceptedRelRes < requiredGain) return;

        gx = acceptedGx;
        gy = acceptedGy;
        gz = acceptedGz;
        alb = acceptedAlb;
        relRes = acceptedRelRes;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe bool TryEvaluateCandidate(
        ulong candidateMask,
        ulong validMask,
        int kCount,
        LightVec[] lights,
        double* obsI,
        double consensusThreshold,
        double maxConditionNumber,
        Dictionary<ulong, LightSubsetModel> localCache,
        ConcurrentDictionary<ulong, LightSubsetModel> sharedCache,
        out double gx,
        out double gy,
        out double gz,
        out double alb,
        out double relRes,
        out int inlierCount)
    {
        gx = gy = gz = alb = relRes = 0;
        inlierCount = 0;
        var model = GetOrBuildSubsetModel(
            candidateMask, lights, maxConditionNumber, localCache, sharedCache);
        if (!model.IsValid || model.PseudoInvD is null) return false;

        EvaluateSubset(
            candidateMask, kCount, model.PseudoInvD, lights, obsI,
            out gx, out gy, out gz, out alb, out relRes);
        if (!double.IsFinite(alb) || alb < 1e-6 || !double.IsFinite(relRes)) return false;

        var scan = validMask;
        while (scan != 0)
        {
            var k = BitOperations.TrailingZeroCount(scan);
            scan &= scan - 1;
            var light = lights[k];
            var predicted = light.X * gx + light.Y * gy + light.Z * gz;
            var lightRel = Math.Abs(obsI[k] - predicted) / Math.Max(1e-6, Math.Abs(obsI[k]));
            if (lightRel <= consensusThreshold) inlierCount++;
        }
        return true;
    }

    private static unsafe bool TrySolveUnweightedStack(
        int nValid,
        int* obsIdx,
        LightVec[] lights,
        double* obsI,
        double maxConditionNumber,
        out double gx,
        out double gy,
        out double gz,
        out double alb,
        out double relRes)
    {
        gx = gy = gz = alb = relRes = 0;
        double ltl00 = 0, ltl01 = 0, ltl02 = 0, ltl11 = 0, ltl12 = 0, ltl22 = 0;
        double lti0 = 0, lti1 = 0, lti2 = 0;

        for (var m = 0; m < nValid; m++)
        {
            var k = obsIdx[m];
            var l = lights[k];
            var iv = obsI[k];
            ltl00 += l.X * l.X; ltl01 += l.X * l.Y; ltl02 += l.X * l.Z;
            ltl11 += l.Y * l.Y; ltl12 += l.Y * l.Z; ltl22 += l.Z * l.Z;
            lti0 += l.X * iv; lti1 += l.Y * iv; lti2 += l.Z * iv;
        }

        var cond = ComputeConditionNumber3x3(ltl00, ltl01, ltl02, ltl11, ltl12, ltl22);
        if (!double.IsFinite(cond) || cond > maxConditionNumber) return false;

        if (!TrySolve3x3Stack(ltl00, ltl01, ltl02, ltl11, ltl12, ltl22, lti0, lti1, lti2, out gx, out gy, out gz))
            return false;

        alb = Math.Sqrt(gx * gx + gy * gy + gz * gz);
        if (!double.IsFinite(alb) || alb < 1e-6) return false;

        var errSq = 0.0;
        var iSq = 0.0;
        for (var m = 0; m < nValid; m++)
        {
            var k = obsIdx[m];
            var l = lights[k];
            var iv = obsI[k];
            var diff = iv - (l.X * gx + l.Y * gy + l.Z * gz);
            errSq += diff * diff;
            iSq += iv * iv;
        }
        relRes = Math.Sqrt(errSq / Math.Max(1e-9, iSq));
        return true;
    }

    private static unsafe bool TrySolveIirlsStack(
        int nValid,
        int* obsIdx,
        LightVec[] lights,
        double* obsI,
        double* weights,
        double maxResidual,
        out double gx,
        out double gy,
        out double gz,
        out double alb,
        out double relRes)
    {
        gx = gy = gz = alb = relRes = 0;
        var iSq = 0.0;
        for (var m = 0; m < nValid; m++)
        {
            var k = obsIdx[m];
            weights[k] = 1.0;
            iSq += obsI[k] * obsI[k];
        }

        var delta = Math.Max(1e-4, 1.5 * maxResidual * Math.Sqrt(iSq / nValid));

        for (var iter = 0; iter < 4; iter++)
        {
            double ltl00 = 0, ltl01 = 0, ltl02 = 0, ltl11 = 0, ltl12 = 0, ltl22 = 0;
            double lti0 = 0, lti1 = 0, lti2 = 0;

            for (var m = 0; m < nValid; m++)
            {
                var k = obsIdx[m];
                var w = weights[k];
                var l = lights[k];
                var iv = obsI[k];
                ltl00 += w * l.X * l.X; ltl01 += w * l.X * l.Y; ltl02 += w * l.X * l.Z;
                ltl11 += w * l.Y * l.Y; ltl12 += w * l.Y * l.Z; ltl22 += w * l.Z * l.Z;
                lti0 += w * l.X * iv; lti1 += w * l.Y * iv; lti2 += w * l.Z * iv;
            }

            if (!TrySolve3x3Stack(ltl00, ltl01, ltl02, ltl11, ltl12, ltl22, lti0, lti1, lti2, out gx, out gy, out gz))
                return false;

            var wErrSq = 0.0;
            var wISq = 0.0;
            for (var m = 0; m < nValid; m++)
            {
                var k = obsIdx[m];
                var l = lights[k];
                var iv = obsI[k];
                var diff = iv - (l.X * gx + l.Y * gy + l.Z * gz);
                var w = weights[k];
                wErrSq += w * diff * diff;
                wISq += w * iv * iv;

                if (diff > delta)
                {
                    var r = delta / diff;
                    weights[k] = r * r;
                }
                else if (diff < -delta)
                {
                    weights[k] = delta / (-diff);
                }
                else
                {
                    weights[k] = 1.0;
                }
            }

            relRes = Math.Sqrt(wErrSq / Math.Max(1e-9, wISq));
        }

        alb = Math.Sqrt(gx * gx + gy * gy + gz * gz);
        return double.IsFinite(alb) && alb >= 1e-6 && double.IsFinite(relRes);
    }

    private static double ComputeLightMatrixConditionNumber(LightVec[] lights)
    {
        double ltl00 = 0, ltl01 = 0, ltl02 = 0, ltl11 = 0, ltl12 = 0, ltl22 = 0;
        for (var i = 0; i < lights.Length; i++)
        {
            var l = lights[i];
            ltl00 += l.X * l.X; ltl01 += l.X * l.Y; ltl02 += l.X * l.Z;
            ltl11 += l.Y * l.Y; ltl12 += l.Y * l.Z; ltl22 += l.Z * l.Z;
        }
        return ComputeConditionNumber3x3(ltl00, ltl01, ltl02, ltl11, ltl12, ltl22);
    }

    private static double ComputeConditionNumber3x3(double a00, double a01, double a02, double a11, double a12, double a22)
    {
        var a10 = a01;
        var a20 = a02;
        var a21 = a12;

        for (var iter = 0; iter < 50; iter++)
        {
            var abs01 = Math.Abs(a01);
            var abs02 = Math.Abs(a02);
            var abs12 = Math.Abs(a12);

            int p, q;
            double maxVal;
            if (abs01 >= abs02 && abs01 >= abs12) { maxVal = abs01; p = 0; q = 1; }
            else if (abs02 >= abs12) { maxVal = abs02; p = 0; q = 2; }
            else { maxVal = abs12; p = 1; q = 2; }

            if (maxVal < 1e-12) break;

            double app, aqq, apq;
            if (p == 0 && q == 1) { app = a00; aqq = a11; apq = a01; }
            else if (p == 0 && q == 2) { app = a00; aqq = a22; apq = a02; }
            else { app = a11; aqq = a22; apq = a12; }

            var phi = 0.5 * Math.Atan2(2.0 * apq, aqq - app);
            var c = Math.Cos(phi);
            var s = Math.Sin(phi);

            var newApp = c * c * app - 2.0 * s * c * apq + s * s * aqq;
            var newAqq = s * s * app + 2.0 * s * c * apq + c * c * aqq;

            if (p == 0 && q == 1)
            {
                var n02 = c * a20 - s * a21;
                var n12 = s * a20 + c * a21;
                a00 = newApp; a11 = newAqq; a01 = a10 = 0;
                a02 = a20 = n02; a12 = a21 = n12;
            }
            else if (p == 0 && q == 2)
            {
                var n01 = c * a10 - s * a12;
                var n21 = s * a10 + c * a12;
                a00 = newApp; a22 = newAqq; a02 = a20 = 0;
                a01 = a10 = n01; a12 = a21 = n21;
            }
            else
            {
                var n01 = c * a01 - s * a02;
                var n02 = s * a01 + c * a02;
                a11 = newApp; a22 = newAqq; a12 = a21 = 0;
                a01 = a10 = n01; a02 = a20 = n02;
            }
        }

        var minEig = Math.Min(a00, Math.Min(a11, a22));
        var maxEig = Math.Max(a00, Math.Max(a11, a22));
        if (minEig <= 1e-10) return double.PositiveInfinity;
        return Math.Sqrt(maxEig / minEig);
    }

    private static unsafe bool TrySolve3x3Stack(
        double a00, double a01, double a02,
        double a11, double a12, double a22,
        double b0, double b1, double b2,
        out double x0, out double x1, out double x2)
    {
        x0 = x1 = x2 = 0;
        var m = stackalloc double[12];
        m[0] = a00; m[1] = a01; m[2] = a02; m[3] = b0;
        m[4] = a01; m[5] = a11; m[6] = a12; m[7] = b1;
        m[8] = a02; m[9] = a12; m[10] = a22; m[11] = b2;

        for (var col = 0; col < 3; col++)
        {
            var piv = col;
            for (var r = col + 1; r < 3; r++)
                if (Math.Abs(m[r * 4 + col]) > Math.Abs(m[piv * 4 + col])) piv = r;
            if (Math.Abs(m[piv * 4 + col]) < 1e-10) return false;
            if (piv != col)
            {
                for (var c = col; c < 4; c++)
                    (m[col * 4 + c], m[piv * 4 + c]) = (m[piv * 4 + c], m[col * 4 + c]);
            }
            var diag = m[col * 4 + col];
            for (var c = col; c < 4; c++) m[col * 4 + c] /= diag;
            for (var r = 0; r < 3; r++)
            {
                if (r == col) continue;
                var f = m[r * 4 + col];
                for (var c = col; c < 4; c++) m[r * 4 + c] -= f * m[col * 4 + c];
            }
        }

        x0 = m[3];
        x1 = m[7];
        x2 = m[11];
        return true;
    }
}
