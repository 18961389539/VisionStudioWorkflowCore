using WorkflowCore.Interface;
using WorkflowCore.Models;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Runtime;

/// <summary>
/// Workflow Core step for coarse orchestration nodes (camera/device/robot/control flow)
/// and conservative plugin nodes. Hot compute nodes are fused into VisionPipelineStep.
/// </summary>
public sealed class VisionNodeStep(VisionNodeRuntime nodeRuntime) : StepBodyAsync
{
    public string NodeId { get; set; } = string.Empty;
    /// <summary>Optional enclosing flow.forEach ID; body steps receive current DetectionList data via Workflow Core's item context.</summary>
    public string LoopNodeId { get; set; } = string.Empty;

    public override async Task<ExecutionResult> RunAsync(IStepExecutionContext context)
    {
        if (context.Workflow.Data is not VisionWorkflowData data)
            throw new InvalidOperationException("Workflow data is not VisionWorkflowData.");

        if (!string.IsNullOrWhiteSpace(LoopNodeId) && context.Item is VisionDetection detection)
        {
            if (!data.OutputsByNode.TryGetValue(LoopNodeId, out var previous))
                throw new InvalidOperationException($"ForEach node '{LoopNodeId}' did not publish its bounded DetectionList before body execution.");
            data.BeginForEachIteration(LoopNodeId, detection.Index);
            var current = previous.ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
            AddCurrentDetection(current, detection);
            data.OutputsByNode[LoopNodeId] = current;
        }

        // 循环体内执行的节点带上最内层循环标识与迭代号：flow.break 用它证明中断只绑定当前循环。
        var loopBound = !string.IsNullOrWhiteSpace(LoopNodeId);
        var loopIteration = loopBound
            ? context.Item is VisionDetection currentDetection ? currentDetection.Index : data.GetLoopCounter(LoopNodeId)
            : (int?)null;
        var loopTotal = loopBound
            ? data.ForEachCollections.TryGetValue(LoopNodeId, out var collection) ? collection.Count : data.GetLoopTotal(LoopNodeId)
            : (int?)null;
        var loopElapsedMs = loopBound ? data.LoopElapsedMs(LoopNodeId) : (double?)null;
        await nodeRuntime.ExecuteAsync(data, NodeId, context.CancellationToken,
            loopBound ? LoopNodeId : null,
            loopIteration,
            loopTotal,
            loopElapsedMs);

        // flow.delay 在取消时返回 cancelled=true（保留可追溯结果）；这里在下一节点前终止调度，
        // 避免“节点报告已取消、后继却继续执行”的自相矛盾。
        if (FlowSemantics.IsDelay(data.RequireNode(NodeId).Type) &&
            data.OutputsByNode.TryGetValue(NodeId, out var delayOutputs) &&
            delayOutputs.TryGetValue("cancelled", out var cancelled) && cancelled.Value is true)
            throw new OperationCanceledException("flow.delay was cancelled; the remaining steps were not executed.");
        if (FlowSemantics.IsForEach(data.RequireNode(NodeId).Type))
        {
            if (!data.OutputsByNode.TryGetValue(NodeId, out var outputs) ||
                !outputs.TryGetValue("detections", out var listValue) ||
                listValue.Type != VisionDataType.DetectionList || listValue.Value is not IReadOnlyList<VisionDetection> detections)
                throw new InvalidOperationException($"ForEach node '{NodeId}' did not publish its validated DetectionList.");
            data.ForEachCollections[NodeId] = detections;
        }

        return ExecutionResult.Next();
    }

    private static void AddCurrentDetection(IDictionary<string, VisionValue> outputs, VisionDetection detection)
    {
        outputs["index"] = VisionValue.Integer(detection.Index);
        outputs["center"] = VisionValue.Point(new VisionPoint2D(detection.Circle.X, detection.Circle.Y));
        outputs["circle"] = VisionValue.Circle(detection.Circle);
        outputs["rectangle"] = VisionValue.Rectangle(detection.BoundingBox);
        outputs["x"] = VisionValue.Double(detection.Circle.X);
        outputs["y"] = VisionValue.Double(detection.Circle.Y);
        outputs["itemValid"] = VisionValue.Boolean(true);
        if (detection.SourceIndex is { } sourceIndex)
            outputs["sourceIndex"] = VisionValue.Integer(sourceIndex);
        else
            outputs.Remove("sourceIndex");
        if (detection.Confidence is { } confidence)
            outputs["confidence"] = VisionValue.Double(confidence);
        else
            outputs.Remove("confidence");
        if (detection.ClassId is { } classId)
            outputs["classId"] = VisionValue.Integer(classId);
        else
            outputs.Remove("classId");
    }
}

/// <summary>Clears per-item ForEach outputs before the done route, so stale index/center values cannot leak.</summary>
public sealed class VisionForEachCompletionStep : StepBody
{
    public string LoopNodeId { get; set; } = string.Empty;

    public override ExecutionResult Run(IStepExecutionContext context)
    {
        if (context.Workflow.Data is not VisionWorkflowData data)
            throw new InvalidOperationException("Workflow data is not VisionWorkflowData.");
        if (string.IsNullOrWhiteSpace(LoopNodeId))
            throw new InvalidOperationException("VisionForEachCompletionStep requires LoopNodeId.");
        data.CompleteForEach(LoopNodeId);
        return ExecutionResult.Next();
    }
}

/// <summary>Runs the completion barrier for a terminal implicit parallel region without adding a visual Join node.</summary>
public sealed class VisionImplicitJoinStep : StepBody
{
    public string JoinNodeId { get; set; } = string.Empty;

    public override ExecutionResult Run(IStepExecutionContext context)
    {
        if (context.Workflow.Data is not VisionWorkflowData data)
            throw new InvalidOperationException("Workflow data is not VisionWorkflowData.");
        data.ApplyParallelJoin(JoinNodeId);
        return ExecutionResult.Next();
    }
}
