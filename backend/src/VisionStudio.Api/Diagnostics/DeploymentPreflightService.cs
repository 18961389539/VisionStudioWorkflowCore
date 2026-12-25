using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Options;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms.Contracts;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Media;
using VisionStudio.Api.Security;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Api.Diagnostics;

public sealed class DeploymentPreflightService(
    IWebHostEnvironment environment,
    IConfiguration configuration,
    IEnumerable<ICameraAdapterProvider> cameraAdapters,
    CameraManager cameras,
    PluginWorkerSupervisor pluginWorkers,
    ScriptWorkerSupervisor scriptWorkers,
    IOptions<PluginWorkerOptions> pluginWorkerOptions,
    IOptions<SecurityOptions> securityOptions)
{
    public DeploymentPreflightReport Run(bool probeBrowserVersion = false, string? ntpServer = null)
    {
        var contentRoot = environment.ContentRootPath;
        var dataRoot = VisionStudioDataRoot.Resolve(contentRoot, configuration);
        var mediaRoot = VisionStudioDataRoot.ResolveMediaRoot(contentRoot, configuration["MediaLibrary:RootPath"], configuration);
        var logsDir = Path.Combine(dataRoot, "logs");
        var pluginsDir = Path.Combine(contentRoot, "plugins");
        var tempDir = Path.GetTempPath();

        var checks = new List<DeploymentCheckItem>(12)
        {
            DeploymentEnvironmentProbes.CheckDotNetRuntime(),
            CheckOpenCvNative(),
            CheckJlVision(),
            CheckCameraDrivers(),
            DeploymentEnvironmentProbes.CheckGpuAndCuda(),
            DeploymentEnvironmentProbes.CheckPorts(ResolveConfiguredPorts(), selfListeningMode: true),
            DeploymentEnvironmentProbes.CheckFolderPermissions([
                new DeploymentDirectoryProbe("InstallDir", contentRoot, RequireWrite: false, Required: true),
                new DeploymentDirectoryProbe("DataRoot", dataRoot, RequireWrite: true, Required: true),
                new DeploymentDirectoryProbe("MediaRoot", mediaRoot, RequireWrite: true, Required: true),
                new DeploymentDirectoryProbe("LogsDir", logsDir, RequireWrite: true, Required: true),
                new DeploymentDirectoryProbe("TempDir", tempDir, RequireWrite: true, Required: true),
                new DeploymentDirectoryProbe("PluginsDir", pluginsDir, RequireWrite: true, Required: false)
            ]),
            DeploymentEnvironmentProbes.CheckDiskSpace([
                ("InstallDir", contentRoot),
                ("DataRoot", dataRoot),
                ("MediaRoot", mediaRoot),
                ("TempDir", tempDir)
            ]),
            CheckWorkerIsolation(contentRoot),
            DeploymentEnvironmentProbes.CheckPdfBrowser(probeBrowserVersion),
            CheckLicenseStatus(),
            DeploymentEnvironmentProbes.CheckClockSync(ntpServer)
        };

        return DeploymentPreflightReport.Build("Api", checks);
    }

    private static DeploymentCheckItem CheckOpenCvNative()
    {
        var registry = AlgorithmPackageRegistry.Default;
        var status = registry.ListStatuses().FirstOrDefault(s => string.Equals(s.Id, AlgorithmPackageIds.OpenCv, StringComparison.OrdinalIgnoreCase));
        if (status is null)
        {
            return new DeploymentCheckItem(
                Id: "opencv-native",
                Name: "OpenCV Native Library",
                Category: "Algorithms",
                Status: DeploymentCheckStatus.Fail,
                Blocking: true,
                Summary: "OpenCV algorithm package is not registered.",
                Remediation: "Ensure VisionStudio.Algorithms.OpenCv and native OpenCvSharpExtern binaries are deployed.");
        }

        if (status.State != AlgorithmPackageState.Loaded)
        {
            return new DeploymentCheckItem(
                Id: "opencv-native",
                Name: "OpenCV Native Library",
                Category: "Algorithms",
                Status: DeploymentCheckStatus.Fail,
                Blocking: true,
                Summary: $"OpenCV package unavailable (state={status.State}).",
                Detail: status.LoadError,
                Remediation: "Verify OpenCvSharpExtern native binary and VC++ / system dependencies.");
        }

        try
        {
            var backend = registry.RequireBackend<IOpenCvAlgorithmBackend>(AlgorithmPackageIds.OpenCv);
            var version = backend.GetVersionString();
            return new DeploymentCheckItem(
                Id: "opencv-native",
                Name: "OpenCV Native Library",
                Category: "Algorithms",
                Status: DeploymentCheckStatus.Pass,
                Blocking: true,
                Summary: $"OpenCV native runtime ready ({version}).",
                Metrics: new Dictionary<string, string> { ["nativeVersion"] = version });
        }
        catch (Exception ex)
        {
            return new DeploymentCheckItem(
                Id: "opencv-native",
                Name: "OpenCV Native Library",
                Category: "Algorithms",
                Status: DeploymentCheckStatus.Fail,
                Blocking: true,
                Summary: $"OpenCV native runtime probe failed: {ex.Message}",
                Remediation: "Verify OpenCvSharpExtern native binary and OS runtime dependencies.");
        }
    }

    private static DeploymentCheckItem CheckJlVision()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return new DeploymentCheckItem(
                Id: "jlvision",
                Name: "JLVision Dependency",
                Category: "Algorithms",
                Status: DeploymentCheckStatus.Skip,
                Blocking: false,
                Summary: $"JLVision is only supported on win-x64 (current: {RuntimeInformation.RuntimeIdentifier}).");
        }

        var registry = AlgorithmPackageRegistry.Default;
        var status = registry.ListStatuses().FirstOrDefault(s => string.Equals(s.Id, AlgorithmPackageIds.JlVision, StringComparison.OrdinalIgnoreCase));
        if (status is null)
        {
            return new DeploymentCheckItem(
                Id: "jlvision",
                Name: "JLVision Dependency",
                Category: "Algorithms",
                Status: DeploymentCheckStatus.Warn,
                Blocking: false,
                Summary: "JLVision package is not installed; falling back to OpenCV algorithms.",
                Remediation: "Deploy VisionStudio.Algorithms.JLVision and JLVision native DLLs if commercial operators are required.");
        }

        if (status.State == AlgorithmPackageState.Unlicensed)
        {
            return new DeploymentCheckItem(
                Id: "jlvision",
                Name: "JLVision Dependency",
                Category: "Algorithms",
                Status: DeploymentCheckStatus.Warn,
                Blocking: false,
                Summary: "JLVision installed, but commercial license is missing or invalid.",
                Detail: status.LicenseError,
                Remediation: "Configure a valid commercial license file for JLVision package.");
        }

        if (status.State != AlgorithmPackageState.Loaded)
        {
            return new DeploymentCheckItem(
                Id: "jlvision",
                Name: "JLVision Dependency",
                Category: "Algorithms",
                Status: DeploymentCheckStatus.Fail,
                Blocking: false,
                Summary: $"JLVision load failed (state={status.State}).",
                Detail: status.LoadError,
                Remediation: "Ensure JLVision native DLLs and dependencies are present in the application directory.");
        }

        try
        {
            var backend = registry.RequireBackend<IJlVisionRuntimeBackend>(AlgorithmPackageIds.JlVision);
            var version = backend.GetSystemVersion();
            return new DeploymentCheckItem(
                Id: "jlvision",
                Name: "JLVision Dependency",
                Category: "Algorithms",
                Status: DeploymentCheckStatus.Pass,
                Blocking: false,
                Summary: $"JLVision native runtime ready ({version}).",
                Metrics: new Dictionary<string, string> { ["nativeVersion"] = version });
        }
        catch (Exception ex)
        {
            return new DeploymentCheckItem(
                Id: "jlvision",
                Name: "JLVision Dependency",
                Category: "Algorithms",
                Status: DeploymentCheckStatus.Fail,
                Blocking: false,
                Summary: $"JLVision native runtime probe failed: {ex.Message}",
                Remediation: "Verify JLVision native DLLs, dongle/runtime dependencies, and PATH.");
        }
    }

    private DeploymentCheckItem CheckCameraDrivers()
    {
        var adapters = cameraAdapters.ToArray();
        var available = adapters.Where(a => a.IsSdkAvailable).Select(a => $"{a.Vendor}({a.Driver})").ToArray();
        var unavailable = adapters.Where(a => !a.IsSdkAvailable).Select(a => $"{a.Vendor}: {a.SdkError ?? "SDK not found"}").ToArray();
        var sdkFailures = CameraSdkDiagnostics.Snapshot();
        var activeCameras = cameras.List();

        var metrics = new Dictionary<string, string>
        {
            ["registeredAdapters"] = adapters.Length.ToString(CultureInfo.InvariantCulture),
            ["availableAdapters"] = available.Length.ToString(CultureInfo.InvariantCulture),
            ["configuredCameras"] = activeCameras.Count.ToString(CultureInfo.InvariantCulture),
            ["sdkSilentFailures"] = sdkFailures.Sum(f => f.Failures).ToString(CultureInfo.InvariantCulture)
        };

        if (adapters.Length == 0 || available.Length == 0)
        {
            return new DeploymentCheckItem(
                Id: "camera-drivers",
                Name: "Camera Drivers",
                Category: "Hardware",
                Status: DeploymentCheckStatus.Warn,
                Blocking: false,
                Summary: "No vendor camera SDK (Basler Pylon / Hikrobot MVS) detected; only file/simulated cameras available.",
                Detail: unavailable.Length > 0 ? string.Join("; ", unavailable) : "No camera adapter providers registered.",
                Remediation: "Install Basler Pylon or Hikrobot MVS SDK if industrial hardware cameras are used.",
                Metrics: metrics);
        }

        if (sdkFailures.Count > 0)
        {
            return new DeploymentCheckItem(
                Id: "camera-drivers",
                Name: "Camera Drivers",
                Category: "Hardware",
                Status: DeploymentCheckStatus.Warn,
                Blocking: false,
                Summary: $"Available SDKs: {string.Join(", ", available)}; {sdkFailures.Count} SDK operation(s) recorded failures.",
                Detail: string.Join("; ", sdkFailures.Select(f => $"{f.Driver}.{f.Operation} ({f.Failures}x: {f.LastError})")),
                Remediation: "Inspect camera SDK installation and GigE/USB3 driver permissions.",
                Metrics: metrics);
        }

        return new DeploymentCheckItem(
            Id: "camera-drivers",
            Name: "Camera Drivers",
            Category: "Hardware",
            Status: DeploymentCheckStatus.Pass,
            Blocking: false,
            Summary: $"Camera SDKs ready: {string.Join(", ", available)}.",
            Detail: unavailable.Length > 0 ? $"Unavailable optional SDKs: {string.Join("; ", unavailable)}" : null,
            Metrics: metrics);
    }

    private DeploymentCheckItem CheckWorkerIsolation(string contentRoot)
    {
        var baseDir = AppContext.BaseDirectory;
        var requiredArtifacts = new[]
        {
            "VisionStudio.Plugin.Worker.dll",
            "VisionStudio.Plugin.Worker.runtimeconfig.json",
            "VisionStudio.Script.Worker.dll",
            "VisionStudio.Script.Worker.runtimeconfig.json"
        };

        var missing = requiredArtifacts
            .Where(name => !File.Exists(Path.Combine(baseDir, name)))
            .ToArray();

        var pluginRoot = Path.GetFullPath(pluginWorkerOptions.Value.RuntimeRootPath, contentRoot);
        var shmRoot = Path.GetFullPath(pluginWorkerOptions.Value.SharedMemoryRootPath, contentRoot);
        var dirCheck = DeploymentEnvironmentProbes.CheckFolderPermissions([
            new DeploymentDirectoryProbe("WorkerRuntimeRoot", pluginRoot, RequireWrite: true, Required: true),
            new DeploymentDirectoryProbe("WorkerSharedMemoryRoot", shmRoot, RequireWrite: true, Required: true)
        ]);

        var scriptStatus = scriptWorkers.Status;
        var pluginStatus = pluginWorkers.Status;
        var circuitOpen = scriptStatus.CircuitOpen || pluginStatus.Any(p => p.CircuitOpen);

        var metrics = new Dictionary<string, string>
        {
            ["pluginWorkerPools"] = pluginStatus.Count.ToString(CultureInfo.InvariantCulture),
            ["scriptWorkerState"] = scriptStatus.State,
            ["scriptWorkerPoolSize"] = scriptStatus.PoolSize.ToString(CultureInfo.InvariantCulture),
            ["circuitOpen"] = circuitOpen ? "true" : "false"
        };

        if (missing.Length > 0 || dirCheck.Status == DeploymentCheckStatus.Fail)
        {
            return new DeploymentCheckItem(
                Id: "worker-isolation",
                Name: "Worker Isolation",
                Category: "Runtime",
                Status: DeploymentCheckStatus.Fail,
                Blocking: true,
                Summary: missing.Length > 0
                    ? $"Missing worker host binary/config: {string.Join(", ", missing)}."
                    : $"Worker isolation directory check failed: {dirCheck.Summary}",
                Detail: dirCheck.Detail,
                Remediation: "Ensure VisionStudio.Plugin.Worker and VisionStudio.Script.Worker are published alongside the API host and worker directories are writable.",
                Metrics: metrics);
        }

        if (circuitOpen)
        {
            return new DeploymentCheckItem(
                Id: "worker-isolation",
                Name: "Worker Isolation",
                Category: "Runtime",
                Status: DeploymentCheckStatus.Warn,
                Blocking: false,
                Summary: "Worker binaries present, but a worker circuit breaker is currently open.",
                Remediation: "Check plugin/script worker logs and restart the affected worker pool.",
                Metrics: metrics);
        }

        return new DeploymentCheckItem(
            Id: "worker-isolation",
            Name: "Worker Isolation",
            Category: "Runtime",
            Status: DeploymentCheckStatus.Pass,
            Blocking: true,
            Summary: "Plugin & script worker isolation hosts and IPC directories ready.",
            Metrics: metrics);
    }

    private DeploymentCheckItem CheckLicenseStatus()
    {
        var license = AlgorithmPackageRegistry.Default.LicenseStatus;
        var commercialPackages = AlgorithmPackageRegistry.Default.ListStatuses()
            .Where(p => p.RequiresCommercialLicense)
            .ToArray();

        var securityEnabled = securityOptions.Value.Enabled;
        var metrics = new Dictionary<string, string>
        {
            ["securityAuthEnabled"] = securityEnabled ? "true" : "false",
            ["licensePresent"] = (license?.Present ?? false) ? "true" : "false",
            ["licenseValid"] = (license?.Valid ?? false) ? "true" : "false",
            ["commercialPackageCount"] = commercialPackages.Length.ToString(CultureInfo.InvariantCulture)
        };

        if (license is { Present: true, Valid: true })
        {
            var daysLeft = license.ExpiresAt.HasValue
                ? (license.ExpiresAt.Value - DateTimeOffset.UtcNow).TotalDays
                : (double?)null;
            if (daysLeft.HasValue)
                metrics["daysRemaining"] = Math.Floor(daysLeft.Value).ToString(CultureInfo.InvariantCulture);

            if (daysLeft is <= 30)
            {
                return new DeploymentCheckItem(
                    Id: "license-status",
                    Name: "License & Security Status",
                    Category: "Security",
                    Status: DeploymentCheckStatus.Warn,
                    Blocking: false,
                    Summary: $"Commercial license '{license.LicenseId}' expires in {Math.Max(0, Math.Floor(daysLeft.Value)):0} day(s).",
                    Detail: $"Customer={license.Customer}, Tier={license.Tier}, SecurityAuth={(securityEnabled ? "Enabled" : "Disabled")}",
                    Remediation: "Renew the commercial algorithm license before expiration.",
                    Metrics: metrics);
            }

            return new DeploymentCheckItem(
                Id: "license-status",
                Name: "License & Security Status",
                Category: "Security",
                Status: DeploymentCheckStatus.Pass,
                Blocking: false,
                Summary: $"License '{license.LicenseId}' valid ({license.Tier}); API auth {(securityEnabled ? "enabled" : "disabled")}.",
                Detail: $"Customer={license.Customer}, Entitled={string.Join(",", license.EntitledPackages)}",
                Metrics: metrics);
        }

        if (commercialPackages.Any(p => p.State == AlgorithmPackageState.Unlicensed))
        {
            return new DeploymentCheckItem(
                Id: "license-status",
                Name: "License & Security Status",
                Category: "Security",
                Status: DeploymentCheckStatus.Warn,
                Blocking: false,
                Summary: license is { Present: true }
                    ? $"Commercial license invalid: {license.Error}."
                    : "No commercial algorithm license configured; commercial packages (e.g. JLVision) are unlicensed.",
                Detail: $"SecurityAuth={(securityEnabled ? "Enabled" : "Disabled")}",
                Remediation: "Configure AlgorithmPackages:LicenseFilePath with a valid signed license if commercial packages are needed.",
                Metrics: metrics);
        }

        return new DeploymentCheckItem(
            Id: "license-status",
            Name: "License & Security Status",
            Category: "Security",
            Status: securityEnabled ? DeploymentCheckStatus.Pass : DeploymentCheckStatus.Warn,
            Blocking: false,
            Summary: securityEnabled
                ? "Open-source runtime active; API security authentication enabled."
                : "Open-source runtime active; API security authentication is disabled.",
            Remediation: securityEnabled ? null : "Enable Security:Enabled=true for production deployments.",
            Metrics: metrics);
    }

    private IReadOnlyList<int> ResolveConfiguredPorts()
    {
        var urls = new List<string?>
        {
            configuration["ASPNETCORE_URLS"],
            configuration["urls"]
        };

        var kestrelSection = configuration.GetSection("Kestrel:Endpoints");
        foreach (var child in kestrelSection.GetChildren())
            urls.Add(child["Url"]);

        var ports = DeploymentEnvironmentProbes.ParseUrlsToPorts(urls);
        return ports.Count > 0 ? ports : [5000];
    }
}
