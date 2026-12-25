using Microsoft.Extensions.Options;
using VisionStudio.Abstractions;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Media;
using VisionStudio.Api.Metrology;
using VisionStudio.Api.Provenance;
using VisionStudio.Api.Spc;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Engine;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Api.Hosting;

internal static class StorageAndTraceServiceRegistration
{
    internal static IServiceCollection AddVisionStorageAndMaintenance(
        this IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        string dataRoot)
    {
        services.Configure<TraceRetentionOptions>(configuration.GetSection("TraceRetention"));
        services.AddOptions<ProductionTraceOptions>().Bind(configuration.GetSection("ProductionTrace"))
            .Validate(o => o.QueueCapacity is >= 1 and <= 1024 && o.MaxRawArtifactBytesPerRun > 0, "Invalid production trace queue limits.")
            .ValidateOnStart();
        services.Configure<StorageMaintenanceOptions>(configuration.GetSection("Storage"));
        services.Configure<StorageTieringOptions>(configuration.GetSection("Storage:Tiering"));
        services.Configure<ExternalStorageOptions>(configuration.GetSection("Storage:External"));
        services.Configure<AutoBackupOptions>(configuration.GetSection("Storage:AutoBackup"));
        services.Configure<VendorProvenanceOptions>(configuration.GetSection("VendorProvenance"));
        services.Configure<CameraAdapterOptions>(configuration.GetSection("CameraAdapters"));
        services.Configure<PluginPackageOptions>(configuration.GetSection("PluginPackages"));
        // 插件 DLL SHA-256 白名单与信任发布者共用同一数据根；安装与运行时加载读取同一份判定。
        services.AddSingleton(sp =>
        {
            var host = sp.GetRequiredService<IWebHostEnvironment>();
            var config = sp.GetRequiredService<IConfiguration>();
            var path = Path.Combine(VisionStudioDataRoot.Resolve(host.ContentRootPath, config), "plugin-trust", "allowed-assemblies.json");
            var strict = sp.GetRequiredService<IOptions<PluginPackageOptions>>().Value.RequireAssemblyAllowlist;
            return new PluginAssemblyAllowlist(path, strict);
        });

        services.AddSingleton<SqliteMetadataDatabase>();
        // 启动即完成建库/迁移，运行期连接只走已初始化的快路径。
        services.AddHostedService<SqliteMetadataDatabaseBootstrapService>();
        services.AddSingleton<IVisionStudioDbFactory, VisionStudioDbFactory>();
        // 结果落库：output.database 节点通过 IResultRecordStore 写 result_records 表（migration 23）。
        services.AddSingleton<IResultRecordStore>(sp => new SqliteResultRecordStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        // SPC 看板读同一张表：数据集汇总 + 数值序列，不引入第二套存储（2026-11-23）。
        services.AddSingleton<SpcSeriesReader>(sp => new SpcSeriesReader(sp.GetRequiredService<IVisionStudioDbFactory>()));
        // 计量中心（2026-12）：试验记录落 SQLite，报告从原始样本重算，不接受前端缓存作为验收证据。
        services.AddSingleton<MetrologyStudyStore>(sp => new MetrologyStudyStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<MetrologyStudyService>();

        // 跨轮计数：value.counter 通过 IRunCounterStore 记住 total/pass/fail。
        // 单例是硬要求，否则每次解析执行器都会得到一份新状态，"连续 NG"永远停在 1。
        // 2026-10-29：进程内状态由 RunCounterPersistence 每 5s 落盘到 data/runtime/counters.json，
        // 并在启动时恢复；节点侧不再有 static 兜底（没注册就显式报错）。
        services.AddSingleton<InMemoryRunCounterStore>();
        services.AddSingleton<IRunCounterStore>(provider => provider.GetRequiredService<InMemoryRunCounterStore>());
        services.AddSingleton<IDurableRunCounterStore>(sp => new SqliteDurableRunCounterStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<IRunCounterSnapshotFlusher, RunCounterSnapshotFlusher>();
        var counterWalPath = Path.Combine(dataRoot, "runtime", "counters.wal");
        services.AddSingleton(sp => new RunCounterWal(counterWalPath));
        services.AddSingleton<IRunCounterWal>(sp => sp.GetRequiredService<RunCounterWal>());
        services.AddSingleton<LegacyStorageMigrationService>(sp => new LegacyStorageMigrationService(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<IWebHostEnvironment>(),
            sp.GetRequiredService<ILogger<LegacyStorageMigrationService>>()));
        // F03：失败锁持久化到数据根——重启后仍保留，直到受控恢复入口（或人工）完成核对后解除；
        // 纯内存的旧实现重启即丢锁，半恢复的主机会在多实例资产不一致的状态下放行写入。
        // Q08：同一目录下另存两个标记——restore-transaction.json（恢复中途被终止 → 启动即锁）；
        // 与 restart-pending.json（恢复成功但未重启 → 业务 503 直到重启）。
        // Q01（2026-10-13 审查）：同时识别旧版离线 CLI 的 .visionstudio-restore-intent.json
        // （现场可能残留；与 restore-transaction.json 同一判定语义），并登记跨进程维护活跃标记
        // maintenance-active.json（Q04：与离线 CLI 的维护互斥）。
        var maintenanceDir = Path.Combine(dataRoot, ".storage-maintenance");
        services.AddSingleton(sp => new StorageMaintenanceCoordinator(
            Path.Combine(maintenanceDir, "failure-lock.json"),
            sp.GetRequiredService<ILogger<StorageMaintenanceCoordinator>>(),
            Path.Combine(maintenanceDir, "restart-pending.json"),
            Path.Combine(maintenanceDir, "restore-transaction.json"),
            Path.Combine(dataRoot, ".visionstudio-restore-intent.json"),
            Path.Combine(maintenanceDir, "maintenance-active.json")));
        services.AddSingleton<IArtifactObjectStore, LocalFilesystemArtifactObjectStore>();
        services.AddSingleton<IExternalTraceSink, NoOpExternalTraceSink>();
        services.AddSingleton<ArtifactTieringService>();
        services.AddSingleton<StorageCapacityService>();
        services.AddSingleton<StorageBackupService>();
        services.AddSingleton<AutoBackupService>();
        return services;
    }

    internal static IServiceCollection AddVisionTraceAndDataServices(this IServiceCollection services)
    {
        services.AddSingleton<TraceabilityStore>(sp => new TraceabilityStore(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<IWebHostEnvironment>(),
            sp.GetRequiredService<IOptionsMonitor<TraceRetentionOptions>>(),
            sp.GetRequiredService<StorageCapacityService>(),
            sp.GetRequiredService<StorageMaintenanceCoordinator>(),
            sp.GetRequiredService<ArtifactTieringService>(),
            sp.GetRequiredService<IExternalTraceSink>()));
        services.AddSingleton<RunTraceRecorder>();
        services.AddSingleton<TraceFileIndexService>();
        services.AddSingleton<TraceIntegrityService>();
        services.AddSingleton<TraceDebugPackageService>();
        services.AddSingleton<TraceArchiveService>();
        services.AddSingleton<RunObservabilityService>(sp => new RunObservabilityService(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<TraceabilityStore>()));
        services.AddSingleton<TraceAnalysisService>(sp => new TraceAnalysisService(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<TraceabilityStore>(),
            sp.GetRequiredService<RunObservabilityService>()));
        services.AddSingleton<InvestigationCaseService>(sp => new InvestigationCaseService(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<TraceabilityStore>(),
            sp.GetRequiredService<TraceAnalysisService>()));
        services.AddSingleton<OfflineReplayService>();
        services.AddSingleton<DatasetValidationStore>(sp => new DatasetValidationStore(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<TraceabilityStore>(),
            sp.GetRequiredService<MediaLibraryService>()));
        services.AddSingleton<DatasetValidationService>();
        services.AddSingleton<AlarmStore>(sp => new AlarmStore(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<IWebHostEnvironment>(),
            sp.GetRequiredService<ILogger<AlarmStore>>()));
        services.AddSingleton<CalibrationWorkspaceService>();
        services.AddSingleton<CameraIntrinsicAssetStore>(sp => new CameraIntrinsicAssetStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<HandEyeCalibrationAssetStore>(sp => new HandEyeCalibrationAssetStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<HandEye3DCalibrationAssetStore>(sp => new HandEye3DCalibrationAssetStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<AssetStore>(sp => new AssetStore(sp.GetRequiredService<IVisionStudioDbFactory>()));
        services.AddSingleton<ShapeModelAssetStore>();
        services.AddSingleton<TemplateAssetStore>();
        services.AddSingleton<ShapeModelAssetExtraction>();
        services.AddSingleton<ShapeModelAssetGc>(sp => new ShapeModelAssetGc(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<WorkflowStore>()));
        services.AddSingleton<ShapeModelAssetPackageService>();
        services.AddSingleton<VisionStudio.Abstractions.IModelAssetSource, ShapeModelAssetSource>();
        services.AddSingleton<CalibrationWizardSolvers>();
        services.AddSingleton<CalibrationWizardAssetStores>();
        services.AddSingleton<CalibrationWizardService>();
        services.AddSingleton<CalibrationAssetStore>(sp => new CalibrationAssetStore(
            sp.GetRequiredService<IVisionStudioDbFactory>(),
            sp.GetRequiredService<CalibrationWorkspaceService>()));
        services.AddSingleton<ICalibrationPointProvider, VirtualCalibrationPointProvider>();
        return services;
    }
}
