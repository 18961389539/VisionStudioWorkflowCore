using System.Text;
using System.Text.Json;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Api.Hosting;

/// <summary>一条带全局单调序号的 WAL 记录（序号用于区分快照已包含的旧记录）。</summary>
public sealed record RunCounterWalEntry(long Sequence, RunCounterWalRecord Record);

/// <summary>WAL 读取结果；TornTail 表示文件末尾存在被中断写坏的残行（已忽略）。</summary>
public sealed record RunCounterWalLoadResult(IReadOnlyList<RunCounterWalEntry> Entries, bool TornTail)
{
    public static RunCounterWalLoadResult Empty { get; } = new([], false);
}

/// <summary>
/// value.counter 写前日志（durability=wal）的宿主实现：追加行写入 + Flush(true) 刷盘，
/// 快照成功写盘后按快照中的 LastWalSequence 压缩日志，启动时由 RunCounterPersistence 重放。
///
/// 并发：节点先持计数器状态锁再进入 Append 的 _gate（顺序：state → wal）；
/// 持久化层只在快照落盘后进入 Compact（只拿 _gate，不再拿 state 锁），因此不会与节点互锁。
/// </summary>
public sealed class RunCounterWal : IRunCounterWal, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _path;
    private readonly object _gate = new();
    private readonly List<RunCounterWalEntry> _entries = [];
    private FileStream? _stream;
    private bool _loaded;
    private bool _tornTail;
    private long _sequence;
    private int _disposed;

    public RunCounterWal(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
    }

    public string FilePath => _path;

    public RunCounterWalAppendResult Append(RunCounterWalRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (Volatile.Read(ref _disposed) != 0)
            return new RunCounterWalAppendResult(false, 0, "wal-disposed");
        lock (_gate)
        {
            if (!_loaded) LoadCore();
            if (_tornTail)
            {
                // 上次崩溃留下残行：先修复成只含完整记录的文件，否则新追加在残行之后，
                // 下次启动解析到残行就停，新记录永远读不回来。
                var repairError = RewriteUnsafe(_entries);
                if (repairError is not null) return new RunCounterWalAppendResult(false, _sequence, repairError);
                _tornTail = false;
            }
            var nextSequence = _sequence + 1;
            var entry = new RunCounterWalEntry(nextSequence, record);
            long startLength = -1;
            try
            {
                var directory = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                if (_stream is null)
                {
                    _stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
                }
                startLength = _stream.Position;
                var line = JsonSerializer.Serialize(entry, JsonOptions) + "\n";
                var bytes = Encoding.UTF8.GetBytes(line);
                _stream.Write(bytes, 0, bytes.Length);
                _stream.Flush(flushToDisk: true);
                _sequence = nextSequence;
                _entries.Add(entry);
                return new RunCounterWalAppendResult(true, nextSequence, null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // 尽力截掉本次写了一半的残行，避免后续追加接到损坏行后面让重放提前停止。
                try
                {
                    if (_stream is not null && startLength >= 0)
                    {
                        _stream.SetLength(startLength);
                        _stream.Flush(flushToDisk: true);
                    }
                }
                catch (Exception trimError) when (trimError is IOException or UnauthorizedAccessException or ObjectDisposedException)
                {
                    // 截断失败时关闭流；下一次追加会重新打开，残行由启动重放的 TornTail 路径处理。
                }
                try { _stream?.Dispose(); } catch (Exception disposeError) when (disposeError is IOException or ObjectDisposedException) { }
                _stream = null;
                return new RunCounterWalAppendResult(false, _sequence, ex.Message);
            }
        }
    }

    /// <summary>读取当前 WAL 文件（不移动内存中的序列；重复调用返回同一批已加载记录）。</summary>
    public RunCounterWalLoadResult LoadEntries()
    {
        lock (_gate)
        {
            if (!_loaded) LoadCore();
            return new RunCounterWalLoadResult(_entries.ToArray(), _tornTail);
        }
    }

    /// <summary>
    /// 保证下一个分配的序号大于给定值（启动时用快照里的最大 LastWalSequence 播种，
    /// 防止 WAL 被压缩清空后重启从 1 开始、新记录反而小于快照序号而被重放逻辑忽略）。
    /// </summary>
    public void EnsureSequenceAtLeast(long sequence)
    {
        lock (_gate)
        {
            if (sequence > _sequence) _sequence = sequence;
        }
    }

    /// <summary>
    /// 快照成功落盘后压缩 WAL：只保留快照未覆盖的记录（seq &gt; 对应计数器的 LastWalSequence）。
    /// baseline 为写入快照的全部计数器；removed 为启动保留期回收掉的旧计数器，其旧 WAL 记录一并淘汰。
    /// 返回 null 表示成功，否则返回错误文本（不影响快照本身已持久化的事实）。
    /// </summary>
    public string? Compact(IReadOnlyList<RunCounterSnapshot> baseline, IReadOnlyList<RunCounterSnapshot>? removed = null)
    {
        lock (_gate)
        {
            if (!_loaded) LoadCore();
            var thresholds = new Dictionary<(string Scope, string CounterId), long>();
            foreach (var snapshot in baseline)
                thresholds[(snapshot.Scope, snapshot.CounterId)] = snapshot.LastWalSequence;
            if (removed is not null)
                foreach (var snapshot in removed)
                {
                    var key = (snapshot.Scope, snapshot.CounterId);
                    if (!thresholds.ContainsKey(key)) thresholds[key] = snapshot.LastWalSequence;
                }

            var kept = new List<RunCounterWalEntry>();
            foreach (var entry in _entries)
            {
                var record = entry.Record;
                var key = (record.Scope, record.CounterId);
                if (thresholds.TryGetValue(key, out var lastSequence) && entry.Sequence <= lastSequence) continue;
                kept.Add(entry);
            }

            var error = RewriteUnsafe(kept);
            if (error is not null) return error;
            _entries.Clear();
            _entries.AddRange(kept);
            _tornTail = false;
            return null;
        }
    }

    private string? RewriteUnsafe(IReadOnlyList<RunCounterWalEntry> entries)
    {
        CloseStreamUnsafe();
        try
        {
            if (entries.Count == 0)
            {
                if (File.Exists(_path)) File.Delete(_path);
                return null;
            }
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var temporary = $"{_path}.{Environment.ProcessId:x}.{Guid.NewGuid():n}.tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    foreach (var entry in entries)
                    {
                        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entry, JsonOptions) + "\n");
                        stream.Write(bytes, 0, bytes.Length);
                    }
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, _path, overwrite: true);
                return null;
            }
            catch
            {
                try
                {
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                    // 原始异常更有诊断价值，清理失败不覆盖它。
                }
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    private void LoadCore()
    {
        _loaded = true;
        _entries.Clear();
        _tornTail = false;
        var maxSequence = _sequence;
        if (!File.Exists(_path))
        {
            _sequence = maxSequence;
            return;
        }
        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                RunCounterWalEntry? entry;
                try
                {
                    entry = JsonSerializer.Deserialize<RunCounterWalEntry>(line, JsonOptions);
                }
                catch (JsonException)
                {
                    // 断电时最后一行可能只写了一半：停在残行，前面的完整记录仍然有效。
                    _tornTail = true;
                    break;
                }
                if (entry is null || entry.Sequence <= 0 || entry.Record is null
                    || string.IsNullOrWhiteSpace(entry.Record.Scope) || string.IsNullOrWhiteSpace(entry.Record.CounterId))
                {
                    _tornTail = true;
                    break;
                }
                _entries.Add(entry);
                if (entry.Sequence > maxSequence) maxSequence = entry.Sequence;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 读日志失败不能阻断启动：按已读到的条目继续，后续追加会重试打开文件。
            _tornTail = true;
        }
        _sequence = maxSequence;
    }

    private void CloseStreamUnsafe()
    {
        if (_stream is null) return;
        try { _stream.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        _stream = null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_gate)
        {
            CloseStreamUnsafe();
        }
    }
}
