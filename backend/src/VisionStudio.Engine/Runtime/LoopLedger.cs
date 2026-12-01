using System.Collections.Concurrent;
using System.Diagnostics;

namespace VisionStudio.Engine.Runtime;

/// <summary>
/// 通用循环（flow.while / flow.repeat / flow.break）的运行台账，2026-12-01 从
/// <see cref="VisionWorkflowData"/> 拆出。
///
/// 拆出理由：主类此前同时持有分支、switch、循环、try、forEach、merge 六套状态，
/// 1079 行里 27 个 <see cref="ConcurrentDictionary{TKey,TValue}"/>。循环这一套独占 12 个字典，
/// 是其中最独立的一块——读写都集中在 BeginLoop / loopEnd / 条件采样这几个点上，不与其他账本交叉。
///
/// 刻意不搬的边界：
/// <list type="bullet">
/// <item>forEach 失败台账与 merge 重放标志留在主类；<see cref="VisionWorkflowData.BeginLoop"/>
///   的 forEach 分支也留在主类，因为它同时操作两套状态。</item>
/// <item>节点执行计数留在主类。条件采样需要读它，但本类只接收调用方传入的当前计数值，
///   避免为了一行比较把全局计数也拖进来。</item>
/// </list>
///
/// 对外契约不变：主类保留原属性名（LoopConditions / LoopBreaks / ...），因为
/// VisionWorkflowCompiler.Structured 生成的 Condition 表达式是字符串
/// <c>data.LoopConditions[id] &amp;&amp; data.LoopBreaks[id] == false</c>，
/// 运行期按名字取值，改名会静默失效而不是编译报错。
/// </summary>
public sealed class LoopLedger
{
    private readonly Func<WorkflowDefinition> _definition;

    private readonly ConcurrentDictionary<string, bool> _conditions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _breaks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (int Generation, string? Code, string? Reason)> _breakReasons =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _counters = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _totals = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _kinds = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _conditionStartCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _generations = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<LoopConditionSample>> _conditionSamples =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _startTicks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _lastEndTicks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<double>> _iterationTimings =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly LoopIterationGuard _tokens;

    private Dictionary<string, string>? _bodyEntries;
    private readonly object _entryGate = new();

    public LoopLedger(Func<string?> runId, Func<WorkflowDefinition> definition)
    {
        _definition = definition;
        // 迭代 token 需要"运行 + 循环 + 代数 + 迭代号"，代数读写都在本类内部，闭环。
        _tokens = new LoopIterationGuard(runId, Generation);
    }

    /// <summary>
    /// 循环条件槽。编译期把 flow.while 编译成 Workflow Core 的 While 原语，Condition 表达式为
    /// <c>data.LoopConditions[id] &amp;&amp; data.LoopBreaks[id] == false &amp;&amp; 迭代预算</c>；
    /// 每轮循环体末尾由采样步写入本轮条件，因此 Condition 每轮都会被重新求值。
    /// </summary>
    public IReadOnlyDictionary<string, bool> Conditions => _conditions;

    /// <summary>中断标志：flow.break 置位后，本轮剩余步骤被跳过，下一轮条件求值直接失败从而退出循环。</summary>
    public IReadOnlyDictionary<string, bool> Breaks => _breaks;

    public IReadOnlyDictionary<string, int> Counters => _counters;

    public IReadOnlyDictionary<string, int> Totals => _totals;

    /// <summary>循环种类（while / repeat），仅用于诊断与追溯。</summary>
    public IReadOnlyDictionary<string, string> Kinds => _kinds;

    /// <summary>Definition 变更后循环体入口表必须重建（边集合变了）。</summary>
    public void InvalidateBodyEntries() => Volatile.Write(ref _bodyEntries, null);

    /// <summary>
    /// 循环开始前重置状态。条件槽初始为 true —— flow.while 是 **do-while** 语义
    /// （先执行循环体再判断），这与"先拍一次、不 OK 就重拍"的产线用法一致，
    /// 也避开了"条件来自循环体、首轮却还没有值"的求值死区。
    /// </summary>
    public void Begin(string nodeId, string kind, int total)
    {
        _kinds[nodeId] = kind;
        _conditions[nodeId] = true;
        _breaks[nodeId] = false;
        _breakReasons.TryRemove(nodeId, out _);
        _counters[nodeId] = 0;
        _totals[nodeId] = total;
        _conditionStartCounts.TryRemove(nodeId, out _);
        // 每次进入循环生成新的代数：嵌套循环每轮重新进入内层循环时，loopEnd 的迭代 token 必须重新唯一，
        // 否则“第 2 轮外层的第 1 次内层迭代”会被误判为重放。
        _generations.AddOrUpdate(nodeId, 1, (_, value) => value + 1);
        var started = Stopwatch.GetTimestamp();
        _startTicks[nodeId] = started;
        _lastEndTicks[nodeId] = started;
        _iterationTimings.TryRemove(nodeId, out _);
    }

