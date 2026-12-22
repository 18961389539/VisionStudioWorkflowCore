using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using VisionStudio.Api;

namespace VisionStudio.Api.Tests;

public sealed class SecurityTests
{

    [Fact]
    public async Task ProtectedApi_RequiresAuthentication_ButStatusAndAnonymousHealthzAreReachable()
    {
        using var factory = new SecureVisionStudioApiFactory();
        using var client = factory.CreateFreshClient();
        // 2026-11-13：匿名探针拆到 /healthz（仅 status/ready/productionReady）；
        // 详细健康含路径与运行 id，必须认证后才能读。
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/health")).StatusCode);
        var status = await client.GetFromJsonAsync<JsonElement>("/api/auth/status");
        Assert.True(status.GetProperty("enabled").GetBoolean());
        Assert.True(status.GetProperty("bootstrapRequired").GetBoolean());

        var protectedResponse = await client.GetAsync("/api/catalog");
        Assert.Equal(HttpStatusCode.Unauthorized, protectedResponse.StatusCode);
        Assert.Equal("application/problem+json", protectedResponse.Content.Headers.ContentType?.MediaType);
    }

    /// <summary>
    /// 诊断读接口必须与同域 SignalR 通道（/hubs/diagnostics）一样要求授权。
    ///
    /// 2026-10-29 修复：这四个端点此前没有任何授权要求，而认证处理器在 Security:Enabled=true 时
    /// 对无 token 请求返回 NoResult —— "没要求授权"实际等于"匿名可读"，会泄露资产状态、事件流、
    /// 快照文件路径和错误原文。
    /// </summary>
    [Theory]
    [InlineData("/api/diagnostics/summary")]
    [InlineData("/api/diagnostics/assets")]
    [InlineData("/api/diagnostics/events")]
    [InlineData("/api/diagnostics/run-counters")]
    [InlineData("/api/diagnostics/node-durations")]
    public async Task DiagnosticsEndpoints_RequireAuthentication(string path)
    {
        using var factory = new SecureVisionStudioApiFactory();
        using var client = factory.CreateFreshClient();

        var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Bootstrap_IsOneShot_AndLoginCreatesAuthenticatedSession()
    {
        using var factory = new SecureVisionStudioApiFactory();
        using var client = factory.CreateFreshClient();
        var bootstrap = await client.PostAsJsonAsync("/api/auth/bootstrap", new { username = "admin", displayName = "Plant Administrator", password = "AdminPass!234" });
        Assert.Equal(HttpStatusCode.OK, bootstrap.StatusCode);

        var secondBootstrap = await client.PostAsJsonAsync("/api/auth/bootstrap", new { username = "other", displayName = "Other", password = "OtherPass!234" });
        Assert.Equal(HttpStatusCode.Conflict, secondBootstrap.StatusCode);

        var login = await client.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "AdminPass!234" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Contains("vs_session=", string.Join(";", login.Headers.GetValues("Set-Cookie")), StringComparison.OrdinalIgnoreCase);

        var me = await client.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.Equal("admin", me.GetProperty("username").GetString());
        Assert.Equal("Administrator", me.GetProperty("role").GetString());
    }

    [Fact]
    public async Task Operator_CannotUseEngineerDebugEndpoint()
    {
        using var factory = new SecureVisionStudioApiFactory();
        using var admin = factory.CreateFreshClient();
        await EnsureAdminAsync(admin);
        var create = await admin.PostAsJsonAsync("/api/security/users", new { username = "operator1", displayName = "Operator One", role = "Operator", password = "Operator!234" });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        using var op = factory.CreateFreshClient();
        Assert.Equal(HttpStatusCode.OK, (await op.PostAsJsonAsync("/api/auth/login", new { username = "operator1", password = "Operator!234" })).StatusCode);
        var compile = await op.PostAsJsonAsync("/api/compile", new { id = "x", name = "x", nodes = Array.Empty<object>(), edges = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.Forbidden, compile.StatusCode);
        Assert.Equal("application/problem+json", compile.Content.Headers.ContentType?.MediaType);

        Assert.Equal(HttpStatusCode.OK, (await op.GetAsync("/api/production/status")).StatusCode);
    }

    [Fact]
    public async Task LastEnabledAdministrator_CannotBeDemoted()
    {
        using var factory = new SecureVisionStudioApiFactory();
        using var admin = factory.CreateFreshClient();
        var user = await EnsureAdminAsync(admin);
        var response = await admin.PutAsJsonAsync($"/api/security/users/{user.GetProperty("id").GetString()}", new { displayName = "Plant Administrator", role = "Engineer", enabled = true });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task ConcurrentAdministratorDemotions_CannotRemoveLastAdministrators()
    {
        // F09 回归：两名并发降级必须至少保留一名启用管理员。若检查与 UPDATE 不在同一写事务中，
        // 两路请求都能读到"还有另一名管理员"并依次降级。事务化（BEGIN IMMEDIATE）后其中一路必然冲突。
        using var factory = new SecureVisionStudioApiFactory();
        using var admin = factory.CreateFreshClient();
        var first = await EnsureAdminAsync(admin);
        var secondResponse = await admin.PostAsJsonAsync("/api/security/users", new { username = "admin2", displayName = "Second Admin", role = "Administrator", password = "Admin2!234567" });
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        var second = await secondResponse.Content.ReadFromJsonAsync<JsonElement>();

        var demoteFirst = admin.PutAsJsonAsync($"/api/security/users/{first.GetProperty("id").GetString()}", new { displayName = "Plant Administrator", role = "Engineer", enabled = true });
        var demoteSecond = admin.PutAsJsonAsync($"/api/security/users/{second.GetProperty("id").GetString()}", new { displayName = "Second Admin", role = "Engineer", enabled = true });
        var responses = await Task.WhenAll(demoteFirst, demoteSecond);
        // 两路并发降级必有一路失败：事务串行化会拒绝其一（409）；若被降级的管理员恰是请求发起者，
        // 其后续请求还可能在授权层被拒（403）——两者都表示"最后的管理员未被移除"。
        Assert.Contains(responses, r => r.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.Forbidden);

        // 直接查库断言（降级后的会话可能不再是管理员，不能再走列表 API）。
        var db = factory.Services.GetRequiredService<SqliteMetadataDatabase>();
        await using var connection = await db.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM security_users WHERE enabled=1 AND role='Administrator';";
        Assert.Equal(1L, Convert.ToInt64(await command.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task AuditedMutation_IsQueryableByAdministrator()
    {
        using var factory = new SecureVisionStudioApiFactory();
        using var admin = factory.CreateFreshClient();
        await EnsureAdminAsync(admin);
        var create = await admin.PostAsJsonAsync("/api/security/users", new { username = "engineer1", displayName = "Engineer One", role = "Engineer", password = "Engineer!234" });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        var audit = await admin.GetFromJsonAsync<JsonElement>("/api/audit?limit=100&action=security.user.create");
        Assert.Equal(JsonValueKind.Array, audit.ValueKind);
        Assert.Contains(audit.EnumerateArray(), item => item.GetProperty("action").GetString() == "security.user.create" && item.GetProperty("success").GetBoolean());
    }

    [Fact]
    public async Task AutoLogin_IsUnavailable_WhenTheOptionIsOff()
    {
        using var factory = new SecureVisionStudioApiFactory();
        using var client = factory.CreateFreshClient();
        var status = await client.GetFromJsonAsync<JsonElement>("/api/auth/status");
        Assert.False(status.GetProperty("autoLogin").GetBoolean());

        var response = await client.PostAsync("/api/auth/auto-login", null);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/catalog")).StatusCode);
    }

    [Fact]
    public async Task AutoLogin_CreatesBuiltInAdministrator_AndIssuesAdministratorSession()
    {
        using var factory = new SecureVisionStudioApiFactory(autoLoginAdmin: true);
        using var client = factory.CreateFreshClient();
        var status = await client.GetFromJsonAsync<JsonElement>("/api/auth/status");
        Assert.True(status.GetProperty("autoLogin").GetBoolean());
        Assert.True(status.GetProperty("bootstrapRequired").GetBoolean());

        var response = await client.PostAsync("/api/auth/auto-login", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("vs_session=", string.Join(";", response.Headers.GetValues("Set-Cookie")), StringComparison.OrdinalIgnoreCase);

        var me = await client.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.Equal("admin", me.GetProperty("username").GetString());
        Assert.Equal("Administrator", me.GetProperty("role").GetString());

        // 自动登录直接拿到管理员权限，且首初始化入口随之关闭
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/security/users")).StatusCode);
        var after = await client.GetFromJsonAsync<JsonElement>("/api/auth/status");
        Assert.False(after.GetProperty("bootstrapRequired").GetBoolean());
    }

    [Fact]
    public async Task AutoLogin_RefusesToEscalate_ExistingNonAdministratorAccount()
    {
        using var factory = new SecureVisionStudioApiFactory(autoLoginAdmin: true, autoLoginUsername: "lineoperator");
        using var admin = factory.CreateFreshClient();
        await EnsureAdminAsync(admin);
        var create = await admin.PostAsJsonAsync("/api/security/users", new { username = "lineoperator", displayName = "Line Operator", role = "Operator", password = "Operator!234" });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        using var client = factory.CreateFreshClient();
        var response = await client.PostAsync("/api/auth/auto-login", null);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/catalog")).StatusCode);
    }

    /// <summary>
    /// 连续失败锁定（2026-11-12）：5 次错误后即使口令正确也拒绝，管理员解锁后恢复。
    /// 只靠 10 次/分钟限流挡不住慢速枚举——每个 IP 每天仍有 14400 次机会。
    /// </summary>
    [Fact]
    public async Task RepeatedFailedLogins_LockTheAccount_UntilAnAdministratorUnlocksIt()
    {
        using var factory = new SecureVisionStudioApiFactory();
        using var admin = factory.CreateFreshClient();
        await EnsureAdminAsync(admin);

        var created = await admin.PostAsJsonAsync("/api/security/users", new
        {
            username = "locked.operator", displayName = "Locked Operator", role = "Operator", password = "Operator!234"
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var userId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();

        using var client = factory.CreateFreshClient();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var failed = await client.PostAsJsonAsync("/api/auth/login", new { username = "locked.operator", password = "WrongPass!234" });
            Assert.Equal(HttpStatusCode.Unauthorized, failed.StatusCode);
        }

        var locked = await client.PostAsJsonAsync("/api/auth/login", new { username = "locked.operator", password = "Operator!234" });
        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
        Assert.Contains("locked", await locked.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

        var unlock = await admin.PostAsync($"/api/security/users/{userId}/unlock", null);
        Assert.Equal(HttpStatusCode.OK, unlock.StatusCode);

        var recovered = await client.PostAsJsonAsync("/api/auth/login", new { username = "locked.operator", password = "Operator!234" });
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);

        var audit = await admin.GetFromJsonAsync<JsonElement>("/api/audit?action=security.user.unlock");
        Assert.Contains(audit.EnumerateArray(), item => item.GetProperty("target").GetString() == userId);
    }

    private static async Task<JsonElement> EnsureAdminAsync(HttpClient client)
    {
        var status = await client.GetFromJsonAsync<JsonElement>("/api/auth/status");
        if (status.GetProperty("bootstrapRequired").GetBoolean())
        {
            var bootstrap = await client.PostAsJsonAsync("/api/auth/bootstrap", new { username = "admin", displayName = "Plant Administrator", password = "AdminPass!234" });
            Assert.Equal(HttpStatusCode.OK, bootstrap.StatusCode);
        }
        var login = await client.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "AdminPass!234" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return await client.GetFromJsonAsync<JsonElement>("/api/auth/me");
    }
}

public sealed class SecureVisionStudioApiFactory : IsolatedApiFactory
{
    protected override string DataRoot => Path.Combine(_root, "data");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "visionstudio-security-tests", Guid.NewGuid().ToString("N"));
    private readonly bool _autoLoginAdmin;
    private readonly string? _autoLoginUsername;
    private readonly bool _enforceCriticalActions;

    public SecureVisionStudioApiFactory(bool autoLoginAdmin = false, string? autoLoginUsername = null, bool enforceCriticalActions = false)
    {
        _autoLoginAdmin = autoLoginAdmin;
        _autoLoginUsername = autoLoginUsername;
        _enforceCriticalActions = enforceCriticalActions;
        Directory.CreateDirectory(_root);
    }

    public HttpClient CreateFreshClient() => CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseContentRoot(_root);
        builder.UseSetting("Security:Enabled", "true");
        builder.UseSetting("Security:TestingBypassCriticalActions", _enforceCriticalActions ? "false" : "true");
        builder.UseSetting("Security:AutoLoginAdmin", _autoLoginAdmin ? "true" : "false");
        if (_autoLoginUsername is not null) builder.UseSetting("Security:AutoLoginUsername", _autoLoginUsername);
        builder.UseSetting("Security:PasswordPbkdf2Iterations", "100000");
        builder.UseSetting("Security:SessionHours", "1");
        builder.UseSetting("RobotTcpSimulator:Enabled", "false");
        builder.UseSetting("RobotTcpSimulator:Port", "0");
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }
}
