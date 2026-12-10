// 程序集归属：VisionStudio.Imaging（2026-11-25 从 Engine/Runtime 迁出）。
// 算法层需要「从执行上下文取图像」，这个扩展只依赖 NodeExecutionContext（Abstractions）
// 与 VisionImage（本程序集），因此与图像类型同层，不留在引擎运行时。
// 2026-12-10：namespace 已对齐程序集名（VisionStudio.Imaging）；消费方通过全局 using 获取。

namespace VisionStudio.Imaging;

public static class NodeExecutionContextImageExtensions
{
    public static VisionImage RequireImage(this NodeExecutionContext context, string port)
    {
        var image = context.Require<IVisionImage>(port);
        if (image is VisionImage engineImage) return engineImage;
        if (image.NativeImage is OpenCvSharp.Mat mat) return VisionImage.Borrow(mat);
        throw new InvalidOperationException($"Input '{port}' exposes native image type '{image.NativeImage?.GetType().FullName ?? "null"}'; built-in OpenCV nodes require OpenCvSharp.Mat.");
    }
}
