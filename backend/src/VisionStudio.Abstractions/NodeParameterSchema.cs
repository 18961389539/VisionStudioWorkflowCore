using System.Text.Json;

namespace VisionStudio.Abstractions;

/// <summary>
/// 节点参数契约被违反时抛出的统一异常（2026-12-22 参数契约收口）。
/// <see cref="Code"/> 是稳定诊断码，便于测试与前端提示区分：
/// <list type="bullet">
/// <item><c>undeclaredParameter</c>：执行器读取了目录未声明的参数（目录与执行器契约漂移）。</item>
/// <item><c>missingParameter</c>：参数没有显式值，且 schema 没有声明默认值（必填参数缺失）。</item>
/// <item><c>invalidParameterValue</c>：显式值无法解析为声明的标量类型。</item>
/// <item><c>unitUnspecified</c>：坐标单位不明确，禁止静默推断或换算。</item>
/// </list>
/// </summary>
public sealed class NodeParameterContractException : InvalidOperationException
{
    public string Code { get; }
    public string NodeType { get; }
    public string Parameter { get; }

    public NodeParameterContractException(string code, string nodeType, string parameter, string message)
        : base(message)
    {
        Code = code;
        NodeType = nodeType;
        Parameter = parameter;
    }
}

/// <summary>
/// 单个节点类型的参数 schema：目录 <see cref="ParameterDescriptor"/> 的只读视图。
///
/// 它是"参数默认值唯一来源"的载体：目录声明缺省值，执行器经由
/// <c>NodeParameterResolver</c> 读取缺省值，不再各自写字面量 fallback。
/// 本类型不依赖 Engine 的 <c>BuiltInNodeCatalog</c>，插件与测试可以用任意目录项构造。
/// </summary>
public sealed class NodeParameterSchema
{
    private readonly Dictionary<string, ParameterDescriptor> _byName;

    public NodeParameterSchema(string nodeType, IReadOnlyList<ParameterDescriptor> parameters, NodeCatalogItem? catalog = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeType);
        ArgumentNullException.ThrowIfNull(parameters);
        NodeType = nodeType;
        Parameters = parameters;
        Catalog = catalog;
        _byName = new Dictionary<string, ParameterDescriptor>(parameters.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in parameters)
        {
            if (!_byName.TryAdd(parameter.Name, parameter))
                throw new InvalidOperationException($"Node '{nodeType}' declares parameter '{parameter.Name}' more than once.");
        }
    }

    /// <summary>从目录条目构造 schema。目录项必须是已经过宿主后处理（LocalRoi/OperatorForms/Contract）的发布目录。</summary>
    public static NodeParameterSchema FromCatalog(NodeCatalogItem catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return new NodeParameterSchema(catalog.Type, catalog.Parameters, catalog);
    }

    public string NodeType { get; }
    public IReadOnlyList<ParameterDescriptor> Parameters { get; }

    /// <summary>来源目录项（若有）。默认值解析复用 <see cref="NodeParameterValue"/>，保证与全仓口径一致。</summary>
    public NodeCatalogItem? Catalog { get; }

    public bool Declares(string name) => _byName.ContainsKey(name);

    public ParameterDescriptor? Find(string name) => _byName.GetValueOrDefault(name);

    /// <summary>
    /// 要求参数已在 schema 中声明。未声明时给出明确的契约错误，而不是静默返回 null/fallback：
    /// 「目录里没有、运行时却在读」必须立刻可见。
    /// </summary>
    public ParameterDescriptor Require(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return _byName.TryGetValue(name, out var descriptor)
            ? descriptor
            : throw new NodeParameterContractException(
                "undeclaredParameter", NodeType, name,
                $"{NodeType} parameter '{name}' is not declared in the node parameter schema; add it to the catalog or stop reading it.");
    }

    /// <summary>节点是否显式配置了该参数（键名大小写不敏感，与历史 HasExplicitParameter 保持一致）。</summary>
    public bool HasExplicitValue(NodeDefinition node, string name)
    {
        Require(name);
        return TryGetExplicitElement(node, name, out _);
    }

    /// <summary>
    /// 只读取节点显式配置的标量值（invariant 文本）；未配置或 JSON null 返回 null。
    /// 不回落 schema 默认值——用于"只有用户显式设置时才覆盖上下文默认值"的坐标分支。
    /// </summary>
    public string? ExplicitText(NodeDefinition node, string name)
    {
        Require(name);
        if (!TryGetExplicitElement(node, name, out var raw) || raw.ValueKind == JsonValueKind.Null) return null;
        return FormatScalar(raw, name);
    }

    /// <summary>schema 声明的默认值（invariant 文本）；没有默认值时返回 null（不造伪默认值）。</summary>
    public string? DefaultText(string name)
    {
        var descriptor = Require(name);
        return descriptor.DefaultValue is null ? null : NodeParameterValue.FormatInvariant(descriptor.DefaultValue);
    }

    /// <summary>
    /// 解析最终文本值：节点显式标量优先；否则只取 schema 默认值；两者都没有返回 null。
    /// 默认值来源只有 schema 一处（目录），执行器不再提供第二份字面量。
    /// </summary>
    public string? ResolveText(NodeDefinition node, string name)
    {
        var descriptor = Require(name);
        if (TryGetExplicitElement(node, name, out var raw))
        {
            // 显式 JSON null 视为"明确未提供"：不静默回落到 schema 默认值，由读取器决定是报缺失还是可选语义。
            if (raw.ValueKind == JsonValueKind.Null) return null;
            var scalar = FormatScalar(raw, name);
            if (scalar is not null) return scalar;
        }
        return descriptor.DefaultValue is null ? null : NodeParameterValue.FormatInvariant(descriptor.DefaultValue);
    }

    private static bool TryGetExplicitElement(NodeDefinition node, string name, out JsonElement value)
    {
        if (node.Parameters is { } parameters)
        {
            foreach (var pair in parameters)
            {
                if (!pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                value = pair.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private string? FormatScalar(JsonElement value, string name) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Number => value.GetRawText(),
        // 数组/对象不是合法标量：明确报错，避免被静默当成空串或 fallback。
        JsonValueKind.Array or JsonValueKind.Object => throw new NodeParameterContractException(
            "invalidParameterValue", NodeType, name,
            $"{NodeType} parameter '{name}' expects a scalar value, got {value.ValueKind}."),
        _ => null
    };
}
