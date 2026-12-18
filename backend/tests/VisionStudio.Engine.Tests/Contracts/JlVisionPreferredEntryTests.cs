using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// "高级/兼容入口"重复对照表（JlVisionPreferredEntries）的防漂移守卫：
/// 表里的算子 key 必须存在于算子表（改名后不会静默失效），标准入口必须存在于目录
/// （不会指向幽灵节点），下拉标签确实带 "prefer" 后缀（标记真的呈现给用户）。
/// </summary>
public sealed class JlVisionPreferredEntryTests
{
    [Fact]
    public void PreferredKeys_ExistInOperatorTables()
    {
        foreach (var (nodeType, key, preferred) in JlVisionPreferredEntries.All)
        {
            var keys = nodeType switch
            {
                "jlvision.imageOp" => JlImageOperations.All.Keys,
                "jlvision.regionOp" => JlRegionOperations.All.Keys,
                "jlvision.threshold" => JlThresholdOperations.All.Keys,
                "jlvision.contourOp" => JlContourOperations.All.Keys,
                "jlvision.geometry" => JlGeometryOperations.All.Keys,
                "jlvision.regionFeature" => JlRegionFeatures.All.Keys,
                "jlvision.contourFeature" => JlContourFeatures.All.Keys,
                _ => throw new InvalidOperationException($"Preferred entry table references unknown node '{nodeType}'.")
            };
            Assert.True(keys.Contains(key), $"{nodeType}/{key} (prefers {preferred}) is not in its operator table.");
        }
    }

    [Fact]
    public void PreferredTargets_ExistInCatalog()
    {
        foreach (var (nodeType, key, preferred) in JlVisionPreferredEntries.All)
            Assert.True(BuiltInNodeCatalog.Items.Any(item => item.Type.Equals(preferred, StringComparison.OrdinalIgnoreCase)),
                $"{nodeType}/{key} prefers '{preferred}', which is not a built-in catalog type.");
    }

    [Fact]
    public void PreferredTargets_AreNotJlVisionNodes()
    {
        // 标准入口必须是标准命名空间：把重复项指回另一个 jlvision.* 节点只会制造第二套入口。
        foreach (var (nodeType, key, preferred) in JlVisionPreferredEntries.All)
            Assert.False(preferred.StartsWith("jlvision.", StringComparison.OrdinalIgnoreCase),
                $"{nodeType}/{key} prefers '{preferred}'; the preferred entry must be a standard node.");
    }

    [Fact]
    public void OperatorOptions_CarryPreferredSuffix()
    {
        var imageOp = BuiltInNodeCatalog.Require("jlvision.imageOp");
        var controller = imageOp.Parameters.First(parameter => parameter.Name == "operator");
        Assert.NotNull(controller.Options);

        var gauss = controller.Options.First(option => option.Value == "gauss");
        Assert.Contains("prefer image.filter", gauss.Label, StringComparison.Ordinal);

        // 没有标准对应的算子（独有卖点）不带后缀，避免"处处有 prefer"的噪音。
        var abs = controller.Options.First(option => option.Value == "abs");
        Assert.DoesNotContain("prefer", abs.Label, StringComparison.Ordinal);
    }

    [Fact]
    public void FeatureOptions_CarryPreferredSuffix()
    {
        var regionFeature = BuiltInNodeCatalog.Require("jlvision.regionFeature");
        var controller = regionFeature.Parameters.First(parameter => parameter.Name == "feature");
        Assert.NotNull(controller.Options);

        var area = controller.Options.First(option => option.Value == "area");
        Assert.Contains("prefer region.properties", area.Label, StringComparison.Ordinal);
    }
}
