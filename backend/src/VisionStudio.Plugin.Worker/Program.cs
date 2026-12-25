using McMaster.NETCore.Plugins;
using VisionStudio.Abstractions;
using VisionStudio.Engine;

var options = WorkerArguments.Parse(args);
if (options.RequireSigned)
{
    var trustError = PluginSignaturePolicy.ValidateAssemblyTrust(
        options.AssemblyPath,
        requireSigned: true,
        allowlistedSha256: options.AllowlistedSha256);
    if (trustError is not null)
        throw new InvalidOperationException(trustError);
}
using var registry = new VisionNodeRegistry();
using var loader = PluginLoader.CreateFromAssemblyFile(
    options.AssemblyPath,
    isUnloadable: false,
    // OpenCvSharp.Mat is part of the image contract: IVisionImage.NativeImage carries a Mat, so a
    // plugin loaded into its own AssemblyLoadContext would otherwise see a second, incompatible Mat
    // type and every image-handed plugin would fail with "not a Mat". Sharing it here keeps one
    // type identity for pixels across the worker.
    sharedTypes:
    [
        typeof(IVisionPlugin), typeof(IVisionPluginV2), typeof(IVisionNodeExecutor), typeof(NodeCatalogItem),
        typeof(VisionPluginNode), typeof(OpenCvSharp.Mat)
    ]);

