namespace VisionStudio.Engine.Runtime;

/// <summary>
/// 计数器写前日志（WAL）记录：一次计数变更后的绝对状态。绝对状态让重放幂等：
/// 同一序号区间重放多次结果一致，快照与 WAL 之间不需要额外的事务协调。
/// </summary>
public sealed record RunCounterWalRecord(
    string Scope,
    string CounterId,
    long Count,
    long Total,
    long Pass,
    long Fail,
    DateTimeOffset LastTouchedAt);

/// <summary>一次 WAL 追加的结果；Persisted=false 时 Error 说明原因且序号保持上一次有效值。</summary>
public sealed record RunCounterWalAppendResult(bool Persisted, long Sequence, string? Error);

/// <summary>
/// value.counter 的写前日志端口（durability=wal）。节点在更新内存计数前先把变更追加到日志并刷盘，
/// 把掉电丢计数的窗口从"周期快照间隔"压到"单次事件"。宿主实现负责持久化、序号分配与启动重放。
/// </summary>
public interface IRunCounterWal
{
    RunCounterWalAppendResult Append(RunCounterWalRecord record);
}
