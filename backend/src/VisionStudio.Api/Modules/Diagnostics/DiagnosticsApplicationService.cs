using VisionStudio.Abstractions;
using VisionStudio.Api.Diagnostics;
using VisionStudio.Api.Hosting;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Engine.Diagnostics;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Api.Modules.Diagnostics;

public sealed class DiagnosticsApplicationService(
    DiagnosticsCenterService diagnostics,
    VisionSystemHealthMonitor health,
    RunCounterPersistence persistence,
    NodeDurationStatistics statistics,
    NodeSpanBuffer spans,
    DeploymentPreflightService preflight,
    DiagnosticBundleService bundle,
    FieldDiagnosticPackageService fieldPackage,
    FieldReproPackageService reproPackage,
    RollingFileLoggerProvider logs,
    FieldObservabilityService fieldObservability,
    FileNotificationCredentialStore notificationStore,
    DiagnosticsValidator validator)
{
    public DiagnosticsSummary GetSummary() => diagnostics.Summary();
    public VisionSystemHealthDashboard EvaluateVisionHealth() => health.Evaluate();
    public VisionSystemHealthDashboard EvaluateVisionHealth(VisionHealthEvaluationRequest request) => health.Evaluate(request);
    public IReadOnlyList<AssetHealthSnapshot> GetAssets() => diagnostics.Assets();
    public IReadOnlyList<AssetEventEnvelope> GetEvents(int? take, AssetKind? kind, string? assetId)
        => diagnostics.Events(take ?? 200, kind, assetId);
    public RunCounterPersistenceStatus GetRunCounters() => persistence.Status();
    public IReadOnlyList<NodeDurationStatistic> GetNodeDurations() => statistics.Snapshot();
    public NodeSpanSnapshot GetNodeSpans(int? recent) => spans.Snapshot(validator.ClampSpanRecent(recent));
    public DeploymentPreflightReport RunPreflight(bool? probeBrowserVersion, string? ntpServer)
        => preflight.Run(probeBrowserVersion ?? false, ntpServer);
    public Task<byte[]> CreateBundleAsync(CancellationToken ct) => bundle.CreateAsync(ct);
    public Task<(byte[] Bytes, FieldDiagnosticAnalysis Analysis)> CreateFieldPackageAsync(FieldDiagnosticPackageRequest? request, CancellationToken ct)
        => fieldPackage.CreateAsync(request, ct);
    public Task<(byte[] Bytes, string RunId)> CreateReproPackageAsync(FieldReproPackageRequest? request, CancellationToken ct)
        => reproPackage.CreateAsync(request, ct);
    public LogLevelConfiguration GetLogLevel() => logs.GetConfiguration();
    public LogLevelConfiguration UpdateLogLevel(UpdateLogLevelRequest request) => logs.UpdateConfiguration(request);

    public Task<FieldObservabilityReport> GetFieldObservabilityAsync(int? take, CancellationToken ct)
        => fieldObservability.GetAsync(take ?? 100, ct);
    public Task<ResultTraceChain> GetObservabilityTraceAsync(string runId, CancellationToken ct)
        => fieldObservability.GetTraceChainAsync(runId, ct);

    public async Task<IReadOnlyList<NotificationCredentialSummary>> ListNotificationCredentialsAsync(CancellationToken ct)
        => (await notificationStore.ListAsync(ct)).Select(ToSummary).ToArray();

    public async Task<NotificationCredentialSummary> UpsertNotificationCredentialAsync(NotificationCredentialRequest request, CancellationToken ct)
    {
        validator.ValidateNotificationCredential(request);
        var credential = await notificationStore.UpsertAsync(request.Name, request.Kind, request.Url, request.User, request.Secret, ct);
        return ToSummary(credential);
    }

    public Task<bool> DeleteNotificationCredentialAsync(string name, CancellationToken ct)
        => notificationStore.DeleteAsync(name, ct);

    private static NotificationCredentialSummary ToSummary(NotificationCredential credential)
        => new(credential.Name, credential.Kind, credential.User,
            HasUrl: !string.IsNullOrEmpty(credential.Url), HasSecret: !string.IsNullOrEmpty(credential.Secret),
            credential.UpdatedAt);
}
