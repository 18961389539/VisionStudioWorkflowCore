using Microsoft.AspNetCore.StaticFiles;

namespace VisionStudio.Api.Hosting;

/// <summary>
/// 静态资源 MIME 映射（2026-12-03）。Kestrel 默认的 <see cref="FileExtensionContentTypeProvider"/>
/// 里没有 <c>.webmanifest</c>：不补映射时 PWA manifest 会以 <c>application/octet-stream</c> 发出。
/// Chromium 仍然能解析，但 DevTools 的 Manifest 面板会报解析失败，反向代理与下载判定也会把它
/// 当二进制；这类"只在浏览器检查器里看得见"的偏差最容易在现场排查时误导人。
/// </summary>
public static class StaticAssets
{
    /// <summary>站点静态文件用的内容类型表：默认表 + 应用自有扩展名。</summary>
    public static FileExtensionContentTypeProvider ContentTypes()
    {
        var provider = new FileExtensionContentTypeProvider();
        provider.Mappings[".webmanifest"] = "application/manifest+json";
        // .svg 在不同 IIS/SDK 组合下的默认映射不一致，显式钉住，避免换宿主环境后图标变成下载。
        provider.Mappings[".svg"] = "image/svg+xml";
        return provider;
    }
}
