using System.Text;
using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.OfflineTool;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return args.Length == 0 ? 2 : 0;
        }

        var cmd = args[0].ToLowerInvariant();
        var rest = args.Skip(1).ToArray();
        try
        {
            return cmd switch
            {
                "write-sha256" => CmdWriteSha256(rest),
                "verify-sha256" => CmdVerifySha256(rest),
                "collect-nuget-feed" => CmdCollectNugetFeed(rest),
                "create-test-cert" => CmdCreateTestCert(rest),
                "sign" => CmdSign(rest),
                "verify-signature" => CmdVerifySignature(rest),
                "generate-sbom" => CmdGenerateSbom(rest),
                "verify-sbom" => CmdVerifySbom(rest),
                "check-plugins" => CmdCheckPlugins(rest),
                "backup" => CmdBackup(rest),
                "verify-backup" => CmdVerifyBackup(rest),
                "restore-backup" => CmdRestoreBackup(rest),
                "preflight" => CmdPreflight(rest),
                "deploy-check" => CmdDeployCheck(rest),
                "healthcheck" => CmdHealthCheck(rest),
                "upgrade" => CmdUpgrade(rest),
                "rollback" => CmdRollback(rest),
                "fingerprint" => CmdFingerprint(),
                "create-license" => CmdCreateLicense(rest),
                "verify-license" => CmdVerifyLicense(rest),
                "create-crl" => CmdCreateCrl(rest),
                "verify-crl" => CmdVerifyCrl(rest),
                _ => UnknownCommand(cmd)
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ERROR: {ex.Message}");
            return 1;
        }
    }

    private static int CmdWriteSha256(string[] args)
    {
        var dir = RequireArg(args, 0, "dir");
        var outPath = GetOpt(args, "--out");
        var written = IntegrityAndSigning.WriteSha256Sums(dir, outPath);
        Console.WriteLine($"Wrote SHA256SUMS: {written}");
        return 0;
    }

    private static int CmdVerifySha256(string[] args)
    {
        var dir = RequireArg(args, 0, "dir");
        var sumFile = GetOpt(args, "--file");
        var result = IntegrityAndSigning.VerifySha256Sums(dir, sumFile);
        Console.WriteLine(JsonSerializer.Serialize(result, OfflineJson.Options));
        return result.Valid ? 0 : 1;
    }

    private static int CmdCollectNugetFeed(string[] args)
    {
        var backendRoot = Path.GetFullPath(RequireArg(args, 0, "backendRoot"));
        var globalPackages = Path.GetFullPath(RequireArg(args, 1, "globalPackages"));
        var feedDir = Path.GetFullPath(RequireArg(args, 2, "feedDir"));
        Directory.CreateDirectory(feedDir);

        var copied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void CopyNupkgsFromDir(string pkgDir)
        {
            if (!Directory.Exists(pkgDir)) return;
            foreach (var nupkg in Directory.EnumerateFiles(pkgDir, "*.nupkg", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(nupkg);
                if (copied.Add(name))
                    File.Copy(nupkg, Path.Combine(feedDir, name), overwrite: true);
            }
        }

        foreach (var assetsPath in Directory.EnumerateFiles(backendRoot, "project.assets.json", SearchOption.AllDirectories))
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(assetsPath));
            if (doc.RootElement.TryGetProperty("libraries", out var libs) && libs.ValueKind == JsonValueKind.Object)
            {
                foreach (var lib in libs.EnumerateObject())
                {
                    if (!lib.Value.TryGetProperty("type", out var t) || !string.Equals(t.GetString(), "package", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!lib.Value.TryGetProperty("path", out var p) || string.IsNullOrWhiteSpace(p.GetString()))
                        continue;
                    CopyNupkgsFromDir(Path.Combine(globalPackages, p.GetString()!.Replace('/', Path.DirectorySeparatorChar)));
                }
            }

            if (doc.RootElement.TryGetProperty("project", out var proj) &&
                proj.TryGetProperty("frameworks", out var fws) && fws.ValueKind == JsonValueKind.Object)
            {
                foreach (var fw in fws.EnumerateObject())
                {
                    if (!fw.Value.TryGetProperty("downloadDependencies", out var dds) || dds.ValueKind != JsonValueKind.Array)
                        continue;
                    foreach (var dd in dds.EnumerateArray())
                    {
                        var ddName = dd.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                        var ddVerRaw = dd.TryGetProperty("version", out var vEl) ? vEl.GetString() : null;
                        if (string.IsNullOrWhiteSpace(ddName) || string.IsNullOrWhiteSpace(ddVerRaw)) continue;
                        var ver = ddVerRaw.Trim('[', ']', '(', ')', ' ').Split(',')[0].Trim();
                        if (string.IsNullOrWhiteSpace(ver)) continue;
                        CopyNupkgsFromDir(Path.Combine(globalPackages, ddName.ToLowerInvariant(), ver.ToLowerInvariant()));
                    }
                }
            }
        }
        Console.WriteLine($"Collected {copied.Count} NuGet package(s) into {feedDir}");
        return 0;
    }

    private static int CmdCreateTestCert(string[] args)
    {
        var pfx = RequireArg(args, 0, "pfxPath");
        var pwd = RequireArg(args, 1, "password");
        var alg = GetOpt(args, "--alg") ?? "RSA";
        var subject = GetOpt(args, "--subject") ?? "CN=VisionStudio Offline Release";
        var thumb = IntegrityAndSigning.CreateSelfSignedSigningPfx(pfx, pwd, subject, alg);
        Console.WriteLine(thumb);
        return 0;
    }

    private static int CmdSign(string[] args)
    {
        var dir = RequireArg(args, 0, "dir");
        var pfx = RequireArg(args, 1, "pfxPath");
        var pwd = RequireArg(args, 2, "password");
        var alg = GetOpt(args, "--alg") ?? "RSA-SHA256";
        var manifest = IntegrityAndSigning.SignDirectory(dir, pfx, pwd, alg);
        Console.WriteLine(JsonSerializer.Serialize(manifest, OfflineJson.Options));
        return 0;
    }

    private static int CmdVerifySignature(string[] args)
    {
        var dir = RequireArg(args, 0, "dir");
        var thumb = GetOpt(args, "--trusted-thumbprint");
        var allowUnsigned = HasFlag(args, "--allow-unsigned");
        var enforceWindow = HasFlag(args, "--enforce-cert-window");
        var result = IntegrityAndSigning.VerifyDirectorySignature(dir, thumb, allowUnsigned, enforceWindow);
        Console.WriteLine(JsonSerializer.Serialize(result, OfflineJson.Options));
        return result.Valid && result.Trusted ? 0 : 1;
    }

    private static int CmdGenerateSbom(string[] args)
    {
        var publishDir = RequireArg(args, 0, "publishDir");
        var output = RequireArg(args, 1, "outputPath");
        var lockPath = GetOpt(args, "--npm-lock");
        var version = GetOpt(args, "--version");
        var count = SbomGenerator.GenerateCycloneDx(publishDir, output, lockPath, version);
        Console.WriteLine($"Generated CycloneDX 1.5 SBOM with {count} components: {output}");
        return 0;
    }

    private static int CmdVerifySbom(string[] args)
    {
        var path = RequireArg(args, 0, "sbomPath");
        var (valid, count, err) = SbomGenerator.VerifyCycloneDx(path);
        Console.WriteLine(valid ? $"SBOM valid ({count} components)." : $"SBOM invalid: {err}");
        return valid ? 0 : 1;
    }

    private static int CmdCheckPlugins(string[] args)
    {
        var installDir = GetOpt(args, "--install-dir");
        var dataRoot = GetOpt(args, "--data-root");
        var candidateDir = GetOpt(args, "--candidate-dir");
        var targetOs = GetOpt(args, "--target-os");
        var requireAllow = HasFlag(args, "--require-allowlist");
        var requireSig = HasFlag(args, "--require-signature");
        var report = PluginCompatibilityChecker.Check(installDir, dataRoot, candidateDir, targetOs, requireAllow, requireSig);
        Console.WriteLine(JsonSerializer.Serialize(report, OfflineJson.Options));
        return report.IncompatibleCount == 0 ? 0 : 2;
    }

    private static int CmdBackup(string[] args)
    {
        var dataRoot = GetOpt(args, "--data-root") ?? throw new ArgumentException("--data-root is required.");
        var backupDir = GetOpt(args, "--backup-dir") ?? throw new ArgumentException("--backup-dir is required.");
        var installDir = GetOpt(args, "--install-dir");
        var includeMedia = HasFlag(args, "--include-media");
        var includeArtifacts = HasFlag(args, "--include-artifacts");
        var manifest = ConfigDataBackup.CreateBackup(dataRoot, backupDir, installDir, includeMedia, includeArtifacts);
        Console.WriteLine(JsonSerializer.Serialize(manifest, OfflineJson.Options));
        return 0;
    }

    private static int CmdVerifyBackup(string[] args)
    {
        var backupDir = RequireArg(args, 0, "backupDir");
        var manifest = ConfigDataBackup.VerifyBackup(backupDir);
        Console.WriteLine(JsonSerializer.Serialize(manifest, OfflineJson.Options));
        return 0;
    }

    private static int CmdRestoreBackup(string[] args)
    {
        var backupDir = GetOpt(args, "--backup-dir") ?? throw new ArgumentException("--backup-dir is required.");
        var dataRoot = GetOpt(args, "--data-root") ?? throw new ArgumentException("--data-root is required.");
        var installDir = GetOpt(args, "--install-dir");
        var noConfig = HasFlag(args, "--no-config");
        var noData = HasFlag(args, "--no-data");
        var force = HasFlag(args, "--force");
        var manifest = ConfigDataBackup.RestoreBackup(backupDir, dataRoot, installDir, !noConfig, !noData, force);
        Console.WriteLine(JsonSerializer.Serialize(manifest, OfflineJson.Options));
        return 0;
    }

    private static int CmdPreflight(string[] args)
    {
        var bundleDir = GetOpt(args, "--bundle-dir");
        var installDir = GetOpt(args, "--install-dir") ?? throw new ArgumentException("--install-dir is required.");
        var dataRoot = GetOpt(args, "--data-root") ?? throw new ArgumentException("--data-root is required.");
        var baseUrl = GetOpt(args, "--base-url");
        var token = GetOpt(args, "--service-token");
        var thumb = GetOpt(args, "--trusted-thumbprint");
        var allowUnsigned = HasFlag(args, "--allow-unsigned");
        var requireAllow = HasFlag(args, "--require-allowlist");
        var minFreeMb = int.TryParse(GetOpt(args, "--min-free-mb"), out var mb) ? mb : 512;
        var allowDowngrade = HasFlag(args, "--allow-downgrade");
        var result = UpgradeOrchestrator.RunPreflight(bundleDir, installDir, dataRoot, baseUrl, token, thumb, allowUnsigned, requireAllow, minFreeMb, allowDowngrade);
        Console.WriteLine(JsonSerializer.Serialize(result, OfflineJson.Options));
        return result.Passed ? 0 : 2;
    }

    private static int CmdDeployCheck(string[] args)
    {
        var installDir = GetOpt(args, "--install-dir") ?? Environment.CurrentDirectory;
        var dataRoot = GetOpt(args, "--data-root") ?? Path.Combine(installDir, "data");
        var portRaw = GetOpt(args, "--port");
        var ports = new List<int>();
        if (!string.IsNullOrWhiteSpace(portRaw))
        {
            foreach (var token in portRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (int.TryParse(token, out var p) && p > 0) ports.Add(p);
            }
        }
        var licensePath = GetOpt(args, "--license");
        var ntpServer = GetOpt(args, "--ntp-server");
        var minFreeMb = long.TryParse(GetOpt(args, "--min-free-mb"), out var mb) ? mb : 512L;
        var json = HasFlag(args, "--json");
        var strict = HasFlag(args, "--strict");

        var report = DeploymentDiagnosticsRunner.Run(new DeployCheckOptions(
            InstallDir: installDir,
            DataRoot: dataRoot,
            Ports: ports,
            LicensePath: licensePath,
            NtpServer: ntpServer,
            MinFreeMb: minFreeMb));

        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(report, OfflineJson.Options));
        }
        else
        {
            Console.WriteLine($"VisionStudio Deployment Preflight ({report.CheckedAt:yyyy-MM-dd HH:mm:ss} UTC)");
            Console.WriteLine($"Host: {report.MachineName} | OS: {report.OsDescription}");
            Console.WriteLine($"Overall: {report.OverallStatus} (Pass={report.Summary.Passed}, Warn={report.Summary.Warned}, Fail={report.Summary.Failed}, Skip={report.Summary.Skipped})");
            Console.WriteLine(new string('-', 80));
            foreach (var check in report.Checks)
            {
                var tag = check.Status.ToString().ToUpperInvariant().PadRight(4);
                Console.WriteLine($"[{tag}] {check.Name,-26} {check.Summary}");
                if (!string.IsNullOrWhiteSpace(check.Remediation))
                    Console.WriteLine($"       -> Fix: {check.Remediation}");
            }
        }

        if (!report.Ready || report.Summary.Failed > 0) return 1;
        if (strict && report.Summary.Warned > 0) return 1;
        return 0;
    }

    private static int CmdHealthCheck(string[] args)
    {
        var baseUrl = GetOpt(args, "--base-url") ?? RequireArg(args, 0, "baseUrl");
        var timeout = int.TryParse(GetOpt(args, "--timeout"), out var t) ? t : 90;
        var token = GetOpt(args, "--service-token");
        var logDir = GetOpt(args, "--log-dir");
        var checkFrontend = !HasFlag(args, "--skip-frontend");
        var checkAuth = HasFlag(args, "--check-auth-401");
        var result = UpgradeOrchestrator.RunHealthCheck(baseUrl, timeout, token, logDir, checkFrontend, checkAuth);
        Console.WriteLine(JsonSerializer.Serialize(result, OfflineJson.Options));
        return result.Healthy ? 0 : 1;
    }

    private static int CmdUpgrade(string[] args)
    {
        var opts = new UpgradeExecutionOptions(
            BundleDir: GetOpt(args, "--bundle-dir") ?? throw new ArgumentException("--bundle-dir is required."),
            InstallDir: GetOpt(args, "--install-dir") ?? throw new ArgumentException("--install-dir is required."),
            DataRoot: GetOpt(args, "--data-root") ?? throw new ArgumentException("--data-root is required."),
            BaseUrl: GetOpt(args, "--base-url"),
            ServiceToken: GetOpt(args, "--service-token"),
            TrustedThumbprint: GetOpt(args, "--trusted-thumbprint"),
            AllowUnsigned: HasFlag(args, "--allow-unsigned"),
            RequireAssemblyAllowlist: HasFlag(args, "--require-allowlist"),
            IncludeMediaInBackup: HasFlag(args, "--include-media"),
            IncludeArtifactsInBackup: HasFlag(args, "--include-artifacts"),
            MinFreeMb: int.TryParse(GetOpt(args, "--min-free-mb"), out var mb) ? mb : 512,
            HealthTimeoutSeconds: int.TryParse(GetOpt(args, "--timeout"), out var t) ? t : 90,
            CheckFrontend: !HasFlag(args, "--skip-frontend"),
            CheckAuth401: HasFlag(args, "--check-auth-401"),
            AllowDowngrade: HasFlag(args, "--allow-downgrade"),
            StopCommand: GetOpt(args, "--stop-cmd"),
            StartCommand: GetOpt(args, "--start-cmd"));

        var report = UpgradeOrchestrator.ExecuteUpgrade(opts);
        Console.WriteLine(JsonSerializer.Serialize(report, OfflineJson.Options));
        return string.Equals(report.Outcome, "Succeeded", StringComparison.Ordinal) ? 0 : 1;
    }

    private static int CmdRollback(string[] args)
    {
        var installDir = GetOpt(args, "--install-dir") ?? throw new ArgumentException("--install-dir is required.");
        var dataRoot = GetOpt(args, "--data-root") ?? throw new ArgumentException("--data-root is required.");
        var backupDir = GetOpt(args, "--backup-dir") ?? throw new ArgumentException("--backup-dir is required.");
        var stopCmd = GetOpt(args, "--stop-cmd");
        var startCmd = GetOpt(args, "--start-cmd");
        var baseUrl = GetOpt(args, "--base-url");
        var timeout = int.TryParse(GetOpt(args, "--timeout"), out var t) ? t : 90;
        var ok = UpgradeOrchestrator.ExecuteManualRollback(installDir, dataRoot, backupDir, stopCmd, startCmd, baseUrl, timeout);
        Console.WriteLine(ok ? "Rollback succeeded." : "Rollback failed.");
        return ok ? 0 : 1;
    }

    private static int CmdFingerprint()
    {
        var fp = DeviceFingerprintService.GetCurrentFingerprint();
        Console.WriteLine(JsonSerializer.Serialize(fp, OfflineJson.Options));
        return 0;
    }

    private static int CmdCreateLicense(string[] args)
    {
        var outPath = GetOpt(args, "--out") ?? throw new ArgumentException("--out is required.");
        var pfxPath = GetOpt(args, "--pfx") ?? throw new ArgumentException("--pfx is required.");
        var password = GetOpt(args, "--password") ?? throw new ArgumentException("--password is required.");
        var licenseId = GetOpt(args, "--id") ?? $"LIC-{DateTimeOffset.UtcNow:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";
        var customer = GetOpt(args, "--customer") ?? throw new ArgumentException("--customer is required.");
        var tier = GetOpt(args, "--tier") ?? "Professional";
        var days = int.TryParse(GetOpt(args, "--days"), out var d) ? d : 365;
        var expiresAt = DateTimeOffset.TryParse(GetOpt(args, "--expires-at"), out var exp) ? exp : DateTimeOffset.UtcNow.AddDays(days);
        var fps = SplitCsv(GetOpt(args, "--fingerprints"));
        var features = SplitCsv(GetOpt(args, "--features"), ["*"]);
        var nodes = SplitCsv(GetOpt(args, "--nodes"), ["*"]);
        var packages = SplitCsv(GetOpt(args, "--packages"), ["*"]);
        int? maxNodes = int.TryParse(GetOpt(args, "--max-nodes"), out var mn) ? mn : null;
        int? maxCameras = int.TryParse(GetOpt(args, "--max-cameras"), out var mc) ? mc : null;
        var alg = GetOpt(args, "--alg") ?? "RSA-SHA256";

        var manifest = CommercialLicenseValidator.CreateSignedLicense(
            licenseId, customer, tier, expiresAt, fps, features, nodes, packages,
            maxNodes, maxCameras, pfxPath, password, alg);

        var dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(outPath, JsonSerializer.Serialize(manifest, CommercialLicenseValidator.JsonOptions), new UTF8Encoding(false));
        Console.WriteLine($"Created signed license '{licenseId}' -> {outPath}");
        return 0;
    }

    private static int CmdVerifyLicense(string[] args)
    {
        var path = RequireArg(args, 0, "licensePath");
        var thumb = GetOpt(args, "--trusted-thumbprint");
        var fp = GetOpt(args, "--fingerprint") ?? DeviceFingerprintService.GetCurrentFingerprint().Fingerprint;
        var crlPath = GetOpt(args, "--crl");
        HashSet<string>? revoked = null;
        if (!string.IsNullOrWhiteSpace(crlPath) && File.Exists(crlPath))
        {
            var crl = JsonSerializer.Deserialize<LicenseRevocationManifest>(File.ReadAllBytes(crlPath), CommercialLicenseValidator.JsonOptions);
            if (crl is not null)
                revoked = crl.Entries.Select(e => e.LicenseId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        var res = CommercialLicenseValidator.VerifyFile(path, thumb, fp, revoked);
        Console.WriteLine(JsonSerializer.Serialize(res, OfflineJson.Options));
        return res.Valid ? 0 : 1;
    }

    private static int CmdCreateCrl(string[] args)
    {
        var outPath = GetOpt(args, "--out") ?? throw new ArgumentException("--out is required.");
        var pfxPath = GetOpt(args, "--pfx") ?? throw new ArgumentException("--pfx is required.");
        var password = GetOpt(args, "--password") ?? throw new ArgumentException("--password is required.");
        var crlId = GetOpt(args, "--id") ?? $"CRL-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
        var reason = GetOpt(args, "--reason") ?? "Revoked by administrator";
        var ids = SplitCsv(GetOpt(args, "--revoke"));
        var entries = ids.Select(id => new RevokedLicenseEntry(id, DateTimeOffset.UtcNow, reason)).ToArray();
        var alg = GetOpt(args, "--alg") ?? "RSA-SHA256";
        var crl = CommercialLicenseValidator.CreateSignedCrl(crlId, entries, pfxPath, password, alg);
        var dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(outPath, JsonSerializer.Serialize(crl, CommercialLicenseValidator.JsonOptions), new UTF8Encoding(false));
        Console.WriteLine($"Created signed CRL '{crlId}' ({entries.Length} entries) -> {outPath}");
        return 0;
    }

    private static int CmdVerifyCrl(string[] args)
    {
        var path = RequireArg(args, 0, "crlPath");
        var thumb = GetOpt(args, "--trusted-thumbprint");
        var crl = JsonSerializer.Deserialize<LicenseRevocationManifest>(File.ReadAllBytes(path), CommercialLicenseValidator.JsonOptions)
            ?? throw new InvalidDataException("Empty CRL payload.");
        var res = CommercialLicenseValidator.VerifyCrl(crl, thumb);
        Console.WriteLine(JsonSerializer.Serialize(res, OfflineJson.Options));
        return res.Valid ? 0 : 1;
    }

    private static IReadOnlyList<string> SplitCsv(string? raw, string[]? fallback = null)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback ?? [];
        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static int UnknownCommand(string cmd)
    {
        Console.Error.WriteLine($"Unknown command: {cmd}");
        PrintUsage();
        return 2;
    }

    private static string RequireArg(string[] args, int index, string name)
    {
        if (index >= args.Length || args[index].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException($"Missing required positional argument <{name}>.");
        return args[index];
    }

    private static string? GetOpt(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    private static bool HasFlag(string[] args, string name) =>
        args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

    private static void PrintUsage()
    {
        Console.WriteLine("""
VisionStudio.OfflineTool - Air-gapped deployment, signing, SBOM, backup, and upgrade CLI

Commands:
  write-sha256 <dir> [--out <file>]
  verify-sha256 <dir> [--file <file>]
  create-test-cert <pfxPath> <password> [--alg RSA|ECDSA] [--subject <dn>]
  sign <dir> <pfxPath> <password> [--alg RSA-SHA256|ECDSA-SHA256]
  verify-signature <dir> [--trusted-thumbprint <hex>] [--allow-unsigned] [--enforce-cert-window]
  generate-sbom <publishDir> <outputPath> [--npm-lock <package-lock.json>] [--version <ver>]
  verify-sbom <sbomPath>
  check-plugins [--install-dir <dir>] [--data-root <dir>] [--candidate-dir <dir>] [--require-allowlist] [--require-signature]
  backup --data-root <dir> --backup-dir <dir> [--install-dir <dir>] [--include-media] [--include-artifacts]
  verify-backup <backupDir>
  restore-backup --backup-dir <dir> --data-root <dir> [--install-dir <dir>] [--no-config] [--no-data] [--force]
  preflight --install-dir <dir> --data-root <dir> [--bundle-dir <dir>] [--base-url <url>] [--service-token <tok>] [--trusted-thumbprint <hex>] [--allow-unsigned]
  deploy-check [--install-dir <dir>] [--data-root <dir>] [--port <p1,p2>] [--license <path>] [--ntp-server <host>] [--min-free-mb <n>] [--json] [--strict]
  healthcheck --base-url <url> [--timeout <sec>] [--service-token <tok>] [--log-dir <dir>] [--skip-frontend] [--check-auth-401]
  upgrade --bundle-dir <dir> --install-dir <dir> --data-root <dir> [--base-url <url>] [--stop-cmd <cmd>] [--start-cmd <cmd>] [--trusted-thumbprint <hex>] [--allow-unsigned]
  rollback --install-dir <dir> --data-root <dir> --backup-dir <dir> [--stop-cmd <cmd>] [--start-cmd <cmd>] [--base-url <url>]
""");
    }
}
