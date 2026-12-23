using System.Reflection;
using System.Text.RegularExpressions;
using VisionStudio.Algorithms;
using VisionStudio.TestSupport;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// Guards the non-Windows exclusion manifest: entries must name real xUnit methods, stay unique,
/// and must never hide cross-platform contract/platform tests behind a JLVision skip.
/// </summary>
public sealed class LinuxJlVisionExclusionsTests
{
    private const string EnginePrefix = "VisionStudio.Engine.Tests.";
    private static readonly string[] ForbiddenFragments =
    [
        "LinuxCatalogExecutabilityTests",
        "AssemblyBoundaryTests",
        "OnnxPreprocessingTests",
        "InferenceNodeOnnxTests",
        "BarcodeRecoveryTests",
        "BarcodeQualityNodeTests",
        "JLVisionMigrationTests.UnsupportedNativeNodeFailsBeforeCallingItsOperator"
    ];

    [Fact]
    public void Manifest_Entries_Are_WellFormed_And_Unique()
    {
        var entries = LinuxJlVisionExclusions.ManifestEntries;
        Assert.NotEmpty(entries);
        Assert.Equal(entries.Count, entries.Distinct(StringComparer.Ordinal).Count());
        var pattern = new Regex(@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*){2,}$", RegexOptions.CultureInvariant);
        foreach (var entry in entries)
        {
            Assert.Matches(pattern, LinuxJlVisionExclusions.EntryMethodKey(entry));
            if (!LinuxJlVisionExclusions.IsMethodEntry(entry))
                Assert.EndsWith(")", entry, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Manifest_Never_Excludes_CrossPlatform_Or_PlatformGuard_Tests()
    {
        foreach (var entry in LinuxJlVisionExclusions.ManifestEntries)
        {
            var methodKey = LinuxJlVisionExclusions.EntryMethodKey(entry);
            foreach (var fragment in ForbiddenFragments)
                Assert.DoesNotContain(fragment, methodKey, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Engine_Entries_Resolve_To_Real_Test_Methods()
    {
        var assembly = typeof(LinuxJlVisionExclusionsTests).Assembly;
        var engineEntries = LinuxJlVisionExclusions.ManifestEntries
            .Where(entry => entry.StartsWith(EnginePrefix, StringComparison.Ordinal))
            .ToArray();
        Assert.NotEmpty(engineEntries);
        foreach (var entry in engineEntries)
        {
            var methodKey = LinuxJlVisionExclusions.EntryMethodKey(entry);
            var lastDot = methodKey.LastIndexOf('.');
            var typeName = methodKey[..lastDot];
            var methodName = methodKey[(lastDot + 1)..];
            var type = assembly.GetType(typeName, throwOnError: false);
            Assert.True(type is not null, $"Manifest entry '{entry}' references missing type '{typeName}'.");
            var method = type!.GetMethod(
                methodName,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            Assert.True(method is not null, $"Manifest entry '{entry}' references missing method '{methodName}'.");
        }
    }

    [Fact]
    public void Exclusion_Decision_Is_Platform_Gated_And_Forceable_For_Discovery_Tests()
    {
        var sample = LinuxJlVisionExclusions.ManifestEntries
            .First(entry => entry.StartsWith(EnginePrefix, StringComparison.Ordinal)
                && LinuxJlVisionExclusions.IsMethodEntry(entry));
        var original = Environment.GetEnvironmentVariable("VISIONSTUDIO_TEST_LINUX_ISOLATION");
        try
        {
            Environment.SetEnvironmentVariable("VISIONSTUDIO_TEST_LINUX_ISOLATION", null);
            Assert.Equal(!VisionAlgorithmRuntime.SupportsJLVision, LinuxJlVisionExclusions.ShouldExclude(sample));

            Environment.SetEnvironmentVariable("VISIONSTUDIO_TEST_LINUX_ISOLATION", "1");
            Assert.True(LinuxJlVisionExclusions.ShouldExclude(sample));
            Assert.False(LinuxJlVisionExclusions.ShouldExclude(sample + "_NotInManifest"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("VISIONSTUDIO_TEST_LINUX_ISOLATION", original);
        }
    }
}
