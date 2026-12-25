using System.Globalization;
using System.Security.Claims;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Api.AI;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Api.Storage.EfCore.Entities;

namespace VisionStudio.Api.Tests.AI;

public sealed class SecurityGovernanceAiTests
{
    private static (
        SecurityGovernanceAiService Service,
        VisionStudioDbFactory DbFactory,
        AuditEventStore AuditEventStore,
        CriticalActionApprovalStore ApprovalStore,
        AiInvocationAuditStore AiAuditStore,
        TempWebHostEnvironment Env) CreateSut()
    {
        var env = new TempWebHostEnvironment();
        var database = new SqliteMetadataDatabase(env);
        var dbFactory = new VisionStudioDbFactory(database);
        var auditEventStore = new AuditEventStore(dbFactory);
        var approvalStore = new CriticalActionApprovalStore(dbFactory);
        var providers = new AiProviderRegistry(new AiProviderOptions { Enabled = true });
        var aiAuditPath = Path.Combine(env.ContentRootPath, "ai-security-governance-audit.json");
        var aiAuditStore = new AiInvocationAuditStore(aiAuditPath);
        var service = new SecurityGovernanceAiService(auditEventStore, approvalStore, providers, aiAuditStore);
        return (service, dbFactory, auditEventStore, approvalStore, aiAuditStore, env);
    }

