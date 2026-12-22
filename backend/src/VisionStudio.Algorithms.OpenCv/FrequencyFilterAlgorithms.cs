using OpenCvSharp;

namespace VisionStudio.Algorithms;

internal static class FrequencyFilterAlgorithms
{
    internal sealed record Options(
        string Filter, double WavelengthMinPx, double WavelengthMaxPx,
        double DirectionDeg, double DirectionWidthDeg, double MaskBlurPx,
        bool KeepDc, string OutputMode, int MaxPixels,
        bool CenteredSpectrum = true, bool EmitSpectrum = false, bool EmitComplex = false,
        string DetrendMode = "none", int AntiWrapMarginPx = 0);

    internal sealed record FftResult(
        Mat Image, int PaddedWidth, int PaddedHeight, double PassRatio,
        Mat? SpectrumImage = null, Mat? ComplexSpectrum = null,
        double EnergyBefore = 0, double EnergyAfter = 0, double EnergyRetentionRatio = 1);

    internal static Mat Convolve(
        Mat source, double[][] kernel, double divisor, Point? anchor, double delta, BorderTypes border,
        CancellationToken cancellationToken)
        => ConvolveWithOverflow(source, kernel, divisor, anchor, delta, border, source.Depth(), out _, cancellationToken);

    internal static Mat ConvolveWithOverflow(
        Mat source, double[][] kernel, double divisor, Point? anchor, double delta, BorderTypes border,
        MatType targetDepth, out long overflowCount, CancellationToken cancellationToken)
    {
        var rows = kernel.Length;
        var cols = kernel[0].Length;
        var buffer = new float[rows * cols];
        for (var row = 0; row < rows; row++)
            for (var column = 0; column < cols; column++)
                buffer[row * cols + column] = (float)(kernel[row][column] / divisor);

        using var kernelMat = new Mat(rows, cols, MatType.CV_32FC1);
        kernelMat.SetArray(buffer);
        using var source32 = new Mat();
        source.ConvertTo(source32, MatType.CV_32F);
        using var filtered32 = new Mat();
        Cv2.Filter2D(source32, filtered32, MatType.CV_32F, kernelMat, anchor, delta, border);
        cancellationToken.ThrowIfCancellationRequested();

        overflowCount = 0;
        if (targetDepth == MatType.CV_8U || targetDepth == MatType.CV_16U)
        {
            var maxVal = targetDepth == MatType.CV_8U ? 255f : 65535f;
            using var cont = filtered32.IsContinuous() ? null : filtered32.Clone();
            var scan = cont ?? filtered32;
            using var flat = scan.Channels() == 1 ? null : scan.Reshape(1);
            (flat ?? scan).GetArray(out float[] vals);
            foreach (var v in vals)
                if (!float.IsFinite(v) || v < 0f || v > maxVal) overflowCount++;
        }

        if (targetDepth == MatType.CV_32F)
            return filtered32.Clone();

        return ToSourceDepth(filtered32, MatType.MakeType(targetDepth.Depth, source.Channels()));
    }

    internal static FftResult Filter(Mat source, Options options, CancellationToken cancellationToken)
    {
        var paddedWidth = Cv2.GetOptimalDFTSize(source.Cols + options.AntiWrapMarginPx);
        var paddedHeight = Cv2.GetOptimalDFTSize(source.Rows + options.AntiWrapMarginPx);
        var paddedPixels = (long)paddedWidth * paddedHeight;
        if (paddedPixels > options.MaxPixels)
            throw new InvalidOperationException(
                $"image.fftFilter would pad to {paddedWidth}x{paddedHeight} ({paddedPixels} px) above maxPixels={options.MaxPixels}; " +
                "downscale upstream (image.resize) or raise maxPixels — FFT memory grows with the padded area.");

        using var mask = BuildMask(paddedWidth, paddedHeight, options, out var passRatio);
        if (passRatio <= 0)
            throw new InvalidOperationException(
                "image.fftFilter mask removes every frequency; widen the wavelength band or the direction window.");

        var channels = source.Channels();
        var split = Cv2.Split(source);
        var filtered = new Mat[channels];
        Mat? spectrumImage = null;
        Mat? complexSpectrum = null;
        double energyBefore = 0, energyAfter = 0;
        try
        {
            for (var index = 0; index < channels; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (chOut, chSpec, chComplex, eBefore, eAfter) = FilterChannelEx(
                    split[index], mask, paddedWidth, paddedHeight, options,
                    captureSpectrum: index == 0 && (options.EmitSpectrum || options.EmitComplex),
                    cancellationToken);
                filtered[index] = chOut;
                energyBefore += eBefore;
                energyAfter += eAfter;
                if (index == 0)
                {
                    spectrumImage = chSpec;
                    complexSpectrum = chComplex;
                }
            }

            var energyRetention = energyBefore > 1e-12 ? energyAfter / energyBefore : 1.0;
            using var merged = new Mat();
            Cv2.Merge(filtered, merged);
            var outMat = ToSourceDepth(merged, source.Type());
            return new FftResult(outMat, paddedWidth, paddedHeight, passRatio,
                spectrumImage, complexSpectrum, energyBefore, energyAfter, energyRetention);
        }
        catch
        {
            spectrumImage?.Dispose();
            complexSpectrum?.Dispose();
            throw;
        }
        finally
        {
            foreach (var mat in split) mat.Dispose();
            foreach (var mat in filtered) mat?.Dispose();
        }
    }

