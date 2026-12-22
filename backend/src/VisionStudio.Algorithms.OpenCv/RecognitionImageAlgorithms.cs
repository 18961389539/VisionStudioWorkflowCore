using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>识别节点共享的灰度归一化内核：通道→灰度、16U/浮点缩放/饱和到 8U。</summary>
internal static class RecognitionImageAlgorithms
{
    public static Mat ToGray8(Mat source)
    {
        if (source.Empty()) throw new InvalidOperationException("Recognition requires a non-empty image.");
        Mat? gray = null;
        try
        {
            if (source.Channels() == 1)
            {
                gray = source.Clone();
            }
            else
            {
                var code = source.Channels() switch
                {
                    3 => ColorConversionCodes.BGR2GRAY,
                    4 => ColorConversionCodes.BGRA2GRAY,
                    _ => throw new InvalidOperationException($"Recognition supports 1, 3, or 4 channel images; received {source.Channels()}.")
                };
                Cv2.CvtColor(source, gray = new Mat(), code);
            }

            if (gray.Depth() == MatType.CV_8U) return gray;
            var output = new Mat();
            try
            {
                var scale = gray.Depth() == MatType.CV_16U ? 1d / 257d : 1d;
                gray.ConvertTo(output, MatType.CV_8UC1, scale);
            }
            catch
            {
                output.Dispose();
                throw;
            }
            gray.Dispose();
            gray = null;
            return output;
        }
        catch
        {
            gray?.Dispose();
            throw;
        }
    }
}
