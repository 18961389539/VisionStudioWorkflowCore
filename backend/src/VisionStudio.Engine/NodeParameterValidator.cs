using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

/// <summary>单条参数校验结果。<see cref="IsError"/> 为 false 的是诊断提示（不阻断编译）。</summary>
public sealed record NodeParameterIssue(
    string Code,
    string NodeId,
    string NodeType,
    string Parameter,
    string Message,
    bool IsError = true);

/// <summary>
/// 节点参数校验器（2026-12-22 从 VisionWorkflowCompiler.Validation 抽出并补全）。
///
/// 统一负责：
/// <list type="bullet">
/// <item>类型/整数/范围/下拉选项校验（沿用既有编译期错误文案，测试锁定）；</item>
/// <item>缺失必填参数提示：参数无显式值、schema 无默认值且未声明 Optional/Internal 时给出
/// <c>missingParameter</c> 错误，而不是让执行器静默使用 fallback；</item>
/// <item>未声明参数诊断：节点上出现目录未声明的键时给出 <c>undeclaredParameter</c> 提示
/// （默认非阻断，以兼容历史工作流里的废弃键；迁移/审计工具可把提示升级为错误）。</item>
/// </list>
/// 与 <see cref="NodeParameterResolver"/> 共用同一份 <see cref="NodeParameterSchema"/>（目录）。
/// </summary>
public static class NodeParameterValidator
{
    private static readonly IReadOnlySet<string> EmptyPorts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>校验单个节点的参数与最小连接输入要求。</summary>
    public static IReadOnlyList<NodeParameterIssue> Validate(
        NodeDefinition node,
        NodeCatalogItem catalog,
        IReadOnlySet<string>? connectedInputPorts = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(catalog);
        var connected = connectedInputPorts ?? EmptyPorts;
        var issues = new List<NodeParameterIssue>();

        foreach (var requirement in catalog.MinimumConnectedInputs ?? [])
        {
            var count = catalog.Inputs.Count(port => port.DataType == requirement.DataType && connected.Contains(port.Name));
            if (count < requirement.Count)
                issues.Add(new NodeParameterIssue(
                    "minimumConnectedInputs", node.Id, catalog.Type, string.Empty,
                    $"Node '{node.Id}' ({catalog.Type}) requires at least {requirement.Count} connected {requirement.DataType} inputs; received {count}."));
        }

        foreach (var parameter in catalog.Parameters)
        {
            var descriptor = OperatorParameterForms.Resolve(node, catalog, parameter);
            if (!IsParameterVisible(node, catalog, descriptor)) continue;
            if (descriptor.OverriddenByPorts?.Any(connected.Contains) == true) continue;

            JsonElement value = default;
            var hasValue = node.Parameters is not null && node.Parameters.TryGetValue(descriptor.Name, out value);
            if (!hasValue)
            {
                // 缺失必填参数：没有显式值、目录没有默认值、也不是 Optional/Internal（宿主注入/画布资产）。
                if (descriptor.DefaultValue is null && !descriptor.Optional && !descriptor.Internal)
                    issues.Add(new NodeParameterIssue(
                        "missingParameter", node.Id, catalog.Type, descriptor.Name,
                        $"Node '{node.Id}' parameter '{descriptor.Name}' is required for {catalog.Type} but has no value and no schema default; set it explicitly."));
                continue;
            }
            if (descriptor.Optional && value.ValueKind == JsonValueKind.Null) continue;

            if (!string.IsNullOrWhiteSpace(descriptor.DeprecatedSince))
            {
                issues.Add(new NodeParameterIssue(
                    "deprecatedParameter", node.Id, catalog.Type, descriptor.Name,
                    $"Node '{node.Id}' parameter '{descriptor.Name}' was deprecated since {descriptor.DeprecatedSince}.",
                    IsError: false));
            }

            var prefix = $"Node '{node.Id}' parameter '{descriptor.Name}'";
            switch (descriptor.Type)
            {
                case "number":
                {
                    if (value.ValueKind != JsonValueKind.Number)
                        Add($"expects a number, but received {Describe(value)}.{DefaultHint(value)}");
                    else if (!value.TryGetDouble(out var number) || !double.IsFinite(number))
                        Add($"value {value.GetRawText()} cannot be represented as a number.");
                    else if (descriptor.Integer && number != Math.Truncate(number))
                        Add($"expects an integer, but received {value.GetRawText()}.");
                    else if (descriptor.Min is { } min && number < min)
                        Add($"value {number} is below the minimum {min}.");
                    else if (descriptor.Max is { } max && number > max)
                        Add($"value {number} is above the maximum {max}.");
                    break;
                }

                case "boolean":
                    if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        Add($"expects a boolean, but received {Describe(value)}.{DefaultHint(value)}");
                    break;

                case "select":
                {
                    var allowed = FormatOptions(descriptor.Options);
                    var expectation = allowed.Length == 0 ? "a string" : $"one of [{allowed}]";
                    if (value.ValueKind != JsonValueKind.String)
                    {
                        Add($"expects {expectation}, but received {Describe(value)}.{DefaultHint(value)}");
                        break;
                    }
                    var text = value.GetString() ?? string.Empty;
                    if (descriptor.Options is { Count: > 0 } options &&
                        !options.Any(option => string.Equals(option.Value, text, StringComparison.OrdinalIgnoreCase)))
                        Add($"value '{text}' is not an allowed option. Allowed: {allowed}.");
                    break;
                }

                case "text":
                case "textarea":
                    if (value.ValueKind != JsonValueKind.String)
                        Add($"expects text, but received {Describe(value)}.{DefaultHint(value)}");
                    break;
            }

            void Add(string detail) => issues.Add(new NodeParameterIssue(
                "invalidParameterValue", node.Id, catalog.Type, descriptor.Name, $"{prefix} {detail}"));
        }

        // 目录未声明的键：默认作为非阻断诊断，提示历史残留/拼写错误（执行器不会读取）。
        if (node.Parameters is { Count: > 0 })
        {
            var declared = catalog.Parameters.Select(parameter => parameter.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var key in node.Parameters.Keys.Where(key => !declared.Contains(key)).OrderBy(key => key, StringComparer.Ordinal))
            {
                issues.Add(new NodeParameterIssue(
                    "undeclaredParameter", node.Id, catalog.Type, key,
                    $"Node '{node.Id}' sets parameter '{key}' which is not declared by {catalog.Type}; the executor will not read it. Remove it or migrate it to a declared parameter.",
                    IsError: false));
            }
        }

        return issues;
    }

