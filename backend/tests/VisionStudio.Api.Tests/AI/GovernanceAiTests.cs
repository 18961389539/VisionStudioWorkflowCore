using System.Security.Claims;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Api.AI;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Api.Storage.EfCore.Entities;

namespace VisionStudio.Api.Tests.AI;

public sealed class GovernanceAiTests
{
    private static (GovernanceAiService Service, VisionStudioDbFactory DbFactory, AiInvocationAuditStore AuditStore, TempWebHostEnvironment Env) CreateSut()
    {
        var env = new TempWebHostEnvironment();
        var database = new SqliteMetadataDatabase(env);
        var dbFactory = new VisionStudioDbFactory(database);
        var providers = new AiProviderRegistry(new AiProviderOptions { Enabled = true });
        var auditPath = Path.Combine(env.ContentRootPath, "ai-governance-audit.json");
        var auditStore = new AiInvocationAuditStore(auditPath);
        var service = new GovernanceAiService(dbFactory, providers, auditStore);
        return (service, dbFactory, auditStore, env);
    }

    private static ClaimsPrincipal CreateEngineerPrincipal(string name = "qa-engineer") =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, name),
                new Claim(ClaimTypes.Role, "Engineer")
            ],
            "TestAuth"));

    [Fact]
    public async Task PrioritizeDefectReviews_RanksBorderlineImbalancedAndClusteredItemsHigher_AndWritesAudit()
    {
        var (service, dbFactory, auditStore, env) = CreateSut();
        try
        {
            var now = DateTimeOffset.UtcNow;
            await using (var db = await dbFactory.CreateDbContextAsync())
            {
                db.DefectReviewItems.AddRange(
                    // 边界不确定 + 稀有类 + 同数据集高频聚类 (ds-a / Scratch)
                    new DefectReviewItemEntity
                    {
                        Id = "rev-border-cluster-1",
                        SampleRef = "s-border-1",
                        DatasetName = "ds-a",
                        Confidence = 0.50,
                        PredictedLabel = "Scratch",
                        ReviewStatus = "Pending",
                        CreatedAt = now.AddMinutes(-5)
                    },
                    new DefectReviewItemEntity
                    {
                        Id = "rev-border-cluster-2",
                        SampleRef = "s-border-2",
                        DatasetName = "ds-a",
                        Confidence = 0.48,
                        PredictedLabel = "Scratch",
                        ReviewStatus = "Pending",
                        CreatedAt = now.AddMinutes(-4)
                    },
                    // 多数类且高置信度（不确定性低）
                    new DefectReviewItemEntity
                    {
                        Id = "rev-confident-1",
                        SampleRef = "s-conf-1",
                        DatasetName = "ds-b",
                        Confidence = 0.96,
                        PredictedLabel = "OK",
                        ReviewStatus = "Pending",
                        CreatedAt = now.AddMinutes(-3)
                    },
                    new DefectReviewItemEntity
                    {
                        Id = "rev-confident-2",
                        SampleRef = "s-conf-2",
                        DatasetName = "ds-b",
                        Confidence = 0.94,
                        PredictedLabel = "OK",
                        ReviewStatus = "Pending",
                        CreatedAt = now.AddMinutes(-2)
                    },
                    new DefectReviewItemEntity
                    {
                        Id = "rev-confident-3",
                        SampleRef = "s-conf-3",
                        DatasetName = "ds-b",
                        Confidence = 0.92,
                        PredictedLabel = "OK",
                        ReviewStatus = "Pending",
                        CreatedAt = now.AddMinutes(-1)
                    },
                    // 已复核记录不应出现在 Pending 清单中
                    new DefectReviewItemEntity
                    {
                        Id = "rev-decided",
                        SampleRef = "s-decided",
                        DatasetName = "ds-a",
                        Confidence = 0.50,
                        PredictedLabel = "Scratch",
                        ReviewStatus = "FalsePositive",
                        CreatedAt = now
                    });
                await db.SaveChangesAsync();
            }

            var result = await service.PrioritizeDefectReviewsAsync(
                new DefectReviewPrioritizeRequest(Limit: 10, UseAiNarrative: false),
                CreateEngineerPrincipal("alice"));

            Assert.Equal(5, result.TotalPendingCount);
            Assert.Equal(5, result.Items.Count);
            Assert.DoesNotContain(result.Items, x => x.ReviewId == "rev-decided");
            Assert.All(result.Items, x => Assert.InRange(x.PriorityScore, 0.0, 100.0));

            // 边界不确定 + 聚类 + 稀有类的样本应排在最前面
            Assert.Equal("rev-border-cluster-1", result.Items[0].ReviewId);
            Assert.Equal("rev-border-cluster-2", result.Items[1].ReviewId);
            Assert.True(result.Items[0].PriorityScore > result.Items[^1].PriorityScore);

            Assert.NotEmpty(result.Clusters);
            Assert.Contains("ds-a/Scratch", result.ClusterSummary);
            Assert.False(string.IsNullOrWhiteSpace(result.Narrative));
            Assert.Equal("local-rules", result.ProviderId);

            var trace = await auditStore.GetAsync(result.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("defect-review-prioritize", trace.Purpose);
            Assert.Equal("alice", trace.Actor);
            Assert.Equal("Completed", trace.FinalStatus);
            Assert.NotEmpty(trace.ToolCalls);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            env.Dispose();
        }
    }

    [Fact]
    public async Task EvaluateModelShadow_LowRisk_RecommendsPromoteCanary_WithoutActivatingShadow()
    {
        var (service, dbFactory, auditStore, env) = CreateSut();
        try
        {
            var now = DateTimeOffset.UtcNow;
            await using (var db = await dbFactory.CreateDbContextAsync())
            {
                db.OnnxModelVersions.AddRange(
                    new OnnxModelVersionEntity
                    {
                        Id = "mdl-primary-1",
                        PackageId = "pkg-1",
                        ModelName = "defect-cls",
                        Version = "1.0.0",
                        ExpectedSha256 = "aaaa",
                        IsActive = true,
                        IsTampered = false,
                        Author = "eng",
                        CreatedAt = now.AddDays(-1)
                    },
                    new OnnxModelVersionEntity
                    {
                        Id = "mdl-shadow-1",
                        PackageId = "pkg-2",
                        ModelName = "defect-cls",
                        Version = "1.1.0",
                        ExpectedSha256 = "bbbb",
                        IsActive = false,
                        IsTampered = false,
                        Author = "eng",
                        CreatedAt = now
                    });

                for (var i = 0; i < 25; i++)
                {
                    db.OnnxShadowComparisons.Add(new OnnxShadowComparisonEntity
                    {
                        Id = $"cmp-low-{i:D2}",
                        PrimaryModelId = "mdl-primary-1",
                        ShadowModelId = "mdl-shadow-1",
                        SampleRef = $"sample-{i:D2}",
                        PrimaryLabel = "Defect",
                        ShadowLabel = "Defect",
                        PrimaryConfidence = 0.90,
                        ShadowConfidence = 0.91,
                        Agreed = true,
                        PrimaryLatencyMs = 12.0 + (i % 3),
                        ShadowLatencyMs = 13.0 + (i % 3),
                        CreatedAt = now.AddMinutes(-i)
                    });
                }

                await db.SaveChangesAsync();
            }

            var eval = await service.EvaluateModelShadowAsync(
                new ModelShadowEvaluateRequest("mdl-primary-1", "mdl-shadow-1"),
                CreateEngineerPrincipal("bob"));

            Assert.Equal(25, eval.SampleCount);
            Assert.Equal(25, eval.AgreedCount);
            Assert.Equal(1.0, eval.AgreementRate);
            Assert.Equal("Low", eval.RiskLevel);
            Assert.Equal("PromoteCanary", eval.RecommendedAction);
            Assert.False(eval.ShadowIsTampered);
            Assert.False(string.IsNullOrWhiteSpace(eval.Report));

            // 验证只读：绝不自动激活影子模型
            await using (var verifyDb = await dbFactory.CreateDbContextAsync())
            {
                var primary = await verifyDb.OnnxModelVersions.AsNoTracking().SingleAsync(x => x.Id == "mdl-primary-1");
                var shadow = await verifyDb.OnnxModelVersions.AsNoTracking().SingleAsync(x => x.Id == "mdl-shadow-1");
                Assert.True(primary.IsActive);
                Assert.False(shadow.IsActive);
            }

            var trace = await auditStore.GetAsync(eval.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("model-shadow-evaluate", trace.Purpose);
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
    public async Task EvaluateModelShadow_InsufficientSamples_RecommendsHoldAndCollectSamples()
    {
        var (service, dbFactory, _, env) = CreateSut();
        try
        {
            var now = DateTimeOffset.UtcNow;
            await using (var db = await dbFactory.CreateDbContextAsync())
            {
                for (var i = 0; i < 8; i++)
                {
                    db.OnnxShadowComparisons.Add(new OnnxShadowComparisonEntity
                    {
                        Id = $"cmp-med-{i:D2}",
                        PrimaryModelId = "p-med",
                        ShadowModelId = "s-med",
                        SampleRef = $"sample-{i:D2}",
                        PrimaryLabel = "OK",
                        ShadowLabel = "OK",
                        PrimaryConfidence = 0.88,
                        ShadowConfidence = 0.89,
                        Agreed = true,
                        PrimaryLatencyMs = 10,
                        ShadowLatencyMs = 11,
                        CreatedAt = now.AddMinutes(-i)
                    });
                }

                await db.SaveChangesAsync();
            }

            var eval = await service.EvaluateModelShadowAsync(
                new ModelShadowEvaluateRequest("p-med", "s-med"),
                CreateEngineerPrincipal());

            Assert.Equal(8, eval.SampleCount);
            Assert.Equal("Medium", eval.RiskLevel);
            Assert.Equal("HoldAndCollectSamples", eval.RecommendedAction);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            env.Dispose();
        }
    }

    [Fact]
    public async Task EvaluateModelShadow_TamperedOrHighDrift_RecommendsReject()
    {
        var (service, dbFactory, _, env) = CreateSut();
        try
        {
            var now = DateTimeOffset.UtcNow;
            await using (var db = await dbFactory.CreateDbContextAsync())
            {
                db.OnnxModelVersions.Add(new OnnxModelVersionEntity
                {
                    Id = "mdl-shadow-bad",
                    PackageId = "pkg-bad",
                    ModelName = "defect-cls",
                    Version = "2.0.0",
                    ExpectedSha256 = "cccc",
                    ActualSha256 = "dddd",
                    IsActive = false,
                    IsTampered = true,
                    Author = "eng",
                    CreatedAt = now
                });

                for (var i = 0; i < 20; i++)
                {
                    db.OnnxShadowComparisons.Add(new OnnxShadowComparisonEntity
                    {
                        Id = $"cmp-high-{i:D2}",
                        PrimaryModelId = "mdl-primary-ok",
                        ShadowModelId = "mdl-shadow-bad",
                        SampleRef = $"sample-{i:D2}",
                        PrimaryLabel = "OK",
                        ShadowLabel = i < 10 ? "Defect" : "OK",
                        PrimaryConfidence = 0.90,
                        ShadowConfidence = i < 10 ? 0.45 : 0.85,
                        Agreed = i >= 10,
                        PrimaryLatencyMs = 10,
                        ShadowLatencyMs = 55,
                        CreatedAt = now.AddMinutes(-i)
                    });
                }

                await db.SaveChangesAsync();
            }

            var eval = await service.EvaluateModelShadowAsync(
                new ModelShadowEvaluateRequest("mdl-primary-ok", "mdl-shadow-bad"),
                CreateEngineerPrincipal());

            Assert.True(eval.ShadowIsTampered);
            Assert.Equal(0.5, eval.AgreementRate);
            Assert.True(eval.P95LatencyDeltaMs > 30.0);
            Assert.Equal("High", eval.RiskLevel);
            Assert.Equal("Reject", eval.RecommendedAction);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            env.Dispose();
        }
    }
}
