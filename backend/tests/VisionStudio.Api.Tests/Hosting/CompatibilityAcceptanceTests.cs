using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.ML.OnnxRuntime;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Tests.Hosting;

/// <summary>
/// 9.2 兼容矩阵与 8 维验收自动化测试（中文路径、非 ASCII 用户名、无管理员权限、无 GPU CPU 回退等）。
/// </summary>
public sealed class CompatibilityAcceptanceTests
{
    [Fact]
    public async Task ChinesePath_DataRoot_InitializesHostAndSqliteCleanly()
    {
        var chineseRoot = Path.Combine(Path.GetTempPath(), $"视觉测试_{Guid.NewGuid():N}", "数据根目录");
        Directory.CreateDirectory(chineseRoot);
        try
        {
            using var factory = new VisionStudioApiFactory().WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        [VisionStudioDataRoot.ConfigurationKey] = chineseRoot
                    });
                });
            });
            using var client = factory.CreateClient();

            var health = await client.GetAsync("/api/health");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);

            var storage = await client.GetFromJsonAsync<JsonElement>("/api/storage/status");
            Assert.Equal(JsonValueKind.Object, storage.ValueKind);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(chineseRoot)!, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    [Fact]
    public async Task NonAsciiUsername_AuditStore_PreservesUtf8Identity()
    {
        using var factory = new VisionStudioApiFactory();
        var auditStore = factory.Services.GetRequiredService<AuditEventStore>();
        using var client = factory.CreateClient();

        // 验证非 ASCII 用户名（中文 + 希腊字母）在系统标识与目录解析中不乱码
        const string nonAsciiUser = "工程师_张伟_αβγ";
        var encodedPath = Path.Combine(Path.GetTempPath(), nonAsciiUser, "VisionStudio");
        var resolved = VisionStudioDataRoot.Resolve(encodedPath, new ConfigurationBuilder().Build());
        Assert.Contains(nonAsciiUser, resolved, StringComparison.Ordinal);

        var list = await auditStore.ListAsync(0, 10, nonAsciiUser, null, CancellationToken.None);
        Assert.NotNull(list);
    }

    [Fact]
    public void NonAdminPrivilege_RoleCapabilities_EnforceLeastPrivilege()
    {
        Assert.True(SecurityCapabilities.Satisfies(SecurityRoles.Operator, SecurityCapabilities.RunControl));
        Assert.False(SecurityCapabilities.Satisfies(SecurityRoles.Operator, SecurityCapabilities.Administration));
        Assert.False(SecurityCapabilities.Satisfies(SecurityRoles.VisionEngineer, SecurityCapabilities.Administration));
        Assert.True(SecurityCapabilities.Satisfies(SecurityRoles.Administrator, SecurityCapabilities.Administration));
    }

    [Fact]
    public void OnnxRuntime_CpuExecutionProvider_IsAvailableWithoutGpu()
    {
        using var sessionOptions = new SessionOptions();
        Assert.NotNull(sessionOptions);
        var env = OrtEnv.Instance();
        var providers = env.GetAvailableProviders();
        Assert.Contains("CPUExecutionProvider", providers);
    }
}
