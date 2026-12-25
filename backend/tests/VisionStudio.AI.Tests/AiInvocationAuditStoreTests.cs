using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;

namespace VisionStudio.AI.Tests;

public sealed class AiInvocationAuditStoreTests
{
    [Fact]
    public async Task RecordAndQuery_PersistsPromptsModelVersionToolCallsAndFinalResult()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"vs-ai-audit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new AiInvocationAuditStore(Path.Combine(tempDir, "traces.json"));
            var trace = new AiInvocationTrace(
                TraceId: "ai-trace-001",
                Purpose: "create-modification-plan",
                PlanId: "ai-plan-001",
                SuggestionId: "ai-sug-001",
                Actor: "engineer1",
                Role: "VisionEngineer",
                SystemPrompt: "你是工业视觉安全助手",
                UserPrompt: "把 minContrast 调整为 20",
                ProviderId: "local-rules",
                ModelVersion: "rules-v1",
                IsLocalProvider: true,
                ToolCalls:
                [
                    new AiToolCallRecord("AiImpactAnalyzer.Analyze", "changes=1", "Success", 5, "impact=1 node")
                ],
                FinalStatus: "Planned",
                FinalResultSummary: "已生成修改计划",
                ApprovalId: null,
                PreExecutionVersionId: null,
                RegressionStatus: null,
                CreatedAt: DateTimeOffset.UtcNow,
                CompletedAt: DateTimeOffset.UtcNow);

            await store.RecordAsync(trace);
            var loaded = await store.GetAsync("ai-trace-001");
            Assert.NotNull(loaded);
            Assert.Equal("rules-v1", loaded!.ModelVersion);
            Assert.Equal("把 minContrast 调整为 20", loaded.UserPrompt);
            Assert.Single(loaded.ToolCalls);
            Assert.Equal("Planned", loaded.FinalStatus);

            var list = await store.ListAsync();
            Assert.Single(list);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
