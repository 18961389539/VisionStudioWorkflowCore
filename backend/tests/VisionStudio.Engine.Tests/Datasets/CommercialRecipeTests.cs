using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 商业化工序示例必须能编译、能跑，并且合格件 / 错误件的判定和测量与 recipe.json 一致。
/// 图像是生成器画出的合成件，几何和窗口写在同一份规格里。
/// </summary>
public sealed class CommercialRecipeTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task EveryCommercialRecipe_MatchesDeclaredResultsWithinBudget()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "samples", "commercial");
        var catalog = JsonSerializer.Deserialize<CommercialCatalog>(
            File.ReadAllText(Path.Combine(root, "catalog.json")), Json);
        Assert.NotNull(catalog);
        Assert.Equal(10, catalog.Recipes.Count);
        Assert.Equal(catalog.Recipes.Count, catalog.Recipes.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count());

        await using var provider = CreateProvider(root);
        var runner = provider.GetRequiredService<WorkflowCoreVisionRunner>();
        var failures = new List<string>();
        var timings = new List<string>();

        foreach (var entry in catalog.Recipes)
        {
            var dir = Path.Combine(root, entry.Directory);
            var recipe = JsonSerializer.Deserialize<CommercialRecipe>(
                File.ReadAllText(Path.Combine(dir, "recipe.json")), Json);
            Assert.NotNull(recipe);
            Assert.Equal(entry.Id, recipe.Id);
            Assert.False(string.IsNullOrWhiteSpace(recipe.Title));
            Assert.False(string.IsNullOrWhiteSpace(recipe.Summary));
            Assert.Contains("flowchart", recipe.Graph, StringComparison.OrdinalIgnoreCase);
            Assert.True(recipe.Parameters.Count >= 3, recipe.Id);
            Assert.True(recipe.Deployment.Count >= 4, recipe.Id);
            Assert.True(recipe.Runtime.BudgetMs > 0, recipe.Id);
            Assert.True(recipe.Runtime.ReferenceMs > 0, recipe.Id);
            Assert.True(recipe.Runtime.ReferenceMs <= recipe.Runtime.BudgetMs, recipe.Id);
            Assert.Contains(recipe.Runs, run => run.Disposition == "OK");
            Assert.Contains(recipe.Runs, run => run.Disposition == "NG");

            var workflowPath = Path.Combine(dir, recipe.Workflow);
            var workflow = JsonSerializer.Deserialize<WorkflowDefinition>(File.ReadAllText(workflowPath), Json);
            Assert.NotNull(workflow);
            var nodeIds = workflow.Nodes.Select(node => node.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var parameter in recipe.Parameters)
            {
                Assert.Contains(parameter.NodeId, nodeIds);
                var node = workflow.Nodes.Single(item => item.Id.Equals(parameter.NodeId, StringComparison.OrdinalIgnoreCase));
                foreach (var name in parameter.Name.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    Assert.True(node.Parameters?.ContainsKey(name) == true, $"{recipe.Id}.{parameter.NodeId}.{name}");
            }

            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var run in recipe.Runs)
            {
                Assert.False(string.IsNullOrWhiteSpace(run.Symptom), $"{recipe.Id}/{run.Name}");
                Assert.NotEmpty(run.Assertions);
                foreach (var (nodeId, relative) in run.Images)
                {
                    Assert.Contains(nodeId, nodeIds);
                    var imagePath = Path.GetFullPath(Path.Combine(dir, relative.Replace('/', Path.DirectorySeparatorChar)));
                    Assert.True(File.Exists(imagePath), imagePath);
                    referenced.Add(imagePath);
                }
            }

            foreach (var image in Directory.GetFiles(Path.Combine(dir, "images"), "*.png"))
                Assert.Contains(Path.GetFullPath(image), referenced);

            var warmup = await RunOnceAsync(runner, dir, workflow, recipe.Runs[0]);
            var timed = await RunOnceAsync(runner, dir, workflow, recipe.Runs[0]);
            timings.Add($"{recipe.Id} warmup={warmup.TotalDurationMs:0.0} steady={timed.TotalDurationMs:0.0} budget={recipe.Runtime.BudgetMs} reference={recipe.Runtime.ReferenceMs}");
            if (warmup.Success)
                Record(failures, recipe, recipe.Runs[0], warmup, checkBudget: false);
            Record(failures, recipe, recipe.Runs[0], timed, checkBudget: true);
            foreach (var run in recipe.Runs.Skip(1))
                Record(failures, recipe, run, await RunOnceAsync(runner, dir, workflow, run), checkBudget: true);
        }

        var timingText = string.Join(Environment.NewLine, timings);
        Console.WriteLine(timingText);
        File.WriteAllText(Path.Combine(root, "timings.txt"), timingText);
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures) + Environment.NewLine + timingText);
    }

    private static void Record(
        List<string> failures,
        CommercialRecipe recipe,
        CommercialRun run,
        WorkflowRunResult result,
        bool checkBudget)
    {
        if (!result.Success)
        {
            failures.Add($"{recipe.Id}/{run.Name} 没有跑完: {result.Error}");
            return;
        }
        if (checkBudget && result.TotalDurationMs > recipe.Runtime.BudgetMs)
            failures.Add($"{recipe.Id}/{run.Name} 耗时 {result.TotalDurationMs:0.0} ms，超过预算 {recipe.Runtime.BudgetMs} ms");
        if (!string.Equals(result.QualityDisposition, run.Disposition, StringComparison.Ordinal))
            failures.Add($"{recipe.Id}/{run.Name} 判定 {result.QualityDisposition}，期望 {run.Disposition}");

        foreach (var assertion in run.Assertions)
        {
            var report = result.NodeReports.LastOrDefault(item => item.NodeId.Equals(assertion.NodeId, StringComparison.OrdinalIgnoreCase));
            if (report is null)
            {
                failures.Add($"{recipe.Id}/{run.Name} 没有节点 {assertion.NodeId}");
                continue;
            }
            if (!TryRead(report, assertion.Field, out var actual))
            {
                failures.Add($"{recipe.Id}/{run.Name} {assertion.NodeId}.{assertion.Field} 没有输出");
                continue;
            }
            if (!Matches(assertion.Expected, actual, out var detail))
                failures.Add($"{recipe.Id}/{run.Name} {assertion.NodeId}.{assertion.Field}={detail}，期望 {assertion.Expected}");
        }
    }

    private static async Task<WorkflowRunResult> RunOnceAsync(
        WorkflowCoreVisionRunner runner,
        string recipeDir,
        WorkflowDefinition workflow,
        CommercialRun run)
    {
        var nodes = workflow.Nodes.Select(node =>
        {
            if (!run.Images.TryGetValue(node.Id, out var relative)) return node;
            var absolute = Path.GetFullPath(Path.Combine(recipeDir, relative.Replace('/', Path.DirectorySeparatorChar)));
            var parameters = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            if (node.Parameters is not null)
            {
                foreach (var pair in node.Parameters)
                    parameters[pair.Key] = pair.Value.Clone();
            }
            parameters["path"] = JsonSerializer.SerializeToElement(absolute);
            return node with { Parameters = parameters };
        }).ToArray();
        return await runner.RunAsync(workflow with { Nodes = nodes }, new VisionRunOptions(TimeoutMs: 60_000));
    }

    private static bool TryRead(NodeRunReport report, string field, out object? actual)
    {
        if (report.Outputs is not null && report.Outputs.TryGetValue(field, out var output) && output.Value is not null)
        {
            actual = output.Value;
            return true;
        }
        if (report.Summary.TryGetValue(field, out actual) && actual is not null) return true;
        actual = null;
        return false;
    }

    private static bool Matches(JsonElement expected, object? actual, out string detail)
    {
        detail = actual switch
        {
            null => "null",
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => actual.ToString() ?? ""
        };
        switch (expected.ValueKind)
        {
            case JsonValueKind.Number:
                var value = Convert.ToDouble(actual, CultureInfo.InvariantCulture);
                detail = value.ToString(CultureInfo.InvariantCulture);
                return Math.Abs(value - expected.GetDouble()) <= 0.01;
            case JsonValueKind.String:
                return string.Equals(detail, expected.GetString(), StringComparison.Ordinal);
            case JsonValueKind.True:
            case JsonValueKind.False:
                var flag = actual is bool boolean ? boolean : bool.Parse(detail);
                detail = flag ? "true" : "false";
                return flag == expected.GetBoolean();
            default:
                return false;
        }
    }

    private static ServiceProvider CreateProvider(string root)
    {
        var registry = new VisionNodeRegistry();
        IVisionNodeExecutor[] executors =
        [
            new ImageLoadNode(new CommercialImageResolver(root)),
            new ThresholdNode(),
            new MultiBlobNode(),
            new ValueRangeNode(),
            new LogicBooleanNode(),
            new ResultDispositionNode(),
            new BarcodeDecodeNode(),
            new OcrNode(),
            new TextValidationNode(),
            new ValueStringNode(),
            new FlowLogNode(),
            new FlowTryNode(),
            new FlowMergeNode()
        ];
        foreach (var executor in executors)
            registry.Register(BuiltInNodeCatalog.Require(executor.Type), executor, "commercial-recipe");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow();
        services.AddWorkflowDSL();
        services.AddSingleton(registry);
        services.AddSingleton<VisionNodeDispatcher>();
        services.AddSingleton<VisionNodeRuntime>();
        services.AddSingleton<VisionPipelineExecutor>();
        services.AddSingleton<VisionWorkflowCompiler>();
        services.AddTransient<VisionNodeStep>();
        services.AddTransient<VisionPipelineStep>();
        services.AddSingleton<WorkflowPlanCache>();
        services.AddTransient<WorkflowCoreVisionRunner>();
        return services.BuildServiceProvider();
    }

    private sealed class CommercialImageResolver(string root) : IReplayInputResolver
    {
        private readonly string _root = Path.GetFullPath(root) + Path.DirectorySeparatorChar;

        public string? Resolve(string requestedPath)
        {
            var full = Path.GetFullPath(requestedPath);
            return full.StartsWith(_root, StringComparison.OrdinalIgnoreCase) ? full : null;
        }
    }

    private sealed class CommercialCatalog
    {
        public List<CommercialCatalogEntry> Recipes { get; set; } = [];
    }

    private sealed class CommercialCatalogEntry
    {
        public string Id { get; set; } = "";
        public string Directory { get; set; } = "";
    }

    private sealed class CommercialRecipe
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string Summary { get; set; } = "";
        public string Workflow { get; set; } = "";
        public string Graph { get; set; } = "";
        public List<CommercialParameter> Parameters { get; set; } = [];
        public List<CommercialRun> Runs { get; set; } = [];
        public CommercialRuntime Runtime { get; set; } = new();
        public List<string> Deployment { get; set; } = [];
    }

    private sealed class CommercialParameter
    {
        public string NodeId { get; set; } = "";
        public string Name { get; set; } = "";
    }

    private sealed class CommercialRun
    {
        public string Name { get; set; } = "";
        public string Disposition { get; set; } = "";
        public string Symptom { get; set; } = "";
        public Dictionary<string, string> Images { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<CommercialAssertion> Assertions { get; set; } = [];
    }

    private sealed class CommercialAssertion
    {
        public string NodeId { get; set; } = "";
        public string Field { get; set; } = "";
        [JsonPropertyName("equals")]
        public JsonElement Expected { get; set; }
    }

    private sealed class CommercialRuntime
    {
        public int BudgetMs { get; set; }
        public double ReferenceMs { get; set; }
    }
}
