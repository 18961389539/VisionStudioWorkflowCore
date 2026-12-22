using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine.Device;

namespace VisionStudio.Api;

public sealed record StationHandshakeStoreDocument(int SchemaVersion, Dictionary<string, VisionStationHandshakeSnapshot> Stations);

public sealed record StationHandshakePersistenceMetrics(
    long TotalWrites,
    long FailedWrites,
    long ReadOnlyQueries,
    double LastWriteDurationMs,
    double AverageWriteDurationMs,
    double MaxWriteDurationMs,
    double P95WriteDurationMs);

/// <summary>
/// Process-wide owner of persistent vision-station handshake sessions.
/// - Per-station independent lock (<see cref="StationSlot"/>) eliminates cross-station lock contention.
/// - Read-only queries (<see cref="ReadResult"/>, <see cref="List"/>, <see cref="IsLastResultAcknowledged"/>) never touch disk.
/// - Critical state transitions are persisted per-station in a SQLite WAL transaction with latency monitoring;
///   persistence failure immediately faults the affected station session to block silent duplicate device actions.
/// </summary>
public sealed class StationHandshakeService
{
    public const string PathConfigurationKey = "StationHandshake:Path";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    private sealed class StationSlot(VisionStationHandshakeSession session)
    {
        public object Sync { get; } = new();
        public VisionStationHandshakeSession Session { get; } = session;
    }

    private readonly ConcurrentDictionary<string, StationSlot> _slots = new(StringComparer.Ordinal);
    private readonly object _dbWriteSync = new();
    private readonly string _path;
    private readonly string _dbPath;
    private readonly string _connectionString;
    private readonly VisionStationHandshakeOptions _options;
    private readonly ILogger<StationHandshakeService>? _logger;
    private readonly Action<string, VisionStationHandshakeSnapshot>? _customPersist;

    private long _totalWrites;
    private long _failedWrites;
    private long _readOnlyQueries;
    private double _lastWriteMs;
    private double _maxWriteMs;
    private double _sumWriteMs;
    private readonly double[] _recentWriteMs = new double[256];
    private int _recentWriteIndex;
    private int _recentWriteCount;
    private readonly object _metricsSync = new();

    public StationHandshakeService(IWebHostEnvironment environment, IConfiguration configuration, ILogger<StationHandshakeService> logger)
        : this(ResolvePath(environment, configuration), ReadOptions(configuration), logger)
    { }

    public StationHandshakeService(
        string path,
        VisionStationHandshakeOptions? options = null,
        ILogger<StationHandshakeService>? logger = null,
        Action<string, VisionStationHandshakeSnapshot>? customPersist = null)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Station handshake store path is required.", nameof(path));
        _path = Path.GetFullPath(path);
        _dbPath = _path.EndsWith(".db", StringComparison.OrdinalIgnoreCase)
            ? _path
            : Path.ChangeExtension(_path, ".db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString();
        _options = options ?? new VisionStationHandshakeOptions();
        _logger = logger;
        _customPersist = customPersist;
        InitializeDatabase();
        Load();
    }

    public string FilePath => _path;
    public string DatabasePath => _dbPath;

    public StationHandshakePersistenceMetrics GetPersistenceMetrics()
    {
        lock (_metricsSync)
        {
            var avg = _totalWrites > 0 ? _sumWriteMs / _totalWrites : 0;
            var p95 = 0.0;
            if (_recentWriteCount > 0)
            {
                var sample = _recentWriteMs[.._recentWriteCount];
                Array.Sort(sample);
                var idx = (int)Math.Ceiling(sample.Length * 0.95) - 1;
                p95 = sample[Math.Clamp(idx, 0, sample.Length - 1)];
            }
            return new StationHandshakePersistenceMetrics(
                _totalWrites,
                _failedWrites,
                Interlocked.Read(ref _readOnlyQueries),
                _lastWriteMs,
                avg,
                _maxWriteMs,
                p95);
        }
    }

