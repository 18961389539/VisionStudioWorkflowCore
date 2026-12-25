using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

/// <summary>
/// 节点契约与兼容性版本目录（2026-12-18）。
///
/// 集中声明节点级 <see cref="NodeContractMetadata"/>（schemaVersion、输入/输出端口版本、
/// 最小运行时版本、算法后端、参数迁移标识、默认值/单位/坐标系/算法后端变更记录，以及
/// Windows 与 Linux 结果差异声明）。与 <see cref="NodeMaturityCatalog"/> 采用相同的集中表模式，
/// 避免把兼容性台账散落到 30+ 个目录文件中。
/// </summary>
public static class NodeContractCatalog
{
    public const string CurrentRuntimeVersion = NodeContractVersionPolicy.CurrentRuntimeVersion;

    public static IReadOnlyDictionary<string, NodeContractMetadata> Declarations =>
        NodeContractRegistry.Declarations;

    public static NodeCatalogItem Apply(NodeCatalogItem item)
        => NodeContractVersionPolicy.Apply(item);

    /// <summary>
    /// 解析节点类型对应的算法后端。已声明的契约优先，其余按类型前缀归类，
    /// 供观测里的“算法后端分布”使用，不改变节点执行。
    /// </summary>
    public static string ResolveBackend(string? nodeType)
        => NodeBackendResolver.ResolveBackend(nodeType);

    public static NodeContractMetadata Resolve(NodeCatalogItem item)
        => NodeContractVersionPolicy.Resolve(item);

    public static int CompareRuntimeVersion(string? left, string? right)
        => NodeContractVersionPolicy.CompareRuntimeVersion(left, right);
}
