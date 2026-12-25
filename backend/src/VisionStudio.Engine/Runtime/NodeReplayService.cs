using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Runtime;

/// <summary>
/// Handles loop iteration replay protection, flow.try retry/replay execution, and flow control-plane semantics.
/// </summary>
public sealed class NodeReplayService
{
    internal readonly record struct FlowSemanticContext(
        VisionWorkflowData Data,
        NodeDefinition Node,
        NodeExecutorResult Result,
        IReadOnlyDictionary<string, object?> Summary,
        double ElapsedMs,
        string? EnclosingLoopId,
        int? LoopIteration,
        int? LoopTotal);

    internal static void GuardLoopBodyEntry(VisionWorkflowData data, string nodeId, string? enclosingLoopId, int? loopIteration)
    {
        // 循环体首节点在产生任何副作用前消费本轮 token：重放的迭代在这里就被拒绝，
        // 而不是先执行设备/写文件等副作用再在 loopEnd 报重复。
        if (enclosingLoopId is not null && loopIteration is { } bodyIteration &&
            data.IsLoopBodyEntry(nodeId, enclosingLoopId))
            data.EnterLoopBodyIteration(enclosingLoopId, bodyIteration);
    }

    internal static async ValueTask<NodeExecutorResult> ExecuteTryBodyAsync(
        VisionWorkflowData data,
        NodeDefinition node,
        NodeExecutorResult marker,
        CancellationToken cancellationToken,
        Func<string, CancellationToken, ValueTask<VisionNodeRuntimeOutcome>> executeNodeAsync)
    {
        var started = Stopwatch.GetTimestamp();
        var failurePolicy = ResultFileWriter.Choice(node, "failurePolicy", "route", "route", "rethrow");
        var captureStack = node.GetBool("captureStack", false);
        var body = data.GetTryBodyNodeIds(node.Id);
        if (body.Count == 0) throw new InvalidOperationException($"Try '{node.Id}' body must not be empty.");
        var retryEligibility = data.RetryEligibilityFor(node.Id);
        var requestedRetries = node.GetInt("maxRetries", 0);
        // 非确定性/带动作 body 只执行一次：资格仍要可观察（retryable=false），但不能重复产生副作用。
        var maxRetries = retryEligibility.Retryable ? requestedRetries : 0;
        var retryDelayMs = node.GetInt("retryDelayMs", 100);
        var maxRetryDelayMs = node.GetInt("maxRetryDelayMs", 60000);
        var backoff = ResultFileWriter.Choice(node, "backoff", "fixed", "fixed", "exponential");
        var retryOnExceptions = (node.GetString("retryOnExceptions", string.Empty) ?? string.Empty)
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToArray();
        if (requestedRetries is < 0 or > 3 || retryDelayMs is < 0 or > 5000 || maxRetryDelayMs is < 0 or > 60000)
            throw new InvalidOperationException($"Try '{node.Id}' retry settings exceed supported bounds (maxRetries 0-3, retryDelayMs 0-5000, maxRetryDelayMs 0-60000).");
        if (retryOnExceptions.Length > 16 || retryOnExceptions.Any(name => name.Length > 128))
            throw new InvalidOperationException("flow.try retryOnExceptions accepts at most 16 exception names, each up to 128 characters.");

        Exception? lastError = null;
        var attempts = 0;
        var succeeded = false;
        var hadHandledFailures = false;
        var attemptTimings = new List<object>();
        for (var attempt = 1; attempt <= maxRetries + 1; attempt++)
        {
            attempts = attempt;
            var attemptStarted = Stopwatch.GetTimestamp();
            data.BeginTryAttempt(node.Id, attempt, body);
            var attemptedNodeId = node.Id;
            try
            {
                var skippedNodeId = (string?)null;
                foreach (var bodyNodeId in body)
                {
                    attemptedNodeId = bodyNodeId;
                    cancellationToken.ThrowIfCancellationRequested();
                    var outcome = await executeNodeAsync(bodyNodeId, cancellationToken).ConfigureAwait(false);
                    if (outcome != VisionNodeRuntimeOutcome.Executed)
                    {
                        skippedNodeId = bodyNodeId;
                        break;
                    }
                    if (data.Halted) break;
                    if (node.GetBool("failOnWarning", false) && data.OutputsByNode.TryGetValue(bodyNodeId, out var bodyOutputs)
                        && bodyOutputs.TryGetValue("warningCount", out var warning) && Convert.ToDouble(warning.Value) > 0)
                        throw new InvalidOperationException($"Try body node '{bodyNodeId}' produced warnings.");
                }
                if (skippedNodeId is not null)
                    throw new InvalidOperationException(
                        $"flow.try.body-skipped: body node '{skippedNodeId}' did not execute (skipped or halted); a Try body only succeeds when every node executed. Partial outputs are discarded.");
                succeeded = !data.Halted;
                lastError = null;
                attemptTimings.Add(new
                {
                    attempt,
                    elapsedMs = Math.Round(Stopwatch.GetElapsedTime(attemptStarted).TotalMilliseconds, 3),
                    success = true,
                    failureCode = (string?)null
                });
                break;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                data.ClearTryBodyOutputs(body);
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                hadHandledFailures = true;
                data.ClearHandledTryError(attemptedNodeId, ex);
                var failureCode = ex.GetType().Name;
                attemptTimings.Add(new
                {
                    attempt,
                    elapsedMs = Math.Round(Stopwatch.GetElapsedTime(attemptStarted).TotalMilliseconds, 3),
                    success = false,
                    failureCode
                });
                if (ex is OperationCanceledException || attempt > maxRetries) break;
                if (retryOnExceptions.Length > 0 && !retryOnExceptions.Any(name =>
                        failureCode.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                        ex.GetType().FullName?.Equals(name, StringComparison.OrdinalIgnoreCase) == true ||
                        ex.GetType().FullName?.EndsWith("." + name, StringComparison.OrdinalIgnoreCase) == true))
                    break;
                var delayMs = backoff == "exponential"
                    ? Math.Min(maxRetryDelayMs <= 0 ? 60000 : maxRetryDelayMs, retryDelayMs * Math.Pow(2, attempt - 1))
                    : retryDelayMs;
                if (delayMs > 0)
                    await Task.Delay((int)Math.Round(delayMs), cancellationToken).ConfigureAwait(false);
            }
            finally { data.EndTryAttempt(); }
        }

        if (!succeeded) data.ClearTryBodyOutputs(body);
        var errorText = lastError?.Message ?? string.Empty;
        data.SetTryOutcome(node.Id, succeeded, errorText, attempts);
        var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var stackTrace = captureStack && lastError is not null ? lastError.ToString() : null;
        if (stackTrace?.Length > 65536) stackTrace = stackTrace[..65536];
        var attemptTimingsJson = JsonSerializer.Serialize(attemptTimings);
        var diagnostics = CoordinateValidation.Diagnostics(node.Type, ("succeeded", succeeded), ("error", errorText),
            ("attempts", attempts), ("retried", attempts > 1), ("elapsedMs", elapsedMs), ("failurePolicy", failurePolicy),
            ("retryable", retryEligibility.Retryable), ("retryableReason", retryEligibility.Reason),
            ("retriesRequested", requestedRetries), ("retriesEffective", maxRetries), ("backoff", backoff),
            ("maxRetryDelayMs", maxRetryDelayMs), ("retryOnExceptions", retryOnExceptions),
            ("attemptTimingsJson", attemptTimingsJson), ("stackTrace", stackTrace));
        if (!succeeded && failurePolicy == "rethrow" && lastError is not null)
            ExceptionDispatchInfo.Capture(lastError).Throw();
        var outputs = new Dictionary<string, VisionValue>(marker.Outputs)
        {
            ["succeeded"] = VisionValue.Boolean(succeeded),
            ["errorMessage"] = VisionValue.String(errorText),
            ["attempts"] = VisionValue.Integer(attempts),
            ["retried"] = VisionValue.Boolean(attempts > 1),
            ["retryable"] = VisionValue.Boolean(retryEligibility.Retryable),
            ["retryableReason"] = VisionValue.String(retryEligibility.Reason),
            ["backoff"] = VisionValue.String(backoff),
            ["attemptTimingsJson"] = VisionValue.String(attemptTimingsJson),
            ["elapsedMs"] = VisionValue.Double(elapsedMs),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        return new NodeExecutorResult(outputs, new Dictionary<string, object?>(marker.Summary)
        {
            ["succeeded"] = succeeded,
            ["error"] = errorText,
            ["attempts"] = attempts,
            ["handled"] = hadHandledFailures,
            ["elapsedMs"] = elapsedMs,
            ["retried"] = attempts > 1,
            ["retryable"] = retryEligibility.Retryable,
            ["retryableReason"] = retryEligibility.Reason,
            ["retriesRequested"] = requestedRetries,
            ["retriesEffective"] = maxRetries,
            ["backoff"] = backoff,
            ["attemptTimingsJson"] = attemptTimingsJson,
            ["diagnostics"] = diagnostics
        });
    }

    internal static FlowSemanticContext ApplyFlowSemantics(FlowSemanticContext context)
    {
        context = ApplyConditional(context);
        context = ApplySwitch(context);
        context = ApplyParallel(context);
        context = ApplyLoopStart(context);
        context = ApplyLoopEnd(context);
        context = ApplyResult(context);
        context = ApplyJoin(context);
        context = ApplyMerge(context);
        return context;
    }

    private static FlowSemanticContext ApplyConditional(FlowSemanticContext context)
    {
        var data = context.Data;
        var node = context.Node;
        if (!FlowSemantics.IsConditional(node.Type) ||
            !context.Result.Outputs.TryGetValue("condition", out var condition) ||
            condition.Type != VisionDataType.Boolean || condition.Value is not bool branchCondition)
            return context;

        data.SetBranchCondition(node.Id, branchCondition, node.Type);
        if (data.IncomingDataEdges(node.Id).FirstOrDefault(edge =>
                edge.TargetPort.Equals("condition", StringComparison.OrdinalIgnoreCase)) is not { } conditionEdge)
            return context;
        return context with
        {
            Summary = new Dictionary<string, object?>(context.Summary) { ["conditionSource"] = conditionEdge.SourceNodeId }
        };
    }

    private static FlowSemanticContext ApplySwitch(FlowSemanticContext context)
    {
        if (!FlowSemantics.IsSwitch(context.Node.Type) ||
            !context.Result.Outputs.TryGetValue("selected", out var selected) ||
            selected.Type != VisionDataType.String || selected.Value is not string selectedBranch)
            return context;

        context.Data.SetSwitchSelection(context.Node.Id, selectedBranch);
        return context;
    }

    private static FlowSemanticContext ApplyParallel(FlowSemanticContext context)
    {
        var data = context.Data;
        var node = context.Node;
        if (FlowSemantics.IsParallel(node.Type))
        {
            var (branchLabels, branchTimeoutMs) = ParallelMarkerNode.ReadConfiguration(node);
            data.ConfigureParallelBranches(node.Id, branchLabels, branchTimeoutMs);
            data.MarkParallelBranches(node.Id);
        }
        else if (data.IsParallelRegionEntry(node.Id))
        {
            data.BeginParallelRegion(node.Id);
        }
        return context;
    }

    private static FlowSemanticContext ApplyLoopStart(FlowSemanticContext context)
    {
        var data = context.Data;
        var node = context.Node;
        var result = context.Result;
        if (FlowSemantics.IsWhile(node.Type))
        {
            data.BeginLoop(node.Id, "while", node.GetInt("maxIterations", 100));
        }
        else if (FlowSemantics.IsRepeat(node.Type))
        {
            if (!result.Outputs.TryGetValue("total", out var totalValue) || totalValue.Value is not long total || total is < 1)
                throw new InvalidOperationException($"flow.repeat '{node.Id}' did not publish a positive iteration total.");
            data.BeginLoop(node.Id, "repeat", (int)total);
        }
        else if (FlowSemantics.IsForEach(node.Type))
        {
            var count = result.Outputs.TryGetValue("detections", out var detections) &&
                        detections.Value is IReadOnlyList<VisionDetection> list ? list.Count : 0;
            data.BeginLoop(node.Id, "forEach", count);
        }
        return context;
    }

    private static FlowSemanticContext ApplyLoopEnd(FlowSemanticContext context)
    {
        var data = context.Data;
        var node = context.Node;
        if (!FlowSemantics.IsLoopEnd(node.Type)) return context;

        var enclosingLoopId = context.EnclosingLoopId;
        if (string.IsNullOrWhiteSpace(enclosingLoopId))
            throw new InvalidOperationException($"flow.loopEnd '{node.Id}' must execute inside a loop body.");

        var iteration = context.LoopIteration ?? data.GetLoopCounter(enclosingLoopId);
        var total = context.LoopTotal ?? data.GetLoopTotal(enclosingLoopId);
        var token = data.RegisterLoopEndToken(enclosingLoopId, iteration);
        var loopOutputs = new Dictionary<string, VisionValue>(context.Result.Outputs, StringComparer.OrdinalIgnoreCase)
        {
            ["loopId"] = VisionValue.String(enclosingLoopId),
            ["loopIteration"] = VisionValue.Integer(iteration),
            ["loopTotal"] = VisionValue.Integer(total),
            ["loopElapsedMs"] = VisionValue.Double(Math.Round(data.LoopElapsedMs(enclosingLoopId), 3)),
            ["loopToken"] = VisionValue.String(token)
        };
        data.OutputsByNode[node.Id] = loopOutputs;
        return context with { Result = context.Result with { Outputs = loopOutputs } };
    }

    private static FlowSemanticContext ApplyResult(FlowSemanticContext context)
    {
        var data = context.Data;
        var node = context.Node;
        var result = context.Result;
        if (!FlowSemantics.IsResult(node.Type)) return context;

        var resetRequested = result.Outputs.TryGetValue("resetScope", out var resetValue) && resetValue.Value is true;
        if (resetRequested) data.ResetDisposition(node.Id);
        if (!result.Outputs.TryGetValue("disposition", out var disposition) ||
            disposition.Type != VisionDataType.String || disposition.Value is not string qualityDisposition)
            return context;

        var sticky = result.Outputs.TryGetValue("sticky", out var stickyValue) && stickyValue.Value is true;
        var pass = result.Outputs.TryGetValue("pass", out var passValue) && passValue.Value is true;
        var review = result.Outputs.TryGetValue("review", out var reviewValue) && reviewValue.Value is true;
        var kind = review ? ParallelDispositionKind.Review
            : pass ? ParallelDispositionKind.Pass
            : ParallelDispositionKind.Fail;
        var contribution = data.RecordDisposition(node.Id, qualityDisposition, sticky, kind);
        var audit = new Dictionary<string, object?>(context.Summary)
        {
            [NodeSummaryKeys.DispositionScope] = contribution.ScopeId ?? "run",
            [NodeSummaryKeys.DispositionSetBy] = node.Id,
            [NodeSummaryKeys.DispositionPrevious] = contribution.PreviousDisposition
        };
        if (contribution.ScopedToBranch) audit[NodeSummaryKeys.BranchDisposition] = contribution.BranchDisposition;
        if (resetRequested) audit[NodeSummaryKeys.DispositionReset] = true;
        return context with { Summary = audit };
    }

    private static FlowSemanticContext ApplyJoin(FlowSemanticContext context)
    {
        var data = context.Data;
        var node = context.Node;
        var result = context.Result;
        if (!FlowSemantics.IsJoin(node.Type)) return context;

        var mergePolicy = ResultFileWriter.Choice(node, "mergePolicy", ParallelMergePolicies.AnyNg, ParallelMergePolicies.All);
        var quorum = node.GetInt("quorum", 0);
        if (quorum is < 0 or > 64)
            throw new InvalidOperationException($"flow.join '{node.Id}' quorum must be within 0..64 (0 = all branches).");
        var aggregation = data.ApplyParallelJoin(node.Id, mergePolicy, quorum);
        if (aggregation is null) return context;

        var completed = aggregation.BranchNames(ParallelBranchStatus.Completed);
        var failed = aggregation.BranchNames(ParallelBranchStatus.Failed);
        var cancelled = aggregation.BranchNames(ParallelBranchStatus.Cancelled);
        var missing = aggregation.BranchNames(ParallelBranchStatus.Missing);
        var branchElapsed = aggregation.BranchExecutions.Values.Select(x => x.ElapsedMs).DefaultIfEmpty(0).Max();

        var merged = new Dictionary<string, VisionValue>(result.Outputs, StringComparer.OrdinalIgnoreCase)
        {
            ["branchCount"] = VisionValue.Integer(aggregation.BranchExecutions.Count),
            ["completedBranches"] = VisionValue.StringList(completed),
            ["failedBranches"] = VisionValue.StringList(failed),
            ["cancelledBranches"] = VisionValue.StringList(cancelled),
            ["missingBranches"] = VisionValue.StringList(missing),
            ["completedCount"] = VisionValue.Integer(completed.Count),
            ["failedCount"] = VisionValue.Integer(failed.Count),
            ["cancelledCount"] = VisionValue.Integer(cancelled.Count),
            ["missingCount"] = VisionValue.Integer(missing.Count),
            ["mergePolicy"] = VisionValue.String(aggregation.Policy),
            ["policySatisfied"] = VisionValue.Boolean(aggregation.PolicySatisfied),
            ["duplicateToken"] = VisionValue.Boolean(aggregation.Duplicate),
            ["branchDispositionsJson"] = VisionValue.String(JsonSerializer.Serialize(aggregation.BranchDispositions)),
            ["branchStatesJson"] = VisionValue.String(JsonSerializer.Serialize(
                aggregation.BranchExecutions.Values
                    .OrderBy(x => x.BranchName, StringComparer.OrdinalIgnoreCase)
                    .Select(x => new
                    {
                        branch = x.BranchName,
                        x.Label,
                        x.ExecutionId,
                        status = x.Status.ToString().ToLowerInvariant(),
                        x.ElapsedMs,
                        x.Error,
                        cancellationReason = x.CancellationReason
                    }))),
            ["parallelElapsedMs"] = VisionValue.Double(branchElapsed)
        };
        if (aggregation.Aggregate is { } parallelDisposition)
            merged["parallelDisposition"] = VisionValue.String(parallelDisposition);
        data.OutputsByNode[node.Id] = merged;

        var joinSummary = new Dictionary<string, object?>(context.Summary)
        {
            [NodeSummaryKeys.BranchDispositions] = aggregation.BranchDispositions,
            [NodeSummaryKeys.BranchCompleted] = completed,
            [NodeSummaryKeys.BranchFailed] = failed,
            [NodeSummaryKeys.BranchCancelled] = cancelled,
            [NodeSummaryKeys.BranchMissing] = missing,
            [NodeSummaryKeys.MergePolicy] = aggregation.Policy,
            [NodeSummaryKeys.MergeSatisfied] = aggregation.PolicySatisfied,
            [NodeSummaryKeys.ParallelElapsedMs] = branchElapsed,
            [NodeSummaryKeys.JoinDuplicate] = aggregation.Duplicate
        };
        if (aggregation.Aggregate is { } aggregate) joinSummary[NodeSummaryKeys.ParallelDisposition] = aggregate;
        return context with { Result = result with { Outputs = merged }, Summary = joinSummary };
    }

    private static FlowSemanticContext ApplyMerge(FlowSemanticContext context)
    {
        var data = context.Data;
        var node = context.Node;
        if (!FlowSemantics.IsMerge(node.Type)) return context;

        var enclosingLoopId = context.EnclosingLoopId;
        var mergeScope = enclosingLoopId is null
            ? node.Id
            : $"{node.Id}:{enclosingLoopId}:{data.LoopGeneration(enclosingLoopId)}:{context.LoopIteration}";
        var mergeArrival = data.DescribeMergeArrival(node.Id, mergeScope);
        data.SetMergeDuplicate(node.Id, mergeArrival?.Duplicate ?? false);
        if (mergeArrival is null) return context;

        var mergeOutputs = new Dictionary<string, VisionValue>(context.Result.Outputs, StringComparer.OrdinalIgnoreCase)
        {
            ["arrivedCases"] = VisionValue.StringList(mergeArrival.ArrivedCases),
            ["missingCases"] = VisionValue.StringList(mergeArrival.MissingCases),
            ["mergePolicy"] = VisionValue.String(mergeArrival.Policy),
            ["policySatisfied"] = VisionValue.Boolean(mergeArrival.PolicySatisfied),
            ["duplicateToken"] = VisionValue.Boolean(mergeArrival.Duplicate),
            ["arrivalOrder"] = VisionValue.StringList(mergeArrival.ArrivedCases),
            ["arrivalOrderJson"] = VisionValue.String(JsonSerializer.Serialize(
                mergeArrival.ArrivedCases.Select(caseName => new { caseName, elapsedMs = Math.Round(context.ElapsedMs, 3) }))),
            ["mergeElapsedMs"] = VisionValue.Double(context.ElapsedMs)
        };
        data.OutputsByNode[node.Id] = mergeOutputs;
        var mergeSummary = new Dictionary<string, object?>(context.Summary)
        {
            [NodeSummaryKeys.MergePolicy] = mergeArrival.Policy,
            [NodeSummaryKeys.MergeSatisfied] = mergeArrival.PolicySatisfied,
            ["policySatisfied"] = mergeArrival.PolicySatisfied,
            [NodeSummaryKeys.JoinDuplicate] = mergeArrival.Duplicate,
            ["duplicateToken"] = mergeArrival.Duplicate,
            ["arrivedCases"] = mergeArrival.ArrivedCases,
            ["missingCases"] = mergeArrival.MissingCases,
            ["arrivalOrder"] = mergeArrival.ArrivedCases,
            ["mergeElapsedMs"] = context.ElapsedMs
        };
        return context with { Result = context.Result with { Outputs = mergeOutputs }, Summary = mergeSummary };
    }
}
