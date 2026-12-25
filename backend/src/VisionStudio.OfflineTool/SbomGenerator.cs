using System.Text;
using System.Text.Json;

namespace VisionStudio.OfflineTool;

public static class SbomGenerator
{
    public static int GenerateCycloneDx(
        string publishDir,
        string outputPath,
        string? frontendLockPath = null,
        string? productVersion = null)
    {
        var fullPublish = Path.GetFullPath(publishDir);
        if (!Directory.Exists(fullPublish))
            throw new DirectoryNotFoundException($"Publish directory not found: {fullPublish}");

        var version = ResolveVersion(fullPublish, productVersion);
        var components = new List<Dictionary<string, object?>>();
        var seenRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var depsPath = Path.Combine(fullPublish, "VisionStudio.Api.deps.json");
        if (File.Exists(depsPath))
            CollectDotNetDependencies(depsPath, fullPublish, components, seenRefs);

        if (!string.IsNullOrWhiteSpace(frontendLockPath) && File.Exists(frontendLockPath))
            CollectNpmDependencies(frontendLockPath, components, seenRefs);

        var bom = new Dictionary<string, object?>
        {
            ["bomFormat"] = "CycloneDX",
            ["specVersion"] = "1.5",
            ["serialNumber"] = $"urn:uuid:{Guid.NewGuid():D}",
            ["version"] = 1,
            ["metadata"] = new Dictionary<string, object?>
            {
                ["timestamp"] = DateTimeOffset.UtcNow.ToString("o"),
                ["tools"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["vendor"] = "VisionStudio",
                        ["name"] = "VisionStudio.OfflineTool",
                        ["version"] = version
                    }
                },
                ["component"] = new Dictionary<string, object?>
                {
                    ["type"] = "application",
                    ["bom-ref"] = $"pkg:generic/visionstudio-workflowcore@{version}",
                    ["name"] = "VisionStudio.WorkflowCore",
                    ["version"] = version,
                    ["purl"] = $"pkg:generic/visionstudio-workflowcore@{version}"
                }
            },
            ["components"] = components
        };

