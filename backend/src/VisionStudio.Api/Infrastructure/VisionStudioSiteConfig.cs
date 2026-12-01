using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.FileProviders;

namespace VisionStudio.Api.Infrastructure;

/// <summary>
/// F06：站点配置源（数据根 <c>site-config/appsettings.site.json</c>）。
///
/// 受支持的外部配置来源与优先级（低 → 高）：
///   内容根 appsettings.json → appsettings.{Environment}.json → **site-config/appsettings.site.json**
///   → 环境变量 → 命令行参数。
/// site-config 覆盖内容根文件（现场策略优先），但环境变量/命令行仍可对其做最终覆盖。
///
/// 本文件随系统备份导出（备份包 system/site-config 段），恢复数据根即恢复站点配置——
/// "备份的目录"与"实际生效的配置"不再脱节（此前该目录只是被复制、从未被加载）。
///
/// 敏感字段处理：站点文件可能包含连接串等敏感值，它们会进入备份包；若不希望导出，
/// 请把敏感项留在环境变量或密钥管理中——该文件缺席时相关配置回退到默认来源，
/// 恢复步骤：将 appsettings.site.json 放回数据根 site-config/ 后重启（无需其它操作）。
/// </summary>
public static class VisionStudioSiteConfig
{
    public const string FolderName = "site-config";
    public const string FileName = "appsettings.site.json";

    public static string ResolvePath(string contentRoot, IConfiguration? configuration = null)
        => Path.Combine(VisionStudioDataRoot.Resolve(contentRoot, configuration), FolderName, FileName);

    /// <summary>
    /// 把站点文件源插入到"环境变量源之前"（覆盖 appsettings* 文件源、被环境变量/命令行覆盖）。
    /// 文件不存在时 optional 跳过（行为与未配置时完全一致）。
    /// </summary>
    public static void AddSource(IConfigurationBuilder configuration, string contentRoot)
    {
        var path = ResolvePath(contentRoot, configuration as IConfiguration);
        // PhysicalFileProvider 要求其根目录存在（"可选文件"不等于"可选目录"）；预建空目录对运维
        // 也是放置位置提示，且对不存在文件的行为与未配置时完全一致。
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var source = new JsonConfigurationSource
        {
            FileProvider = new PhysicalFileProvider(directory),
            Path = Path.GetFileName(path),
            Optional = true,
            // 保持 false（2026-12-01 复核后回退）。曾尝试改成 true 以获得热重载，但该文件是现场
            // 手工编辑的 JSON：语法写错时解析异常发生在文件监视线程上，不是请求线程，
            // 没有中间件能把它转成 4xx，最坏情况是整个宿主终止。为了"改保留天数不用重启"
            // 而引入"手滑一个逗号就停线"的失败模式，不划算。
            //
            // 热更新仍然可用：appsettings.json 本身默认 reloadOnChange=true，且 TraceRetention /
            // StorageMaintenance 已改用 IOptionsMonitor —— 改 appsettings.json 里的同名键即时生效；
            // 只有被 site-config 覆盖的键才需要重启（这是有意的：站点级覆盖应该稳定）。
            ReloadOnChange = false
        };

        var sources = configuration.Sources;

        // Q05：必须插到**应用级**（无前缀）环境变量源之前——默认宿主已带前缀的源
        // （DOTNET_/ASPNETCORE_）排在任何 appsettings 文件之前；若按"第一个环境变量源"插入，
        // site-config 会落到 appsettings*.json 之前，被包内默认值静默覆盖（优先级与注释相反）。
        var insertIndex = -1;
        for (var i = 0; i < sources.Count; i++)
        {
            if (sources[i] is EnvironmentVariablesConfigurationSource { Prefix: null or "" })
            {
                insertIndex = i;
                break;
            }
        }
        if (insertIndex < 0)
        {
            // 回退（自定义 builder / 无环境变量源）：放到所有文件源之后，仍在命令行语义之前。
            for (var i = sources.Count - 1; i >= 0; i--)
            {
                if (sources[i] is FileConfigurationSource)
                {
                    insertIndex = i + 1;
                    break;
                }
            }
        }
        if (insertIndex >= 0) sources.Insert(insertIndex, source);
        else sources.Add(source);
    }
}
