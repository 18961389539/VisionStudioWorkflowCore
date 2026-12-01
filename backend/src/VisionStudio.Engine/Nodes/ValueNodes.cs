using System.Globalization;
using System.Text.Json;
using VisionStudio.Abstractions;
namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 批次一（2026-10-13 节点补齐）· 通用数值/布尔判定族。
/// 用途：把多个测量节点的结果（距离/面积/分数/坐标）组合成完整的 OK/NG 判定——
/// 常量入参、四则运算、范围比较、布尔逻辑，配合 flow.if / flow.result 形成判定链。
/// 设计约定：除零、未知运算符、上下限颠倒等非法配置**显式报错**（不产生 NaN/Infinity，也不静默改成加法或对调区间）。
/// </summary>
public sealed class ValueNumberNode : IVisionNodeExecutor, IVisionNodeDefinitionValidator
{
    public string Type => "value.number";

    void IVisionNodeDefinitionValidator.ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
        => ValidateBounds(node);

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        cancellationToken.ThrowIfCancellationRequested();
        if (context is null) throw new ArgumentNullException(nameof(context));

var value = CoordinateValidation.RequireFinite(node.GetDouble("value", 0), "value");
        const double longUpperExclusive = 9_223_372_036_854_775_808d;
        if (value >= longUpperExclusive || value < -longUpperExclusive) throw new InvalidOperationException("value.number is outside the supported 64-bit integer range.");
        var enforceBounds = node.GetBool("enforceBounds", false);
        var min = node.GetDouble("min", 0); var max = node.GetDouble("max", 0);
        ValidateBounds(node);
        if (enforceBounds && (value < min || value > max))
            throw new InvalidOperationException($"value.number {value} is outside enforced bounds [{min}, {max}].");
        var roundingText = node.GetString("rounding", "away").Trim().ToLowerInvariant();
        if (roundingText is not ("away" or "even")) throw new InvalidOperationException("value.number rounding must be away or even.");
        var rounding = roundingText == "even" ? MidpointRounding.ToEven : MidpointRounding.AwayFromZero;
        var rounded = Math.Round(value, rounding);
        if (!double.IsFinite(rounded)) throw new InvalidOperationException("value.number rounding produced a non-finite value.");
        if (rounded >= longUpperExclusive || rounded < -longUpperExclusive)
            throw new InvalidOperationException($"value.number rounding produced {rounded}, outside the signed 64-bit integer range.");
        var integer = (long)rounded; var isInteger = value == Math.Truncate(value);
        var diag = CoordinateValidation.Diagnostics(Type, ("value", value), ("integer", integer), ("isInteger", isInteger), ("enforceBounds", enforceBounds), ("min", min), ("max", max), ("rounding", roundingText));
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue> { ["value"] = VisionValue.Double(value), ["integer"] = VisionValue.Integer(integer), ["isInteger"] = VisionValue.Boolean(isInteger), ["isFinite"] = VisionValue.Boolean(double.IsFinite(value)), ["isZero"] = VisionValue.Boolean(value == 0), ["sign"] = VisionValue.Integer(value > 0 ? 1 : value < 0 ? -1 : 0), ["diagnostics"] = VisionValue.String(diag) }, new Dictionary<string, object?> { ["value"] = value, ["diagnostics"] = diag }));
    }

    internal static void ValidateBounds(NodeDefinition node)
    {
        if (!node.GetBool("enforceBounds", false)) return;
        if (!node.GetBool("boundsConfirmed", false))
            throw new InvalidOperationException(
                "value.number enforceBounds requires boundsConfirmed=true after reviewing min and max. " +
                "The valid value range is [-9223372036854775808, 9223372036854775807]; UI defaults are not confirmed bounds.");
        if (node.Parameters is null || !node.Parameters.ContainsKey("min") || !node.Parameters.ContainsKey("max"))
            throw new InvalidOperationException("value.number enforceBounds requires explicit min and max parameters.");
        var min = node.GetDouble("min", 0);
        var max = node.GetDouble("max", 0);
        const double longUpperExclusive = 9_223_372_036_854_775_808d;
        if (!double.IsFinite(min) || !double.IsFinite(max) || min > max)
            throw new InvalidOperationException("value.number enforceBounds requires finite min <= max.");
        if (min < -longUpperExclusive || max >= longUpperExclusive)
            throw new InvalidOperationException(
                "value.number enforceBounds min/max must stay within the supported range " +
                "[-9223372036854775808, 9223372036854775807].");
    }
}
public sealed class ValueArithmeticNode : IVisionNodeExecutor
{
    public string Type => "value.arithmetic";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var operation = node.GetString("op", "add").Trim().ToLowerInvariant();
        var onNonFinite = CoordinateValidation.RequireNonEmpty(node.GetString("onNonFinite", "fail"), "onNonFinite").ToLowerInvariant();
        if (onNonFinite is not ("fail" or "zero"))
            throw new InvalidOperationException("value.arithmetic onNonFinite must be fail or zero.");

