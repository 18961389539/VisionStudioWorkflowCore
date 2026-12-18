using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.OfflineTool;

public static class PluginCompatibilityChecker
{
    private sealed record AllowEntry(string PluginId, string Version, string AssemblySha256);
    private sealed record TrustedPublisherEntry(string Thumbprint, string Subject, bool Enabled, DateTimeOffset? NotBefore, DateTimeOffset? NotAfter);

    public static PluginCompatReport Check(
        string? installDir,
        string? dataRoot,
        string? candidateDir = null,
        string? targetOs = null,
        bool requireAssemblyAllowlist = false,
        bool requireTrustedSignature = false)
    {
        var entries = new List<PluginCompatEntry>();
        var allowlist = LoadAllowlist(dataRoot);
        var trustedPublishers = LoadTrustedPublishers(dataRoot);

        if (!string.IsNullOrWhiteSpace(installDir))
            ScanPluginDirectory(Path.Combine(installDir, "plugins"), "installed-plugins", allowlist, trustedPublishers, targetOs, requireAssemblyAllowlist, requireTrustedSignature, entries);

        if (!string.IsNullOrWhiteSpace(dataRoot))
        {
            ScanPluginDirectory(Path.Combine(dataRoot, "plugins"), "data-plugins", allowlist, trustedPublishers, targetOs, requireAssemblyAllowlist, requireTrustedSignature, entries);
            ScanManagedPackages(Path.Combine(dataRoot, "plugin-packages"), allowlist, trustedPublishers, targetOs, requireAssemblyAllowlist, requireTrustedSignature, entries);
        }

        if (!string.IsNullOrWhiteSpace(candidateDir))
        {
            var candidatePlugins = Directory.Exists(Path.Combine(candidateDir, "app", "plugins"))
                ? Path.Combine(candidateDir, "app", "plugins")
                : Path.Combine(candidateDir, "plugins");
            ScanPluginDirectory(candidatePlugins, "candidate-plugins", allowlist, trustedPublishers, targetOs, requireAssemblyAllowlist, requireTrustedSignature, entries);
        }

        var compatibleCount = entries.Count(e => e.Compatible);
        var incompatibleCount = entries.Count(e => !e.Compatible);
        var warningCount = entries.Count(e => e.Warnings.Count > 0);

        return new PluginCompatReport(
            CheckedAt: DateTimeOffset.UtcNow,
            HostSdkApiVersion: VisionPluginSdk.ApiVersion,
            HostManifestSchemaVersion: VisionPluginSdk.PackageManifestSchemaVersion,
            HostWorkerProtocolVersion: VisionPluginWorkerProtocol.Version,
            TotalPlugins: entries.Count,
            CompatibleCount: compatibleCount,
            IncompatibleCount: incompatibleCount,
            WarningCount: warningCount,
            Plugins: entries);
    }

    private static void ScanPluginDirectory(
        string root,
        string sourceKind,
        IReadOnlyList<AllowEntry> allowlist,
        IReadOnlyDictionary<string, TrustedPublisherEntry> trustedPublishers,
        string? targetOs,
        bool requireAllowlist,
        bool requireTrustedSignature,
        List<PluginCompatEntry> results)
    {
        if (!Directory.Exists(root)) return;
        foreach (var dir in Directory.GetDirectories(root).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var leaf = Path.GetFileName(dir);
            if (leaf.StartsWith('.')) continue;
            results.Add(InspectDirectory(dir, sourceKind, allowlist, trustedPublishers, targetOs, requireAllowlist, requireTrustedSignature, metadata: null));
        }
    }

