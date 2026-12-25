using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VisionStudio.Abstractions;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Engine;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Robot;
using VisionStudio.OfflineTool;

namespace VisionStudio.Api.Tests;

public sealed class CommercialDeliveryTests : IDisposable
{
    private readonly string _lab = Path.Combine(Path.GetTempPath(), "vs-delivery-tests-" + Guid.NewGuid().ToString("N"));

    public CommercialDeliveryTests()
    {
        Directory.CreateDirectory(_lab);
    }

    public void Dispose()
    {
        try { Directory.Delete(_lab, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public void UpgradePreflight_BlocksDowngradeAndIncompatibleDbSchema()
    {
        var bundle = Path.Combine(_lab, "bundle");
        var appDir = Path.Combine(bundle, "app");
        var installDir = Path.Combine(_lab, "install");
        var dataRoot = Path.Combine(_lab, "data");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(installDir);
        Directory.CreateDirectory(dataRoot);

        File.WriteAllText(Path.Combine(appDir, "VisionStudio.Api.dll"), "api");
        File.WriteAllText(Path.Combine(installDir, "build-info.json"), JsonSerializer.Serialize(new { version = "1.2.0" }));
        UpgradeOrchestrator.UpdateVersionFloor(dataRoot, "1.3.0", 53, "upg-prev");

        File.WriteAllText(Path.Combine(bundle, "manifest.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            product = "VisionStudio",
            version = "1.1.0",
            targetRid = "win-x64",
            selfContained = true,
            builtAt = DateTimeOffset.UtcNow,
            commit = "abc",
            branch = "main",
            apiDllSha256 = "00",
            sbomFile = "sbom.cdx.json",
            checksumFile = "SHA256SUMS",
            signatureFile = "signature.json",
            requiredAssets = new[] { "VisionStudio.Api.dll" },
            minDbSchemaVersion = 50,
            targetDbSchemaVersion = 52
        }));
        SbomGenerator.GenerateCycloneDx(appDir, Path.Combine(bundle, "sbom.cdx.json"), productVersion: "1.1.0");

        var pfx = Path.Combine(_lab, "rel.pfx");
        var thumb = IntegrityAndSigning.CreateSelfSignedSigningPfx(pfx, "pass123", "CN=TestRelease", "RSA");
        IntegrityAndSigning.SignDirectory(bundle, pfx, "pass123", "RSA-SHA256");

        // Create live DB with schema v53 (> targetDbSchemaVersion 52)
        var dbPath = Path.Combine(dataRoot, "visionstudio.db");
        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE schema_info (id INTEGER PRIMARY KEY, version INTEGER NOT NULL); INSERT INTO schema_info VALUES(1, 53);";
            cmd.ExecuteNonQuery();
        }

        var preflight = UpgradeOrchestrator.RunPreflight(bundle, installDir, dataRoot, trustedThumbprint: thumb);
        Assert.False(preflight.Passed);
        Assert.Contains(preflight.Steps, s => s.Name == "AntiRollbackVersion" && !s.Passed);
        Assert.Contains(preflight.Steps, s => s.Name == "DatabaseMigrationVersion" && !s.Passed);

        // Even with allowDowngrade = true, incompatible DB schema remains blocking
        var preflightDowngrade = UpgradeOrchestrator.RunPreflight(bundle, installDir, dataRoot, trustedThumbprint: thumb, allowDowngrade: true);
        Assert.False(preflightDowngrade.Passed);
        Assert.Contains(preflightDowngrade.Steps, s => s.Name == "AntiRollbackVersion" && s.Passed);
        Assert.Contains(preflightDowngrade.Steps, s => s.Name == "DatabaseMigrationVersion" && !s.Passed);
    }

    [Fact]
    public async Task CommercialLicenseService_ImportVerifyRevokeAndEnforce()
    {
        var env = new StubWebHostEnvironment(_lab);
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataRoot"] = _lab
        }).Build();
        var db = new SqliteMetadataDatabase(env, cfg);
        await db.EnsureInitializedAsync();
        var opts = new StubOptionsMonitor<LicenseOptions>(new LicenseOptions { EnforcementMode = LicenseEnforcementMode.Strict });
        var svc = new CommercialLicenseService(db, opts, env, cfg, NullLogger<CommercialLicenseService>.Instance);

        var fp = svc.GetFingerprint().Fingerprint;
        Assert.False(string.IsNullOrWhiteSpace(fp));

        var pfx = Path.Combine(_lab, "lic.pfx");
        IntegrityAndSigning.CreateSelfSignedSigningPfx(pfx, "pass123", "CN=TestLic", "RSA");

        var lic = CommercialLicenseValidator.CreateSignedLicense(
            "LIC-TEST-001", "Acme Corp", "Enterprise", DateTimeOffset.UtcNow.AddDays(30),
            [fp], ["engineering_templates"], ["ImageSource", "DefectDetect"], ["OpenCv"],
            10, 4, pfx, "pass123");

        var imported = await svc.ImportLicenseAsync(lic, "admin");
        Assert.True(imported.Valid);
        Assert.Equal("Acme Corp", imported.Customer);

        // Feature & node checks pass for entitled items, fail for unentitled
        var okFeature = await svc.EnforceFeatureAsync("engineering_templates", "engineer");
        Assert.True(okFeature.Allowed);
        await Assert.ThrowsAsync<ApiForbiddenException>(() => svc.EnforceFeatureAsync("3d_metrology", "engineer"));
        await Assert.ThrowsAsync<ApiForbiddenException>(() => svc.EnforceWorkflowNodesAsync(["UnlicensedNode"], 1, "engineer"));