        var a = context.RequireNumber("a");
        if (!double.IsFinite(a))
            throw InvalidInput(operation, a, null, "input 'a' must be finite");
        var needsB = operation is "add" or "subtract" or "multiply" or "divide" or "pow" or "min" or "max";
        double? b = null;
        if (needsB)
        {
            if (!context.TryGetValue("b", out _))
                throw new InvalidOperationException($"value.arithmetic operation '{operation}' requires input 'b'.");
            b = context.RequireNumber("b");
            if (!double.IsFinite(b.Value))
                throw InvalidInput(operation, a, b, "input 'b' must be finite");
        }
        else if (operation is not ("sqrt" or "abs" or "clamp"))
            throw new InvalidOperationException($"value.arithmetic operation '{operation}' is not supported.");

        // Domain errors are invalid measurements, not overflow: onNonFinite=zero must never hide them.
        if (operation == "divide" && b!.Value == 0)
            throw InvalidInput(operation, a, b, "input 'b' is 0 (divide by zero)");
        if (operation == "sqrt" && a < 0)
            throw InvalidInput(operation, a, b, "sqrt requires input 'a' >= 0");
        if (operation == "pow" && ((a < 0 && b!.Value != Math.Truncate(b!.Value)) || (a == 0 && b!.Value < 0)))
            throw InvalidInput(operation, a, b, "pow arguments are outside the real domain");

