using System.Runtime.InteropServices;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// Linux 节点目录可执行性门禁（2026-12-18）。
///
/// 背景：README 已声明"节点目录包含跨平台共享的定义，不能据此判断某个配方可在 Linux 执行"——
/// 依赖 JLVisionCore 的节点或参数组合在 Linux 上不可用，且不同后端（JLVision / OpenCV / managed）
/// 的响应尺度和分割结果可能不同。此前这种差异只存在于文档里，没有任何自动化把
/// "某个目录类型在 Linux 上到底能不能跑"钉住。
///
/// 本组测试做三件事：
///   1. 目录 ↔ 后端规则表 ↔ 运行时守卫 三方一致性，产出 linux-node-executability.json 矩阵
///      （linux-platform-gate.sh 会把该矩阵附到 CI 产物）；
///   2. jlvision.* 代表执行器在非 Windows 平台必须在进入执行器前抛 PlatformNotSupportedException
///      （与 VisionNodeDispatcher 的硬守卫同语义）；
///   3. OpenCvSharp 原生库在本平台真实可加载且能执行算子（管理程序集存在 ≠ 原生库可用）。
///
/// 分类词汇（linuxSupport）：
///   windows-only      — jlvision.* 前缀，调度器在非 Windows 直接拒绝（硬守卫）；
///   windows-dependent — 后端标签为 jlvision 的其他类型，部分算子/参数组合需要 JLVisionCore
///                       原生库（缺库时 DllNotFoundException 被包装为 PlatformNotSupportedException），
///                       部分路径有 OpenCV/managed 替代实现，配方迁移必须逐参数复核；
///   cross-platform    — opencv / managed / onnx / zxing / tesseract / roslyn / hybrid 后端
///                       以及流程、数值、几何、坐标、输出等托管节点；
///   needs-device      — 采集/相机/设备/机器人节点：跨平台可执行，但需要真实或模拟设备才有数据。
/// </summary>
public sealed class LinuxCatalogExecutabilityTests
{
    /// <summary>
    /// 未命中后端规则但允许按"纯托管"处理的类型（精确条目或以 '.' 结尾的前缀，与
    /// AlgorithmBackendRule.Matches 同语义）。这些成员按托管数学/流程节点对待
    /// （measure./tolerance./calibration. 的精确登记语义见 VisionAlgorithmRuntime.Rules
    /// 的注释：未登记 = 不推导后端标签）。新家族（新的前缀）如果会碰原生库，必须先在
    /// VisionAlgorithmRuntime.Rules 登记，否则本表会拒绝它——这正是棘轮：忘了登记
    /// 不会静默变成"看起来跨平台"。
    /// </summary>
    private static readonly string[] ManagedFamilyPrefixes =
    [
        "flow.", "value.", "logic.", "collection.", "text.", "coordinate.", "geometry.",
        "output.", "script.", "tolerance.", "measure.", "calibration.", "frameset.",
        "roi.",
        // 精确条目：Barcode 质量分级是纯托管评分（ZXing 解码后的几何/对比度统计），无原生后端。
        "recognition.barcodeQuality",
        // 精确条目：装配关系规则判定是纯托管几何/拓扑评估，无原生后端。
        "inspection.assemblyRelation",
    ];

    /// <summary>跨平台可执行但依赖外部设备/驱动的节点前缀。</summary>
    private static readonly string[] DeviceFamilyPrefixes =
    [
        "image.acquire", "camera.", "device.", "robot.",
    ];

    [Fact]
    public void CatalogTypesHaveDeterministicLinuxSupportClassification()
    {
        var types = CatalogTypes();
        Assert.NotEmpty(types);

        var nodes = new List<object>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var problems = new List<string>();

        foreach (var type in types.OrderBy(t => t, StringComparer.Ordinal))
        {
            var rule = VisionAlgorithmRuntime.Match(type);
            var backend = rule?.DefaultBackend;
            var linuxSupport = Classify(type, rule, backend, problems);
            counts[linuxSupport] = counts.GetValueOrDefault(linuxSupport) + 1;
            nodes.Add(new { type, backend, linuxSupport });

            // 调度器硬守卫与矩阵必须同语义：jlvision.* 在非 Windows 必须是 windows-only。
            if (type.StartsWith("jlvision.", StringComparison.OrdinalIgnoreCase) &&
                linuxSupport != "windows-only")
                problems.Add($"{type}: jlvision.* 必须分类为 windows-only，实际 {linuxSupport}");
        }

        Assert.True(problems.Count == 0,
            "节点目录 Linux 可执行性分类存在未决问题（修复规则表或在 ManagedFamilyPrefixes 显式登记）：\n" +
            string.Join("\n", problems));

        // 防退化：矩阵必须真实区分四类（分类器被改成常量返回时这里会失败）。
        Assert.True(counts.GetValueOrDefault("windows-only") > 0, "windows-only 计数为 0，分类器退化");
        Assert.True(counts.GetValueOrDefault("windows-dependent") > 0, "windows-dependent 计数为 0，分类器退化");
        Assert.True(counts.GetValueOrDefault("cross-platform") > 0, "cross-platform 计数为 0，分类器退化");
        Assert.True(counts.GetValueOrDefault("needs-device") > 0, "needs-device 计数为 0，分类器退化");

        WriteExecutabilityMatrix(types.Length, counts, nodes);
    }

