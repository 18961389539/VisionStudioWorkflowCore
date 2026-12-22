using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using VisionStudio.Api;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Tests;

/// <summary>
/// 独立生产运行界面的换型依赖分类：相机/标定/模型依赖必须能单独定位，
/// 否则操作员只看到“依赖不匹配”而无法判断该找设备工程师还是视觉工程师。
/// </summary>
public sealed class ProductionOperatorConsoleTests
{
    [Fact]
    public void BuildDependencyChecks_GroupsDriftsIntoOperatorFacingCategories()
    {
        var manifest = Manifest();
        var drifts = new[]
        {
            new RuntimeDependencyDrift("Camera", "cam-1", "hash-a", "hash-b", "camera configuration changed"),
            new RuntimeDependencyDrift("CameraHardware", "cam-1", "serial-a", "serial-b", "camera replaced"),
            new RuntimeDependencyDrift("Calibration", "cal-1:v2", "snap-a", "snap-b", "calibration missing"),
            new RuntimeDependencyDrift("ModelAsset", "model-1:v3", "sha-a", "sha-b", "model file changed")
        };

        var checks = ProductionOperatorConsoleService.BuildDependencyChecks(manifest, drifts);

        var camera = checks.Single(x => x.Category == "Camera");
        Assert.False(camera.Passed);
        Assert.Equal(2, camera.Drifts.Count);
        var calibration = checks.Single(x => x.Category == "Calibration");
        Assert.False(calibration.Passed);
        Assert.Single(calibration.Drifts);
        var model = checks.Single(x => x.Category == "ModelAsset");
        Assert.False(model.Passed);
        Assert.Single(model.Drifts);
        Assert.True(checks.Single(x => x.Category == "Device").Passed);
        Assert.True(checks.Single(x => x.Category == "WorkflowModule").Passed);
    }

    [Fact]
    public void BuildDependencyChecks_AllCategoriesPassWhenNoDrifts()
    {
        var checks = ProductionOperatorConsoleService.BuildDependencyChecks(Manifest(), []);

        Assert.All(checks, check => Assert.True(check.Passed));
        Assert.Contains(checks, check => check.Category == "Camera");
        Assert.Contains(checks, check => check.Category == "Calibration");
        Assert.Contains(checks, check => check.Category == "ModelAsset");
    }

    [Fact]
    public async Task OperatorConsoleEndpoint_ReturnsSnapshotForAdministrator()
    {
        using var factory = new SecureVisionStudioApiFactory();
        using var admin = factory.CreateFreshClient();
        (await admin.PostAsJsonAsync("/api/auth/bootstrap", new
        {
            username = "admin", displayName = "Administrator", password = "AdminPass!234"
        })).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync("/api/auth/login", new
        {
            username = "admin", password = "AdminPass!234"
        })).EnsureSuccessStatusCode();

        using var response = await admin.GetAsync("/api/production/operator-console");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Stopped", json.RootElement.GetProperty("status").GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Array, json.RootElement.GetProperty("recentTraces").ValueKind);
        Assert.Equal(JsonValueKind.Array, json.RootElement.GetProperty("assets").ValueKind);
    }

    [Fact]
    public void RuntimeOnlyPolicy_AllowsRecipePreflightAndSwitchForOperatorStations()
    {
        Assert.True(RuntimeOnlyPolicy.IsMutationAllowed("/api/production/recipe-preflight", "POST"));
        Assert.True(RuntimeOnlyPolicy.IsMutationAllowed("/api/production/recipe-switch", "POST"));
        Assert.False(RuntimeOnlyPolicy.IsMutationAllowed("/api/production/config", "PUT"));
    }

    private static RuntimeDependencyManifest Manifest() => new(
        7,
        "manifest-hash",
        DateTimeOffset.UtcNow,
        new EngineRuntimeDependency("VisionStudio.Engine", "0.63.0", "0.63.0", "bin-hash"),
        Plugins: [],
        Cameras: [],
        Devices: [],
        Robots: [],
        Calibrations: [],
        Modules: [],
        ModelAssets: []);
}