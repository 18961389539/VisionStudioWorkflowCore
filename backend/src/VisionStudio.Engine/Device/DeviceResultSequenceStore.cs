namespace VisionStudio.Engine.Device;

/// <summary>
/// Persistent result-sequence allocation for PLC result writes.
///
/// A sequence typed by the recipe (or replayed from an upstream buffer) can repeat after a
/// restart or a retried run, which makes the PLC treat a new measurement as an already-consumed
/// result. The host allocates the sequence instead: monotonically increasing per device/tag scope,
/// persisted across restarts, and idempotent for a stable result id.
/// </summary>
public sealed record DeviceResultSequenceAllocation(long Sequence, bool Reused);

/// <summary>Allocates host-owned result sequences. Implementations must persist before returning.</summary>
public interface IDeviceResultSequenceStore
{
    /// <param name="scope">Device/tag scope, e.g. <c>line1-plc|resultSequence</c>.</param>
    /// <param name="idempotencyKey">
    /// Stable result id (typically a part/event id). The same key returns the same sequence;
    /// null or empty allocates a fresh sequence on every call.
    /// </param>
    /// <param name="requestedSequence">
    /// Explicit upstream sequence. When supplied it is recorded and returned as-is; a conflicting
    /// reuse of the same idempotency key fails instead of rewriting the sequence.
    /// </param>
    Task<DeviceResultSequenceAllocation> AllocateAsync(
        string scope, string? idempotencyKey, long? requestedSequence, CancellationToken cancellationToken = default);
}