        var fullOut = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
        File.WriteAllText(fullOut, JsonSerializer.Serialize(bom, OfflineJson.Options), new UTF8Encoding(false));
        return components.Count;
    }

    public static (bool Valid, int ComponentCount, string? Error) VerifyCycloneDx(string sbomPath)
    {
        if (!File.Exists(sbomPath))
            return (false, 0, $"SBOM file not found: {sbomPath}");

        using var doc = JsonDocument.Parse(File.ReadAllBytes(sbomPath));
        var root = doc.RootElement;
        if (!root.TryGetProperty("bomFormat", out var format) || !string.Equals(format.GetString(), "CycloneDX", StringComparison.Ordinal))
            return (false, 0, "Invalid bomFormat (expected CycloneDX).");
        if (!root.TryGetProperty("specVersion", out var spec) || string.IsNullOrWhiteSpace(spec.GetString()))
            return (false, 0, "Missing specVersion.");
        if (!root.TryGetProperty("components", out var comps) || comps.ValueKind != JsonValueKind.Array || comps.GetArrayLength() == 0)
            return (false, 0, "SBOM contains no components.");

        return (true, comps.GetArrayLength(), null);
    }

    private static string ResolveVersion(string publishDir, string? explicitVersion)
    {
        if (!string.IsNullOrWhiteSpace(explicitVersion)) return explicitVersion.Trim();
        var buildInfo = Path.Combine(publishDir, "build-info.json");
        if (File.Exists(buildInfo))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(buildInfo));
                if (doc.RootElement.TryGetProperty("version", out var v) && !string.IsNullOrWhiteSpace(v.GetString()))
                    return v.GetString()!;
            }
            catch (JsonException) { /* fallback */ }
        }
        return VisionStudio.Abstractions.VisionStudioVersionInfo.ProductVersion;
    }

    private static void CollectDotNetDependencies(
        string depsPath,
        string publishDir,
        List<Dictionary<string, object?>> components,
        HashSet<string> seenRefs)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(depsPath));
        var root = doc.RootElement;
        var libraries = root.TryGetProperty("libraries", out var libsEl) && libsEl.ValueKind == JsonValueKind.Object
            ? libsEl
            : default;

        var runtimeFilesByLibrary = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("targets", out var targetsEl) && targetsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var targetProp in targetsEl.EnumerateObject())
            {
                if (targetProp.Value.ValueKind != JsonValueKind.Object) continue;
                foreach (var pkgProp in targetProp.Value.EnumerateObject())
                {
                    if (!runtimeFilesByLibrary.TryGetValue(pkgProp.Name, out var list))
                    {
                        list = [];
                        runtimeFilesByLibrary[pkgProp.Name] = list;
                    }
                    if (pkgProp.Value.TryGetProperty("runtime", out var rt) && rt.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var dll in rt.EnumerateObject())
                            list.Add(dll.Name);
                    }
                }
            }
        }

        if (libraries.ValueKind != JsonValueKind.Object) return;
        foreach (var lib in libraries.EnumerateObject().OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            var slash = lib.Name.IndexOf('/');
            if (slash <= 0) continue;
            var name = lib.Name[..slash];
            var ver = lib.Name[(slash + 1)..];
            var type = lib.Value.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;
            var isPackage = string.Equals(type, "package", StringComparison.OrdinalIgnoreCase);
            var purl = isPackage
                ? $"pkg:nuget/{name}@{ver}"
                : $"pkg:generic/{name}@{ver}";
            if (!seenRefs.Add(purl)) continue;

            var hashes = new List<Dictionary<string, string>>();
            if (runtimeFilesByLibrary.TryGetValue(lib.Name, out var files))
            {
                foreach (var rel in files)
                {
                    var candidate = Path.Combine(publishDir, Path.GetFileName(rel));
                    if (!File.Exists(candidate)) continue;
                    hashes.Add(new Dictionary<string, string>
                    {
                        ["alg"] = "SHA-256",
                        ["content"] = IntegrityAndSigning.ComputeFileSha256(candidate)
                    });
                    break;
                }
            }

            var entry = new Dictionary<string, object?>
            {
                ["type"] = "library",
                ["bom-ref"] = purl,
                ["name"] = name,
                ["version"] = ver,
                ["purl"] = purl,
                ["scope"] = "required"
            };
            if (hashes.Count > 0) entry["hashes"] = hashes;
            components.Add(entry);
        }
    }

    private static void CollectNpmDependencies(
        string lockPath,
        List<Dictionary<string, object?>> components,
        HashSet<string> seenRefs)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(lockPath));
        if (!doc.RootElement.TryGetProperty("packages", out var packages) || packages.ValueKind != JsonValueKind.Object)
            return;

        foreach (var pkg in packages.EnumerateObject().OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(pkg.Name)) continue; // root project
            var marker = "node_modules/";
            var idx = pkg.Name.LastIndexOf(marker, StringComparison.Ordinal);
            var name = idx >= 0 ? pkg.Name[(idx + marker.Length)..] : pkg.Name;
            var version = pkg.Value.TryGetProperty("version", out var vEl) ? vEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(version)) continue;

            var purl = $"pkg:npm/{name}@{version}";
            if (!seenRefs.Add(purl)) continue;

            var isDev = pkg.Value.TryGetProperty("dev", out var devEl) && devEl.ValueKind == JsonValueKind.True;
            var entry = new Dictionary<string, object?>
            {
                ["type"] = "library",
                ["bom-ref"] = purl,
                ["name"] = name,
                ["version"] = version,
                ["purl"] = purl,
                ["scope"] = isDev ? "optional" : "required"
            };
            if (pkg.Value.TryGetProperty("integrity", out var intEl) && intEl.GetString() is { Length: > 0 } integrity)
            {
                var dash = integrity.IndexOf('-');
                if (dash > 0)
                {
                    var alg = integrity[..dash].ToUpperInvariant() switch
                    {
                        "SHA512" => "SHA-512",
                        "SHA256" => "SHA-256",
                        "SHA1" => "SHA-1",
                        _ => integrity[..dash].ToUpperInvariant()
                    };
                    entry["hashes"] = new object[]
                    {
                        new Dictionary<string, string> { ["alg"] = alg, ["content"] = integrity[(dash + 1)..] }
                    };
                }
            }
            components.Add(entry);
        }
    }
}
