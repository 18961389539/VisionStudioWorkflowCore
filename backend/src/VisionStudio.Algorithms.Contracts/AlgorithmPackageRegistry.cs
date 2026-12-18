using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace VisionStudio.Algorithms.Contracts;

internal sealed class AlgorithmPackageLoadContext(string pluginPath) : AssemblyLoadContext(isCollectible: false)
{
    private readonly AssemblyDependencyResolver _resolver = new(pluginPath);

    private static readonly HashSet<string> SharedAssemblies = new(StringComparer.OrdinalIgnoreCase)
    {
        "VisionStudio.Abstractions",
        "VisionStudio.Imaging",
        "VisionStudio.Algorithms.Contracts",
        "OpenCvSharp"
    };

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (assemblyName.Name is not null && SharedAssemblies.Contains(assemblyName.Name))
            return null; // delegate to Default ALC so VisionImage/OpenCvSharp.Mat identity stays unified
        var path = _resolver.ResolveAssemblyToPath(assemblyName);
        return path is not null ? LoadFromAssemblyPath(path) : null;
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return path is not null ? LoadUnmanagedDllFromPath(path) : IntPtr.Zero;
    }
}

public sealed class AlgorithmPackageRegistry
{
    public static AlgorithmPackageRegistry Default { get; } = new();

