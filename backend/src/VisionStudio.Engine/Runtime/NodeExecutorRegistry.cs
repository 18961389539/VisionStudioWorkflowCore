namespace VisionStudio.Engine.Runtime;

/// <summary>
/// Looks up node executors, enforces platform/package availability, and routes dry-run execution.
/// </summary>
public sealed class NodeExecutorRegistry(VisionNodeRegistry registry)
{
    internal VisionNodeRegistration Require(string nodeType) => registry.Require(nodeType);

    internal static void EnsureExecutorAvailable(string nodeType)
    {
        if (!Algorithms.VisionAlgorithmRuntime.SupportsJLVision &&
            nodeType.StartsWith("jlvision.", StringComparison.OrdinalIgnoreCase))
            throw new PlatformNotSupportedException($"Node '{nodeType}' requires JLVision on Windows x64.");

        if (Algorithms.VisionAlgorithmRuntime.RequiredPackageForNode(nodeType) is { } requiredPackage)
        {
            var pkgStatus = AlgorithmPackageRegistry.Default.ListStatuses()
                .FirstOrDefault(s => s.Id.Equals(requiredPackage, StringComparison.OrdinalIgnoreCase));
            if (pkgStatus is not null && pkgStatus.State == AlgorithmPackageState.Unlicensed)
                throw new InvalidOperationException($"[algorithm-license-required] Node '{nodeType}' requires a commercial license for algorithm package '{requiredPackage}': {pkgStatus.LicenseError ?? "unlicensed"}.");
            if (pkgStatus is not null && pkgStatus.State != AlgorithmPackageState.Loaded)
                throw new InvalidOperationException($"[algorithm-package-unavailable] Node '{nodeType}' requires algorithm package '{requiredPackage}' (state={pkgStatus.State}): {pkgStatus.LoadError ?? "unavailable"}.");
        }
    }

    internal static NodeExecutorResult ExecuteDryRun(
        NodeDefinition node,
        NodeCatalogItem catalog,
        IReadOnlyDictionary<string, VisionValue> inputs)
        => DryRunSideEffectExecutor.Execute(node, catalog, inputs);

    internal static bool IsJlVisionNativeLoadFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is OperationCanceledException) return false;
            if (current is DllNotFoundException or FileNotFoundException or TypeLoadException
                or BadImageFormatException or TypeInitializationException)
            {
                var text = current.Message + " " + current;
                if (text.Contains("JLVisionCore", StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("JLVisionLib", StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("VisionStudio.Algorithms.JLVision", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }
}
