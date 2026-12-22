using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine;

namespace VisionStudio.Api.Shadow;

/// <summary>
/// 影子运行安全守卫：
/// 候选配方只能读取图像与计算结果，严格禁止执行 PLC 写入、机器人运动和其他外部生产设备动作。
/// </summary>
public static class ShadowExecutionGuard
{
    public static IReadOnlyList<string> FindSideEffectNodes(WorkflowDefinition workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        return workflow.Nodes
            .Where(IsForbiddenSideEffectNode)
            .Select(n => $"{n.Id} ({n.Type})")
            .ToArray();
    }

    public static void ValidateReadOnlyOrThrow(WorkflowDefinition workflow)
    {
        var forbidden = FindSideEffectNodes(workflow);
        if (forbidden.Count > 0)
        {
            throw new ApiConflictException(
                $"Shadow Mode 禁止候选配方包含外部设备动作（PLC/机器人/相机触发）：{string.Join("，", forbidden)}。");
        }
    }

    public static bool IsForbiddenSideEffectNode(NodeDefinition node)
    {
        var type = (node.Type ?? string.Empty).Trim().ToLowerInvariant();
        if (type.StartsWith("device.", StringComparison.Ordinal)) return true;
        if (type.StartsWith("plc.", StringComparison.Ordinal)) return true;
        if (type.StartsWith("robot.", StringComparison.Ordinal)) return true;
        if (type is "camera.trigger" or "camera.setExposure" or "camera.setGain" or "io.write") return true;
        return false;
    }
}
