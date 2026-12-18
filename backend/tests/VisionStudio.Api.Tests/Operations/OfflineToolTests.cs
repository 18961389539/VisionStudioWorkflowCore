using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using VisionStudio.OfflineTool;

namespace VisionStudio.Api.Tests;

public sealed class OfflineToolTests : IDisposable
{
    private readonly string _lab = Path.Combine(Path.GetTempPath(), "vs-offline-tool-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_lab, recursive: true); } catch { /* best-effort cleanup */ }
    }

    [Fact]
    public void Sha256AndSignature_DetectsTamperingMissingAndUnlistedFiles_ForRsaAndEcdsa()
    {
        foreach (var (algShort, algFull) in new[] { ("RSA", "RSA-SHA256"), ("ECDSA", "ECDSA-SHA256") })
        {
            var bundle = Path.Combine(_lab, $"bundle-{algShort}");
            var appDir = Path.Combine(bundle, "app");
            Directory.CreateDirectory(appDir);
            File.WriteAllText(Path.Combine(appDir, "VisionStudio.Api.dll"), "api-payload");
            File.WriteAllText(Path.Combine(appDir, "appsettings.json"), "{}");
            File.WriteAllText(Path.Combine(bundle, "manifest.json"), JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                product = "VisionStudio.WorkflowCore",
                version = "0.63.0",
                targetRid = "win-x64",
                selfContained = true,
                builtAt = DateTimeOffset.UtcNow,
                commit = "abc",
                branch = "main",
                apiDllSha256 = "00",
                sbomFile = "sbom.cdx.json",
                checksumFile = "SHA256SUMS",
                signatureFile = "signature.json",
                requiredAssets = new[] { "VisionStudio.Api.dll", "appsettings.json" }
            }));

            var pfx = Path.Combine(_lab, $"release-{algShort}.pfx");
            var thumb = IntegrityAndSigning.CreateSelfSignedSigningPfx(pfx, "pass123", "CN=TestRelease", algShort);
            var sig = IntegrityAndSigning.SignDirectory(bundle, pfx, "pass123", algFull);
            Assert.Equal(thumb, sig.Thumbprint);

            var ok = IntegrityAndSigning.VerifyDirectorySignature(bundle, trustedThumbprint: thumb);
            Assert.True(ok.Signed);
            Assert.True(ok.Valid, ok.Error);
            Assert.True(ok.Trusted);
            Assert.Equal(3, ok.Checksums.VerifiedFiles);

            var wrongThumb = IntegrityAndSigning.VerifyDirectorySignature(bundle, trustedThumbprint: new string('0', 40));
            Assert.False(wrongThumb.Trusted);
            Assert.False(wrongThumb.Valid);

            // Tamper with payload
            File.WriteAllText(Path.Combine(appDir, "VisionStudio.Api.dll"), "tampered-payload");
            var tampered = IntegrityAndSigning.VerifyDirectorySignature(bundle, trustedThumbprint: thumb);
            Assert.False(tampered.Valid);
            Assert.Contains("app/VisionStudio.Api.dll", tampered.Checksums.MismatchedFiles);

