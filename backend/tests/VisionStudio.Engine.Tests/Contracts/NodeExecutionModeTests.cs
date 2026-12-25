using System.Security.Cryptography;
using System.Text;
using VisionStudio.Abstractions;
using VisionStudio.Engine;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 执行模式契约（2026-11-10 · 设计审计 P0-1）：模式由目录能力位单一决定，
/// 内置节点必须显式声明，插件未声明时保守回退 WorkflowCore。
/// </summary>
public sealed class NodeExecutionModeTests
{
    [Fact]
    public void EveryBuiltInNodeDeclaresExplicitExecutionMode()
    {
        var undeclared = BuiltInNodeCatalog.Items
            .Where(item => (item.Capabilities?.ExecutionMode ?? VisionExecutionMode.Auto) == VisionExecutionMode.Auto)
            .Select(item => item.Type)
            .ToArray();
        Assert.Empty(undeclared);
    }

    [Theory]
    [InlineData("image.threshold", VisionExecutionMode.Pipeline)]
    [InlineData("image.convolve", VisionExecutionMode.Pipeline)]
    [InlineData("image.stitch", VisionExecutionMode.Pipeline)]
    [InlineData("contour.extract", VisionExecutionMode.Pipeline)]
    [InlineData("contour.properties", VisionExecutionMode.Pipeline)]
    [InlineData("color.classify", VisionExecutionMode.Pipeline)]
    [InlineData("recognition.aruco", VisionExecutionMode.Pipeline)]
    [InlineData("recognition.barcode", VisionExecutionMode.Pipeline)]
    [InlineData("recognition.ocr", VisionExecutionMode.Pipeline)]
    [InlineData("jlvision.imageOp", VisionExecutionMode.Pipeline)]
    [InlineData("jlvision.measure1d", VisionExecutionMode.Pipeline)]
    [InlineData("measure.caliper", VisionExecutionMode.Pipeline)]
    [InlineData("match.shape", VisionExecutionMode.Pipeline)]
    [InlineData("value.range", VisionExecutionMode.Pipeline)]
    [InlineData("robot.guidance2d", VisionExecutionMode.Pipeline)]
    [InlineData("flow.if", VisionExecutionMode.WorkflowCore)]
    [InlineData("device.writeTag", VisionExecutionMode.WorkflowCore)]
    [InlineData("inference.detection", VisionExecutionMode.WorkflowCore)]
    [InlineData("image.acquire", VisionExecutionMode.WorkflowCore)]
    [InlineData("jlvision.dxfExport", VisionExecutionMode.WorkflowCore)]
    [InlineData("jlvision.worldPlaneMap", VisionExecutionMode.WorkflowCore)]
    [InlineData("script.csharp", VisionExecutionMode.WorkflowCore)]
    public void KnownNodesResolveToExpectedMode(string type, VisionExecutionMode expected)
    {
        Assert.Equal(expected, VisionExecutionPolicy.Resolve(BuiltInNodeCatalog.Require(type)));
    }

    [Fact]
    public void PipelineClassification_IsAReviewedSnapshot()
    {
        // ExecutionMode is filled by the prefix heuristic, so "every node has a mode" can never fail.
        // This snapshot is the actual gate: adding a node or changing its mode changes the hash and
        // forces a conscious review. Update the constant only after checking that the new/changed
        // node is on the intended side (stateful/device/file-writing nodes belong to WorkflowCore).
        var lines = BuiltInNodeCatalog.Items
            .OrderBy(item => item.Type, StringComparer.Ordinal)
            .Select(item => $"{item.Type}={VisionExecutionPolicy.Resolve(item)}");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines)))).ToLowerInvariant();

        // 2026-12-18：纯计算节点批次迁移到 Pipeline——Preprocess 8（flip/convolve/denoise/
        // distanceTransform/fftFilter/fuse/gradient/stitch）、Contour 3（extract/filter/properties）、
        // Recognition 4（color.classify/aruco/barcode/ocr）、JLVision 算子 15（imageOp/threshold/
        // regionOp/contourOp/geometry/homMat/matrixOp/regionFeature/contourFeature/measure1d/
        // featureExtract/segmentation/regionAnalysis/restoration/surface）。dxfImport/dxfExport 文件 I/O
        // 与 worldPlane* 四节点保留 WorkflowCore。image.stitch 及 imageOp/regionOp/contourOp/geometry
        // 的 Deterministic=false 不影响本哈希（只影响 flow.try 自动重试资格）。
        // 2026-12-18 二批：生成器拆分 imageGen/regionGen/contourGen（纯计算）随各自万能节点进 Pipeline。
        // 2026-12-18：新增 coordinate.pose3D（纯计算，无设备/文件副作用）经前缀规则进入 Pipeline，哈希随之更新。
        // 2026-12-18：新增 region.segmentThreshold/region.segmentRegionGrowing/region.segmentEdge/region.segmentWatershed
        // （标准区域分割节点，纯计算，经 region. 前缀进入 Pipeline），哈希随之更新。
        // 2026-12-17：geometry.intersection 并入 geometry.intersections(operator=line)，
        // flow.ifBoolean 并入 flow.if(mode=boolean)；flow.if 留在 WorkflowCore 侧。
        // 2026-12-23：在途批次新增节点目录（含 surface.photometricStereo / measure.uncertaintyPropagation 等），
        // 执行模式分类快照随内置节点集合更新；各节点归类规则未变。
        Assert.Equal("24d1417222047a1e5c3218e2b6199e75319bc0a1c5c21ec37ecacecbad7908bc", hash);
    }

    [Fact]
    public void PluginWithoutDeclarationFallsBackToWorkflowCore()
    {
        var plugin = new NodeCatalogItem("acme.custom", "Custom", "Plugin", [], [], [], PluginId: "acme");
        Assert.Equal(VisionExecutionMode.WorkflowCore, VisionExecutionPolicy.Resolve(plugin));
    }

    [Fact]
    public void IterativeControlDetectionCoversWhileRepeatAndTry()
    {
        static NodeDefinition Node(string type) => new("n", type, null, null, null);
        Assert.True(VisionExecutionPolicy.HasIterativeOrRetryControl([Node("flow.while")]));
        Assert.True(VisionExecutionPolicy.HasIterativeOrRetryControl([Node("flow.repeat")]));
        Assert.True(VisionExecutionPolicy.HasIterativeOrRetryControl([Node("flow.try")]));
        Assert.True(VisionExecutionPolicy.HasIterativeOrRetryControl([Node("flow.forEach")]));
        Assert.False(VisionExecutionPolicy.HasIterativeOrRetryControl([Node("flow.if"), Node("image.threshold")]));
    }

    [Fact]
    public void BuiltInNodeTypesConstants_ExistInBuiltInCatalogExceptModuleCall()
    {
        var constants = typeof(BuiltInNodeTypes)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(field => field.IsLiteral && field.FieldType == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!)
            .Where(type => !BuiltInNodeTypes.Is(type, BuiltInNodeTypes.ModuleCall))
            .ToArray();

        Assert.NotEmpty(constants);
        foreach (var type in constants)
            Assert.NotNull(BuiltInNodeCatalog.Require(type));
    }
}
