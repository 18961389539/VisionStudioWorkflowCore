using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 标准视觉应用模板库验收：
/// 1) 15 个模板的目录元数据、图片、默认参数、调参向导、PLC/验收报告/故障/视频资产齐全且一致；
/// 2) 每个模板工作流都能编译并在正常/异常样本上跑出 recipe.json 声明的结果。
/// </summary>
public sealed class ApplicationTemplateLibraryTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly (string Title, string Priority, string Customer)[] Expected =
    [
        ("有无检测", "P0", "装配设备厂家"),
        ("正反检测", "P0", "自动上料设备厂家"),
        ("孔径测量", "P0", "机加工检测设备厂家"),
        ("孔距测量", "P0", "精密装配设备厂家"),
        ("间隙测量", "P0", "汽车零部件厂家"),
        ("高度差测量", "P1", "3D检测设备厂家"),
        ("OCR字符识别", "P0", "包装、追溯设备厂家"),
        ("条码防错", "P0", "自动化产线"),
        ("机器人视觉引导", "P0", "机器人集成商"),
        ("表面划痕检测", "P1", "金属加工厂家"),
        ("胶路检测", "P1", "点胶设备厂家"),
        ("焊缝检测", "P1", "焊接设备厂家"),
        ("零件计数", "P1", "包装设备厂家"),
        ("装配完整性检测", "P0", "3C装配厂家"),
        ("连接器 PIN 针检测", "P1", "连接器设备厂家")
    ];

    [Fact]
    public void Catalog_ListsFifteenTemplates_WithEveryRequiredAssetAndConsistentMetadata()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "samples", "application-templates");
        Assert.True(Directory.Exists(root), "samples/application-templates was not copied to the test output.");
        using var catalogDocument = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "catalog.json")));
        var templates = catalogDocument.RootElement.GetProperty("templates").EnumerateArray().ToArray();
        Assert.Equal(Expected.Length, templates.Length);
        Assert.Equal(Expected.Length, templates.Select(item => item.GetProperty("id").GetString()).Distinct().Count());

        for (var index = 0; index < Expected.Length; index++)
        {
            var entry = templates[index];
            var expected = Expected[index];
            var id = Assert.IsType<string>(entry.GetProperty("id").GetString());
            var dir = Path.Combine(root, entry.GetProperty("directory").GetString()!);
            Assert.True(Directory.Exists(dir), $"Missing template directory: {dir}");
            Assert.Equal(expected.Title, entry.GetProperty("title").GetString());
            Assert.Equal(expected.Priority, entry.GetProperty("priority").GetString());
            Assert.Equal(expected.Customer, entry.GetProperty("targetCustomer").GetString());
            Assert.False(string.IsNullOrWhiteSpace(entry.GetProperty("summary").GetString()));
            Assert.Equal($"{id}/{id}-workflow.json", entry.GetProperty("workflow").GetString());

            var files = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["workflow"] = ReadRequired(dir, $"{id}-workflow.json"),
                ["recipe"] = ReadRequired(dir, "recipe.json"),
                ["plc"] = ReadRequired(dir, "plc-example.json"),
                ["acceptance"] = ReadRequired(dir, "acceptance-report.json"),
                ["troubleshooting"] = ReadRequired(dir, "troubleshooting.md"),
                ["video"] = ReadRequired(dir, "teaching-video.md"),
                ["readme"] = ReadRequired(dir, "README.md")
            };
            foreach (var pair in new[]
            {
                ("recipe", "recipe.json"), ("plcExample", "plc-example.json"), ("acceptanceReport", "acceptance-report.json"),
                ("troubleshooting", "troubleshooting.md"), ("teachingVideo", "teaching-video.md"), ("readme", "README.md")
            })
            {
                Assert.Equal($"{id}/{pair.Item2}", entry.GetProperty(pair.Item1).GetString());
            }

            foreach (var kind in new[] { "normal", "abnormal" })
            {
                var relative = entry.GetProperty("images").GetProperty(kind).GetString()!;
                var imagePath = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
                Assert.True(File.Exists(imagePath), imagePath);
                AssertPng(imagePath);
            }

            var workflow = JsonSerializer.Deserialize<WorkflowDefinition>(files["workflow"], Json);
            Assert.NotNull(workflow);
            var nodes = workflow!.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
            Assert.True(workflow.Nodes.Count >= 3, id);
            Assert.NotEmpty(workflow.Edges);

            using var recipeDocument = JsonDocument.Parse(files["recipe"]);
            var recipe = recipeDocument.RootElement;
            Assert.Equal(id, recipe.GetProperty("id").GetString());
            Assert.Equal(expected.Title, recipe.GetProperty("title").GetString());
            Assert.Equal(expected.Priority, recipe.GetProperty("priority").GetString());
            Assert.Equal(expected.Customer, recipe.GetProperty("targetCustomer").GetString());
            Assert.Equal("images/ok.png", recipe.GetProperty("sampleImages").GetProperty("normal").GetString());
            Assert.Equal("images/ng.png", recipe.GetProperty("sampleImages").GetProperty("abnormal").GetString());

            var defaultParameters = recipe.GetProperty("defaultParameters").EnumerateArray().ToArray();
            Assert.True(defaultParameters.Length >= 3, $"{id}: defaultParameters < 3");
            foreach (var parameter in defaultParameters)
            {
                var nodeId = parameter.GetProperty("nodeId").GetString()!;
                var name = parameter.GetProperty("name").GetString()!;
                Assert.True(nodes.TryGetValue(nodeId, out var node), $"{id}: default parameter references missing node {nodeId}");
                Assert.True(node!.Parameters?.ContainsKey(name) == true, $"{id}: {nodeId}.{name} missing in workflow parameters");
                Assert.True(JsonElement.DeepEquals(node.Parameters![name], parameter.GetProperty("value")),
                    $"{id}: {nodeId}.{name} value differs from workflow default");
                Assert.False(string.IsNullOrWhiteSpace(parameter.GetProperty("note").GetString()));
            }

            var runs = recipe.GetProperty("runs").EnumerateArray().ToArray();
            Assert.Equal(2, runs.Length);
            Assert.Equal("OK", runs[0].GetProperty("disposition").GetString());
            Assert.Equal("NG", runs[1].GetProperty("disposition").GetString());
            Assert.Equal("images/ok.png", runs[0].GetProperty("images").GetProperty("load").GetString());
            Assert.Equal("images/ng.png", runs[1].GetProperty("images").GetProperty("load").GetString());
            Assert.All(runs, run => Assert.NotEmpty(run.GetProperty("assertions").EnumerateArray()));

            var wizard = recipe.GetProperty("tuningWizard").EnumerateArray().ToArray();
            Assert.True(wizard.Length >= 3, $"{id}: tuningWizard < 3 steps");
            for (var stepIndex = 0; stepIndex < wizard.Length; stepIndex++)
            {
                var step = wizard[stepIndex];
                Assert.Equal(stepIndex + 1, step.GetProperty("step").GetInt32());
                Assert.False(string.IsNullOrWhiteSpace(step.GetProperty("title").GetString()));
                Assert.False(string.IsNullOrWhiteSpace(step.GetProperty("goal").GetString()));
                Assert.False(string.IsNullOrWhiteSpace(step.GetProperty("check").GetString()));
                Assert.False(string.IsNullOrWhiteSpace(step.GetProperty("expected").GetString()));
                var nodeId = step.GetProperty("nodeId").GetString()!;
                var name = step.GetProperty("parameter").GetString()!;
                Assert.True(nodes.TryGetValue(nodeId, out var node), $"{id}: tuning step references missing node {nodeId}");
                Assert.True(node!.Parameters?.ContainsKey(name) == true, $"{id}: tuning step {nodeId}.{name} missing");
            }

            Assert.True(recipe.GetProperty("commonFaults").GetArrayLength() >= 3, $"{id}: commonFaults < 3");
            Assert.True(recipe.GetProperty("graph").GetString()!.Contains("flowchart", StringComparison.OrdinalIgnoreCase));

            using var plcDocument = JsonDocument.Parse(files["plc"]);
            var plc = plcDocument.RootElement;
            Assert.Equal(id, plc.GetProperty("templateId").GetString());
            Assert.False(string.IsNullOrWhiteSpace(plc.GetProperty("protocol").GetString()));
            var registers = plc.GetProperty("registerMap").EnumerateArray().ToArray();
            Assert.True(registers.Length >= 5, $"{id}: registerMap < 5");
            Assert.All(registers, register =>
            {
                Assert.False(string.IsNullOrWhiteSpace(register.GetProperty("name").GetString()));
                Assert.False(string.IsNullOrWhiteSpace(register.GetProperty("address").GetString()));
                Assert.False(string.IsNullOrWhiteSpace(register.GetProperty("type").GetString()));
                Assert.False(string.IsNullOrWhiteSpace(register.GetProperty("direction").GetString()));
                Assert.False(string.IsNullOrWhiteSpace(register.GetProperty("description").GetString()));
            });
            Assert.True(plc.GetProperty("handshake").GetArrayLength() >= 4);
            Assert.Contains("ResultCode", plc.GetProperty("sampleCode").GetString()!, StringComparison.Ordinal);
            Assert.True(plc.GetProperty("safetyNotes").GetArrayLength() >= 2);

            using var acceptanceDocument = JsonDocument.Parse(files["acceptance"]);
            var acceptance = acceptanceDocument.RootElement;
            Assert.Equal(id, acceptance.GetProperty("templateId").GetString());
            Assert.False(string.IsNullOrWhiteSpace(acceptance.GetProperty("reportNo").GetString()));
            Assert.True(acceptance.GetProperty("sampleSet").GetProperty("normalTotal").GetInt32() >= 10);
            Assert.True(acceptance.GetProperty("sampleSet").GetProperty("abnormalTotal").GetInt32() >= 10);
            Assert.True(acceptance.GetProperty("metrics").GetProperty("accuracy").GetDouble() >= 0.95);
            Assert.True(acceptance.GetProperty("metrics").GetProperty("cycleTimeMs").GetDouble() > 0);
            Assert.True(acceptance.GetProperty("checklist").GetArrayLength() >= 4);
            Assert.Contains("示例", acceptance.GetProperty("conclusion").GetString()!, StringComparison.Ordinal);
            Assert.True(acceptance.GetProperty("conditions").GetArrayLength() >= 2);
            Assert.True(acceptance.GetProperty("signatures").GetArrayLength() >= 2);

            Assert.Contains("# ", files["troubleshooting"], StringComparison.Ordinal);
            Assert.Contains("常见故障处理", files["troubleshooting"], StringComparison.Ordinal);
            Assert.Contains("通用排查清单", files["troubleshooting"], StringComparison.Ordinal);

            var video = recipe.GetProperty("teachingVideoMeta");
            Assert.False(string.IsNullOrWhiteSpace(video.GetProperty("title").GetString()));
            Assert.True(video.GetProperty("durationSeconds").GetInt32() >= 120);
            Assert.True(video.GetProperty("chapters").GetArrayLength() >= 3);
            Assert.Contains("待录制", video.GetProperty("status").GetString()!, StringComparison.Ordinal);
            Assert.Contains("配套教学视频脚本", files["video"], StringComparison.Ordinal);
            Assert.Contains("分镜", files["video"], StringComparison.Ordinal);
            Assert.Contains("拍摄清单", files["video"], StringComparison.Ordinal);

            Assert.Contains("资产目录", files["readme"], StringComparison.Ordinal);
            Assert.Contains("默认参数", files["readme"], StringComparison.Ordinal);
            Assert.Contains("调参向导", files["readme"], StringComparison.Ordinal);
            Assert.Contains("PLC 通信示例", files["readme"], StringComparison.Ordinal);
            Assert.Contains("验收报告示例", files["readme"], StringComparison.Ordinal);
            Assert.Contains("常见故障处理", files["readme"], StringComparison.Ordinal);
            Assert.Contains("配套教学视频", files["readme"], StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task EveryApplicationTemplate_CompilesAndMatchesNormalAndAbnormalSamples()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "samples", "application-templates");
        using var catalogDocument = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "catalog.json")));
        var templates = catalogDocument.RootElement.GetProperty("templates").EnumerateArray().ToArray();
        await using var provider = CreateProvider(root);
        var runner = provider.GetRequiredService<WorkflowCoreVisionRunner>();
        var failures = new List<string>();

        foreach (var entry in templates)
        {
            var id = entry.GetProperty("id").GetString()!;
            var dir = Path.Combine(root, entry.GetProperty("directory").GetString()!);
            var workflow = JsonSerializer.Deserialize<WorkflowDefinition>(
                File.ReadAllText(Path.Combine(dir, $"{id}-workflow.json")), Json);
            Assert.NotNull(workflow);
            using var recipeDocument = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "recipe.json")));
            var recipe = recipeDocument.RootElement;
            const double budgetMs = 5000.0;

            foreach (var run in recipe.GetProperty("runs").EnumerateArray())
            {
                var result = await RunOnceAsync(runner, dir, workflow!, run);
                var name = $"{id}/{run.GetProperty("name").GetString()}";
                if (!result.Success)
                {
                    failures.Add($"{name} 没有跑完: {result.Error}");
                    continue;
                }
                if (result.TotalDurationMs > budgetMs)
                    failures.Add($"{name} 耗时 {result.TotalDurationMs:0.0} ms，超过预算 {budgetMs} ms");
                var expectedDisposition = run.GetProperty("disposition").GetString()!;
                if (!string.Equals(result.QualityDisposition, expectedDisposition, StringComparison.Ordinal))
                    failures.Add($"{name} 判定 {result.QualityDisposition}，期望 {expectedDisposition}");
                foreach (var assertion in run.GetProperty("assertions").EnumerateArray())
                {
                    var nodeId = assertion.GetProperty("nodeId").GetString()!;
                    var field = assertion.GetProperty("field").GetString()!;
                    var report = result.NodeReports.LastOrDefault(item => item.NodeId.Equals(nodeId, StringComparison.OrdinalIgnoreCase));
                    if (report is null)
                    {
                        failures.Add($"{name} 没有节点 {nodeId}");
                        continue;
                    }
                    if (!TryRead(report, field, out var actual))
                    {
                        failures.Add($"{name} {nodeId}.{field} 没有输出");
                        continue;
                    }
                    var expected = assertion.GetProperty("equals");
                    if (!Matches(expected, actual, out var detail))
                        failures.Add($"{name} {nodeId}.{field}={detail}，期望 {expected}");
                }
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static string ReadRequired(string directory, string relative)
    {
        var path = Path.Combine(directory, relative);
        Assert.True(File.Exists(path), $"Missing required template asset: {path}");
        var text = File.ReadAllText(path);
        Assert.False(string.IsNullOrWhiteSpace(text), $"Empty template asset: {path}");
        return text;
    }

    private static void AssertPng(string path)
    {
        var bytes = File.ReadAllBytes(path);
        Assert.True(bytes.Length > 24, $"{path} is too small to be a PNG");
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, bytes[..8]);
        var width = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
        var height = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
        Assert.True(width >= 320 && height >= 240, $"{path} dimensions {width}x{height} are too small");
    }

    private static async Task<WorkflowRunResult> RunOnceAsync(
        WorkflowCoreVisionRunner runner,
        string templateDir,
        WorkflowDefinition workflow,
        JsonElement run)
    {
        var images = run.GetProperty("images");
        var nodes = workflow.Nodes.Select(node =>
        {
            if (!images.TryGetProperty(node.Id, out var relative) || relative.ValueKind != JsonValueKind.String) return node;
            var absolute = Path.GetFullPath(Path.Combine(templateDir, relative.GetString()!.Replace('/', Path.DirectorySeparatorChar)));
            var parameters = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            if (node.Parameters is not null)
            {
                foreach (var pair in node.Parameters) parameters[pair.Key] = pair.Value.Clone();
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
                if (actual is not (byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal))
                    return false;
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
            new ImageLoadNode(new TemplateImageResolver(root)),
            new ThresholdNode(),
            new MultiBlobNode(),
            new ValueRangeNode(),
            new LogicBooleanNode(),
            new ResultDispositionNode(),
            new ValueArithmeticNode(),
            new CaliperWidthNode(),
            new BarcodeDecodeNode(),
            new OcrNode(),
            new TextValidationNode(),
            new FlowLogNode(),
            new FlowTryNode(),
            new FlowMergeNode()
        ];
        foreach (var executor in executors)
            registry.Register(BuiltInNodeCatalog.Require(executor.Type), executor, "application-template");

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

    private sealed class TemplateImageResolver(string root) : IReplayInputResolver
    {
        private readonly string _root = Path.GetFullPath(root) + Path.DirectorySeparatorChar;

        public string? Resolve(string requestedPath)
        {
            var full = Path.GetFullPath(requestedPath);
            return full.StartsWith(_root, StringComparison.OrdinalIgnoreCase) ? full : null;
        }
    }
}
