using Microsoft.EntityFrameworkCore;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Api.Storage.EfCore.Entities;

namespace VisionStudio.Api.Security;

public sealed record CriticalActionApprovalDto(
    string Id,
    string ActionId,
    string Target,
    string PayloadSha256,
    string Summary,
    string RequestedBy,
    string? RequestedByUserId,
    DateTimeOffset RequestedAt,
    string Status,
    string? DecidedBy,
    DateTimeOffset? DecidedAt,
    string? Note,
    string? ConsumedBy,
    DateTimeOffset? ConsumedAt);

/// <summary>
/// 关键操作审批单存储（2026-12-18）。状态机 Pending → Approved → Consumed，
/// 或 Pending → Rejected / Expired。约束由调用方（中间件/端点）与本层共同守：
///   · 申请人与批准人必须是不同的人（<see cref="DecideAsync"/> 强制）；
///   · 批准绑定 payload 摘要，消费前由中间件复核（摘要不匹配视为未批准）；
///   · 同一 (action, target, payload, requester) 的重复申请幂等返回既有 Pending 单。
/// </summary>
public sealed class CriticalActionApprovalStore(IVisionStudioDbFactory dbFactory)
{
    /// <summary>审批单有效期：超过时限的 Pending 不再可批准（防"隔夜批"）。</summary>
    public static readonly TimeSpan PendingLifetime = TimeSpan.FromHours(24);

    private readonly IVisionStudioDbFactory _dbFactory = dbFactory;

    public async Task<CriticalActionApprovalDto> CreatePendingAsync(
        string actionId, string target, string payloadSha256, string summary,
        string requestedBy, string? requestedByUserId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        // 幂等：同一请求者对同一动作+同一载荷的未决申请沿用原单（网络重试不产生审批单风暴）。
        var existing = await db.CriticalActionApprovals.FirstOrDefaultAsync(entity =>
            entity.ActionId == actionId &&
            entity.Target == target &&
            entity.PayloadSha256 == payloadSha256 &&
            entity.RequestedBy == requestedBy &&
            entity.Status == CriticalActionApprovalStatuses.Pending, ct);
        if (existing is not null) return ToDto(existing);

        var created = new CriticalActionApprovalEntity
        {
            Id = Guid.NewGuid().ToString("N"),
            ActionId = actionId,
            Target = target,
            PayloadSha256 = payloadSha256,
            Summary = summary,
            RequestedBy = requestedBy,
            RequestedByUserId = requestedByUserId,
            RequestedAt = DateTimeOffset.UtcNow,
            Status = CriticalActionApprovalStatuses.Pending,
        };
        db.CriticalActionApprovals.Add(created);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // 并发重复申请：撞唯一面（或状态已变）时退回查询路径。
            var raced = await db.CriticalActionApprovals.FirstOrDefaultAsync(entity =>
                entity.ActionId == actionId &&
                entity.Target == target &&
                entity.PayloadSha256 == payloadSha256 &&
                entity.RequestedBy == requestedBy &&
                entity.Status == CriticalActionApprovalStatuses.Pending, ct);
            if (raced is not null) return ToDto(raced);
            throw;
        }
        return ToDto(created);
    }

    public async Task<CriticalActionApprovalDto?> GetAsync(string id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.CriticalActionApprovals.FirstOrDefaultAsync(x => x.Id == id, ct);
        return entity is null ? null : ToDto(entity);
    }

    /// <summary>
    /// 列出审批单：审计员/管理员（audit-read）看全部；其他人只看自己的申请。
    /// status 为空时不过滤。
    /// </summary>
    public async Task<IReadOnlyList<CriticalActionApprovalDto>> ListAsync(
        string? status, string? requesterFilter, bool seeAll, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var query = db.CriticalActionApprovals.AsNoTracking().AsQueryable();
        if (!seeAll && requesterFilter is not null) query = query.Where(x => x.RequestedBy == requesterFilter);
        if (!string.IsNullOrWhiteSpace(status)) query = query.Where(x => x.Status == status);
        var rows = await query
            .OrderByDescending(x => x.RequestedAt)
            .Take(200)
            .ToListAsync(ct);
        return rows.Select(ToDto).ToArray();
    }

    /// <summary>
    /// 批准或驳回。二人规则：批准人不得是申请人本人；只有 Pending 可裁决。
    /// 过期的 Pending 在裁决时转 Expired 并拒绝（<see cref="PendingLifetime"/>）。
    /// </summary>
    public async Task<CriticalActionApprovalDto> DecideAsync(
        string id, string decidedBy, bool approve, string? note, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        // DbFactory 全局使用 NoTracking；裁决需要把状态写回，必须显式 AsTracking 才能持久化。
        var entity = await db.CriticalActionApprovals.AsTracking().FirstOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new ApiNotFoundException("The critical action approval was not found.");
        if (entity.Status != CriticalActionApprovalStatuses.Pending)
            throw new ApiConflictException($"Only pending approvals can be decided; current status is {entity.Status}.");
        if (string.Equals(entity.RequestedBy, decidedBy, StringComparison.OrdinalIgnoreCase))
            throw new ApiConflictException("The approver must be a different person than the requester (two-person rule).");
        if (DateTimeOffset.UtcNow - entity.RequestedAt > PendingLifetime)
        {
            entity.Status = CriticalActionApprovalStatuses.Expired;
            entity.Note = $"Expired before decision (lifetime {PendingLifetime.TotalHours:0}h).";
            await db.SaveChangesAsync(ct);
            throw new ApiConflictException("The approval expired before a decision was made.");
        }

        entity.Status = approve ? CriticalActionApprovalStatuses.Approved : CriticalActionApprovalStatuses.Rejected;
        entity.DecidedBy = decidedBy;
        entity.DecidedAt = DateTimeOffset.UtcNow;
        if (!string.IsNullOrWhiteSpace(note)) entity.Note = note.Trim();
        await db.SaveChangesAsync(ct);
        return ToDto(entity);
    }

    /// <summary>
    /// 消费一张已批准的单（执行关键操作时调用）。状态必须是 Approved，一次性转 Consumed——
    /// 同一张批准单不能拿去执行两次（防重放）。返回 false 表示状态不对，调用方应拒绝执行。
    /// 条件更新原子完成状态转移，两个并发消费只有一个能赢。
    /// </summary>
    public async Task<bool> TryConsumeAsync(string id, string consumedBy, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var consumedAt = DateTimeOffset.UtcNow;
        var changed = await db.CriticalActionApprovals
            .Where(x => x.Id == id && x.Status == CriticalActionApprovalStatuses.Approved)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, CriticalActionApprovalStatuses.Consumed)
                .SetProperty(x => x.ConsumedBy, consumedBy)
                .SetProperty(x => x.ConsumedAt, consumedAt), ct);
        return changed == 1;
    }

    private static CriticalActionApprovalDto ToDto(CriticalActionApprovalEntity entity) => new(
        entity.Id, entity.ActionId, entity.Target, entity.PayloadSha256, entity.Summary,
        entity.RequestedBy, entity.RequestedByUserId, entity.RequestedAt, entity.Status,
        entity.DecidedBy, entity.DecidedAt, entity.Note, entity.ConsumedBy, entity.ConsumedAt);
}
