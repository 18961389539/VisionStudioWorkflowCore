using System.Runtime.InteropServices;
using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.OfflineTool;

public sealed record DeployCheckOptions(
    string InstallDir,
    string DataRoot,
    IReadOnlyList<int> Ports,
    string? LicensePath = null,
    string? NtpServer = null,
    bool ProbeBrowserVersion = true,
    long MinFreeMb = 512,
    long WarnFreeMb = 2048);

public static class DeploymentDiagnosticsRunner
{
    public static DeploymentPreflightReport Run(DeployCheckOptions options)
    {
        var installDir = Path.GetFullPath(options.InstallDir);
        var dataRoot = Path.GetFullPath(options.DataRoot);
        var mediaRoot = Path.Combine(dataRoot, "media");
        var logsDir = Path.Combine(dataRoot, "logs");
        var pluginsDir = Path.Combine(installDir, "plugins");
        var tempDir = Path.GetTempPath();
        var ports = options.Ports.Count > 0 ? options.Ports : [5000];

        var checks = new List<DeploymentCheckItem>(12)
        {
            DeploymentEnvironmentProbes.CheckDotNetRuntime(),
            CheckOpenCvFiles(installDir),
            CheckJlVisionFiles(installDir),
            CheckCameraSdkPresence(installDir),
            DeploymentEnvironmentProbes.CheckGpuAndCuda(),
            DeploymentEnvironmentProbes.CheckPorts(ports, selfListeningMode: false),
            DeploymentEnvironmentProbes.CheckFolderPermissions([
                new DeploymentDirectoryProbe("InstallDir", installDir, RequireWrite: false, Required: true),
                new DeploymentDirectoryProbe("DataRoot", dataRoot, RequireWrite: true, Required: true),
                new DeploymentDirectoryProbe("MediaRoot", mediaRoot, RequireWrite: true, Required: true),
                new DeploymentDirectoryProbe("LogsDir", logsDir, RequireWrite: true, Required: true),
                new DeploymentDirectoryProbe("TempDir", tempDir, RequireWrite: true, Required: true),
                new DeploymentDirectoryProbe("PluginsDir", pluginsDir, RequireWrite: true, Required: false)
            ]),
            DeploymentEnvironmentProbes.CheckDiskSpace([
                ("InstallDir", installDir),
                ("DataRoot", dataRoot),
                ("MediaRoot", mediaRoot),
                ("TempDir", tempDir)
            ], warnBelowMb: options.WarnFreeMb, failBelowMb: options.MinFreeMb),
            CheckWorkerFiles(installDir),
            DeploymentEnvironmentProbes.CheckPdfBrowser(options.ProbeBrowserVersion),
            CheckOfflineLicenseAndSecurity(installDir, options.LicensePath),
            DeploymentEnvironmentProbes.CheckClockSync(options.NtpServer)
        };

        return DeploymentPreflightReport.Build("Cli", checks);
    }

    private static DeploymentCheckItem CheckOpenCvFiles(string installDir)
    {
        var nativeName = OperatingSystem.IsWindows() ? "OpenCvSharpExtern.dll" : "libOpenCvSharpExtern.so";
        var managedPath = Path.Combine(installDir, "OpenCvSharp.dll");
        var directNative = Path.Combine(installDir, nativeName);
        var runtimeNative = Directory.Exists(Path.Combine(installDir, "runtimes"))
            ? Directory.EnumerateFiles(Path.Combine(installDir, "runtimes"), nativeName, SearchOption.AllDirectories).FirstOrDefault()
            : null;

        var nativePath = File.Exists(directNative) ? directNative : runtimeNative;
        if (File.Exists(managedPath) && nativePath is not null)
        {
            return new DeploymentCheckItem(
                Id: "opencv-native",
                Name: "OpenCV Native Library",
                Category: "Algorithms",
                Status: DeploymentCheckStatus.Pass,
                Blocking: true,
                Summary: $"OpenCV managed and native binaries found ({Path.GetFileName(nativePath)}).",
                Detail: nativePath);
        }

        return new DeploymentCheckItem(
            Id: "opencv-native",
            Name: "OpenCV Native Library",
            Category: "Algorithms",
            Status: DeploymentCheckStatus.Fail,
            Blocking: true,
            Summary: $"Missing OpenCV binaries in '{installDir}' (expected OpenCvSharp.dll and {nativeName}).",
            Remediation: "Publish VisionStudio.Api for the target RID so OpenCvSharpExtern native libraries are included.");
    }

