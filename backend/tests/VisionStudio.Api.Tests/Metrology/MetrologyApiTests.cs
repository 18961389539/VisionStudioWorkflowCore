using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using VisionStudio.Api.Metrology;

namespace VisionStudio.Api.Tests;

/// <summary>
/// 计量中心端到端：真实 HTTP → SQLite → 统计 → HTML 报告 / Excel 导出。
/// 同时验证"真实重新采集缺少 captureId"不会被当成有效验收记录。
/// </summary>
public sealed class MetrologyApiTests : IClassFixture<VisionStudioApiFactory>
{
    private readonly HttpClient _client;

    public MetrologyApiTests(VisionStudioApiFactory factory) => _client = factory.CreateClient();

    [Fact]
    public async Task Study_CreateReadReportAndExcel_EndToEnd()
    {
        var payload = new
        {
            name = "API 孔径验收",
            studyType = "Repeatability",
            acquisitionMode = "LiveReacquire",
            samples = Enumerable.Range(0, 10).Select(index => new
            {
                index,
                value = 20.000 + (index % 3 - 1) * 0.001,
                captureId = $"cap-{index:D3}",
                imageHash = $"hash-{index:D3}"
            }).ToArray(),
            referenceValue = 20.0,
            tolerance = 0.05,
            accuracyRequirement = 0.02,
            equipment = new
            {
                stationId = "ST-01",
                cameraId = "cam-1",
                cameraModel = "Basler acA2440",
                lensModel = "f=16mm",
                calibrationId = "cal-1",
                calibrationVersion = 2,
                calibrationStatus = "Valid",
                jobId = "job-1",
                recipeVersion = 3,
                algorithmVersion = "1.0.0"
            }
        };

        var createdResponse = await _client.PostAsJsonAsync("/api/metrology/studies", payload);
        Assert.Equal(HttpStatusCode.Created, createdResponse.StatusCode);
        var created = await createdResponse.Content.ReadFromJsonAsync<JsonElement>();
        var id = created.GetProperty("id").GetString();
        Assert.False(string.IsNullOrWhiteSpace(id));
        Assert.Equal("Pass", created.GetProperty("qualityGrade").GetString());
        Assert.Equal("Assessed", created.GetProperty("accuracyClaim").GetString());

        var detail = await _client.GetFromJsonAsync<JsonElement>($"/api/metrology/studies/{id}");
        Assert.Equal(10, detail.GetProperty("sampleCount").GetInt32());
        Assert.Equal("Basler acA2440", detail.GetProperty("equipment").GetProperty("cameraModel").GetString());

        var list = await _client.GetFromJsonAsync<JsonElement>("/api/metrology/studies");
        Assert.Contains(list.EnumerateArray(), item => item.GetProperty("id").GetString() == id);

        var html = await _client.GetStringAsync($"/api/metrology/studies/{id}/report.html");
        Assert.Contains("Basler acA2440", html);
        Assert.Contains("Assessed", html);
        Assert.Contains("精度", html);

        var xlsx = await _client.GetAsync($"/api/metrology/studies/{id}/export.xlsx");
        Assert.Equal(HttpStatusCode.OK, xlsx.StatusCode);
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            xlsx.Content.Headers.ContentType?.MediaType);
        Assert.True((await xlsx.Content.ReadAsByteArrayAsync()).Length > 1000);
    }

    [Fact]
    public async Task PdfExport_ProducesRealPdf_WhenChromiumBrowserIsAvailable()
    {
        // CI/无桌面 Linux 可能没有 Edge/Chrome；此时端点会明确返回 501，不能生成假 PDF。
        if (MetrologyPdfExporter.FindBrowser() is null) return;

        var payload = new
        {
            name = "PDF 导出验收",
            studyType = "Repeatability",
            acquisitionMode = "LiveReacquire",
            samples = Enumerable.Range(0, 5).Select(index => new
            {
                index, value = 10.0 + index * 0.001, captureId = $"pdf-cap-{index}"
            }).ToArray(),
            referenceValue = 10.0,
            tolerance = 0.05,
            accuracyRequirement = 0.02
        };
        var createdResponse = await _client.PostAsJsonAsync("/api/metrology/studies", payload);
        var created = await createdResponse.Content.ReadFromJsonAsync<JsonElement>();
        var id = created.GetProperty("id").GetString();

        var pdf = await _client.GetAsync($"/api/metrology/studies/{id}/report.pdf");
        Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
        var bytes = await pdf.Content.ReadAsByteArrayAsync();
        Assert.True(bytes.Length > 1000);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
    }

    [Fact]
    public async Task LiveReacquireWithoutCaptureId_IsRecordedAsInvalidNotPass()
    {
        var payload = new
        {
            name = "缺少采集证据的试验",
            studyType = "Repeatability",
            acquisitionMode = "LiveReacquire",
            samples = new[]
            {
                new { index = 0, value = 10.001 },
                new { index = 1, value = 10.002 },
            }
        };

        var response = await _client.PostAsJsonAsync("/api/metrology/studies", payload);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Invalid", created.GetProperty("status").GetString());
        Assert.Equal("Invalid", created.GetProperty("qualityGrade").GetString());
        Assert.Equal("acquisitionEvidenceMissing", created.GetProperty("reasonCode").GetString());
    }
}