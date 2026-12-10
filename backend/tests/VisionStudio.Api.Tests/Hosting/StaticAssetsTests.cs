using VisionStudio.Api.Hosting;

namespace VisionStudio.Api.Tests.Hosting;

/// <summary>
/// 静态资源 MIME 映射（2026-12-03）。默认的 FileExtensionContentTypeProvider 不含 .webmanifest，
/// 缺映射时 PWA manifest 以 application/octet-stream 发出：Chromium 照样能解析，但 DevTools 的
/// Manifest 面板会报解析失败，反向代理也可能把它当二进制处理。这里钉住映射本身，
/// 免得以后换静态文件中间件写法（或改用别的 provider）时静默退化。
/// </summary>
public sealed class StaticAssetsTests
{
    [Theory]
    [InlineData(".webmanifest", "application/manifest+json")]
    [InlineData(".svg", "image/svg+xml")]
    [InlineData(".png", "image/png")]
    public void ContentTypes_MapPwaAssets(string extension, string expected)
    {
        Assert.True(StaticAssets.ContentTypes().TryGetContentType("asset" + extension, out var contentType));
        Assert.Equal(expected, contentType);
    }
}
