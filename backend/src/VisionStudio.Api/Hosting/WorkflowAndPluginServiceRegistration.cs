using Microsoft.Extensions.Options;
using VisionStudio.Abstractions;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Diagnostics;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.AI.Workflow;
using VisionStudio.Api.Diagnostics;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Api.Workflow;
using VisionStudio.Engine;
using VisionStudio.Engine.Diagnostics;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;
using VisionStudio.Engine.Scripting;

namespace VisionStudio.Api.Hosting;

internal static class WorkflowAndPluginServiceRegistration
{
    internal static IServiceCollection AddVisionExecutionRuntime(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddWorkflow();
        services.AddWorkflowDSL();
        services.AddSingleton<VisionNodeRegistry>();
        services.AddBuiltInNodeExecutors();
        services.Configure<PluginWorkerOptions>(configuration.GetSection("PluginWorkers"));
        services.AddSingleton<PluginWorkerSupervisor>();
        services.Configure<ScriptWorkerOptions>(configuration.GetSection("ScriptWorkers"));
        services.AddSingleton<ScriptWorkerSupervisor>();
        services.AddSingleton<FileScriptApprovalStore>();
        services.AddSingleton<IScriptApprovalStore>(provider => provider.GetRequiredService<FileScriptApprovalStore>());
        services.AddSingleton<FileNotificationCredentialStore>();
        services.AddSingleton<INotificationCredentialStore>(provider => provider.GetRequiredService<FileNotificationCredentialStore>());
        services.AddSingleton<InProcessScriptExecutionBackend>();
        services.AddSingleton<IScriptExecutionBackend>(provider =>
        {
            var mode = provider.GetRequiredService<IOptions<ScriptWorkerOptions>>().Value.IsolationMode;
            return mode == ScriptIsolationMode.WorkerProcess
                ? provider.GetRequiredService<ScriptWorkerSupervisor>()
                : provider.GetRequiredService<InProcessScriptExecutionBackend>();
        });
        services.AddSingleton<PluginBenchmarkStore>(sp => new PluginBenchmarkStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<RuntimeWorkloadGate>();
        services.AddSingleton<PluginPerformanceBenchmarkService>();
        services.AddSingleton<PluginManager>();
        services.AddSingleton<PluginPackageService>();

        // 节点超时上限（Pipeline:NodeTimeoutMaxMs）。缺省沿用 600s；显式配置但越界时**启动即失败**：
        // 静默回落会让现场以为"已经调大了"，实际节点照样被 600s 砍掉；而放任调到天文数字
        // 又等于关掉看门狗（卡住的节点永不报错，节拍慢慢烂掉）。两种误解都比一条启动错误昂贵。
        if (configuration.GetValue<int?>("Pipeline:NodeTimeoutMaxMs") is { } nodeTimeoutCeiling
            && !NodeTimeoutPolicy.TryConfigureCeiling(nodeTimeoutCeiling, out var ceilingError))
        {
            throw new InvalidOperationException(
                $"Configuration 'Pipeline:NodeTimeoutMaxMs' is invalid. {ceilingError}");
        }

        // 每节点耗时统计：给 __timeoutMs 选值提供数据，由 dispatcher 自动注入。
        services.AddSingleton<NodeDurationStatistics>();
        // 节点级 span 的进程内消费者（2026-11-12）：EngineTelemetry 只产生 Activity，
        // 没有监听者时 StartActivity 返回 null，等于整层在产线上恒为空。单例在这里注册监听，
        // 容器释放时摘除；诊断端点与诊断包都从它取"单次执行"事实（分位数仍在 NodeDurationStatistics）。
        // 显式工厂而不是 AddSingleton<NodeSpanBuffer>()：容器里有一个内置的 ActivitySource
        // （名字是 Microsoft.AspNetCore），构造函数推断会把它注入进来，导致只监听 HTTP span。
        // NodeSpanSource 包装让这种注入在类型上不可能，这里再钉一次注册方式。
        services.AddSingleton(_ => new NodeSpanBuffer());
        // 必须由宿主启动时解析一次：单例是惰性的，只 AddSingleton 不 AddHostedService 的话，
        // 监听器要等到第一个诊断请求才注册，之前的 span 全部丢失（真后端冒烟抓到的坑）。
        services.AddHostedService<NodeSpanTelemetryHostedService>();
        services.AddSingleton<ObservabilityRuntime>();
        services.AddSingleton<FieldObservabilityService>();

        // 设备监视推送（2026-11-12）：单例保存订阅数，后台每秒采集一次描述符，
        // 内容变化才广播。没有订阅者时不做序列化。
        services.AddSingleton<MonitorSubscriptions>();
        services.AddSingleton<MonitorSnapshotReader>();
        services.AddHostedService<MonitorBroadcastService>();
        services.AddSingleton<VisionNodeDispatcher>();
        services.AddSingleton<VisionNodeRuntime>();
        services.AddSingleton<VisionPipelineExecutor>();
        services.AddSingleton<VisionWorkflowCompiler>();
        services.AddSingleton(sp => new WorkflowPlanCache(
            sp.GetRequiredService<VisionWorkflowCompiler>(),
            sp.GetRequiredService<WorkflowCore.Interface.IDefinitionLoader>(),
            sp.GetRequiredService<WorkflowCore.Interface.IWorkflowRegistry>(),
            sp.GetRequiredService<VisionNodeRegistry>(),
            configuration.GetValue("WorkflowPlanCache:Capacity", 128)));
        services.AddTransient<VisionNodeStep>();
        services.AddTransient<VisionPipelineStep>();
        // 通用循环（flow.while / flow.repeat / flow.break）的迭代步：由编译器生成，需可被 DI 解析。
        services.AddTransient<VisionLoopStep>();
        services.AddTransient<VisionForEachCompletionStep>();
        // R10：统一运行边界的原始异常日志观察者——用户侧结果只保留简洁诊断，日志保留完整异常链。
        services.AddSingleton<IVisionRunExceptionObserver, VisionRunExceptionLogObserver>();
        services.AddTransient<WorkflowCoreVisionRunner>();
        services.AddTransient<ModuleAwareVisionWorkflowRunner>();
        services.AddTransient<IVisionWorkflowRunner>(sp => sp.GetRequiredService<ModuleAwareVisionWorkflowRunner>());
        services.AddSingleton<WorkflowDebugSessionService>();
        services.AddSingleton<DebugSessionService>();
        return services;
    }

    internal static IServiceCollection AddVisionWorkflowAndProductionServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddSingleton<RunStore>();
        services.AddSingleton<WorkflowStore>();
        services.AddSingleton<UpgradeCompatibilityService>();
        services.AddSingleton<RecipeParameterStore>(sp => new RecipeParameterStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<JobStore>(sp => new JobStore(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<RecipeParameterStore>()));
        services.AddSingleton<ProductRecipeStore>(sp => new ProductRecipeStore(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<JobStore>()));
        services.AddSingleton<WorkflowModuleStore>(sp => new WorkflowModuleStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<WorkflowModuleExpander>();
        services.AddSingleton<WorkflowModuleAuthoringService>();
        services.AddSingleton<RuntimeDependencyManifestService>();
        services.AddSingleton<ModelPackageService>();
        services.AddSingleton<ParameterTuningService>();
        services.AddSingleton<ParameterHistoryStore>();
        services.AddSingleton<ResultLockStore>();
        services.AddSingleton<ProductionRuntimeConfigStore>();
        services.AddSingleton<OperatorLayoutStore>();
        services.AddSingleton<OperatorHandoffNoteStore>(sp =>
            new OperatorHandoffNoteStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<RecipeRolloutService>(sp => new RecipeRolloutService(
            sp.GetRequiredService<IOptions<ProductionFleetOptions>>(),
            sp.GetRequiredService<JobStore>(),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddOptions<ProductionFleetOptions>().Bind(configuration.GetSection("ProductionFleet"))
            .Validate(options => options.IsValid(), "ProductionFleet requires unique station IDs, valid station URLs, read tokens and complete version targets.")
            .ValidateOnStart();
        services.AddSingleton(TimeProvider.System);
        services.AddHttpClient(ProductionFleet.HttpClientName, client => client.MaxResponseContentBufferSize = 16 * 1024)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false });
        services.AddSingleton<ProductionFleet>();
        services.AddHostedService(sp => sp.GetRequiredService<ProductionFleet>());
        services.AddSingleton<ProductionPtpDriftGuardService>();
        services.AddSingleton<ProductionSynchronizationHealthGuardService>();
        // F01/F02：设备动作安全状态的持久化（副作用故障标记 + 锁定清单跨重启保留）。
        services.AddSingleton<DeviceActionSafetyStore>();
        // R01：手动/临时运行的动作意图（独立文件）与统一动作授权闸门。
        services.AddSingleton<ManualActionIntentStore>();
        services.AddSingleton<DeviceActionAuthorizationService>();
        services.AddSingleton<ProductionRuntimeService>();
        services.AddSingleton<ProductionOperatorConsoleService>();
        return services;
    }

    /// <summary>
    /// AI 视觉调试助手（第 6 项）：默认本地规则引擎 + 可选本地/云端 OpenAI 兼容模型。
    /// AI 模块全部按需解析，离线不影响原有生产功能。
    /// </summary>
    internal static IServiceCollection AddVisionAi(
        this IServiceCollection services,
        IConfiguration configuration,
        string dataRoot)
    {
        services.AddHttpClient("ai", client => client.Timeout = TimeSpan.FromSeconds(30));
        services.AddSingleton(sp =>
        {
            var options = configuration.GetSection("Ai").Get<AiProviderOptions>() ?? new AiProviderOptions();
            var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient("ai");
            return new AiProviderRegistry(options, httpClient);
        });
        var maxRecords = configuration.GetValue("Ai:Knowledge:MaxSuggestionRecords", 500);
        services.AddSingleton(_ => new AiSuggestionStore(
            Path.Combine(dataRoot, "ai", "suggestions.json"), maxRecords));
        services.AddSingleton(_ => new AiInvocationAuditStore(
            Path.Combine(dataRoot, "ai", "invocation-traces.json"),
            configuration.GetValue("Ai:Audit:MaxTraceRecords", 1000)));
        services.AddSingleton<VisionStudio.AI.Abstractions.IAiInvocationAuditor>(sp => sp.GetRequiredService<AiInvocationAuditStore>());
        services.AddSingleton(_ => new AiCaseMemoryStore(
            Path.Combine(dataRoot, "ai", "case-memory.json"),
            configuration.GetValue("Ai:CaseMemory:MaxRecords", 1000)));
        services.AddSingleton(_ => new VisionStudio.Api.AI.AiModificationPlanStore(
            Path.Combine(dataRoot, "ai", "modification-plans.json"),
            configuration.GetValue("Ai:Plans:MaxPlanRecords", 500)));
        services.AddSingleton<VisionStudio.Api.AI.AiSafetyGuard>();
        services.AddSingleton<VisionStudio.Api.AI.AiRegressionRunner>();
        services.AddSingleton<VisionStudio.Api.AI.AiModificationPlanService>();
        services.AddSingleton<VisionStudio.Api.AI.AiInvestigationAgentService>();
        services.AddSingleton<VisionStudio.Api.AI.AiWorkflowRefactorService>();
        services.AddSingleton<VisionStudio.Api.AI.OpticalAiAdvisorService>();
        services.AddSingleton<VisionStudio.Api.AI.ScriptAiAssistantService>();
        services.AddSingleton<VisionStudio.Api.AI.GovernanceAiService>();
        services.AddSingleton<VisionStudio.Api.AI.SpcAiAnalysisService>();
        services.AddSingleton<VisionStudio.Api.AI.CalibrationAiAdvisorService>();
        services.AddSingleton<VisionStudio.Api.AI.MetrologyAiService>();
        services.AddSingleton<VisionStudio.Api.AI.OperationsAiService>();
        services.AddSingleton<VisionStudio.Api.AI.CameraSyncAiService>();
        services.AddSingleton<VisionStudio.Api.AI.UpgradeCompatibilityAiService>();
        services.AddSingleton<VisionStudio.Api.AI.FieldDiagnosticsAiService>();
        services.AddSingleton<VisionStudio.Api.AI.DeliveryRiskAiService>();
        services.AddSingleton<VisionStudio.Api.AI.AcceptanceBenchmarkAiService>();
        services.AddSingleton<VisionStudio.Api.AI.RobotHandshakeAiService>();
        services.AddSingleton<VisionStudio.Api.AI.DatasetMediaAiService>();
        services.AddSingleton<VisionStudio.Api.AI.TemplateOcrAiService>();
        services.AddSingleton<VisionStudio.Api.AI.ReplayShadowAiService>();
        services.AddSingleton<VisionStudio.Api.AI.SecurityGovernanceAiService>();
        services.AddSingleton<VisionStudio.Api.AI.TemplateModuleAiService>();
        services.AddSingleton<VisionStudio.Api.AI.NotificationAiService>();
        services.AddSingleton<VisionStudio.Api.AI.AiCasePromotionService>();
        services.AddSingleton<DiagnosticNarrator>();
        services.AddSingleton(_ => new NodeTuningAdvisorRegistry());
        services.AddSingleton<NaturalLanguageWorkflowBuilder>();
        services.AddSingleton<VisionStudio.Api.AI.AiAssistantService>();
        services.AddSingleton(_ => new VisionStudio.Api.AI.SolutionProposalStore(
            Path.Combine(dataRoot, "ai", "solutions")));
        services.AddSingleton<VisionStudio.Api.AI.SolutionProposalSessionService>();
        services.AddSingleton(_ => new VisionStudio.Optimization.OptimizationHistoryStore(
            Path.Combine(dataRoot, "optimization"),
            configuration.GetValue("Ai:Optimization:MaxSessionRecords", 200)));
        services.AddSingleton<OptimizationSessionService>();
        services.AddSingleton<VisionStudio.AI.RootCause.RootCauseAnalysisService>();
        services.AddSingleton<VisionStudio.Api.Diagnostics.VisionSystemHealthMonitor>();
        services.AddSingleton<VisionStudio.Api.Shadow.ShadowDisagreementStore>();
        services.AddSingleton<VisionStudio.Api.Shadow.ShadowRunService>();
        return services;
    }
}
