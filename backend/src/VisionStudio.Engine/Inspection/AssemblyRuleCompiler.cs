using System.Text.Json;

namespace VisionStudio.Engine.Inspection;

public enum AssemblyRuleKind
{
    Required,
    Count,
    ExtraCount,
    Position,
    Distance,
    Ordered,
    EqualSpacing
}

public sealed record CompiledAssemblyRule(
    string Id,
    AssemblyRuleKind Kind,
    IReadOnlyList<string> Ids,
    string? A = null,
    string? B = null,
    double? MaxDistance = null,
    double? Nominal = null,
    double? Tolerance = null,
    double? Min = null,
    double? Max = null,
    int? Exact = null,
    string? Axis = null,
    string? Direction = null,
    bool Strict = true);

public sealed record CompiledAssemblyRuleSet(
    int SchemaVersion,
    string Frame,
    string Unit,
    string RuleVersion,
    string ReferenceVersion,
    IReadOnlyList<CompiledAssemblyRule> Rules);

public sealed record AssemblyRuleCompileResult(
    bool Success,
    CompiledAssemblyRuleSet? RuleSet,
    IReadOnlyList<string> Errors);

public static class AssemblyRuleCompiler
{
    private static readonly HashSet<string> ForbiddenScriptKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "expression", "code", "eval", "lambda", "csharp"
    };

    public static AssemblyRuleCompileResult Compile(string rulesJson, string? referenceJson = null)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(rulesJson))
        {
            errors.Add("rulesJson cannot be empty.");
            return new AssemblyRuleCompileResult(false, null, errors);
        }

        HashSet<string>? knownRefIds = null;
        string? refFrame = null;
        string? refUnit = null;
        string? refVersion = null;

        if (!string.IsNullOrWhiteSpace(referenceJson))
        {
            try
            {
                using var refDoc = JsonDocument.Parse(referenceJson);
                var refRoot = refDoc.RootElement;
                if (refRoot.TryGetProperty("frame", out var rf) && rf.ValueKind == JsonValueKind.String)
                    refFrame = rf.GetString();
                if (refRoot.TryGetProperty("unit", out var ru) && ru.ValueKind == JsonValueKind.String)
                    refUnit = ru.GetString();
                if (refRoot.TryGetProperty("version", out var rv) && rv.ValueKind == JsonValueKind.String)
                    refVersion = rv.GetString();
                if (refRoot.TryGetProperty("items", out var rItems) && rItems.ValueKind == JsonValueKind.Array)
                {
                    knownRefIds = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var item in rItems.EnumerateArray())
                    {
                        if (item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                        {
                            var id = idEl.GetString();
                            if (!string.IsNullOrWhiteSpace(id)) knownRefIds.Add(id);
                        }
                    }
                }
            }
            catch (JsonException ex)
            {
                errors.Add($"Invalid referenceJson: {ex.Message}");
                return new AssemblyRuleCompileResult(false, null, errors);
            }
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rulesJson);
        }
        catch (JsonException ex)
        {
            errors.Add($"Invalid rulesJson: {ex.Message}");
            return new AssemblyRuleCompileResult(false, null, errors);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                errors.Add("rulesJson must be a JSON object.");
                return new AssemblyRuleCompileResult(false, null, errors);
            }

            foreach (var prop in root.EnumerateObject())
            {
                if (ForbiddenScriptKeys.Contains(prop.Name))
                    errors.Add($"Arbitrary script field '{prop.Name}' is forbidden in assembly rules.");
            }

            var schemaVersion = root.TryGetProperty("schemaVersion", out var svEl) && svEl.TryGetInt32(out var sv) ? sv : 1;
            var frame = root.TryGetProperty("frame", out var fEl) && fEl.ValueKind == JsonValueKind.String ? (fEl.GetString() ?? "Workpiece").Trim() : "Workpiece";
            var unit = root.TryGetProperty("unit", out var uEl) && uEl.ValueKind == JsonValueKind.String ? (uEl.GetString() ?? "mm").Trim() : "mm";
            var ruleVersion = root.TryGetProperty("ruleVersion", out var rverEl) && rverEl.ValueKind == JsonValueKind.String ? (rverEl.GetString() ?? "1").Trim() : "1";
            var boundRefVersion = root.TryGetProperty("referenceVersion", out var bverEl) && bverEl.ValueKind == JsonValueKind.String ? (bverEl.GetString() ?? refVersion ?? "").Trim() : (refVersion ?? "");

            if (!string.IsNullOrWhiteSpace(refUnit) && !string.Equals(unit, refUnit.Trim(), StringComparison.OrdinalIgnoreCase))
                errors.Add($"Unit mismatch between rulesJson ('{unit}') and referenceJson ('{refUnit}').");
            if (!string.IsNullOrWhiteSpace(refFrame) && !string.Equals(frame, refFrame.Trim(), StringComparison.OrdinalIgnoreCase))
                errors.Add($"Frame mismatch between rulesJson ('{frame}') and referenceJson ('{refFrame}').");

            if (!root.TryGetProperty("rules", out var rulesEl) || rulesEl.ValueKind != JsonValueKind.Array)
            {
                errors.Add("rulesJson must contain a 'rules' array.");
                return new AssemblyRuleCompileResult(false, null, errors);
            }

            var seenRuleIds = new HashSet<string>(StringComparer.Ordinal);
            var compiledRules = new List<CompiledAssemblyRule>();

            foreach (var ruleEl in rulesEl.EnumerateArray())
            {
                if (ruleEl.ValueKind != JsonValueKind.Object)
                {
                    errors.Add("Each rule entry must be a JSON object.");
                    continue;
                }

                foreach (var prop in ruleEl.EnumerateObject())
                {
                    if (ForbiddenScriptKeys.Contains(prop.Name))
                        errors.Add($"Arbitrary script field '{prop.Name}' is forbidden inside a rule.");
                }

                var ruleId = ruleEl.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? (idEl.GetString() ?? "").Trim() : "";
                if (string.IsNullOrEmpty(ruleId))
                {
                    errors.Add("Rule is missing non-empty 'id'.");
                    continue;
                }
                if (!seenRuleIds.Add(ruleId))
                {
                    errors.Add($"Duplicate rule ID '{ruleId}'.");
                    continue;
                }

                var kindStr = ruleEl.TryGetProperty("kind", out var kEl) && kEl.ValueKind == JsonValueKind.String ? (kEl.GetString() ?? "").Trim().ToLowerInvariant() : "";
                AssemblyRuleKind kind;
                switch (kindStr)
                {
                    case "required": kind = AssemblyRuleKind.Required; break;
                    case "count": kind = AssemblyRuleKind.Count; break;
                    case "extracount": kind = AssemblyRuleKind.ExtraCount; break;
                    case "position": kind = AssemblyRuleKind.Position; break;
                    case "distance": kind = AssemblyRuleKind.Distance; break;
                    case "ordered": kind = AssemblyRuleKind.Ordered; break;
                    case "equalspacing": kind = AssemblyRuleKind.EqualSpacing; break;
                    default:
                        errors.Add($"Rule '{ruleId}' has unsupported kind '{kindStr}'.");
                        continue;
                }

                var ids = new List<string>();
                if (ruleEl.TryGetProperty("ids", out var idsEl) && idsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in idsEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            var val = (item.GetString() ?? "").Trim();
                            if (!string.IsNullOrEmpty(val)) ids.Add(val);
                        }
                    }
                }

                var a = ruleEl.TryGetProperty("a", out var aEl) && aEl.ValueKind == JsonValueKind.String ? aEl.GetString()?.Trim() : null;
                var b = ruleEl.TryGetProperty("b", out var bEl) && bEl.ValueKind == JsonValueKind.String ? bEl.GetString()?.Trim() : null;
                double? maxDist = ruleEl.TryGetProperty("maxDistance", out var mdEl) && mdEl.ValueKind == JsonValueKind.Number && mdEl.TryGetDouble(out var md) ? md : null;
                double? nominal = ruleEl.TryGetProperty("nominal", out var nomEl) && nomEl.ValueKind == JsonValueKind.Number && nomEl.TryGetDouble(out var nom) ? nom : null;
                if (!nominal.HasValue && ruleEl.TryGetProperty("nominalSpacing", out var nsEl) && nsEl.ValueKind == JsonValueKind.Number && nsEl.TryGetDouble(out var ns))
                    nominal = ns;
                double? tolerance = ruleEl.TryGetProperty("tolerance", out var tolEl) && tolEl.ValueKind == JsonValueKind.Number && tolEl.TryGetDouble(out var tol) ? tol : null;
                double? min = ruleEl.TryGetProperty("min", out var minEl) && minEl.ValueKind == JsonValueKind.Number && minEl.TryGetDouble(out var mn) ? mn : null;
                double? max = ruleEl.TryGetProperty("max", out var maxEl) && maxEl.ValueKind == JsonValueKind.Number && maxEl.TryGetDouble(out var mx) ? mx : null;
                int? exact = ruleEl.TryGetProperty("exact", out var exEl) && exEl.ValueKind == JsonValueKind.Number && exEl.TryGetInt32(out var ex) ? ex : null;
                var axis = ruleEl.TryGetProperty("axis", out var axEl) && axEl.ValueKind == JsonValueKind.String ? axEl.GetString()?.Trim().ToLowerInvariant() : "x";
                var direction = ruleEl.TryGetProperty("direction", out var dirEl) && dirEl.ValueKind == JsonValueKind.String ? dirEl.GetString()?.Trim().ToLowerInvariant() : "asc";
                var strict = !ruleEl.TryGetProperty("strict", out var stEl) || stEl.ValueKind != JsonValueKind.False;

                if (knownRefIds is not null)
                {
                    foreach (var id in ids)
                    {
                        if (!knownRefIds.Contains(id))
                            errors.Add($"Rule '{ruleId}' references unknown ID '{id}'.");
                    }
                    if (!string.IsNullOrEmpty(a) && !knownRefIds.Contains(a))
                        errors.Add($"Rule '{ruleId}' references unknown ID '{a}'.");
                    if (!string.IsNullOrEmpty(b) && !knownRefIds.Contains(b))
                        errors.Add($"Rule '{ruleId}' references unknown ID '{b}'.");
                }

                switch (kind)
                {
                    case AssemblyRuleKind.Required:
                        if (ids.Count == 0) errors.Add($"Rule '{ruleId}' (required) must have non-empty ids.");
                        break;
                    case AssemblyRuleKind.Count:
                        if (!min.HasValue && !max.HasValue && !exact.HasValue)
                            errors.Add($"Rule '{ruleId}' (count) requires min, max, or exact.");
                        if (min.HasValue && max.HasValue && min.Value > max.Value)
                            errors.Add($"Rule '{ruleId}' (count) has min > max.");
                        if ((min.HasValue && min.Value < 0) || (max.HasValue && max.Value < 0) || (exact.HasValue && exact.Value < 0))
                            errors.Add($"Rule '{ruleId}' (count) cannot have negative bounds.");
                        break;
                    case AssemblyRuleKind.ExtraCount:
                        if (!min.HasValue && !max.HasValue)
                            errors.Add($"Rule '{ruleId}' (extraCount) requires min or max.");
                        if (min.HasValue && max.HasValue && min.Value > max.Value)
                            errors.Add($"Rule '{ruleId}' (extraCount) has min > max.");
                        if ((min.HasValue && min.Value < 0) || (max.HasValue && max.Value < 0))
                            errors.Add($"Rule '{ruleId}' (extraCount) cannot have negative bounds.");
                        break;
                    case AssemblyRuleKind.Position:
                        if (ids.Count == 0) errors.Add($"Rule '{ruleId}' (position) must have non-empty ids.");
                        if (!maxDist.HasValue || !double.IsFinite(maxDist.Value) || maxDist.Value < 0)
                            errors.Add($"Rule '{ruleId}' (position) requires finite non-negative maxDistance.");
                        break;
                    case AssemblyRuleKind.Distance:
                        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || string.Equals(a, b, StringComparison.Ordinal))
                            errors.Add($"Rule '{ruleId}' (distance) requires two distinct IDs 'a' and 'b'.");
                        if (nominal.HasValue && tolerance.HasValue)
                        {
                            if (!double.IsFinite(nominal.Value) || nominal.Value < 0)
                                errors.Add($"Rule '{ruleId}' (distance) nominal must be finite and >= 0.");
                            if (!double.IsFinite(tolerance.Value) || tolerance.Value < 0)
                                errors.Add($"Rule '{ruleId}' (distance) tolerance must be finite and >= 0.");
                        }
                        else if (min.HasValue && max.HasValue)
                        {
                            if (!double.IsFinite(min.Value) || !double.IsFinite(max.Value) || min.Value > max.Value || min.Value < 0)
                                errors.Add($"Rule '{ruleId}' (distance) has invalid min/max bounds.");
                        }
                        else
                        {
                            errors.Add($"Rule '{ruleId}' (distance) requires nominal+tolerance or min+max.");
                        }
                        break;
                    case AssemblyRuleKind.Ordered:
                        if (ids.Count < 2) errors.Add($"Rule '{ruleId}' (ordered) requires at least 2 ids.");
                        if (axis is not ("x" or "y" or "dx" or "dy"))
                            errors.Add($"Rule '{ruleId}' (ordered) axis must be x, y, dx, or dy.");
                        if (direction is not ("asc" or "desc"))
                            errors.Add($"Rule '{ruleId}' (ordered) direction must be asc or desc.");
                        break;
                    case AssemblyRuleKind.EqualSpacing:
                        if (ids.Count < 2) errors.Add($"Rule '{ruleId}' (equalSpacing) requires at least 2 ids.");
                        if (!tolerance.HasValue || !double.IsFinite(tolerance.Value) || tolerance.Value < 0)
                            errors.Add($"Rule '{ruleId}' (equalSpacing) requires finite non-negative tolerance.");
                        if (nominal.HasValue && (!double.IsFinite(nominal.Value) || nominal.Value <= 0))
                            errors.Add($"Rule '{ruleId}' (equalSpacing) nominalSpacing must be positive.");
                        break;
                }

                compiledRules.Add(new CompiledAssemblyRule(
                    Id: ruleId,
                    Kind: kind,
                    Ids: ids,
                    A: a,
                    B: b,
                    MaxDistance: maxDist,
                    Nominal: nominal,
                    Tolerance: tolerance,
                    Min: min,
                    Max: max,
                    Exact: exact,
                    Axis: axis,
                    Direction: direction,
                    Strict: strict));
            }

            if (errors.Count > 0)
                return new AssemblyRuleCompileResult(false, null, errors);

            return new AssemblyRuleCompileResult(
                true,
                new CompiledAssemblyRuleSet(schemaVersion, frame, unit, ruleVersion, boundRefVersion, compiledRules),
                errors);
        }
    }
}