        // Import CRL revoking LIC-TEST-001
        var crl = CommercialLicenseValidator.CreateSignedCrl(
            "CRL-001", [new RevokedLicenseEntry("LIC-TEST-001", DateTimeOffset.UtcNow, "Compromised")], pfx, "pass123");
        var crlRes = await svc.ImportCrlAsync(crl, "admin");
        Assert.True(crlRes.Valid);

        var afterRevoke = await svc.GetCurrentStatusAsync();
        Assert.False(afterRevoke.Valid);
        Assert.True(afterRevoke.Revoked);

        var audits = await svc.QueryAuditAsync(20);
        Assert.Contains(audits, a => a.EventType == "license.import" && a.Outcome == "Success");
        Assert.Contains(audits, a => a.EventType == "license.feature_check" && a.Outcome == "Denied");
    }

    [Fact]
    public async Task EngineeringTemplateStore_CreateInstantiateDiffAndRollback()
    {
        var env = new StubWebHostEnvironment(_lab);
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataRoot"] = Path.Combine(_lab, "tmpl-data")
        }).Build();
        var db = new SqliteMetadataDatabase(env, cfg);
        await db.EnsureInitializedAsync();

        var licOpts = new StubOptionsMonitor<LicenseOptions>(new LicenseOptions { EnforcementMode = LicenseEnforcementMode.Disabled });
        var licSvc = new CommercialLicenseService(db, licOpts, env, cfg, NullLogger<CommercialLicenseService>.Instance);

        var jobs = new JobStore(db);
        var plugins = new PluginManager(new VisionNodeRegistry(), NullLogger<PluginManager>.Instance);
        var cameras = new CameraManager();
        var lights = new LightControllerManager();
        var robots = new RobotManager();

        var store = new EngineeringTemplateStore(db, jobs, plugins, cameras, lights, robots, licSvc);

        var wf1 = new WorkflowDefinition(
            "wf-tmpl",
            "Template WF",
            [new NodeDefinition("n1", "ImageSource", "Capture", null, new Dictionary<string, JsonElement>
            {
                ["cameraId"] = JsonSerializer.SerializeToElement("CAM_SLOT_1"),
                ["exposure"] = JsonSerializer.SerializeToElement(1000)
            })],
            []);

        var created = await store.CreateAsync(new CreateEngineeringTemplateRequest(
            Id: "aoi-line-a",
            Name: "AOI Standard",
            Description: "Standard inspection",
            Category: "AOI",
            Workflow: wf1,
            ParametersSchema: [new TemplateParameterDefinition("exposure", "number", JsonSerializer.SerializeToElement(1000), true, 100, 10000, "n1.exposure")],
            DefaultParameters: new Dictionary<string, JsonElement> { ["exposure"] = JsonSerializer.SerializeToElement(1500) },
            DeviceSlots: [new TemplateDeviceSlot("CAM_SLOT_1", "camera", "cam-default", "cameraId", "Main camera", true)]), "engineer");

        Assert.Equal(1, created.Summary.LatestVersion);

        var wf2 = wf1 with
        {
            Nodes = [.. wf1.Nodes, new NodeDefinition("n2", "DefectDetect", "Inspect", null, new Dictionary<string, JsonElement>())]
        };
        await store.AppendVersionAsync("aoi-line-a", new AppendEngineeringTemplateVersionRequest(wf2), "engineer");

        var diff = await store.DiffVersionsAsync("aoi-line-a", 1, 2);
        Assert.Single(diff.NodeChanges);
        Assert.Equal("Added", diff.NodeChanges[0].ChangeKind);

        var inst = await store.InstantiateAsync("aoi-line-a", 1, new InstantiateEngineeringTemplateRequest(
            TargetJobId: "job-station-1",
            StationId: "Station-1",
            Parameters: new Dictionary<string, JsonElement> { ["exposure"] = JsonSerializer.SerializeToElement(2500) },
            DeviceOverrides: [new DeviceOverrideEntry("CAM_SLOT_1", "basler-cam-09")]), "engineer");

        Assert.Equal("job-station-1", inst.JobId);
        Assert.Equal(1, inst.JobVersion);

        var jobSnap = await jobs.GetVersionAsync("job-station-1", 1, CancellationToken.None);
        Assert.NotNull(jobSnap);
        Assert.Equal("basler-cam-09", jobSnap!.Workflow.Nodes[0].Parameters!["cameraId"].GetString());
        Assert.Equal(2500, jobSnap.Workflow.Nodes[0].Parameters!["exposure"].GetInt32());

        // Instantiate v2 then rollback to v1 snapshot
        await store.InstantiateAsync("aoi-line-a", 2, new InstantiateEngineeringTemplateRequest(
            TargetJobId: "job-station-1",
            StationId: "Station-1",
            DeviceOverrides: [new DeviceOverrideEntry("CAM_SLOT_1", "basler-cam-09")]), "engineer");

        var snapshots = await store.ListProjectSnapshotsAsync("job-station-1");
        Assert.Equal(2, snapshots.Count);

        var restored = await store.RollbackProjectAsync("job-station-1", snapshots[0].SnapshotId, "engineer");
        Assert.Equal(3, restored.Version);
        Assert.Single(restored.Workflow.Nodes);
    }

    private sealed class StubOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class StubWebHostEnvironment(string root) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "VisionStudio.Api.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = root;
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
