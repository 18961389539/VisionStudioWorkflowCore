using System.Xml.Linq;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 程序集边界护栏（2026-11-25）。
///
/// 背景：厂商相机适配器此前引用整个 <c>VisionStudio.Engine</c>（66k 行，连带 JLVisionLib /
/// WorkflowCore / Tesseract / ZXing / NModbus / S7netplus），只为拿到 12 个契约类型。
/// 契约迁到 <c>VisionStudio.Hardware.Abstractions</c> 后，适配器依赖集应只剩
/// Abstractions + OpenCvSharp + 厂商 SDK。
///
/// 这些测试读 csproj 与共享构建声明而不是加载程序集：覆盖全部源项目及共享编译工具依赖，
/// 不依赖构建顺序，也不会被"某台机器上恰好没还原某个包"影响。
/// 一旦有人给契约程序集加回引擎引用（哪怕是通过"顺手加个辅助方法"），这里会先失败。
/// </summary>
public sealed class AssemblyBoundaryTests
{
    public static TheoryData<string, string[], string[]> DependencyBoundaries => new()
    {
        { "VisionStudio.Abstractions", [], [] },
        { "VisionStudio.Hardware.Abstractions", ["VisionStudio.Abstractions"], ["OpenCvSharp5", "OpenCvSharp5.official.runtime.linux-x64", "OpenCvSharp5.runtime.win"] },
        { "VisionStudio.Imaging", ["VisionStudio.Abstractions"], ["OpenCvSharp5", "OpenCvSharp5.official.runtime.linux-x64", "OpenCvSharp5.runtime.win"] },
        { "VisionStudio.Algorithms.Contracts", ["VisionStudio.Abstractions", "VisionStudio.Imaging"], [] },
        { "VisionStudio.Algorithms.OpenCv", ["VisionStudio.Abstractions", "VisionStudio.Imaging", "VisionStudio.Algorithms.Contracts"],
            ["OpenCvSharp5", "OpenCvSharp5.official.runtime.linux-x64", "OpenCvSharp5.runtime.win"] },
        { "VisionStudio.Algorithms.JLVision", ["VisionStudio.Abstractions", "VisionStudio.Imaging", "VisionStudio.Algorithms.Contracts"],
            ["OpenCvSharp5", "OpenCvSharp5.official.runtime.linux-x64", "OpenCvSharp5.runtime.win", "JLVisionLib"] },
        { "VisionStudio.Algorithms.Onnx", ["VisionStudio.Abstractions", "VisionStudio.Imaging", "VisionStudio.Algorithms.Contracts"],
            ["OpenCvSharp5", "OpenCvSharp5.official.runtime.linux-x64", "OpenCvSharp5.runtime.win", "Microsoft.ML.OnnxRuntime"] },
        { "VisionStudio.Algorithms.Ocr", ["VisionStudio.Abstractions", "VisionStudio.Imaging", "VisionStudio.Algorithms.Contracts"],
            ["OpenCvSharp5", "OpenCvSharp5.official.runtime.linux-x64", "OpenCvSharp5.runtime.win", "TesseractOCR"] },
        { "VisionStudio.Algorithms.ThreeD", ["VisionStudio.Abstractions", "VisionStudio.Imaging", "VisionStudio.Algorithms.Contracts"],
            ["OpenCvSharp5", "OpenCvSharp5.official.runtime.linux-x64", "OpenCvSharp5.runtime.win"] },
        { "VisionStudio.Scripting", [], ["Microsoft.CodeAnalysis.CSharp.Scripting", "OpenCvSharp5", "OpenCvSharp5.official.runtime.linux-x64", "OpenCvSharp5.runtime.win"] },
        { "VisionStudio.Camera.Basler", ["VisionStudio.Hardware.Abstractions"], [] },
        { "VisionStudio.Camera.Hikrobot", ["VisionStudio.Hardware.Abstractions"], [] },
        { "VisionStudio.AI.Abstractions", ["VisionStudio.Abstractions"], [] },
        { "VisionStudio.AI.Providers", ["VisionStudio.AI.Abstractions"], [] },
        { "VisionStudio.AI.Diagnostics", ["VisionStudio.AI.Abstractions", "VisionStudio.AI.Providers"], [] },
        { "VisionStudio.AI.Workflow", ["VisionStudio.AI.Abstractions", "VisionStudio.Engine", "VisionStudio.Optimization"], [] },
        { "VisionStudio.AI.Knowledge", ["VisionStudio.AI.Abstractions"], [] },
        { "VisionStudio.AI.RootCause", ["VisionStudio.Abstractions", "VisionStudio.AI.Abstractions"], [] },
        { "VisionStudio.Optimization", ["VisionStudio.AI.Abstractions"], [] },
        { "VisionStudio.Engine",
            ["VisionStudio.Abstractions", "VisionStudio.Hardware.Abstractions", "VisionStudio.Imaging",
             "VisionStudio.Algorithms.Contracts", "VisionStudio.Algorithms.OpenCv", "VisionStudio.Algorithms.ThreeD", "VisionStudio.Algorithms.JLVision", "VisionStudio.Scripting"],
            ["OpenCvSharp5", "OpenCvSharp5.official.runtime.linux-x64", "OpenCvSharp5.runtime.win", "JLVisionLib", "System.Numerics.Tensors",
             "WorkflowCore", "WorkflowCore.DSL", "NModbus", "S7netplus",
             "Microsoft.Extensions.DependencyInjection.Abstractions", "Microsoft.Extensions.Logging.Abstractions",
             "System.IO.Ports", "ZXing.Net", "ZXingCpp"] },
        { "VisionStudio.Api",
            ["VisionStudio.Engine", "VisionStudio.AI.Abstractions", "VisionStudio.AI.Providers", "VisionStudio.AI.Diagnostics", "VisionStudio.AI.Workflow", "VisionStudio.AI.Knowledge", "VisionStudio.AI.RootCause", "VisionStudio.Optimization",
             "VisionStudio.Algorithms.OpenCv", "VisionStudio.Algorithms.Onnx", "VisionStudio.Algorithms.Ocr", "VisionStudio.Algorithms.ThreeD", "VisionStudio.Algorithms.JLVision",
             "VisionStudio.Camera.Basler", "VisionStudio.Camera.Hikrobot",
             "VisionStudio.Plugin.Worker", "VisionStudio.Script.Worker"],
            ["McMaster.NETCore.Plugins", "Microsoft.AspNetCore.OpenApi", "Microsoft.Data.Sqlite",
             "Microsoft.EntityFrameworkCore.Sqlite", "Microsoft.Extensions.Hosting.WindowsServices",
             "OpenTelemetry.Exporter.OpenTelemetryProtocol", "OpenTelemetry.Extensions.Hosting",
             "OpenTelemetry.Instrumentation.AspNetCore", "OpenTelemetry.Instrumentation.Runtime"] },
        { "VisionStudio.Plugin.Sample", ["VisionStudio.Abstractions"], [] },
        // PP-OCR 是插件：只允许依赖契约程序集，图像像素与 ONNX 会话都由第三方包提供，
        // 不得引用 Engine/Algorithms（否则插件会随宿主内部实现一起漂移）。
        { "VisionStudio.Plugin.PpOcr", ["VisionStudio.Abstractions"],
            ["Microsoft.ML.OnnxRuntime", "OpenCvSharp5", "OpenCvSharp5.official.runtime.linux-x64", "OpenCvSharp5.runtime.win"] },
        { "VisionStudio.Plugin.VisualAi", ["VisionStudio.Abstractions"],
            ["Microsoft.ML.OnnxRuntime", "OpenCvSharp5", "OpenCvSharp5.official.runtime.linux-x64", "OpenCvSharp5.runtime.win"] },
        { "VisionStudio.Plugin.Packager", [], [] },
        { "VisionStudio.Plugin.Worker", ["VisionStudio.Engine"], ["McMaster.NETCore.Plugins"] },
        { "VisionStudio.Script.Worker", ["VisionStudio.Engine", "VisionStudio.Scripting"], [] },
        { "VisionStudio.SqliteSnapshot", [], ["Microsoft.Data.Sqlite"] },
        { "VisionStudio.OfflineTool", ["VisionStudio.Abstractions"], ["Microsoft.Data.Sqlite"] },
        { "VisionStudio.Benchmark.Cli", ["VisionStudio.Engine"], [] },
        { "VisionStudio.CatalogExporter", ["VisionStudio.Engine"], [] },
        { "VisionStudio.RouteExporter", ["VisionStudio.Api"], ["Microsoft.AspNetCore.Mvc.Testing"] }
    };

