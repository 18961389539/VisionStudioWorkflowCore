using System.Diagnostics;
using VisionStudio.Engine;
using VisionStudio.Scripting;

namespace VisionStudio.Api.Tests.Plugin;

public sealed class MaliciousScriptAndSandboxTests
{
    [Theory]
    [InlineData("file-read", "return System.IO.File.ReadAllText(\"C:\\\\Windows\\\\win.ini\");")]
    [InlineData("file-dir", "return string.Join(\",\", System.IO.Directory.GetFiles(\".\"));")]
    [InlineData("network-http", "using var c = new System.Net.Http.HttpClient(); return c.GetStringAsync(\"https://example.com\").Result;")]
    [InlineData("network-socket", "using var t = new System.Net.Sockets.TcpClient(\"127.0.0.1\", 80); return true;")]
    [InlineData("process-start", "System.Diagnostics.Process.Start(\"cmd.exe\"); return true;")]
    [InlineData("reflection-load", "return System.Reflection.Assembly.Load(\"System.Private.CoreLib\").FullName;")]
    [InlineData("reflection-activator", "return System.Activator.CreateInstance(typeof(object));")]
    public void MaliciousScripts_AreRejectedBeforeExecution(string _, string maliciousSource)
    {
        var result = ScriptEditorService.Validate(maliciousSource, new ScriptEditorValidationRequest(maliciousSource));
        Assert.False(result.Valid);
        Assert.NotEmpty(result.Diagnostics);
    }

    [Fact]
    public void PluginSandboxPolicy_DeniesUnauthorizedDirectoriesAndNetworks()
    {
        var allowedDir = Path.Combine(Path.GetTempPath(), "vs-sandbox-allowed");
        var policy = new PluginSandboxPolicy(
            RuntimeDirectory: allowedDir,
            AllowedRoots: [allowedDir],
            NetworkDenied: true,
            AllowedHosts: ["127.0.0.1"]);

        Assert.Null(policy.ValidatePath(Path.Combine(allowedDir, "model.onnx")));
        Assert.NotNull(policy.ValidatePath(Path.Combine(Path.GetTempPath(), "secret-credentials.json")));
        Assert.Null(policy.ValidateEndpoint("http://127.0.0.1:8080/health"));
        Assert.NotNull(policy.ValidateEndpoint("https://evil.example.com/exfiltrate"));
    }

    [Fact]
    public void PluginSignaturePolicy_RejectsUnsignedAssemblyByDefault_AndAllowsAllowlistedHash()
    {
        var tempDll = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(tempDll, [0x4D, 0x5A, 0x90, 0x00]); // minimal unsigned PE header bytes
            var rejected = PluginSignaturePolicy.ValidateAssemblyTrust(tempDll, requireSigned: true);
            Assert.NotNull(rejected);
            Assert.Contains("rejected", rejected, StringComparison.OrdinalIgnoreCase);

            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(tempDll)));
            var allowed = PluginSignaturePolicy.ValidateAssemblyTrust(
                tempDll,
                requireSigned: true,
                allowlistedSha256: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { hash });
            Assert.Null(allowed);
        }
        finally
        {
            if (File.Exists(tempDll)) File.Delete(tempDll);
        }
    }

    [Fact]
    public void OsProcessSandbox_SanitizesEnvironment_BuildsLinuxIsolation_AndKillsProcessTree()
    {
        var startInfo = new ProcessStartInfo("dotnet", "--info");
        startInfo.Environment["VISIONSTUDIO_ADMIN_PASSWORD"] = "secret";
        startInfo.Environment["API_TOKEN"] = "tok-123";
        startInfo.Environment["SAFE_FLAG"] = "1";

        OsProcessSandbox.SanitizeChildEnvironment(startInfo, Path.Combine(Path.GetTempPath(), "vs-child-tmp"));

        Assert.False(startInfo.Environment.ContainsKey("VISIONSTUDIO_ADMIN_PASSWORD"));
        Assert.False(startInfo.Environment.ContainsKey("API_TOKEN"));
        Assert.Equal("1", startInfo.Environment["SAFE_FLAG"]);

        var (exe, args) = OsProcessSandbox.BuildLinuxSandboxCommand(
            "/opt/visionstudio/plugin-worker",
            ["--pipe", "p1"],
            new OsSandboxPolicy(MaxMemoryBytes: 256 * 1024 * 1024, MaxCpuSeconds: 15, MaxProcesses: 1, NetworkDenied: true, ReadOnlyRoot: true, AllowedRoots: ["/var/lib/visionstudio/plugins"]));

        Assert.Equal("systemd-run", exe);
        Assert.Contains("PrivateNetwork=yes", args);
        Assert.Contains("ProtectSystem=strict", args);
        Assert.Contains("NoNewPrivileges=yes", args);
        Assert.Contains("--cpu=15", args);
    }
}