    private static Mat ToSourceDepth(Mat source32, MatType sourceType)
    {
        var result = new Mat();
        try { source32.ConvertTo(result, sourceType); return result; }
        catch { result.Dispose(); throw; }
    }

    private static Mat BuildMask(int width, int height, Options options, out double passRatio)
    {
        // 未搬移的频谱以角点为 DC；按周期环绕计算频率，不需要 fftShift。
        var (fLow, fHigh) = Band(options);
        var wedge = options.DirectionWidthDeg is > 0 and < 360;
        var halfWidthRad = options.DirectionWidthDeg * Math.PI / 360.0;
        var direction = options.DirectionDeg % 180.0;
        if (direction < 0) direction += 180.0;
        var directionRad = direction * Math.PI / 180.0;
        var keepOnly = options.Filter == "bandpass";

        var buffer = new float[width * height];
        long passed = 0;
        for (var y = 0; y < height; y++)
        {
            var cy = y <= height / 2 ? y : y - height;
            var fy = (double)cy / height;
            for (var x = 0; x < width; x++)
            {
                var cx = x <= width / 2 ? x : x - width;
                var fx = (double)cx / width;
                var frequency = Math.Sqrt(fx * fx + fy * fy);
                var inBand = frequency >= fLow && frequency <= fHigh;
                bool keep = options.Filter switch
                {
                    "lowpass" => frequency <= fHigh,
                    "highpass" => frequency >= fLow,
                    "bandpass" => inBand,
                    _ => !inBand
                };
                if (wedge)
                {
                    var angle = Math.Atan2(fy, fx);
                    var delta = Math.Abs(NormalizeRadians(angle - directionRad));
                    delta = Math.Min(delta, Math.PI - delta);
                    var inWedge = delta <= halfWidthRad;
                    keep = keepOnly ? keep && inWedge : !(!keep && inWedge);
                }
                buffer[y * width + x] = keep ? 1f : 0f;
                if (keep) passed++;
            }
        }

        passRatio = (double)passed / (width * height);
        var mask = new Mat(height, width, MatType.CV_32FC1);
        try
        {
            mask.SetArray(buffer);
            if (options.MaskBlurPx > 0)
                // 频谱掩膜是周期性的，不能按普通图像边界处理。
                Cv2.GaussianBlur(mask, mask, new Size(0, 0), options.MaskBlurPx, options.MaskBlurPx, BorderTypes.Wrap);
            if (options.KeepDc) mask.Set(0, 0, 1f);
            // 诊断必须描述“最终增益大于零”的频谱比例：模糊把硬边界摊成过渡带，
            // keepDc 又强制放行 DC；沿用原始硬掩膜的计数会在 1xN 高通等场景误报空掩膜。
            passRatio = (double)Cv2.CountNonZero(mask) / (width * height);
            return mask;
        }
        catch { mask.Dispose(); throw; }
    }

    private static (double Flow, double Fhigh) Band(Options options)
    {
        var fMinWavelength = Math.Min(0.5, 1.0 / options.WavelengthMinPx);
        var fMaxWavelength = Math.Min(0.5, 1.0 / options.WavelengthMaxPx);
        return options.Filter switch
        {
            "lowpass" => (0, fMinWavelength),
            "highpass" => (fMaxWavelength, 0.5),
            _ => (fMaxWavelength, fMinWavelength)
        };
    }

    private static double NormalizeRadians(double radians)
    {
        var value = radians % (2 * Math.PI);
        if (value <= -Math.PI) value += 2 * Math.PI;
        if (value > Math.PI) value -= 2 * Math.PI;
        return value;
    }

