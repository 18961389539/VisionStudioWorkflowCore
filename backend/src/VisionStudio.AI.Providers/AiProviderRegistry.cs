using VisionStudio.AI.Abstractions;

namespace VisionStudio.AI.Providers;

/// <summary>
/// 提供者注册表：本地规则引擎恒定存在；OpenAI 兼容端点按配置与隐私策略接入。
/// 任何提供者离线都只影响自由文本叙述，不影响规则诊断与工作流生成。
/// </summary>
public sealed class AiProviderRegistry
{
    private readonly AiProviderOptions _options;
    private readonly RuleBasedAiModelClient _localRules = new();
    private readonly OpenAiCompatibleAiModelClient? _remote;

    public AiProviderRegistry(AiProviderOptions options, HttpClient? httpClient = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (_options.Enabled && _options.OpenAiCompatible.Enabled)
        {
            var client = httpClient ?? new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(Math.Clamp(_options.OpenAiCompatible.TimeoutSeconds, 3, 300))
            };
            _remote = new OpenAiCompatibleAiModelClient(client, _options.OpenAiCompatible);
        }
    }

    public bool Enabled => _options.Enabled;

    public AiPrivacyPolicy Privacy => new(
        AllowCloudProviders: EffectiveMode == AiPrivacyModes.CloudAssisted,
        AllowImageUpload: false,
        DataResidency: _options.Privacy.DataResidency,
        Mode: EffectiveMode);

    public string EffectiveMode
    {
        get
        {
            if (!_options.Enabled) return AiPrivacyModes.Offline;
            var explicitMode = _options.Privacy.Mode?.Trim();
            if (string.Equals(explicitMode, AiPrivacyModes.Offline, StringComparison.OrdinalIgnoreCase))
                return AiPrivacyModes.Offline;
            if (string.Equals(explicitMode, AiPrivacyModes.FactoryLocal, StringComparison.OrdinalIgnoreCase))
                return AiPrivacyModes.FactoryLocal;
            if (string.Equals(explicitMode, AiPrivacyModes.CloudAssisted, StringComparison.OrdinalIgnoreCase))
                return AiPrivacyModes.CloudAssisted;

            // 未显式指定 Mode 时：若 DataResidency 为 local-only，严禁开启云端模式（消除配置冲突）
            if (_remote is null) return AiPrivacyModes.Offline;
            if (_remote.Descriptor.IsLocal) return AiPrivacyModes.FactoryLocal;
            var localOnlyResidency = string.Equals(_options.Privacy.DataResidency?.Trim(), "local-only", StringComparison.OrdinalIgnoreCase);
            if (!localOnlyResidency && _options.Privacy.AllowCloudProviders)
                return AiPrivacyModes.CloudAssisted;
            return AiPrivacyModes.Offline;
        }
    }

    public IReadOnlyList<string> AllowedDataFields => EffectiveMode switch
    {
        AiPrivacyModes.CloudAssisted => ["脱敏结构化统计量", "规则诊断结论", "参数名称与数值（不含图像）"],
        AiPrivacyModes.FactoryLocal => ["本机/内网结构化统计量", "规则诊断结论", "参数名称与数值（不含图像）"],
        _ => ["仅本机规则引擎（无外部数据传输）"]
    };

    public IReadOnlyList<IAiModelClient> Providers =>
        _remote is null ? [_localRules] : [_localRules, _remote];

    /// <summary>
    /// 可用于自由文本叙述的模型。严格受 EffectiveMode 约束：
    /// Offline -> 仅本地规则；FactoryLocal -> 仅本地大模型；CloudAssisted -> 允许脱敏文本发往外部文本模型。
    /// </summary>
    public IAiModelClient? NarrativeClient
    {
        get
        {
            if (!_options.Enabled || _remote is null) return null;
            return EffectiveMode switch
            {
                AiPrivacyModes.FactoryLocal => _remote.Descriptor.IsLocal ? _remote : null,
                AiPrivacyModes.CloudAssisted => _remote.Descriptor.IsLocal || _options.Privacy.AllowCloudProviders ? _remote : null,
                _ => null
            };
        }
    }

    public async Task<AiStatusResult> BuildStatusAsync(int suggestionCount, CancellationToken cancellationToken = default)
    {
        var statuses = new List<AiProviderStatus>(Providers.Count);
        foreach (var provider in Providers)
        {
            // 状态页必须快速返回：端点不可达时最多等 3 秒，超时按离线展示。
            using var healthTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            healthTimeout.CancelAfter(TimeSpan.FromSeconds(3));
            var health = await provider.CheckHealthAsync(healthTimeout.Token).ConfigureAwait(false);
            statuses.Add(new AiProviderStatus(provider.Descriptor, health));
        }

        var activeClient = NarrativeClient ?? _localRules;
        return new AiStatusResult(
            Enabled: _options.Enabled,
            Providers: statuses,
            Privacy: Privacy,
            ImageLeavesHost: false,
            SuggestionCount: suggestionCount,
            Guardrails:
            [
                "AI 不在线时，参数诊断、手工调参与流程编辑等原有功能继续正常工作。",
                "AI 只生成建议与候选文档，不发布生产配方、不写 PLC、不触发设备运动。",
                "客户图片默认保留在本地；诊断请求只包含结构化统计量。",
                "所有 AI 建议保存前后快照，可追溯、可撤销并写入审计链。",
                "AI 生成的工作流必须通过现有 VisionWorkflowCompiler 编译校验后才能进入设计器。"
            ],
            EffectiveMode: EffectiveMode,
            EffectiveModeLabel: AiPrivacyModes.GetDisplayName(EffectiveMode),
            ActiveModelName: activeClient.Descriptor.Model,
            AllowedDataFields: AllowedDataFields);
    }
}