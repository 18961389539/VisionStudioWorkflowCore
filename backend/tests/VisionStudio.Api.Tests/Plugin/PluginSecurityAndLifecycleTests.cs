using System.Diagnostics;
using System.IO.Compression;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Api.Workers;
using VisionStudio.Engine;
using VisionStudio.Imaging;
using VisionStudio.Plugin.Sample;

namespace VisionStudio.Api.Tests;

/// <summary>
/// 插件安全与生命周期的故障场景回归：覆盖死循环、内存泄漏、未处理异常、版本不匹配、
/// 非法端口、超大图像、Worker 被强制终止、重复安装/降级安装，以及白名单与附加清单校验。
/// </summary>
public sealed class PluginSecurityAndLifecycleTests
{
    [Fact]
    public async Task InfiniteLoop_NodeTimeoutCancelsPluginToken_AndWorkerHostSurvives()
    {
        using var registry = new VisionNodeRegistry();
        registry.Register(Catalog("test.loop"), new LoopExecutor(), "tests");
        await using var worker = await HostedWorker.StartAsync(registry, root => new PluginSandboxPolicy(
            root, [root], true, [], MaxOutputImagePixels: 1000, MaxAllocatedBytesPerExecution: 64 * 1024 * 1024));

        var response = await worker.ExchangeAsync(new PluginWorkerRequest
        {
            Operation = "execute",
            NodeType = "test.loop",
            Node = Node("test.loop"),
            TimeoutMs = 120
        });
        Assert.False(response.Success);
        Assert.NotNull(response.Error);
        Assert.True(await worker.IsResponsiveAsync(), "worker host must survive a cancelled plugin execution");
    }

