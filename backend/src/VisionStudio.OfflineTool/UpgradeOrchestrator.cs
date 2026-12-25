using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace VisionStudio.OfflineTool;

public sealed record UpgradeExecutionOptions(
    string BundleDir,
    string InstallDir,
    string DataRoot,
    string? BaseUrl = null,
    string? ServiceToken = null,
    string? TrustedThumbprint = null,
    bool AllowUnsigned = false,
    bool RequireAssemblyAllowlist = false,
    bool IncludeMediaInBackup = false,
    bool IncludeArtifactsInBackup = false,
    int MinFreeMb = 512,
    int HealthTimeoutSeconds = 90,
    bool CheckFrontend = true,
    bool CheckAuth401 = false,
    bool AllowDowngrade = false,
    string? StopCommand = null,
    string? StartCommand = null,
    Action? StopHook = null,
    Action? StartHook = null,
    Action? PostSwapFaultInjector = null);

public static class UpgradeOrchestrator
{
    public static PreflightCheckResult RunPreflight(
        string? bundleDir,
        string installDir,
        string dataRoot,
        string? baseUrl = null,
        string? serviceToken = null,
        string? trustedThumbprint = null,
        bool allowUnsigned = false,
        bool requireAssemblyAllowlist = false,
        int minFreeMb = 512,
        bool allowDowngrade = false)
    {
        var steps = new List<PreflightStepResult>();
        var fullInstall = Path.GetFullPath(installDir);
        var fullData = Path.GetFullPath(dataRoot);

        // 1) Path separation guard (Q03)
        var pathOk = CheckPathsSeparated(fullInstall, fullData, out var pathDetail);
        steps.Add(new PreflightStepResult("PathSeparation", pathOk, true, pathDetail));

        // 2) Bundle integrity + signature + SBOM + anti-rollback + component manifest
        ReleaseManifest? parsedManifest = null;
        if (!string.IsNullOrWhiteSpace(bundleDir))
        {
            var fullBundle = Path.GetFullPath(bundleDir);
            var sig = IntegrityAndSigning.VerifyDirectorySignature(fullBundle, trustedThumbprint, allowUnsigned);
            steps.Add(new PreflightStepResult(
                "BundleIntegrityAndSignature",
                sig.Valid && sig.Trusted,
                true,
                sig.Error ?? $"Verified {sig.Checksums.VerifiedFiles} file(s); signed={sig.Signed}; thumbprint={sig.Thumbprint ?? "none"}."));

            var manifestPath = Path.Combine(fullBundle, "manifest.json");
            if (File.Exists(manifestPath))
            {
                try
                {
                    parsedManifest = JsonSerializer.Deserialize<ReleaseManifest>(File.ReadAllBytes(manifestPath), OfflineJson.Options);
                    var appRoot = Directory.Exists(Path.Combine(fullBundle, "app")) ? Path.Combine(fullBundle, "app") : fullBundle;
                    var missing = (parsedManifest?.RequiredAssets ?? [])
                        .Where(a => !File.Exists(Path.Combine(appRoot, a.Replace('/', Path.DirectorySeparatorChar))))
                        .ToArray();
                    steps.Add(new PreflightStepResult(
                        "ReleaseManifestAssets",
                        parsedManifest is not null && missing.Length == 0,
                        true,
                        missing.Length == 0 ? $"Release manifest v{parsedManifest?.Version} assets complete." : $"Missing required assets: {string.Join(", ", missing)}"));

                    if (parsedManifest?.Components is { Count: > 0 } comps)
                    {
                        var compSummary = string.Join(", ", comps.Take(6).Select(c => $"{c.Name}={c.Version}"));
                        steps.Add(new PreflightStepResult("ComponentManifest", true, false, $"Components ({comps.Count}): {compSummary}"));
                    }
                }
                catch (Exception ex) when (ex is JsonException or IOException)
                {
                    steps.Add(new PreflightStepResult("ReleaseManifestAssets", false, true, $"Invalid manifest.json: {ex.Message}"));
                }
            }
            else
            {
                steps.Add(new PreflightStepResult("ReleaseManifestAssets", false, true, "manifest.json is missing from offline bundle."));
            }

            // Anti-rollback version policy
            var currentInstalledVer = ReadVersionFromBuildInfo(fullInstall);
            var floor = ReadVersionFloor(fullData);
            var effectiveFloorVer = MaxSemVer(currentInstalledVer, floor?.HighestVersion);
            if (parsedManifest is not null && !string.IsNullOrWhiteSpace(effectiveFloorVer))
            {
                var cmp = CompareSemVer(parsedManifest.Version, effectiveFloorVer);
                var versionOk = cmp >= 0 || allowDowngrade;
                var detail = cmp >= 0
                    ? $"Target v{parsedManifest.Version} >= floor v{effectiveFloorVer}."
                    : allowDowngrade
                        ? $"Target v{parsedManifest.Version} < floor v{effectiveFloorVer} (explicit --allow-downgrade override)."
                        : $"Anti-rollback blocked downgrade from v{effectiveFloorVer} to v{parsedManifest.Version}.";
                steps.Add(new PreflightStepResult("AntiRollbackVersion", versionOk, true, detail));
            }
            else
            {
                steps.Add(new PreflightStepResult("AntiRollbackVersion", true, false, "No prior version floor recorded; anti-rollback check passed."));
            }

            var sbomPath = Path.Combine(fullBundle, "sbom.cdx.json");
            var (sbomOk, compCount, sbomErr) = SbomGenerator.VerifyCycloneDx(sbomPath);
            steps.Add(new PreflightStepResult("SbomCheck", sbomOk, true, sbomOk ? $"CycloneDX SBOM verified ({compCount} components)." : sbomErr!));
        }

        // 3) Disk space check
        var installDriveRoot = Path.GetPathRoot(fullInstall);
        var dataDriveRoot = Path.GetPathRoot(fullData);
        var checkedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in new[] { installDriveRoot, dataDriveRoot }.Where(x => !string.IsNullOrWhiteSpace(x)))
        {
            if (!checkedRoots.Add(root!)) continue;
            try
            {
                var drive = new DriveInfo(root!);
                var freeMb = drive.AvailableFreeSpace / (1024L * 1024L);
                var ok = freeMb >= minFreeMb;
                steps.Add(new PreflightStepResult(
                    $"DiskSpace({root})",
                    ok,
                    true,
                    $"Available={freeMb} MiB, Required>={minFreeMb} MiB."));
            }
            catch (Exception ex)
            {
                steps.Add(new PreflightStepResult($"DiskSpace({root})", true, false, $"Disk check skipped: {ex.Message}"));
            }
        }

