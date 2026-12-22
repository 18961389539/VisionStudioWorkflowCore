using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Tests.Security;

/// <summary>
/// 关键操作闸门的端到端测试（2026-12-18）：确认短语、二人审批、载荷绑定、一次性消费，
/// 以及六角色可落库（v44 角色 CHECK）与审计员只读面。经真实 Web 主机与真实中间件栈执行。
/// </summary>
public sealed class CriticalActionGateTests
{
    [Fact]
    public async Task AllSixRolesPlusLegacyEngineer_ArePersistable()
    {
        using var factory = new SecureVisionStudioApiFactory();
        using var admin = factory.CreateFreshClient();
        await BootstrapAdminAsync(admin);

        foreach (var role in new[]
        {
            "Operator", "ProcessEngineer", "VisionEngineer", "DeviceEngineer", "Engineer", "Administrator", "Auditor",
        })
        {
            var response = await admin.PostAsJsonAsync("/api/security/users",
                new { username = $"u-{role.ToLowerInvariant()}", displayName = role, role, password = "Pass!23456x" });
            Assert.True(HttpStatusCode.OK == response.StatusCode,
                $"角色 {role} 创建失败：{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }
    }

    [Fact]
    public async Task ConfirmGate_BlocksUntilExactPhraseIsEchoed()
    {
        using var factory = new SecureVisionStudioApiFactory(enforceCriticalActions: true);
        using var admin = factory.CreateFreshClient();
        await BootstrapAdminAsync(admin);
        // 相机参数修改属设备配置域：细粒度权限模型下由 DeviceEngineer 持有 device-edit。
        await CreateUserAsync(factory, "device1", "DeviceEngineer");
        using var vision = await LoginAsync(factory, "device1", "Pass!23456x");

        const string body = """{"exposureUs":1000}""";
        using var noConfirm = new HttpRequestMessage(HttpMethod.Put, "/api/cameras/cam-1/settings")
        {
            Content = JsonContent(body),
        };
        var denied = await vision.SendAsync(noConfirm);
        Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        Assert.Contains("critical-action-confirmation-required", await denied.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var wrongPhrase = new HttpRequestMessage(HttpMethod.Put, "/api/cameras/cam-1/settings")
        {
            Content = JsonContent(body),
        };
        wrongPhrase.Headers.Add("X-VS-Critical-Confirm", "typo");
        Assert.Equal(HttpStatusCode.Conflict, (await vision.SendAsync(wrongPhrase)).StatusCode);

        using var confirmed = new HttpRequestMessage(HttpMethod.Put, "/api/cameras/cam-1/settings")
        {
            Content = JsonContent(body),
        };
        confirmed.Headers.Add("X-VS-Critical-Confirm", "cam-1");
        var passed = await vision.SendAsync(confirmed);
        // 短语正确后放行给端点：响应由相机端点决定（相机不存在会 404），
        // 只要不是闸门的确认拒绝即证明二次确认通过。
        Assert.NotEqual(HttpStatusCode.Conflict, passed.StatusCode);
        Assert.DoesNotContain("critical-action", await passed.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ApproveGate_EnforcesTwoPersonRuleAndSingleUse()
    {
        using var factory = new SecureVisionStudioApiFactory(enforceCriticalActions: true);
        using var admin = factory.CreateFreshClient();
        await BootstrapAdminAsync(admin);
        await CreateUserAsync(factory, "process1", "ProcessEngineer");
        await CreateUserAsync(factory, "approver1", "Administrator");
        using var requester = await LoginAsync(factory, "process1", "Pass!23456x");
        using var approver = await LoginAsync(factory, "approver1", "Pass!23456x");

        const string payload = """{"values":{"threshold":42}}""";
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/jobs/ghost-job/parameters")
        {
            Content = JsonContent(payload),
        };
        var requested = await requester.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, requested.StatusCode);
        var approvalId = (await requested.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("approvalId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(approvalId));

        // 申请人不能批准自己的单（二人规则）。
        var selfApprove = await requester.PostAsJsonAsync($"/api/critical-actions/approvals/{approvalId}/approve", new { note = "self" });
        Assert.Equal(HttpStatusCode.Conflict, selfApprove.StatusCode);

        // 另一名持能力者批准。
        var approve = await approver.PostAsJsonAsync($"/api/critical-actions/approvals/{approvalId}/approve", new { note = "checked" });
        var approveBody = await approve.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        var decided = await approver.GetFromJsonAsync<JsonElement>($"/api/critical-actions/approvals/{approvalId}");
        Assert.True(decided.GetProperty("status").GetString() == "Approved",
            $"approveBody={approveBody}; get={decided.GetRawText()}");

        // 首次消费：闸门放行（响应由参数端点决定——幽灵工单通常 404，
        // 只要不再出现闸门的 202/409 即证明批准单被消费并放行）。
        using var execute = new HttpRequestMessage(HttpMethod.Put, "/api/jobs/ghost-job/parameters")
        {
            Content = JsonContent(payload),
        };
        execute.Headers.Add("X-VS-Approval-Id", approvalId!);
        var executed = await requester.SendAsync(execute);
        Assert.NotEqual(HttpStatusCode.Accepted, executed.StatusCode);
        Assert.DoesNotContain("critical-action-approval", await executed.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

        // 同一张批准单不能执行第二次（防重放）。
        using var replay = new HttpRequestMessage(HttpMethod.Put, "/api/jobs/ghost-job/parameters")
        {
            Content = JsonContent(payload),
        };
        replay.Headers.Add("X-VS-Approval-Id", approvalId!);
        var replayed = await requester.SendAsync(replay);
        Assert.Equal(HttpStatusCode.Conflict, replayed.StatusCode);
        Assert.Contains("critical-action-approval-not-usable", await replayed.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApproveGate_BindsApprovalToExactPayload()
    {
        using var factory = new SecureVisionStudioApiFactory(enforceCriticalActions: true);
        using var admin = factory.CreateFreshClient();
        await BootstrapAdminAsync(admin);
        await CreateUserAsync(factory, "process2", "ProcessEngineer");
        using var requester = await LoginAsync(factory, "process2", "Pass!23456x");

        const string payload = """{"values":{"threshold":42}}""";
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/jobs/ghost-job/parameters")
        {
            Content = JsonContent(payload),
        };
        var requested = await requester.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, requested.StatusCode);
        var approvalId = (await requested.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("approvalId").GetString();

        Assert.Equal(HttpStatusCode.OK,
            (await admin.PostAsJsonAsync($"/api/critical-actions/approvals/{approvalId}/approve", new { note = "ok" })).StatusCode);

        // 批准后把阈值从 42 改成 999 再执行：载荷摘要不匹配，视为未批准。
        using var tampered = new HttpRequestMessage(HttpMethod.Put, "/api/jobs/ghost-job/parameters")
        {
            Content = JsonContent("""{"values":{"threshold":999}}"""),
        };
        tampered.Headers.Add("X-VS-Approval-Id", approvalId!);
        var rejected = await requester.SendAsync(tampered);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Contains("critical-action-approval-mismatch", await rejected.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Auditor_ReadsAuditTrailButCannotMutate()
    {
        using var factory = new SecureVisionStudioApiFactory(enforceCriticalActions: true);
        using var admin = factory.CreateFreshClient();
        await BootstrapAdminAsync(admin);
        await CreateUserAsync(factory, "auditor1", "Auditor");
        using var auditor = await LoginAsync(factory, "auditor1", "Pass!23456x");

        Assert.Equal(HttpStatusCode.OK, (await auditor.GetAsync("/api/audit")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await auditor.GetAsync("/api/critical-actions/approvals")).StatusCode);

        // 无修改能力：建用户（administration）与改判定阈值（process-edit）都被能力策略拒绝。
        Assert.Equal(HttpStatusCode.Forbidden,
            (await auditor.PostAsJsonAsync("/api/security/users",
                new { username = "x", displayName = "x", role = "Operator", password = "Pass!23456x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await auditor.PutAsJsonAsync("/api/jobs/ghost-job/parameters",
                new { values = new Dictionary<string, int> { ["t"] = 1 } })).StatusCode);
    }

    [Fact]
    public async Task Operator_CannotModifyCalibrationOrCameraSettings()
    {
        using var factory = new SecureVisionStudioApiFactory(enforceCriticalActions: true);
        using var admin = factory.CreateFreshClient();
        await BootstrapAdminAsync(admin);
        await CreateUserAsync(factory, "operator1", "Operator");
        using var op = await LoginAsync(factory, "operator1", "Pass!23456x");

        Assert.Equal(HttpStatusCode.Forbidden,
            (await op.PostAsJsonAsync("/api/calibrations", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await op.PutAsJsonAsync("/api/cameras/cam-1/settings", new { })).StatusCode);
    }

    private static StringContent JsonContent(string json)
        => new(json, Encoding.UTF8, "application/json");

    private static async Task BootstrapAdminAsync(HttpClient client)
    {
        var bootstrap = await client.PostAsJsonAsync("/api/auth/bootstrap",
            new { username = "admin", displayName = "Admin", password = "AdminPass!234" });
        Assert.Equal(HttpStatusCode.OK, bootstrap.StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await client.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "AdminPass!234" })).StatusCode);
    }

    // 闸门开启时创建账号本身也受 security.config 二人审批保护，测试夹具直接通过存储创建；
    // 这里只在准备操作者身份，审批流程本身由 ApproveGate_* 用例覆盖。
    private static async Task CreateUserAsync(SecureVisionStudioApiFactory factory, string username, string role)
    {
        var store = factory.Services.GetRequiredService<SecurityStore>();
        var user = await store.CreateUserAsync(new CreateSecurityUserRequest(username, username, role, "Pass!23456x"));
        Assert.Equal(username, user.Username);
    }

    private static async Task<HttpClient> LoginAsync(SecureVisionStudioApiFactory factory, string username, string password)
    {
        var client = factory.CreateFreshClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { username, password });
        Assert.True(HttpStatusCode.OK == login.StatusCode, $"登录 {username} 失败：{(int)login.StatusCode}");
        return client;
    }
}
