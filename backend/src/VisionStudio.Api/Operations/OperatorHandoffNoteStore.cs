using Microsoft.EntityFrameworkCore;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Api.Storage.EfCore.Entities;

namespace VisionStudio.Api;

/// <summary>工位交接班备注（2026-12-11）。写入人来自当前登录身份，不由客户端指定。</summary>
public sealed record OperatorHandoffNoteRecord(
    string Id,
    string StationId,
    string Note,
    string? Shift,
    string CreatedBy,
    DateTimeOffset CreatedAt);

public sealed class OperatorHandoffNoteStore(IVisionStudioDbFactory dbFactory)
{
    /// <summary>每个工位保留的最近备注条数；交接需要历史，但不需要无限增长。</summary>
    public const int MaxPerStation = 200;
    public const int MaxNoteLength = 1000;
    public const int MaxShiftLength = 40;

    public OperatorHandoffNoteStore(IWebHostEnvironment env) : this(new SqliteMetadataDatabase(env)) { }

    public OperatorHandoffNoteStore(SqliteMetadataDatabase database) : this(new VisionStudioDbFactory(database)) { }

    public async Task<IReadOnlyList<OperatorHandoffNoteRecord>> ListAsync(
        string? stationId, int take = 20, CancellationToken ct = default)
    {
        var station = NormalizeStation(stationId);
        var effectiveTake = Math.Clamp(take, 1, 50);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.OperatorHandoffNotes
            .Where(x => x.StationId == station)
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Take(effectiveTake)
            .ToListAsync(ct);
        return rows.Select(ToRecord).ToList();
    }

    public async Task<OperatorHandoffNoteRecord> CreateAsync(
        string? stationId, string note, string? shift, string createdBy, CancellationToken ct = default)
    {
        var station = NormalizeStation(stationId);
        var normalizedNote = (note ?? string.Empty).Trim();
        if (normalizedNote.Length == 0) throw new ApiValidationException("Handoff note is required.");
        if (normalizedNote.Length > MaxNoteLength)
            throw new ApiValidationException($"Handoff note must be at most {MaxNoteLength} characters.");
        var normalizedShift = string.IsNullOrWhiteSpace(shift) ? null : shift.Trim();
        if (normalizedShift is { Length: > MaxShiftLength })
            throw new ApiValidationException($"Shift must be at most {MaxShiftLength} characters.");
        var author = string.IsNullOrWhiteSpace(createdBy) ? "unknown" : createdBy.Trim();
        if (author.Length > 120) author = author[..120];

        var entity = new OperatorHandoffNoteEntity
        {
            Id = Guid.NewGuid().ToString("N"),
            StationId = station,
            Note = normalizedNote,
            Shift = normalizedShift,
            CreatedBy = author,
            CreatedAt = DateTimeOffset.UtcNow
        };

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await dbFactory.BeginImmediateTransactionAsync(db, ct);
        try
        {
            db.OperatorHandoffNotes.Add(entity);
            await db.SaveChangesAsync(ct);
            await TrimAsync(db, station, ct);
            await tx.CommitAsync(ct);
            return ToRecord(entity);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private static async Task TrimAsync(VisionStudioDbContext db, string station, CancellationToken ct)
    {
        var keepIds = db.OperatorHandoffNotes
            .Where(x => x.StationId == station)
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Take(MaxPerStation)
            .Select(x => x.Id);
        await db.OperatorHandoffNotes
            .Where(x => x.StationId == station && !keepIds.Contains(x.Id))
            .ExecuteDeleteAsync(ct);
    }

    private static string NormalizeStation(string? stationId)
    {
        var value = string.IsNullOrWhiteSpace(stationId) ? "default" : stationId.Trim();
        return value.Length > 64 ? value[..64] : value;
    }

    private static OperatorHandoffNoteRecord ToRecord(OperatorHandoffNoteEntity entity) => new(
        entity.Id,
        entity.StationId,
        entity.Note,
        entity.Shift,
        entity.CreatedBy,
        entity.CreatedAt);
}
