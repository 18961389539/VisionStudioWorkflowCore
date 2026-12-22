using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace VisionStudio.Api.Metrology;

/// <summary>
/// PDF 导出：把打印就绪 HTML 交给本机 Chromium 内核（Edge/Chrome）无头打印。
/// 不引入 PDF NuGet 依赖，中文由系统字体渲染；现场 Windows 主机通常已带 Edge。
///
/// 未安装浏览器时显式抛错，绝不返回扩展名为 .pdf 的 HTML 冒充 PDF。
/// 可用环境变量 VISIONSTUDIO_PDF_BROWSER 指定浏览器可执行文件路径。
/// </summary>
public static class MetrologyPdfExporter
{
    private static readonly TimeSpan PrintTimeout = TimeSpan.FromSeconds(30);

    public static string? FindBrowser()
    {
        var configured = Environment.GetEnvironmentVariable("VISIONSTUDIO_PDF_BROWSER");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;

        var candidates = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            candidates.Add(Path.Combine(programFilesX86, "Microsoft", "Edge", "Application", "msedge.exe"));
            candidates.Add(Path.Combine(programFiles, "Microsoft", "Edge", "Application", "msedge.exe"));
            candidates.Add(Path.Combine(localAppData, "Microsoft", "Edge", "Application", "msedge.exe"));
            candidates.Add(Path.Combine(programFiles, "Google", "Chrome", "Application", "chrome.exe"));
            candidates.Add(Path.Combine(programFilesX86, "Google", "Chrome", "Application", "chrome.exe"));
        }
        else
        {
            candidates.Add("/usr/bin/microsoft-edge");
            candidates.Add("/usr/bin/google-chrome");
            candidates.Add("/usr/bin/chromium");
            candidates.Add("/usr/bin/chromium-browser");
            candidates.Add("/snap/bin/chromium");
        }
        return candidates.FirstOrDefault(File.Exists);
    }

    public static async Task<byte[]> BuildAsync(MetrologyStudy study, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(study);
        var browser = FindBrowser()
            ?? throw new InvalidOperationException(
                "PDF export requires Microsoft Edge or Google Chrome on the host. " +
                "Install one, or set VISIONSTUDIO_PDF_BROWSER to the browser executable path. " +
                "The HTML report endpoint remains available for browser printing.");

        var token = Guid.NewGuid().ToString("N");
        var workingDirectory = Path.Combine(Path.GetTempPath(), "visionstudio-metrology");
        Directory.CreateDirectory(workingDirectory);
        var htmlPath = Path.Combine(workingDirectory, $"{token}.html");
        var pdfPath = Path.Combine(workingDirectory, $"{token}.pdf");
        try
        {
            await File.WriteAllTextAsync(htmlPath, MetrologyReportBuilder.BuildHtml(study), new UTF8Encoding(false), ct);
            var startInfo = new ProcessStartInfo
            {
                FileName = browser,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add("--headless=new");
            startInfo.ArgumentList.Add("--disable-gpu");
            startInfo.ArgumentList.Add("--no-pdf-header-footer");
            startInfo.ArgumentList.Add("--disable-extensions");
            startInfo.ArgumentList.Add("--allow-file-access-from-files");
            startInfo.ArgumentList.Add($"--print-to-pdf={pdfPath}");
            startInfo.ArgumentList.Add(new Uri(htmlPath).AbsoluteUri);

            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
                throw new InvalidOperationException($"Failed to start PDF browser '{browser}'.");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(PrintTimeout);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                TryKill(process);
                throw new InvalidOperationException(
                    $"PDF export timed out after {PrintTimeout.TotalSeconds:0} seconds; verify the browser installation.");
            }

            if (process.ExitCode != 0)
            {
                var error = await process.StandardError.ReadToEndAsync(ct);
                throw new InvalidOperationException(
                    $"PDF browser exited with code {process.ExitCode.ToString(CultureInfo.InvariantCulture)}: {Truncate(error, 300)}");
            }
            if (!File.Exists(pdfPath))
                throw new InvalidOperationException("PDF browser did not produce a PDF file.");
            var bytes = await File.ReadAllBytesAsync(pdfPath, ct);
            if (bytes.Length < 800)
                throw new InvalidOperationException("PDF export produced an unexpectedly small file.");
            return bytes;
        }
        finally
        {
            TryDelete(htmlPath);
            TryDelete(pdfPath);
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // 进程已退出：无需处理。
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
            // 临时文件清理失败不影响导出结果。
        }
    }

    private static string Truncate(string value, int length)
        => string.IsNullOrWhiteSpace(value) ? "(no stderr)" : value.Length <= length ? value.Trim() : value[..length].Trim();
}