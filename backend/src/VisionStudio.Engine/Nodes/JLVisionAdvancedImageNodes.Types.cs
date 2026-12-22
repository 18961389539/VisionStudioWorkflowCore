using System.Text.Json;
using JLVisionLib;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Algorithms;
using OpenCvSharp;

namespace VisionStudio.Engine.Nodes;

internal static class AdvancedImageValidation
{
    public static bool FiniteFloatImage(Mat mat)
    {
        if (mat.Empty()) return false;
        if (mat.Depth() == MatType.CV_32F)
        {
            using var copy = mat.IsContinuous() ? null : mat.Clone();
            var source = copy ?? mat;
            source.GetArray(out float[] values);
            foreach (var value in values)
                if (!float.IsFinite(value)) return false;
        }
        else if (mat.Depth() == MatType.CV_64F)
        {
            using var copy = mat.IsContinuous() ? null : mat.Clone();
            var source = copy ?? mat;
            source.GetArray(out double[] values);
            foreach (var value in values)
                if (!double.IsFinite(value)) return false;
        }
        return true;
    }
}