    private static ClaimsPrincipal CreateAuditorPrincipal(string name = "sec-auditor") =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, name),
                new Claim(ClaimTypes.Role, SecurityRoles.Auditor)
            ],
            "TestAuth"));

    private static ClaimsPrincipal CreateAdminPrincipal(string name = "sec-admin") =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, name),
                new Claim(ClaimTypes.Role, SecurityRoles.Administrator)
            ],
            "TestAuth"));

    private static async Task SeedChainedAuditEventsAsync(
        VisionStudioDbFactory dbFactory,
        params (DateTimeOffset At, string? Username, string Role, string Action, string Resource, int StatusCode, bool Success, string? Target)[] items)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var previous = AuditChain.GenesisHash;
        long seq = 1;
        foreach (var item in items)
        {
            var atText = item.At.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            var entry = new AuditChainEntry(
                Seq: seq,
                At: atText,
                UserId: $"usr-{item.Username ?? "anon"}",
                Username: item.Username,
                Role: item.Role,
                Action: item.Action,
                Resource: item.Resource,
                Method: "POST",
                Path: $"/api/{item.Resource}",
                StatusCode: item.StatusCode,
                Success: item.Success,
                Target: item.Target,
                CorrelationId: $"corr-{seq}",
                ClientIp: "127.0.0.1");
            var hash = AuditChain.ComputeHashV2(previous, entry, null, null, null, null, null);
            db.AuditEvents.Add(new AuditEventEntity
            {
                Seq = seq,
                At = item.At,
                UserId = entry.UserId,
                Username = entry.Username,
                Role = entry.Role,
                Action = entry.Action,
                Resource = entry.Resource,
                Method = entry.Method,
                Path = entry.Path,
                StatusCode = entry.StatusCode,
                Success = entry.Success,
                Target = entry.Target,
                CorrelationId = entry.CorrelationId,
                ClientIp = entry.ClientIp,
                HashVersion = 2,
                PrevHash = previous,
                Hash = hash
            });
            previous = hash;
            seq++;
        }
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task ExplainAudit_DetectsLoginFailuresOffHoursChangesAndRejectionCluster_AndWritesAudit()
    {
        var (service, dbFactory, auditEventStore, _, aiAuditStore, env) = CreateSut();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var offHours = new DateTimeOffset(now.Year, now.Month, now.Day, 2, 15, 0, TimeSpan.Zero);
            if (offHours > now)
                offHours = offHours.AddDays(-1);

            await SeedChainedAuditEventsAsync(
                dbFactory,
                (now.AddMinutes(-30), "intruder", SecurityRoles.Operator, "auth.login", "session", 401, false, null),
                (now.AddMinutes(-29), "intruder", SecurityRoles.Operator, "auth.login", "session", 401, false, null),
                (now.AddMinutes(-28), "intruder", SecurityRoles.Operator, "auth.login", "session", 401, false, null),
                (now.AddMinutes(-20), "bob", SecurityRoles.ProcessEngineer, "recipe.publish", "recipe", 403, false, "rcp-1"),
                (now.AddMinutes(-19), "bob", SecurityRoles.ProcessEngineer, "critical.approval.reject", "critical-approval", 200, true, "apr-1"),
                (now.AddMinutes(-18), "bob", SecurityRoles.ProcessEngineer, "critical.approval.reject", "critical-approval", 200, true, "apr-2"),
                (now.AddMinutes(-17), "bob", SecurityRoles.ProcessEngineer, "script.update", "script", 409, false, "scr-1"),
                (offHours, "alice", SecurityRoles.Administrator, "security.user.update", "security-user", 200, true, "usr-2"));

            var result = await service.ExplainAuditAsync(
                new SecurityAuditExplainRequest(LookbackHours: 48, MaxEvents: 100, UseAiNarrative: false),
                CreateAuditorPrincipal("auditor-lin"));

            Assert.True(result.ChainValid);
            Assert.Equal(8, result.ChainCheckedCount);
            Assert.Equal(8, result.InspectedEventCount);
            Assert.Equal(5, result.FailedEventCount);
            Assert.Equal("High", result.RiskLevel);
            Assert.Equal("local-rules", result.ProviderId);
            Assert.False(result.AiUsed);
            Assert.False(string.IsNullOrWhiteSpace(result.Summary));
            Assert.False(string.IsNullOrWhiteSpace(result.Narrative));

            Assert.Contains(result.Anomalies, a => a.AnomalyType == "LoginFailureSpike" && a.OccurrenceCount == 3);
            Assert.Contains(result.Anomalies, a => a.AnomalyType == "HighFailureRate" && a.OccurrenceCount == 5);
            Assert.Contains(result.Anomalies, a => a.AnomalyType == "OffHoursCriticalChange" && a.OccurrenceCount >= 1);
            Assert.Contains(result.Anomalies, a => a.AnomalyType == "ApprovalRejectionCluster" && a.OccurrenceCount == 2);

            var trace = await aiAuditStore.GetAsync(result.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("security-audit-explain", trace.Purpose);
            Assert.Equal("auditor-lin", trace.Actor);
            Assert.Equal("Completed", trace.FinalStatus);
            Assert.Equal(2, trace.ToolCalls.Count);
        }
        finally
        {
            await auditEventStore.DisposeAsync();
            SqliteConnection.ClearAllPools();
            env.Dispose();
        }
    }

    [Fact]
    public async Task ExplainAudit_TamperedChain_ReportsCriticalChainIntegrityAnomaly()
    {
        var (service, dbFactory, auditEventStore, _, aiAuditStore, env) = CreateSut();
        try
        {
            var now = DateTimeOffset.UtcNow;
            await SeedChainedAuditEventsAsync(
                dbFactory,
                (now.AddMinutes(-10), "admin", SecurityRoles.Administrator, "security.user.create", "security-user", 200, true, "usr-10"));

            await using (var db = await dbFactory.CreateDbContextAsync())
            {
                var row = await db.AuditEvents.AsTracking().SingleAsync(x => x.Seq == 1);
                row.Hash = new string('f', 64);
                await db.SaveChangesAsync();
            }

            var result = await service.ExplainAuditAsync(
                new SecurityAuditExplainRequest(LookbackHours: 24, MaxEvents: 100, UseAiNarrative: false),
                CreateAuditorPrincipal());

            Assert.False(result.ChainValid);
            Assert.Equal(1, result.ChainFirstInvalidSeq);
            Assert.Equal("hash-mismatch", result.ChainFirstInvalidReason);
            Assert.Equal("Critical", result.RiskLevel);
            Assert.Contains(result.Anomalies, a => a.AnomalyType == "ChainIntegrity" && a.Severity == "Critical");

            var trace = await aiAuditStore.GetAsync(result.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("Completed", trace.FinalStatus);
        }
        finally
        {
            await auditEventStore.DisposeAsync();
            SqliteConnection.ClearAllPools();
            env.Dispose();
        }
    }

    [Fact]
    public async Task ExplainApprovalContext_ReadsApprovalAndRequesterContext_WithoutAutoDeciding_AndWritesAudit()
    {
        var (service, dbFactory, auditEventStore, approvalStore, aiAuditStore, env) = CreateSut();
        try
        {
            var now = DateTimeOffset.UtcNow;
            await SeedChainedAuditEventsAsync(
                dbFactory,
                (now.AddMinutes(-25), "charlie", SecurityRoles.Administrator, "security.user.update", "security-user", 403, false, "usr-9"),
                (now.AddMinutes(-20), "charlie", SecurityRoles.Administrator, "security.config", "security", 409, false, "cfg-1"),
                (now.AddMinutes(-15), "charlie", SecurityRoles.Administrator, "auth.change-password", "security-user", 400, false, "charlie"),
                (now.AddMinutes(-10), "charlie", SecurityRoles.Administrator, "security.user.unlock", "security-user", 200, true, "usr-3"));

            var rejectedPrior = await approvalStore.CreatePendingAsync(
                actionId: CriticalActionCatalog.SecurityConfig,
                target: "cfg-old",
                payloadSha256: "11112222333344445555666677778888",
                summary: "Prior security config update",
                requestedBy: "charlie",
                requestedByUserId: "usr-charlie");
            await approvalStore.DecideAsync(rejectedPrior.Id, "other-admin", approve: false, note: "缺少变更单");

            var pending = await approvalStore.CreatePendingAsync(
                actionId: CriticalActionCatalog.SecurityConfig,
                target: "cfg-prod",
                payloadSha256: "abcdef0123456789abcdef0123456789",
                summary: "Update service token policy",
                requestedBy: "charlie",
                requestedByUserId: "usr-charlie");

            var result = await service.ExplainApprovalContextAsync(
                new ApprovalContextExplainRequest(pending.Id, LookbackHours: 24, MaxContextEvents: 50, UseAiNarrative: false),
                CreateAdminPrincipal("approver-wang"));

            Assert.Equal(pending.Id, result.ApprovalId);
            Assert.Equal(CriticalActionCatalog.SecurityConfig, result.ActionId);
            Assert.Equal(SecurityCapabilities.Administration, result.RequiredCapability);
            Assert.Equal("charlie", result.RequestedBy);
            Assert.Equal(CriticalActionApprovalStatuses.Pending, result.Status);
            Assert.True(result.AutoDecisionBlocked);
            Assert.Equal("High", result.RiskLevel);
            Assert.Equal(3, result.RecentRequesterFailureCount);
            Assert.Equal(4, result.RecentRequesterActions.Count);
            Assert.NotEmpty(result.RiskPrompts);
            Assert.NotEmpty(result.VerificationChecklist);
            Assert.Contains(result.VerificationChecklist, x => x.Contains("charlie", StringComparison.Ordinal));
            Assert.Contains(result.RiskPrompts, x => x.Contains("被驳回", StringComparison.Ordinal));

            // 验证只读：审批单状态必须仍为 Pending，绝不自动批准或拒绝
            var reloaded = await approvalStore.GetAsync(pending.Id);
            Assert.NotNull(reloaded);
            Assert.Equal(CriticalActionApprovalStatuses.Pending, reloaded.Status);
            Assert.Null(reloaded.DecidedBy);

            var trace = await aiAuditStore.GetAsync(result.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("approval-context-explain", trace.Purpose);
            Assert.Equal(pending.Id, trace.ApprovalId);
            Assert.Equal("approver-wang", trace.Actor);
            Assert.Equal("Completed", trace.FinalStatus);
        }
        finally
        {
            await auditEventStore.DisposeAsync();
            SqliteConnection.ClearAllPools();
            env.Dispose();
        }
    }

    [Fact]
    public async Task ExplainApprovalContext_MissingApproval_ThrowsApiNotFoundException()
    {
        var (service, _, auditEventStore, _, _, env) = CreateSut();
        try
        {
            await Assert.ThrowsAsync<ApiNotFoundException>(() =>
                service.ExplainApprovalContextAsync(
                    new ApprovalContextExplainRequest("non-existent-approval"),
                    CreateAdminPrincipal()));
        }
        finally
        {
            await auditEventStore.DisposeAsync();
            SqliteConnection.ClearAllPools();
            env.Dispose();
        }
    }
}
