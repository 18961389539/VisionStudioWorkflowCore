using System.Security.Claims;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Api.AI;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Api.Storage.EfCore.Entities;

namespace VisionStudio.Api.Tests.AI;

public sealed class OperationsAiTests
{
    private static (
        OperationsAiService Service,
        AlarmStore Alarms,
        OperatorHandoffNoteStore HandoffNotes,
        TraceabilityStore Traces,
        VisionStudioDbFactory DbFactory,
        AiInvocationAuditStore AuditStore,
        TempWebHostEnvironment Env) CreateSut()
    {
        var env = new TempWebHostEnvironment();
        var database = new SqliteMetadataDatabase(env);
        var dbFactory = new VisionStudioDbFactory(database);
        var alarms = new AlarmStore(database, env, NullLogger<AlarmStore>.Instance);
        var handoffNotes = new OperatorHandoffNoteStore(database);
        var traces = new TraceabilityStore(
            dbFactory,
            env,
            new FixedOptionsMonitor<TraceRetentionOptions>(new TraceRetentionOptions()));
        var providers = new AiProviderRegistry(new AiProviderOptions { Enabled = true });
        var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "ai-ops-audit.json"));
        var service = new OperationsAiService(alarms, handoffNotes, traces, providers, auditStore);
        return (service, alarms, handoffNotes, traces, dbFactory, auditStore, env);
    }

    private static ClaimsPrincipal CreateOperatorPrincipal(string name = "shift-lead") =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, name),
                new Claim(ClaimTypes.Role, "Operator")
            ],
            "TestAuth"));

    [Fact]
    public async Task GenerateHandoffSummary_AggregatesYieldAlarmsAndNotes_WithoutAutoWritingNote_AndWritesAudit()
    {
        var (service, alarms, handoffNotes, _, dbFactory, auditStore, env) = CreateSut();
        try
        {
            var now = DateTimeOffset.UtcNow;

            await using (var db = await dbFactory.CreateDbContextAsync())
            {
                // station-a: 3 OK, 1 NG, 1 Error => Total=5, FailCount=2, Yield=60%
                db.RunTraces.AddRange(
                    CreateTrace("run-a-1", now.AddMinutes(-50), "station-a", "Completed", "OK"),
                    CreateTrace("run-a-2", now.AddMinutes(-40), "station-a", "Completed", "OK"),
                    CreateTrace("run-a-3", now.AddMinutes(-30), "station-a", "Completed", "OK"),
                    CreateTrace("run-a-4", now.AddMinutes(-20), "station-a", "Completed", "NG"),
                    CreateTrace("run-a-5", now.AddMinutes(-10), "station-a", "Failed", "ERROR"),
                    // 另一工位，不应混入 station-a 统计
                    CreateTrace("run-b-1", now.AddMinutes(-15), "station-b", "Completed", "NG"));
                await db.SaveChangesAsync();
            }

            await alarms.RaiseAsync("CAM_TIMEOUT", AlarmSeverity.Error, "station-a/cam-01", "相机取图超时", "run-a-5", default);
            await alarms.RaiseAsync("CAM_TIMEOUT", AlarmSeverity.Error, "station-a/cam-01", "相机取图超时", "run-a-5", default);
            await alarms.RaiseAsync("LIGHT_DRIFT", AlarmSeverity.Warning, "station-a/light-01", "光源亮度波动", "run-a-4", default);
            await alarms.RaiseAsync("OTHER_ALARM", AlarmSeverity.Critical, "station-b/cam-02", "其他工位告警", "run-b-1", default);

            await handoffNotes.CreateAsync("station-a", "夜班已清洁镜头，建议白班关注相机触发延时。", "Night", "op-prev", default);

            var result = await service.GenerateHandoffSummaryAsync(
                new HandoffSummaryRequest(
                    StationId: "station-a",
                    Shift: "Day",
                    LookbackHours: 12,
                    UseAiNarrative: false),
                CreateOperatorPrincipal("alice"));

            Assert.Equal("station-a", result.StationId);
            Assert.Equal("Day", result.Shift);
            Assert.Equal(5, result.TotalRuns);
            Assert.Equal(2, result.FailCount);
            Assert.Equal(60.0, result.YieldPercent);
            Assert.Equal(1, result.RecentNoteCount);

            Assert.NotEmpty(result.TopAlarms);
            Assert.Equal("CAM_TIMEOUT", result.TopAlarms[0].Code);
            Assert.Equal(2, result.TopAlarms[0].OccurrenceCount);
            Assert.DoesNotContain(result.TopAlarms, a => a.Code == "OTHER_ALARM");

            Assert.False(string.IsNullOrWhiteSpace(result.DraftHandoffNote));
            Assert.InRange(result.DraftHandoffNote.Length, 10, OperatorHandoffNoteStore.MaxNoteLength);
            Assert.Contains("station-a", result.DraftHandoffNote);
            Assert.Contains("CAM_TIMEOUT", result.DraftHandoffNote);

            Assert.NotEmpty(result.Highlights);
            Assert.False(string.IsNullOrWhiteSpace(result.Narrative));

            // 不自动写入 OperatorHandoffNoteStore（仍只有 1 条人工备注）
            var notesAfter = await handoffNotes.ListAsync("station-a", 10, default);
            Assert.Single(notesAfter);

            // 审计记录完整写入
            var trace = await auditStore.GetAsync(result.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("handoff-summary", trace.Purpose);
            Assert.Equal("alice", trace.Actor);
            Assert.Equal("Completed", trace.FinalStatus);
            Assert.True(trace.ToolCalls.Count >= 3);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            env.Dispose();
        }
    }

    [Fact]
    public async Task CorrelateAlarms_ClustersBySourceChainAndCodeWithinWindow_ComputesCompression_AndWritesAudit()
    {
        var (service, _, _, _, dbFactory, auditStore, env) = CreateSut();
        try
        {
            var now = DateTimeOffset.UtcNow;

            await using (var db = await dbFactory.CreateDbContextAsync())
            {
                db.Alarms.AddRange(
                    // 簇 1：同一工位触发链（station-1/*）在 15 分钟时间窗内级联告警 -> 3 条聚合成 1 组
                    new AlarmEntity
                    {
                        Id = "alm-1",
                        Code = "CAM_TIMEOUT",
                        Severity = nameof(AlarmSeverity.Error),
                        Source = "station-1/cam-01",
                        Message = "相机 01 取图超时",
                        Active = true,
                        Acknowledged = false,
                        RaisedAt = now.AddMinutes(-10),
                        LastRaisedAt = now.AddMinutes(-10),
                        OccurrenceCount = 3
                    },
                    new AlarmEntity
                    {
                        Id = "alm-2",
                        Code = "LIGHT_FAULT",
                        Severity = nameof(AlarmSeverity.Warning),
                        Source = "station-1/light-01",
                        Message = "光源控制器响应异常",
                        Active = true,
                        Acknowledged = false,
                        RaisedAt = now.AddMinutes(-8),
                        LastRaisedAt = now.AddMinutes(-8),
                        OccurrenceCount = 1
                    },
                    new AlarmEntity
                    {
                        Id = "alm-3",
                        Code = "TRIGGER_MISS",
                        Severity = nameof(AlarmSeverity.Error),
                        Source = "station-1/trigger",
                        Message = "触发信号丢失",
                        Active = true,
                        Acknowledged = false,
                        RaisedAt = now.AddMinutes(-6),
                        LastRaisedAt = now.AddMinutes(-6),
                        OccurrenceCount = 2
                    },
                    // 簇 2：不同工位高频相同告警码（PLC_DISCONNECT）在 15 分钟内 -> 2 条聚合成 1 组
                    new AlarmEntity
                    {
                        Id = "alm-4",
                        Code = "PLC_DISCONNECT",
                        Severity = nameof(AlarmSeverity.Critical),
                        Source = "station-2/plc",
                        Message = "PLC 心跳断开",
                        Active = true,
                        Acknowledged = false,
                        RaisedAt = now.AddMinutes(-4),
                        LastRaisedAt = now.AddMinutes(-4),
                        OccurrenceCount = 2
                    },
                    new AlarmEntity
                    {
                        Id = "alm-5",
                        Code = "PLC_DISCONNECT",
                        Severity = nameof(AlarmSeverity.Critical),
                        Source = "station-3/plc",
                        Message = "PLC 心跳断开",
                        Active = true,
                        Acknowledged = false,
                        RaisedAt = now.AddMinutes(-2),
                        LastRaisedAt = now.AddMinutes(-2),
                        OccurrenceCount = 1
                    },
                    // 簇 3：远早于时间窗的已恢复独立告警 -> 单独 1 组（ActiveOnly=true 时应被过滤）
                    new AlarmEntity
                    {
                        Id = "alm-6",
                        Code = "DISK_HIGH",
                        Severity = nameof(AlarmSeverity.Warning),
                        Source = "station-9/storage",
                        Message = "磁盘使用率偏高",
                        Active = false,
                        Acknowledged = true,
                        RaisedAt = now.AddMinutes(-120),
                        LastRaisedAt = now.AddMinutes(-120),
                        RecoveredAt = now.AddMinutes(-110),
                        OccurrenceCount = 1
                    });
                await db.SaveChangesAsync();
            }

            var allResult = await service.CorrelateAlarmsAsync(
                new AlarmCorrelateRequest(MaxAlarms: 100, WindowMinutes: 15, ActiveOnly: false, UseAiNarrative: false),
                CreateOperatorPrincipal("bob"));

            Assert.Equal(6, allResult.RawAlarmCount);
            Assert.Equal(3, allResult.GroupCount);
            Assert.Equal(0.5, allResult.CompressionRatio);
            Assert.Contains("6 条原始告警", allResult.CompressionSummary);
            Assert.Contains("3 组", allResult.CompressionSummary);
            Assert.False(string.IsNullOrWhiteSpace(allResult.Narrative));

            var station1Group = Assert.Single(allResult.Groups, g => g.NormalizedSource == "station-1");
            Assert.Equal(3, station1Group.RawAlarmCount);
            Assert.Equal(6, station1Group.TotalOccurrences);
            Assert.Contains("相机", station1Group.RootCauseSuggestion);

            var plcGroup = Assert.Single(allResult.Groups, g => g.PrimaryCode == "PLC_DISCONNECT");
            Assert.Equal(2, plcGroup.RawAlarmCount);
            Assert.Equal(AlarmSeverity.Critical, plcGroup.MaxSeverity);
            Assert.Contains("PLC", plcGroup.RootCauseSuggestion);

            // ActiveOnly=true 仅聚合 5 条活动告警 -> 2 组
            var activeResult = await service.CorrelateAlarmsAsync(
                new AlarmCorrelateRequest(MaxAlarms: 100, WindowMinutes: 15, ActiveOnly: true, UseAiNarrative: false),
                CreateOperatorPrincipal("bob"));
            Assert.Equal(5, activeResult.RawAlarmCount);
            Assert.Equal(2, activeResult.GroupCount);
            Assert.Equal(0.6, activeResult.CompressionRatio);

            var trace = await auditStore.GetAsync(allResult.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("alarm-correlate", trace.Purpose);
            Assert.Equal("bob", trace.Actor);
            Assert.Equal("Completed", trace.FinalStatus);
            Assert.NotEmpty(trace.ToolCalls);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            env.Dispose();
        }
    }

    private static RunTraceEntity CreateTrace(
        string runId,
        DateTimeOffset startedAt,
        string stationId,
        string executionStatus,
        string disposition) => new()
        {
            RunId = runId,
            StartedAt = startedAt,
            Source = "job",
            JobId = "job-1",
            JobVersion = 1,
            WorkflowId = "wf-1",
            WorkflowName = "外观检测",
            ExecutionStatus = executionStatus,
            Disposition = disposition,
            TotalDurationMs = 15.0,
            NodeCount = 2,
            OverlayCount = 0,
            HasPreview = false,
            StationId = stationId,
            NodeReportsJson = "[]",
            OverlaysJson = "[]"
        };
}
