using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Modules.Plugin;

public sealed class PluginApplicationService(
    PluginManager plugins,
    PluginPackageService packages,
    PluginAssemblyAllowlist allowlist,
    PluginBenchmarkStore benchmarkStore,
    PluginPerformanceBenchmarkService benchmarkService,
    PluginWorkerSupervisor pluginWorkers,
    ScriptWorkerSupervisor scriptWorkers,
    ProductionRuntimeService production,
    TaskStatusService tasks,
    PluginValidator validator)
{
    // --- Plugin Registry ---

    public IReadOnlyList<PluginLoadInfo> ListPlugins() => plugins.Plugins;
    public PluginSdkInfo GetSdkInfo() => plugins.SdkInfo;

    public PluginRescanResult RescanPlugins()
    {
        validator.EnsureProductionUnlocked(
            production.AnyStationProductionLocked,
            "Stop Production Runtime before rescanning plugin packages. V0.59 can discover new packages at runtime but never mutates the active plugin registry while Production is locked.");
        return plugins.Rescan();
    }

    // --- Plugin Packages & Publishers & Allowlist ---

    public IReadOnlyList<PluginPackageVersionInfo> ListPackages() => packages.ListPackages();
    public IReadOnlyList<TrustedPluginPublisher> ListTrustedPublishers() => packages.ListTrustedPublishers();

    public async Task<PluginPackagePreflightResult> PreflightPackageAsync(HttpRequest request, CancellationToken ct)
    {
        var (bytes, fileName) = await ReadSinglePackageFileAsync(request, ct);
        return await packages.PreflightAsync(bytes, fileName, ct);
    }

    public async Task<PluginPackageInstallResult> InstallPackageAsync(
        HttpRequest request,
        HttpContext http,
        string installer,
        CancellationToken ct)
    {
        validator.EnsureProductionUnlocked(
            production.AnyStationProductionLocked,
            "Stop Production Runtime before installing or activating plugin packages.");
        var (bytes, fileName) = await ReadSinglePackageFileAsync(request, ct);
        return await tasks.TrackAsync("plugin.install", http, fileName, async () =>
        {
            var installResult = await packages.InstallAsync(bytes, fileName, installer, ct);
            if (installResult.ActivatedImmediately)
                plugins.Rescan();
            return installResult;
        }, ct);
    }

    public PluginPackageSelectionResult SelectPackageVersion(string id, string version)
    {
        validator.EnsureProductionUnlocked(
            production.AnyStationProductionLocked,
            "Stop Production Runtime before selecting a plugin package version.");
        var result = packages.SelectVersion(id, version);
        if (!result.RestartRequired)
            plugins.Rescan();
        return result;
    }

    public PluginPackageSelectionResult RollbackPackage(string id, string? targetVersion)
    {
        validator.EnsureProductionUnlocked(
            production.AnyStationProductionLocked,
            "Stop Production Runtime before staging a plugin rollback.");
        return packages.Rollback(id, targetVersion);
    }

    public void RemovePackageVersion(string id, string version)
    {
        validator.EnsureProductionUnlocked(
            production.AnyStationProductionLocked,
            "Stop Production Runtime before removing an installed plugin version.");
        packages.RemoveVersion(id, version);
    }

    public async Task<TrustedPluginPublisher> TrustPublisherAsync(HttpRequest request, CancellationToken ct)
    {
        if (!request.HasFormContentType)
            throw new ApiValidationException("Publisher trust import requires multipart/form-data.");
        var form = await request.ReadFormAsync(ct);
        if (form.Files.Count != 1)
            throw new ApiValidationException("Exactly one X.509 certificate file is required.");
        var file = form.Files[0];
        validator.ValidateCertificateFile(file.Length);
        await using var stream = file.OpenReadStream();
        using var output = new MemoryStream();
        await stream.CopyToAsync(output, ct);
        return packages.TrustPublisher(output.ToArray(), form["displayName"].ToString());
    }

    public void RemoveTrustedPublisher(string thumbprint)
        => packages.RemoveTrustedPublisher(thumbprint);

    public IReadOnlyList<PluginAssemblyAllowEntry> ListAllowlist() => allowlist.List();

    public PluginAssemblyAllowEntry AllowAssembly(PluginAssemblyAllowRequest request, string actor)
        => allowlist.Allow(request.PluginId, request.Version, request.AssemblySha256, actor, request.Source ?? "api");

    public bool RevokeAllowlistEntry(string pluginId, string? version, string assemblySha256)
        => allowlist.Revoke(pluginId, version, assemblySha256);

    // --- Plugin Benchmarks ---

    public Task<IReadOnlyList<PluginBenchmarkRun>> ListBenchmarksAsync(string? pluginId, CancellationToken ct)
        => benchmarkStore.ListAsync(pluginId, ct);

    public Task<PluginBenchmarkRun> StartBenchmarkAsync(StartPluginBenchmarkRequest request, CancellationToken ct)
        => benchmarkService.StartAsync(request, ct);

    public Task<PluginBenchmarkRun> GetBenchmarkAsync(string runId, CancellationToken ct)
        => benchmarkStore.GetAsync(runId, true, ct);

    public async Task<PluginBenchmarkCiSpec> GetBenchmarkCiSpecAsync(string runId, CancellationToken ct)
    {
        var run = await benchmarkStore.GetAsync(runId, true, ct);
        return PluginBenchmarkCiSpec.FromBaseline(run);
    }

    public Task CancelBenchmarkAsync(string runId, CancellationToken ct)
        => benchmarkService.CancelAsync(runId, ct);

    // --- Plugin Workers & Script Workers ---

    public IReadOnlyList<PluginWorkerStatus> ListPluginWorkers() => pluginWorkers.Status;
    public IReadOnlyList<PluginWorkerPerformanceProfile> ListPluginWorkerPerformance() => pluginWorkers.Performance;

    public async Task<PluginWorkerStatus> RestartPluginWorkerAsync(string pluginId, CancellationToken ct)
    {
        validator.EnsureProductionUnlocked(
            production.AnyStationProductionLocked,
            "Stop Production Runtime before restarting a plugin worker.");
        try { return await pluginWorkers.RestartAsync(pluginId, ct); }
        catch (KeyNotFoundException ex) { throw new ApiNotFoundException(ex.Message); }
    }

    public PluginWorkerPerformanceProfile ResetPluginWorkerPerformance(string pluginId)
    {
        try { return pluginWorkers.ResetPerformance(pluginId); }
        catch (KeyNotFoundException ex) { throw new ApiNotFoundException(ex.Message); }
    }

    public PluginWorkerStatus GetScriptWorkerStatus() => scriptWorkers.Status;

    public async Task<PluginWorkerStatus> RestartScriptWorkerAsync(CancellationToken ct)
    {
        await scriptWorkers.RestartAsync(ct);
        return scriptWorkers.Status;
    }

    private async Task<(byte[] Bytes, string FileName)> ReadSinglePackageFileAsync(HttpRequest request, CancellationToken ct)
    {
        if (!request.HasFormContentType)
            throw new ApiValidationException("Plugin package request requires multipart/form-data.");
        var form = await request.ReadFormAsync(ct);
        if (form.Files.Count != 1)
            throw new ApiValidationException("Exactly one .vspkg file is required.");
        var file = form.Files[0];
        validator.ValidatePackageFile(file.FileName, file.Length);
        await using var stream = file.OpenReadStream();
        using var output = new MemoryStream();
        await stream.CopyToAsync(output, ct);
        return (output.ToArray(), file.FileName);
    }
}
