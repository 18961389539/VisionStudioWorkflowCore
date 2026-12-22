using VisionStudio.AI.Providers;

namespace VisionStudio.AI.Tests;

public sealed class AiProviderRegistryTests
{
    [Fact]
    public async Task DefaultConfiguration_IsFullyLocalAndDoesNotRequireNetwork()
    {
        var registry = new AiProviderRegistry(new AiProviderOptions());
        var status = await registry.BuildStatusAsync(3);

        Assert.True(status.Enabled);
        Assert.Contains(status.Providers, provider => provider.Descriptor.Id == "local-rules" && provider.Health.Online);
        Assert.False(status.ImageLeavesHost);
        Assert.False(status.Privacy.AllowCloudProviders);
        Assert.Null(registry.NarrativeClient);
        Assert.Contains(status.Guardrails, item => item.Contains("不写 PLC", StringComparison.Ordinal));
    }

    [Fact]
    public void LocalEndpoint_IsAllowedWithoutCloudPermission()
    {
        var registry = new AiProviderRegistry(new AiProviderOptions
        {
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Enabled = true,
                BaseUrl = "http://127.0.0.1:11434/v1",
                IsLocalEndpoint = true
            }
        });

        Assert.NotNull(registry.NarrativeClient);
        Assert.True(registry.NarrativeClient!.Descriptor.IsLocal);
    }

    [Fact]
    public void RemoteEndpoint_RequiresCloudPermission()
    {
        var options = new AiProviderOptions
        {
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Enabled = true,
                BaseUrl = "https://example.invalid/v1",
                IsLocalEndpoint = false
            }
        };
        Assert.Null(new AiProviderRegistry(options).NarrativeClient);

        options.Privacy.AllowCloudProviders = true;
        Assert.NotNull(new AiProviderRegistry(options).NarrativeClient);
    }
}