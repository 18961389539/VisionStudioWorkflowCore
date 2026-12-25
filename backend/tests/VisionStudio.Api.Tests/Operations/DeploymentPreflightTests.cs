using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using VisionStudio.Abstractions;
using VisionStudio.OfflineTool;

namespace VisionStudio.Api.Tests;

public sealed class DeploymentPreflightTests : IClassFixture<VisionStudioApiFactory>
{
    private readonly HttpClient _client;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public DeploymentPreflightTests(VisionStudioApiFactory factory) => _client = factory.CreateClient();

    [Fact]
    public async Task Api_DeploymentPreflight_ReturnsAll12Checks()
    {
        var response = await _client.GetAsync("/api/diagnostics/deployment-preflight");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var report = await response.Content.ReadFromJsonAsync<DeploymentPreflightReport>(JsonOptions);
        Assert.NotNull(report);
        Assert.Equal("Api", report!.Mode);
        Assert.Equal(12, report.Checks.Count);
        Assert.Equal(12, report.Summary.Total);

        var expectedIds = new[]
        {
            "dotnet-runtime",
            "opencv-native",
            "jlvision",
            "camera-drivers",
            "gpu-cuda",
            "port-availability",
            "folder-permissions",
            "disk-space",
            "worker-isolation",
            "pdf-browser",
            "license-status",
            "clock-sync"
        };
        foreach (var id in expectedIds)
            Assert.Contains(report.Checks, c => c.Id == id);
    }

    [Fact]
    public void Probes_CheckPorts_DetectsConflict_And_ParsesUrls()
    {
        var ports = DeploymentEnvironmentProbes.ParseUrlsToPorts(["http://0.0.0.0:5010;https://*:5443"]);
        Assert.Equal(new[] { 5010, 5443 }, ports);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;

        var conflict = DeploymentEnvironmentProbes.CheckPorts([boundPort], selfListeningMode: false);
        Assert.Equal(DeploymentCheckStatus.Fail, conflict.Status);
        Assert.True(conflict.Blocking);

        var selfMode = DeploymentEnvironmentProbes.CheckPorts([boundPort], selfListeningMode: true);
        Assert.Equal(DeploymentCheckStatus.Pass, selfMode.Status);
    }

    [Fact]
    public void Probes_FolderPermissions_And_DiskSpace_ValidatePaths()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"vs-preflight-test-{Guid.NewGuid():N}");
        try
        {
            var pass = DeploymentEnvironmentProbes.CheckFolderPermissions([
                new DeploymentDirectoryProbe("TempProbe", tempRoot, RequireWrite: true, Required: true)
            ]);
            Assert.Equal(DeploymentCheckStatus.Pass, pass.Status);

            var missing = Path.Combine(tempRoot, "does-not-exist");
            var fail = DeploymentEnvironmentProbes.CheckFolderPermissions([
                new DeploymentDirectoryProbe("MissingInstall", missing, RequireWrite: false, Required: true)
            ]);
            Assert.Equal(DeploymentCheckStatus.Fail, fail.Status);

            var disk = DeploymentEnvironmentProbes.CheckDiskSpace([("Temp", tempRoot)], warnBelowMb: 1, failBelowMb: 0);
            Assert.Equal(DeploymentCheckStatus.Pass, disk.Status);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void OfflineTool_DeploymentDiagnosticsRunner_Produces12Checks()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"vs-cli-preflight-{Guid.NewGuid():N}");
        var installDir = Path.Combine(tempDir, "app");
        var dataRoot = Path.Combine(tempDir, "data");
        Directory.CreateDirectory(installDir);
        Directory.CreateDirectory(dataRoot);
        try
        {
            var report = DeploymentDiagnosticsRunner.Run(new DeployCheckOptions(
                InstallDir: installDir,
                DataRoot: dataRoot,
                Ports: [],
                ProbeBrowserVersion: false));

            Assert.Equal("Cli", report.Mode);
            Assert.Equal(12, report.Checks.Count);
            // Empty installDir should flag missing OpenCV and Worker binaries
            Assert.Contains(report.Checks, c => c.Id == "opencv-native" && c.Status == DeploymentCheckStatus.Fail);
            Assert.Contains(report.Checks, c => c.Id == "worker-isolation" && c.Status == DeploymentCheckStatus.Fail);
            Assert.False(report.Ready);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