        var result = operation switch
        {
            "add" => a + b!.Value,
            "subtract" => a - b!.Value,
            "multiply" => a * b!.Value,
            "divide" => a / b!.Value,
            "pow" => Math.Pow(a, b!.Value),
            "sqrt" => Math.Sqrt(a),
            "abs" => Math.Abs(a),
            "min" => Math.Min(a, b!.Value),
            "max" => Math.Max(a, b!.Value),
            "clamp" => Clamp(node, a),
            _ => throw new InvalidOperationException($"value.arithmetic operation '{operation}' is not supported.")
        };
        var isFinite = double.IsFinite(result);
        var rawResult = isFinite ? "finite" : double.IsNaN(result) ? "nan" : result > 0 ? "+inf" : "-inf";
        string errorCode;
        var substituted = false;
        if (!isFinite)
        {
            errorCode = "resultOverflow";
            var diagnostics = CoordinateValidation.Diagnostics(Type, ("a", a), ("b", b), ("op", operation), ("result", "non-finite"), ("rawResult", rawResult), ("failureStage", "result"), ("onNonFinite", onNonFinite), ("errorCode", errorCode), ("warningCount", onNonFinite == "zero" ? 1 : 0));
            if (onNonFinite == "fail")
                throw new InvalidOperationException($"value.arithmetic errorCode={errorCode}: result is not finite. {diagnostics}");
            result = 0;
            substituted = true;
        }
        else
        {
            errorCode = "none";
        }
        var warningCount = substituted ? 1 : 0;
        var diag = CoordinateValidation.Diagnostics(Type, ("a", a), ("b", b), ("op", operation), ("result", result), ("rawResult", rawResult), ("isFinite", isFinite), ("substituted", substituted), ("onNonFinite", onNonFinite), ("errorCode", errorCode), ("warningCount", warningCount));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue> {
                ["result"] = VisionValue.Double(result), ["isFinite"] = VisionValue.Boolean(isFinite),
                ["substituted"] = VisionValue.Boolean(substituted), ["warningCount"] = VisionValue.Integer(warningCount),
                ["errorCode"] = VisionValue.String(errorCode),
                ["a"] = VisionValue.Double(a), ["b"] = VisionValue.Double(b ?? 0), ["op"] = VisionValue.String(operation),
                ["diagnostics"] = VisionValue.String(diag) },
            new Dictionary<string, object?> { ["op"] = operation, ["a"] = a, ["b"] = b, ["result"] = result, ["isFinite"] = isFinite, ["substituted"] = substituted, ["warningCount"] = warningCount, ["errorCode"] = errorCode, ["diagnostics"] = diag }));
    }

    private InvalidOperationException InvalidInput(string operation, double a, double? b, string reason)
    {
        const string errorCode = "invalidInput";
        var diagnostics = CoordinateValidation.Diagnostics(Type, ("a", a), ("b", b), ("op", operation), ("errorCode", errorCode), ("failureStage", "input"), ("reason", reason));
        return new InvalidOperationException($"value.arithmetic errorCode={errorCode}: {reason}. {diagnostics}");
    }

    private static double Clamp(NodeDefinition node, double value)
    {
        var minimum = node.GetDouble("clampMin", 0);
        var maximum = node.GetDouble("clampMax", 1);
        if (!double.IsFinite(minimum) || !double.IsFinite(maximum))
            throw new InvalidOperationException($"value.arithmetic errorCode=invalidInput: clamp bounds must be finite; a={value}, clampMin={minimum}, clampMax={maximum}, failureStage=clampBounds.");
        if (minimum > maximum)
            throw new InvalidOperationException($"value.arithmetic errorCode=invalidInput: clamp minimum {minimum} is greater than maximum {maximum}; a={value}, failureStage=clampBounds.");
        return Math.Clamp(value, minimum, maximum);
    }
}
public sealed class ValueRangeNode : IVisionNodeExecutor
{
    public string Type => "value.range";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var rawValue = context.RequireNumber("value");
        if (!double.IsFinite(rawValue))
        {
            var reason = $"input 'value' must be finite, but was {rawValue.ToString(CultureInfo.InvariantCulture)}.";
            var invalidDiagnostics = JsonSerializer.Serialize(new
            {
                node = Type, valid = false, value = rawValue.ToString(CultureInfo.InvariantCulture),
                errorCode = "nonFiniteInput", reason
            });
            return ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue>
                {
                    ["valid"] = VisionValue.Boolean(false),
                    ["diagnostics"] = VisionValue.String(invalidDiagnostics)
                },
                new Dictionary<string, object?>
                {
                    ["value"] = rawValue, ["valid"] = false,
                    ["errorCode"] = "nonFiniteInput", ["reason"] = reason, ["diagnostics"] = invalidDiagnostics
                }));
        }
        var value = rawValue;
        var min = CoordinateValidation.RequireFinite(node.GetDouble("min", 0), "min");
        var max = CoordinateValidation.RequireFinite(node.GetDouble("max", 100), "max");
        var invert = node.GetBool("invert", false);
        var boundPolicy = node.GetString("boundPolicy", "inclusive").Trim().ToLowerInvariant();
        if (boundPolicy is not ("inclusive" or "exclusive")) throw new InvalidOperationException("value.range boundPolicy must be inclusive or exclusive.");
        var boundOrderPolicy = node.GetString("boundOrderPolicy", "fail").Trim().ToLowerInvariant();
        if (boundOrderPolicy is not ("fail" or "swap")) throw new InvalidOperationException("value.range boundOrderPolicy must be fail or swap.");
        var originalMin = min; var originalMax = max;
        if (min > max)
        {
            if (boundOrderPolicy == "fail")
                throw new InvalidOperationException($"value.range min {min} is greater than max {max}; set boundOrderPolicy=swap explicitly or fix the recipe.");
            (min, max) = (max, min);
        }
        var inside = boundPolicy == "exclusive"
            ? value > min && value < max
            : value >= min && value <= max;
        var pass = invert ? !inside : inside;
        var margin = inside ? Math.Min(value - min, max - value) : -Math.Min(Math.Abs(value - min), Math.Abs(value - max));
        CoordinateValidation.RequireFinite(margin, "range.margin");
        var deviation = value > max ? value - max : value < min ? value - min : 0d;
        var clamped = Math.Clamp(value, min, max);
        var diag = CoordinateValidation.Diagnostics(Type, ("value", value), ("lower", min), ("upper", max), ("originalMin", originalMin), ("originalMax", originalMax), ("boundOrderPolicy", boundOrderPolicy), ("inside", inside), ("pass", pass), ("invert", invert), ("boundPolicy", boundPolicy), ("margin", margin), ("deviation", deviation), ("clamped", clamped));
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue> { ["pass"] = VisionValue.Boolean(pass), ["inside"] = VisionValue.Boolean(inside), ["valid"] = VisionValue.Boolean(true), ["margin"] = VisionValue.Double(margin), ["deviation"] = VisionValue.Double(deviation), ["clamped"] = VisionValue.Double(clamped), ["diagnostics"] = VisionValue.String(diag) }, new Dictionary<string, object?> { ["value"] = value, ["min"] = min, ["max"] = max, ["invert"] = invert, ["boundPolicy"] = boundPolicy, ["valid"] = true, ["pass"] = pass, ["deviation"] = deviation, ["clamped"] = clamped, ["diagnostics"] = diag }));
    }
}
public sealed class LogicBooleanNode : IVisionNodeExecutor
{
    public string Type => "logic.boolean";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        cancellationToken.ThrowIfCancellationRequested();
        if (context is null) throw new ArgumentNullException(nameof(context));

var a = context.Require<bool>("a");
        var operation = node.GetString("op", "and").Trim().ToLowerInvariant();
        var b = operation is "and" or "or" or "xor" ? context.Require<bool>("b") : false;

