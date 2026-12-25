using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using OpenCvSharp;

namespace VisionStudio.Algorithms.OpenCv.Surface;

internal readonly record struct LightVec(double X, double Y, double Z, double InvIntensity);

internal sealed class LightSubsetModel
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

internal sealed class WorkerState(int kCount, Dictionary<ulong, LightSubsetModel>? localCache)
{
    public readonly nint[] FrameRowPtrs = new nint[kCount];
    public readonly Dictionary<ulong, LightSubsetModel>? LocalCache = localCache;
    public long RoiCount;
    public long ValidCount;
}

internal static class PhotometricLightModel
{
    public static (List<Mat> OrderedMats, LightVec[] NormLights, double ConditionNumber) ValidateAndNormalizeLights(
        IReadOnlyDictionary<string, Mat> frames,
        IReadOnlyList<PhotometricLight> lights,
        double maxConditionNumber)
    {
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

        return (orderedMats, normLights, cond);
    }

    public static (double Saturation, double Shadow, int EffectiveBitDepth, double EffectiveMaxValue) ResolveDynamicThresholds(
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LightSubsetModel GetOrBuildSubsetModel(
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

    public static LightSubsetModel BuildSubsetModel(ulong mask, LightVec[] lights, double maxConditionNumber)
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

    public static double ComputeLightMatrixConditionNumber(LightVec[] lights)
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

    public static double ComputeConditionNumber3x3(double a00, double a01, double a02, double a11, double a12, double a22)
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
}
