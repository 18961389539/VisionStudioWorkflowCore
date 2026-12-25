using System.Security.Claims;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Api.AI;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Api.Storage.EfCore.Entities;

namespace VisionStudio.Api.Tests.AI;

public sealed class NotificationAiTests
{
    private static (
        NotificationAiService Service,
        AlarmStore Alarms,
        VisionStudioDbFactory DbFactory,
        AiInvocationAuditStore AuditStore,
        TempWebHostEnvironment Env) CreateSut()
    {
        var env = new TempWebHostEnvironment();
        var database = new SqliteMetadataDatabase(env);
        var dbFactory = new VisionStudioDbFactory(database);
        var alarms = new AlarmStore(database, env, NullLogger<AlarmStore>.Instance);
        var providers = new AiProviderRegistry(new AiProviderOptions { Enabled = true });
        var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "ai-notif-audit.json"));
        var service = new NotificationAiService(alarms, providers, auditStore);
        return (service, alarms, dbFactory, auditStore, env);
    }

    private static ClaimsPrincipal CreateEngineerPrincipal(string name = "oncall-eng") =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, name),
                new Claim(ClaimTypes.Role, "Engineer")
            ],
            "TestAuth"));

    [Fact]
    public async Task SummarizeAsync_WhenNoAlarmsInWindow_ReturnsEmptySummaryAndWritesAudit()
    {
        var (service, _, _, auditStore, env) = CreateSut();
        try
        {
            var result = await service.SummarizeAsync(
                new NotificationSummarizeRequest(
                    WindowMinutes: 30,
                    MaxAlarms: 100,
                    ActiveOnly: true,
                    ChannelKind: "dingtalk",
                    UseAiNarrative: false),
                CreateEngineerPrincipal("alice"));

            Assert.StartsWith("ntf-sum-", result.SummaryId);
            Assert.Equal(0, result.RawAlarmCount);
            Assert.Equal(0, result.UniqueCodeCount);
            Assert.Equal(AlarmSeverity.Info, result.HighestSeverity);
            Assert.Contains("无活动告警", result.Title);
            Assert.Contains("钉钉", result.MarkdownMessage);
            Assert.Contains("无需重复推送", result.PlainTextMessage);
            Assert.NotEmpty(result.KeyActions);
            Assert.Equal("local-rules", result.ProviderId);
            Assert.Equal("notification-summary-v1", result.ModelVersion);
            Assert.False(result.AiUsed);

            var trace = await auditStore.GetAsync(result.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("notification-alarm-summary", trace.Purpose);
            Assert.Equal("alice", trace.Actor);
            Assert.Equal("Completed", trace.FinalStatus);
            Assert.Single(trace.ToolCalls);
            Assert.Equal("AlarmStore.ListAsync", trace.ToolCalls[0].ToolName);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            env.Dispose();
        }
    }

    [Fact]
    public async Task SummarizeAsync_AggregatesHighFrequencyAlarmsAndStations_PreventsSpam_AndWritesAudit()
    {
        var (service, _, dbFactory, auditStore, env) = CreateSut();
        try
        {
            var now = DateTimeOffset.UtcNow;

            await using (var db = await dbFactory.CreateDbContextAsync())
            {
                db.Alarms.AddRange(
                    new AlarmEntity
                    {
                        Id = "n-alm-1",
                        Code = "CAM_TIMEOUT",
                        Severity = nameof(AlarmSeverity.Error),
                        Source = "station-1/cam-01",
                        Message = "相机 01 取图超时",
                        Active = true,
                        Acknowledged = false,
                        RaisedAt = now.AddMinutes(-12),
                        LastRaisedAt = now.AddMinutes(-5),
                        OccurrenceCount = 15
                    },
                    new AlarmEntity
                    {
                        Id = "n-alm-2",
                        Code = "CAM_TIMEOUT",
                        Severity = nameof(AlarmSeverity.Error),
                        Source = "station-2/cam-02",
                        Message = "相机 02 取图超时",
                        Active = true,
                        Acknowledged = false,
                        RaisedAt = now.AddMinutes(-10),
                        LastRaisedAt = now.AddMinutes(-4),
                        OccurrenceCount = 8
                    },
                    new AlarmEntity
                    {
                        Id = "n-alm-3",
                        Code = "PLC_DISCONNECT",
                        Severity = nameof(AlarmSeverity.Critical),
                        Source = "station-1/plc",
                        Message = "PLC 心跳断开",
                        Active = true,
                        Acknowledged = false,
                        RaisedAt = now.AddMinutes(-3),
                        LastRaisedAt = now.AddMinutes(-2),
                        OccurrenceCount = 3
                    },
                    new AlarmEntity
                    {
                        Id = "n-alm-4",
                        Code = "LIGHT_DRIFT",
                        Severity = nameof(AlarmSeverity.Warning),
                        Source = "station-3/light",
                        Message = "光源亮度波动",
                        Active = true,
                        Acknowledged = true,
                        RaisedAt = now.AddMinutes(-8),
                        LastRaisedAt = now.AddMinutes(-8),
                        OccurrenceCount = 2
                    },
                    new AlarmEntity
                    {
                        Id = "n-alm-5",
                        Code = "OCR_LOW_SCORE",
                        Severity = nameof(AlarmSeverity.Warning),
                        Source = "station-4/ocr",
                        Message = "字符置信度偏低",
                        Active = true,
                        Acknowledged = false,
                        RaisedAt = now.AddMinutes(-7),
                        LastRaisedAt = now.AddMinutes(-7),
                        OccurrenceCount = 4
                    },
                    new AlarmEntity
                    {
                        Id = "n-alm-6",
                        Code = "TEMP_HIGH",
                        Severity = nameof(AlarmSeverity.Warning),
                        Source = "station-5/io",
                        Message = "控制箱温度偏高",
                        Active = true,
                        Acknowledged = false,
                        RaisedAt = now.AddMinutes(-6),
                        LastRaisedAt = now.AddMinutes(-6),
                        OccurrenceCount = 1
                    },
                    new AlarmEntity
                    {
                        Id = "n-alm-7",
                        Code = "DISK_WARN",
                        Severity = nameof(AlarmSeverity.Info),
                        Source = "station-6/storage",
                        Message = "磁盘空间低于 20%",
                        Active = true,
                        Acknowledged = false,
                        RaisedAt = now.AddMinutes(-5),
                        LastRaisedAt = now.AddMinutes(-5),
                        OccurrenceCount = 1
                    },
                    // 时间窗内的已恢复告警（ActiveOnly=true 时排除，ActiveOnly=false 时纳入）
                    new AlarmEntity
                    {
                        Id = "n-alm-8",
                        Code = "RECOVERED_NET",
                        Severity = nameof(AlarmSeverity.Error),
                        Source = "station-7/net",
                        Message = "网络短暂抖动已恢复",
                        Active = false,
                        Acknowledged = true,
                        RaisedAt = now.AddMinutes(-15),
                        LastRaisedAt = now.AddMinutes(-10),
                        RecoveredAt = now.AddMinutes(-9),
                        OccurrenceCount = 2
                    },
                    // 超出 30 分钟时间窗的告警，不应纳入
                    new AlarmEntity
                    {
                        Id = "n-alm-9",
                        Code = "OLD_ALARM",
                        Severity = nameof(AlarmSeverity.Critical),
                        Source = "station-9/old",
                        Message = "历史已超时告警",
                        Active = true,
                        Acknowledged = false,
                        RaisedAt = now.AddMinutes(-90),
                        LastRaisedAt = now.AddMinutes(-90),
                        OccurrenceCount = 5
                    });
                await db.SaveChangesAsync();
            }

            var wecomResult = await service.SummarizeAsync(
                new NotificationSummarizeRequest(
                    WindowMinutes: 30,
                    MaxAlarms: 200,
                    ActiveOnly: true,
                    ChannelKind: "wecom",
                    UseAiNarrative: false),
                CreateEngineerPrincipal("bob"));

            // 7 条窗内活动告警，其中 CAM_TIMEOUT 出现 2 条记录 -> 去重为 6 类唯一告警码
            Assert.Equal(7, wecomResult.RawAlarmCount);
            Assert.Equal(6, wecomResult.UniqueCodeCount);
            Assert.Equal(AlarmSeverity.Critical, wecomResult.HighestSeverity);
            Assert.Contains("7 条聚合为 6 类", wecomResult.Title);
            Assert.Contains("PLC_DISCONNECT", wecomResult.MarkdownMessage);
            Assert.Contains("CAM_TIMEOUT", wecomResult.MarkdownMessage);
            Assert.Contains("折叠防刷屏", wecomResult.MarkdownMessage);
            Assert.Contains("station-1", wecomResult.PlainTextMessage);
            Assert.DoesNotContain("OLD_ALARM", wecomResult.MarkdownMessage);
            Assert.DoesNotContain("RECOVERED_NET", wecomResult.MarkdownMessage);
            Assert.True(Encoding.UTF8.GetByteCount(wecomResult.PlainTextMessage) <= 2048);
            Assert.NotEmpty(wecomResult.KeyActions);
            Assert.False(wecomResult.AiUsed);

            // ActiveOnly=false 应纳入窗内已恢复告警 n-alm-8，但不纳入窗外 n-alm-9
            var emailResult = await service.SummarizeAsync(
                new NotificationSummarizeRequest(
                    WindowMinutes: 30,
                    MaxAlarms: 200,
                    ActiveOnly: false,
                    ChannelKind: "email",
                    UseAiNarrative: false),
                CreateEngineerPrincipal("bob"));

            Assert.Equal(8, emailResult.RawAlarmCount);
            Assert.Equal(7, emailResult.UniqueCodeCount);
            Assert.Contains("告警汇总", emailResult.Title);

            var trace = await auditStore.GetAsync(wecomResult.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("notification-alarm-summary", trace.Purpose);
            Assert.Equal("bob", trace.Actor);
            Assert.Equal("Completed", trace.FinalStatus);
            Assert.Contains("6 类告警码", trace.FinalResultSummary);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            env.Dispose();
        }
    }
}
