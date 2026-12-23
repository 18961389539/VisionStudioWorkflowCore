using System.Collections;
using System.Reflection;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// JLVision catalog metadata is pure data so Linux catalog initialization never loads the
/// Windows-only VisionStudio.Algorithms.JLVision / JLVisionLib assemblies. On platforms where
/// the implementation assembly exists, these tests also keep the metadata and native tables
/// from drifting apart.
/// </summary>
public sealed class JlVisionCatalogMetadataTests
{
    private static readonly (string Node, string Table)[] Tables =
    [
        ("jlvision.imageOp", "JlImageOperations"),
        ("jlvision.imageGen", "JlImageOperations"),
        ("jlvision.regionOp", "JlRegionOperations"),
        ("jlvision.regionGen", "JlRegionOperations"),
        ("jlvision.regionFeature", "JlRegionFeatures"),
        ("jlvision.geometry", "JlGeometryOperations"),
        ("jlvision.matrixOp", "JlMatrixOperations"),
        ("jlvision.homMat", "JlHomMatOperations"),
        ("jlvision.contourOp", "JlContourOperations"),
        ("jlvision.contourGen", "JlContourOperations"),
        ("jlvision.threshold", "JlThresholdOperations"),
        ("jlvision.contourFeature", "JlContourFeatures"),
    ];

    [Fact]
    public void Metadata_IsCompleteAndSelfConsistent()
    {
        Assert.Equal(Tables.Length, JlVisionCatalogMetadata.ByNode.Count);
        foreach (var (node, _) in Tables)
        {
            var table = JlVisionCatalogMetadata.ByNode[node];
            Assert.NotEmpty(table);
            foreach (var (key, meta) in table)
            {
                Assert.Equal(key, meta.Key);
                Assert.False(string.IsNullOrWhiteSpace(meta.Label));
                Assert.NotNull(meta.Note);
            }
        }

        // Generator splits partition each family: the union is the full table, no overlap.
        foreach (var (owner, generator) in new[]
                 {
                     ("jlvision.imageOp", "jlvision.imageGen"),
                     ("jlvision.regionOp", "jlvision.regionGen"),
                     ("jlvision.contourOp", "jlvision.contourGen"),
                 })
        {
            var ownerKeys = JlVisionCatalogMetadata.ByNode[owner].Keys.ToHashSet(StringComparer.Ordinal);
            var generatorKeys = JlVisionCatalogMetadata.ByNode[generator].Keys.ToHashSet(StringComparer.Ordinal);
            Assert.NotEmpty(ownerKeys);
            Assert.NotEmpty(generatorKeys);
            Assert.Empty(ownerKeys.Intersect(generatorKeys, StringComparer.Ordinal));
        }
    }

    [Fact]
    public void Metadata_MatchesPlatformOperationTablesWhenAvailable()
    {
        if (!VisionAlgorithmRuntime.SupportsJLVision)
        {
            // Linux builds exclude the Windows-only implementation and native runtime; the pure
            // metadata assertions above still run on every platform.
            return;
        }

        Assembly? platform;
        try
        {
            platform = Assembly.Load("VisionStudio.Algorithms.JLVision");
        }
        catch (FileNotFoundException)
        {
            // Linux builds exclude the Windows-only implementation at runtime; pure metadata
            // above still serves the catalog and parameter forms.
            return;
        }

        foreach (var (node, tableName) in Tables)
        {
            var implementation = ReadImplementationTable(platform, tableName);
            var expected = FilterForNode(node, implementation).ToDictionary(item => item.Key, StringComparer.Ordinal);
            var metadata = JlVisionCatalogMetadata.ByNode[node];
            Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), metadata.Keys.Order(StringComparer.Ordinal));
            foreach (var (key, meta) in metadata)
            {
                var actual = expected[key];
                Assert.Equal(actual.Label, meta.Label);
                Assert.Equal(actual.Note, meta.Note);
                Assert.Equal(actual.IgnoresInput, meta.IgnoresInput);
                Assert.Equal(actual.NeedsStructuringElement, meta.NeedsStructuringElement);
                Assert.Equal(actual.NeedsSecond, meta.NeedsSecond);
                Assert.Equal(actual.NeedsB, meta.NeedsB);
            }
        }
    }

    private static IEnumerable<TableEntry> FilterForNode(string node, IReadOnlyList<TableEntry> entries)
    {
        var generator = node.EndsWith("Gen", StringComparison.Ordinal);
        return node is "jlvision.imageOp" or "jlvision.imageGen" or "jlvision.regionOp" or "jlvision.regionGen"
            or "jlvision.contourOp" or "jlvision.contourGen"
            ? entries.Where(entry => entry.IgnoresInput == generator)
            : entries;
    }

    private static IReadOnlyList<TableEntry> ReadImplementationTable(Assembly assembly, string tableName)
    {
        var type = assembly.GetType("VisionStudio.Algorithms." + tableName, throwOnError: true)!;
        var all = type.GetProperty("All", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        var entries = new List<TableEntry>();
        foreach (var pair in (IEnumerable)all)
        {
            var pairType = pair.GetType();
            var value = pairType.GetProperty("Value")!.GetValue(pair)!;
            var valueType = value.GetType();
            string Text(string name) => (string)valueType.GetProperty(name)!.GetValue(value)!;
            bool Flag(params string[] names) => names.Any(name => valueType.GetProperty(name) is { } property
                && property.PropertyType == typeof(bool)
                && (bool)property.GetValue(value)!);

            entries.Add(new TableEntry(
                Text("Key"),
                Text("Label"),
                Text("Note"),
                Flag("IgnoresInput"),
                Flag("NeedsStructuringElement"),
                Flag("NeedsSecond", "NeedsSecondImage", "NeedsSecondRegion"),
                Flag("NeedsB")));
        }
        return entries;
    }

    private sealed record TableEntry(
        string Key,
        string Label,
        string Note,
        bool IgnoresInput,
        bool NeedsStructuringElement,
        bool NeedsSecond,
        bool NeedsB);
}