    private static DeploymentCheckItem CheckJlVisionFiles(string installDir)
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

        var managed = Path.Combine(installDir, "VisionStudio.Algorithms.JLVision.dll");
        var jlLib = Path.Combine(installDir, "JLVisionLib.dll");
        if (File.Exists(managed) && File.Exists(jlLib))
        {
            return new DeploymentCheckItem(
                Id: "jlvision",
                Name: "JLVision Dependency",
                Category: "Algorithms",
                Status: DeploymentCheckStatus.Pass,
                Blocking: false,
                Summary: "JLVision managed and interop assemblies present in install directory.");
        }

        return new DeploymentCheckItem(
            Id: "jlvision",
            Name: "JLVision Dependency",
            Category: "Algorithms",
            Status: DeploymentCheckStatus.Warn,
            Blocking: false,
            Summary: "JLVision assemblies not found in install directory; OpenCV fallback will be used.",
            Remediation: "Deploy VisionStudio.Algorithms.JLVision.dll and JLVision native DLLs if commercial operators are needed.");
    }

    private static DeploymentCheckItem CheckCameraSdkPresence(string installDir)
    {
        var found = new List<string>();
        var baslerEnv = Environment.GetEnvironmentVariable("PYLON_ROOT");
        if (!string.IsNullOrWhiteSpace(baslerEnv) && Directory.Exists(baslerEnv) ||
            File.Exists(Path.Combine(installDir, "Basler.Pylon.dll")))
        {
            found.Add("Basler Pylon");
        }

        var hikEnv = Environment.GetEnvironmentVariable("MVCAM_COMMON_RUNENV");
        if (!string.IsNullOrWhiteSpace(hikEnv) && Directory.Exists(hikEnv) ||
            File.Exists(Path.Combine(installDir, "MvCamCtrl.NET.dll")) ||
            File.Exists(Path.Combine(installDir, "MvCameraControl.Net.dll")))
        {
            found.Add("Hikrobot MVS");
        }

        if (found.Count > 0)
        {
            return new DeploymentCheckItem(
                Id: "camera-drivers",
                Name: "Camera Drivers",
                Category: "Hardware",
                Status: DeploymentCheckStatus.Pass,
                Blocking: false,
                Summary: $"Detected camera SDK environment: {string.Join(", ", found)}.");
        }

        return new DeploymentCheckItem(
            Id: "camera-drivers",
            Name: "Camera Drivers",
            Category: "Hardware",
            Status: DeploymentCheckStatus.Warn,
            Blocking: false,
            Summary: "No Basler Pylon or Hikrobot MVS SDK detected via environment/install dir.",
            Remediation: "Install Basler Pylon or Hikrobot MVS SDK if industrial hardware cameras will be connected.");
    }

    private static DeploymentCheckItem CheckWorkerFiles(string installDir)
    {
        var required = new[]
        {
            "VisionStudio.Plugin.Worker.dll",
            "VisionStudio.Plugin.Worker.runtimeconfig.json",
            "VisionStudio.Script.Worker.dll",
            "VisionStudio.Script.Worker.runtimeconfig.json"
        };

        var missing = required.Where(f => !File.Exists(Path.Combine(installDir, f))).ToArray();
        if (missing.Length > 0)
        {
            return new DeploymentCheckItem(
                Id: "worker-isolation",
                Name: "Worker Isolation",
                Category: "Runtime",
                Status: DeploymentCheckStatus.Fail,
                Blocking: true,
                Summary: $"Missing worker isolation binary/config: {string.Join(", ", missing)}.",
                Remediation: "Ensure Plugin.Worker and Script.Worker build/publish outputs are copied into the install directory.");
        }

        return new DeploymentCheckItem(
            Id: "worker-isolation",
            Name: "Worker Isolation",
            Category: "Runtime",
            Status: DeploymentCheckStatus.Pass,
            Blocking: true,
            Summary: "Plugin & script worker isolation binaries present.");
    }

    private static DeploymentCheckItem CheckOfflineLicenseAndSecurity(string installDir, string? explicitLicensePath)
    {
        var securityEnabled = false;
        var configuredLicensePath = explicitLicensePath;

        var appSettings = Path.Combine(installDir, "appsettings.json");
        if (File.Exists(appSettings))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(appSettings));
                if (doc.RootElement.TryGetProperty("Security", out var sec) &&
                    sec.TryGetProperty("Enabled", out var enabledEl) &&
                    enabledEl.ValueKind == JsonValueKind.True)
                {
                    securityEnabled = true;
                }
                if (string.IsNullOrWhiteSpace(configuredLicensePath) &&
                    doc.RootElement.TryGetProperty("AlgorithmPackages", out var alg) &&
                    alg.TryGetProperty("LicenseFilePath", out var licEl) &&
                    licEl.ValueKind == JsonValueKind.String)
                {
                    configuredLicensePath = licEl.GetString();
                }
            }
            catch
            {
                // Ignore malformed optional appsettings in offline probe
            }
        }

        if (!string.IsNullOrWhiteSpace(configuredLicensePath))
        {
            var resolved = Path.IsPathRooted(configuredLicensePath)
                ? configuredLicensePath
                : Path.GetFullPath(configuredLicensePath, installDir);

            if (!File.Exists(resolved))
            {
                return new DeploymentCheckItem(
                    Id: "license-status",
                    Name: "License & Security Status",
                    Category: "Security",
                    Status: DeploymentCheckStatus.Warn,
                    Blocking: false,
                    Summary: $"Configured license file not found: {resolved}.",
                    Remediation: "Place the signed license file at the configured path or update AlgorithmPackages:LicenseFilePath.");
            }

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(resolved));
                var expiresAt = doc.RootElement.TryGetProperty("expiresAt", out var exp) &&
                                DateTimeOffset.TryParse(exp.GetString(), out var parsed)
                    ? parsed
                    : (DateTimeOffset?)null;
                if (expiresAt.HasValue && expiresAt.Value < DateTimeOffset.UtcNow)
                {
                    return new DeploymentCheckItem(
                        Id: "license-status",
                        Name: "License & Security Status",
                        Category: "Security",
                        Status: DeploymentCheckStatus.Fail,
                        Blocking: false,
                        Summary: $"License file '{Path.GetFileName(resolved)}' expired on {expiresAt.Value:yyyy-MM-dd}.",
                        Remediation: "Renew and deploy a valid commercial license file.");
                }

                return new DeploymentCheckItem(
                    Id: "license-status",
                    Name: "License & Security Status",
                    Category: "Security",
                    Status: securityEnabled ? DeploymentCheckStatus.Pass : DeploymentCheckStatus.Warn,
                    Blocking: false,
                    Summary: $"License file present ({Path.GetFileName(resolved)}); API auth {(securityEnabled ? "enabled" : "disabled")}.",
                    Remediation: securityEnabled ? null : "Enable Security:Enabled=true in appsettings for production.");
            }
            catch (Exception ex)
            {
                return new DeploymentCheckItem(
                    Id: "license-status",
                    Name: "License & Security Status",
                    Category: "Security",
                    Status: DeploymentCheckStatus.Warn,
                    Blocking: false,
                    Summary: $"Unable to parse license file '{resolved}': {ex.Message}");
            }
        }

        return new DeploymentCheckItem(
            Id: "license-status",
            Name: "License & Security Status",
            Category: "Security",
            Status: securityEnabled ? DeploymentCheckStatus.Pass : DeploymentCheckStatus.Warn,
            Blocking: false,
            Summary: securityEnabled
                ? "Open-source mode (no commercial license); API security enabled."
                : "No commercial license configured and Security:Enabled is false.",
            Remediation: securityEnabled ? null : "Enable Security:Enabled=true for production deployments.");
    }
}
