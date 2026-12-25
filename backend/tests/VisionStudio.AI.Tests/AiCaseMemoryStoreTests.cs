using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;

namespace VisionStudio.AI.Tests;

public sealed class AiCaseMemoryStoreTests
{
    [Fact]
    public async Task RecordAndSearch_FindsRelevantCasesByChineseQueryAndNodeType()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"vs-ai-cases-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new AiCaseMemoryStore(Path.Combine(tempDir, "cases.json"));
            await store.RecordAsync(new AiCaseMemoryEntry(
                CaseId: "case-1",
                Title: "降低圆拟合漏检率：下调最小对比度",
                SymptomSummary: "反光导致边缘对比度不足，有效卡尺数偏低",
                NodeTypes: ["measure.caliperCircle"],
                WorkflowId: "wf-1",
                PlanId: "plan-1",
                Changes:
                [
                    new AiStructuredParameterChange(
                        "chg-1", "circle-1", "measure.caliperCircle", "圆拟合",
                        "minContrast",
                        JsonSerializer.SerializeToElement(15),
                        JsonSerializer.SerializeToElement(8),
                        "Modify", "High", "JudgmentThreshold", "提高弱边缘检出", [])
                ],
                RegressionAccuracy: 0.98,
                Tags: ["minContrast", "caliper"],
                ResolutionSummary: "回归测试通过，准确率 98.0%",
                CreatedBy: "engineer1",
                CreatedAt: DateTimeOffset.UtcNow));

            await store.RecordAsync(new AiCaseMemoryEntry(
                CaseId: "case-2",
                Title: "OCR 识别框位置偏移",
                SymptomSummary: "模板匹配定位误差导致字符裁切不全",
                NodeTypes: ["ocr.ppocr"],
                WorkflowId: "wf-2",
                PlanId: "plan-2",
                Changes: [],
                RegressionAccuracy: 0.95,
                Tags: ["ocr"],
                ResolutionSummary: "调整 ROI 边距后通过",
                CreatedBy: "engineer1",
                CreatedAt: DateTimeOffset.UtcNow));

            var matches = await store.SearchAsync("圆拟合 对比度 漏检", ["measure.caliperCircle"], take: 5);
            Assert.NotEmpty(matches);
            Assert.Equal("case-1", matches[0].Case.CaseId);
            Assert.True(matches[0].SimilarityScore > 0.4);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
