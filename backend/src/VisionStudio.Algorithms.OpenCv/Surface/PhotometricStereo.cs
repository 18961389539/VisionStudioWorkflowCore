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
    double ValidRatio) : IDisposable
{
    public void Dispose()
    {
        NormalX.Dispose();
        NormalY.Dispose();
        NormalZ.Dispose();
        Albedo.Dispose();
        Residual.Dispose();
        ValidMask.Dispose();
        ConfidenceMap.Dispose();
    }
}

public static class PhotometricStereo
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
        CancellationToken cancellationToken = default)
    {
        if (lights.Count < 3)
            throw new ArgumentException("PhotometricStereo requires at least 3 calibrated light directions.");
        if (minValidDirections < 3)
            throw new ArgumentException("minValidDirections must be at least 3.");

        // Validate all calibrated frame keys exist and check light matrix rank & condition number
        var orderedMats = new List<Mat>(lights.Count);
        var normLights = new List<(double X, double Y, double Z, double Intensity)>(lights.Count);

        foreach (var l in lights)
        {
            if (!frames.TryGetValue(l.FrameKey, out var mat) || mat.Empty())
                throw new InvalidOperationException($"PhotometricStereo missing frame '{l.FrameKey}'.");
            if (!double.IsFinite(l.Lx) || !double.IsFinite(l.Ly) || !double.IsFinite(l.Lz) || !double.IsFinite(l.Intensity) || l.Intensity <= 0)
                throw new ArgumentException($"Invalid light calibration for '{l.FrameKey}'.");
            var len = Math.Sqrt(l.Lx * l.Lx + l.Ly * l.Ly + l.Lz * l.Lz);
            if (len < 1e-6)
                throw new ArgumentException($"Zero-length light vector for '{l.FrameKey}'.");
            orderedMats.Add(mat);
            normLights.Add((l.Lx / len, l.Ly / len, l.Lz / len, l.Intensity));
        }

        // Check duplicate directions
        for (var i = 0; i < normLights.Count; i++)
        {
            for (var j = i + 1; j < normLights.Count; j++)
            {
                var dot = normLights[i].X * normLights[j].X + normLights[i].Y * normLights[j].Y + normLights[i].Z * normLights[j].Z;
                if (dot > 0.9998) // < ~1.1 deg apart
                    throw new InvalidOperationException($"PhotometricStereo rejected: light directions {i} and {j} are nearly identical.");
            }
        }

        var cond = ComputeLightMatrixConditionNumber(normLights);
        if (!double.IsFinite(cond) || cond > maxConditionNumber)
            throw new InvalidOperationException($"PhotometricStereo rejected: light matrix condition number {cond:F2} exceeds {maxConditionNumber}.");

        var rows = orderedMats[0].Rows;
        var cols = orderedMats[0].Cols;
        var kCount = orderedMats.Count;

        var fFrames = new List<Mat>(kCount);
        Mat? darkF32 = null;
        try
        {
            if (darkField is not null && !darkField.Empty())
            {
                if (darkField.Rows != rows || darkField.Cols != cols)
                    throw new ArgumentException("darkField size must match frames.");
                darkF32 = new Mat();
                darkField.ConvertTo(darkF32, MatType.CV_32FC1);
            }

            for (var k = 0; k < kCount; k++)
            {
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

            var nxMat = new Mat(rows, cols, MatType.CV_32FC1, Scalar.All(0));
            var nyMat = new Mat(rows, cols, MatType.CV_32FC1, Scalar.All(0));
            var nzMat = new Mat(rows, cols, MatType.CV_32FC1, Scalar.All(0));
            var albedoMat = new Mat(rows, cols, MatType.CV_32FC1, Scalar.All(0));
            var resMat = new Mat(rows, cols, MatType.CV_32FC1, Scalar.All(0));
            var validMask = new Mat(rows, cols, MatType.CV_8UC1, Scalar.All(0));
            var confMat = new Mat(rows, cols, MatType.CV_32FC1, Scalar.All(0));

            long roiCount = 0;
            long validCount = 0;
            var obsI = new double[kCount];
            var obsIdx = new int[kCount];

            for (var y = 0; y < rows; y++)
            {
                if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                for (var x = 0; x < cols; x++)
                {
                    if (roiMask is not null && roiMask.At<byte>(y, x) == 0) continue;
                    roiCount++;

                    var nValid = 0;
                    for (var k = 0; k < kCount; k++)
                    {
                        var raw = (double)fFrames[k].At<float>(y, x);
                        if (raw >= saturationThreshold || raw <= shadowThreshold) continue;
                        obsI[nValid] = raw / normLights[k].Intensity;
                        obsIdx[nValid] = k;
                        nValid++;
                    }

                    if (nValid < minValidDirections) continue;

                    // Solve weighted least squares L^T L g = L^T I (weights = 1 for valid observations)
                    var ltl = new double[3, 3];
                    var lti = new double[3];
                    for (var m = 0; m < nValid; m++)
                    {
                        var l = normLights[obsIdx[m]];
                        var iv = obsI[m];
                        ltl[0, 0] += l.X * l.X; ltl[0, 1] += l.X * l.Y; ltl[0, 2] += l.X * l.Z;
                        ltl[1, 1] += l.Y * l.Y; ltl[1, 2] += l.Y * l.Z;
                        ltl[2, 2] += l.Z * l.Z;
                        lti[0] += l.X * iv;
                        lti[1] += l.Y * iv;
                        lti[2] += l.Z * iv;
                    }
                    ltl[1, 0] = ltl[0, 1];
                    ltl[2, 0] = ltl[0, 2];
                    ltl[2, 1] = ltl[1, 2];

                    if (!TrySolve3x3(ltl, lti, out var g)) continue;

                    var alb = Math.Sqrt(g[0] * g[0] + g[1] * g[1] + g[2] * g[2]);
                    if (!double.IsFinite(alb) || alb < 1e-6) continue;

                    var nx = g[0] / alb;
                    var ny = g[1] / alb;
                    var nz = g[2] / alb;

                    // Compute normalized RMS residual
                    var errSq = 0.0;
                    var iSq = 0.0;
                    for (var m = 0; m < nValid; m++)
                    {
                        var l = normLights[obsIdx[m]];
                        var pred = l.X * g[0] + l.Y * g[1] + l.Z * g[2];
                        var diff = obsI[m] - pred;
                        errSq += diff * diff;
                        iSq += obsI[m] * obsI[m];
                    }
                    var relRes = Math.Sqrt(errSq / Math.Max(1e-9, iSq));
                    resMat.Set(y, x, (float)relRes);
                    if (relRes > maxResidual) continue;

                    validCount++;
                    validMask.Set(y, x, (byte)255);
                    nxMat.Set(y, x, (float)nx);
                    nyMat.Set(y, x, (float)ny);
                    nzMat.Set(y, x, (float)nz);
                    albedoMat.Set(y, x, (float)alb);
                    confMat.Set(y, x, (float)Math.Clamp(1.0 - relRes / maxResidual, 0.0, 1.0));
                }
            }

            var validRatio = roiCount > 0 ? (double)validCount / roiCount : 0.0;
            return new PhotometricStereoResult(nxMat, nyMat, nzMat, albedoMat, resMat, validMask, confMat, cond, validRatio);
        }
        finally
        {
            darkF32?.Dispose();
            foreach (var f in fFrames) f.Dispose();
        }
    }

    private static double ComputeLightMatrixConditionNumber(List<(double X, double Y, double Z, double Intensity)> lights)
    {
        var ltl = new double[3, 3];
        foreach (var l in lights)
        {
            ltl[0, 0] += l.X * l.X; ltl[0, 1] += l.X * l.Y; ltl[0, 2] += l.X * l.Z;
            ltl[1, 1] += l.Y * l.Y; ltl[1, 2] += l.Y * l.Z;
            ltl[2, 2] += l.Z * l.Z;
        }
        ltl[1, 0] = ltl[0, 1]; ltl[2, 0] = ltl[0, 2]; ltl[2, 1] = ltl[1, 2];

        // Jacobi eigenvalues of 3x3 symmetric L^T L
        for (var iter = 0; iter < 50; iter++)
        {
            var maxVal = 0.0; int p = 0, q = 1;
            for (var i = 0; i < 3; i++)
                for (var j = i + 1; j < 3; j++)
                    if (Math.Abs(ltl[i, j]) > maxVal) { maxVal = Math.Abs(ltl[i, j]); p = i; q = j; }
            if (maxVal < 1e-12) break;
            var phi = 0.5 * Math.Atan2(2 * ltl[p, q], ltl[q, q] - ltl[p, p]);
            var c = Math.Cos(phi); var s = Math.Sin(phi);
            var app = ltl[p, p]; var aqq = ltl[q, q]; var apq = ltl[p, q];
            for (var i = 0; i < 3; i++)
            {
                if (i == p || i == q) continue;
                var aip = ltl[i, p]; var aiq = ltl[i, q];
                ltl[i, p] = ltl[p, i] = c * aip - s * aiq;
                ltl[i, q] = ltl[q, i] = s * aip + c * aiq;
            }
            ltl[p, p] = c * c * app - 2 * s * c * apq + s * s * aqq;
            ltl[q, q] = s * s * app + 2 * s * c * apq + c * c * aqq;
            ltl[p, q] = ltl[q, p] = 0;
        }
        var minEig = Math.Min(ltl[0, 0], Math.Min(ltl[1, 1], ltl[2, 2]));
        var maxEig = Math.Max(ltl[0, 0], Math.Max(ltl[1, 1], ltl[2, 2]));
        if (minEig <= 1e-10) return double.PositiveInfinity;
        return Math.Sqrt(maxEig / minEig);
    }

    private static bool TrySolve3x3(double[,] a, double[] b, out double[] x)
    {
        x = new double[3];
        var m = new double[3, 4];
        for (var i = 0; i < 3; i++)
        {
            for (var j = 0; j < 3; j++) m[i, j] = a[i, j];
            m[i, 3] = b[i];
        }
        for (var col = 0; col < 3; col++)
        {
            var piv = col;
            for (var r = col + 1; r < 3; r++)
                if (Math.Abs(m[r, col]) > Math.Abs(m[piv, col])) piv = r;
            if (Math.Abs(m[piv, col]) < 1e-10) return false;
            if (piv != col)
                for (var c = col; c < 4; c++) (m[col, c], m[piv, c]) = (m[piv, c], m[col, c]);
            var diag = m[col, col];
            for (var c = col; c < 4; c++) m[col, c] /= diag;
            for (var r = 0; r < 3; r++)
            {
                if (r == col) continue;
                var f = m[r, col];
                for (var c = col; c < 4; c++) m[r, c] -= f * m[col, c];
            }
        }
        x[0] = m[0, 3]; x[1] = m[1, 3]; x[2] = m[2, 3];
        return true;
    }
}