    private static void ScanManagedPackages(
        string repositoryRoot,
        IReadOnlyList<AllowEntry> allowlist,
        IReadOnlyDictionary<string, TrustedPublisherEntry> trustedPublishers,
        string? targetOs,
        bool requireAllowlist,
        bool requireTrustedSignature,
        List<PluginCompatEntry> results)
    {
        if (!Directory.Exists(repositoryRoot)) return;

        var active = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pointerFile = Path.Combine(repositoryRoot, "active-pointers.json");
        if (File.Exists(pointerFile))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(pointerFile));
                if (doc.RootElement.TryGetProperty("active", out var actEl) && actEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in actEl.EnumerateObject())
                        if (p.Value.GetString() is { Length: > 0 } v) active[p.Name] = v;
                }
                if (doc.RootElement.TryGetProperty("pending", out var pendEl) && pendEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in pendEl.EnumerateObject())
                        if (p.Value.GetString() is { Length: > 0 } v) pending[p.Name] = v;
                }
            }
            catch (JsonException) { /* handled per-version below */ }
        }

        foreach (var pluginDir in Directory.GetDirectories(repositoryRoot).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var pluginId = Path.GetFileName(pluginDir);
            if (pluginId.StartsWith('.')) continue;

            foreach (var verDir in Directory.GetDirectories(pluginDir).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                var version = Path.GetFileName(verDir);
                if (version.StartsWith('.')) continue;

                var isActive = active.TryGetValue(pluginId, out var aVer) && string.Equals(aVer, version, StringComparison.OrdinalIgnoreCase);
                var isPending = pending.TryGetValue(pluginId, out var pVer) && string.Equals(pVer, version, StringComparison.OrdinalIgnoreCase);
                if (!isActive && !isPending) continue;

                var kind = isPending ? "managed-pending" : "managed-active";
                var metaPath = Path.Combine(verDir, ".package-metadata.json");
                results.Add(InspectDirectory(verDir, kind, allowlist, trustedPublishers, targetOs, requireAllowlist, requireTrustedSignature, metaPath));
            }
        }
    }

    private static PluginCompatEntry InspectDirectory(
        string dir,
        string sourceKind,
        IReadOnlyList<AllowEntry> allowlist,
        IReadOnlyDictionary<string, TrustedPublisherEntry> trustedPublishers,
        string? targetOs,
        bool requireAllowlist,
        bool requireTrustedSignature,
        string? metadata)
    {
        var blockers = new List<string>();
        var warnings = new List<string>();
        var dirName = Path.GetFileName(dir);
        var manifestPath = Path.Combine(dir, VisionPluginSdk.PackageManifestFileName);

        var signed = false;
        var publisherTrusted = false;
        if (!string.IsNullOrWhiteSpace(metadata) && File.Exists(metadata))
        {
            try
            {
                using var metaDoc = JsonDocument.Parse(File.ReadAllBytes(metadata));
                signed = metaDoc.RootElement.TryGetProperty("signed", out var sEl) && sEl.ValueKind == JsonValueKind.True;
                var sigValid = metaDoc.RootElement.TryGetProperty("signatureValid", out var svEl) && svEl.ValueKind == JsonValueKind.True;
                var thumb = metaDoc.RootElement.TryGetProperty("publisherThumbprint", out var thEl) ? thEl.GetString() : null;
                if (signed && sigValid && !string.IsNullOrWhiteSpace(thumb))
                {
                    var normThumb = IntegrityAndSigning.NormalizeThumbprint(thumb);
                    if (trustedPublishers.TryGetValue(normThumb, out var pub) && pub.Enabled)
                    {
                        var now = DateTimeOffset.UtcNow;
                        if ((pub.NotBefore is null || now >= pub.NotBefore) && (pub.NotAfter is null || now <= pub.NotAfter))
                            publisherTrusted = true;
                        else
                            warnings.Add($"Trusted publisher certificate '{normThumb}' is outside its validity window.");
                    }
                }
            }
            catch (JsonException ex)
            {
                blockers.Add($"Corrupt .package-metadata.json: {ex.Message}");
            }
        }

        if (requireTrustedSignature && (!signed || !publisherTrusted))
            blockers.Add("Package does not have a valid signature from an enabled trusted publisher.");

        if (!File.Exists(manifestPath))
        {
            var legacyDll = Path.Combine(dir, dirName + ".dll");
            if (!File.Exists(legacyDll))
                blockers.Add($"Legacy v1 plugin entry assembly '{dirName}.dll' is missing.");
            warnings.Add("Legacy v1 plugin (no plugin.json); SDK v2 isolation & compatibility metadata unavailable.");
            var legacyAllowed = CheckAllowlist(allowlist, dirName, null, legacyDll, requireAllowlist, blockers);
            return new PluginCompatEntry(
                sourceKind, dirName, dirName, "legacy-v1", "legacy-v1", "InProcess", true,
                blockers.Count == 0, signed, publisherTrusted, legacyAllowed, blockers, warnings);
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(manifestPath));
            var root = doc.RootElement;
            var schemaVersion = root.TryGetProperty("schemaVersion", out var sv) && sv.TryGetInt32(out var sInt) ? sInt : 0;
            var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            var name = root.TryGetProperty("name", out var nmEl) ? nmEl.GetString() ?? "" : "";
            var version = root.TryGetProperty("version", out var verEl) ? verEl.GetString() ?? "" : "";
            var entryAssembly = root.TryGetProperty("entryAssembly", out var eaEl) ? eaEl.GetString() ?? "" : "";
            var enabled = !root.TryGetProperty("enabled", out var enEl) || enEl.ValueKind != JsonValueKind.False;
            var minApi = root.TryGetProperty("minimumSdkApiVersion", out var minEl) && minEl.TryGetInt32(out var minInt) ? minInt : VisionPluginSdk.ApiVersion;
            var maxApi = root.TryGetProperty("maximumSdkApiVersion", out var maxEl) && maxEl.TryGetInt32(out var maxInt) ? maxInt : VisionPluginSdk.ApiVersion;
            var declaredSha = root.TryGetProperty("assemblySha256", out var shaEl) ? shaEl.GetString() : null;
            var isolation = root.TryGetProperty("isolationMode", out var isoEl) ? isoEl.GetString() ?? "InProcess" : "InProcess";

            if (schemaVersion != VisionPluginSdk.PackageManifestSchemaVersion)
                blockers.Add($"Unsupported plugin.json schemaVersion {schemaVersion}; host expects {VisionPluginSdk.PackageManifestSchemaVersion}.");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(version))
                blockers.Add("plugin.json requires id, name and version.");
            if (minApi > maxApi)
                blockers.Add($"minimumSdkApiVersion ({minApi}) exceeds maximumSdkApiVersion ({maxApi}).");
            else if (VisionPluginSdk.ApiVersion < minApi || VisionPluginSdk.ApiVersion > maxApi)
                blockers.Add($"Plugin '{id}' supports SDK API {minApi}..{maxApi}; host API is {VisionPluginSdk.ApiVersion}.");

            if (string.Equals(isolation, "WorkerProcess", StringComparison.OrdinalIgnoreCase) && minApi < 2)
                blockers.Add("WorkerProcess isolation requires SDK API >= 2.");

            string? resolvedDll = null;
            if (string.IsNullOrWhiteSpace(entryAssembly))
            {
                blockers.Add("plugin.json entryAssembly is required.");
            }
            else
            {
                try
                {
                    resolvedDll = IntegrityAndSigning.SafeChildPath(dir, entryAssembly);
                    if (!File.Exists(resolvedDll))
                        blockers.Add($"Entry assembly '{entryAssembly}' not found.");
                    else if (!string.IsNullOrWhiteSpace(declaredSha))
                    {
                        var actualSha = IntegrityAndSigning.ComputeFileSha256(resolvedDll);
                        if (!string.Equals(actualSha, declaredSha, StringComparison.OrdinalIgnoreCase))
                            blockers.Add($"Entry assembly SHA-256 mismatch (declared {declaredSha}, actual {actualSha}).");
                    }
                }
                catch (InvalidOperationException ex)
                {
                    blockers.Add(ex.Message);
                }
            }

            ValidateCompanionFiles(dir, id, minApi, maxApi, isolation, blockers);
            CheckNativeBinaryHints(dir, targetOs, warnings);
            var allowOk = CheckAllowlist(allowlist, id, version, resolvedDll, requireAllowlist, blockers);

            if (!enabled)
                warnings.Add("Plugin is disabled in plugin.json.");

            return new PluginCompatEntry(
                sourceKind, string.IsNullOrWhiteSpace(id) ? dirName : id,
                string.IsNullOrWhiteSpace(name) ? dirName : name,
                string.IsNullOrWhiteSpace(version) ? "unknown" : version,
                "manifest-v2", isolation, enabled,
                blockers.Count == 0, signed, publisherTrusted, allowOk, blockers, warnings);
        }
        catch (JsonException ex)
        {
            blockers.Add($"Invalid plugin.json: {ex.Message}");
            return new PluginCompatEntry(sourceKind, dirName, dirName, "unknown", "manifest-v2", "Unknown", true, false, signed, publisherTrusted, true, blockers, warnings);
        }
    }

    private static void ValidateCompanionFiles(string dir, string id, int minApi, int maxApi, string isolation, List<string> blockers)
    {
        var manifestShaPath = Path.Combine(dir, "manifest.sha256");
        if (File.Exists(manifestShaPath))
        {
            var declared = File.ReadAllText(manifestShaPath).Trim();
            var actual = IntegrityAndSigning.ComputeFileSha256(Path.Combine(dir, VisionPluginSdk.PackageManifestFileName));
            if (!string.Equals(declared, actual, StringComparison.OrdinalIgnoreCase))
                blockers.Add("manifest.sha256 does not match plugin.json.");
        }

        var compatPath = Path.Combine(dir, "compatibility.json");
        if (File.Exists(compatPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(compatPath));
                var r = doc.RootElement;
                var schema = r.TryGetProperty("schemaVersion", out var s) && s.TryGetInt32(out var sv) ? sv : 0;
                if (schema != 1) blockers.Add($"Unsupported compatibility.json schemaVersion {schema}.");
                if (r.TryGetProperty("pluginId", out var pid) && pid.GetString() is { Length: > 0 } pStr &&
                    !string.Equals(pStr, id, StringComparison.OrdinalIgnoreCase))
                    blockers.Add("compatibility.json pluginId does not match plugin.json.");
                var cMin = r.TryGetProperty("minimumSdkApiVersion", out var mn) && mn.TryGetInt32(out var mnV) ? mnV : minApi;
                var cMax = r.TryGetProperty("maximumSdkApiVersion", out var mx) && mx.TryGetInt32(out var mxV) ? mxV : maxApi;
                if (cMin != minApi || cMax != maxApi)
                    blockers.Add("compatibility.json SDK API range does not match plugin.json.");
                if (r.TryGetProperty("workerProtocolVersion", out var wp) && wp.ValueKind == JsonValueKind.Number &&
                    wp.TryGetInt32(out var wpVer) && wpVer != VisionPluginWorkerProtocol.Version)
                    blockers.Add($"compatibility.json workerProtocolVersion {wpVer} != host {VisionPluginWorkerProtocol.Version}.");
                if (string.Equals(isolation, "WorkerProcess", StringComparison.OrdinalIgnoreCase) &&
                    (!r.TryGetProperty("workerProtocolVersion", out var wp2) || wp2.ValueKind != JsonValueKind.Number))
                    blockers.Add("WorkerProcess compatibility.json is missing workerProtocolVersion.");
            }
            catch (JsonException ex)
            {
                blockers.Add($"Invalid compatibility.json: {ex.Message}");
            }
        }

        foreach (var jsonFile in new[] { "plugin.deps.json", "plugin.runtimeconfig.json" })
        {
            var path = Path.Combine(dir, jsonFile);
            if (!File.Exists(path)) continue;
            try { using var _ = JsonDocument.Parse(File.ReadAllBytes(path)); }
            catch (JsonException ex) { blockers.Add($"Invalid {jsonFile}: {ex.Message}"); }
        }
    }

    private static void CheckNativeBinaryHints(string dir, string? targetOs, List<string> warnings)
    {
        var os = targetOs ?? (OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsWindows() ? "windows" : "other");
        var runtimesDir = Path.Combine(dir, "runtimes");
        if (!Directory.Exists(runtimesDir)) return;

        var rids = Directory.GetDirectories(runtimesDir).Select(Path.GetFileName).Where(x => x is not null).ToArray();
        if (rids.Length == 0) return;
        if (os.Equals("linux", StringComparison.OrdinalIgnoreCase) && !rids.Any(r => r!.StartsWith("linux", StringComparison.OrdinalIgnoreCase)))
            warnings.Add($"Plugin ships native runtimes [{string.Join(", ", rids)}] without linux-* assets.");
        if (os.Equals("windows", StringComparison.OrdinalIgnoreCase) && !rids.Any(r => r!.StartsWith("win", StringComparison.OrdinalIgnoreCase)))
            warnings.Add($"Plugin ships native runtimes [{string.Join(", ", rids)}] without win-* assets.");
    }

    private static bool CheckAllowlist(
        IReadOnlyList<AllowEntry> allowlist,
        string pluginId,
        string? version,
        string? assemblyPath,
        bool requireAllowlist,
        List<string> blockers)
    {
        var entries = allowlist.Where(x => string.Equals(x.PluginId, pluginId, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (entries.Length == 0)
        {
            if (requireAllowlist)
            {
                blockers.Add($"Plugin '{pluginId}' is not registered in allowed-assemblies.json.");
                return false;
            }
            return true;
        }

        if (string.IsNullOrWhiteSpace(assemblyPath) || !File.Exists(assemblyPath))
            return false;

        var actualHash = IntegrityAndSigning.ComputeFileSha256(assemblyPath);
        var ver = string.IsNullOrWhiteSpace(version) ? "*" : version;
        var matched = entries.Any(x =>
            string.Equals(x.AssemblySha256, actualHash, StringComparison.OrdinalIgnoreCase) &&
            (x.Version == "*" || string.Equals(x.Version, ver, StringComparison.OrdinalIgnoreCase)));
        if (!matched)
            blockers.Add($"Plugin assembly SHA-256 '{actualHash}' for '{pluginId}' {ver} is not in allowed-assemblies.json.");
        return matched;
    }

    private static IReadOnlyList<AllowEntry> LoadAllowlist(string? dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot)) return [];
        var path = Path.Combine(dataRoot, "plugin-trust", "allowed-assemblies.json");
        if (!File.Exists(path)) return [];
        return JsonSerializer.Deserialize<AllowEntry[]>(File.ReadAllBytes(path), OfflineJson.Options) ?? [];
    }

    private static IReadOnlyDictionary<string, TrustedPublisherEntry> LoadTrustedPublishers(string? dataRoot)
    {
        var dict = new Dictionary<string, TrustedPublisherEntry>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(dataRoot)) return dict;
        var path = Path.Combine(dataRoot, "plugin-trust", "trusted-publishers.json");
        if (!File.Exists(path)) return dict;
        var list = JsonSerializer.Deserialize<TrustedPublisherEntry[]>(File.ReadAllBytes(path), OfflineJson.Options) ?? [];
        foreach (var item in list)
            dict[IntegrityAndSigning.NormalizeThumbprint(item.Thumbprint)] = item;
        return dict;
    }
}
