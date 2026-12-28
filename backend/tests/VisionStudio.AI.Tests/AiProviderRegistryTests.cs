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
        options.Privacy.DataResidency = "cloud-sanitized-text";
        Assert.NotNull(new AiProviderRegistry(options).NarrativeClient);
    }

    [Fact]
    public async Task ThreePrivacyModes_EnforceExpectedBoundaries_AndPreventLocalOnlyCloudContradiction()
    {
        // 1. Offline 模式：即使配置了本地模型，NarrativeClient 也必须关闭
        var offlineRegistry = new AiProviderRegistry(new AiProviderOptions
        {
            Privacy = new AiPrivacyOptions { Mode = "Offline", DataResidency = "local-only" },
            OpenAiCompatible = new OpenAiCompatibleOptions { Enabled = true, BaseUrl = "http://127.0.0.1:11434/v1", IsLocalEndpoint = true, Model = "qwen2.5:7b" }
        });
        Assert.Null(offlineRegistry.NarrativeClient);
        var offlineStatus = await offlineRegistry.BuildStatusAsync(0);
        Assert.Equal("Offline", offlineStatus.EffectiveMode);
        Assert.Equal("完全离线模式", offlineStatus.EffectiveModeLabel);
        Assert.Equal("deterministic-rules-v1", offlineStatus.ActiveModelName);

        // 2. FactoryLocal 模式：允许本地大模型，禁止外部云端模型
        var factoryLocalRegistry = new AiProviderRegistry(new AiProviderOptions
        {
            Privacy = new AiPrivacyOptions { Mode = "FactoryLocal", AllowCloudProviders = true, DataResidency = "local-only" },
            OpenAiCompatible = new OpenAiCompatibleOptions { Enabled = true, BaseUrl = "https://cloud.example/v1", IsLocalEndpoint = false, Model = "cloud-model" }
        });
        Assert.Null(factoryLocalRegistry.NarrativeClient);

        var factoryLocalValidRegistry = new AiProviderRegistry(new AiProviderOptions
        {
            Privacy = new AiPrivacyOptions { Mode = "FactoryLocal", DataResidency = "local-only" },
            OpenAiCompatible = new OpenAiCompatibleOptions { Enabled = true, BaseUrl = "http://127.0.0.1:11434/v1", IsLocalEndpoint = true, Model = "qwen2.5:7b" }
        });
        Assert.NotNull(factoryLocalValidRegistry.NarrativeClient);
        var factoryStatus = await factoryLocalValidRegistry.BuildStatusAsync(0);
        Assert.Equal("FactoryLocal", factoryStatus.EffectiveMode);
        Assert.Equal("工厂本地模式", factoryStatus.EffectiveModeLabel);
        Assert.Equal("qwen2.5:7b", factoryStatus.ActiveModelName);

        // 3. 消除 DataResidency=local-only 与 AllowCloudProviders=true 冲突：未显式指定 CloudAssisted 时，不启用云端模型
        var conflictingRegistry = new AiProviderRegistry(new AiProviderOptions
        {
            Privacy = new AiPrivacyOptions { AllowCloudProviders = true, DataResidency = "local-only" },
            OpenAiCompatible = new OpenAiCompatibleOptions { Enabled = true, BaseUrl = "https://cloud.example/v1", IsLocalEndpoint = false, Model = "cloud-model" }
        });
        Assert.Null(conflictingRegistry.NarrativeClient);
        Assert.Equal("Offline", conflictingRegistry.EffectiveMode);

        // 4. CloudAssisted 模式：允许脱敏文本发往外部模型，并明确披露允许字段
        var cloudRegistry = new AiProviderRegistry(new AiProviderOptions
        {
            Privacy = new AiPrivacyOptions { Mode = "CloudAssisted", AllowCloudProviders = true, DataResidency = "cloud-sanitized-text" },
            OpenAiCompatible = new OpenAiCompatibleOptions { Enabled = true, BaseUrl = "https://cloud.example/v1", IsLocalEndpoint = false, Model = "Qwen4-35B-A3B" }
        });
        Assert.NotNull(cloudRegistry.NarrativeClient);
        var cloudStatus = await cloudRegistry.BuildStatusAsync(0);
        Assert.Equal("CloudAssisted", cloudStatus.EffectiveMode);
        Assert.Equal("云端辅助模式", cloudStatus.EffectiveModeLabel);
        Assert.Equal("Qwen4-35B-A3B", cloudStatus.ActiveModelName);
        Assert.Contains(cloudStatus.AllowedDataFields!, f => f.Contains("脱敏", StringComparison.Ordinal));
    }
}