    private static (Mat Output, Mat? SpectrumImage, Mat? ComplexSpectrum, double EnergyBefore, double EnergyAfter) FilterChannelEx(
        Mat channel, Mat mask, int paddedWidth, int paddedHeight, Options options, bool captureSpectrum, CancellationToken cancellationToken)
    {
        using var source32 = new Mat();
        channel.ConvertTo(source32, MatType.CV_32F);
        var chMean = Cv2.Mean(source32).Val0;

        using var work32 = source32.Clone();
        if (options.DetrendMode == "mean")
        {
            Cv2.Subtract(work32, Scalar.All(chMean), work32);
        }
        else if (options.DetrendMode == "hannwindow")
        {
            Cv2.Subtract(work32, Scalar.All(chMean), work32);
            using var hann = new Mat();
            Cv2.CreateHanningWindow(hann, work32.Size(), MatType.CV_32F);
            Cv2.Multiply(work32, hann, work32);
        }

        using var padded = new Mat();
        Cv2.CopyMakeBorder(work32, padded, 0, paddedHeight - work32.Rows, 0, paddedWidth - work32.Cols,
            BorderTypes.Reflect101, Scalar.All(0));
        cancellationToken.ThrowIfCancellationRequested();
        using var spectrum = new Mat();
        Cv2.Dft(padded, spectrum, DftFlags.ComplexOutput);
        cancellationToken.ThrowIfCancellationRequested();

        var energyBefore = ComputeL2Energy(source32);
        var planes = Cv2.Split(spectrum);
        Mat? specImg = null;
        Mat? complexImg = null;
        try
        {
            Cv2.Multiply(planes[0], mask, planes[0]);
            Cv2.Multiply(planes[1], mask, planes[1]);
            using var merged = new Mat();
            Cv2.Merge(planes, merged);

            if (captureSpectrum && options.EmitComplex)
                complexImg = merged.Clone();

            if (captureSpectrum && options.EmitSpectrum)
            {
                using var mag = new Mat();
                Cv2.Magnitude(planes[0], planes[1], mag);
                Cv2.Add(mag, Scalar.All(1.0), mag);
                Cv2.Log(mag, mag);
                if (options.CenteredSpectrum) FftShiftInPlace(mag);
                using var norm = new Mat();
                Cv2.Normalize(mag, norm, 0, 255, NormTypes.MinMax);
                specImg = new Mat();
                norm.ConvertTo(specImg, MatType.CV_8UC1);
            }

            using var inverse = new Mat();
            Cv2.Idft(merged, inverse, DftFlags.Scale | DftFlags.RealOutput);
            using var cropped = new Mat(inverse, new Rect(0, 0, source32.Cols, source32.Rows));
            if (options.DetrendMode is "mean" or "hannwindow" && options.OutputMode != "removed")
                Cv2.Add(cropped, Scalar.All(chMean), cropped);

            var energyAfter = ComputeL2Energy(cropped);

            if (options.OutputMode == "removed")
            {
                Mat? removed = new Mat();
                try
                {
                    Cv2.Subtract(source32, cropped, removed);
                    if (channel.Depth() == MatType.CV_32F)
                    {
                        var result = removed;
                        removed = null;
                        return (result, specImg, complexImg, energyBefore, ComputeL2Energy(result));
                    }
                    // 整型残差加回输入均值，避免负半周被饱和截掉。
                    var centered = new Mat();
                    try { removed.ConvertTo(centered, MatType.CV_32F, 1.0, chMean); return (centered, specImg, complexImg, energyBefore, ComputeL2Energy(centered)); }
                    catch { centered.Dispose(); throw; }
                }
                finally { removed?.Dispose(); }
            }
            return (cropped.Clone(), specImg, complexImg, energyBefore, energyAfter);
        }
        catch
        {
            specImg?.Dispose();
            complexImg?.Dispose();
            throw;
        }
        finally { foreach (var plane in planes) plane.Dispose(); }
    }

    private static double ComputeL2Energy(Mat f32)
    {
        using var sq = new Mat();
        Cv2.Multiply(f32, f32, sq);
        return Cv2.Sum(sq).Val0;
    }

    private static void FftShiftInPlace(Mat mat)
    {
        var cx = mat.Cols / 2;
        var cy = mat.Rows / 2;
        if (cx == 0 || cy == 0) return;
        using var q0 = new Mat(mat, new Rect(0, 0, cx, cy));
        using var q1 = new Mat(mat, new Rect(cx, 0, cx, cy));
        using var q2 = new Mat(mat, new Rect(0, cy, cx, cy));
        using var q3 = new Mat(mat, new Rect(cx, cy, cx, cy));
        using var tmp = new Mat();
        q0.CopyTo(tmp); q3.CopyTo(q0); tmp.CopyTo(q3);
        q1.CopyTo(tmp); q2.CopyTo(q1); tmp.CopyTo(q2);
    }

    /// <summary>逐通道均值（频域滤波输出诊断）。</summary>
    internal static double[] ChannelMeans(Mat source)
    {
        var means = new double[source.Channels()];
        for (var index = 0; index < means.Length; index++)
        {
            using var channel = new Mat();
            Cv2.ExtractChannel(source, channel, index);
            means[index] = Cv2.Mean(channel).Val0;
        }
        return means;
    }

    /// <summary>16 位输出的 0 / 65535 饱和像素数（<=0 与 >=65535 判定）。</summary>
    internal static (long Low, long High) CountUInt16Saturation(Mat image)
    {
        using var low = new Mat();
        using var high = new Mat();
        Cv2.Compare(image, Scalar.All(0), low, CmpTypes.LE);
        Cv2.Compare(image, Scalar.All(65535), high, CmpTypes.GE);
        return (Cv2.CountNonZero(low), Cv2.CountNonZero(high));
    }
}
