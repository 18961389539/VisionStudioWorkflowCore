using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace VisionStudio.Algorithms.OpenCv.Surface;

internal static unsafe class PhotometricConfidenceEvaluator
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double ResolveOutlierTriggerThreshold(double maxResidual)
        => Math.Clamp(maxResidual * 0.2, 0.02, 0.05);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ComputeConfidence(double relRes, double maxResidual)
        => (float)Math.Clamp(1.0 - relRes / maxResidual, 0.0, 1.0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WriteValidPixel(
        int x,
        double gx,
        double gy,
        double gz,
        double alb,
        double relRes,
        double maxResidual,
        float* nxPtr,
        float* nyPtr,
        float* nzPtr,
        float* albPtr,
        float* confPtr,
        byte* vmPtr)
    {
        var invAlb = 1.0 / alb;
        vmPtr[x] = 255;
        nxPtr[x] = (float)(gx * invAlb);
        nyPtr[x] = (float)(gy * invAlb);
        nzPtr[x] = (float)(gz * invAlb);
        albPtr[x] = (float)alb;
        confPtr[x] = ComputeConfidence(relRes, maxResidual);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void EvaluateSubset(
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
    public static void TryRefineOutlierSubsets(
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
    private static bool TryEvaluateCandidate(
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
        var model = PhotometricLightModel.GetOrBuildSubsetModel(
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
}
