using System.Text.Json;

namespace VisionStudio.Api;

/// <summary>
/// 插件程序集 SHA-256 白名单条目。Version 为 "*" 时覆盖该插件的全部版本；
/// 否则只有完全匹配的版本可以使用该程序集哈希。
/// </summary>
public sealed record PluginAssemblyAllowEntry(
    string PluginId,
    string Version,
    string AssemblySha256,
    string AddedBy,
    string Source,
    DateTimeOffset AddedAt);

/// <summary>
/// 文件持久化的插件 DLL 白名单。语义刻意保守：
/// · 某个插件 id 一旦有白名单条目，就只允许条目中列出的哈希；
/// · 完全没有条目的插件，在 RequireAllowlist=false 时维持既有兼容行为，在 true 时一律拒绝。
/// 加载（PluginManager）与安装（PluginPackageService）共用同一份判定，避免"装得进、跑不起"。
/// </summary>
public sealed class PluginAssemblyAllowlist
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _sync = new();
    private readonly string _path;

    public PluginAssemblyAllowlist(string path, bool requireAllowlist = false)
    {
        _path = Path.GetFullPath(path);
        RequireAllowlist = requireAllowlist;
    }

    public bool RequireAllowlist { get; }

    public IReadOnlyList<PluginAssemblyAllowEntry> List()
    {
        lock (_sync) return ReadCore().OrderBy(x => x.PluginId, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Version, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public bool IsAllowed(string pluginId, string? version, string? assemblySha256)
    {
        var hash = NormalizeHash(assemblySha256, throwOnInvalid: false);
        if (hash is null || string.IsNullOrWhiteSpace(pluginId)) return false;
        lock (_sync)
        {
            var entries = ReadCore().Where(x => string.Equals(x.PluginId, pluginId, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (entries.Length == 0) return !RequireAllowlist;
            var normalizedVersion = string.IsNullOrWhiteSpace(version) ? "*" : version;
            return entries.Any(x =>
                x.AssemblySha256.Equals(hash, StringComparison.OrdinalIgnoreCase) &&
                (x.Version == "*" || x.Version.Equals(normalizedVersion, StringComparison.OrdinalIgnoreCase)));
        }
    }

    public void EnsureAllowed(string pluginId, string? version, string? assemblySha256)
    {
        if (IsAllowed(pluginId, version, assemblySha256)) return;
        var hash = NormalizeHash(assemblySha256, throwOnInvalid: false) ?? "missing-or-invalid-hash";
        throw new InvalidOperationException(
            $"Plugin assembly '{hash}' for '{pluginId}' {version ?? "any version"} is not in the host SHA-256 allowlist. " +
            "An administrator must approve the exact binary before it can be installed or loaded.");
    }

    public PluginAssemblyAllowEntry Allow(string pluginId, string? version, string assemblySha256, string addedBy, string source)
    {
        ValidatePluginId(pluginId);
        if (string.IsNullOrWhiteSpace(addedBy)) throw new InvalidOperationException("Allowlist changes require an operator identity.");
        var entry = new PluginAssemblyAllowEntry(
            pluginId,
            string.IsNullOrWhiteSpace(version) || version == "*" ? "*" : version,
            NormalizeHash(assemblySha256, throwOnInvalid: true)!,
            addedBy.Trim(),
            string.IsNullOrWhiteSpace(source) ? "api" : source.Trim(),
            DateTimeOffset.UtcNow);
        lock (_sync)
        {
            var entries = ReadCore().Where(x =>
                    !string.Equals(x.PluginId, entry.PluginId, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(x.Version, entry.Version, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(x.AssemblySha256, entry.AssemblySha256, StringComparison.OrdinalIgnoreCase))
                .ToList();
            entries.Add(entry);
            WriteCore(entries);
            return entry;
        }
    }

    public bool Revoke(string pluginId, string? version, string assemblySha256)
    {
        var hash = NormalizeHash(assemblySha256, throwOnInvalid: true)!;
        lock (_sync)
        {
            var entries = ReadCore();
            var next = entries.Where(x =>
                !(string.Equals(x.PluginId, pluginId, StringComparison.OrdinalIgnoreCase) &&
                  (string.IsNullOrWhiteSpace(version) || version == "*" || x.Version.Equals(version, StringComparison.OrdinalIgnoreCase)) &&
                  x.AssemblySha256.Equals(hash, StringComparison.OrdinalIgnoreCase))).ToArray();
            if (next.Length == entries.Count) return false;
            WriteCore(next);
            return true;
        }
    }

    private IReadOnlyList<PluginAssemblyAllowEntry> ReadCore()
    {
        if (!File.Exists(_path)) return [];
        try
        {
            return JsonSerializer.Deserialize<PluginAssemblyAllowEntry[]>(File.ReadAllBytes(_path), Json) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            // 白名单损坏时 fail closed：绝不能把"读不出来"解释成"全部允许"。
            throw new InvalidOperationException($"Plugin assembly allowlist '{_path}' is unreadable: {ex.Message}", ex);
        }
    }

    private void WriteCore(IReadOnlyList<PluginAssemblyAllowEntry> entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(entries, Json));
        File.Move(temp, _path, true);
    }

    private static string? NormalizeHash(string? value, bool throwOnInvalid)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 64 && text.All(Uri.IsHexDigit)) return text.ToLowerInvariant();
        if (throwOnInvalid) throw new InvalidOperationException("Assembly SHA-256 must be 64 hexadecimal characters.");
        return null;
    }

    private static void ValidatePluginId(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || pluginId is "." or ".." ||
            pluginId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || pluginId.Contains('/') || pluginId.Contains('\\'))
            throw new InvalidOperationException("Plugin id must be a single safe path segment.");
    }
}
