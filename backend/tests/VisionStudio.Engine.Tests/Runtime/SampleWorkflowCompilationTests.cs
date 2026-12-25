using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;
using VisionStudio.Plugin.Sample;

namespace VisionStudio.Engine.Tests;

public sealed class SampleWorkflowCompilationTests
{
    private static readonly JsonSerializerOptions WorkflowJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public void EveryBundledWorkflowSample_CompilesAgainstCurrentCatalog()
    {
        var registry = CreateFormalRegistry(type => new NoopExecutor(type));
        var compiler = new VisionWorkflowCompiler(registry);
        var workflowFiles = GetFormalSampleWorkflowFiles();

        foreach (var path in workflowFiles)
        {
            var workflow = JsonSerializer.Deserialize<WorkflowDefinition>(File.ReadAllText(path), WorkflowJsonOptions);
            Assert.NotNull(workflow);
            var compiled = compiler.Compile(workflow!);
            Assert.NotEmpty(compiled.DslJson);
            Assert.NotEmpty(compiled.OrderedNodeIds);
        }
    }

    [Fact]
    public async Task EveryBundledWorkflowSample_PassesFullValidationAndSimulatedExecutionAsync()
    {
        await using var provider = BuildSimulationProvider();
        var registry = provider.GetRequiredService<VisionNodeRegistry>();
        var compiler = provider.GetRequiredService<VisionWorkflowCompiler>();
        var runner = provider.GetRequiredService<WorkflowCoreVisionRunner>();

        var workflowFiles = GetFormalSampleWorkflowFiles();
        foreach (var path in workflowFiles)
        {
            var fileName = Path.GetFileName(path);

            // 1. 加载 (Load)
            var json = await File.ReadAllTextAsync(path);
            var workflow = JsonSerializer.Deserialize<WorkflowDefinition>(json, WorkflowJsonOptions);
            Assert.NotNull(workflow);
            Assert.False(string.IsNullOrWhiteSpace(workflow!.Id), $"{fileName}: workflow.Id must not be empty.");
            Assert.NotEmpty(workflow.Nodes);

            // 2. 节点解析 & 3. 参数校验 & 4. 端口校验
            var normalized = NodeTypeMigration.Normalize(workflow!);
            var byId = normalized.Nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
            foreach (var node in normalized.Nodes)
            {
                var registration = registry.Require(node.Type);
                var connectedInputs = normalized.Edges
                    .Where(e => !WorkflowGraph.IsControlEdge(e, byId, registry)
                        && e.TargetNodeId.Equals(node.Id, StringComparison.OrdinalIgnoreCase))
                    .Select(e => e.TargetPort)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var paramIssues = NodeParameterValidator.Validate(node, registration.Catalog, connectedInputs)
                    .Where(issue => issue.IsError)
                    .ToArray();
                Assert.True(paramIssues.Length == 0,
                    $"{fileName}: node '{node.Id}' ({node.Type}) parameter validation failed: {string.Join("; ", paramIssues.Select(i => i.Message))}");

                // 5. 模块递归校验 (formal samples must not contain unresolved module.call references)
                Assert.False(
                    node.Type.Equals("module.call", StringComparison.OrdinalIgnoreCase),
                    $"{fileName}: formal bundled sample contains unresolved module.call '{node.Id}'.");

                // 6. 平台能力校验
                var backend = NodeBackendResolver.ResolveBackend(node.Type);
                Assert.False(string.IsNullOrWhiteSpace(backend), $"{fileName}: node '{node.Id}' has empty backend.");
                if (OperatingSystem.IsLinux())
                {
                    var hasVariance = NodeContractRegistry.Declarations.TryGetValue(node.Type, out var contract)
                        && contract.PlatformVariance is not null;
                    Assert.False(
                        backend.Equals("jlvision", StringComparison.OrdinalIgnoreCase) && !hasVariance,
                        $"{fileName}: node '{node.Id}' ({node.Type}) uses Windows-only JLVision backend without platform variance/fallback declaration.");
                }
            }

            var compiled = compiler.Compile(workflow);
            Assert.NotEmpty(compiled.DslJson);
            Assert.NotEmpty(compiled.OrderedNodeIds);

            // 7. 保存 (Save) & 8. 重新加载 (Reload)
            var savedJson = JsonSerializer.Serialize(workflow, WorkflowJsonOptions);
            var reloaded = JsonSerializer.Deserialize<WorkflowDefinition>(savedJson, WorkflowJsonOptions);
            Assert.NotNull(reloaded);
            var recompiled = compiler.Compile(reloaded!);
            Assert.Equal(compiled.OrderedNodeIds, recompiled.OrderedNodeIds);

            // 9. 模拟执行 (Simulated execution)
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var runResult = await runner.RunAsync(NodeTypeMigration.Normalize(reloaded!), cancellationToken: cts.Token);
            Assert.True(runResult.Success,
                $"{fileName}: simulated execution failed: {runResult.Error} | Nodes: {string.Join("; ", runResult.NodeReports.Select(r => $"{r.NodeId}={r.Success}({r.Error})"))}");
        }
    }

