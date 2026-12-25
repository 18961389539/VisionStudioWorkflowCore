using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using OpenCvSharp;

namespace VisionStudio.Algorithms.OpenCv.Surface;

internal static unsafe class PhotometricNormalSolver
{
    [SkipLocalsInit]
    public static void ProcessRowRange(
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
        var vSat = new Vector<float>((float)satThresh);
        var vShadow = new Vector<float>((float)shadowThresh);
        var vMaxRes = new Vector<float>((float)maxResidual);
        var vInvMaxRes = new Vector<float>((float)(1.0 / maxResidual));
        var vOutlierRel = new Vector<float>((float)PhotometricConfidenceEvaluator.ResolveOutlierTriggerThreshold(maxResidual));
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
                    var conf = Vector.Min(vOne, Vector.Max(vZero, vOne - relRes * vInvMaxRes));

                    Unsafe.WriteUnaligned(nxPtr + x, gx * invAlb);
                    Unsafe.WriteUnaligned(nyPtr + x, gy * invAlb);
                    Unsafe.WriteUnaligned(nzPtr + x, gz * invAlb);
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
    private static void ProcessScalarSpan(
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
                var model = PhotometricLightModel.GetOrBuildSubsetModel(mask, normLights, maxConditionNumber, localCache, sharedCache);
                if (!model.IsValid || model.PseudoInvD is null) continue;

                PhotometricConfidenceEvaluator.EvaluateSubset(mask, kCount, model.PseudoInvD, normLights, obsI, out gx, out gy, out gz, out alb, out relRes);
                if (!double.IsFinite(alb) || alb < 1e-6) continue;
                solved = true;

                if (enableRobustRefinement && nValid > minValidDirections)
                {
                    PhotometricConfidenceEvaluator.TryRefineOutlierSubsets(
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

            validCount++;
            PhotometricConfidenceEvaluator.WriteValidPixel(
                x, gx, gy, gz, alb, relRes, maxResidual,
                nxPtr, nyPtr, nzPtr, albPtr, confPtr, vmPtr);
        }
    }

    public static bool TrySolveUnweightedStack(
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

        var cond = PhotometricLightModel.ComputeConditionNumber3x3(ltl00, ltl01, ltl02, ltl11, ltl12, ltl22);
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

    public static bool TrySolveIirlsStack(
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

    public static bool TrySolve3x3Stack(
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
