using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine.Device;

namespace VisionStudio.Api;

public sealed record StationHandshakeStoreDocument(int SchemaVersion, Dictionary<string, VisionStationHandshakeSnapshot> Stations);

/// <summary>
/// Process-wide owner of persistent vision-station handshake sessions. Each station is persisted under the data
/// root after every transition so vision/PLC restarts preserve CycleId deduplication and pending Done/Result;
/// restored sessions start disconnected and require explicit Reconnect/Resync. Not a hardware driver itself:
/// PLC/robot I/O calls this protocol service and maps the stable status codes to coils/registers.
/// </summary>
public sealed class StationHandshakeService
{
    public const string PathConfigurationKey = "StationHandshake:Path";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _sync = new();
    private readonly Dictionary<string, VisionStationHandshakeSession> _sessions = new(StringComparer.Ordinal);
    private readonly string _path;
    private readonly VisionStationHandshakeOptions _options;
    private readonly ILogger<StationHandshakeService>? _logger;

    public StationHandshakeService(IWebHostEnvironment environment, IConfiguration configuration, ILogger<StationHandshakeService> logger)
        : this(ResolvePath(environment, configuration), ReadOptions(configuration), logger)
    { }

    public StationHandshakeService(string path, VisionStationHandshakeOptions? options = null, ILogger<StationHandshakeService>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Station handshake store path is required.", nameof(path));
        _path = Path.GetFullPath(path);
        _options = options ?? new VisionStationHandshakeOptions();
        _logger = logger;
        Load();
    }

    public string FilePath => _path;

    public IReadOnlyList<VisionStationHandshakeView> List()
    {
        lock (_sync) return _sessions.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value.Snapshot()).ToArray();
    }

    public VisionStationHandshakeView GetSnapshot(string stationId)
    {
        lock (_sync)
        {
            var session = GetOrCreate(stationId);
            var before = session.Snapshot();
            var poll = session.Poll(DateTimeOffset.UtcNow);
            var after = session.Snapshot();
            if (HasPersistedChange(before, after))
            {
                _logger?.LogWarning("Station handshake '{Station}' poll: {Code} {Message}", stationId, poll.StatusCode, poll.Message);
                PersistLocked();
            }
            return after;
        }
    }

    public VisionStationHandshakeDecision Trigger(string stationId, VisionStationCycleTicket ticket) => Mutate(stationId, session => session.Trigger(ticket));
    public VisionStationHandshakeDecision MarkFrameAcquired(string stationId, string cycleId, long frameId) => Mutate(stationId, session => session.MarkFrameAcquired(cycleId, frameId));
    public VisionStationHandshakeDecision CompleteInspection(string stationId, string cycleId, VisionStationResult result) => Mutate(stationId, session => session.CompleteInspection(cycleId, result));
    public VisionStationHandshakeDecision FailCycle(string stationId, string cycleId, string code, string? message = null) => Mutate(stationId, session => session.FailCycle(cycleId, code, message));
    public VisionStationHandshakeDecision CancelCycle(string stationId, string cycleId, string? message = null) => Mutate(stationId, session => session.CancelCycle(cycleId, message));
    public VisionStationHandshakeDecision RecordException(string stationId, string cycleId, string? message = null) => Mutate(stationId, session => session.RecordException(cycleId, message));
    public VisionStationHandshakeDecision MarkResultPublishedToPlc(string stationId, string cycleId, string? resultId = null) => Mutate(stationId, session => session.MarkResultPublishedToPlc(cycleId, resultId));
    public VisionStationHandshakeDecision AcknowledgeResult(string stationId, string cycleId, string? resultId = null) => Mutate(stationId, session => session.AcknowledgeResult(cycleId, resultId));
    public VisionStationHandshakeDecision ReadResult(string stationId, string cycleId) => Mutate(stationId, session => session.ReadResult(cycleId));
    public VisionStationHandshakeDecision SetRecipe(string stationId, string recipeVersion) => Mutate(stationId, session => session.SetRecipe(recipeVersion));
    public VisionStationHandshakeDecision Disconnect(string stationId, string? reason = null) => Mutate(stationId, session => session.Disconnect(reason));
    public VisionStationHandshakeDecision Reconnect(string stationId) => Mutate(stationId, session => session.Reconnect());
    public VisionStationHandshakeDecision Resync(string stationId) => Mutate(stationId, session => session.Resync());
    public VisionStationHandshakeDecision Fault(string stationId, string code, string message) => Mutate(stationId, session => session.Fault(code, message));
    public VisionStationHandshakeDecision Reset(string stationId) => Mutate(stationId, session => session.Reset());

    private VisionStationHandshakeDecision Mutate(string stationId, Func<VisionStationHandshakeSession, VisionStationHandshakeDecision> operation)
    {
        lock (_sync)
        {
            var normalized = NormalizeStation(stationId);
            var session = GetOrCreate(normalized);
            var before = session.Snapshot();
            var decision = operation(session);
            var after = session.Snapshot();
            if (!HasPersistedChange(before, after)) return decision;
            try { PersistLocked(); }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Station handshake '{Station}' transition {Code} could not be persisted; faulting session to block silent device actions.", normalized, decision.StatusCode);
                var faulted = session.Fault(StationHandshakeStatusCodes.Faulted, $"Handshake state persistence failed after {decision.StatusCode}: {ex.Message}");
                try { PersistLocked(); } catch (Exception persistEx) { _logger?.LogError(persistEx, "Station handshake '{Station}' fault state could not be persisted either.", normalized); }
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
            || before.ResultPublishedAt != after.ResultPublishedAt;

    private VisionStationHandshakeSession GetOrCreate(string stationId)
    {
        if (_sessions.TryGetValue(stationId, out var existing)) return existing;
        var session = new VisionStationHandshakeSession(_options, stationId: stationId);
        _sessions[stationId] = session;
        return session;
    }

    private static string NormalizeStation(string stationId) => ProductionRuntimeStationIds.Normalize(stationId);

    private void Load()
    {
        if (!File.Exists(_path)) return;
        try
        {
            var document = JsonSerializer.Deserialize<StationHandshakeStoreDocument>(File.ReadAllText(_path), Json)
                ?? throw new InvalidDataException("Station handshake store deserialized to null.");
            if (document.SchemaVersion != 1) throw new InvalidDataException($"Unsupported station handshake store schemaVersion {document.SchemaVersion}.");
            if (document.Stations is null) throw new InvalidDataException("Station handshake store has no stations map.");
            var recovered = false;
            foreach (var (stationId, snapshot) in document.Stations)
            {
                if (!string.Equals(stationId, snapshot.StationId, StringComparison.Ordinal))
                    throw new InvalidDataException($"Station handshake key '{stationId}' does not match snapshot station '{snapshot.StationId}'.");
                var session = VisionStationHandshakeSession.Restore(snapshot, _options);
                if (session.State != snapshot.State || session.FaultCode is { Length: > 0 } fault && snapshot.FaultCode != fault) recovered = true;
                _sessions[stationId] = session;
            }
            if (recovered) PersistLocked();
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or ArgumentException)
        {
            throw new InvalidDataException(
                $"Station handshake store '{_path}' could not be read; refusing to start with unknown CycleId/ACK state: {ex.Message}", ex);
        }
    }

    private void PersistLocked()
    {
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var document = new StationHandshakeStoreDocument(
            1, _sessions.ToDictionary(pair => pair.Key, pair => pair.Value.Export(), StringComparer.Ordinal));
        var temporary = Path.Combine(directory, $".station-handshake-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream, document, Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { /* preserve the original failure */ }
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
