using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>
/// 推理节点（classification / obb / pose / anomaly / segmentation）的图像变换、叠加底图与掩膜轮廓提取。
/// </summary>
internal static class InferenceImageAlgorithms
{
    public static Mat ToBgrOverlay(Mat source, string contextLabel)
    {
        var overlay = new Mat();
        try
        {
            if (source.Channels() == 1) Cv2.CvtColor(source, overlay, ColorConversionCodes.GRAY2BGR);
            else if (source.Channels() == 3) source.CopyTo(overlay);
            else if (source.Channels() == 4) Cv2.CvtColor(source, overlay, ColorConversionCodes.BGRA2BGR);
            else throw new InvalidOperationException($"{contextLabel} supports 1, 3, or 4 channel images; received {source.Channels()}.");
            return overlay;
        }
        catch
        {
            overlay.Dispose();
            throw;
        }
    }

    public static void Resize(Mat source, Mat destination, Size dsize, InterpolationFlags interpolation = InterpolationFlags.Linear)
        => Cv2.Resize(source, destination, dsize, 0, 0, interpolation);

    public static void Flip(Mat source, Mat destination, FlipMode flipMode)
        => Cv2.Flip(source, destination, flipMode);

    public static Point[]? FindLargestExternalContour(Mat roi)
    {
        Cv2.FindContours(roi, out Point[][] rings, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var best = -1;
        var bestArea = 0d;
        for (var i = 0; i < rings.Length; i++)
        {
            var area = Cv2.ContourArea(rings[i], false);
            if (best < 0 || area > bestArea)
            {
                best = i;
                bestArea = area;
            }
        }
        return best >= 0 ? rings[best] : null;
    }

    public static void NormalizeBgrTensorInto(
        float[] values, int offset, Mat source, int width, int height,
        double scale, double[] means, double pad, bool useCrop, bool useLetterbox, bool swapRB, bool channelsLast)
    {
        using var bgr = new Mat();
        if (source.Channels() == 3) source.CopyTo(bgr);
        else Cv2.CvtColor(source, bgr, source.Channels() switch
        {
            1 => ColorConversionCodes.GRAY2BGR,
            4 => ColorConversionCodes.BGRA2BGR,
            _ => throw new InvalidOperationException($"ONNX inference supports 1, 3, or 4 channel images; received {source.Channels()}.")
        });

        using var resized = new Mat();
        if (useCrop)
        {
            if (useLetterbox)
                throw new InvalidOperationException("ONNX preprocessing cannot enable crop and letterbox together.");
            var factor = Math.Max((double)width / bgr.Width, (double)height / bgr.Height);
            using var scaled = new Mat();
            Cv2.Resize(bgr, scaled, new Size(Math.Max(width, (int)Math.Round(bgr.Width * factor)), Math.Max(height, (int)Math.Round(bgr.Height * factor))));
            using var cropped = new Mat(scaled, new Rect((scaled.Width - width) / 2, (scaled.Height - height) / 2, width, height));
            cropped.CopyTo(resized);
        }
        else if (useLetterbox)
        {
            var factor = Math.Min((double)width / bgr.Width, (double)height / bgr.Height);
            var newW = Math.Max(1, (int)Math.Round(bgr.Width * factor));
            var newH = Math.Max(1, (int)Math.Round(bgr.Height * factor));
            using var scaled = new Mat();
            Cv2.Resize(bgr, scaled, new Size(newW, newH));
            resized.Create(height, width, MatType.CV_8UC3);
            resized.SetTo(new Scalar(pad, pad, pad));
            var padX = (width - newW) / 2;
            var padY = (height - newH) / 2;
            using var roi = new Mat(resized, new Rect(padX, padY, newW, newH));
            scaled.CopyTo(roi);
        }
        else
        {
            Cv2.Resize(bgr, resized, new Size(width, height));
        }

        var pixels = checked(width * height);
        Cv2.Split(resized, out var planes);
        try
        {
            for (var channel = 0; channel < 3; channel++)
            {
                var plane = planes[swapRB ? 2 - channel : channel];
                using var normalized = new Mat();
                plane.ConvertTo(normalized, MatType.CV_32FC1, scale, -means[channel] * scale);
                normalized.GetArray(out float[] channelValues);
                for (var index = 0; index < pixels; index++)
                {
                    var value = channelValues[index];
                    if (!float.IsFinite(value)) throw new InvalidOperationException("ONNX normalized input contains a non-finite value.");
                    values[channelsLast ? offset + index * 3 + channel : offset + channel * pixels + index] = value;
                }
            }
        }
        finally
        {
            foreach (var plane in planes) plane.Dispose();
        }
    }
}
