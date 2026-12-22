using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine;

namespace VisionStudio.Engine.Tests;

public sealed class NodeContractTests
{
    [Fact]
    public void Catalog_EveryNodeDeclaresValidContractMetadata()
    {
        foreach (var item in BuiltInNodeCatalog.Items)
        {
            Assert.NotNull(item.Contract);
            var contract = item.Contract!;
            Assert.Equal(item.Type, contract.NodeType);
            Assert.True(contract.SchemaVersion >= 1, $"{item.Type}: schemaVersion must be >= 1");
            Assert.True(contract.InputPortVersion >= 1, $"{item.Type}: inputPortVersion must be >= 1");
            Assert.True(contract.OutputPortVersion >= 1, $"{item.Type}: outputPortVersion must be >= 1");
            Assert.False(string.IsNullOrWhiteSpace(contract.MinRuntimeVersion), $"{item.Type}: minRuntimeVersion required");
            Assert.False(string.IsNullOrWhiteSpace(contract.AlgorithmBackend), $"{item.Type}: algorithmBackend required");
        }
    }

    [Fact]
    public void Declarations_OnlyReferenceExistingCatalogNodes()
    {
        var known = BuiltInNodeCatalog.Items.Select(x => x.Type).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unknown = NodeContractCatalog.Declarations.Keys.Where(t => !known.Contains(t)).ToArray();
        Assert.Empty(unknown);
    }

    [Fact]
    public void MeasureCaliper_MatchesExpectedContractVersionAndVariances()
    {
        var caliper = BuiltInNodeCatalog.Require("measure.caliper");
        Assert.NotNull(caliper.Contract);
        var contract = caliper.Contract!;

        Assert.Equal("measure.caliper", contract.NodeType);
        Assert.Equal(3, contract.SchemaVersion);
        Assert.Equal(1, contract.InputPortVersion);
        Assert.Equal(2, contract.OutputPortVersion);
        Assert.Equal("0.63.0", contract.MinRuntimeVersion);
        Assert.Equal("opencv", contract.AlgorithmBackend);
        Assert.Equal("measure.caliper.v2-to-v3", contract.ParameterMigration);
        Assert.NotEmpty(contract.ParameterDefaultChanges!);
        Assert.NotEmpty(contract.UnitChanges!);
        Assert.NotEmpty(contract.CoordinateSystemChanges!);
        Assert.NotEmpty(contract.AlgorithmBackendChanges!);
        Assert.True(contract.PlatformVariance?.HasVariance);
    }

    [Fact]
    public void CoordinatePoint_DeclaresPixelFrameMigration()
    {
        var point = BuiltInNodeCatalog.Require("coordinate.point");
        var contract = point.Contract!;
        Assert.Equal(2, contract.SchemaVersion);
        Assert.Equal("coordinate.point.v1-to-v2", contract.ParameterMigration);
        Assert.NotEmpty(contract.CoordinateSystemChanges!);
        Assert.NotEmpty(contract.UnitChanges!);
    }

