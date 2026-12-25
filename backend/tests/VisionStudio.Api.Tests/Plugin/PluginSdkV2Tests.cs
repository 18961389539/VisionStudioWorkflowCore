using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using VisionStudio.Abstractions;
using VisionStudio.Engine;
using VisionStudio.Plugin.Sample;

namespace VisionStudio.Api.Tests;

public sealed class PluginSdkV2Tests
{
    [Fact]
    public void V053ManifestPackage_LoadsWithSdk2ToolIdentityAndPerNodeLifetime()
    {
        // 清单版本必须与插件描述符一致：描述符是版本单一事实源，避免样例升级后 fixture 再次漂移
        using var fixture = PluginFixture.Create(version: new SampleMathPlugin().Descriptor.Version);
        using var registry = new VisionNodeRegistry();
        using var manager = new PluginManager(registry, NullLogger<PluginManager>.Instance);

        manager.LoadAll(fixture.Root);

        var plugin = Assert.Single(manager.Plugins);
        Assert.True(plugin.Loaded, plugin.Error);
        Assert.Equal("manifest-v2", plugin.PackageFormat);
        Assert.Equal(2, plugin.SdkApiVersion);
        Assert.False(plugin.RestartRequired);
        var tool = Assert.Single(plugin.Tools!);
        Assert.Equal("math.offset", tool.Type);
        Assert.Equal("2.0.0", tool.ToolVersion);
        Assert.Equal(VisionExecutorLifetime.PerNode, tool.Lifetime);
        Assert.True(registry.IsRegistered("math.offset"));
    }

    [Fact]
    public void V053ManifestDescriptorMismatch_FailsBeforeNodeActivation()
    {
        using var fixture = PluginFixture.Create(version: "9.9.9");
        using var registry = new VisionNodeRegistry();
        using var manager = new PluginManager(registry, NullLogger<PluginManager>.Instance);

        manager.LoadAll(fixture.Root);

        var plugin = Assert.Single(manager.Plugins);
        Assert.False(plugin.Loaded);
        Assert.Contains("does not match", plugin.Error!, StringComparison.OrdinalIgnoreCase);
        Assert.False(registry.IsRegistered("math.offset"));
    }

    [Fact]
    public void V053Rescan_ChangedActiveManifestRequiresRestartInsteadOfHotReplacement()
    {
        // 清单版本必须与插件描述符一致：描述符是版本单一事实源，避免样例升级后 fixture 再次漂移
        using var fixture = PluginFixture.Create(version: new SampleMathPlugin().Descriptor.Version);
        using var registry = new VisionNodeRegistry();
        using var manager = new PluginManager(registry, NullLogger<PluginManager>.Instance);
        manager.LoadAll(fixture.Root);
        Assert.True(Assert.Single(manager.Plugins).Loaded);

        var manifestPath = Path.Combine(Path.GetDirectoryName(fixture.AssemblyPath)!, "plugin.json");
        var text = File.ReadAllText(manifestPath);
        File.WriteAllText(manifestPath, text.Replace("VisionStudio SDK Sample", "VisionStudio SDK Sample Updated", StringComparison.Ordinal));

        var result = manager.Rescan();
        var plugin = Assert.Single(result.Plugins);
        Assert.True(plugin.Loaded);
        Assert.True(plugin.RestartRequired);
        Assert.Contains(plugin.Warnings!, x => x.Contains("restart", StringComparison.OrdinalIgnoreCase));
        Assert.True(registry.IsRegistered("math.offset"));
    }

    [Fact]
    public void ValidateNodeSchema_RejectsNewerContractMinRuntimeVersion()
    {
        var item = new NodeCatalogItem(
            Type: "plugin.future.node",
            DisplayName: "Future Node",
            Category: "Plugin",
            Description: "Requires newer runtime",
            Inputs: [],
            Outputs: [],
            Parameters: [])
        {
            Contract = new NodeContractMetadata(
                NodeType: "plugin.future.node",
                SchemaVersion: 1,
                InputPortVersion: 1,
                OutputPortVersion: 1,
                MinRuntimeVersion: "99.0.0",
                AlgorithmBackend: "Managed",
                PlatformVariance: null)
        };

        var ex = Assert.Throws<InvalidOperationException>(() =>
            PluginManager.ValidateNodeSchema(
                "plugin.future",
                item,
                new VisionPluginToolIdentity("1.0.0"),
                requireToolIdentity: true));

        Assert.Contains("99.0.0", ex.Message, StringComparison.Ordinal);
        Assert.Contains(NodeContractCatalog.CurrentRuntimeVersion, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateNodeSchema_AcceptsCompatibleContractMinRuntimeVersion()
    {
        var item = new NodeCatalogItem(
            Type: "plugin.compat.node",
            DisplayName: "Compat Node",
            Category: "Plugin",
            Description: "Compatible runtime",
            Inputs: [],
            Outputs: [],
            Parameters: [])
        {
            Contract = new NodeContractMetadata(
                NodeType: "plugin.compat.node",
                SchemaVersion: 1,
                InputPortVersion: 1,
                OutputPortVersion: 1,
                MinRuntimeVersion: NodeContractCatalog.CurrentRuntimeVersion,
                AlgorithmBackend: "Managed",
                PlatformVariance: null)
        };

        PluginManager.ValidateNodeSchema(
            "plugin.compat",
            item,
            new VisionPluginToolIdentity("1.0.0"),
            requireToolIdentity: true);
    }

    [Fact]
    public void UnifiedVersionSource_MatchesAcrossAssembliesAndContracts()
    {
        Assert.Equal(VisionStudioVersionInfo.ProductVersion, NodeContractCatalog.CurrentRuntimeVersion);
        Assert.Equal(VisionStudioVersionInfo.ProductVersion, StorageBackupService.VisionStudioVersion());
        Assert.Equal(VisionStudioVersionInfo.PluginSdkApiVersion, VisionPluginSdk.ApiVersion);
    }

    private sealed class PluginFixture : IDisposable
    {
        private PluginFixture(string root, string assemblyPath) { Root = root; AssemblyPath = assemblyPath; }
        public string Root { get; }
        public string AssemblyPath { get; }

        public static PluginFixture Create(string version)
        {
            var root = Path.Combine(Path.GetTempPath(), "visionstudio-plugin-v53-" + Guid.NewGuid().ToString("N"));
            var package = Path.Combine(root, "sample.math");
            Directory.CreateDirectory(package);
            var sourceAssembly = typeof(SampleMathPlugin).Assembly.Location;
            var assemblyPath = Path.Combine(package, "VisionStudio.Plugin.Sample.dll");
            File.Copy(sourceAssembly, assemblyPath, true);
            var manifest = new
            {
                schemaVersion = 2,
                id = "sample.math",
                name = "Sample Math Plugin",
                version,
                entryAssembly = "VisionStudio.Plugin.Sample.dll",
                enabled = true,
                minimumSdkApiVersion = 2,
                maximumSdkApiVersion = 2,
                vendor = "VisionStudio SDK Sample"
            };
            File.WriteAllText(Path.Combine(package, "plugin.json"), JsonSerializer.Serialize(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
            return new PluginFixture(root, assemblyPath);
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, true); } catch { }
        }
    }
}
