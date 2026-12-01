using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

public sealed class DelayNode : IVisionNodeExecutor
{
    public string Type => "flow.delay";
    public async ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var milliseconds = ResultFileWriter.Integer(node, "delayMs", 1000, 0, 600000); var maximum = ResultFileWriter.Integer(node, "maxDelayMs", 600000, 1, 600000);
        if (maximum is < 1 or > 600000 || milliseconds < 0 || milliseconds > maximum)
            throw new InvalidOperationException("Delay must be within 0..maxDelayMs, and maxDelayMs within 1..600000.");
        var precision = ResultFileWriter.Choice(node, "precision", "standard", "standard", "hires");
        var jitterMs = node.GetDouble("jitterMs", 0);
        if (!double.IsFinite(jitterMs) || jitterMs is < 0 or > 600000 || milliseconds + jitterMs > maximum)
            throw new InvalidOperationException("Delay jitterMs must be finite, >= 0, and delayMs + jitterMs must not exceed maxDelayMs.");
        var jitterSeed = node.GetInt("jitterSeed", -1);
        if (jitterSeed < -1)
            throw new InvalidOperationException("Delay jitterSeed must be -1 (random) or a non-negative seed for reproducible jitter.");
        var jitterAppliedMs = jitterMs > 0
            ? (jitterSeed >= 0 ? new Random(jitterSeed).NextDouble() : Random.Shared.NextDouble()) * jitterMs
            : 0;
        var effectiveDelayMs = milliseconds + jitterAppliedMs;
        var startedUtc = DateTimeOffset.UtcNow;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = effectiveDelayMs - System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (remaining <= 0) break;
                if (precision == "hires" && remaining <= 1) { Thread.SpinWait(64); continue; }
                await Task.Delay(Math.Max(1, (int)Math.Floor(remaining - (precision == "hires" ? 1 : 0))), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 取消是可预期生命周期事件：返回可追溯结果（cancelled=true），由调度层决定不再执行 next。
            var cancelledElapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var remainingMs = Math.Max(0, effectiveDelayMs - cancelledElapsed);
            var cancelledDiagnostics = CoordinateValidation.Diagnostics(Type,
                ("requestedMs", milliseconds), ("effectiveDelayMs", effectiveDelayMs), ("jitterAppliedMs", jitterAppliedMs),
                ("elapsedMs", cancelledElapsed), ("remainingMs", remainingMs), ("precision", precision), ("cancelled", true));
            return new(new Dictionary<string, VisionValue>
            {
                ["requestedMs"] = VisionValue.Integer(milliseconds),
                ["effectiveDelayMs"] = VisionValue.Double(effectiveDelayMs),
                ["jitterAppliedMs"] = VisionValue.Double(jitterAppliedMs),
                ["elapsedMs"] = VisionValue.Double(cancelledElapsed),
                ["startedUtc"] = VisionValue.String(startedUtc.ToString("O")),
                ["finishedUtc"] = VisionValue.String(DateTimeOffset.UtcNow.ToString("O")),
                ["cancelled"] = VisionValue.Boolean(true),
                ["diagnostics"] = VisionValue.String(cancelledDiagnostics)
            }, new Dictionary<string, object?>
            {
                ["requestedMs"] = milliseconds, ["effectiveDelayMs"] = Math.Round(effectiveDelayMs, 3),
                ["jitterAppliedMs"] = Math.Round(jitterAppliedMs, 3), ["elapsedMs"] = Math.Round(cancelledElapsed, 3),
                ["remainingMs"] = Math.Round(remainingMs, 3), ["precision"] = precision,
                ["cancelled"] = true, ["diagnostics"] = cancelledDiagnostics
            });
        }
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var finishedUtc = DateTimeOffset.UtcNow;
        var overshootMs = Math.Max(0, elapsed - effectiveDelayMs);
        var diagnostics = CoordinateValidation.Diagnostics(Type, ("requestedMs", milliseconds), ("effectiveDelayMs", effectiveDelayMs),
            ("jitterAppliedMs", jitterAppliedMs), ("jitterSeed", jitterSeed), ("elapsedMs", elapsed), ("overshootMs", overshootMs),
            ("precision", precision), ("cancelled", false));
        return new(new Dictionary<string, VisionValue> { ["requestedMs"] = VisionValue.Integer(milliseconds),
            ["effectiveDelayMs"] = VisionValue.Double(effectiveDelayMs), ["jitterAppliedMs"] = VisionValue.Double(jitterAppliedMs),
            ["jitterSeed"] = VisionValue.Integer(jitterSeed),
            ["elapsedMs"] = VisionValue.Double(elapsed), ["overshootMs"] = VisionValue.Double(overshootMs),
            ["startedUtc"] = VisionValue.String(startedUtc.ToString("O")),
            ["finishedUtc"] = VisionValue.String(finishedUtc.ToString("O")), ["cancelled"] = VisionValue.Boolean(false),
            ["diagnostics"] = VisionValue.String(diagnostics) }, new Dictionary<string, object?> { ["requestedMs"] = milliseconds,
            ["effectiveDelayMs"] = Math.Round(effectiveDelayMs, 3), ["jitterAppliedMs"] = Math.Round(jitterAppliedMs, 3),
            ["jitterSeed"] = jitterSeed,
            ["elapsedMs"] = Math.Round(elapsed, 3), ["overshootMs"] = Math.Round(overshootMs, 3),
            ["precision"] = precision, ["cancelled"] = false, ["diagnostics"] = diagnostics });    }
}
public sealed class BooleanIfConditionNode : IVisionNodeExecutor, IVisionNodeDefinitionValidator
{
    public string Type => "flow.ifBoolean";