    [Fact]
    public async Task MemoryLeak_AllocationBudgetFailsTheExecution()
    {
        using var registry = new VisionNodeRegistry();
        registry.Register(Catalog("test.leak"), new LeakExecutor(), "tests");
        await using var worker = await HostedWorker.StartAsync(registry, _ => new PluginSandboxPolicy(
            "", [], true, [], MaxOutputImagePixels: 1000, MaxAllocatedBytesPerExecution: 4 * 1024 * 1024));

        var response = await worker.ExchangeAsync(new PluginWorkerRequest
        {
            Operation = "execute",
            NodeType = "test.leak",
            Node = Node("test.leak")
        });

        Assert.False(response.Success);
        Assert.Contains("allocated", response.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UnhandledException_ReturnsStructuredFailure_WithoutKillingTheHostLoop()
    {
        using var registry = new VisionNodeRegistry();
        registry.Register(Catalog("test.throw"), new ThrowingExecutor(), "tests");
        await using var worker = await HostedWorker.StartAsync(registry, _ => new PluginSandboxPolicy("", [], true, []));

        var response = await worker.ExchangeAsync(new PluginWorkerRequest
        {
            Operation = "execute",
            NodeType = "test.throw",
            Node = Node("test.throw")
        });

        Assert.False(response.Success);
        Assert.Contains("boom", response.Error!, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(response.Diagnostics);
        Assert.True(await worker.IsResponsiveAsync());
    }

    [Fact]
    public void VersionMismatch_PreflightRejectsUnsupportedSdkRange()
    {
        using var fixture = PackageFixture.Create();
        using var cert = fixture.CreateCertificate();
        var package = fixture.BuildPackage(cert, "secure.plugin", "1.0.0", minimumSdkApiVersion: 1, maximumSdkApiVersion: 1);

        var result = fixture.Service.Preflight(package, "old-sdk.vspkg");

        Assert.False(result.Valid);
        Assert.Contains("SDK API", result.Error!, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<InvalidOperationException>(() => fixture.Service.Install(package, "old-sdk.vspkg"));
    }

    [Fact]
    public void IllegalPort_PathTraversalInEntryAssemblyIsRejected()
    {
        using var fixture = PackageFixture.Create();
        using var cert = fixture.CreateCertificate();
        var package = fixture.BuildPackage(cert, "secure.plugin", "1.0.0", entryAssembly: "../outside.dll");

        var result = fixture.Service.Preflight(package, "traversal.vspkg");

        Assert.False(result.Valid);
        Assert.Contains("Unsafe archive path", result.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OversizedImage_OutputBudgetRejectsBeforeIpcResponse()
    {
        using var registry = new VisionNodeRegistry();
        registry.Register(Catalog("test.image"), new BigImageExecutor(), "tests");
        await using var worker = await HostedWorker.StartAsync(registry, root => new PluginSandboxPolicy(
            "", [root], true, [], MaxOutputImagePixels: 1000, MaxOutputImageBytes: 1024 * 1024));

        var response = await worker.ExchangeAsync(new PluginWorkerRequest
        {
            Operation = "execute",
            NodeType = "test.image",
            Node = Node("test.image")
        });

        Assert.False(response.Success);
        Assert.Contains("px", response.Error!, StringComparison.OrdinalIgnoreCase);
        Assert.True(await worker.IsResponsiveAsync());
    }

    [Fact]
    public async Task ForcedWorkerTermination_NextRequestAutomaticallyRestartsTheWorker()
    {
        var workerDll = Path.Combine(AppContext.BaseDirectory, "VisionStudio.Plugin.Worker.dll");
        Assert.True(File.Exists(workerDll), $"Plugin worker assembly was not built: {workerDll}");
        var sampleDll = typeof(SampleMathPlugin).Assembly.Location;
        var runtimeRoot = Path.Combine(Path.GetTempPath(), "visionstudio-worker-restart-" + Guid.NewGuid().ToString("N"));
        var options = new PluginWorkerOptions
        {
            WorkerAssemblyPath = workerDll,
            SharedMemoryEnabled = false,
            StartupTimeoutMs = 15_000,
            ExecutionTimeoutMs = 10_000,
            JobObjectMemoryLimitMb = 0,
            JobObjectCpuRatePercent = 0,
            MaxCpuTimeMs = 0
        };
        using var client = new WorkerClient("sample.math", 0, sampleDll, workerDll, null, runtimeRoot, 0, options, NullLogger.Instance);
        try
        {
            var discovery = await client.SendAsync(new PluginWorkerRequest { Operation = "discover" }, startup: true, CancellationToken.None);
            Assert.True(discovery.Response.Success, discovery.Response.Error);
            var originalPid = client.Status.ProcessId ?? throw new InvalidOperationException("Worker process was not started.");

            using var process = Process.GetProcessById(originalPid);
            process.Kill(entireProcessTree: true);

            var ping = await client.SendAsync(new PluginWorkerRequest { Operation = "ping" }, startup: true, CancellationToken.None);
            Assert.True(ping.Response.Success, ping.Response.Error);
            var restartedPid = client.Status.ProcessId ?? throw new InvalidOperationException("Worker was not restarted.");
            Assert.NotEqual(originalPid, restartedPid);
            Assert.True(client.Status.RestartCount >= 2);
        }
        finally
        {
            try { Directory.Delete(runtimeRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DuplicateInstallAndDowngrade_KeepOneActiveVersionAndRecordInstaller()
    {
        using var fixture = PackageFixture.Create();
        using var cert = fixture.CreateCertificate();
        fixture.Service.TrustPublisher(cert.Export(X509ContentType.Cert), "Test Publisher");
        fixture.Service.PrepareRuntimePluginRoot(fixture.PluginRoot);

        var first = fixture.Service.Install(fixture.BuildPackage(cert, "secure.plugin", "2.0.0"), "v2.vspkg", "alice");
        Assert.True(first.ActivatedImmediately);
        var duplicate = fixture.Service.Install(fixture.BuildPackage(cert, "secure.plugin", "2.0.0"), "v2-again.vspkg", "bob");
        Assert.False(duplicate.ActivatedImmediately);
        Assert.False(duplicate.RestartRequired);
        Assert.Single(fixture.Service.ListPackages());
        Assert.Equal("alice", Assert.Single(fixture.Service.ListPackages()).InstalledBy);

        var downgrade = fixture.Service.Install(fixture.BuildPackage(cert, "secure.plugin", "1.0.0"), "v1.vspkg", "carol");
        Assert.True(downgrade.RestartRequired);
        Assert.Equal("1.0.0", downgrade.Package.Version);
        Assert.Equal("carol", downgrade.Package.InstalledBy);
        Assert.Contains(fixture.Service.ListPackages(), x => x.Version == "2.0.0" && x.Active);
        Assert.Contains(fixture.Service.ListPackages(), x => x.Version == "1.0.0" && x.Pending);

        var cancelled = fixture.Service.Rollback("secure.plugin", null);
        Assert.False(cancelled.RestartRequired);
        Assert.Equal("2.0.0", cancelled.ActiveVersion);

        fixture.Service.SelectVersion("secure.plugin", "1.0.0");
        fixture.Service.PrepareRuntimePluginRoot(fixture.PluginRoot);
        Assert.Contains(fixture.Service.ListPackages(), x => x.Version == "1.0.0" && x.Active && !x.Pending);
    }

    [Fact]
    public void AssemblyAllowlist_BlocksUnapprovedBinary_UntilAdministratorApprovesIt()
    {
        using var fixture = PackageFixture.Create();
        using var cert = fixture.CreateCertificate();
        fixture.StrictService.TrustPublisher(cert.Export(X509ContentType.Cert), "Test Publisher");
        fixture.StrictService.PrepareRuntimePluginRoot(fixture.PluginRoot);
        var package = fixture.BuildPackage(cert, "secure.plugin", "1.0.0");
        var preflight = fixture.StrictService.Preflight(package, "secure.vspkg");
        Assert.True(preflight.Valid);
        Assert.False(preflight.AssemblyAllowed);

        Assert.Throws<InvalidOperationException>(() => fixture.StrictService.Install(package, "secure.vspkg", "alice"));

        var approved = fixture.Allowlist.Allow("secure.plugin", "1.0.0", preflight.AssemblySha256!, "admin", "api");
        Assert.Equal(preflight.AssemblySha256, approved.AssemblySha256);
        var installed = fixture.StrictService.Install(package, "secure.vspkg", "alice");
        Assert.True(installed.ActivatedImmediately);
        Assert.Equal("alice", installed.Package.InstalledBy);
        Assert.True(fixture.StrictService.Preflight(package, "secure.vspkg").AssemblyAllowed);
    }

    [Fact]
    public void PackageAddendum_ManifestHashRawSignatureAndCompatibilityAreCrossChecked()
    {
        using var fixture = PackageFixture.Create();
        using var cert = fixture.CreateCertificate();
        fixture.Service.TrustPublisher(cert.Export(X509ContentType.Cert), "Test Publisher");

        var valid = fixture.Service.Preflight(fixture.BuildPackage(cert, "secure.plugin", "1.0.0", addendum: true), "addendum.vspkg");
        Assert.True(valid.Valid, valid.Error);
        Assert.True(valid.AssemblyAllowed);

        var tamperedCompatibility = fixture.Service.Preflight(
            fixture.BuildPackage(cert, "secure.plugin", "1.0.0", addendum: true, tamperCompatibility: true), "bad-compat.vspkg");
        Assert.False(tamperedCompatibility.Valid);
        Assert.Contains("compatibility.json", tamperedCompatibility.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SandboxPolicy_DeniesUnlistedPathsAndNetworkByDefault()
    {
        var root = Path.Combine(Path.GetTempPath(), "visionstudio-sandbox-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var policy = new PluginSandboxPolicy(root, [root], true, ["trusted.example"], MaxAllocatedBytesPerExecution: 10);
            Assert.Null(policy.ValidatePath(Path.Combine(root, "output.txt")));
            Assert.NotNull(policy.ValidatePath(Path.Combine(Path.GetTempPath(), "outside.txt")));
            Assert.NotNull(policy.ValidateEndpoint("https://evil.example/api"));
            Assert.Null(policy.ValidateEndpoint("https://trusted.example/api"));
            Assert.NotNull(policy.ValidateAllocation(20));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void CumulativeCallStats_SurviveRollingWindowReset()
    {
        var profiler = new PluginWorkerPerformanceProfiler(32, 5, 4, 0.70, 0.15);
        profiler.Record(new PluginWorkerPerformanceSample(DateTimeOffset.UtcNow, "tool", 0, true, 1, 1, 10, 1, 5, 1, 1, 12));
        profiler.Record(new PluginWorkerPerformanceSample(DateTimeOffset.UtcNow, "tool", 0, false, 1, 1, 10, 1, 5, 1, 1, 12));
        profiler.Reset();

        var profile = profiler.Snapshot("plugin", 1);
        Assert.Equal(0, profile.SampleCount);
        Assert.Equal(2, profile.TotalRequests);
        Assert.Equal(1, profile.TotalFailures);
        Assert.True(profile.AverageDurationMs >= 12);
    }

    private static NodeCatalogItem Catalog(string type) => new(type, type, "Tests", [], [], []);

    private static NodeDefinition Node(string type) => new("n1", type, null, null, null);

    private sealed class LoopExecutor : IVisionNodeExecutor
    {
        public string Type => "test.loop";

        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested) { }
            return ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase) { ["ok"] = VisionValue.Boolean(true) },
                new Dictionary<string, object?>()));
        }
    }

    private sealed class LeakExecutor : IVisionNodeExecutor
    {
        public string Type => "test.leak";

        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        {
            var held = new byte[16 * 1024 * 1024];
            Array.Fill(held, (byte)7);
            GC.KeepAlive(held);
            return ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase) { ["ok"] = VisionValue.Boolean(true) },
                new Dictionary<string, object?>()));
        }
    }

    private sealed class ThrowingExecutor : IVisionNodeExecutor
    {
        public string Type => "test.throw";

        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
            => throw new InvalidOperationException("boom from plugin");
    }

    private sealed class BigImageExecutor : IVisionNodeExecutor
    {
        public string Type => "test.image";

        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        {
            var mat = new Mat(100, 100, MatType.CV_8UC1, Scalar.All(5));
            return ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase) { ["image"] = VisionValue.Image(VisionImage.Own(mat)) },
                new Dictionary<string, object?>()));
        }
    }

    private sealed class HostedWorker : IAsyncDisposable
    {
        private readonly NamedPipeServerStream _server;
        private readonly Task _hostTask;
        private readonly VisionNodeRegistry _registry;

        private HostedWorker(string root, string pipeName, NamedPipeServerStream server, Task hostTask, VisionNodeRegistry registry)
        {
            RootPlaceholder = root;
            PipeName = pipeName;
            _server = server;
            _hostTask = hostTask;
            _registry = registry;
        }

        public string RootPlaceholder { get; }
        public string PipeName { get; }

        public static async Task<HostedWorker> StartAsync(VisionNodeRegistry registry, Func<string, PluginSandboxPolicy> buildSandbox)
        {
            var root = Path.Combine(Path.GetTempPath(), "visionstudio-worker-sandbox-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var pipeName = "visionstudio-plugin-security-" + Guid.NewGuid().ToString("N");
            var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var hostTask = PluginWorkerHost.RunAsync(
                pipeName,
                root,
                1,
                registry,
                _ => new PluginWorkerDiscovery(
                    VisionPluginWorkerProtocol.Version,
                    new VisionPluginDescriptor("tests", "Security Tests", "1.0.0"),
                    VisionPluginCompatibility.Current,
                    VisionPluginSdk.ApiVersion,
                    []),
                sandbox: buildSandbox(root));
            try
            {
                using var connect = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await server.WaitForConnectionAsync(connect.Token);
            }
            catch
            {
                server.Dispose();
                Directory.Delete(root, true);
                throw;
            }
            return new HostedWorker(root, pipeName, server, hostTask, registry);
        }

        public async Task<PluginWorkerResponse> ExchangeAsync(PluginWorkerRequest request, int timeoutMs = 10_000)
        {
            using var timeout = new CancellationTokenSource(timeoutMs);
            await PluginWorkerWire.WriteAsync(_server, request, timeout.Token);
            return await PluginWorkerWire.ReadAsync<PluginWorkerResponse>(_server, timeout.Token);
        }

        public async Task<bool> IsResponsiveAsync()
        {
            try
            {
                var response = await ExchangeAsync(new PluginWorkerRequest { Operation = "ping" }, 5_000);
                return response.Success;
            }
            catch { return false; }
        }

        public async ValueTask DisposeAsync()
        {
            try { await ExchangeAsync(new PluginWorkerRequest { Operation = "shutdown" }, 2_000); } catch { }
            _server.Dispose();
            await Task.WhenAny(_hostTask, Task.Delay(2_000));
            if (_hostTask.IsFaulted) _ = _hostTask.Exception;
            _registry.Dispose();
            try { Directory.Delete(RootPlaceholder, recursive: true); } catch { }
        }
    }

    private sealed class PackageFixture : IDisposable
    {
        private readonly string _root;
        private readonly string _allowlistPath;

        private PackageFixture(string root)
        {
            _root = root;
            PluginRoot = Path.Combine(root, "plugins");
            _allowlistPath = Path.Combine(root, "data", "plugin-trust", "allowed-assemblies.json");
            Allowlist = new PluginAssemblyAllowlist(_allowlistPath);
            var env = new TestEnvironment(root);
            Service = new PluginPackageService(env, Options.Create(new PluginPackageOptions { RequireTrustedSignature = true }),
                NullLogger<PluginPackageService>.Instance);
            StrictService = new PluginPackageService(env, Options.Create(new PluginPackageOptions { RequireTrustedSignature = true }),
                NullLogger<PluginPackageService>.Instance, null, new PluginAssemblyAllowlist(_allowlistPath, requireAllowlist: true));
        }

        public string PluginRoot { get; }
        public PluginAssemblyAllowlist Allowlist { get; }
        public PluginPackageService Service { get; }
        public PluginPackageService StrictService { get; }

        public static PackageFixture Create()
        {
            var root = Path.Combine(Path.GetTempPath(), "visionstudio-plugin-security-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            return new PackageFixture(root);
        }

        public X509Certificate2 CreateCertificate()
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=VisionStudio Security Tests", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
            return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), ReadOnlySpan<char>.Empty);
        }

        public byte[] BuildPackage(
            X509Certificate2 cert,
            string id,
            string version,
            string entryAssembly = "plugin.dll",
            int minimumSdkApiVersion = 2,
            int maximumSdkApiVersion = 2,
            bool addendum = false,
            bool tamperCompatibility = false)
        {
            var dll = new byte[] { 0x4d, 0x5a, 1, 2, 3 };
            var dllHash = Convert.ToHexString(SHA256.HashData(dll)).ToLowerInvariant();
            var manifest = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = 2,
                id,
                name = "Security Test Plugin",
                version,
                entryAssembly,
                minimumSdkApiVersion,
                maximumSdkApiVersion,
                vendor = "Tests",
                assemblySha256 = dllHash
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var entries = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["plugin.json"] = manifest,
                [entryAssembly] = dll
            };
            if (addendum)
            {
                entries["manifest.sha256"] = Encoding.UTF8.GetBytes(Convert.ToHexString(SHA256.HashData(manifest)).ToLowerInvariant() + "\n");
                entries["compatibility.json"] = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    schemaVersion = 1,
                    pluginId = id,
                    minimumSdkApiVersion,
                    maximumSdkApiVersion = tamperCompatibility ? maximumSdkApiVersion + 1 : maximumSdkApiVersion
                }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            }
            entries["publisher.cer"] = cert.Export(X509ContentType.Cert);
            var contentHash = PluginPackageService.ComputeContentHash(entries);
            using var rsa = cert.GetRSAPrivateKey()!;
            var signature = rsa.SignHash(Convert.FromHexString(contentHash), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            entries["signature.json"] = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = 1,
                algorithm = "RSA-SHA256",
                certificateFile = "publisher.cer",
                contentSha256 = contentHash,
                signatureBase64 = Convert.ToBase64String(signature)
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (addendum) entries["signature.sig"] = signature;
            return Zip(entries);
        }

        private static byte[] Zip(IReadOnlyDictionary<string, byte[]> entries)
        {
            using var output = new MemoryStream();
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
            {
                foreach (var pair in entries)
                {
                    var entry = zip.CreateEntry(pair.Key);
                    using var stream = entry.Open();
                    stream.Write(pair.Value);
                }
            }
            return output.ToArray();
        }

        public void Dispose()
        {
            Allowlist.List(); // no-op, keeps the field intentional for strict/relaxed pair lifetime clarity
            try { Directory.Delete(_root, true); } catch { }
        }
    }

    private sealed class TestEnvironment(string root) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "VisionStudio.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = root;
        public string EnvironmentName { get; set; } = "Testing";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new PhysicalFileProvider(root);
    }
}