var assembly = loader.LoadDefaultAssembly();
var pluginTypes = assembly.GetTypes().Where(t => typeof(IVisionPlugin).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface).ToArray();
if (pluginTypes.Length != 1) throw new InvalidOperationException($"Worker packages require exactly one IVisionPlugin implementation; found {pluginTypes.Length}.");
var plugin = (IVisionPlugin?)Activator.CreateInstance(pluginTypes[0]) ?? throw new InvalidOperationException("Could not instantiate plugin. A parameterless constructor is required.");
if (!string.Equals(plugin.Descriptor.Id, options.PluginId, StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException($"Worker plugin id '{plugin.Descriptor.Id}' does not match requested package id '{options.PluginId}'.");
var compatibility = plugin is IVisionPluginV2 v2 ? v2.Compatibility : VisionPluginCompatibility.LegacyV1;
var sdkApiVersion = plugin is IVisionPluginV2 ? VisionPluginSdk.ApiVersion : 1;
var nodes = plugin.CreateNodes().ToArray();
if (nodes.Length == 0) throw new InvalidOperationException("Worker plugin contains no nodes.");
foreach (var node in nodes)
{
    var catalog = node.Catalog with { PluginId = plugin.Descriptor.Id };
    registry.Register(catalog, node, plugin.Descriptor.Id);
}

// 宿主下发的默认拒绝策略。插件可以调用 PluginSandbox.CheckPath/CheckEndpoint 复用同一判定；
// 该闸门不替代 OS 权限隔离，但保证宿主提供的路径与所有输出都先过一致性检查。
var policy = options.BuildSandboxPolicy();
PluginSandbox.Configure(policy);

await PluginWorkerHost.RunAsync(
    options.PipeName,
    options.SharedMemoryRoot,
    options.SharedMemoryThresholdBytes,
    registry,
    supportedTransports => new PluginWorkerDiscovery(
        VisionPluginWorkerProtocol.Version,
        plugin.Descriptor,
        compatibility,
        sdkApiVersion,
        nodes.Select(node => new PluginWorkerToolDescriptor(
            node.Catalog with { PluginId = plugin.Descriptor.Id },
            node.Lifetime,
            node.Catalog.Capabilities?.SupportsParallel == false ? VisionExecutorConcurrency.Serialized : node.Concurrency,
            node.ToolIdentity)).ToArray(),
        supportedTransports),
    sandbox: policy);

sealed record WorkerArguments(
    string PipeName,
    string AssemblyPath,
    string PluginId,
    string? SharedMemoryRoot,
    int SharedMemoryThresholdBytes,
    string? RuntimeDirectory,
    IReadOnlyList<string> AllowedRoots,
    bool NetworkDenied,
    IReadOnlyList<string> AllowedHosts,
    long MaxOutputImagePixels,
    long MaxOutputImageBytes,
    long MaxOutputJsonBytes,
    int MaxOutputEntries,
    long MaxAllocatedBytes,
    bool RequireSigned,
    HashSet<string>? AllowlistedSha256)
{
    public static WorkerArguments Parse(string[] args)
    {
        string? pipe = null, assembly = null, id = null, sharedMemoryRoot = null, runtimeDirectory = null;
        var threshold = 0;
        var roots = new List<string>();
        var hosts = new List<string>();
        var networkDenied = true;
        var requireSigned = false;
        HashSet<string>? allowlistedSha256 = null;
        long maxPixels = 64_000_000, maxImageBytes = 512L * 1024 * 1024, maxJsonBytes = 8L * 1024 * 1024;
        var maxEntries = 512;
        long maxAllocated = long.MaxValue;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--pipe" when i + 1 < args.Length: pipe = args[++i]; break;
                case "--assembly" when i + 1 < args.Length: assembly = args[++i]; break;
                case "--plugin-id" when i + 1 < args.Length: id = args[++i]; break;
                case "--shared-memory-root" when i + 1 < args.Length: sharedMemoryRoot = Path.GetFullPath(args[++i]); break;
                case "--shared-memory-threshold-bytes" when i + 1 < args.Length && int.TryParse(args[++i], out var parsed): threshold = Math.Max(0, parsed); break;
                case "--runtime-dir" when i + 1 < args.Length: runtimeDirectory = Path.GetFullPath(args[++i]); break;
                case "--allowed-root" when i + 1 < args.Length: roots.Add(Path.GetFullPath(args[++i])); break;
                case "--allowed-host" when i + 1 < args.Length: hosts.Add(args[++i]); break;
                case "--network-mode" when i + 1 < args.Length: networkDenied = !string.Equals(args[++i], "allow", StringComparison.OrdinalIgnoreCase); break;
                case "--max-output-image-pixels" when i + 1 < args.Length && long.TryParse(args[++i], out var parsed): maxPixels = Math.Max(0, parsed); break;
                case "--max-output-image-bytes" when i + 1 < args.Length && long.TryParse(args[++i], out var parsed): maxImageBytes = Math.Max(0, parsed); break;
                case "--max-output-json-bytes" when i + 1 < args.Length && long.TryParse(args[++i], out var parsed): maxJsonBytes = Math.Max(0, parsed); break;
                case "--max-output-entries" when i + 1 < args.Length && int.TryParse(args[++i], out var parsed): maxEntries = Math.Max(0, parsed); break;
                case "--max-allocated-bytes" when i + 1 < args.Length && long.TryParse(args[++i], out var parsed): maxAllocated = parsed > 0 ? parsed : long.MaxValue; break;
                case "--require-signed": requireSigned = true; break;
                case "--allowlist-sha256" when i + 1 < args.Length:
                    allowlistedSha256 ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    allowlistedSha256.Add(args[++i].Trim());
                    break;
            }
        }
        if (string.IsNullOrWhiteSpace(pipe) || string.IsNullOrWhiteSpace(assembly) || string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("Usage: VisionStudio.Plugin.Worker --pipe <name> --assembly <plugin.dll> --plugin-id <id> [--runtime-dir <dir>] [--allowed-root <dir>] [--network-mode deny|allow] [--allowed-host <host>] [--max-output-image-pixels <n>] [--max-output-image-bytes <n>] [--max-output-json-bytes <n>] [--max-output-entries <n>]");
        return new WorkerArguments(pipe, Path.GetFullPath(assembly), id, sharedMemoryRoot, threshold,
            runtimeDirectory, roots, networkDenied, hosts, maxPixels, maxImageBytes, maxJsonBytes, maxEntries, maxAllocated, requireSigned, allowlistedSha256);
    }

    public PluginSandboxPolicy BuildSandboxPolicy()
    {
        var runtime = RuntimeDirectory ?? Path.GetDirectoryName(AssemblyPath) ?? Directory.GetCurrentDirectory();
        var roots = new List<string>(AllowedRoots) { runtime };
        if (!string.IsNullOrWhiteSpace(SharedMemoryRoot)) roots.Add(SharedMemoryRoot);
        return new PluginSandboxPolicy(
            runtime,
            roots.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            NetworkDenied,
            AllowedHosts,
            MaxOutputImagePixels,
            MaxOutputImageBytes,
            MaxOutputJsonBytes,
            MaxOutputEntries,
            MaxAllocatedBytes);
    }
}