    void IVisionNodeDefinitionValidator.ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
        => ReadLabels(node);

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException("flow.ifBoolean requires a node definition.");
        var condition = context.Require<bool>("condition");
        var (trueLabel, falseLabel) = ReadLabels(node);
        var branch = condition ? trueLabel : falseLabel;
        var diag = CoordinateValidation.Diagnostics(Type, ("condition", condition), ("branch", branch), ("trueLabel", trueLabel), ("falseLabel", falseLabel));
        var branchId = condition ? "true" : "false";
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue>
        {
            ["condition"] = VisionValue.Boolean(condition),
            ["branch"] = VisionValue.String(branch),
            ["label"] = VisionValue.String(branch),
            ["branchId"] = VisionValue.String(branchId),
            ["parentNodeId"] = VisionValue.String(node.Id),
            ["diagnostics"] = VisionValue.String(diag)
        }, new Dictionary<string, object?>
        {
            ["condition"] = condition, ["branch"] = branch, ["branchId"] = branchId,
            ["parentNodeId"] = node.Id, ["diagnostics"] = diag
        }));
    }

    internal static (string TrueLabel, string FalseLabel) ReadLabels(NodeDefinition node)
    {
        var rawTrueLabel = node.GetString("trueLabel", "true");
        var rawFalseLabel = node.GetString("falseLabel", "false");
        RejectControlCharacters(rawTrueLabel, "trueLabel");
        RejectControlCharacters(rawFalseLabel, "falseLabel");
        var trueLabel = rawTrueLabel.Trim();
        var falseLabel = rawFalseLabel.Trim();
        if (node.GetBool("strictLabels", true) &&
            (string.IsNullOrWhiteSpace(trueLabel) || string.IsNullOrWhiteSpace(falseLabel) ||
             string.Equals(trueLabel, falseLabel, StringComparison.Ordinal)))
            throw new InvalidOperationException("flow.ifBoolean trueLabel and falseLabel must be non-empty and distinct when strictLabels=true.");
        if (trueLabel.Length > 32 || falseLabel.Length > 32)
            throw new InvalidOperationException("flow.ifBoolean labels must be at most 32 characters.");
        return (trueLabel, falseLabel);
    }

    private static void RejectControlCharacters(string label, string parameterName)
    {
        if (label.Any(character => character is <= '\u001f' or '\u007f'))
            throw new InvalidOperationException($"flow.ifBoolean {parameterName} must not contain C0 control characters or DEL.");
    }
}
public sealed class SwitchNode : IVisionNodeExecutor
{
    internal const string DefaultCasesJson = "[\"OK\",\"NG\"]";
    internal const int MaxCasesJsonBytes = 8192;
    internal const int MaxCaseLabelLength = 128;
    private static readonly string[] CasePorts = Enumerable.Range(1, 16).Select(index => $"case{index}").ToArray();

    internal sealed record SwitchCase(string Port, string Label);

    public string Type => "flow.switch";

    internal static StringComparison MatchingComparison(NodeDefinition node)
        => node.GetBool("ignoreCase", false) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static SwitchCase[] ReadCases(NodeDefinition node)
    {
        var casesJson = node.GetString("casesJson", DefaultCasesJson);
        var message = $"Switch '{node.Id}' casesJson must contain 1-16 case labels or objects with a port and label.";
        if (System.Text.Encoding.UTF8.GetByteCount(casesJson) > MaxCasesJsonBytes)
            throw InvalidCases(node, "cases-json-too-large",
                $"casesJson is {System.Text.Encoding.UTF8.GetByteCount(casesJson)} UTF-8 bytes; the limit is {MaxCasesJsonBytes}.");
        JsonDocument document;
        try { document = JsonDocument.Parse(casesJson); }
        catch (JsonException ex) { throw InvalidCases(node, "cases-json-invalid", ex.Message, ex); }
        using var caseDocument = document;
        var entries = caseDocument.RootElement;
        if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() is < 1 or > 16)
            throw InvalidCases(node, "cases-json-invalid", message);

