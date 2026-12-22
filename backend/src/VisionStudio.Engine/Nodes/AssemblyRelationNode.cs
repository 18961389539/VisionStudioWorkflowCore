using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Inspection;

namespace VisionStudio.Engine.Nodes;

public sealed class AssemblyRelationNode : IVisionNodeExecutor
{
    public string Type => "inspection.assemblyRelation";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context,
        NodeDefinition node,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var pairsJson = context.Require<string>("pairsJson");
        var unmatchedRefJson = context.TryGetValue("unmatchedReferenceJson", out var urVal) && urVal.Value is string urStr ? urStr : null;
        var unmatchedDetJson = context.TryGetValue("unmatchedDetectedJson", out var udVal) && udVal.Value is string udStr ? udStr : null;
        var assignmentValid = context.TryGetValue("assignmentValid", out var avVal) && avVal.Value is bool avBool
            ? avBool
            : node.GetBool("assignmentValid", true);
        var ambiguous = context.TryGetValue("ambiguous", out var ambVal) && ambVal.Value is bool ambBool
            ? ambBool
            : node.GetBool("ambiguous", false);
        var upstreamReason = context.TryGetValue("reason", out var rVal) && rVal.Value is string rStr ? rStr : null;

        var rulesJson = context.TryGetValue("rulesJson", out var rulesVal) && rulesVal.Value is string rulesStr && !string.IsNullOrWhiteSpace(rulesStr)
            ? rulesStr
            : node.GetString("rulesJson", "");
        var referenceJson = context.TryGetValue("referenceJson", out var refVal) && refVal.Value is string refStr && !string.IsNullOrWhiteSpace(refStr)
            ? refStr
            : node.GetString("referenceJson", "");

        var compileResult = AssemblyRuleCompiler.Compile(rulesJson, string.IsNullOrWhiteSpace(referenceJson) ? null : referenceJson);
        if (!compileResult.Success || compileResult.RuleSet is null)
        {
            throw new InvalidOperationException(
                "inspection.assemblyRelation rule compilation failed: " + string.Join("; ", compileResult.Errors));
        }

        var eval = AssemblyRuleEvaluator.Evaluate(
            compileResult.RuleSet,
            pairsJson,
            unmatchedRefJson,
            unmatchedDetJson,
            assignmentValid,
            ambiguous,
            upstreamReason);

        var failedRulesJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            items = eval.FailedRuleIds
        });
        var skippedRulesJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            items = eval.SkippedRules
        });
        var violationsJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            items = eval.Violations
        });

        var diagnostics = CoordinateValidation.Diagnostics(
            Type,
            ("decision", eval.Decision),
            ("pass", eval.Pass),
            ("review", eval.Review),
            ("failedRuleCount", eval.FailedRuleCount),
            ("skippedRuleCount", eval.SkippedRules.Count),
            ("reasonCode", eval.ReasonCode),
            ("epsilonUsed", eval.EpsilonUsed),
            ("ruleVersion", compileResult.RuleSet.RuleVersion),
            ("referenceVersion", compileResult.RuleSet.ReferenceVersion),
            ("frame", compileResult.RuleSet.Frame),
            ("unit", compileResult.RuleSet.Unit));

        var outputs = new Dictionary<string, VisionValue>
        {
            ["pass"] = VisionValue.Boolean(eval.Pass),
            ["review"] = VisionValue.Boolean(eval.Review),
            ["decision"] = VisionValue.String(eval.Decision),
            ["failedRuleCount"] = VisionValue.Integer(eval.FailedRuleCount),
            ["failedRulesJson"] = VisionValue.String(failedRulesJson),
            ["skippedRulesJson"] = VisionValue.String(skippedRulesJson),
            ["violationsJson"] = VisionValue.String(violationsJson),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };

        var summary = new Dictionary<string, object?>
        {
            ["decision"] = eval.Decision,
            ["pass"] = eval.Pass,
            ["review"] = eval.Review,
            ["failedRuleCount"] = eval.FailedRuleCount,
            ["skippedRuleCount"] = eval.SkippedRules.Count,
            ["reasonCode"] = eval.ReasonCode
        };

        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
    }
}