    [Theory]
    [MemberData(nameof(DependencyBoundaries))]
    public void SourceAssembly_OnlyDeclaresApprovedDependencies(string projectName, string[] projects, string[] packages)
    {
        Assert.Equal(projects.Order(StringComparer.Ordinal), ReadProjectReferences(projectName).Order(StringComparer.Ordinal));
        Assert.Equal(packages.Order(StringComparer.Ordinal), ReadPackageReferences(projectName).Order(StringComparer.Ordinal));
        Assert.Empty(LoadProject(projectName).Descendants("Reference"));
    }

    [Fact]
    public void EverySourceProject_HasAnExplicitBoundary()
    {
        var sourceRoot = Path.Combine(RepositoryRoot(), "backend", "src");
        var projects = Directory.EnumerateFiles(sourceRoot, "*.csproj", SearchOption.AllDirectories)
            .Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal);
        Assert.Equal(DependencyBoundaries.Select(row => (string)row[0]).Order(StringComparer.Ordinal), projects);
    }

    [Fact]
    public void SharedBuildDependencies_ArePrivateCompilerToolingOnly()
    {
        var properties = XDocument.Load(Path.Combine(RepositoryRoot(), "backend", "Directory.Build.props"));
        var package = Assert.Single(properties.Descendants("PackageReference"));
        Assert.Equal("Microsoft.Net.Compilers.Toolset", (string?)package.Attribute("Include"));
        Assert.Equal("all", (string?)package.Attribute("PrivateAssets"));
        Assert.Empty(properties.Descendants("ProjectReference"));
        Assert.Empty(properties.Descendants("Reference"));
    }

    [Fact]
    public void ApiWorkerReferences_AreBuildDependencies_NotAssemblyReferences()
    {
        var workers = LoadProject("VisionStudio.Api").Descendants("ProjectReference")
            .Where(reference => ((string?)reference.Attribute("Include"))?.Contains(".Worker", StringComparison.Ordinal) == true);
        Assert.Equal(2, workers.Count());
        Assert.All(workers, worker => Assert.Equal("false", (string?)worker.Attribute("ReferenceOutputAssembly")));
    }

    /// <summary>硬件契约程序集允许的项目依赖白名单——新增依赖必须显式更新这里并说明理由。</summary>
    private static readonly string[] AllowedHardwareContractProjectDependencies = ["VisionStudio.Abstractions"];

    /// <summary>
    /// 算法内核只许依赖契约层与图像层。它此前和引擎同程序集，任何"顺手引用一下运行时就绪的东西"
    /// 都不会被察觉；拆包后这条断言是第一道闸门。
    /// </summary>
    private static readonly string[] AllowedAlgorithmProjectDependencies =
        ["VisionStudio.Abstractions", "VisionStudio.Imaging"];

    /// <summary>图像基础层只依赖契约层。</summary>
    private static readonly string[] AllowedImagingProjectDependencies = ["VisionStudio.Abstractions"];

    [Theory]
    [InlineData("VisionStudio.Camera.Basler")]
    [InlineData("VisionStudio.Camera.Hikrobot")]
    public void VendorCameraAdapter_DoesNotReferenceEngine(string projectName)
    {
        var references = ReadProjectReferences(projectName);

        Assert.DoesNotContain(references, name => name.Equals("VisionStudio.Engine", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("VisionStudio.Hardware.Abstractions", references);
    }

    /// <summary>
    /// 契约程序集自己也不许回头引用引擎——否则上面的断言只是把耦合挪了一层。
    /// </summary>
    [Fact]
    public void HardwareContracts_OnlyDependOnAbstractions()
    {
        var references = ReadProjectReferences("VisionStudio.Hardware.Abstractions");

        Assert.Equal(
            AllowedHardwareContractProjectDependencies.OrderBy(x => x, StringComparer.Ordinal),
            references.OrderBy(x => x, StringComparer.Ordinal));
    }

    /// <summary>
    /// 契约程序集只允许 OpenCvSharp（VisionFrame 以 Mat 承载像素缓冲）。
    /// 出现第二个包就是要重新讨论分层，而不是让它悄悄进去。
    /// </summary>
    [Fact]
    public void HardwareContracts_OnlyReferenceOpenCvPackage()
    {
        var packages = ReadPackageReferences("VisionStudio.Hardware.Abstractions");

        Assert.Equal(["OpenCvSharp5", "OpenCvSharp5.official.runtime.linux-x64", "OpenCvSharp5.runtime.win"], packages.OrderBy(x => x, StringComparer.Ordinal));
    }

    /// <summary>
    /// 算法内核不得回头引用引擎。这条边一旦反转，整次拆分就退回原点——
    /// 而且因为两边 namespace 都叫 VisionStudio.Engine.*，代码看上去毫无异样。
    /// </summary>
    [Fact]
    public void AlgorithmCore_OnlyDependsOnContractsAndImaging()
    {
        var contractRefs = ReadProjectReferences("VisionStudio.Algorithms.Contracts");
        Assert.Equal(
            AllowedAlgorithmProjectDependencies.OrderBy(x => x, StringComparer.Ordinal),
            contractRefs.OrderBy(x => x, StringComparer.Ordinal));
        Assert.Empty(ReadPackageReferences("VisionStudio.Algorithms.Contracts"));

        string[] expectedImplRefs = ["VisionStudio.Abstractions", "VisionStudio.Algorithms.Contracts", "VisionStudio.Imaging"];
        foreach (var pkg in new[]
        {
            "VisionStudio.Algorithms.OpenCv",
            "VisionStudio.Algorithms.JLVision",
            "VisionStudio.Algorithms.Onnx",
            "VisionStudio.Algorithms.Ocr",
            "VisionStudio.Algorithms.ThreeD"
        })
        {
            Assert.Equal(
                expectedImplRefs.OrderBy(x => x, StringComparer.Ordinal),
                ReadProjectReferences(pkg).OrderBy(x => x, StringComparer.Ordinal));
        }
    }

    [Fact]
    public void ImagingLayer_OnlyDependsOnContracts()
    {
        var references = ReadProjectReferences("VisionStudio.Imaging");

        Assert.Equal(
            AllowedImagingProjectDependencies.OrderBy(x => x, StringComparer.Ordinal),
            references.OrderBy(x => x, StringComparer.Ordinal));
    }

    /// <summary>
    /// 引擎必须引用下游契约与基础层——并不得直接依赖 OnnxRuntime / TesseractOCR 或具体 Onnx/Ocr/ThreeD 算法包。
    /// </summary>
    [Fact]
    public void Engine_ReferencesExtractedLayers()
    {
        var references = ReadProjectReferences("VisionStudio.Engine");
        var packages = ReadPackageReferences("VisionStudio.Engine");

        Assert.Contains("VisionStudio.Algorithms.Contracts", references);
        Assert.Contains("VisionStudio.Algorithms.OpenCv", references);
        Assert.Contains("VisionStudio.Imaging", references);
        Assert.Contains("VisionStudio.Hardware.Abstractions", references);
        Assert.DoesNotContain("VisionStudio.Algorithms.Onnx", references);
        Assert.DoesNotContain("VisionStudio.Algorithms.Ocr", references);
        Assert.Contains("VisionStudio.Algorithms.ThreeD", references);
        Assert.DoesNotContain("Microsoft.ML.OnnxRuntime", packages);
        Assert.DoesNotContain("TesseractOCR", packages);
    }

    private static string[] ReadProjectReferences(string projectName)
        => ReadItemIncludes(projectName, "ProjectReference")
            // ProjectReference 的 Include 是相对路径，取项目名（去目录与 .csproj 后缀）。
            .Select(value => Path.GetFileNameWithoutExtension(value.Replace('\\', '/')))
            .ToArray();

    private static string[] ReadPackageReferences(string projectName)
        => ReadItemIncludes(projectName, "PackageReference")
            // 包名本身就是标识，不能去后缀（OpenCvSharp5.Windows 去掉 .Windows 会变成另一个包名）。
            .ToArray();

    private static string[] ReadItemIncludes(string projectName, string itemName)
    {
        var project = LoadProject(projectName);
        return project.Descendants(itemName)
            .Select(element => (string?)element.Attribute("Include"))
            .OfType<string>()
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToArray();
    }

    private static XDocument LoadProject(string projectName)
    {
        var path = Path.Combine(RepositoryRoot(), "backend", "src", projectName, projectName + ".csproj");
        Assert.True(File.Exists(path), $"找不到项目文件：{path}");
        return XDocument.Load(path);
    }

    /// <summary>
    /// 从测试输出目录向上找到仓库根（含 backend/VisionStudio.slnx 的目录）。
    /// 测试在 bin/Debug/net10.0 下运行，层级随 TFM 变化，因此按内容而不是固定层数定位。
    /// </summary>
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