        // 4) Offline SQLite database check + explicit migration version compatibility
        var liveDb = Path.Combine(fullData, "visionstudio.db");
        if (File.Exists(liveDb))
        {
            try
            {
                var (schemaVer, integrity) = ConfigDataBackup.ValidateSqliteSnapshot(liveDb);
                var ok = string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase);
                steps.Add(new PreflightStepResult("DatabaseIntegrity", ok, true, $"SQLite schema=v{schemaVer}, integrity={integrity}."));

                if (parsedManifest?.TargetDbSchemaVersion is { } targetSchema)
                {
                    var minSchema = parsedManifest.MinDbSchemaVersion ?? 0;
                    var schemaCompat = schemaVer <= targetSchema && schemaVer >= minSchema;
                    var schemaDetail = schemaCompat
                        ? $"Live DB schema v{schemaVer} is compatible with target bundle [v{minSchema}..v{targetSchema}]."
                        : $"Live DB schema v{schemaVer} is incompatible with target bundle [v{minSchema}..v{targetSchema}].";
                    steps.Add(new PreflightStepResult("DatabaseMigrationVersion", schemaCompat, true, schemaDetail));
                }
            }
            catch (Exception ex)
            {
                steps.Add(new PreflightStepResult("DatabaseIntegrity", false, true, $"Database inspection failed: {ex.Message}"));
            }
        }
        else
        {
            steps.Add(new PreflightStepResult("DatabaseIntegrity", true, false, "No existing database at DataRoot (fresh installation)."));
        }

        // 5) Plugin compatibility pre-check
        var pluginReport = PluginCompatibilityChecker.Check(fullInstall, fullData, bundleDir, requireAssemblyAllowlist: requireAssemblyAllowlist);
        steps.Add(new PreflightStepResult(
            "PluginCompatibility",
            pluginReport.IncompatibleCount == 0,
            true,
            $"Checked {pluginReport.TotalPlugins} plugin(s): compatible={pluginReport.CompatibleCount}, incompatible={pluginReport.IncompatibleCount}, warnings={pluginReport.WarningCount}."));

        // 6) Optional running host API preflight (recipe compatibility + production status)
        if (!string.IsNullOrWhiteSpace(baseUrl))
            RunOnlinePreflightStep(baseUrl, serviceToken, steps);

        var passed = steps.Where(s => s.Blocking).All(s => s.Passed);
        return new PreflightCheckResult(DateTimeOffset.UtcNow, passed, steps, pluginReport);
    }

    public static HealthCheckResult RunHealthCheck(
        string baseUrl,
        int timeoutSeconds = 90,
        string? serviceToken = null,
        string? logDir = null,
        bool checkFrontend = true,
        bool checkAuth401 = false)
    {
        var normalizedUrl = baseUrl.TrimEnd('/');
        using var handler = new HttpClientHandler { UseProxy = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

        var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Max(5, timeoutSeconds));
        var attempts = 0;
        var lastStatus = 0;
        string? statusText = null;
        bool? ready = null;
        var healthy = false;
        string? lastError = null;

        while (DateTimeOffset.UtcNow < deadline)
        {
            attempts++;
            try
            {
                var resp = client.GetAsync($"{normalizedUrl}/healthz").GetAwaiter().GetResult();
                lastStatus = (int)resp.StatusCode;
                if (resp.IsSuccessStatusCode)
                {
                    var body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    using var doc = JsonDocument.Parse(body);
                    statusText = doc.RootElement.TryGetProperty("status", out var s) ? s.GetString() : null;
                    ready = doc.RootElement.TryGetProperty("ready", out var r) && r.ValueKind == JsonValueKind.True;
                    if (string.Equals(statusText, "ok", StringComparison.OrdinalIgnoreCase) && ready == true)
                    {
                        healthy = true;
                        break;
                    }
                    lastError = $"status={statusText}, ready={ready}";
                }
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
            }
            Thread.Sleep(500);
        }

        if (!healthy)
            return new HealthCheckResult(false, attempts, lastStatus, statusText, ready, false, null, false, $"Health probe timed out or not ready: {lastError}");

        if (!string.IsNullOrWhiteSpace(serviceToken))
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{normalizedUrl}/api/health");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", serviceToken);
                var apiHealthResp = client.SendAsync(req).GetAwaiter().GetResult();
                if (!apiHealthResp.IsSuccessStatusCode)
                    return new HealthCheckResult(false, attempts, (int)apiHealthResp.StatusCode, statusText, ready, false, null, false, $"/api/health returned HTTP {(int)apiHealthResp.StatusCode}.");
            }
            catch (Exception ex)
            {
                return new HealthCheckResult(false, attempts, lastStatus, statusText, ready, false, null, false, $"/api/health failed: {ex.Message}");
            }
        }

        var frontendOk = true;
        if (checkFrontend)
        {
            try
            {
                var idx = client.GetAsync($"{normalizedUrl}/").GetAwaiter().GetResult();
                var html = idx.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                frontendOk = idx.IsSuccessStatusCode && html.Contains("id=\"root\"", StringComparison.Ordinal);
            }
            catch
            {
                frontendOk = false;
            }
        }

        bool? authOk = null;
        if (checkAuth401)
        {
            try
            {
                var mod = client.GetAsync($"{normalizedUrl}/api/modules").GetAwaiter().GetResult();
                authOk = (int)mod.StatusCode == 401;
            }
            catch
            {
                authOk = false;
            }
        }

        var pluginFail = false;
        if (!string.IsNullOrWhiteSpace(logDir) && Directory.Exists(logDir))
        {
            var latestLog = Directory.EnumerateFiles(logDir, "*.log", SearchOption.TopDirectoryOnly)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (latestLog is not null)
            {
                try
                {
                    var text = File.ReadAllText(latestLog);
                    pluginFail = text.Contains("Failed to load VisionStudio plugin package", StringComparison.Ordinal);
                }
                catch { /* ignore locked log read failure */ }
            }
        }

        var overall = healthy && frontendOk && (authOk ?? true) && !pluginFail;
        var detail = overall
            ? $"Healthy after {attempts} attempt(s) (status={statusText}, ready={ready}, frontend={frontendOk}, pluginFail={pluginFail})."
            : $"Post-upgrade validation failed (healthy={healthy}, frontend={frontendOk}, auth401={authOk}, pluginFail={pluginFail}).";

        return new HealthCheckResult(overall, attempts, lastStatus, statusText, ready, frontendOk, authOk, pluginFail, detail);
    }

    public static OfflineUpgradeReport ExecuteUpgrade(UpgradeExecutionOptions options)
    {
        var upgradeId = $"upg-{DateTimeOffset.UtcNow:yyyyMMddTHHmmssZ}-{Guid.NewGuid().ToString("N")[..8]}";
        var startedAt = DateTimeOffset.UtcNow;
        var fullBundle = Path.GetFullPath(options.BundleDir);
        var fullInstall = Path.GetFullPath(options.InstallDir);
        var fullData = Path.GetFullPath(options.DataRoot);

        var preflight = RunPreflight(
            fullBundle,
            fullInstall,
            fullData,
            options.BaseUrl,
            options.ServiceToken,
            options.TrustedThumbprint,
            options.AllowUnsigned,
            options.RequireAssemblyAllowlist,
            options.MinFreeMb,
            options.AllowDowngrade);

        if (!preflight.Passed)
        {
            var failedReport = new OfflineUpgradeReport(
                upgradeId, startedAt, DateTimeOffset.UtcNow, "PreflightFailed",
                ReadVersionFromManifest(fullBundle), ReadVersionFromBuildInfo(fullInstall),
                fullInstall, fullData, null, false, false,
                "Pre-upgrade check failed; live installation was not modified.", preflight, null, null);
            PersistUpgradeReport(fullData, failedReport);
            return failedReport;
        }

        var previousVersion = ReadVersionFromBuildInfo(fullInstall);
        var targetVersion = ReadVersionFromManifest(fullBundle);
        var backupDir = Path.Combine(fullData, "upgrade-backups", upgradeId);
        string? staging = null;
        var previousDir = fullInstall + ".previous";
        var swapped = false;

        try
        {
            // 1) Stop running host before backup/swap
            InvokeHookOrCommand(options.StopHook, options.StopCommand, "stop host");

            // 2) Independent config + data backup (including SQLite Online Backup)
            ConfigDataBackup.CreateBackup(
                fullData, backupDir, fullInstall,
                includeMedia: options.IncludeMediaInBackup,
                includeArtifacts: options.IncludeArtifactsInBackup);

            // 3) Stage new package
            var appSrc = Directory.Exists(Path.Combine(fullBundle, "app")) ? Path.Combine(fullBundle, "app") : fullBundle;
            staging = fullInstall + ".staging-" + Guid.NewGuid().ToString("N")[..8];
            CopyDirectory(appSrc, staging);
            var toolsSrc = Path.Combine(fullBundle, "tools");
            if (Directory.Exists(toolsSrc))
                CopyDirectory(toolsSrc, Path.Combine(staging, "tools"));

            if (!File.Exists(Path.Combine(staging, "VisionStudio.Api.dll")))
                throw new InvalidOperationException("Staged candidate is missing VisionStudio.Api.dll.");

            // 4) Migrate legacy in-package data if present and external DataRoot is empty
            MigrateLegacyInPackageDataIfNeeded(Path.Combine(fullInstall, "data"), fullData);

            // 5) Transactional directory swap
            SwapPackages(fullInstall, staging, previousDir);
            swapped = true;
            staging = null;

            options.PostSwapFaultInjector?.Invoke();

            // 6) Start new host + post-upgrade health check
            InvokeHookOrCommand(options.StartHook, options.StartCommand, "start host");

            HealthCheckResult? health = null;
            if (!string.IsNullOrWhiteSpace(options.BaseUrl))
            {
                health = RunHealthCheck(
                    options.BaseUrl,
                    options.HealthTimeoutSeconds,
                    options.ServiceToken,
                    Path.Combine(fullData, "logs"),
                    options.CheckFrontend,
                    options.CheckAuth401);
                if (!health.Healthy)
                    throw new InvalidOperationException($"Post-upgrade health check failed: {health.Detail}");
            }

            UpdateVersionFloor(fullData, targetVersion, ReadTargetDbSchemaFromManifest(fullBundle), upgradeId);

            var successReport = new OfflineUpgradeReport(
                upgradeId, startedAt, DateTimeOffset.UtcNow, "Succeeded",
                targetVersion, previousVersion, fullInstall, fullData, backupDir,
                RolledBack: false, RollbackSucceeded: false, Error: null,
                preflight, health, null);
            PersistUpgradeReport(fullData, successReport);
            return successReport;
        }
        catch (Exception ex)
        {
            if (staging is not null && Directory.Exists(staging))
            {
                try { Directory.Delete(staging, recursive: true); } catch { /* best-effort */ }
            }

            var rollbackOk = false;
            HealthCheckResult? rollbackHealth = null;
            if (swapped)
            {
                rollbackOk = TryAutomaticRollback(options, fullInstall, fullData, previousDir, backupDir, out rollbackHealth);
            }
            else if (Directory.Exists(backupDir))
            {
                try
                {
                    InvokeHookOrCommand(options.StartHook, options.StartCommand, "restart previous host after pre-swap failure");
                    rollbackOk = true;
                }
                catch { /* recorded in report */ }
            }

            var report = new OfflineUpgradeReport(
                upgradeId, startedAt, DateTimeOffset.UtcNow,
                rollbackOk ? "RolledBack" : "Failed",
                targetVersion, previousVersion, fullInstall, fullData,
                Directory.Exists(backupDir) ? backupDir : null,
                RolledBack: swapped,
                RollbackSucceeded: rollbackOk,
                Error: ex.Message,
                preflight, null, rollbackHealth);
            PersistUpgradeReport(fullData, report);
            return report;
        }
    }

    public static bool ExecuteManualRollback(
        string installDir,
        string dataRoot,
        string backupDir,
        string? stopCommand = null,
        string? startCommand = null,
        string? baseUrl = null,
        int healthTimeoutSeconds = 90)
    {
        var fullInstall = Path.GetFullPath(installDir);
        var fullData = Path.GetFullPath(dataRoot);
        var previousDir = fullInstall + ".previous";
        if (!Directory.Exists(previousDir))
            throw new DirectoryNotFoundException($"Previous package directory not found: {previousDir}");

        var opts = new UpgradeExecutionOptions(fullInstall, fullInstall, fullData, baseUrl, StopCommand: stopCommand, StartCommand: startCommand, HealthTimeoutSeconds: healthTimeoutSeconds);
        return TryAutomaticRollback(opts, fullInstall, fullData, previousDir, Path.GetFullPath(backupDir), out _);
    }

    private static bool TryAutomaticRollback(
        UpgradeExecutionOptions options,
        string fullInstall,
        string fullData,
        string previousDir,
        string backupDir,
        out HealthCheckResult? rollbackHealth)
    {
        rollbackHealth = null;
        try
        {
            try { InvokeHookOrCommand(options.StopHook, options.StopCommand, "stop failed host"); } catch { /* best-effort */ }

            if (Directory.Exists(previousDir))
            {
                if (Directory.Exists(fullInstall))
                {
                    var failedArchive = $"{fullInstall}.failed-{DateTimeOffset.UtcNow:yyyyMMddTHHmmssZ}";
                    MoveDirectoryWithRetry(fullInstall, failedArchive);
                }
                MoveDirectoryWithRetry(previousDir, fullInstall);
            }

            if (Directory.Exists(backupDir))
                ConfigDataBackup.RestoreBackup(backupDir, fullData, fullInstall, restoreConfig: true, restoreData: true, force: true);

            InvokeHookOrCommand(options.StartHook, options.StartCommand, "start rolled-back host");

            if (!string.IsNullOrWhiteSpace(options.BaseUrl))
            {
                rollbackHealth = RunHealthCheck(
                    options.BaseUrl,
                    options.HealthTimeoutSeconds,
                    options.ServiceToken,
                    Path.Combine(fullData, "logs"),
                    checkFrontend: false,
                    checkAuth401: false);
                return rollbackHealth.Healthy;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void SwapPackages(string fullInstall, string staging, string previousDir)
    {
        if (Directory.Exists(previousDir))
        {
            var archive = $"{previousDir}.archive.{DateTimeOffset.UtcNow:yyyyMMddTHHmmssZ}.{Environment.ProcessId}";
            MoveDirectoryWithRetry(previousDir, archive);
        }

        var movedCurrent = false;
        try
        {
            if (Directory.Exists(fullInstall))
            {
                MoveDirectoryWithRetry(fullInstall, previousDir);
                movedCurrent = true;
            }
            MoveDirectoryWithRetry(staging, fullInstall);
        }
        catch
        {
            if (movedCurrent && Directory.Exists(previousDir) && !Directory.Exists(fullInstall))
                MoveDirectoryWithRetry(previousDir, fullInstall);
            throw;
        }
    }

    private static void MoveDirectoryWithRetry(string source, string destination)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Move(source, destination);
                return;
            }
            catch (Exception ex) when (attempt < 10 && (ex is UnauthorizedAccessException or IOException))
            {
                Thread.Sleep(300);
            }
        }
    }

    private static void MigrateLegacyInPackageDataIfNeeded(string legacyDataDir, string fullDataRoot)
    {
        if (!Directory.Exists(legacyDataDir) || !Directory.EnumerateFileSystemEntries(legacyDataDir).Any())
            return;
        Directory.CreateDirectory(fullDataRoot);
        if (Directory.EnumerateFileSystemEntries(fullDataRoot).Any())
            return;

        var staging = fullDataRoot + ".migrating-" + Guid.NewGuid().ToString("N")[..8];
        CopyDirectory(legacyDataDir, staging);
        File.WriteAllText(Path.Combine(staging, ".legacy-migration.json"), JsonSerializer.Serialize(new { source = legacyDataDir, migratedAt = DateTimeOffset.UtcNow }, OfflineJson.Options));
        if (Directory.Exists(fullDataRoot) && !Directory.EnumerateFileSystemEntries(fullDataRoot).Any())
            Directory.Delete(fullDataRoot, recursive: false);
        Directory.Move(staging, fullDataRoot);
    }

    private static void RunOnlinePreflightStep(string baseUrl, string? serviceToken, List<PreflightStepResult> steps)
    {
        try
        {
            using var handler = new HttpClientHandler { UseProxy = false };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            var healthResp = client.GetAsync($"{baseUrl.TrimEnd('/')}/healthz").GetAwaiter().GetResult();
            if (!healthResp.IsSuccessStatusCode)
            {
                steps.Add(new PreflightStepResult("OnlineHostReachability", true, false, $"Host returned HTTP {(int)healthResp.StatusCode}; continuing offline checks."));
                return;
            }

            if (string.IsNullOrWhiteSpace(serviceToken))
            {
                steps.Add(new PreflightStepResult("OnlineHostReachability", true, false, "Host /healthz reachable (no service token supplied; skipped /api/upgrade/preflight)."));
                return;
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl.TrimEnd('/')}/api/upgrade/preflight");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", serviceToken);
            req.Content = new StringContent("{\"createRollbackPoint\":false,\"persistBundle\":true}", Encoding.UTF8, "application/json");
            var preResp = client.SendAsync(req).GetAwaiter().GetResult();
            var body = preResp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (!preResp.IsSuccessStatusCode)
            {
                steps.Add(new PreflightStepResult("OnlineRecipeCompatibility", false, true, $"POST /api/upgrade/preflight returned HTTP {(int)preResp.StatusCode}: {body}"));
                return;
            }

            using var doc = JsonDocument.Parse(body);
            var blocked = doc.RootElement.GetProperty("recipeCompatibility").GetProperty("blockedCount").GetInt32();
            var needsMig = doc.RootElement.GetProperty("recipeCompatibility").GetProperty("needsMigrationCount").GetInt32();
            steps.Add(new PreflightStepResult(
                "OnlineRecipeCompatibility",
                blocked == 0,
                true,
                $"Online recipe scan: blocked={blocked}, needsMigration={needsMig}."));
        }
        catch (Exception ex)
        {
            steps.Add(new PreflightStepResult("OnlineHostReachability", true, false, $"Host unreachable ({ex.Message}); offline checks remain authoritative."));
        }
    }

    internal static bool CheckPathsSeparated(string installDir, string dataRoot, out string detail)
    {
        var resolvedData = ResolveRealPath(dataRoot);
        var lifecycle = new[] { installDir, installDir + ".previous", installDir + ".staging" };
        foreach (var target in lifecycle)
        {
            var resolvedTarget = ResolveRealPath(target);
            if (PathsOverlap(resolvedData, resolvedTarget))
            {
                detail = $"DataRoot '{resolvedData}' overlaps package lifecycle path '{resolvedTarget}'.";
                return false;
            }
        }
        detail = $"InstallDir='{installDir}' and DataRoot='{resolvedData}' are strictly separated.";
        return true;
    }

    private static string ResolveRealPath(string path)
    {
        var current = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var i = 0; i < 16; i++)
        {
            try
            {
                var info = new DirectoryInfo(current);
                if (info.Exists && !string.IsNullOrWhiteSpace(info.LinkTarget))
                {
                    var next = Path.IsPathRooted(info.LinkTarget)
                        ? info.LinkTarget
                        : Path.Combine(Path.GetDirectoryName(current)!, info.LinkTarget);
                    current = Path.GetFullPath(next).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    continue;
                }
            }
            catch { /* non-existent path uses lexical path */ }
            break;
        }
        return current;
    }

    private static bool PathsOverlap(string a, string b)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(a, b, cmp)) return true;
        var sep = Path.DirectorySeparatorChar;
        return a.StartsWith(b + sep, cmp) || b.StartsWith(a + sep, cmp);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, file);
            var dst = Path.Combine(destination, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(file, dst, overwrite: true);
        }
    }

    private static void InvokeHookOrCommand(Action? hook, string? command, string label)
    {
        if (hook is not null)
        {
            hook();
            return;
        }
        if (string.IsNullOrWhiteSpace(command)) return;

        var isWin = OperatingSystem.IsWindows();
        var psi = new ProcessStartInfo
        {
            FileName = isWin ? "cmd.exe" : "/bin/sh",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        if (isWin)
        {
            psi.Arguments = $"/s /c \"{command}\"";
        }
        else
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start command for '{label}'.");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"Command '{label}' failed (exit {proc.ExitCode}): {stderr} {stdout}".Trim());
    }

    private static void PersistUpgradeReport(string dataRoot, OfflineUpgradeReport report)
    {
        try
        {
            var dir = Path.Combine(dataRoot, "upgrade-reports");
            Directory.CreateDirectory(dir);
            File.WriteAllText(
                Path.Combine(dir, $"{report.UpgradeId}.json"),
                JsonSerializer.Serialize(report, OfflineJson.Options),
                new UTF8Encoding(false));
        }
        catch { /* reporting failure should not hide rollback outcome */ }
    }

    private static string? ReadVersionFromManifest(string bundleDir)
    {
        var path = Path.Combine(bundleDir, "manifest.json");
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<ReleaseManifest>(File.ReadAllBytes(path), OfflineJson.Options)?.Version;
        }
        catch { return null; }
    }

    private static string? ReadVersionFromBuildInfo(string installDir)
    {
        var path = Path.Combine(installDir, "build-info.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            return doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
        }
        catch { return null; }
    }

    private static int? ReadTargetDbSchemaFromManifest(string bundleDir)
    {
        var path = Path.Combine(bundleDir, "manifest.json");
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<ReleaseManifest>(File.ReadAllBytes(path), OfflineJson.Options)?.TargetDbSchemaVersion;
        }
        catch { return null; }
    }

    internal static VersionFloorRecord? ReadVersionFloor(string dataRoot)
    {
        var path = Path.Combine(dataRoot, "version-floor.json");
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<VersionFloorRecord>(File.ReadAllBytes(path), OfflineJson.Options);
        }
        catch { return null; }
    }

    internal static void UpdateVersionFloor(string dataRoot, string? newVersion, int? newDbSchemaVersion, string upgradeId)
    {
        if (string.IsNullOrWhiteSpace(newVersion)) return;
        try
        {
            var current = ReadVersionFloor(dataRoot);
            var highestVersion = MaxSemVer(current?.HighestVersion, newVersion) ?? newVersion;
            var highestSchema = Math.Max(current?.HighestDbSchemaVersion ?? 0, newDbSchemaVersion ?? 0);
            var record = new VersionFloorRecord(highestVersion, highestSchema, DateTimeOffset.UtcNow, upgradeId);
            Directory.CreateDirectory(dataRoot);
            File.WriteAllText(
                Path.Combine(dataRoot, "version-floor.json"),
                JsonSerializer.Serialize(record, OfflineJson.Options),
                new UTF8Encoding(false));
        }
        catch { /* best-effort */ }
    }

    internal static string? MaxSemVer(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a)) return b;
        if (string.IsNullOrWhiteSpace(b)) return a;
        return CompareSemVer(a, b) >= 0 ? a : b;
    }

    internal static int CompareSemVer(string? a, string? b)
    {
        var (va, preA) = ParseSemVer(a);
        var (vb, preB) = ParseSemVer(b);
        var cmp = va.CompareTo(vb);
        if (cmp != 0) return cmp;
        if (string.IsNullOrEmpty(preA) && string.IsNullOrEmpty(preB)) return 0;
        if (string.IsNullOrEmpty(preA)) return 1;
        if (string.IsNullOrEmpty(preB)) return -1;
        return string.Compare(preA, preB, StringComparison.OrdinalIgnoreCase);
    }

    private static (Version Core, string Pre) ParseSemVer(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (new Version(0, 0, 0), string.Empty);
        var trimmed = raw.Trim().TrimStart('v', 'V');
        var plusIdx = trimmed.IndexOf('+');
        if (plusIdx >= 0) trimmed = trimmed[..plusIdx];
        var dashIdx = trimmed.IndexOf('-');
        var coreStr = dashIdx >= 0 ? trimmed[..dashIdx] : trimmed;
        var pre = dashIdx >= 0 ? trimmed[(dashIdx + 1)..] : string.Empty;
        var parts = coreStr.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var major = parts.Length > 0 && int.TryParse(parts[0], out var m) ? m : 0;
        var minor = parts.Length > 1 && int.TryParse(parts[1], out var n) ? n : 0;
        var patch = parts.Length > 2 && int.TryParse(parts[2], out var p) ? p : 0;
        return (new Version(major, minor, patch), pre);
    }
}