    private static string[] GetFormalSampleWorkflowFiles()
    {
        var sampleDir = Path.Combine(AppContext.BaseDirectory, "samples");
        var commercialDir = Path.Combine(sampleDir, "commercial");
        Assert.True(Directory.Exists(commercialDir), "samples/commercial was not copied to the test output.");
        var workflowFiles = Directory.GetFiles(sampleDir, "*-workflow.json", SearchOption.TopDirectoryOnly)
            .Concat(Directory.GetFiles(commercialDir, "*-workflow.json", SearchOption.AllDirectories))
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Assert.NotEmpty(workflowFiles);
        return workflowFiles;
    }

    private static VisionNodeRegistry CreateFormalRegistry(Func<string, IVisionNodeExecutor> executorFactory)
    {
        var registry = new VisionNodeRegistry();
        foreach (var catalog in BuiltInNodeCatalog.Items)
            registry.Register(catalog, executorFactory(catalog.Type), "test-catalog");
        foreach (var pluginNode in new SampleMathPlugin().CreateNodes())
            registry.Register(pluginNode.Catalog, pluginNode, "sample.math");
        return registry;
    }

    private static ServiceProvider BuildSimulationProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow();
        services.AddWorkflowDSL();

        var registry = new VisionNodeRegistry();
        var controlExecutors = new IVisionNodeExecutor[]
        {
            new IfConditionNode(),
            new SwitchNode(),
            new ParallelMarkerNode(),
            new JoinNode(),
            new ResultDispositionNode(),
            new WhileLoopNode(),
            new RepeatLoopNode(),
            new BreakLoopNode(),
            new DetectionForEachNode(),
            new LoopEndNode()
        }.ToDictionary(x => x.Type, StringComparer.OrdinalIgnoreCase);

        foreach (var catalog in BuiltInNodeCatalog.Items)
        {
            var executor = controlExecutors.TryGetValue(catalog.Type, out var control)
                ? control
                : new SimulatedSampleExecutor(catalog);
            registry.Register(catalog, executor, "test-catalog");
        }
        foreach (var pluginNode in new SampleMathPlugin().CreateNodes())
            registry.Register(pluginNode.Catalog, new SimulatedSampleExecutor(pluginNode.Catalog), "sample.math");

