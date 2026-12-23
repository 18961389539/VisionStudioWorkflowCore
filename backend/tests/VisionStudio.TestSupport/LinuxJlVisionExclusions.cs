using System.Reflection;
using VisionStudio.Algorithms;
using Xunit.Abstractions;

namespace VisionStudio.TestSupport;

/// <summary>
/// Manifest of test methods that assert results produced by the Windows-only JLVision native
/// runtime. On Linux those tests cannot execute because JLVisionCore/JLVisionLib are absent;
/// they are excluded from discovery there and still run on Windows. New tests exercising
/// Windows-dependent nodes must be added here with the same review as a code change.
/// </summary>
internal static class LinuxJlVisionExclusions
{
    private const string ForceIsolationVariable = "VISIONSTUDIO_TEST_LINUX_ISOLATION";
    private const string ResourceSuffix = "linux-jlvision-exclusions.txt";

    private static readonly Lazy<string[]> Entries = new(LoadManifest, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly Lazy<HashSet<string>> ExcludedMethods = new(
        static () => Entries.Value
            .Where(IsMethodEntry)
            .ToHashSet(StringComparer.Ordinal),
        LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly Lazy<HashSet<string>> ExcludedCases = new(
        static () => Entries.Value
            .Where(entry => !IsMethodEntry(entry))
            .ToHashSet(StringComparer.Ordinal),
        LazyThreadSafetyMode.ExecutionAndPublication);

    public static bool IsExcluded(ITestMethod testMethod)
        => ShouldExclude(Key(testMethod));

    internal static bool ShouldExclude(string key)
    {
        if (!IsolationActive) return false;
        return ExcludedMethods.Value.Contains(key);
    }

    internal static bool IsCaseExcluded(string displayName)
    {
        if (!IsolationActive) return false;
        return ExcludedCases.Value.Contains(displayName);
    }

    internal static bool HasActiveCaseExclusions => IsolationActive && ExcludedCases.Value.Count > 0;

    internal static bool IsMethodEntry(string entry) => !entry.Contains('(');

    internal static string EntryMethodKey(string entry)
    {
        var parenthesis = entry.IndexOf('(');
        return parenthesis < 0 ? entry : entry[..parenthesis];
    }

    internal static string Key(ITestMethod testMethod) =>
        $"{testMethod.TestClass.Class.Name}.{testMethod.Method.Name}";

    internal static IReadOnlyList<string> ManifestEntries => Entries.Value;

    private static bool IsolationActive =>
        !VisionAlgorithmRuntime.SupportsJLVision ||
        string.Equals(Environment.GetEnvironmentVariable(ForceIsolationVariable), "1", StringComparison.Ordinal);

    private static string[] LoadManifest()
    {
        var assembly = typeof(LinuxJlVisionExclusions).Assembly;
        var resource = assembly.GetManifestResourceNames()
            .Single(name => name.EndsWith(ResourceSuffix, StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream);
        var entries = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            line = line.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var methodKey = EntryMethodKey(line);
            var isCase = methodKey.Length != line.Length;
            if (!IsValidEntry(methodKey) ||
                isCase && (line[^1] != ')' || line.Length == methodKey.Length + 1))
                throw new InvalidOperationException(
                    $"Invalid Linux JLVision exclusion entry '{line}'. Expected Namespace.ClassName.MethodName or Namespace.ClassName.MethodName(arguments).");
            if (!seen.Add(line))
                throw new InvalidOperationException($"Duplicate Linux JLVision exclusion entry '{line}'.");
            entries.Add(line);
        }
        entries.Sort(StringComparer.Ordinal);
        return entries.ToArray();
    }

    private static bool IsValidEntry(string entry)
    {
        var segments = entry.Split('.');
        if (segments.Length < 3) return false;
        foreach (var segment in segments)
        {
            if (segment.Length == 0) return false;
            if (!(char.IsLetter(segment[0]) || segment[0] == '_')) return false;
            for (var i = 1; i < segment.Length; i++)
                if (!(char.IsLetterOrDigit(segment[i]) || segment[i] == '_')) return false;
        }
        return true;
    }
}
