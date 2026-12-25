using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using OpenCvSharp;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Abstractions;
using VisionStudio.Api.AI;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Tests.AI;

public sealed class TemplateOcrAiTests
{
    private static async Task<(
        TemplateOcrAiService Service,
        TemplateAssetStore Templates,
        ShapeModelAssetStore Shapes,
        WorkflowStore Workflows,
        AiInvocationAuditStore AuditStore,
        TempWebHostEnvironment Env)> CreateSutAsync(bool withGc = false)
    {
        var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        await db.EnsureInitializedAsync();
        var assets = new AssetStore(db);
        var templates = new TemplateAssetStore(assets);
        var shapes = new ShapeModelAssetStore(assets);
        var workflows = new WorkflowStore(env);
        var providers = new AiProviderRegistry(new AiProviderOptions { Enabled = true });
        var auditPath = Path.Combine(env.ContentRootPath, "ai-template-ocr-audit.json");
        var auditStore = new AiInvocationAuditStore(auditPath);
        var gc = withGc ? new ShapeModelAssetGc(db, workflows) : null;
        var service = new TemplateOcrAiService(templates, shapes, providers, auditStore, gc);
        return (service, templates, shapes, workflows, auditStore, env);
    }

    private static ClaimsPrincipal CreateEngineerPrincipal(string name = "ocr-engineer") =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, name),
                new Claim(ClaimTypes.Role, "Engineer")
            ],
            "TestAuth"));

    private static string CreatePngBase64(int width, int height, byte intensity)
    {
        using var mat = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(mat, new Rect(1, 1, Math.Max(1, width - 2), Math.Max(1, height - 2)), Scalar.All(intensity));
        Cv2.ImEncode(".png", mat, out var bytes);
        return Convert.ToBase64String(bytes);
    }

    [Fact]
    public async Task SuggestOcrRules_FixedLengthLotCodes_DerivesMaskRegexCharsetAndWritesAudit()
    {
        var (service, _, _, _, auditStore, env) = await CreateSutAsync();
        try
        {
            var samples = new[] { "LOT2026-001", "LOT2026-002", "LOT2026-099" };
            var result = await service.SuggestOcrRulesAsync(
                new OcrRuleSuggestRequest(samples, TemplateName: "lot-code", UseAiNarrative: false),
                CreateEngineerPrincipal("alice"));

            Assert.Equal("Alphanumeric", result.SuggestedCharset);
            Assert.Equal("AAA9999-999", result.SuggestedPositionalPattern);
            Assert.Equal(@"^[A-Z]{3}\d{4}-\d{3}$", result.SuggestedRegex);
            Assert.InRange(result.SuggestedMinCharConfidence, 0.5, 0.95);
            Assert.Equal(1.0, result.SampleMatchRate);
            Assert.Contains("AAA9999-999", result.Explanation);

            foreach (var sample in samples)
                Assert.Matches(new Regex(result.SuggestedRegex, RegexOptions.CultureInvariant), sample);

            var trace = await auditStore.GetAsync(result.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("ocr-rule-suggest", trace.Purpose);
            Assert.Equal("alice", trace.Actor);
            Assert.Equal("Completed", trace.FinalStatus);
            Assert.Equal(2, trace.ToolCalls.Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            env.Dispose();
        }
    }

    [Fact]
    public async Task SuggestOcrRules_DigitsAndUpperAlphaAndVariableLength_AllBacktestToFullMatchRate()
    {
        var (service, _, _, _, _, env) = await CreateSutAsync();
        try
        {
            var digitsResult = await service.SuggestOcrRulesAsync(
                new OcrRuleSuggestRequest(["202601", "202602"]),
                CreateEngineerPrincipal());
            Assert.Equal("Digits", digitsResult.SuggestedCharset);
            Assert.Equal("999999", digitsResult.SuggestedPositionalPattern);
            Assert.Equal(1.0, digitsResult.SampleMatchRate);

            var upperResult = await service.SuggestOcrRulesAsync(
                new OcrRuleSuggestRequest(["ABCD", "WXYZ"]),
                CreateEngineerPrincipal());
            Assert.Equal("UpperAlpha", upperResult.SuggestedCharset);
            Assert.Equal("AAAA", upperResult.SuggestedPositionalPattern);
            Assert.Equal(1.0, upperResult.SampleMatchRate);

            var variableResult = await service.SuggestOcrRulesAsync(
                new OcrRuleSuggestRequest(["SN-01", "SN-0023"]),
                CreateEngineerPrincipal());
            Assert.Equal("Alphanumeric", variableResult.SuggestedCharset);
            Assert.Null(variableResult.SuggestedPositionalPattern);
            Assert.Equal(1.0, variableResult.SampleMatchRate);
            Assert.Matches(variableResult.SuggestedRegex, "SN-01");
            Assert.Matches(variableResult.SuggestedRegex, "SN-0023");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            env.Dispose();
        }
    }

    [Fact]
    public async Task SuggestOcrRules_EmptySamples_ThrowsValidationException()
    {
        var (service, _, _, _, _, env) = await CreateSutAsync();
        try
        {
            await Assert.ThrowsAsync<ApiValidationException>(() =>
                service.SuggestOcrRulesAsync(new OcrRuleSuggestRequest(["   ", ""])));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            env.Dispose();
        }
    }

    [Fact]
    public async Task ExplainAssetGc_TemplateAssets_PreviewsReclaimableWithoutDeletingAndWritesAudit()
    {
        var (service, templates, _, _, auditStore, env) = await CreateSutAsync();
        try
        {
            await templates.CreateAsync(new CreateTemplateAssetRequest(
                "tpl-1", "Template 1", null, CreatePngBase64(24, 24, 100), 0, 0), CancellationToken.None);
            await templates.AppendVersionAsync("tpl-1", new AppendTemplateAssetVersionRequest(
                CreatePngBase64(24, 24, 150), 0, 0), CancellationToken.None);
            await templates.AppendVersionAsync("tpl-1", new AppendTemplateAssetVersionRequest(
                CreatePngBase64(24, 24, 200), 0, 0), CancellationToken.None);

            await templates.CreateAsync(new CreateTemplateAssetRequest(
                "tpl-2", "Template 2", null, CreatePngBase64(16, 16, 80), 0, 0), CancellationToken.None);

            var result = await service.ExplainAssetGcAsync(
                new TemplateGcExplainRequest("Template", RetainLatestVersions: 1, UseAiNarrative: false),
                CreateEngineerPrincipal("bob"));

            Assert.Equal(2, result.TotalAssets);
            Assert.Equal(2, result.ProtectedCount);
            Assert.Equal(2, result.ReclaimableCount);
            Assert.True(result.ReclaimableBytes > 0);
            Assert.Contains(result.RiskLevel, new[] { "Low", "Medium", "High" });
            Assert.NotEmpty(result.Recommendations);
            Assert.Contains("只读", result.Summary);

            // 只读评估绝不删除任何版本
            var tpl1 = await templates.GetAsync("tpl-1", CancellationToken.None);
            Assert.NotNull(tpl1);
            Assert.Equal(3, tpl1.Versions.Count);

            var trace = await auditStore.GetAsync(result.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("asset-gc-explain", trace.Purpose);
            Assert.Equal("bob", trace.Actor);
            Assert.Equal("Completed", trace.FinalStatus);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            env.Dispose();
        }
    }

    [Fact]
    public async Task ExplainAssetGc_ModelAssetsWithLiveWorkflowReference_ProtectsReferencedVersion()
    {
        var (service, _, shapes, workflows, auditStore, env) = await CreateSutAsync(withGc: true);
        try
        {
            var v1Bytes = Convert.ToBase64String(Enumerable.Range(0, 64).Select(i => (byte)i).ToArray());
            var v2Bytes = Convert.ToBase64String(Enumerable.Range(0, 64).Select(i => (byte)(i + 10)).ToArray());
            var v3Bytes = Convert.ToBase64String(Enumerable.Range(0, 64).Select(i => (byte)(i + 20)).ToArray());

            await shapes.CreateAsync(new CreateShapeModelAssetRequest("shape-1", "Shape 1", null, v1Bytes, "cfg1"), CancellationToken.None);
            await shapes.AppendVersionAsync("shape-1", new AppendShapeModelVersionRequest(v2Bytes, "cfg2"), CancellationToken.None);
            await shapes.AppendVersionAsync("shape-1", new AppendShapeModelVersionRequest(v3Bytes, "cfg3"), CancellationToken.None);

            // 活工作流引用 v1，应受保护；仅 v2 可回收
            var workflow = new WorkflowDefinition(
                "wf-shape",
                "wf-shape",
                [new NodeDefinition("n1", "match.shape", null, null, new Dictionary<string, JsonElement>
                {
                    ["modelAssetId"] = JsonSerializer.SerializeToElement("shape-1"),
                    ["modelAssetVersion"] = JsonSerializer.SerializeToElement(1)
                })],
                []);
            await workflows.SaveAsync("wf-shape", workflow, CancellationToken.None);

            var result = await service.ExplainAssetGcAsync(
                new TemplateGcExplainRequest("Model", RetainLatestVersions: 1, UseAiNarrative: false),
                CreateEngineerPrincipal("carol"));

            Assert.Equal(1, result.TotalAssets);
            Assert.Equal(2, result.ProtectedCount); // v3 (latest) + v1 (referenced)
            Assert.Equal(1, result.ReclaimableCount); // v2 only
            Assert.Equal(64, result.ReclaimableBytes);

            // 验证 v1/v2/v3 均未被删除
            Assert.NotNull(await shapes.GetVersionAsync("shape-1", 1, CancellationToken.None));
            Assert.NotNull(await shapes.GetVersionAsync("shape-1", 2, CancellationToken.None));
            Assert.NotNull(await shapes.GetVersionAsync("shape-1", 3, CancellationToken.None));

            var trace = await auditStore.GetAsync(result.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("asset-gc-explain", trace.Purpose);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            env.Dispose();
        }
    }

    [Fact]
    public async Task ExplainAssetGc_InvalidKind_ThrowsValidationException()
    {
        var (service, _, _, _, _, env) = await CreateSutAsync();
        try
        {
            await Assert.ThrowsAsync<ApiValidationException>(() =>
                service.ExplainAssetGcAsync(new TemplateGcExplainRequest("Onnx")));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            env.Dispose();
        }
    }
}
