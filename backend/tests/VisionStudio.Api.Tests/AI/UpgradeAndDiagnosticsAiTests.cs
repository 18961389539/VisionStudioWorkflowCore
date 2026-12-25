using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Abstractions;
using VisionStudio.Api.AI;
using VisionStudio.Api.Diagnostics;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Engine;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Diagnostics;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Api.Tests.AI;

public sealed class UpgradeAndDiagnosticsAiTests
{
    private static ClaimsPrincipal CreateUser(string name = "field-engineer", string role = "Administrator") =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, name),
                new Claim(ClaimTypes.Role, role)
            ],
            "TestAuth"));

    private static async Task<(UpgradeCompatibilityService UpgradeService, WorkflowStore Workflows, AiInvocationAuditStore AuditStore)>
        CreateUpgradeSutAsync(TempWebHostEnvironment env)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [VisionStudioDataRoot.ConfigurationKey] = env.ContentRootPath
            })
            .Build();

        var db = new SqliteMetadataDatabase(env, config);
        await db.EnsureInitializedAsync();

        var dbFactory = new VisionStudioDbFactory(db);
        var workflows = new WorkflowStore(env, config);
        var registry = new VisionNodeRegistry();
        registry.Register(BuiltInNodeCatalog.Require("image.channel"), new ChannelExtractNode(), "builtin");
        registry.Register(BuiltInNodeCatalog.Require("flow.if"), new IfConditionNode(), "builtin");
        var plugins = new PluginManager(registry, NullLogger<PluginManager>.Instance);
        var cameras = new CameraManager();

        // 只读预检与报告读取不触发备份归档写入
        var upgradeService = new UpgradeCompatibilityService(
            workflows,
            dbFactory,
            registry,
            backups: null!,
            plugins,
            cameras,
            env,
            config);

        var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "upgrade-ai-audit.json"));
        return (upgradeService, workflows, auditStore);
    }

    [Fact]
    public async Task UpgradeExplainAsync_LiveReadOnlyPreflight_DetectsDeprecatedAndBlockedWorkflowAndRecordsAudit()
    {
        using var env = new TempWebHostEnvironment();
        var (upgradeService, workflows, auditStore) = await CreateUpgradeSutAsync(env);

        var deprecatedWorkflow = new WorkflowDefinition(
            Id: "wf-legacy-1",
            Name: "Legacy Deprecated Workflow",
            Nodes:
            [
                new NodeDefinition("n1", "image.grayscale", "Grayscale", null, new Dictionary<string, JsonElement>
                {
                    ["mode"] = JsonSerializer.SerializeToElement("luminance")
                }),
                new NodeDefinition("n2", "flow.ifBoolean", "Branch", null, new Dictionary<string, JsonElement>())
            ],
            Edges: []);
        await workflows.SaveAsync("wf-legacy-1", deprecatedWorkflow, CancellationToken.None);

        var blockedWorkflow = new WorkflowDefinition(
            Id: "wf-blocked-1",
            Name: "Unknown Node Workflow",
            Nodes:
            [
                new NodeDefinition("n1", "vendor.removedNode", "Missing", null, new Dictionary<string, JsonElement>())
            ],
            Edges: []);
        await workflows.SaveAsync("wf-blocked-1", blockedWorkflow, CancellationToken.None);

        var providers = new AiProviderRegistry(new AiProviderOptions { Enabled = false });
        var aiService = new UpgradeCompatibilityAiService(upgradeService, providers, auditStore);

        var response = await aiService.ExplainAsync(
            new UpgradeAiExplainRequest(BundleId: null, UseAiNarrative: false),
            CreateUser("upgrade-admin", "Administrator"));

        Assert.Equal("LiveReadOnlyPreflight", response.SourceMode);
        Assert.Equal("Critical", response.RiskLevel);
        Assert.True(response.TotalDocumentsScanned >= 2);
        Assert.True(response.NeedsMigrationCount >= 1);
        Assert.True(response.BlockedCount >= 1);
        Assert.True(response.DeprecatedNodeTypeCount >= 2);
        Assert.True(response.ContractBreakingChangeCount >= 1);
        Assert.Contains(response.Findings, f => f.Category == "DeprecatedNodeType" && f.AffectedDocuments!.Contains("wf-legacy-1"));
        Assert.Contains(response.Findings, f => f.Category == "ContractBreaking" && f.Severity == "Critical" && f.AffectedDocuments!.Contains("wf-blocked-1"));
        Assert.Contains(response.Findings, f => f.Code == "NO_ROLLBACK_POINT");
        Assert.NotEmpty(response.SuggestedMigrationOrder);
        Assert.Contains("升级兼容性 AI 解读", response.ExecutiveSummary);
        Assert.False(response.AiUsed);
        Assert.Equal("local-rules", response.ProviderId);

        var trace = await auditStore.GetAsync(response.AuditTraceId);
        Assert.NotNull(trace);
        Assert.Equal("upgrade-compatibility-explain", trace!.Purpose);
        Assert.Equal("upgrade-admin", trace.Actor);
        Assert.Equal("Administrator", trace.Role);
        Assert.Equal("Completed", trace.FinalStatus);
        Assert.Contains(trace.ToolCalls, t => t.ToolName == "UpgradeCompatibilityService.GeneratePreflightAsync" && t.Status == "Success");
    }

    [Fact]
    public async Task UpgradeExplainAsync_ExistingBundleAndMissingBundle_WorkAsExpected()
    {
        using var env = new TempWebHostEnvironment();
        var (upgradeService, _, auditStore) = await CreateUpgradeSutAsync(env);

        var persisted = await upgradeService.GeneratePreflightAsync(
            new UpgradePreflightRequest(CreateRollbackPoint: false, PersistBundle: true),
            CancellationToken.None);

        var providers = new AiProviderRegistry(new AiProviderOptions { Enabled = false });
        var aiService = new UpgradeCompatibilityAiService(upgradeService, providers, auditStore);

        var loadedResponse = await aiService.ExplainAsync(
            new UpgradeAiExplainRequest(BundleId: persisted.BundleId, UseAiNarrative: false),
            CreateUser("release-eng", "Engineer"));

        Assert.Equal("ExistingBundle", loadedResponse.SourceMode);
        Assert.Equal(persisted.BundleId, loadedResponse.BundleId);

        var trace = await auditStore.GetAsync(loadedResponse.AuditTraceId);
        Assert.NotNull(trace);
        Assert.Contains(trace!.ToolCalls, t => t.ToolName == "UpgradeCompatibilityService.GetReportAsync" && t.Status == "Success");

        await Assert.ThrowsAsync<ApiNotFoundException>(() =>
            aiService.ExplainAsync(
                new UpgradeAiExplainRequest(BundleId: "upg-does-not-exist", UseAiNarrative: false),
                CreateUser("release-eng", "Engineer")));
    }

    [Fact]
    public async Task UpgradeExplainAsync_WithOnlineNarrativeClient_UsesLlmNarrativeAndAudits()
    {
        using var env = new TempWebHostEnvironment();
        var (upgradeService, _, auditStore) = await CreateUpgradeSutAsync(env);

        using var httpClient = new HttpClient(new StubLlmHttpHandler("在线 LLM 升级解读摘要：所有配方已评估完毕。"));
        var providers = new AiProviderRegistry(
            new AiProviderOptions
            {
                Enabled = true,
                OpenAiCompatible = new OpenAiCompatibleOptions
                {
                    Enabled = true,
                    BaseUrl = "http://127.0.0.1:11434/v1",
                    Model = "test-upgrade-model",
                    ApiKey = "test-key"
                }
            },
            httpClient);

        var aiService = new UpgradeCompatibilityAiService(upgradeService, providers, auditStore);
        var response = await aiService.ExplainAsync(
            new UpgradeAiExplainRequest(UseAiNarrative: true),
            CreateUser("ai-admin", "Administrator"));

        Assert.True(response.AiUsed);
        Assert.Equal("在线 LLM 升级解读摘要：所有配方已评估完毕。", response.ExecutiveSummary);
        Assert.Equal("test-upgrade-model", response.ModelVersion);

        var trace = await auditStore.GetAsync(response.AuditTraceId);
        Assert.NotNull(trace);
        Assert.Contains(trace!.ToolCalls, t => t.ToolName == "AiNarrativeClient.CompleteAsync" && t.Status == "Success");
    }

    [Fact]
    public async Task FieldDiagnosticsExplainPreflightAsync_DetectsWarningsAndFailuresWithGuidanceAndAudits()
    {
        using var env = new TempWebHostEnvironment();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [VisionStudioDataRoot.ConfigurationKey] = env.ContentRootPath
            })
            .Build();

        await using var cameras = new CameraManager();
        using var pluginWorkers = new PluginWorkerSupervisor(
            env,
            Options.Create(new PluginWorkerOptions()),
            NullLogger<PluginWorkerSupervisor>.Instance);
        using var scriptWorkers = new ScriptWorkerSupervisor(
            env,
            Options.Create(new ScriptWorkerOptions()),
            NullLogger<ScriptWorkerSupervisor>.Instance);

        var preflightService = new DeploymentPreflightService(
            env,
            config,
            cameraAdapters: [],
            cameras,
            pluginWorkers,
            scriptWorkers,
            Options.Create(new PluginWorkerOptions()),
            Options.Create(new SecurityOptions { Enabled = false }));

        using var diagnosticsCenter = new DiagnosticsCenterService(
            providers: [],
            hub: null!,
            NullLogger<DiagnosticsCenterService>.Instance,
            config);

        var providers = new AiProviderRegistry(new AiProviderOptions { Enabled = false });
        var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "diag-preflight-audit.json"));
        var aiService = new FieldDiagnosticsAiService(preflightService, diagnosticsCenter, providers, auditStore);

        var response = await aiService.ExplainPreflightAsync(
            new PreflightAiExplainRequest(ProbeBrowserVersion: false, UseAiNarrative: false),
            CreateUser("deploy-ops", "Operator"));

        Assert.Equal("DeploymentPreflight", response.Mode);
        Assert.True(response.TotalCheckedOrAssets >= 10);
        Assert.Contains(response.Issues, i => i.Id == "license-status" && i.Category == "LicenseAndSecurity");
        Assert.Contains(response.Issues, i => i.Id == "camera-drivers" && i.Category == "NativeLibrary");
        Assert.All(response.Issues, i => Assert.NotNull(i.CliOrConfigGuidance));
        Assert.NotEmpty(response.RemediationChecklist);
        Assert.NotEmpty(response.TroubleshootingPriorityOrder);
        Assert.Contains("部署预检 AI 诊断", response.ExecutiveSummary);
        Assert.False(response.AiUsed);

        var trace = await auditStore.GetAsync(response.AuditTraceId);
        Assert.NotNull(trace);
        Assert.Equal("deployment-preflight-explain", trace!.Purpose);
        Assert.Equal("deploy-ops", trace.Actor);
        Assert.Contains(trace.ToolCalls, t => t.ToolName == "DeploymentPreflightService.Run" && t.Status == "Success");
    }

    [Fact]
    public async Task FieldDiagnosticsExplainCenterSummaryAsync_DetectsFaultedStaleAndLatencyBottleneckAndAudits()
    {
        using var env = new TempWebHostEnvironment();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [VisionStudioDataRoot.ConfigurationKey] = env.ContentRootPath
            })
            .Build();

        await using var cameras = new CameraManager();
        using var pluginWorkers = new PluginWorkerSupervisor(
            env,
            Options.Create(new PluginWorkerOptions()),
            NullLogger<PluginWorkerSupervisor>.Instance);
        using var scriptWorkers = new ScriptWorkerSupervisor(
            env,
            Options.Create(new ScriptWorkerOptions()),
            NullLogger<ScriptWorkerSupervisor>.Instance);

        var preflightService = new DeploymentPreflightService(
            env,
            config,
            cameraAdapters: [],
            cameras,
            pluginWorkers,
            scriptWorkers,
            Options.Create(new PluginWorkerOptions()),
            Options.Create(new SecurityOptions { Enabled = true }));

        var primaryProvider = new StubAssetHealthProvider();
        var flakyProvider = new FlakyAssetHealthProvider();

        using var diagnosticsCenter = new DiagnosticsCenterService(
            new IAssetHealthProvider[] { primaryProvider, flakyProvider },
            hub: null!,
            NullLogger<DiagnosticsCenterService>.Instance,
            config);

        // 第 1 次采样：全部健康，建立基线
        await diagnosticsCenter.SampleAsync(CancellationToken.None);

        // 第 2 次采样：相机故障、机器人降级、设备出现 650ms 耗时瓶颈，且 flakyProvider 采样失败进入 StaleProviders
        primaryProvider.SimulateFaultAndBottleneck = true;
        flakyProvider.Failing = true;
        await diagnosticsCenter.SampleAsync(CancellationToken.None);

        var providers = new AiProviderRegistry(new AiProviderOptions { Enabled = false });
        var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "diag-center-audit.json"));
        var aiService = new FieldDiagnosticsAiService(preflightService, diagnosticsCenter, providers, auditStore);

        var response = await aiService.ExplainCenterSummaryAsync(
            new CenterDiagnosticsAiExplainRequest(EventTake: 100, UseAiNarrative: false),
            CreateUser("field-sre", "Engineer"));

        Assert.Equal("DiagnosticsCenter", response.Mode);
        Assert.Equal("Critical", response.OverallStatus);
        Assert.Null(response.Ready);
        Assert.True(response.CriticalOrFailCount >= 2);
        Assert.Contains(response.Issues, i => i.Category == "StaleProvider" && i.Severity == "Critical");
        Assert.Contains(response.Issues, i => i.Category == "AssetHealth" && i.Severity == "Critical");
        Assert.Contains(response.Issues, i => i.Category == "LatencyBottleneck" && i.Summary.Contains("650"));
        Assert.Contains(response.Issues, i => i.Category == "AbnormalEvent");
        Assert.Contains(response.TroubleshootingPriorityOrder, s => s.StartsWith("P1", StringComparison.Ordinal));
        Assert.Contains("现场诊断中心 AI 摘要", response.ExecutiveSummary);

        var trace = await auditStore.GetAsync(response.AuditTraceId);
        Assert.NotNull(trace);
        Assert.Equal("diagnostics-center-explain", trace!.Purpose);
        Assert.Equal("field-sre", trace.Actor);
        Assert.Equal("Completed", trace.FinalStatus);
        Assert.Contains(trace.ToolCalls, t => t.ToolName == "DiagnosticsCenterService.Summary");
        Assert.Contains(trace.ToolCalls, t => t.ToolName == "DiagnosticsCenterService.Events");
    }

    private sealed class StubAssetHealthProvider : IAssetHealthProvider
    {
        public string ProviderId => "stub-primary";
        public bool SimulateFaultAndBottleneck { get; set; }

        public IReadOnlyList<AssetHealthSnapshot> Snapshot()
        {
            var now = DateTimeOffset.UtcNow;
            if (!SimulateFaultAndBottleneck)
            {
                return
                [
                    new AssetHealthSnapshot(AssetKind.Camera, "cam-1", "LineCam-1", "Basler", AssetHealthLevel.Healthy, "Grabbing", true, "Acquiring", null, new Dictionary<string, double> { ["latencyMs"] = 18.0 }, now),
                    new AssetHealthSnapshot(AssetKind.Device, "plc-1", "MainPLC", "Modbus", AssetHealthLevel.Healthy, "Connected", true, "Polling", null, new Dictionary<string, double> { ["latencyMs"] = 12.0 }, now),
                    new AssetHealthSnapshot(AssetKind.Robot, "rob-1", "AxisRobot-1", "Tcp", AssetHealthLevel.Healthy, "Ready", true, "Idle", null, new Dictionary<string, double>(), now)
                ];
            }

            return
            [
                new AssetHealthSnapshot(AssetKind.Camera, "cam-1", "LineCam-1", "Basler", AssetHealthLevel.Faulted, "Error", false, "Stopped", "Camera link lost", new Dictionary<string, double>(), now),
                new AssetHealthSnapshot(AssetKind.Device, "plc-1", "MainPLC", "Modbus", AssetHealthLevel.Healthy, "Connected", true, "Polling", null, new Dictionary<string, double> { ["latencyMs"] = 650.0 }, now),
                new AssetHealthSnapshot(AssetKind.Robot, "rob-1", "AxisRobot-1", "Tcp", AssetHealthLevel.Degraded, "Slow", true, "Moving", "Retry spike", new Dictionary<string, double> { ["queueDepth"] = 15.0 }, now)
            ];
        }
    }

    private sealed class FlakyAssetHealthProvider : IAssetHealthProvider
    {
        public string ProviderId => "stub-flaky";
        public bool Failing { get; set; }

        public IReadOnlyList<AssetHealthSnapshot> Snapshot() => Failing
            ? throw new InvalidOperationException("provider timeout")
            : [new AssetHealthSnapshot(AssetKind.Device, "io-1", "IOBox-1", "Tcp", AssetHealthLevel.Healthy, "Connected", true, "Idle", null, new Dictionary<string, double>(), DateTimeOffset.UtcNow)];
    }

    private sealed class StubLlmHttpHandler(string replyText) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"id":"test-upgrade-model"}]}""", Encoding.UTF8, "application/json")
                });
            }

            var payload = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        message = new
                        {
                            content = replyText
                        }
                    }
                }
            });

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        }
    }
}
