using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 节点参数契约一致性（P0，2026-12-22）：
/// <list type="number">
/// <item>目录 schema 的默认值/类型/范围自洽（默认值唯一来源是目录）；</item>
/// <item>执行器读取的参数全部能在目录中声明（静态扫描，与 scripts/audit/catalog_contracts.py 同口径）；</item>
/// <item>统一解析器对未声明参数、缺失默认值、单位不明确给出明确错误；</item>
/// <item>新增目录参数通过 schemaVersion + 迁移回填保持历史工作流语义；</item>
/// <item>已发布商业配方迁移后仍能通过校验与编译。</item>
/// </list>
/// </summary>
public sealed class NodeContractConsistencyTests
{
    private static NodeDefinition Node(string id, string type, string? parametersJson = null)
        => new(id, type, id, null, parametersJson is null
            ? null
            : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson));

    private static NodeParameterReader Reader(string type, string? parametersJson = null)
        => NodeParameterResolver.For(type, Node(type, type, parametersJson));

    [Fact]
    public void CatalogSchema_DefaultsMatchDeclaredTypeRangeAndOptions()
    {
        foreach (var item in BuiltInNodeCatalog.Items)
        {
            var schema = NodeParameterSchema.FromCatalog(item);
            Assert.Equal(item.Type, schema.NodeType);

            foreach (var parameter in item.Parameters)
            {
                Assert.True(schema.Declares(parameter.Name), $"{item.Type}.{parameter.Name} must be resolvable through the schema.");
                if (parameter.Min is { } min && parameter.Max is { } max)
                    Assert.True(min <= max, $"{item.Type}.{parameter.Name}: min {min} > max {max}.");
                if (parameter.DefaultValue is null) continue;

                switch (parameter.Type)
                {
                    case "number":
                    {
                        var defaultText = NodeParameterValue.FormatInvariant(parameter.DefaultValue);
                        Assert.True(double.TryParse(defaultText, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var number),
                            $"{item.Type}.{parameter.Name}: number default '{defaultText}' is not numeric.");
                        Assert.True(double.IsFinite(number), $"{item.Type}.{parameter.Name}: default must be finite.");
                        if (parameter.Integer)
                            Assert.True(number == Math.Truncate(number), $"{item.Type}.{parameter.Name}: integer parameter has fractional default {number}.");
                        if (parameter.Min is { } minBound)
                            Assert.True(number >= minBound, $"{item.Type}.{parameter.Name}: default {number} below min {minBound}.");
                        if (parameter.Max is { } maxBound)
                            Assert.True(number <= maxBound, $"{item.Type}.{parameter.Name}: default {number} above max {maxBound}.");
                        break;
                    }
                    case "boolean":
                        Assert.True(parameter.DefaultValue is bool || bool.TryParse(NodeParameterValue.FormatInvariant(parameter.DefaultValue), out _),
                            $"{item.Type}.{parameter.Name}: boolean default must be a boolean.");
                        break;
                    case "select":
                    {
                        var defaultText = NodeParameterValue.FormatInvariant(parameter.DefaultValue);
                        if (parameter.Options is { Count: > 0 } options)
                            Assert.True(options.Any(option => string.Equals(option.Value, defaultText, StringComparison.OrdinalIgnoreCase)),
                                $"{item.Type}.{parameter.Name}: select default '{defaultText}' is not one of the declared options.");
                        break;
                    }
                    case "text":
                    case "textarea":
                    case "string":
                        Assert.True(parameter.DefaultValue is string || parameter.DefaultValue is JsonElement { ValueKind: JsonValueKind.String },
                            $"{item.Type}.{parameter.Name}: text default must be a string.");
                        break;
                }
            }
        }
    }

    [Fact]
    public void CatalogDefaults_AreResolvedFromSchemaOnly()
    {
        var empty = Node("n", "test");
        var withDefault = 0;
        foreach (var item in BuiltInNodeCatalog.Items)
        {
            var schema = NodeParameterSchema.FromCatalog(item);
            foreach (var parameter in item.Parameters.Where(parameter => parameter.DefaultValue is not null))
            {
                withDefault++;
                var expected = NodeParameterValue.FormatInvariant(parameter.DefaultValue);
                Assert.Equal(expected, schema.DefaultText(parameter.Name));
                Assert.Equal(expected, schema.ResolveText(empty, parameter.Name));
            }
        }
        Assert.True(withDefault > 1000, $"Expected the catalog to declare defaults for most parameters, saw {withDefault}.");
    }

    [Fact]
    public void Executors_ReadOnlyDeclaredParameters()
    {
        var root = FindRepositoryRoot();
        var nodesDirectory = Path.Combine(root, "backend", "src", "VisionStudio.Engine", "Nodes");
        var catalogByType = BuiltInNodeCatalog.Items.ToDictionary(item => item.Type, StringComparer.OrdinalIgnoreCase);
        var typePattern = new Regex("public string Type\\s*=>\\s*\"([a-z][\\w.]+)\";");
        var constPattern = new Regex("const string (\\w+)\\s*=\\s*\"([a-z][\\w.]+)\";");
        var readPattern = new Regex("node\\.Get\\w+\\(\\s*\"([^\"]+)\"");
        var classSplit = new Regex(@"(?:^|\n)(?=(?:public|internal)\s+(?:sealed\s+|static\s+|abstract\s+)*class\s)");
        var violations = new List<string>();
        var scannedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in Directory.GetFiles(nodesDirectory, "*.cs").OrderBy(path => path, StringComparer.Ordinal))
        {
            var source = File.ReadAllText(path);
            foreach (var block in classSplit.Split(source))
            {
                var typeMatch = typePattern.Match(block);
                string? nodeType = typeMatch.Success ? typeMatch.Groups[1].Value : null;
                if (nodeType is null)
                {
                    var consts = constPattern.Matches(block).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
                    var constRef = Regex.Match(block, @"public string Type\s*=>\s*(\w+);");
                    if (constRef.Success && consts.TryGetValue(constRef.Groups[1].Value, out var constValue)) nodeType = constValue;
                }
                if (nodeType is null || !catalogByType.TryGetValue(nodeType, out var item)) continue;
                scannedTypes.Add(nodeType);

                var declared = item.Parameters.Select(parameter => parameter.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var undeclared = readPattern.Matches(block)
                    .Select(match => match.Groups[1].Value)
                    .Where(name => !declared.Contains(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (undeclared.Length > 0)
                    violations.Add($"{Path.GetFileName(path)}: {nodeType} reads undeclared parameter(s): {string.Join(", ", undeclared)}");
            }
        }

        Assert.Empty(violations);
        // 扫描器必须真的覆盖到节点实现（否则测试会假绿）。
        Assert.True(scannedTypes.Count > 100, $"Expected the executor scan to cover the built-in node implementations, got {scannedTypes.Count}.");
    }

    [Fact]
    public void ImageGen_DeclaresExecutorReadParameters_WithLegacyDefaults()
    {
        var schema = NodeParameterResolver.SchemaFor("jlvision.imageGen");
        Assert.Equal("auto", schema.DefaultText("outputBitDepth"));
        Assert.Equal("auto", schema.DefaultText("outputColorSpace"));
        Assert.Equal("64000000", schema.DefaultText("pixelBudget"));

        var reader = Reader("jlvision.imageGen");
        Assert.Equal("auto", reader.String("outputBitDepth"));
        Assert.Equal("auto", reader.String("outputColorSpace"));
        Assert.Equal(64_000_000, reader.Int("pixelBudget"));

        var explicitReader = Reader("jlvision.imageGen", """{"outputBitDepth":"16","outputColorSpace":"srgb","pixelBudget":123456}""");
        Assert.Equal("16", explicitReader.String("outputBitDepth"));
        Assert.Equal("srgb", explicitReader.String("outputColorSpace"));
        Assert.Equal(123456, explicitReader.Int("pixelBudget"));
        Assert.Contains(BuiltInNodeCatalog.Require("jlvision.imageGen").Parameters.Single(p => p.Name == "outputColorSpace").Options!,
            option => option.Value == "srgb");
    }

    [Fact]
    public void CoordinatePoint_UsesSchemaDefaults_AndNeverInventsAnExplicitUnitOrFrame()
    {
        var reader = Reader("coordinate.point");
        Assert.Equal("mm", reader.String("unit"));
        Assert.Equal("Workpiece", reader.String("frame"));
        // 像素来源需要区分"用户显式设置了 frame/unit"与"缺省走目录默认值"：显式读取必须返回 null。
        Assert.Null(reader.ExplicitString("unit"));
        Assert.Null(reader.ExplicitString("frame"));
        Assert.False(reader.HasExplicit("unit"));
        // 索引参数缺省值来自目录 schema（detectionIndex/contourIndex/regionIndex 默认均为 0，regionIndex 可显式设 -1 合并全部连通域）。
        Assert.Equal(0, reader.Double("detectionIndex"));
        Assert.Equal(0, reader.Double("regionIndex"));
        Assert.Equal(-1, Reader("coordinate.point", """{"regionIndex":-1}""").Double("regionIndex"));
    }

    [Fact]
    public async Task CoordinatePoint_AmbiguousUnit_ThrowsExplicitlyInsteadOfSilentDefaulting()
    {
        var reader = Reader("coordinate.point", """{"unit":""}""");
        var error = Assert.Throws<NodeParameterContractException>(() => reader.Unit());
        Assert.Equal("unitUnspecified", error.Code);
        Assert.Equal("coordinate.point", error.NodeType);
        Assert.Contains("never inferred or converted silently", error.Message, StringComparison.Ordinal);

        // 显式 cm 原样保留：不做任何静默换算。
        Assert.Equal("cm", Reader("coordinate.point", """{"unit":"cm"}""").String("unit"));

        // 显式空 unit 参与 manual 解析时，CoordinatePointNode 拒绝而不是当作 mm。
        var node = Node("point", "coordinate.point", """{"x":10,"y":20,"valid":true,"unit":""}""");
        var executeError = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new CoordinatePointNode().ExecuteAsync(new NodeExecutionContext(new Dictionary<string, VisionValue>()), node, CancellationToken.None));
        Assert.Contains("unit", executeError.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Resolver_ReportsUndeclaredParameter_AndMissingDefaultExplicitly()
    {
        var schema = new NodeParameterSchema("test.node",
        [
            new ParameterDescriptor("poseSource", "Pose Source", "select", Options: [new("Manual", "Manual")])
        ]);
        var reader = new NodeParameterReader(schema, Node("n", "test.node"));

        var undeclared = Assert.Throws<NodeParameterContractException>(() => reader.String("ghost"));
        Assert.Equal("undeclaredParameter", undeclared.Code);
        Assert.Contains("test.node", undeclared.Message, StringComparison.Ordinal);
        Assert.Contains("ghost", undeclared.Message, StringComparison.Ordinal);
        Assert.Contains("not declared", undeclared.Message, StringComparison.Ordinal);

        var missing = Assert.Throws<NodeParameterContractException>(() => reader.String("poseSource"));
        Assert.Equal("missingParameter", missing.Code);
        Assert.Contains("no default", missing.Message, StringComparison.Ordinal);
        Assert.Contains("set it explicitly", missing.Message, StringComparison.Ordinal);

        // 真实目录里的同类参数：robot.guidance2d.poseSource 故意没有默认值，必须明确报缺失。
        var guidance = Reader("robot.guidance2d");
        var guidanceMissing = Assert.Throws<NodeParameterContractException>(() => guidance.String("poseSource"));
        Assert.Equal("missingParameter", guidanceMissing.Code);
        Assert.Equal("robot.guidance2d", guidanceMissing.NodeType);
    }

    [Fact]
    public void Validator_FlagsMissingRequiredParameter_AndUndeclaredParameterAsAdvisory()
    {
        var guidance = BuiltInNodeCatalog.Require("robot.guidance2d");
        var missingIssues = NodeParameterValidator.Validate(Node("g", "robot.guidance2d"), guidance);
        Assert.Contains(missingIssues, issue =>
            issue.IsError && issue.Code == "missingParameter" && issue.Parameter == "poseSource" &&
            issue.Message.Contains("no schema default", StringComparison.Ordinal));

        // 显式补齐 poseSource 后，缺失错误消失（其他参数均有目录默认值）。
        var supplied = Node("g", "robot.guidance2d", """{"poseSource":"Manual","guidanceMode":"Manual","expectedFrame":"Workpiece"}""");
        var suppliedErrors = NodeParameterValidator.Errors(supplied, guidance);
        Assert.DoesNotContain(suppliedErrors, issue => issue.Parameter == "poseSource");

        // 未声明键：非阻断诊断，不会悄悄放行也不阻断历史工作流。
        var threshold = BuiltInNodeCatalog.Require("image.threshold");
        var withUnknown = Node("t", "image.threshold", """{"bogusRetiredKey":1}""");
        var issues = NodeParameterValidator.Validate(withUnknown, threshold);
        Assert.Contains(issues, issue => issue.Code == "undeclaredParameter" && !issue.IsError && issue.Parameter == "bogusRetiredKey");
        Assert.Empty(NodeParameterValidator.Errors(withUnknown, threshold));
    }

    [Fact]
    public async Task ImageGen_SchemaBump_BackfillsLegacyDefaults_AndPreservesExecutionSemantics()
    {
        const string legacyParams = """{"operator":"genImageGrayRamp","size":32,"size2":24,"seed":7,"sampleIndex":0}""";
        var workflow = new WorkflowDefinition(
            "legacy-imagegen",
            "Legacy ImageGen",
            [Node("gen", "jlvision.imageGen", legacyParams) with { SchemaVersion = 2 }],
            []);

        var result = NodeContractMigrator.Migrate("legacy-imagegen", workflow);
        Assert.True(result.Compatible);
        Assert.False(result.Blocked);
        Assert.True(result.NeedsMigration);
        Assert.Empty(result.BlockingReasons);

        var snapshot = Assert.Single(result.NodeSnapshots);
        Assert.Equal("jlvision.imageGen.v2-to-v3", snapshot.MigrationRuleId);
        Assert.Equal(2, snapshot.BeforeSchemaVersion);
        Assert.Equal(3, snapshot.AfterSchemaVersion);
        Assert.Equal(64_000_000, snapshot.AfterParameters["pixelBudget"].GetInt32());
        Assert.Equal("auto", snapshot.AfterParameters["outputBitDepth"].GetString());
        Assert.Equal("auto", snapshot.AfterParameters["outputColorSpace"].GetString());
        Assert.Equal(7, snapshot.AfterParameters["seed"].GetInt32());
        Assert.Equal(32, snapshot.AfterParameters["size"].GetInt32());
        Assert.Contains(snapshot.ParameterChanges, change => change.Parameter == "pixelBudget" && change.ChangeKind == "added");

        // 迁移幂等：第二次不再需要迁移/回填。
        var second = NodeContractMigrator.Migrate("legacy-imagegen", result.MigratedWorkflow);
        Assert.True(second.Compatible);
        Assert.False(second.NeedsMigration);
        Assert.Empty(second.NodeSnapshots);

        // 迁移前后的执行语义一致：同一张图、同一份 generationParamsJson。
        var legacyNode = Node("gen", "jlvision.imageGen", legacyParams);
        var migratedNode = result.MigratedWorkflow.Nodes.Single();
        var legacyRun = await new JLVisionImageGenNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>()), legacyNode, CancellationToken.None);
        var migratedRun = await new JLVisionImageGenNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>()), migratedNode, CancellationToken.None);
        using var legacyImage = legacyRun.Outputs["image"].Require<VisionImage>("image");
        using var legacyOverlay = legacyRun.Outputs["overlay"].Require<VisionImage>("overlay");
        using var migratedImage = migratedRun.Outputs["image"].Require<VisionImage>("image");
        using var migratedOverlay = migratedRun.Outputs["overlay"].Require<VisionImage>("overlay");
        Assert.Equal(legacyImage.Width, migratedImage.Width);
        Assert.Equal(legacyImage.Height, migratedImage.Height);
        Assert.Equal("gray", legacyImage.Metadata["colorSpace"]);
        Assert.Equal(legacyImage.Metadata["colorSpace"], migratedImage.Metadata["colorSpace"]);
        Assert.Equal(
            legacyRun.Outputs["generationParamsJson"].Require<string>("generationParamsJson"),
            migratedRun.Outputs["generationParamsJson"].Require<string>("generationParamsJson"));
        using var diff = new OpenCvSharp.Mat();
        OpenCvSharp.Cv2.Absdiff(legacyImage.Mat, migratedImage.Mat, diff);
        Assert.Equal(0.0, OpenCvSharp.Cv2.Sum(diff).Val0);
    }

    [Fact]
    public void PublishedCommercialRecipes_MigrateValidateAndCompileAfterSchemaChanges()
    {
        var samplesDirectory = Path.Combine(AppContext.BaseDirectory, "samples");
        var commercialDirectory = Path.Combine(samplesDirectory, "commercial");
        Assert.True(Directory.Exists(commercialDirectory), "samples/commercial was not copied to the test output.");

        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() }
        };
        var workflowFiles = Directory.GetFiles(commercialDirectory, "*-workflow.json", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Assert.NotEmpty(workflowFiles);

        using var registry = new VisionNodeRegistry();
        foreach (var catalog in BuiltInNodeCatalog.Items)
            registry.Register(catalog, new CompilationOnlyExecutor(catalog.Type), "recipe-regression");
        var compiler = new VisionWorkflowCompiler(registry);

        foreach (var path in workflowFiles)
        {
            var workflow = JsonSerializer.Deserialize<WorkflowDefinition>(File.ReadAllText(path), options);
            Assert.NotNull(workflow);
            var recipeId = Path.GetFileName(path);

            var migration = NodeContractMigrator.Migrate(recipeId, workflow!);
            Assert.True(migration.Compatible, $"{recipeId} migration is not compatible: {string.Join("; ", migration.BlockingReasons.Select(reason => reason.Message))}");
            Assert.False(migration.Blocked);

            var migrated = migration.MigratedWorkflow;
            foreach (var node in migrated.Nodes)
            {
                var item = BuiltInNodeCatalog.Require(node.Type);
                var connected = migrated.Edges
                    .Where(edge => edge.TargetNodeId.Equals(node.Id, StringComparison.OrdinalIgnoreCase))
                    .Select(edge => edge.TargetPort)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var issues = NodeParameterValidator.Validate(node, item, connected);
                Assert.DoesNotContain(issues, issue => issue.IsError);
                Assert.DoesNotContain(issues, issue => issue.Code == "undeclaredParameter");
            }

            var compiled = compiler.Compile(migrated);
            Assert.NotEmpty(compiled.DslJson);
            Assert.NotEmpty(compiled.OrderedNodeIds);
        }
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "backend", "src", "VisionStudio.Engine", "Nodes")))
                return directory.FullName;
            directory = directory.Parent;
        }
        throw new InvalidOperationException($"Could not locate repository root from '{AppContext.BaseDirectory}'.");
    }

    private sealed class CompilationOnlyExecutor(string type) : IVisionNodeExecutor
    {
        public string Type { get; } = type;

        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
            => throw new NotSupportedException("Compilation-only executor.");
    }
}