    /// <summary>仅返回阻断性错误。</summary>
    public static IReadOnlyList<NodeParameterIssue> Errors(
        NodeDefinition node,
        NodeCatalogItem catalog,
        IReadOnlySet<string>? connectedInputPorts = null)
        => Validate(node, catalog, connectedInputPorts).Where(issue => issue.IsError).ToArray();

    /// <summary>校验并在存在阻断性错误时抛出第一条错误（保持既有编译期错误文案）。</summary>
    public static void ThrowIfInvalid(
        NodeDefinition node,
        NodeCatalogItem catalog,
        IReadOnlySet<string>? connectedInputPorts = null)
    {
        var error = Errors(node, catalog, connectedInputPorts).FirstOrDefault();
        if (error is not null) throw new InvalidOperationException(error.Message);
    }

    private static bool IsParameterVisible(NodeDefinition node, NodeCatalogItem catalog, ParameterDescriptor descriptor)
    {
        return (descriptor.VisibleWhen is null || Matches(descriptor.VisibleWhen))
            && (descriptor.VisibleWhenAll is null || descriptor.VisibleWhenAll.All(Matches));

        bool Matches(ParameterVisibility condition)
        {
            if (condition.Values.Count == 0) return false;
            var controller = catalog.Parameters.FirstOrDefault(parameter =>
                parameter.Name.Equals(condition.Parameter, StringComparison.OrdinalIgnoreCase));
            if (controller is null) return false;
            var actual = NodeParameterValue.Resolve(node, catalog, controller.Name) ?? string.Empty;
            return condition.Values.Any(expected => string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase));
        }
    }

    private static string Describe(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => "null",
        JsonValueKind.String => $"a string ('{value.GetString()}')",
        JsonValueKind.Number => $"a number ({value.GetRawText()})",
        JsonValueKind.True => "a boolean (true)",
        JsonValueKind.False => "a boolean (false)",
        JsonValueKind.Array => "an array",
        JsonValueKind.Object => "an object",
        _ => "an unsupported JSON value"
    };

    private static string DefaultHint(JsonElement value)
        => value.ValueKind == JsonValueKind.Null ? " Remove the parameter to fall back to its default value." : string.Empty;

    private static string FormatOptions(IReadOnlyList<ParameterOption>? options)
        => options is null ? string.Empty : string.Join(", ", options.Select(option => option.Value));
}