    public IReadOnlyList<VisionStationHandshakeView> List()
    {
        Interlocked.Increment(ref _readOnlyQueries);
        return _slots
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair =>
            {
                lock (pair.Value.Sync) return pair.Value.Session.Snapshot();
            })
            .ToArray();
    }

    public VisionStationHandshakeView GetSnapshot(string stationId)
    {
        var normalized = NormalizeStation(stationId);
        var slot = GetOrCreateSlot(normalized);
        lock (slot.Sync)
        {
            var before = slot.Session.Snapshot();
            var poll = slot.Session.Poll(DateTimeOffset.UtcNow);
            var after = slot.Session.Snapshot();
            if (HasPersistedChange(before, after))
            {
                _logger?.LogWarning("Station handshake '{Station}' poll: {Code} {Message}", normalized, poll.StatusCode, poll.Message);
                PersistStationLocked(normalized, slot.Session.Export());
            }
            else
            {
                Interlocked.Increment(ref _readOnlyQueries);
            }
            return after;
        }
    }

    public VisionStationHandshakeDecision ReadResult(string stationId, string cycleId)
    {
        Interlocked.Increment(ref _readOnlyQueries);
        var normalized = NormalizeStation(stationId);
        var slot = GetOrCreateSlot(normalized);
        lock (slot.Sync) return slot.Session.ReadResult(cycleId);
    }

    public VisionStationHandshakeDecision Trigger(string stationId, VisionStationCycleTicket ticket) => Mutate(stationId, session => session.Trigger(ticket));
    public VisionStationHandshakeDecision MarkFrameAcquired(string stationId, string cycleId, long frameId) => Mutate(stationId, session => session.MarkFrameAcquired(cycleId, frameId));
    public VisionStationHandshakeDecision CompleteInspection(string stationId, string cycleId, VisionStationResult result) => Mutate(stationId, session => session.CompleteInspection(cycleId, result));
    public VisionStationHandshakeDecision FailCycle(string stationId, string cycleId, string code, string? message = null) => Mutate(stationId, session => session.FailCycle(cycleId, code, message));
    public VisionStationHandshakeDecision CancelCycle(string stationId, string cycleId, string? message = null) => Mutate(stationId, session => session.CancelCycle(cycleId, message));
    public VisionStationHandshakeDecision RecordException(string stationId, string cycleId, string? message = null) => Mutate(stationId, session => session.RecordException(cycleId, message));
    public VisionStationHandshakeDecision MarkResultPublishedToPlc(string stationId, string cycleId, string? resultId = null) => Mutate(stationId, session => session.MarkResultPublishedToPlc(cycleId, resultId));
    public VisionStationHandshakeDecision AcknowledgeResult(string stationId, string cycleId, string? resultId = null) => Mutate(stationId, session => session.AcknowledgeResult(cycleId, resultId));
    public VisionStationHandshakeDecision SetRecipe(string stationId, string recipeVersion) => Mutate(stationId, session => session.SetRecipe(recipeVersion));
    public VisionStationHandshakeDecision Disconnect(string stationId, string? reason = null) => Mutate(stationId, session => session.Disconnect(reason));
    public VisionStationHandshakeDecision Reconnect(string stationId) => Mutate(stationId, session => session.Reconnect());
    public VisionStationHandshakeDecision Resync(string stationId) => Mutate(stationId, session => session.Resync());
    public VisionStationHandshakeDecision Fault(string stationId, string code, string message) => Mutate(stationId, session => session.Fault(code, message));
    public VisionStationHandshakeDecision Reset(string stationId) => Mutate(stationId, session => session.Reset());

    /// <summary>
    /// 软件重启或断线重连后判断上一次结果是否已被 PLC 确认接收（只读，不写盘）。
    /// </summary>
    public bool IsLastResultAcknowledged(
        string stationId, out string? cycleId, out string? resultId, out DateTimeOffset? ackTimestamp)
    {
        Interlocked.Increment(ref _readOnlyQueries);
        var normalized = NormalizeStation(stationId);
        var slot = GetOrCreateSlot(normalized);
        lock (slot.Sync)
        {
            var view = slot.Session.Snapshot();
            if (view.State is VisionStationHandshakeState.ResultReady or VisionStationHandshakeState.AwaitingResultAck)
            {
                cycleId = view.CurrentCycle?.CycleId;
                resultId = view.Result?.ResultId;
                ackTimestamp = null;
                return false;
            }
            if (view.LastAcknowledgedCycleId is not null)
            {
                cycleId = view.LastAcknowledgedCycleId;
                resultId = view.LastAcknowledgedResultId;
                ackTimestamp = view.LastAckTimestamp;
                return true;
            }
            cycleId = null;
            resultId = null;
            ackTimestamp = null;
            return false;
        }
    }

    private VisionStationHandshakeDecision Mutate(string stationId, Func<VisionStationHandshakeSession, VisionStationHandshakeDecision> operation)
    {
        var normalized = NormalizeStation(stationId);
        var slot = GetOrCreateSlot(normalized);
        lock (slot.Sync)
        {
            var before = slot.Session.Snapshot();
            var decision = operation(slot.Session);
            var after = slot.Session.Snapshot();
            if (!HasPersistedChange(before, after)) return decision;
            try
            {
                PersistStationLocked(normalized, slot.Session.Export());
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Station handshake '{Station}' transition {Code} could not be persisted; faulting session to block silent device actions.", normalized, decision.StatusCode);
                var faulted = slot.Session.Fault(StationHandshakeStatusCodes.Faulted, $"Handshake state persistence failed after {decision.StatusCode}: {ex.Message}");
                try { PersistStationLocked(normalized, slot.Session.Export()); }
                catch (Exception persistEx) { _logger?.LogError(persistEx, "Station handshake '{Station}' fault state could not be persisted either.", normalized); }
                return faulted;
            }
            return decision;
        }
    }

    private static bool HasPersistedChange(VisionStationHandshakeView before, VisionStationHandshakeView after)
        => before.State != after.State
            || !string.Equals(before.CurrentCycle?.CycleId, after.CurrentCycle?.CycleId, StringComparison.Ordinal)
            || !string.Equals(before.Result?.ResultId, after.Result?.ResultId, StringComparison.Ordinal)
            || !string.Equals(before.RecipeVersion, after.RecipeVersion, StringComparison.Ordinal)
            || !string.Equals(before.FaultCode, after.FaultCode, StringComparison.Ordinal)
            || before.ResultPublishedAt != after.ResultPublishedAt
            || before.LastAckTimestamp != after.LastAckTimestamp;

    private StationSlot GetOrCreateSlot(string normalizedStationId)
        => _slots.GetOrAdd(normalizedStationId, id => new StationSlot(new VisionStationHandshakeSession(_options, stationId: id)));

    private static string NormalizeStation(string stationId) => ProductionRuntimeStationIds.Normalize(stationId);

    private void InitializeDatabase()
    {
        var directory = Path.GetDirectoryName(_dbPath)!;
        Directory.CreateDirectory(directory);
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            PRAGMA busy_timeout=5000;
            CREATE TABLE IF NOT EXISTS station_handshakes (
                station_id TEXT PRIMARY KEY,
                snapshot_json TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    private void Load()
    {
        var loadedFromDb = new Dictionary<string, VisionStationHandshakeSnapshot>(StringComparer.Ordinal);
        try
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT station_id, snapshot_json FROM station_handshakes;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var stationId = reader.GetString(0);
                var json = reader.GetString(1);
                var snapshot = JsonSerializer.Deserialize<VisionStationHandshakeSnapshot>(json, Json)
                    ?? throw new InvalidDataException($"Station handshake '{stationId}' deserialized to null.");
                if (!string.Equals(stationId, snapshot.StationId, StringComparison.Ordinal))
                    throw new InvalidDataException($"Station handshake key '{stationId}' does not match snapshot station '{snapshot.StationId}'.");
                loadedFromDb[stationId] = snapshot;
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or JsonException or InvalidDataException)
        {
            throw new InvalidDataException(
                $"Station handshake store '{_dbPath}' could not be read; refusing to start with unknown CycleId/ACK state: {ex.Message}", ex);
        }

        // 兼容旧版 JSON 持久化文件：若存在旧 JSON 则校验并导入尚未入库的工站。
        if (!string.Equals(_path, _dbPath, StringComparison.OrdinalIgnoreCase) && File.Exists(_path))
        {
            try
            {
                var document = JsonSerializer.Deserialize<StationHandshakeStoreDocument>(File.ReadAllText(_path), Json)
                    ?? throw new InvalidDataException("Station handshake store deserialized to null.");
                if (document.SchemaVersion != 1) throw new InvalidDataException($"Unsupported station handshake store schemaVersion {document.SchemaVersion}.");
                if (document.Stations is null) throw new InvalidDataException("Station handshake store has no stations map.");
                foreach (var (stationId, snapshot) in document.Stations)
                {
                    if (!string.Equals(stationId, snapshot.StationId, StringComparison.Ordinal))
                        throw new InvalidDataException($"Station handshake key '{stationId}' does not match snapshot station '{snapshot.StationId}'.");
                    if (!loadedFromDb.ContainsKey(stationId))
                    {
                        loadedFromDb[stationId] = snapshot;
                        PersistStationLocked(stationId, snapshot);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or ArgumentException)
            {
                throw new InvalidDataException(
                    $"Station handshake store '{_path}' could not be read; refusing to start with unknown CycleId/ACK state: {ex.Message}", ex);
            }
        }

        foreach (var (stationId, snapshot) in loadedFromDb)
        {
            var session = VisionStationHandshakeSession.Restore(snapshot, _options);
            _slots[stationId] = new StationSlot(session);
            if (session.State != snapshot.State || (session.FaultCode is { Length: > 0 } fault && snapshot.FaultCode != fault))
                PersistStationLocked(stationId, session.Export());
        }
    }

    private void PersistStationLocked(string stationId, VisionStationHandshakeSnapshot snapshot)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            _customPersist?.Invoke(stationId, snapshot);

            var payload = JsonSerializer.Serialize(snapshot, Json);
            var nowText = DateTimeOffset.UtcNow.ToString("O");
            lock (_dbWriteSync)
            {
                using var conn = new SqliteConnection(_connectionString);
                conn.Open();
                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO station_handshakes (station_id, snapshot_json, updated_at)
                    VALUES ($id, $json, $ts)
                    ON CONFLICT(station_id) DO UPDATE SET
                        snapshot_json = excluded.snapshot_json,
                        updated_at = excluded.updated_at;
                    """;
                cmd.Parameters.AddWithValue("$id", stationId);
                cmd.Parameters.AddWithValue("$json", payload);
                cmd.Parameters.AddWithValue("$ts", nowText);
                cmd.ExecuteNonQuery();
                tx.Commit();
            }

            sw.Stop();
            RecordWriteSuccess(sw.Elapsed.TotalMilliseconds);
        }
        catch
        {
            sw.Stop();
            RecordWriteFailure();
            throw;
        }
    }

    private void RecordWriteSuccess(double elapsedMs)
    {
        lock (_metricsSync)
        {
            _totalWrites++;
            _lastWriteMs = elapsedMs;
            _sumWriteMs += elapsedMs;
            if (elapsedMs > _maxWriteMs) _maxWriteMs = elapsedMs;
            _recentWriteMs[_recentWriteIndex] = elapsedMs;
            _recentWriteIndex = (_recentWriteIndex + 1) % _recentWriteMs.Length;
            if (_recentWriteCount < _recentWriteMs.Length) _recentWriteCount++;
        }
    }

    private void RecordWriteFailure()
    {
        lock (_metricsSync)
        {
            _failedWrites++;
        }
    }

    private static string ResolvePath(IWebHostEnvironment environment, IConfiguration configuration)
    {
        var configured = configuration[PathConfigurationKey];
        return !string.IsNullOrWhiteSpace(configured)
            ? Path.GetFullPath(configured)
            : Path.Combine(VisionStudioDataRoot.Resolve(environment.ContentRootPath, configuration), "runtime", "station-handshake-sessions.json");
    }

    private static VisionStationHandshakeOptions ReadOptions(IConfiguration configuration)
    {
        static TimeSpan? Timeout(IConfiguration config, string key, int fallbackMs)
        {
            var configured = config.GetValue<int?>(key);
            var ms = configured is null ? fallbackMs : configured.Value;
            return ms <= 0 ? null : TimeSpan.FromMilliseconds(ms);
        }
        return new VisionStationHandshakeOptions(
            HistoryCapacity: Math.Clamp(configuration.GetValue("StationHandshake:HistoryCapacity", 16_384), 1, 2_000_000),
            CameraTimeout: Timeout(configuration, "StationHandshake:CameraTimeoutMs", 5_000),
            CycleTimeout: Timeout(configuration, "StationHandshake:CycleTimeoutMs", 30_000),
            ResultWriteTimeout: Timeout(configuration, "StationHandshake:ResultWriteTimeoutMs", 5_000),
            ResultAckTimeout: Timeout(configuration, "StationHandshake:ResultAckTimeoutMs", 10_000),
            InitialRecipeVersion: configuration["StationHandshake:InitialRecipeVersion"]);
    }
}
