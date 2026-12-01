using System.Collections.Concurrent;

namespace VisionStudio.Engine.Runtime;

/// <summary>
/// 循环迭代 token 的唯一性守卫（2026-12-01 从 <see cref="VisionWorkflowData"/> 拆出）。
///
/// 契约只有两条，但它们是"循环不被重放"的全部依据：
/// <list type="bullet">
/// <item>循环体首节点在产生任何副作用之前登记本轮 token——重放的迭代在这里就被拒绝，
/// 而不是先写设备、再在 loopEnd 报重复；</item>
/// <item>loopEnd 必须先看到体首签发的 token 才允许落地，且同一 token 只接受一次。</item>
/// </list>
/// token = 运行 + 循环 + 代数 + 迭代号。代数由 <c>BeginLoop</c> 每次进入循环时递增，
/// 所以"外层第 2 轮里的第 1 次内层迭代"不会与首轮撞车。
///
/// 拆出来的理由：这段状态（两张 token 表）与运行态的其余部分没有交集，
/// 却和"是否允许执行副作用"直接相关，值得单独审查与测试。
/// </summary>
internal sealed class LoopIterationGuard(Func<string?> runId, Func<string, int> generation)
{
    private readonly ConcurrentDictionary<string, bool> _bodyStarted = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _endTokens = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>一次迭代的稳定 token：运行 + 循环 + 代数 + 迭代号。</summary>
    public string Token(string loopNodeId, int iteration)
        => $"{runId() ?? "run"}:{loopNodeId}:{generation(loopNodeId)}:{iteration}";

    /// <summary>循环体首节点登记本轮 token；重复登记说明迭代被重放，直接失败。</summary>
    public void EnterBody(string loopNodeId, int iteration)
    {
        var token = Token(loopNodeId, iteration);
        if (!_bodyStarted.TryAdd(token, true))
            throw new InvalidOperationException(
                $"Loop '{loopNodeId}' iteration {iteration} was replayed: the body-start token '{token}' was already consumed; no body node was executed.");
    }

    /// <summary>loopEnd 登记；无体首 token 或重复到达都拒绝。</summary>
    public string RegisterEnd(string loopNodeId, int iteration)
    {
        var token = Token(loopNodeId, iteration);
        if (!_bodyStarted.ContainsKey(token))
            throw new InvalidOperationException(
                $"flow.loopEnd '{loopNodeId}' iteration {iteration} has no body-start token; the loop body entry did not execute this iteration.");
        if (!_endTokens.TryAdd(token, loopNodeId))
            throw new InvalidOperationException(
                $"flow.loopEnd '{loopNodeId}' received a replayed iteration token '{token}'; the loop body must not re-enter a completed iteration.");
        return token;
    }
}
