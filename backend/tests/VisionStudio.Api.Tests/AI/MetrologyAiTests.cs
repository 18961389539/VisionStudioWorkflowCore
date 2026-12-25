using System.Security.Claims;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Api.AI;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Metrology;

namespace VisionStudio.Api.Tests.AI;

public sealed class MetrologyAiTests
{
    private static async Task<(MetrologyStudyService StudyService, MetrologyAiService AiService, AiInvocationAuditStore AuditStore)> CreateSutAsync(
        TempWebHostEnvironment env)
    {
        var db = new SqliteMetadataDatabase(env);
        await db.EnsureInitializedAsync();
        var studyService = new MetrologyStudyService(new MetrologyStudyStore(db));
        var providers = new AiProviderRegistry(new AiProviderOptions { Enabled = false });
        var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "metrology-ai-audit.json"));
        var aiService = new MetrologyAiService(studyService, providers, auditStore);
        return (studyService, aiService, auditStore);
    }

    private static ClaimsPrincipal CreateUser(string name = "metrology-engineer") =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, name),
                new Claim(ClaimTypes.Role, "Engineer")
            ],
            "TestAuth"));

    [Fact]
    public async Task ExplainStudyAsync_PassingGageRr_ReturnsPassAndRecordsAudit()
    {
        using var env = new TempWebHostEnvironment();
        var (studyService, aiService, auditStore) = await CreateSutAsync(env);

        // 5 个零件跨度大（10~50），2 名评价人 × 3 次重复，重复性与评价人差异极小 -> %GRR < 10%，ndc >= 5
        var samples = new List<MetrologySample>();
        var index = 0;
        foreach (var part in new[] { ("P1", 10d), ("P2", 20d), ("P3", 30d), ("P4", 40d), ("P5", 50d) })
        foreach (var appraiser in new[] { "A", "B" })
        for (var trial = 1; trial <= 3; trial++)
        {
            var offset = appraiser == "A" ? 0d : 0.002d;
            var noise = (trial - 2) * 0.003d;
            var sampleIndex = index++;
            samples.Add(new MetrologySample(
                Index: sampleIndex,
                Value: part.Item2 + offset + noise,
                Appraiser: appraiser,
                Part: part.Item1,
                Trial: trial,
                CaptureId: $"pass-cap-{sampleIndex}",
                ImageHash: $"pass-hash-{sampleIndex}"));
        }

        var study = await studyService.CreateAsync(
            new MetrologyStudyRequest(
                Name: "量测系统 GR&R 验收合格样本",
                StudyType: MetrologyStudyType.GageRr,
                AcquisitionMode: MetrologyAcquisitionMode.LiveReacquire,
                Samples: samples,
                Tolerance: 1.0),
            createdBy: "qa-lead");

        var response = await aiService.ExplainStudyAsync(
            study.Id,
            new MetrologyAiExplainRequest(Audience: "Customer", UseAiNarrative: false),
            CreateUser("customer-qa"));

        Assert.Equal(study.Id, response.StudyId);
        Assert.Equal("Pass", response.Verdict);
        Assert.Equal("Pass", response.GrrVerdict);
        Assert.Equal("Pass", response.NdcVerdict);
        Assert.NotNull(response.PercentGrr);
        Assert.True(response.PercentGrr < 10.0, $"PercentGrr={response.PercentGrr}");
        Assert.NotNull(response.DistinctCategories);
        Assert.True(response.DistinctCategories >= 5.0, $"ndc={response.DistinctCategories}");
        Assert.Empty(response.Issues);
        Assert.Contains("合格", response.ExecutiveSummary);
        Assert.False(response.AiUsed);
        Assert.Equal("local-rules", response.ProviderId);

        var trace = await auditStore.GetAsync(response.AuditTraceId);
        Assert.NotNull(trace);
        Assert.Equal("metrology-msa-explain", trace.Purpose);
        Assert.Equal("customer-qa", trace.Actor);
        Assert.Equal("Completed", trace.FinalStatus);
        Assert.Equal(2, trace.ToolCalls.Count);
    }

    [Fact]
    public async Task ExplainStudyAsync_GrrExceededEvDominant_IdentifiesRepeatabilityAndRecordsAudit()
    {
        using var env = new TempWebHostEnvironment();
        var (studyService, aiService, auditStore) = await CreateSutAsync(env);

        // 工件间差异较小，同一评价人内重复波动大（±0.8），评价人间均值偏移小（0.02） -> %GRR > 30% 且 EV 主导
        var samples = new List<MetrologySample>();
        var index = 0;
        foreach (var part in new[] { ("P1", 10.0), ("P2", 10.4), ("P3", 10.8) })
        foreach (var appraiser in new[] { "A", "B" })
        for (var trial = 1; trial <= 3; trial++)
        {
            var appraiserOffset = appraiser == "A" ? 0.0 : 0.02;
            var repeatNoise = (trial - 2) * 0.8;
            var sampleIndex = index++;
            samples.Add(new MetrologySample(
                Index: sampleIndex,
                Value: part.Item2 + appraiserOffset + repeatNoise,
                Appraiser: appraiser,
                Part: part.Item1,
                Trial: trial,
                CaptureId: $"ev-cap-{sampleIndex}",
                ImageHash: $"ev-hash-{sampleIndex}"));
        }

        var study = await studyService.CreateAsync(
            new MetrologyStudyRequest(
                Name: "EV 主导 GR&R 超标试验",
                StudyType: MetrologyStudyType.GageRr,
                AcquisitionMode: MetrologyAcquisitionMode.LiveReacquire,
                Samples: samples,
                Tolerance: 1.0),
            createdBy: "eng-ev");

        var response = await aiService.ExplainStudyAsync(
            study.Id,
            new MetrologyAiExplainRequest(Audience: "Engineering", UseAiNarrative: false),
            CreateUser("eng-ev"));

        Assert.Equal("Fail", response.Verdict);
        Assert.Equal("Fail", response.GrrVerdict);
        Assert.Equal("EV", response.DominantVariationSource);
        Assert.NotNull(response.PercentGrr);
        Assert.True(response.PercentGrr > 30.0, $"PercentGrr={response.PercentGrr}");
        Assert.Contains(response.Issues, i => i.Code == "GRR_EXCEEDED" && i.Detail.Contains("重复性"));
        Assert.Contains(response.RecommendedActions, a => a.Contains("重复性(EV)"));

        var trace = await auditStore.GetAsync(response.AuditTraceId);
        Assert.NotNull(trace);
        Assert.Equal("eng-ev", trace.Actor);
        Assert.Equal("Completed", trace.FinalStatus);
    }

    [Fact]
    public async Task ExplainStudyAsync_GrrExceededAvDominant_IdentifiesReproducibilityAndRecordsAudit()
    {
        using var env = new TempWebHostEnvironment();
        var (studyService, aiService, auditStore) = await CreateSutAsync(env);

        // 评价人间系统偏移大（A vs B 差 1.5），同评价人内重复性极好（±0.005） -> %GRR > 30% 且 AV 主导
        var samples = new List<MetrologySample>();
        var index = 0;
        foreach (var part in new[] { ("P1", 10.0), ("P2", 10.3), ("P3", 10.6) })
        foreach (var appraiser in new[] { "A", "B" })
        for (var trial = 1; trial <= 3; trial++)
        {
            var appraiserOffset = appraiser == "A" ? 0.0 : 1.5;
            var repeatNoise = (trial - 2) * 0.005;
            var sampleIndex = index++;
            samples.Add(new MetrologySample(
                Index: sampleIndex,
                Value: part.Item2 + appraiserOffset + repeatNoise,
                Appraiser: appraiser,
                Part: part.Item1,
                Trial: trial,
                CaptureId: $"av-cap-{sampleIndex}",
                ImageHash: $"av-hash-{sampleIndex}"));
        }

        var study = await studyService.CreateAsync(
            new MetrologyStudyRequest(
                Name: "AV 主导 GR&R 超标试验",
                StudyType: MetrologyStudyType.GageRr,
                AcquisitionMode: MetrologyAcquisitionMode.LiveReacquire,
                Samples: samples,
                Tolerance: 1.0),
            createdBy: "eng-av");

        var response = await aiService.ExplainStudyAsync(
            study.Id,
            new MetrologyAiExplainRequest(Audience: "Engineering", UseAiNarrative: false),
            CreateUser("eng-av"));

        Assert.Equal("Fail", response.Verdict);
        Assert.Equal("Fail", response.GrrVerdict);
        Assert.Equal("AV", response.DominantVariationSource);
        Assert.NotNull(response.PercentGrr);
        Assert.True(response.PercentGrr > 30.0, $"PercentGrr={response.PercentGrr}");
        Assert.Contains(response.Issues, i => i.Code == "GRR_EXCEEDED" && i.Detail.Contains("再现性"));
        Assert.Contains(response.RecommendedActions, a => a.Contains("再现性(AV)"));

        var trace = await auditStore.GetAsync(response.AuditTraceId);
        Assert.NotNull(trace);
        Assert.Equal("eng-av", trace.Actor);
    }

    [Fact]
    public async Task ExplainStudyAsync_LowCpkAndBias_FlagsProcessCapabilityAndBiasIssues()
    {
        using var env = new TempWebHostEnvironment();
        var (studyService, aiService, _) = await CreateSutAsync(env);

        // 参考值 10.0，公差 0.2（[9.9, 10.1]），样本整体偏高至 ~10.08 且波动较大 -> 偏倚高且 Cpk < 1.0
        var samples = Enumerable.Range(0, 20)
            .Select(i => new MetrologySample(
                Index: i,
                Value: 10.08 + (i % 4 - 1.5) * 0.025,
                CaptureId: $"cpk-cap-{i}",
                ImageHash: $"cpk-hash-{i}"))
            .ToArray();

        var study = await studyService.CreateAsync(
            new MetrologyStudyRequest(
                Name: "过程能力 Cpk 偏低试验",
                StudyType: MetrologyStudyType.ProcessCapability,
                AcquisitionMode: MetrologyAcquisitionMode.LiveReacquire,
                Samples: samples,
                ReferenceValue: 10.0,
                LowerLimit: 9.9,
                UpperLimit: 10.1,
                Tolerance: 0.2),
            createdBy: "qa-cpk");

        var response = await aiService.ExplainStudyAsync(study.Id, null, CreateUser("qa-cpk"));

        Assert.Equal("Fail", response.Verdict);
        Assert.NotNull(response.Cpk);
        Assert.True(response.Cpk < 1.0, $"Cpk={response.Cpk}");
        Assert.Contains(response.Issues, i => i.Code == "CPK_CRITICAL");
        Assert.Contains(response.Issues, i => i.Code == "BIAS_OUT_OF_TOLERANCE");
    }

    [Fact]
    public async Task ExplainStudyAsync_MissingStudy_ThrowsApiNotFoundException()
    {
        using var env = new TempWebHostEnvironment();
        var (_, aiService, _) = await CreateSutAsync(env);

        await Assert.ThrowsAsync<ApiNotFoundException>(
            () => aiService.ExplainStudyAsync("non-existent-study", null, CreateUser()));
    }
}
