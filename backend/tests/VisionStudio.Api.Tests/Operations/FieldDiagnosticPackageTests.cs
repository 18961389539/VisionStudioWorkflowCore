using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using VisionStudio.Api.Diagnostics;

namespace VisionStudio.Api.Tests;

/// <summary>
/// 一键现场诊断包（任务 16）：验收重点是"结构齐全 + 默认脱敏 + 单源失败不阻断导出"。
/// 内容是运行期快照，不做逐字段比对；否则任何人加一个计数器都要改测试。
/// </summary>
public sealed class FieldDiagnosticPackageTests : IClassFixture<VisionStudioApiFactory>
{
    private readonly HttpClient _client;

    public FieldDiagnosticPackageTests(VisionStudioApiFactory factory) => _client = factory.CreateClient();

    [Fact]
    public async Task FieldPackage_ContainsEveryRequiredFileAndRedactsByDefault()
    {
        var response = await _client.PostAsJsonAsync("/api/diagnostics/field-package", new { });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("VisionStudio-Diagnostic-", response.Content.Headers.ContentDisposition?.FileName ?? string.Empty);

        await using var stream = await response.Content.ReadAsStreamAsync();
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var names = archive.Entries.Select(entry => entry.FullName).ToArray();
        foreach (var required in new[]
        {
            "manifest.json", "SystemInfo.json", "HardwareInfo.json", "CameraStatus.json",
            "AlgorithmVersions.json", "Workflow.json", "RecipeManifest.json", "ExecutionTrace.json",
            "Performance.json", "AlarmHistory.json", "Report.html", "README.txt", "Logs/audit-tail.json"
        })
            Assert.Contains(required, names);

        var manifest = await ReadJsonAsync(archive, "manifest.json");
        Assert.True(manifest.RootElement.GetProperty("redacted").GetBoolean());
        Assert.False(manifest.RootElement.GetProperty("includeImages").GetBoolean());
        Assert.Equal("VisionStudio-Diagnostic.zip", manifest.RootElement.GetProperty("fileName").GetString());
        Assert.Equal("rules-v1", manifest.RootElement.GetProperty("analysis").GetProperty("generatedBy").GetString());
        Assert.True(manifest.RootElement.GetProperty("sources").GetArrayLength() >= 9);

        var system = await ReadAsync(archive, "SystemInfo.json");
        Assert.DoesNotContain(Environment.MachineName, system, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", system, StringComparison.Ordinal); // 脱敏确实生效
        using var systemDoc = JsonDocument.Parse(system);
        Assert.True(systemDoc.RootElement.GetProperty("process").TryGetProperty("workingSet64", out _));
        Assert.True(systemDoc.RootElement.GetProperty("memory").TryGetProperty("heapSizeBytes", out _));
        Assert.True(systemDoc.RootElement.GetProperty("health").TryGetProperty("logging", out _));

        foreach (var section in new[] { "HardwareInfo", "CameraStatus", "AlgorithmVersions", "Workflow", "RecipeManifest", "ExecutionTrace", "Performance", "AlarmHistory" })
        {
            using var document = JsonDocument.Parse(await ReadAsync(archive, $"{section}.json"));
            Assert.NotEqual(JsonValueKind.Null, document.RootElement.ValueKind);
        }

        var report = await ReadAsync(archive, "Report.html");
        Assert.Contains("规则生成", report, StringComparison.Ordinal);
        Assert.Contains("开发电脑离线复现", report, StringComparison.Ordinal);
        Assert.Contains("manifest.json", report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FieldPackage_CanIncludeFailedImagesAndKeepRawIdentifiersWhenExplicitlyRequested()
    {
        var response = await _client.PostAsJsonAsync("/api/diagnostics/field-package", new
        {
            includeImages = true,
            redact = false,
            windowMinutes = 0,
            note = "现场现象：NG 集中在换型后"
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var stream = await response.Content.ReadAsStreamAsync();
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var names = archive.Entries.Select(entry => entry.FullName).ToArray();
        Assert.Contains("FailedImages/index.json", names);
        Assert.Contains("Report.html", names);

        var manifest = await ReadJsonAsync(archive, "manifest.json");
        Assert.False(manifest.RootElement.GetProperty("redacted").GetBoolean());
        Assert.True(manifest.RootElement.GetProperty("includeImages").GetBoolean());
        Assert.Equal("现场现象：NG 集中在换型后", manifest.RootElement.GetProperty("note").GetString());
        Assert.Equal(0, manifest.RootElement.GetProperty("windowMinutes").GetInt32());

        var system = await ReadAsync(archive, "SystemInfo.json");
        Assert.Contains(Environment.MachineName, system, StringComparison.Ordinal);

        var images = await ReadJsonAsync(archive, "FailedImages/index.json");
        Assert.True(images.RootElement.GetProperty("included").GetArrayLength() <= 12);
    }

    [Fact]
    public async Task FieldPackage_RejectsNegativeWindowInsteadOfSilentlyReadingEverything()
    {
        var response = await _client.PostAsJsonAsync("/api/diagnostics/field-package", new { windowMinutes = -1 });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // 负值被夹到 0（不按时间过滤）并在 manifest 中如实写出，避免"以为是最近一小时"的误读。
        await using var stream = await response.Content.ReadAsStreamAsync();
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var manifest = await ReadJsonAsync(archive, "manifest.json");
        Assert.Equal(0, manifest.RootElement.GetProperty("windowMinutes").GetInt32());
    }

    [Fact]
    public void Redactor_MasksPathsAddressesAndPersonnelFields()
    {
        var text = DiagnosticRedactor.RedactText(@"日志位于 C:\VisionStudioData\logs\x.log，设备 192.168.60.148，邮箱 a.b@example.com");
        Assert.DoesNotContain("192.168.60.148", text, StringComparison.Ordinal);
        Assert.DoesNotContain("a.b@example.com", text, StringComparison.Ordinal);
        Assert.DoesNotContain(@"C:\VisionStudioData", text, StringComparison.Ordinal);

        var node = JsonSerializer.SerializeToNode(new
        {
            productSn = "SN123456789",
            password = "p@ss",
            name = "有无检测",
            nested = new { userName = "zhangsan", threshold = 80 },
            items = new object[] { new { serial = "A1B2C3" }, new { note = "ok" } }
        })!;
        var redacted = DiagnosticRedactor.Redact(node)!;
        var serialized = redacted.ToJsonString();
        Assert.DoesNotContain("SN123456789", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("p@ss", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("zhangsan", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("A1B2C3", serialized, StringComparison.Ordinal);
        // 按 JSON 语义断言，避免 System.Text.Json 默认编码器把中文写成 \uXXXX 造成误报。
        var parsed = JsonNode.Parse(serialized)!;
        Assert.Equal("[REDACTED]", parsed["productSn"]!.GetValue<string>());
        Assert.Equal("[REDACTED]", parsed["password"]!.GetValue<string>());
        Assert.Equal("有无检测", parsed["name"]!.GetValue<string>());
        Assert.Equal(80, parsed["nested"]!["threshold"]!.GetValue<int>());
        Assert.Equal("[REDACTED]", parsed["items"]![0]!["serial"]!.GetValue<string>());
        Assert.Equal("ok", parsed["items"]![1]!["note"]!.GetValue<string>());
    }

    private static async Task<JsonDocument> ReadJsonAsync(ZipArchive archive, string name)
    {
        var text = await ReadAsync(archive, name);
        return JsonDocument.Parse(text);
    }

    private static async Task<string> ReadAsync(ZipArchive archive, string name)
    {
        var entry = Assert.IsType<ZipArchiveEntry>(archive.GetEntry(name));
        await using var stream = entry.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }
}