    [Fact]
    public void ContractMigrator_CapturesBeforeAfterSnapshots_AndIsIdempotent()
    {
        var workflow = new WorkflowDefinition(
            "legacy-contract-wf",
            "Legacy Contract Workflow",
            [
                Node("caliper", "measure.caliper", """{"edgeThreshold":14}"""),
                Node("morph", "image.morphology", """{"operation":"erode","inputMode":"gray","kernelSize":7}"""),
                Node("crop", "image.crop", """{"x":10,"y":20,"width":100,"height":80}"""),
                Node("blur", "image.blur.gaussian", """{"kernelSize":5}""")
            ],
            []);

        var first = NodeContractMigrator.Migrate("legacy-contract-wf", workflow);
        Assert.True(first.Compatible);
        Assert.True(first.NeedsMigration);
        Assert.False(first.Blocked);
        Assert.Empty(first.BlockingReasons);
        Assert.Equal(4, first.NodeSnapshots.Count);

        var caliperSnap = first.NodeSnapshots.Single(s => s.NodeId == "caliper");
        Assert.Null(caliperSnap.BeforeSchemaVersion);
        Assert.Equal(3, caliperSnap.AfterSchemaVersion);
        Assert.Equal("none", caliperSnap.AfterParameters["refine"].GetString());
        Assert.False(caliperSnap.BeforeParameters.ContainsKey("refine"));

        var morphSnap = first.NodeSnapshots.Single(s => s.NodeId == "morph");
        Assert.Equal("auto", morphSnap.AfterParameters["inputMode"].GetString());
        Assert.Equal(7, morphSnap.AfterParameters["kernelWidth"].GetInt32());
        Assert.Equal(7, morphSnap.AfterParameters["kernelHeight"].GetInt32());
        Assert.False(morphSnap.AfterParameters.ContainsKey("kernelSize"));

        var cropSnap = first.NodeSnapshots.Single(s => s.NodeId == "crop");
        Assert.Equal("Rectangle", cropSnap.AfterParameters["roi"].GetProperty("type").GetString());

        var blurSnap = first.NodeSnapshots.Single(s => s.NodeId == "blur");
        Assert.Equal("image.blur.gaussian", blurSnap.BeforeType);
        Assert.Equal("image.filter", blurSnap.AfterType);
        Assert.Equal("gaussian", blurSnap.AfterParameters["method"].GetString());

        // Second pass on migrated workflow is clean and requires no further migration.
        var second = NodeContractMigrator.Migrate("legacy-contract-wf", first.MigratedWorkflow);
        Assert.True(second.Compatible);
        Assert.False(second.NeedsMigration);
        Assert.Empty(second.NodeSnapshots);
    }

    [Fact]
    public void ContractMigrator_ReportsExplicitBlockingReasons_WhenMigrationCannotProceed()
    {
        var unknownAndSelector = new WorkflowDefinition(
            "blocked-wf",
            "Blocked",
            [
                Node("missing", "custom.missingPluginNode", "{}"),
                Node("gs", "image.grayscale", """{"mode":"invalid-channel"}"""),
                Node("rx", "text.regex", """{"pattern":""}"""),
                Node("future", "measure.caliper", """{"edgeThreshold":12}""", schemaVersion: 99),
                Node("badCrop", "image.crop", """{"x":0,"y":0,"width":0,"height":10}""")
            ],
            []);

        var result = NodeContractMigrator.Migrate("blocked-wf", unknownAndSelector);
        Assert.False(result.Compatible);
        Assert.True(result.Blocked);
        Assert.Contains(result.BlockingReasons, b => b.Code == "UNKNOWN_NODE_TYPE" && b.NodeId == "missing");
        Assert.Contains(result.BlockingReasons, b => b.Code == "UNSUPPORTED_SELECTOR" && b.NodeId == "gs");
        Assert.Contains(result.BlockingReasons, b => b.Code == "AMBIGUOUS_PARAMETER_MIGRATION" && b.NodeId == "rx");
        Assert.Contains(result.BlockingReasons, b => b.Code == "NEWER_NODE_SCHEMA_VERSION" && b.NodeId == "future");
        Assert.Contains(result.BlockingReasons, b => b.Code == "AMBIGUOUS_PARAMETER_MIGRATION" && b.NodeId == "badCrop");
        Assert.All(result.BlockingReasons, b =>
        {
            Assert.False(string.IsNullOrWhiteSpace(b.Message));
            Assert.False(string.IsNullOrWhiteSpace(b.Remediation));
        });
    }

    [Fact]
    public void ContractMigrator_BlocksIncompatiblePortWiringAndDoubleTransform()
    {
        var wf = new WorkflowDefinition(
            "wire-block",
            "Wire Block",
            [
                Node("roi", "roi.transform", "{}"),
                Node("circle", "measure.caliperCircle", "{}"),
                Node("apply", "jlvision.worldPlane", """{"operator":"applyMap"}""")
            ],
            [
                new("e1", "roi", "roi", "circle", "circle"),
                new("e2", "roi", "transform", "circle", "transform"),
                new("e3", "roi", "transform", "apply", "mapRows")
            ]);

        var result = NodeContractMigrator.Migrate("wire-block", wf);
        Assert.True(result.Blocked);
        Assert.Equal(2, result.BlockingReasons.Count(b => b.Code == "INCOMPATIBLE_PORT_WIRING"));
    }

    private static NodeDefinition Node(string id, string type, string parametersJson, int? schemaVersion = null) =>
        new(id, type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson))
        {
            SchemaVersion = schemaVersion
        };
}