        bool result;
        var usedB = true;
        switch (operation)
        {
            case "or":
                result = a || b;
                break;
            case "xor":
                result = a ^ b;
                break;
            case "and":
                result = a && b;
                break;
            case "not":
                usedB = false;
                result = !a;
                break;
            default:
                throw new InvalidOperationException($"logic.boolean operation '{operation}' is not supported.");
        }

        var invert = node.GetBool("invertResult", false);
        if (invert) result = !result;
        var simplifiedDoubleNegation = operation == "not" && invert;
        var operationApplied = simplifiedDoubleNegation ? "identity(a)" : invert ? $"NOT({operation})" : operation;
        var warnings = simplifiedDoubleNegation
            ? new[] { "logic.boolean: op=not with invertResult=true simplifies to identity(a); the double negation was removed." }
            : Array.Empty<string>();
        var diag = CoordinateValidation.Diagnostics(Type, ("a", a), ("b", operation == "not" ? "ignored" : b),
            ("op", operation), ("operationApplied", operationApplied), ("result", result), ("usesB", usedB),
            ("bIgnored", operation == "not"), ("invertResult", invert), ("simplifiedDoubleNegation", simplifiedDoubleNegation),
            ("warningCount", warnings.Length), ("warnings", warnings));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["result"] = VisionValue.Boolean(result),
                ["operationApplied"] = VisionValue.String(operationApplied),
                ["warningCount"] = VisionValue.Integer(warnings.Length),
                ["warnings"] = VisionValue.StringList(warnings),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["op"] = operation, ["a"] = a, ["result"] = result, ["usesB"] = usedB,
                ["invertResult"] = invert, ["operationApplied"] = operationApplied,
                ["simplifiedDoubleNegation"] = simplifiedDoubleNegation,
                ["warningCount"] = warnings.Length, ["warnings"] = warnings, ["diagnostics"] = diag
            }));
    }
}
