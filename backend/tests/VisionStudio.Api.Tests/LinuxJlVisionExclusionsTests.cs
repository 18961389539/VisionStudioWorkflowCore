using System.Reflection;
using VisionStudio.Algorithms;
using VisionStudio.TestSupport;

namespace VisionStudio.Api.Tests;

/// <summary>
/// API-side guard for the shared non-Windows JLVision exclusion manifest: every API entry must
/// resolve to a real test method and the platform gate must only activate outside Windows support.
/// </summary>
public sealed class LinuxJlVisionExclusionsTests
{
    private const string ApiPrefix = "VisionStudio.Api.Tests.";

    [Fact]
    public void Api_Entries_Resolve_To_Real_Test_Methods()
    {
        var assembly = typeof(LinuxJlVisionExclusionsTests).Assembly;
        var apiEntries = LinuxJlVisionExclusions.ManifestEntries
            .Where(entry => entry.StartsWith(ApiPrefix, StringComparison.Ordinal))
            .ToArray();
        Assert.NotEmpty(apiEntries);
        foreach (var entry in apiEntries)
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
            .First(entry => entry.StartsWith(ApiPrefix, StringComparison.Ordinal)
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
