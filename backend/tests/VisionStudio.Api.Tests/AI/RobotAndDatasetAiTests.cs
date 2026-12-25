using System.Security.Claims;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using OpenCvSharp;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Api.AI;
using VisionStudio.Api.Media;
using VisionStudio.Engine.Device;

namespace VisionStudio.Api.Tests.AI;

public sealed class RobotAndDatasetAiTests
{
    private static ClaimsPrincipal CreatePrincipal(string name = "qa-engineer") =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, name),
                new Claim(ClaimTypes.Role, "Engineer")
            ],
            "TestAuth"));

    private static byte[] CreatePngBytes(int width, int height, byte r, byte g, byte b)
    {
        using var mat = new Mat(height, width, MatType.CV_8UC3, new Scalar(b, g, r));
        Cv2.ImEncode(".png", mat, out var buf);
        return buf;
    }

    private static MediaLibraryService CreateMediaLibrary(TempWebHostEnvironment env, SqliteMetadataDatabase db)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MediaLibrary:RootPath"] = Path.Combine(env.ContentRootPath, "data", "media")
            })
            .Build();
        return new MediaLibraryService(env, config, replayInputResolver: null, database: db);
    }

    [Fact]
    public async Task RobotHandshakeDiagnose_HealthyStations_IsStrictlyReadOnlyAndWritesAudit()
    {
        using var env = new TempWebHostEnvironment();
        var handshakePath = Path.Combine(env.ContentRootPath, "handshakes.db");
        var options = new VisionStationHandshakeOptions(ResultWriteTimeout: null, ResultAckTimeout: null);
        var handshakes = new StationHandshakeService(handshakePath, options);

        // 完成一次正常握手周期，使工位回到 Ready 且已确认状态
        Assert.True(handshakes.Trigger("station-1", new VisionStationCycleTicket("C-100", "R1", "CAM-1", 1)).Accepted);
        Assert.True(handshakes.MarkFrameAcquired("station-1", "C-100", 1).Accepted);
        Assert.True(handshakes.CompleteInspection("station-1", "C-100", new VisionStationResult("RES-100", "OK")).Accepted);
        Assert.True(handshakes.MarkResultPublishedToPlc("station-1", "C-100", "RES-100").Accepted);
        Assert.True(handshakes.AcknowledgeResult("station-1", "C-100", "RES-100").Accepted);

        var metricsBefore = handshakes.GetPersistenceMetrics();
        var providers = new AiProviderRegistry(new AiProviderOptions { Enabled = true });
        var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "ai-handshake-audit.json"));
        var service = new RobotHandshakeAiService(handshakes, providers, auditStore);

        try
        {
            var response = await service.DiagnoseAsync(
                new HandshakeAiDiagnoseRequest(StationId: null, UseAiNarrative: false),
                CreatePrincipal("alice"));

            var metricsAfter = handshakes.GetPersistenceMetrics();

            Assert.Equal("Healthy", response.OverallHealth);
            Assert.False(response.WriteOperationIssued);
            Assert.Equal(1, response.TotalStations);
            Assert.Equal(0, response.FaultedStations);
            Assert.Equal(0, response.PendingAckStations);
            Assert.Empty(response.Findings);
            Assert.Equal("local-rules", response.ProviderId);
            Assert.False(response.AiUsed);
            Assert.False(string.IsNullOrWhiteSpace(response.Narrative));

            // 严格只读验证：TotalWrites/FailedWrites 不变，ReadOnlyQueries 增加
            Assert.Equal(metricsBefore.TotalWrites, metricsAfter.TotalWrites);
            Assert.Equal(metricsBefore.FailedWrites, metricsAfter.FailedWrites);
            Assert.True(metricsAfter.ReadOnlyQueries > metricsBefore.ReadOnlyQueries);

            var trace = await auditStore.GetAsync(response.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("robot-handshake-diagnose", trace.Purpose);
            Assert.Equal("alice", trace.Actor);
            Assert.Equal("Completed", trace.FinalStatus);
            Assert.Equal(2, trace.ToolCalls.Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task RobotHandshakeDiagnose_FaultedPendingAckAndSlowOrFailedPersistence_ReportsAllFindings()
    {
        using var env = new TempWebHostEnvironment();
        var handshakePath = Path.Combine(env.ContentRootPath, "handshakes-faulty.db");
        var options = new VisionStationHandshakeOptions(ResultWriteTimeout: null, ResultAckTimeout: null);
        var injectFailure = false;
        var injectSlowWrite = true;

        var handshakes = new StationHandshakeService(
            handshakePath,
            options,
            logger: null,
            customPersist: (_, _) =>
            {
                if (injectFailure)
                    throw new IOException("Simulated disk I/O failure");
                if (injectSlowWrite)
                    Thread.Sleep(60);
            });

        // station-ack: 停留在 AwaitingResultAck（未确认结果积压）
        Assert.True(handshakes.Trigger("station-ack", new VisionStationCycleTicket("C-200", "R1", "CAM-1", 10)).Accepted);
        Assert.True(handshakes.MarkFrameAcquired("station-ack", "C-200", 10).Accepted);
        Assert.True(handshakes.CompleteInspection("station-ack", "C-200", new VisionStationResult("RES-200", "NG")).Accepted);
        Assert.True(handshakes.MarkResultPublishedToPlc("station-ack", "C-200", "RES-200").Accepted);

        // station-fault: 显式 Faulted（Fault 返回 Rejected 决策但状态已切至 Faulted）
        Assert.Equal(VisionStationHandshakeState.Faulted, handshakes.Fault("station-fault", "PLC_LINK_LOST", "Robot heartbeat timeout").State);

        // 触发一次持久化写入失败，使 FailedWrites > 0
        injectSlowWrite = false;
        injectFailure = true;
        handshakes.Trigger("station-fail", new VisionStationCycleTicket("C-300", "R1", "CAM-2", 20));
        injectFailure = false;

        var providers = new AiProviderRegistry(new AiProviderOptions { Enabled = true });
        var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "ai-handshake-fault-audit.json"));
        var service = new RobotHandshakeAiService(handshakes, providers, auditStore);

        try
        {
            var response = await service.DiagnoseAsync(
                new HandshakeAiDiagnoseRequest(StationId: null, UseAiNarrative: false),
                CreatePrincipal("bob"));

            Assert.Equal("Critical", response.OverallHealth);
            Assert.False(response.WriteOperationIssued);
            Assert.True(response.FaultedStations >= 1);
            Assert.Equal(1, response.PendingAckStations);

            Assert.Contains(response.Findings, f => f.Category == "StationFault" && f.Severity == "Critical" && f.StationId == "station-fault");
            Assert.Contains(response.Findings, f => f.Category == "PendingResultAck" && f.StationId == "station-ack");
            Assert.Contains(response.Findings, f => f.Category == "PersistenceFailure" && f.Severity == "Critical");
            Assert.Contains(response.Findings, f => f.Category == "PersistenceLatency");
            Assert.NotEmpty(response.Recommendations);

            var trace = await auditStore.GetAsync(response.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("robot-handshake-diagnose", trace.Purpose);
            Assert.Equal("bob", trace.Actor);
            Assert.Equal("Completed", trace.FinalStatus);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task DatasetHealthCheck_BalancedUniqueConsistentDataset_ReturnsHealthyScore100AndWritesAudit()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        var media = CreateMediaLibrary(env, db);
        var providers = new AiProviderRegistry(new AiProviderOptions { Enabled = true });
        var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "ai-dataset-audit.json"));
        var service = new DatasetMediaAiService(media, providers, auditStore);

        try
        {
            for (var i = 0; i < 4; i++)
            {
                var okBytes = CreatePngBytes(64, 64, (byte)(10 + i * 20), 100, 100);
                using var okStream = new MemoryStream(okBytes);
                await media.ImportAsync("line-ok", "OK", $"ok-{i}.png", okStream, okBytes.Length, CancellationToken.None);

                var ngBytes = CreatePngBytes(64, 64, 200, (byte)(10 + i * 20), 50);
                using var ngStream = new MemoryStream(ngBytes);
                await media.ImportAsync("line-ok", "NG", $"ng-{i}.png", ngStream, ngBytes.Length, CancellationToken.None);
            }

            var response = await service.CheckHealthAsync(
                new DatasetHealthCheckRequest(Collection: "line-ok", MaxItems: 100, UseAiNarrative: false),
                CreatePrincipal("carol"));

            Assert.Equal("Healthy", response.OverallHealth);
            Assert.Equal(100, response.HealthScore);
            Assert.Equal(8, response.TotalItems);
            Assert.Equal(8, response.SampledItems);
            Assert.Equal(4, response.LabelDistribution["OK"]);
            Assert.Equal(4, response.LabelDistribution["NG"]);
            Assert.Equal(0, response.MissingOrCorruptCount);
            Assert.Equal(0, response.DuplicateCount);
            Assert.Equal(0, response.AbnormalResolutionCount);
            Assert.Empty(response.Findings);

            var trace = await auditStore.GetAsync(response.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("dataset-media-health-check", trace.Purpose);
            Assert.Equal("carol", trace.Actor);
            Assert.Equal("Completed", trace.FinalStatus);
            Assert.Equal(2, trace.ToolCalls.Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task DatasetHealthCheck_ImbalancedDuplicateAbnormalResolutionAndCorrupt_ReportsFindingsAndDropsScore()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        var media = CreateMediaLibrary(env, db);
        var providers = new AiProviderRegistry(new AiProviderOptions { Enabled = true });
        var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "ai-dataset-bad-audit.json"));
        var service = new DatasetMediaAiService(media, providers, auditStore);

        try
        {
            // 导入 6 张相同内容的 OK 样本（制造 SHA256 重复 + OK/NG 失衡）
            var dupBytes = CreatePngBytes(64, 64, 50, 120, 180);
            for (var i = 0; i < 6; i++)
            {
                using var stream = new MemoryStream(dupBytes);
                await media.ImportAsync("line-bad", "OK", $"ok-dup-{i}.png", stream, dupBytes.Length, CancellationToken.None);
            }

            // 导入 1 张异常分辨率（128x96）的 NG 样本（比例 6:1 >= 5:1 且分辨率异常）
            var abnormalBytes = CreatePngBytes(128, 96, 220, 40, 40);
            using (var abnormalStream = new MemoryStream(abnormalBytes))
            {
                await media.ImportAsync("line-bad", "NG", "ng-abnormal-res.png", abnormalStream, abnormalBytes.Length, CancellationToken.None);
            }

            // 再导入 1 张正常分辨率的 OK 样本并随后损坏其磁盘文件
            var corruptTargetBytes = CreatePngBytes(64, 64, 33, 66, 99);
            MediaItemDescriptor corruptItem;
            using (var corruptStream = new MemoryStream(corruptTargetBytes))
            {
                corruptItem = await media.ImportAsync("line-bad", "OK", "ok-corrupt.png", corruptStream, corruptTargetBytes.Length, CancellationToken.None);
            }
            var physicalPath = media.ResolveItemPath(corruptItem.RelativePath);
            File.WriteAllBytes(physicalPath, [0x89, 0x50, 0x4E, 0x47, 0x00, 0x01]);

            var response = await service.CheckHealthAsync(
                new DatasetHealthCheckRequest(Collection: "line-bad", MaxItems: 100, UseAiNarrative: false),
                CreatePrincipal("dave"));

            Assert.Equal("Critical", response.OverallHealth);
            Assert.True(response.HealthScore < 70, $"Expected HealthScore < 70, got {response.HealthScore}");
            Assert.True(response.MissingOrCorruptCount >= 1);
            Assert.True(response.DuplicateCount >= 5);
            Assert.True(response.DuplicateRate > 0.5);
            Assert.True(response.AbnormalResolutionCount >= 1);
            Assert.True(response.AbnormalResolutionRate > 0);

            Assert.Contains(response.Findings, f => f.Category == "Integrity");
            Assert.Contains(response.Findings, f => f.Category == "Duplication");
            Assert.Contains(response.Findings, f => f.Category == "Resolution");
            Assert.Contains(response.Findings, f => f.Category == "LabelBalance");
            Assert.NotEmpty(response.Recommendations);

            var trace = await auditStore.GetAsync(response.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("dataset-media-health-check", trace.Purpose);
            Assert.Equal("dave", trace.Actor);
            Assert.Equal("Completed", trace.FinalStatus);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }
}