        var legacy = entries[0].ValueKind == JsonValueKind.String;
        var trim = node.GetBool("trimValues", false);
        var comparison = MatchingComparison(node);
        var comparer = comparison == StringComparison.OrdinalIgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var ports = new HashSet<string>(StringComparer.Ordinal);
        var labels = new HashSet<string>(comparer);
        var cases = new SwitchCase[entries.GetArrayLength()];
        for (var index = 0; index < cases.Length; index++)
        {
            var entry = entries[index];
            string port;
            string label;
            if (legacy && entry.ValueKind == JsonValueKind.String)
            {
                port = CasePorts[index];
                label = entry.GetString()!;
            }
            else if (!legacy && entry.ValueKind == JsonValueKind.Object)
            {
                var properties = entry.EnumerateObject().Select(property => property.Name).ToArray();
                var unknown = properties
                    .Where(name => !name.Equals("port", StringComparison.OrdinalIgnoreCase) &&
                                   !name.Equals("label", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (unknown.Length > 0 || properties.Length != 2)
                    throw InvalidCases(node, "unknown-case-schema",
                        $"case {index + 1} must contain exactly 'port' and 'label' objects; found [{string.Join(", ", properties)}].");
                if (!entry.TryGetProperty("port", out var portElement) || portElement.ValueKind != JsonValueKind.String ||
                    !entry.TryGetProperty("label", out var labelElement) || labelElement.ValueKind != JsonValueKind.String)
                    throw InvalidCases(node, "unknown-case-schema", $"case {index + 1} requires string 'port' and 'label' values.");
                port = portElement.GetString()!;
                label = labelElement.GetString()!;
            }
            else
            {
                throw InvalidCases(node, "cases-json-invalid", "mix of string and object cases is not supported.");
            }

            if (!CasePorts.Contains(port, StringComparer.Ordinal) || !ports.Add(port))
                throw InvalidCases(node, "port-invalid-or-duplicate",
                    $"casesJson requires one unique port (case1 through case16) per case label; got '{port}'.");
            if (trim) label = label.Trim();
            if (label.Length > MaxCaseLabelLength)
                throw InvalidCases(node, "label-too-long",
                    $"case label at index {index} is {label.Length} characters; the limit is {MaxCaseLabelLength}.");
            if (string.IsNullOrWhiteSpace(label) || !labels.Add(label))
                throw InvalidCases(node, "label-empty-or-duplicate",
                    "Switch requires 1-16 non-empty unique case labels" +
                    (comparison == StringComparison.OrdinalIgnoreCase
                        ? "; ignoreCase=true makes labels that differ only by case ambiguous and rejected."
                        : "."));
            cases[index] = new SwitchCase(port, label);
        }
        return cases;
    }

    private static InvalidOperationException InvalidCases(NodeDefinition node, string reason, string detail, Exception? inner = null)
    {
        var error = new InvalidOperationException(
            $"Switch '{node.Id}' casesJson invalidCases=[{reason}]: {detail}", inner);
        error.Data["invalidCases"] = new[] { reason };
        return error;
    }

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var value = context.RequireValue("value"); var cases = ReadCases(node);
        var (key, valueKind) = StringifyValue(value);
        // 扫码/OCR 文本常带尾随空格或 \r；先裁剪再判长度，避免把可用的值当超长拒绝。
        if (node.GetBool("trimValues", false)) key = key.Trim();
        if (key.Length > 256) throw new InvalidOperationException("flow.switch input value text is too long (max 256 chars).");
        var comparison = MatchingComparison(node);
        var index = Array.FindIndex(cases, item => string.Equals(item.Label, key, comparison));
        var matched = index >= 0;
        var selected = matched ? cases[index].Port : "default";
        var defaultReason = matched ? string.Empty : key.Length == 0 ? "empty-value" : "no-matching-case";
        var valueSummary = key.Length <= 64 ? key : key[..64] + "…";
        var diag = CoordinateValidation.Diagnostics(Type, ("value", key), ("valueKind", valueKind), ("selected", selected),
            ("matched", matched), ("caseCount", cases.Length), ("caseIndex", matched ? index : -1),
            ("defaultReason", defaultReason), ("valueSummary", valueSummary), ("invalidCases", Array.Empty<string>()),
            ("comparison", comparison == StringComparison.OrdinalIgnoreCase ? "ignoreCase" : "ordinal"));
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue>
        {
            ["selected"] = VisionValue.String(selected), ["selectedCase"] = VisionValue.String(selected),
            ["matched"] = VisionValue.Boolean(matched), ["caseCount"] = VisionValue.Integer(cases.Length),
            ["invalidCases"] = VisionValue.StringList([]),
            ["defaultReason"] = VisionValue.String(defaultReason), ["valueSummary"] = VisionValue.String(valueSummary),
            ["diagnostics"] = VisionValue.String(diag)
        }, new Dictionary<string, object?>
        {
            ["selected"] = selected, ["caseCount"] = cases.Length, ["valueKind"] = valueKind,
            ["defaultReason"] = defaultReason, ["valueSummary"] = valueSummary, ["invalidCases"] = Array.Empty<string>(),
            ["diagnostics"] = diag
        }));
    }

    /// <summary>
    /// 只对文本/布尔/数值/null 定义字符串化规则；图像、几何、列表等复杂值不再走隐式 ToString()。
    /// 规则固定使用不变文化，避免不同宿主区域设置影响分支选择。
    /// </summary>
    private static (string Text, string Kind) StringifyValue(VisionValue value)
    {
        if (value.Value is null) return (string.Empty, "null");
        return value.Value switch
        {
            string text => (text, "string"),
            bool boolean => (boolean ? "True" : "False", "boolean"),
            byte or short or int or long => (Convert.ToString(value.Value, System.Globalization.CultureInfo.InvariantCulture)!, "integer"),
            float or double or decimal => (Convert.ToString(value.Value, System.Globalization.CultureInfo.InvariantCulture)!, "number"),
            _ => throw new InvalidOperationException(
                $"flow.switch value type '{value.Type}' cannot be converted to a branch key; connect a string, integer, number, boolean or null value.")
        };
    }
}
public sealed class FlowMergeNode : IVisionNodeExecutor
{
    public string Type => "flow.merge";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException("flow.merge requires a node definition.");
        if (string.IsNullOrWhiteSpace(node.Id)) throw new InvalidOperationException("flow.merge requires a node id.");
        if (node.Id.Length > 128) throw new InvalidOperationException("flow.merge node id must be at most 128 characters.");
        var id = node.Id.Trim();
        var policy = node.GetString("policy", "any").Trim().ToLowerInvariant();
        if (policy is not ("any" or "all")) throw new InvalidOperationException("flow.merge policy must be any or all.");
        // arrivedCases/missingCases 由运行时按结构化控制区域与分支决策补齐；执行器先给出可消费的空值。
        var diag = CoordinateValidation.Diagnostics(Type, ("merged", true), ("marker", "merge"), ("nodeId", id),
            ("boundary", "merge"), ("semantics", "selected-branch"), ("policy", policy));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["merged"] = VisionValue.Boolean(true),
                ["nodeId"] = VisionValue.String(id),
                ["mergePolicy"] = VisionValue.String(policy),
                ["arrivedCases"] = VisionValue.StringList([]),
                ["missingCases"] = VisionValue.StringList([]),
                ["policySatisfied"] = VisionValue.Boolean(true),
                ["duplicateToken"] = VisionValue.Boolean(false),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["merged"] = true, ["nodeId"] = id, ["boundary"] = "merge",
                ["mergePolicy"] = policy, ["arrivedCases"] = Array.Empty<string>(),
                ["missingCases"] = Array.Empty<string>(), ["policySatisfied"] = true,
                ["duplicateToken"] = false, ["diagnostics"] = diag
            }));
    }
}
public sealed class FlowTryNode : IVisionNodeExecutor
{
    public string Type => "flow.try";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var diagnostics = CoordinateValidation.Diagnostics(Type, ("phase", "pending-body"));
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue> {
            ["succeeded"] = VisionValue.Boolean(false), ["errorMessage"] = VisionValue.String(""),
            ["attempts"] = VisionValue.Integer(0), ["elapsedMs"] = VisionValue.Double(0),
            ["retried"] = VisionValue.Boolean(false), ["retryable"] = VisionValue.Boolean(true),
            ["retryableReason"] = VisionValue.String("pending-body"), ["diagnostics"] = VisionValue.String(diagnostics)
        }, new Dictionary<string, object?> { ["phase"] = "try", ["retryable"] = true, ["retryableReason"] = "pending-body" }));
    }
}