            // Restore payload, add unlisted file
            File.WriteAllText(Path.Combine(appDir, "VisionStudio.Api.dll"), "api-payload");
            File.WriteAllText(Path.Combine(appDir, "rogue.dll"), "rogue");
            var unlisted = IntegrityAndSigning.VerifyDirectorySignature(bundle, trustedThumbprint: thumb);
            Assert.False(unlisted.Valid);
            Assert.Contains("app/rogue.dll", unlisted.Checksums.UnlistedFiles);
        }
    }

    [Fact]
    public void SbomGenerator_ProducesValidCycloneDx15WithNuGetAndNpmComponents()
    {
        var publishDir = Path.Combine(_lab, "publish");
        Directory.CreateDirectory(publishDir);
        File.WriteAllText(Path.Combine(publishDir, "VisionStudio.Api.dll"), "dll-bytes");
        File.WriteAllText(Path.Combine(publishDir, "VisionStudio.Api.deps.json"), """
        {
          "targets": {
            ".NETCoreApp,Version=v10.0": {
              "Microsoft.Data.Sqlite/11.0.1": {
                "runtime": { "lib/net10.0/Microsoft.Data.Sqlite.dll": {} }
              }
            }
          },
          "libraries": {
            "Microsoft.Data.Sqlite/11.0.1": { "type": "package" },
            "VisionStudio.Api/0.63.0": { "type": "project" }
          }
        }
        """);
        var npmLock = Path.Combine(_lab, "package-lock.json");
        File.WriteAllText(npmLock, """
        {
          "packages": {
            "": { "name": "frontend", "version": "0.63.0" },
            "node_modules/react": { "version": "19.3.1", "integrity": "sha512-abc123==" }
          }
        }
        """);

        var sbomPath = Path.Combine(_lab, "sbom.cdx.json");
        var count = SbomGenerator.GenerateCycloneDx(publishDir, sbomPath, npmLock, "0.63.0");
        Assert.Equal(3, count);

        var (valid, verifiedCount, error) = SbomGenerator.VerifyCycloneDx(sbomPath);
        Assert.True(valid, error);
        Assert.Equal(3, verifiedCount);

        var text = File.ReadAllText(sbomPath);
        Assert.Contains("pkg:nuget/Microsoft.Data.Sqlite@11.0.1", text);
        Assert.Contains("pkg:npm/react@19.3.1", text);
    }

    [Fact]
    public void PluginCompatibilityChecker_FlagsIncompatibleApiAndWorkerProtocolAndAllowlistMismatch()
    {
        var installDir = Path.Combine(_lab, "install");
        var dataRoot = Path.Combine(_lab, "data");
        Directory.CreateDirectory(Path.Combine(installDir, "plugins", "good.plugin"));
        Directory.CreateDirectory(Path.Combine(installDir, "plugins", "bad.api"));
        Directory.CreateDirectory(Path.Combine(dataRoot, "plugins", "bad.worker"));
        Directory.CreateDirectory(Path.Combine(dataRoot, "plugin-trust"));

        var goodDll = Path.Combine(installDir, "plugins", "good.plugin", "Good.dll");
        File.WriteAllText(goodDll, "good-dll");
        var goodSha = IntegrityAndSigning.ComputeFileSha256(goodDll);
        File.WriteAllText(Path.Combine(installDir, "plugins", "good.plugin", "plugin.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            id = "good.plugin",
            name = "Good Plugin",
            version = "1.0.0",
            entryAssembly = "Good.dll",
            minimumSdkApiVersion = 2,
            maximumSdkApiVersion = 2,
            assemblySha256 = goodSha,
            isolationMode = "WorkerProcess"
        }));
        File.WriteAllText(Path.Combine(installDir, "plugins", "good.plugin", "compatibility.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            pluginId = "good.plugin",
            minimumSdkApiVersion = 2,
            maximumSdkApiVersion = 2,
            workerProtocolVersion = 3
        }));

        File.WriteAllText(Path.Combine(installDir, "plugins", "bad.api", "BadApi.dll"), "bad-api");
        File.WriteAllText(Path.Combine(installDir, "plugins", "bad.api", "plugin.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            id = "bad.api",
            name = "Bad API",
            version = "1.0.0",
            entryAssembly = "BadApi.dll",
            minimumSdkApiVersion = 9,
            maximumSdkApiVersion = 10
        }));

        File.WriteAllText(Path.Combine(dataRoot, "plugins", "bad.worker", "BadWorker.dll"), "bad-worker");
        File.WriteAllText(Path.Combine(dataRoot, "plugins", "bad.worker", "plugin.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            id = "bad.worker",
            name = "Bad Worker",
            version = "1.0.0",
            entryAssembly = "BadWorker.dll",
            minimumSdkApiVersion = 2,
            maximumSdkApiVersion = 2,
            isolationMode = "WorkerProcess"
        }));
        File.WriteAllText(Path.Combine(dataRoot, "plugins", "bad.worker", "compatibility.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            pluginId = "bad.worker",
            minimumSdkApiVersion = 2,
            maximumSdkApiVersion = 2,
            workerProtocolVersion = 1
        }));

        // Register allowlist for good.plugin with exact matching SHA
        File.WriteAllText(Path.Combine(dataRoot, "plugin-trust", "allowed-assemblies.json"), JsonSerializer.Serialize(new[]
        {
            new { pluginId = "good.plugin", version = "1.0.0", assemblySha256 = goodSha, addedBy = "admin", source = "test", addedAt = DateTimeOffset.UtcNow }
        }));

        var report = PluginCompatibilityChecker.Check(installDir, dataRoot);
        Assert.Equal(3, report.TotalPlugins);
        Assert.Equal(1, report.CompatibleCount);
        Assert.Equal(2, report.IncompatibleCount);
        Assert.True(report.Plugins.Single(p => p.PluginId == "good.plugin").Compatible);
        Assert.False(report.Plugins.Single(p => p.PluginId == "bad.api").Compatible);
        Assert.False(report.Plugins.Single(p => p.PluginId == "bad.worker").Compatible);
    }

    [Fact]
    public void ConfigDataBackup_SeparatesTracks_AndRestoresDatabaseAndSiteConfig()
    {
        var installDir = Path.Combine(_lab, "install");
        var dataRoot = Path.Combine(_lab, "data");
        var backupDir = Path.Combine(_lab, "backup");
        Directory.CreateDirectory(installDir);
        Directory.CreateDirectory(Path.Combine(dataRoot, "site-config"));
        Directory.CreateDirectory(Path.Combine(dataRoot, "workflows"));

        File.WriteAllText(Path.Combine(installDir, "appsettings.json"), "{\"Host\":\"v1\"}");
        File.WriteAllText(Path.Combine(installDir, "build-info.json"), "{\"version\":\"0.63.0\"}");
        File.WriteAllText(Path.Combine(dataRoot, "site-config", "appsettings.site.json"), "{\"Site\":\"Line-A\"}");
        File.WriteAllText(Path.Combine(dataRoot, "workflows", "wf1.json"), "{\"id\":\"wf1\"}");

        var dbPath = Path.Combine(dataRoot, "visionstudio.db");
        CreateTestDatabase(dbPath, "BEFORE-UPGRADE", schemaVersion: 44);

        var manifest = ConfigDataBackup.CreateBackup(dataRoot, backupDir, installDir);
        Assert.True(manifest.HasDatabase);
        Assert.Equal(44, manifest.DatabaseSchemaVersion);
        Assert.True(manifest.ConfigFileCount >= 2);
        Assert.True(manifest.DataFileCount >= 2);
        Assert.True(File.Exists(Path.Combine(backupDir, "config", "site-config", "appsettings.site.json")));
        Assert.True(File.Exists(Path.Combine(backupDir, "data", "database", "visionstudio.db")));

        // Mutate live config + DB after backup
        File.WriteAllText(Path.Combine(dataRoot, "site-config", "appsettings.site.json"), "{\"Site\":\"CORRUPTED\"}");
        CreateTestDatabase(dbPath, "AFTER-UPGRADE", schemaVersion: 45);

        ConfigDataBackup.RestoreBackup(backupDir, dataRoot, installDir, force: true);
        Assert.Equal("{\"Site\":\"Line-A\"}", File.ReadAllText(Path.Combine(dataRoot, "site-config", "appsettings.site.json")));
        Assert.Equal("BEFORE-UPGRADE", ReadTestDatabaseLabel(dbPath));
    }

    [Fact]
    public void UpgradeOrchestrator_ExecutesHealthyUpgrade_AndAutoRollsBackOnPostUpgradeHealthFailure()
    {
        var installDir = Path.Combine(_lab, "install");
        var dataRoot = Path.Combine(_lab, "data");
        Directory.CreateDirectory(installDir);
        Directory.CreateDirectory(Path.Combine(dataRoot, "site-config"));
        File.WriteAllText(Path.Combine(installDir, "VisionStudio.Api.dll"), "v1-api");
        File.WriteAllText(Path.Combine(installDir, "appsettings.json"), "{\"ver\":1}");
        File.WriteAllText(Path.Combine(installDir, "build-info.json"), "{\"version\":\"0.62.0\"}");
        File.WriteAllText(Path.Combine(dataRoot, "site-config", "appsettings.site.json"), "{\"Site\":\"Prod\"}");
        var dbPath = Path.Combine(dataRoot, "visionstudio.db");
        CreateTestDatabase(dbPath, "V1-STATE", schemaVersion: 43);

        // Prepare signed offline bundle (v0.63.0)
        var bundleDir = Path.Combine(_lab, "bundle");
        var appDir = Path.Combine(bundleDir, "app");
        Directory.CreateDirectory(Path.Combine(appDir, "wwwroot"));
        File.WriteAllText(Path.Combine(appDir, "VisionStudio.Api.dll"), "v2-api");
        File.WriteAllText(Path.Combine(appDir, "appsettings.json"), "{\"ver\":2}");
        File.WriteAllText(Path.Combine(appDir, "VisionStudio.Plugin.Worker.dll"), "pw");
        File.WriteAllText(Path.Combine(appDir, "VisionStudio.Script.Worker.dll"), "sw");
        File.WriteAllText(Path.Combine(appDir, "VisionStudio.Api.deps.json"), "{\"libraries\":{\"Microsoft.Data.Sqlite/11.0.1\":{\"type\":\"package\"}}}");
        File.WriteAllText(Path.Combine(appDir, "wwwroot", "index.html"), "<html><body><div id=\"root\"></div></body></html>");
        File.WriteAllText(Path.Combine(appDir, "build-info.json"), "{\"version\":\"0.63.0\"}");
        File.WriteAllText(Path.Combine(bundleDir, "manifest.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            product = "VisionStudio.WorkflowCore",
            version = "0.63.0",
            targetRid = "win-x64",
            selfContained = true,
            builtAt = DateTimeOffset.UtcNow,
            commit = "deadbeef",
            branch = "main",
            apiDllSha256 = IntegrityAndSigning.ComputeFileSha256(Path.Combine(appDir, "VisionStudio.Api.dll")),
            sbomFile = "sbom.cdx.json",
            checksumFile = "SHA256SUMS",
            signatureFile = "signature.json",
            requiredAssets = new[] { "VisionStudio.Api.dll", "appsettings.json", "wwwroot/index.html" }
        }));
        SbomGenerator.GenerateCycloneDx(appDir, Path.Combine(bundleDir, "sbom.cdx.json"), productVersion: "0.63.0");
        var pfx = Path.Combine(_lab, "release.pfx");
        var thumb = IntegrityAndSigning.CreateSelfSignedSigningPfx(pfx, "pw123");
        IntegrityAndSigning.SignDirectory(bundleDir, pfx, "pw123");

        // Case A: Simulated post-upgrade failure (host migrates DB & config, then /healthz reports degraded -> MUST auto-rollback!)
        using var server = new StubHealthServer();
        server.Healthy = false;
        server.Start();

        var failReport = UpgradeOrchestrator.ExecuteUpgrade(new UpgradeExecutionOptions(
            BundleDir: bundleDir,
            InstallDir: installDir,
            DataRoot: dataRoot,
            BaseUrl: server.BaseUrl,
            TrustedThumbprint: thumb,
            MinFreeMb: 1,
            HealthTimeoutSeconds: 5,
            CheckFrontend: true,
            StopHook: () => { },
            StartHook: () =>
            {
                // On first start (new version), simulate schema migration + degraded health; on rollback restart, turn healthy!
                if (File.ReadAllText(Path.Combine(installDir, "VisionStudio.Api.dll")) == "v2-api")
                {
                    CreateTestDatabase(dbPath, "V2-BROKEN-MIGRATION", schemaVersion: 44);
                    File.WriteAllText(Path.Combine(dataRoot, "site-config", "appsettings.site.json"), "{\"Site\":\"MutatedByV2\"}");
                    server.Healthy = false;
                }
                else
                {
                    server.Healthy = true;
                }
            }));

        Assert.Equal("RolledBack", failReport.Outcome);
        Assert.True(failReport.RolledBack);
        Assert.True(failReport.RollbackSucceeded);
        Assert.Equal("v1-api", File.ReadAllText(Path.Combine(installDir, "VisionStudio.Api.dll")));
        Assert.Equal("V1-STATE", ReadTestDatabaseLabel(dbPath));
        Assert.Equal("{\"Site\":\"Prod\"}", File.ReadAllText(Path.Combine(dataRoot, "site-config", "appsettings.site.json")));

        // Case B: Healthy upgrade succeeds and writes report
        server.Healthy = true;
        var okReport = UpgradeOrchestrator.ExecuteUpgrade(new UpgradeExecutionOptions(
            BundleDir: bundleDir,
            InstallDir: installDir,
            DataRoot: dataRoot,
            BaseUrl: server.BaseUrl,
            TrustedThumbprint: thumb,
            MinFreeMb: 1,
            HealthTimeoutSeconds: 10,
            CheckFrontend: true,
            StopHook: () => { },
            StartHook: () => { server.Healthy = true; }));

        Assert.Equal("Succeeded", okReport.Outcome);
        Assert.False(okReport.RolledBack);
        Assert.Equal("v2-api", File.ReadAllText(Path.Combine(installDir, "VisionStudio.Api.dll")));
        Assert.True(Directory.Exists(installDir + ".previous"));
        Assert.True(Directory.EnumerateFiles(Path.Combine(dataRoot, "upgrade-reports"), "*.json").Count() >= 2);
    }

    [Fact]
    public void OfflineToolCliSubprocess_PreflightRejectsOverlappingDataRoot()
    {
        var toolDll = Path.Combine(AppContext.BaseDirectory, "VisionStudio.OfflineTool.dll");
        Assert.True(File.Exists(toolDll), $"Missing {toolDll}");

        var installDir = Path.Combine(_lab, "cli-install");
        var badDataRoot = Path.Combine(_lab, "cli-install.previous", "data");
        Directory.CreateDirectory(installDir);

        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add(toolDll);
        psi.ArgumentList.Add("preflight");
        psi.ArgumentList.Add("--install-dir");
        psi.ArgumentList.Add(installDir);
        psi.ArgumentList.Add("--data-root");
        psi.ArgumentList.Add(badDataRoot);

        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();

        Assert.Equal(2, proc.ExitCode);
        Assert.Contains("PathSeparation", stdout);
        Assert.Contains("\"passed\": false", stdout);
    }

    private static void CreateTestDatabase(string path, string label, int schemaVersion)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var connStr = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
        using var conn = new SqliteConnection(connStr);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            CREATE TABLE IF NOT EXISTS schema_info (id INTEGER PRIMARY KEY CHECK(id=1), version INTEGER NOT NULL);
            INSERT OR REPLACE INTO schema_info(id, version) VALUES(1, {schemaVersion});
            CREATE TABLE IF NOT EXISTS probe (id INTEGER PRIMARY KEY, label TEXT NOT NULL);
            INSERT OR REPLACE INTO probe(id, label) VALUES(1, '{label}');
            """;
        cmd.ExecuteNonQuery();
    }

    private static string ReadTestDatabaseLabel(string path)
    {
        var connStr = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        using var conn = new SqliteConnection(connStr);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT label FROM probe WHERE id=1;";
        return Convert.ToString(cmd.ExecuteScalar()) ?? "";
    }

    private sealed class StubHealthServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private Task? _loop;

        public StubHealthServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}";
        }

        public string BaseUrl { get; }
        public volatile bool Healthy = true;

        public void Start() => _loop = Task.Run(ServeAsync);

        private async Task ServeAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    using var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    using var stream = client.GetStream();
                    var buf = new byte[4096];
                    var read = await stream.ReadAsync(buf, _cts.Token);
                    var reqText = Encoding.ASCII.GetString(buf, 0, read);
                    var firstLine = reqText.Split('\n')[0];

                    string statusLine;
                    string body;
                    string contentType;
                    if (firstLine.Contains("GET /healthz", StringComparison.Ordinal))
                    {
                        statusLine = Healthy ? "HTTP/1.1 200 OK" : "HTTP/1.1 503 Service Unavailable";
                        body = Healthy
                            ? "{\"status\":\"ok\",\"ready\":true,\"productionReady\":true}"
                            : "{\"status\":\"degraded\",\"ready\":false,\"productionReady\":false}";
                        contentType = "application/json";
                    }
                    else
                    {
                        statusLine = "HTTP/1.1 200 OK";
                        body = "<html><body><div id=\"root\"></div></body></html>";
                        contentType = "text/html";
                    }

                    var payload = Encoding.UTF8.GetBytes(
                        $"{statusLine}\r\nContent-Type: {contentType}\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}");
                    await stream.WriteAsync(payload, _cts.Token);
                }
                catch (OperationCanceledException) { break; }
                catch { /* transient socket errors during shutdown */ }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch { /* ignore */ }
            _cts.Dispose();
        }
    }
}
