using System.Text.Json;

namespace VisionStudio.Engine.Inspection;

public sealed record MatchedPairData(
    string Id,
    double ReferenceX,
    double ReferenceY,
    double MeasuredX,
    double MeasuredY,
    double Dx,
    double Dy,
    double Distance,
    bool Ambiguous);

public sealed record AssemblyViolation(
    string RuleId,
    string RuleKind,
    string ObjectId,
    double Actual,
    double Lower,
    double Upper,
    double Deviation,
    string ReasonCode,
    string Evidence,
    bool EpsilonUsed = false);

public sealed record AssemblySkippedRule(
    string RuleId,
    string RuleKind,
    string Status,
    string MissingIds,
    string ReasonCode);

public sealed record AssemblyEvaluationResult(
    bool Pass,
    bool Review,
    string Decision,
    int FailedRuleCount,
    IReadOnlyList<AssemblyViolation> Violations,
    IReadOnlyList<AssemblySkippedRule> SkippedRules,
    IReadOnlyList<string> FailedRuleIds,
    string ReasonCode,
    bool EpsilonUsed);

public static class AssemblyRuleEvaluator
{
    private const double FloatEpsilon = 1e-12;

    public static AssemblyEvaluationResult Evaluate(
        CompiledAssemblyRuleSet ruleSet,
        string pairsJson,
        string? unmatchedReferenceJson,
        string? unmatchedDetectedJson,
        bool assignmentValid,
        bool ambiguous,
        string? upstreamReason = null)
    {
        if (!assignmentValid)
        {
            return new AssemblyEvaluationResult(
                Pass: false,
                Review: true,
                Decision: "REVIEW",
                FailedRuleCount: 0,
                Violations: [],
                SkippedRules: ruleSet.Rules.Select(r => new AssemblySkippedRule(
                    r.Id, r.Kind.ToString(), "skippedUpstreamInvalid", "", upstreamReason ?? "assignment-invalid")).ToArray(),
                FailedRuleIds: [],
                ReasonCode: string.IsNullOrWhiteSpace(upstreamReason) ? "upstream-invalid" : upstreamReason,
                EpsilonUsed: false);
        }

        var (pairsFrame, pairsUnit, pairs) = ParsePairs(pairsJson);
        if (!string.IsNullOrWhiteSpace(pairsUnit) && !string.Equals(pairsUnit, ruleSet.Unit, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Unit mismatch: rules='{ruleSet.Unit}', pairs='{pairsUnit}'.");
        if (!string.IsNullOrWhiteSpace(pairsFrame) && !string.Equals(pairsFrame, ruleSet.Frame, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Frame mismatch: rules='{ruleSet.Frame}', pairs='{pairsFrame}'.");

        var missingIds = ParseUnmatchedReferenceIds(unmatchedReferenceJson);
        var extraCount = ParseUnmatchedDetectedCount(unmatchedDetectedJson);
        var pairMap = pairs.ToDictionary(p => p.Id, StringComparer.Ordinal);

        var violations = new List<AssemblyViolation>();
        var skipped = new List<AssemblySkippedRule>();
        var failedRuleIds = new HashSet<string>(StringComparer.Ordinal);
        var anyEpsilonUsed = false;

        foreach (var rule in ruleSet.Rules)
        {
            switch (rule.Kind)
            {
                case AssemblyRuleKind.Required:
                    foreach (var id in rule.Ids)
                    {
                        if (!pairMap.ContainsKey(id))
                        {
                            failedRuleIds.Add(rule.Id);
                            violations.Add(new AssemblyViolation(
                                rule.Id, "required", id, 0, 1, 1, 1,
                                "missing-required-part",
                                $"Required ID '{id}' is missing (unmatchedCount={missingIds.Count})."));
                        }
                    }
                    break;

                case AssemblyRuleKind.Count:
                {
                    var actual = pairs.Count;
                    var lower = rule.Exact ?? rule.Min ?? 0;
                    var upper = rule.Exact ?? rule.Max ?? double.PositiveInfinity;
                    if (actual < lower || actual > upper)
                    {
                        failedRuleIds.Add(rule.Id);
                        var dev = actual < lower ? lower - actual : actual - upper;
                        violations.Add(new AssemblyViolation(
                            rule.Id, "count", "*", actual, lower, upper, dev,
                            "count-out-of-range",
                            $"Matched count {actual} outside [{lower}, {upper}]."));
                    }
                    break;
                }

                case AssemblyRuleKind.ExtraCount:
                {
                    var lower = rule.Min ?? 0;
                    var upper = rule.Max ?? double.PositiveInfinity;
                    if (extraCount < lower || extraCount > upper)
                    {
                        failedRuleIds.Add(rule.Id);
                        var dev = extraCount < lower ? lower - extraCount : extraCount - upper;
                        violations.Add(new AssemblyViolation(
                            rule.Id, "extraCount", "*", extraCount, lower, upper, dev,
                            "extra-count-out-of-range",
                            $"Extra detection count {extraCount} outside [{lower}, {upper}]."));
                    }
                    break;
                }

                case AssemblyRuleKind.Position:
                {
                    var missingInRule = rule.Ids.Where(id => !pairMap.ContainsKey(id)).ToArray();
                    foreach (var id in rule.Ids)
                    {
                        if (!pairMap.TryGetValue(id, out var pair)) continue;
                        var maxDist = rule.MaxDistance!.Value;
                        if (pair.Distance > maxDist)
                        {
                            if (pair.Distance - maxDist <= FloatEpsilon)
                            {
                                anyEpsilonUsed = true;
                                continue;
                            }
                            failedRuleIds.Add(rule.Id);
                            violations.Add(new AssemblyViolation(
                                rule.Id, "position", id, pair.Distance, 0, maxDist, pair.Distance - maxDist,
                                "position-out-of-tolerance",
                                $"ID '{id}' deviation {pair.Distance} > maxDistance {maxDist}."));
                        }
                    }
                    if (missingInRule.Length > 0)
                    {
                        skipped.Add(new AssemblySkippedRule(
                            rule.Id, "position", "skippedDependency", string.Join(",", missingInRule),
                            "missing-dependency"));
                    }
                    break;
                }

                case AssemblyRuleKind.Distance:
                {
                    var a = rule.A!;
                    var b = rule.B!;
                    if (!pairMap.TryGetValue(a, out var pa) || !pairMap.TryGetValue(b, out var pb))
                    {
                        var missing = new List<string>(2);
                        if (pa is null) missing.Add(a);
                        if (!pairMap.ContainsKey(b)) missing.Add(b);
                        skipped.Add(new AssemblySkippedRule(
                            rule.Id, "distance", "skippedDependency", string.Join(",", missing),
                            "missing-dependency"));
                        break;
                    }

                    var actual = Math.Sqrt(Math.Pow(pb.MeasuredX - pa.MeasuredX, 2) + Math.Pow(pb.MeasuredY - pa.MeasuredY, 2));
                    var lower = rule.Nominal.HasValue ? rule.Nominal.Value - rule.Tolerance!.Value : rule.Min!.Value;
                    var upper = rule.Nominal.HasValue ? rule.Nominal.Value + rule.Tolerance!.Value : rule.Max!.Value;

                    if (actual < lower || actual > upper)
                    {
                        var gap = actual < lower ? lower - actual : actual - upper;
                        if (gap <= FloatEpsilon)
                        {
                            anyEpsilonUsed = true;
                            break;
                        }
                        failedRuleIds.Add(rule.Id);
                        violations.Add(new AssemblyViolation(
                            rule.Id, "distance", $"{a}->{b}", actual, lower, upper, gap,
                            "distance-out-of-tolerance",
                            $"Distance({a},{b})={actual} outside [{lower}, {upper}]."));
                    }
                    break;
                }

                case AssemblyRuleKind.Ordered:
                {
                    var missingInRule = rule.Ids.Where(id => !pairMap.ContainsKey(id)).ToArray();
                    if (missingInRule.Length > 0)
                    {
                        skipped.Add(new AssemblySkippedRule(
                            rule.Id, "ordered", "skippedDependency", string.Join(",", missingInRule),
                            "missing-dependency"));
                        break;
                    }

                    var coords = rule.Ids.Select(id =>
                    {
                        var p = pairMap[id];
                        return rule.Axis switch
                        {
                            "y" => p.MeasuredY,
                            "dx" => p.Dx,
                            "dy" => p.Dy,
                            _ => p.MeasuredX
                        };
                    }).ToArray();

                    var desc = rule.Direction == "desc";
                    for (var i = 0; i < coords.Length - 1; i++)
                    {
                        var ok = desc
                            ? (rule.Strict ? coords[i] > coords[i + 1] : coords[i] >= coords[i + 1])
                            : (rule.Strict ? coords[i] < coords[i + 1] : coords[i] <= coords[i + 1]);
                        if (!ok)
                        {
                            failedRuleIds.Add(rule.Id);
                            violations.Add(new AssemblyViolation(
                                rule.Id, "ordered", $"{rule.Ids[i]}->{rule.Ids[i + 1]}",
                                coords[i + 1] - coords[i], 0, 0, Math.Abs(coords[i + 1] - coords[i]),
                                "order-violated",
                                $"Order violated on axis '{rule.Axis}' ({rule.Direction}) between {rule.Ids[i]}={coords[i]} and {rule.Ids[i + 1]}={coords[i + 1]}."));
                        }
                    }
                    break;
                }

                case AssemblyRuleKind.EqualSpacing:
                {
                    var missingInRule = rule.Ids.Where(id => !pairMap.ContainsKey(id)).ToArray();
                    if (missingInRule.Length > 0)
                    {
                        skipped.Add(new AssemblySkippedRule(
                            rule.Id, "equalSpacing", "skippedDependency", string.Join(",", missingInRule),
                            "missing-dependency"));
                    }

                    // Evaluate only consecutive design neighbors where BOTH endpoints are present; never bridge across missing slots.
                    var validSpacings = new List<(string PairLabel, double Spacing)>();
                    for (var i = 0; i < rule.Ids.Count - 1; i++)
                    {
                        if (!pairMap.TryGetValue(rule.Ids[i], out var p1) || !pairMap.TryGetValue(rule.Ids[i + 1], out var p2))
                            continue;
                        var d = Math.Sqrt(Math.Pow(p2.MeasuredX - p1.MeasuredX, 2) + Math.Pow(p2.MeasuredY - p1.MeasuredY, 2));
                        validSpacings.Add(($"{rule.Ids[i]}->{rule.Ids[i + 1]}", d));
                    }

                    if (validSpacings.Count == 0) break;

                    var targetNominal = rule.Nominal ?? validSpacings.Select(s => s.Spacing).Average();
                    var tol = rule.Tolerance!.Value;
                    var lower = targetNominal - tol;
                    var upper = targetNominal + tol;

                    foreach (var (label, spacing) in validSpacings)
                    {
                        if (spacing < lower || spacing > upper)
                        {
                            var gap = spacing < lower ? lower - spacing : spacing - upper;
                            if (gap <= FloatEpsilon)
                            {
                                anyEpsilonUsed = true;
                                continue;
                            }
                            failedRuleIds.Add(rule.Id);
                            violations.Add(new AssemblyViolation(
                                rule.Id, "equalSpacing", label, spacing, lower, upper, gap,
                                "spacing-out-of-tolerance",
                                $"Spacing {label}={spacing} outside [{lower}, {upper}]."));
                        }
                    }
                    break;
                }
            }
        }

        // Decision lattice:
        // 1. Trusted mandatory failure -> NG (preserve review=true if ambiguous also occurred)
        // 2. Ambiguous or unresolved -> REVIEW
        // 3. All passed -> OK
        if (failedRuleIds.Count > 0)
        {
            return new AssemblyEvaluationResult(
                Pass: false,
                Review: ambiguous,
                Decision: "NG",
                FailedRuleCount: failedRuleIds.Count,
                Violations: violations,
                SkippedRules: skipped,
                FailedRuleIds: failedRuleIds.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
                ReasonCode: ambiguous ? "ng-with-ambiguity" : "rule-violation",
                EpsilonUsed: anyEpsilonUsed);
        }

        if (ambiguous)
        {
            return new AssemblyEvaluationResult(
                Pass: false,
                Review: true,
                Decision: "REVIEW",
                FailedRuleCount: 0,
                Violations: violations,
                SkippedRules: skipped,
                FailedRuleIds: [],
                ReasonCode: "ambiguous-assignment",
                EpsilonUsed: anyEpsilonUsed);
        }

        if (skipped.Count > 0)
        {
            return new AssemblyEvaluationResult(
                Pass: false,
                Review: true,
                Decision: "REVIEW",
                FailedRuleCount: 0,
                Violations: violations,
                SkippedRules: skipped,
                FailedRuleIds: [],
                ReasonCode: "skipped-dependency",
                EpsilonUsed: anyEpsilonUsed);
        }

        return new AssemblyEvaluationResult(
            Pass: true,
            Review: false,
            Decision: "OK",
            FailedRuleCount: 0,
            Violations: [],
            SkippedRules: [],
            FailedRuleIds: [],
            ReasonCode: "ok",
            EpsilonUsed: anyEpsilonUsed);
    }

    private static (string? Frame, string? Unit, List<MatchedPairData> Pairs) ParsePairs(string pairsJson)
    {
        using var doc = JsonDocument.Parse(pairsJson);
        var root = doc.RootElement;
        var frame = root.TryGetProperty("frame", out var fEl) && fEl.ValueKind == JsonValueKind.String ? fEl.GetString() : null;
        var unit = root.TryGetProperty("unit", out var uEl) && uEl.ValueKind == JsonValueKind.String ? uEl.GetString() : null;

        var list = new List<MatchedPairData>();
        if (root.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in itemsEl.EnumerateArray())
            {
                var id = el.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() ?? "" : "";
                var rx = el.TryGetProperty("referenceX", out var rxEl) && rxEl.TryGetDouble(out var rxv) ? rxv : 0;
                var ry = el.TryGetProperty("referenceY", out var ryEl) && ryEl.TryGetDouble(out var ryv) ? ryv : 0;
                var mx = el.TryGetProperty("measuredX", out var mxEl) && mxEl.TryGetDouble(out var mxv) ? mxv : 0;
                var my = el.TryGetProperty("measuredY", out var myEl) && myEl.TryGetDouble(out var myv) ? myv : 0;
                var dx = el.TryGetProperty("dx", out var dxEl) && dxEl.TryGetDouble(out var dxv) ? dxv : (mx - rx);
                var dy = el.TryGetProperty("dy", out var dyEl) && dyEl.TryGetDouble(out var dyv) ? dyv : (my - ry);
                var dist = el.TryGetProperty("distance", out var dEl) && dEl.TryGetDouble(out var dv) ? dv : Math.Sqrt(dx * dx + dy * dy);
                var amb = el.TryGetProperty("ambiguous", out var aEl) && aEl.ValueKind == JsonValueKind.True;
                list.Add(new MatchedPairData(id, rx, ry, mx, my, dx, dy, dist, amb));
            }
        }
        return (frame, unit, list);
    }

    private static List<string> ParseUnmatchedReferenceIds(string? json)
    {
        var ids = new List<string>();
        if (string.IsNullOrWhiteSpace(json)) return ids;
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in itemsEl.EnumerateArray())
            {
                if (el.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                    ids.Add(idEl.GetString() ?? "");
            }
        }
        return ids;
    }

    private static int ParseUnmatchedDetectedCount(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return 0;
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
            return itemsEl.GetArrayLength();
        return 0;
    }
}
