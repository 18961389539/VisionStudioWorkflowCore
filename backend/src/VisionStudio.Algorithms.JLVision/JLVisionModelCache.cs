namespace VisionStudio.Algorithms;

/// <summary>
/// Compatibility facade delegating to <see cref="AlgorithmModelCache"/> in Contracts.
/// </summary>
public static class JLVisionModelCache
{
    public static AlgorithmModelCache.Lease Acquire(string key, Func<IDisposable> create) =>
        AlgorithmModelCache.Acquire(key, create);

    public static void Clear() => AlgorithmModelCache.Clear();
}