        services.AddSingleton(registry);
        services.AddSingleton<VisionNodeDispatcher>();
        services.AddSingleton<VisionNodeRuntime>();
        services.AddSingleton<VisionPipelineExecutor>();
        services.AddSingleton<VisionWorkflowCompiler>();
        services.AddTransient<VisionNodeStep>();
        services.AddTransient<VisionPipelineStep>();
        services.AddTransient<VisionLoopStep>();
        services.AddTransient<VisionForEachCompletionStep>();
        services.AddSingleton<WorkflowPlanCache>();
        services.AddTransient<WorkflowCoreVisionRunner>();
        return services.BuildServiceProvider();
    }

    private sealed class NoopExecutor(string type) : IVisionNodeExecutor
    {
        public string Type { get; } = type;
        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
            => throw new NotSupportedException("Compilation-only executor.");
    }

    private sealed class SimulatedSampleExecutor(NodeCatalogItem catalog) : IVisionNodeExecutor
    {
        public string Type => catalog.Type;

        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
        {
            var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase);
            foreach (var port in catalog.Outputs)
            {
                if (port.DataType == VisionDataType.Control) continue;
                outputs[port.Name] = CreateDefaultValue(port.DataType, port.Name);
            }

            return ValueTask.FromResult(new NodeExecutorResult(
                outputs,
                new Dictionary<string, object?> { ["simulated"] = true }));
        }

        private static VisionValue CreateDefaultValue(VisionDataType dataType, string portName) => dataType switch
        {
            VisionDataType.Image => VisionValue.Image(VisionImage.Own(new Mat(32, 32, MatType.CV_8UC1, Scalar.All(128)))),
            VisionDataType.Boolean => VisionValue.Boolean(
                !portName.Equals("continue", StringComparison.OrdinalIgnoreCase)
                && !portName.Equals("cancelled", StringComparison.OrdinalIgnoreCase)
                && !portName.Equals("timedOut", StringComparison.OrdinalIgnoreCase)
                && !portName.Equals("error", StringComparison.OrdinalIgnoreCase)
                && !portName.Equals("hasError", StringComparison.OrdinalIgnoreCase)
                && !portName.Equals("isError", StringComparison.OrdinalIgnoreCase)),
            VisionDataType.Integer => VisionValue.Integer(1),
            VisionDataType.Double => VisionValue.Double(1.0),
            VisionDataType.String => VisionValue.String("simulated"),
            VisionDataType.Point2D => VisionValue.Point(new VisionPoint2D(0, 0)),
            VisionDataType.Line2D => VisionValue.Line(new VisionLine2D(new VisionPoint2D(0, 0), new VisionPoint2D(10, 0))),
            VisionDataType.Pose2D => VisionValue.Pose(new VisionPose2D(0, 0, 0)),
            VisionDataType.Rectangle2D => VisionValue.Rectangle(new VisionRectangle2D(0, 0, 10, 10, 0)),
            VisionDataType.Circle => VisionValue.Circle(new VisionCircle(0, 0, 5)),
            VisionDataType.Transform2D => VisionValue.Transform(new VisionTransform2D("world", "world", "mm", 1, 0, 0, 0, 1, 0, 0, 0, 1)),
            VisionDataType.Transform3D => VisionValue.Transform3D(new VisionTransform3D("world", "world", "mm", [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1])),
            VisionDataType.CoordinatePoint3D => VisionValue.CoordinatePoint3D(new VisionCoordinatePoint3D(0, 0, 0, "world", "mm")),
            VisionDataType.FrameTree2D => VisionValue.FrameTree(new VisionFrameTree2D([
                new VisionTransform2D("world", "camera", "mm", 1, 0, 0, 0, 1, 0, 0, 0, 1)
            ])),
            VisionDataType.CoordinatePoint2D => VisionValue.CoordinatePoint(new VisionCoordinatePoint2D(0, 0, "world", "mm")),
            VisionDataType.CoordinateLine2D => VisionValue.CoordinateLine(new VisionCoordinateLine2D(new VisionCoordinatePoint2D(0, 0, "world", "mm"), new VisionCoordinatePoint2D(10, 0, "world", "mm"))),
            VisionDataType.CoordinatePose2D => VisionValue.CoordinatePose(new VisionCoordinatePose2D(0, 0, 0, "world", "mm")),
            VisionDataType.CoordinatePose3D => VisionValue.CoordinatePose3D(new VisionCoordinatePose3D(0, 0, 0, 0, 0, 0, 1, "world", "mm")),
            VisionDataType.CoordinateLine3D => VisionValue.CoordinateLine3D(new VisionCoordinateLine3D(new VisionCoordinatePoint3D(0, 0, 0, "world", "mm"), new VisionCoordinatePoint3D(10, 0, 0, "world", "mm"))),
            VisionDataType.RobotTarget2D => VisionValue.RobotTarget(new VisionRobotTarget2D(0, 0, 0, "world", "mm", "sim-robot", "tool0")),
            VisionDataType.DeviceTagValue => VisionValue.DeviceTag(new VisionDeviceTagValue("sim", "tag", "string", "1", "Good", DateTimeOffset.UtcNow)),
            VisionDataType.Measurement => VisionValue.Measurement(new VisionMeasurement(1.0, "px", "sim")),
            VisionDataType.MetrologyResults => VisionValue.MetrologyResults([]),
            VisionDataType.DetectionList => VisionValue.Detections([]),
            VisionDataType.NumberList => VisionValue.NumberList([1.0]),
            VisionDataType.PointList => VisionValue.PointList([new VisionPoint2D(0, 0)]),
            VisionDataType.StringList => VisionValue.StringList(["simulated"]),
            VisionDataType.Table => VisionValue.Table(new VisionTable(["col"], [["val"]])),
            VisionDataType.Json => VisionValue.Json(new VisionJson("{}")),
            VisionDataType.Roi => VisionValue.Roi(new VisionRoi(VisionRoiType.Rectangle, 0, 0, 10, 10)),
            VisionDataType.Region => VisionValue.Region(new VisionRegion(32, 32, [])),
            VisionDataType.DomainImage => VisionValue.DomainImage(new VisionDomainImage(
                VisionImage.Own(new Mat(32, 32, MatType.CV_8UC1, Scalar.All(128))),
                new VisionRegion(32, 32, []))),
            VisionDataType.FrameSet => VisionValue.FrameSet(new VisionFrameSet(
                "sim-group", "utc", 0, true,
                new Dictionary<string, IVisionImage>(),
                new Dictionary<string, VisionFrameSetFrameInfo>())),
            VisionDataType.PlaneMap => VisionValue.PlaneMap(new VisionPlaneMap(
                VisionImage.Own(new Mat(32, 32, MatType.CV_32FC1, Scalar.All(0))),
                VisionImage.Own(new Mat(32, 32, MatType.CV_32FC1, Scalar.All(0))),
                "sim")),
            VisionDataType.Contour => VisionValue.Contours([]),
            VisionDataType.ContourProperties => VisionValue.ContourProperties([]),
            _ => VisionValue.String("simulated")
        };
    }
}
