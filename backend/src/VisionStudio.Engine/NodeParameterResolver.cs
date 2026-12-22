using System.Collections.Concurrent;
using System.Globalization;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

/// <summary>
/// 执行器参数统一解析入口（2026-12-22 参数契约收口）。
///
/// 规则：
/// <list type="number">
/// <item>节点显式参数值优先；</item>
/// <item>缺省时只从目录 schema（<see cref="NodeParameterSchema"/>）读取默认值——目录是默认值的唯一来源；</item>
/// <item>执行器读取目录未声明的参数时立刻抛 <see cref="NodeParameterContractException"/>，不再静默 fallback；</item>
/// <item>参数没有显式值且 schema 也没有默认值时同样明确报错（缺失参数提示）。</item>
/// </list>
/// 执行器不再写 <c>node.GetString("name", "字面量")</c> 这类第二份默认值；静态审计
/// （scripts/audit/catalog_contracts.py）会继续拦截残留的字面量 fallback。
/// </summary>
public static class NodeParameterResolver
{
    private static readonly ConcurrentDictionary<string, NodeParameterSchema> BuiltInSchemas =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>取节点类型的参数 schema（按类型缓存；未在目录中的类型直接报错）。</summary>
    public static NodeParameterSchema SchemaFor(string nodeType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeType);
        return BuiltInSchemas.GetOrAdd(nodeType, static type =>
        {
            var item = BuiltInNodeCatalog.Items.FirstOrDefault(candidate =>
                candidate.Type.Equals(type, StringComparison.OrdinalIgnoreCase))
                ?? throw new NodeParameterContractException(
                    "unknownNodeType", type, string.Empty,
                    $"Node type '{type}' has no built-in catalog entry; its parameter schema cannot be resolved.");
            return NodeParameterSchema.FromCatalog(item);
        });
    }

    /// <summary>为内置节点执行器构造读取器。</summary>
    public static NodeParameterReader For(string nodeType, NodeDefinition node) => new(SchemaFor(nodeType), node);

    /// <summary>为自定义目录项（插件/测试）构造读取器。</summary>
    public static NodeParameterReader For(NodeCatalogItem catalog, NodeDefinition node)
        => new(NodeParameterSchema.FromCatalog(catalog), node);
}

/// <summary>
/// 执行器侧的 schema 绑定读取器：一次绑定 (schema, node)，后续按名称读取强类型值。
/// 只读结构体，避免每个参数都重复查目录与解析默认值。
/// </summary>
public readonly struct NodeParameterReader
{
    private readonly NodeParameterSchema _schema;
    private readonly NodeDefinition _node;

    public NodeParameterReader(NodeParameterSchema schema, NodeDefinition node)
    {
        _schema = schema ?? throw new ArgumentNullException(nameof(schema));
        _node = node ?? throw new ArgumentNullException(nameof(node));
    }

    public NodeParameterSchema Schema => _schema;

    /// <summary>节点是否显式配置了该参数（不回落默认值）。参数未声明时抛契约异常。</summary>
    public bool HasExplicit(string name) => _schema.HasExplicitValue(_node, name);

    /// <summary>只读取显式配置的标量文本；未配置返回 null。不回落默认值。</summary>
    public string? ExplicitString(string name) => _schema.ExplicitText(_node, name);

    /// <summary>解析文本：显式值优先，否则 schema 默认值；两者都没有时抛 missingParameter。</summary>
    public string String(string name) => ResolveText(name) ?? throw Missing(name);

    /// <summary>
    /// 读取坐标单位。显式空白值不会静默回落到默认单位——直接抛 unitUnspecified，
    /// 防止"单位不明确却按 mm 换算"的量纲事故。
    /// </summary>
    public string Unit(string name = "unit")
    {
        var text = ResolveText(name) ?? throw new NodeParameterContractException(
            "unitUnspecified", _schema.NodeType, name,
            $"{_schema.NodeType} parameter '{name}' is required but neither the node nor the schema provides a unit; " +
            "set an explicit unit (mm/cm/m/px). Unit values are never inferred or converted silently.");
        if (string.IsNullOrWhiteSpace(text))
            throw new NodeParameterContractException(
                "unitUnspecified", _schema.NodeType, name,
                $"{_schema.NodeType} parameter '{name}' resolved to an empty unit; unit values are never inferred or converted silently.");
        return text.Trim();
    }

    public int Int(string name)
    {
        var text = ResolveText(name) ?? throw Missing(name);
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var exact)) return exact;
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number)
            && number == Math.Truncate(number)
            && number >= int.MinValue
            && number <= int.MaxValue)
            return (int)number;
        throw Invalid(name, $"expects a whole 32-bit integer, got '{text}'.");
    }

    public double Double(string name)
    {
        var text = ResolveText(name) ?? throw Missing(name);
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number))
            return number;
        throw Invalid(name, $"expects a finite number, got '{text}'.");
    }

    public bool Bool(string name)
    {
        var text = ResolveText(name) ?? throw Missing(name);
        if (bool.TryParse(text.Trim(), out var value)) return value;
        throw Invalid(name, $"expects a boolean, got '{text}'.");
    }

    private string? ResolveText(string name) => _schema.ResolveText(_node, name);

    private NodeParameterContractException Missing(string name) => new(
        "missingParameter", _schema.NodeType, name,
        $"{_schema.NodeType} parameter '{name}' has no explicit value and the schema declares no default; set it explicitly on the node.");

    private NodeParameterContractException Invalid(string name, string detail) => new(
        "invalidParameterValue", _schema.NodeType, name,
        $"{_schema.NodeType} parameter '{name}' {detail}.");
}