    /// <summary>累计一轮循环耗时；每轮结束时由 VisionLoopStep 调用，用于逐迭代性能诊断。</summary>
    public void RecordIteration(string nodeId)
    {
        var now = Stopwatch.GetTimestamp();
        var last = _lastEndTicks.TryGetValue(nodeId, out var previous) ? previous : now;
        var elapsedMs = Stopwatch.GetElapsedTime(last, now).TotalMilliseconds;
        _iterationTimings.GetOrAdd(nodeId, _ => new ConcurrentQueue<double>()).Enqueue(elapsedMs);
        _lastEndTicks[nodeId] = now;
    }

    public double ElapsedMs(string nodeId)
        => _startTicks.TryGetValue(nodeId, out var started)
            ? Stopwatch.GetElapsedTime(started).TotalMilliseconds
            : 0;

    public IReadOnlyList<double> IterationTimings(string nodeId)
        => _iterationTimings.TryGetValue(nodeId, out var queue) ? queue.ToArray() : [];

    /// <summary>当前循环调用的代数（Begin 递增）；用于构造不会被嵌套循环误撞的迭代 token。</summary>
    public int Generation(string nodeId) => _generations.TryGetValue(nodeId, out var value) ? value : 0;

    /// <summary>一次迭代的稳定 token：运行 + 循环 + 代数 + 迭代号。语义见 <see cref="LoopIterationGuard.Token"/>。</summary>
    public string IterationToken(string loopNodeId, int iteration) => _tokens.Token(loopNodeId, iteration);

    /// <summary>
    /// 循环体首节点在产生任何副作用前登记本轮 token。LoopEnd 之后只核验这条登记：
    /// 重放的同一次迭代会在体首就被拒绝，不会先执行副作用再在 loopEnd 报重复。
    /// </summary>
    public void EnterBodyIteration(string loopNodeId, int iteration)
        => _tokens.EnterBody(loopNodeId, iteration);

    /// <summary>
    /// 登记一次 loopEnd 到达。必须先存在体首签发的 token；同一 token 第二次出现
    /// 说明旧迭代被重放，必须拒绝而不是再次进入循环体。
    /// </summary>
    public string RegisterEndToken(string loopNodeId, int iteration)
        => _tokens.RegisterEnd(loopNodeId, iteration);

    /// <summary>节点是否直接由指定循环的 body 端口进入（循环体首节点）。</summary>
    public bool IsBodyEntry(string nodeId, string loopNodeId)
    {
        var entries = Volatile.Read(ref _bodyEntries);
        if (entries is null)
        {
            lock (_entryGate)
            {
                entries = _bodyEntries ??= _definition().Edges
                    .Where(edge => WorkflowGraph.IsControlEdge(edge) &&
                                   edge.SourcePort.Equals("body", StringComparison.OrdinalIgnoreCase))
                    .GroupBy(edge => edge.TargetNodeId, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.First().SourceNodeId, StringComparer.OrdinalIgnoreCase);
            }
        }
        return entries.TryGetValue(nodeId, out var entryLoop) &&
               entryLoop.Equals(loopNodeId, StringComparison.OrdinalIgnoreCase);
    }

    public void SetCondition(string nodeId, bool condition) => _conditions[nodeId] = condition;

    public bool IsBroken(string nodeId) => _breaks.TryGetValue(nodeId, out var value) && value;

    public void SetBroken(string nodeId) => _breaks[nodeId] = true;

    /// <summary>记录 break 的原因（含代数，供 done 路径解释"这一轮为什么退出"）。</summary>
    public void SetBreakReason(string nodeId, string? code, string? reason)
        => _breakReasons[nodeId] = (Generation(nodeId), code, reason);

    /// <summary>读取 break 原因；调用方须自行核对代数（旧代数的原因不适用于新一轮）。</summary>
    public bool TryGetBreakReason(string nodeId, out (int Generation, string? Code, string? Reason) reason)
        => _breakReasons.TryGetValue(nodeId, out reason);

    public int IncrementCounter(string nodeId) => _counters.AddOrUpdate(nodeId, 1, (_, value) => value + 1);

    public int Counter(string nodeId) => _counters.TryGetValue(nodeId, out var value) ? value : 0;

    public int Total(string nodeId) => _totals.TryGetValue(nodeId, out var value) ? value : 0;

    /// <summary>条件采样起点：记录源节点此刻的执行计数，用于判定"这一轮条件是否真的重新算过"。</summary>
    public void BeginConditionSample(string loopNodeId, string sourceNodeId, long executionCount)
        => _conditionStartCounts[loopNodeId] = executionCount;

    public bool WasConditionSourceExecuted(string loopNodeId, string sourceNodeId, long currentExecutionCount)
        => _conditionStartCounts.TryGetValue(loopNodeId, out var start) && currentExecutionCount > start;

    /// <summary>记录一次 while 条件采样；迭代号采用 1 基，与 node 文档/验收口径一致。</summary>
    public void RecordConditionSample(string loopNodeId, int iteration, string sourceNodeId, string sourcePort,
        bool executed, bool? condition)
    {
        var queue = _conditionSamples.GetOrAdd(loopNodeId, _ => new ConcurrentQueue<LoopConditionSample>());
        queue.Enqueue(new LoopConditionSample(iteration, sourceNodeId, sourcePort, executed, condition));
    }

    public IReadOnlyList<LoopConditionSample> ConditionSamples(string loopNodeId)
        => _conditionSamples.TryGetValue(loopNodeId, out var queue) ? queue.ToArray() : [];
}