    private readonly object _sync = new();
    private readonly Dictionary<string, IVisionAlgorithmPackage> _packages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AlgorithmPackageStatus> _statuses = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string PackageId, Type Contract), object> _backends = new();
    private readonly HashSet<string> _scannedAssemblies = new(StringComparer.OrdinalIgnoreCase);
    private AlgorithmPackageOptions _options = new();
    private AlgorithmLicenseVerificationResult? _licenseResult;
    private bool _discovered;

    public void Configure(AlgorithmPackageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (_sync)
        {
            _options = options;
            _licenseResult = !string.IsNullOrWhiteSpace(options.LicenseFilePath)
                ? AlgorithmLicenseValidator.VerifyFile(options.LicenseFilePath, options.TrustedLicenseThumbprint)
                : null;
            ReevaluateAllLocked();
        }
    }

    public AlgorithmLicenseVerificationResult? LicenseStatus
    {
        get { lock (_sync) return _licenseResult; }
    }

    public void RegisterPackage(IVisionAlgorithmPackage package, string? assemblyPath = null)
    {
        ArgumentNullException.ThrowIfNull(package);
        lock (_sync)
        {
            var id = package.Descriptor.Id;
            _packages[id] = package;
            EvaluatePackageLocked(package, assemblyPath);
        }
    }

    public void SetBackend<T>(string packageId, T backend) where T : class
    {
        ArgumentNullException.ThrowIfNull(backend);
        lock (_sync)
            _backends[(packageId, typeof(T))] = backend;
    }

    public bool TryGetBackend<T>(string packageId, out T? backend) where T : class
    {
        EnsureDiscovered();
        lock (_sync)
        {
            if (_statuses.TryGetValue(packageId, out var status) && status.State != AlgorithmPackageState.Loaded)
            {
                backend = null;
                return false;
            }
            if (_backends.TryGetValue((packageId, typeof(T)), out var raw) && raw is T typed)
            {
                backend = typed;
                return true;
            }
            backend = null;
            return false;
        }
    }

    public T RequireBackend<T>(string packageId) where T : class
    {
        EnsureDiscovered();
        lock (_sync)
        {
            if (_statuses.TryGetValue(packageId, out var status))
            {
                if (status.State == AlgorithmPackageState.Unlicensed)
                    throw new InvalidOperationException($"[algorithm-license-required] Algorithm package '{packageId}' requires a valid commercial license: {status.LicenseError ?? "no license"}.");
                if (status.State != AlgorithmPackageState.Loaded)
                    throw new InvalidOperationException($"[algorithm-package-unavailable] Algorithm package '{packageId}' is not available (state={status.State}): {status.LoadError ?? status.LicenseError ?? "unavailable"}.");
            }

            if (_backends.TryGetValue((packageId, typeof(T)), out var raw) && raw is T typed)
                return typed;

            throw new InvalidOperationException($"[algorithm-package-unavailable] Algorithm package '{packageId}' ({typeof(T).Name}) is not installed.");
        }
    }

    public bool IsPackageUsable(string packageId)
    {
        EnsureDiscovered();
        lock (_sync)
            return _statuses.TryGetValue(packageId, out var status) && status.State == AlgorithmPackageState.Loaded;
    }

    public IReadOnlyList<AlgorithmPackageStatus> ListStatuses()
    {
        EnsureDiscovered();
        lock (_sync)
            return _statuses.Values.OrderBy(s => s.Id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public void DiscoverBuiltInAndExternal(string? algorithmsRoot = null)
    {
        lock (_sync)
        {
            _discovered = true;
            // 1) Inspect already-loaded assemblies
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                TryRegisterFromAssemblyLocked(asm, asm.Location);

            // 2) Probe well-known split algorithm assemblies sitting beside the host (excluding JLVision on non-Windows)
            var baseDir = AppContext.BaseDirectory;
            var candidateNames = new List<string>
            {
                "VisionStudio.Algorithms.OpenCv.dll",
                "VisionStudio.Algorithms.Onnx.dll",
                "VisionStudio.Algorithms.Ocr.dll",
                "VisionStudio.Algorithms.ThreeD.dll"
            };
            if (OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64)
                candidateNames.Add("VisionStudio.Algorithms.JLVision.dll");

            foreach (var fileName in candidateNames)
            {
                var path = Path.Combine(baseDir, fileName);
                if (!File.Exists(path)) continue;
                try
                {
                    var asmName = AssemblyName.GetAssemblyName(path);
                    var asm = AssemblyLoadContext.Default.LoadFromAssemblyName(asmName);
                    TryRegisterFromAssemblyLocked(asm, path);
                }
                catch (Exception ex)
                {
                    RecordAssemblyLoadFailureLocked(Path.GetFileNameWithoutExtension(fileName), path, ex);
                }
            }

            // 3) Probe pluggable algorithm packages under <algorithmsRoot>/<id>/VisionStudio.Algorithms.*.dll
            var root = algorithmsRoot ?? _options.AlgorithmsRoot ?? Path.Combine(baseDir, "algorithms");
            if (Directory.Exists(root))
            {
                foreach (var dir in Directory.GetDirectories(root).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    var pkgId = Path.GetFileName(dir);
                    if (pkgId.Equals(AlgorithmPackageIds.JlVision, StringComparison.OrdinalIgnoreCase) &&
                        !(OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64))
                        continue;

                    foreach (var dll in Directory.GetFiles(dir, "VisionStudio.Algorithms.*.dll", SearchOption.TopDirectoryOnly))
                    {
                        if (Path.GetFileName(dll).Equals("VisionStudio.Algorithms.Contracts.dll", StringComparison.OrdinalIgnoreCase))
                            continue;
                        try
                        {
                            var alc = new AlgorithmPackageLoadContext(dll);
                            var asm = alc.LoadFromAssemblyPath(dll);
                            TryRegisterFromAssemblyLocked(asm, dll);
                        }
                        catch (Exception ex)
                        {
                            RecordAssemblyLoadFailureLocked(pkgId, dll, ex);
                        }
                    }
                }
            }
        }
    }

    private void EnsureDiscovered()
    {
        if (_discovered) return;
        DiscoverBuiltInAndExternal();
    }

    private void TryRegisterFromAssemblyLocked(Assembly asm, string? location)
    {
        var key = asm.FullName ?? asm.GetName().Name ?? string.Empty;
        if (!_scannedAssemblies.Add(key)) return;
        if (string.IsNullOrWhiteSpace(key) || !key.StartsWith("VisionStudio.Algorithms.", StringComparison.OrdinalIgnoreCase))
            return;
        if (key.StartsWith("VisionStudio.Algorithms.Contracts", StringComparison.OrdinalIgnoreCase))
            return;

        Type[] types;
        try { types = asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t is not null).Cast<Type>().ToArray(); }

        foreach (var type in types)
        {
            if (type.IsAbstract || type.IsInterface || !typeof(IVisionAlgorithmPackage).IsAssignableFrom(type))
                continue;
            if (Activator.CreateInstance(type) is IVisionAlgorithmPackage pkg)
            {
                _packages[pkg.Descriptor.Id] = pkg;
                EvaluatePackageLocked(pkg, location);
            }
        }
    }

    private void ReevaluateAllLocked()
    {
        foreach (var (id, pkg) in _packages)
            EvaluatePackageLocked(pkg, _statuses.TryGetValue(id, out var prev) ? prev.AssemblyPath : null);
    }

    private void EvaluatePackageLocked(IVisionAlgorithmPackage package, string? assemblyPath)
    {
        var desc = package.Descriptor;
        if (_options.DisabledPackages.Contains(desc.Id))
        {
            _statuses[desc.Id] = new AlgorithmPackageStatus(desc.Id, desc.DisplayName, desc.Version, desc.Tier, desc.RequiresCommercialLicense,
                AlgorithmPackageState.DisabledByConfig, false, null, null, "Disabled by VisionStudio:Algorithms configuration.", assemblyPath);
            return;
        }

        if (!IsPlatformSupported(desc.SupportedPlatforms))
        {
            _statuses[desc.Id] = new AlgorithmPackageStatus(desc.Id, desc.DisplayName, desc.Version, desc.Tier, desc.RequiresCommercialLicense,
                AlgorithmPackageState.PlatformUnsupported, false, null, null, $"Not supported on current OS/architecture.", assemblyPath);
            return;
        }

        var (licensed, licenseError) = EvaluateLicenseLocked(desc);
        if (!licensed)
        {
            _statuses[desc.Id] = new AlgorithmPackageStatus(desc.Id, desc.DisplayName, desc.Version, desc.Tier, desc.RequiresCommercialLicense,
                AlgorithmPackageState.Unlicensed, false, licenseError, null, null, assemblyPath);
            return;
        }

        try
        {
            package.RegisterBackends(this);
            var nativeVersion = package.ProbeNativeRuntime();
            _statuses[desc.Id] = new AlgorithmPackageStatus(desc.Id, desc.DisplayName, desc.Version, desc.Tier, desc.RequiresCommercialLicense,
                AlgorithmPackageState.Loaded, true, null, nativeVersion, null, assemblyPath);
        }
        catch (Exception ex)
        {
            // Isolate native load failures per package so host startup never aborts for an unrelated package
            _statuses[desc.Id] = new AlgorithmPackageStatus(desc.Id, desc.DisplayName, desc.Version, desc.Tier, desc.RequiresCommercialLicense,
                AlgorithmPackageState.NativeLoadFailed, true, null, null, ex.Message, assemblyPath);
        }
    }

    private (bool Licensed, string? Error) EvaluateLicenseLocked(AlgorithmPackageDescriptor desc)
    {
        if (!desc.RequiresCommercialLicense || !_options.EnforceCommercialLicense)
            return (true, null);
        if (_licenseResult is null || !_licenseResult.Present)
            return (false, "No algorithm-license.json found while EnforceCommercialLicense=true.");
        if (!_licenseResult.Valid)
            return (false, _licenseResult.Error ?? "License validation failed.");
        var entitled = _licenseResult.EntitledPackages.Contains(desc.Id, StringComparer.OrdinalIgnoreCase) ||
                       _licenseResult.EntitledPackages.Contains("*", StringComparer.OrdinalIgnoreCase);
        return entitled
            ? (true, null)
            : (false, $"License '{_licenseResult.LicenseId}' does not entitle package '{desc.Id}'.");
    }

    private void RecordAssemblyLoadFailureLocked(string rawId, string path, Exception ex)
    {
        var id = rawId.Replace("VisionStudio.Algorithms.", "", StringComparison.OrdinalIgnoreCase).ToLowerInvariant();
        if (_statuses.ContainsKey(id)) return;
        _statuses[id] = new AlgorithmPackageStatus(id, rawId, "unknown", AlgorithmLicenseTier.Standard, false,
            AlgorithmPackageState.NativeLoadFailed, false, null, null, ex.Message, path);
    }

    private static bool IsPlatformSupported(IReadOnlyList<string> platforms)
    {
        if (platforms.Count == 0) return true;
        var current = (OperatingSystem.IsWindows() ? "win-" : OperatingSystem.IsLinux() ? "linux-" : "other-") +
                      RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        return platforms.Any(p => p.Equals("*", StringComparison.Ordinal) || p.Equals(current, StringComparison.OrdinalIgnoreCase));
    }
}
