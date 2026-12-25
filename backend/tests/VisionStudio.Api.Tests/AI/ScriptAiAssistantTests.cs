using System.Security.Claims;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Api.AI;

namespace VisionStudio.Api.Tests.AI;

public sealed class ScriptAiAssistantTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AiInvocationAuditStore _auditStore;
    private readonly ScriptAiAssistantService _service;

    public ScriptAiAssistantTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"vs-script-ai-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _auditStore = new AiInvocationAuditStore(Path.Combine(_tempDir, "ai-audit.json"));
        var registry = new AiProviderRegistry(new AiProviderOptions
        {
            Enabled = true,
            OpenAiCompatible = new OpenAiCompatibleOptions { Enabled = false }
        });
        _service = new ScriptAiAssistantService(registry, _auditStore);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // ignore cleanup errors in tests
        }
    }

    private static ClaimsPrincipal CreateEngineerPrincipal() =>
        new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, "engineer-alice"),
            new Claim(ClaimTypes.Role, "Engineer")
        ], "TestAuth"));

    [Fact]
    public async Task GenerateAsync_OfflineWithPorts_GeneratesValidCSharpScriptAndAudits()
    {
        var result = await _service.GenerateAsync(new ScriptAiGenerateRequest(
            Requirement: "计算孔径偏差并判断是否合格",
            Ports: ["diameter", "tolerance", "partName", "isEnabled"],
            IncludeImageInput: false,
            UseAiModel: true), CreateEngineerPrincipal());

        Assert.True(result.Validation.Valid, string.Join(" | ", result.Validation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.False(result.AiUsed);
        Assert.Equal("local-script-rules", result.ProviderId);
        Assert.Contains("Input.Has(\"diameter\")", result.Source);
        Assert.Contains("Input.Text(\"partName\")", result.Source);
        Assert.Contains("Input.Boolean(\"isEnabled\")", result.Source);
        Assert.Contains("Output.Result", result.Source);
        Assert.Equal(4, result.PortsUsed.Count);

        var traces = await _auditStore.ListAsync();
        var trace = Assert.Single(traces);
        Assert.Equal(result.AuditTraceId, trace.TraceId);
        Assert.Equal("script-generate", trace.Purpose);
        Assert.Equal("engineer-alice", trace.Actor);
        Assert.Equal("Generated", trace.FinalStatus);
        Assert.NotEmpty(trace.ToolCalls);
    }

    [Fact]
    public async Task GenerateAsync_WithImageInput_IncludesNullGuardAndUsingMat()
    {
        var result = await _service.GenerateAsync(new ScriptAiGenerateRequest(
            Requirement: "对输入图像做灰度统计并输出均值",
            Ports: ["minMean"],
            IncludeImageInput: true,
            UseAiModel: false));

        Assert.True(result.Validation.Valid, string.Join(" | ", result.Validation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.Contains("Image is null", result.Source);
        Assert.Contains("using (var gray = new Mat())", result.Source);
        Assert.Contains("Output.Image = gray;", result.Source);
    }

    [Fact]
    public async Task FixAsync_RepairsCommonPortAndCompileErrorsAndRecordsAudit()
    {
        const string brokenSource = """
            #r "System.IO.dll"
            var width = Inputs.Number("Width");
            var temp = new Mat();
            Console.WriteLine(width)
            Outputs.Number = width;
            """;

        var result = await _service.FixAsync(new ScriptAiFixRequest(
            Source: brokenSource,
            Ports: ["width"],
            UseAiModel: false), CreateEngineerPrincipal());

        Assert.False(result.BeforeValidation.Valid);
        Assert.True(result.AfterValidation.Valid, string.Join(" | ", result.AfterValidation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.DoesNotContain("#r", result.FixedSource);
        Assert.Contains("Input.Number(\"width\")", result.FixedSource);
        Assert.Contains("var temp = Track(new Mat());", result.FixedSource);
        Assert.Contains("Log($\"{width}\");", result.FixedSource);
        Assert.Contains("Output.Number = width;", result.FixedSource);
        Assert.NotEmpty(result.Changes);
        Assert.Contains("修复", result.DiffSummary);

        var traces = await _auditStore.ListAsync();
        var trace = Assert.Single(traces);
        Assert.Equal(result.AuditTraceId, trace.TraceId);
        Assert.Equal("script-fix", trace.Purpose);
        Assert.Equal("Fixed", trace.FinalStatus);
    }

    [Fact]
    public async Task FixAsync_AddsOutputWhenMissingSc003()
    {
        const string sourceWithoutOutput = """
            var x = Input.Has("a") ? Input.Number("a") : 1.0;
            Log($"x={x}");
            """;

        var result = await _service.FixAsync(new ScriptAiFixRequest(sourceWithoutOutput, UseAiModel: false));

        Assert.Contains(result.BeforeValidation.Diagnostics, d => d.Code == "SC003");
        Assert.True(result.AfterValidation.Valid);
        Assert.DoesNotContain(result.AfterValidation.Diagnostics, d => d.Code == "SC003");
        Assert.Contains("Output.", result.FixedSource);
    }

    [Fact]
    public async Task ReviewAsync_SafeScript_ReturnsLowRiskAndRecommendsApproval()
    {
        const string safeSource = """
            if (Image is null || Image.Empty())
            {
                Fail("E_IMAGE", "Missing image");
            }
            var threshold = Input.Has("threshold") ? Input.Number("threshold") : 128.0;
            using (var gray = new Mat())
            {
                Cv2.CvtColor(Image, gray, ColorConversionCodes.BGR2GRAY);
            }
            Output.Number = threshold;
            Output.Result = threshold;
            """;

        var review = await _service.ReviewAsync(new ScriptAiReviewRequest(safeSource), CreateEngineerPrincipal());

        Assert.Equal("Low", review.RiskLevel);
        Assert.True(review.RecommendApproval);
        Assert.Empty(review.Findings);
        Assert.True(review.Validation.Valid);

        var traces = await _auditStore.ListAsync();
        var trace = Assert.Single(traces);
        Assert.Equal("script-security-review", trace.Purpose);
        Assert.Equal("Reviewed:Low", trace.FinalStatus);
    }

    [Theory]
    [InlineData("while (true) { Output.Boolean = true; }", "InfiniteLoop")]
    [InlineData("System.Threading.Thread.Sleep(100); Output.Boolean = true;", "BlockingCycleTime")]
    [InlineData("var txt = System.IO.File.ReadAllText(\"a.txt\"); Output.Text = txt;", "DangerousApi")]
    [InlineData("System.Diagnostics.Process.Start(\"cmd.exe\"); Output.Boolean = true;", "DangerousApi")]
    [InlineData("var t = System.Reflection.Assembly.GetExecutingAssembly(); Output.Result = t;", "DangerousApi")]
    public async Task ReviewAsync_HighRiskPatterns_DetectedAndBlockApproval(string riskySource, string expectedCategory)
    {
        var review = await _service.ReviewAsync(new ScriptAiReviewRequest(riskySource));

        Assert.Equal("High", review.RiskLevel);
        Assert.False(review.RecommendApproval);
        Assert.Contains(review.Findings, f => f.Severity == "High" && f.Category == expectedCategory);
    }

    [Fact]
    public async Task ReviewAsync_MissingNullChecks_DetectedAsMediumRisk()
    {
        const string uncheckedSource = """
            var val = Input.Number("diameter");
            using var dst = new Mat();
            Cv2.CvtColor(Image, dst, ColorConversionCodes.BGR2GRAY);
            Output.Number = val;
            """;

        var review = await _service.ReviewAsync(new ScriptAiReviewRequest(uncheckedSource));

        Assert.Equal("Medium", review.RiskLevel);
        Assert.Contains(review.Findings, f => f.RuleId == "SEC-NULL-IMAGE" && f.Category == "NullCheckMissing");
        Assert.Contains(review.Findings, f => f.RuleId == "SEC-NULL-PORT" && f.Category == "NullCheckMissing");
    }
}