    [Fact]
    public void OpenCvSharpNativeLibraryLoadsAndExecutesOperators()
    {
        // 管理程序集加载成功 ≠ 原生库可用。真实执行一个算子把 OpenCvSharp5.runtime.win /
        // OpenCvSharp5.official.runtime.linux-x64 的原生绑定走到位。
        var version = Cv2.GetVersionString();
        Assert.False(string.IsNullOrWhiteSpace(version), "OpenCV 原生库未返回版本号");

        using var source = new Mat(16, 16, MatType.CV_8UC1, Scalar.All(128));
        using var blurred = new Mat();
        Cv2.GaussianBlur(source, blurred, new Size(3, 3), 1.2);
        Assert.Equal(source.Size(), blurred.Size());
        Assert.Equal(128, blurred.At<byte>(8, 8));
    }

    [Fact]
    public async Task JlVisionExecutorsFailFastBeforeExecutionOnNonWindows()
    {
        if (VisionAlgorithmRuntime.SupportsJLVision) return;

        // 与 VisionNodeDispatcher 的硬守卫同语义的代表样本：前缀拦截必须发生在进入执行器之前
        // （构造空目录端口，保证输入校验不会先于平台守卫失败）。
        IVisionNodeExecutor[] representatives =
        [
            new JLVisionGeometryNode(),
            new JLVisionImageGenNode(),
            new JLVisionContourOpNode(),
        ];

        using var registry = new VisionNodeRegistry();
        foreach (var executor in representatives)
        {
            registry.Register(new(executor.Type, "Test", "Test", [], [], []), executor, "test");
        }

        foreach (var executor in representatives)
        {
            var error = await Assert.ThrowsAsync<PlatformNotSupportedException>(async () =>
                await new VisionNodeDispatcher(registry).ExecuteAsync(
                    Node(executor.Type, "{}"), new Dictionary<string, VisionValue>(), null, default));
            Assert.Contains(executor.Type, error.Message, StringComparison.Ordinal);
        }
    }

    private static string Classify(
        string type,
        AlgorithmBackendRule? rule,
        string? backend,
        List<string> problems)
    {
        if (type.StartsWith("jlvision.", StringComparison.OrdinalIgnoreCase))
            return "windows-only";

        if (backend is not null)
            return backend.Equals("jlvision", StringComparison.OrdinalIgnoreCase)
                ? "windows-dependent"
                : "cross-platform";

        if (rule is null &&
            !MatchesAny(ManagedFamilyPrefixes, type) &&
            !MatchesAny(DeviceFamilyPrefixes, type))
        {
            problems.Add(
                $"{type}: 未命中 VisionAlgorithmRuntime.Rules 且不在托管家族豁免表中。" +
                "若它会碰原生库，先登记规则；纯托管节点则加入 ManagedFamilyPrefixes。");
        }

        return MatchesAny(DeviceFamilyPrefixes, type)
            ? "needs-device"
            : "cross-platform";
    }

    /// <summary>精确或前缀匹配（以 '.' 结尾视为前缀），与 AlgorithmBackendRule.Matches 同语义。</summary>
    private static bool MatchesAny(string[] patterns, string type) =>
        patterns.Any(pattern => pattern.EndsWith('.')
            ? type.StartsWith(pattern, StringComparison.OrdinalIgnoreCase)
            : type.Equals(pattern, StringComparison.OrdinalIgnoreCase));

    private static string[] CatalogTypes()
    {
        var path = Path.Combine(RepositoryRoot(), "frontend", "src", "generated", "catalog.generated.json");
        Assert.True(File.Exists(path), $"找不到导出的节点目录：{path}");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement
            .GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("type").GetString()!)
            .Where(type => !string.IsNullOrWhiteSpace(type))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static void WriteExecutabilityMatrix(int total, Dictionary<string, int> counts, List<object> nodes)
    {
        try
        {
            var directory = Path.Combine(RepositoryRoot(), "artifacts", "test-results");
            Directory.CreateDirectory(directory);
            var payload = new
            {
                generatedAtUtc = DateTime.UtcNow.ToString("o"),
                platform = $"{RuntimeInformation.OSDescription} / {RuntimeInformation.ProcessArchitecture}",
                supportJLVision = VisionAlgorithmRuntime.SupportsJLVision,
                total,
                counts,
                nodes,
            };
            File.WriteAllText(
                Path.Combine(directory, "linux-node-executability.json"),
                JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 矩阵产物是诊断信息：写盘失败不影响一致性断言本身（只读 CI 沙箱等场景）。
        }
    }

    private static NodeDefinition Node(string type, string parametersJson) =>
        new("test", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson));

    /// <summary>从测试输出目录向上找到仓库根（与 AssemblyBoundaryTests 同一定位方式）。</summary>
    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "backend", "VisionStudio.slnx")))
                return directory.FullName;
            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException(
            $"从 '{AppContext.BaseDirectory}' 向上未找到含 backend/VisionStudio.slnx 的仓库根。");
    }
}
