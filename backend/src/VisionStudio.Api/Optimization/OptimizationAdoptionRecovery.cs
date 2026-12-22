using VisionStudio.Optimization;

namespace VisionStudio.Api;

/// <summary>
/// 采纳流程崩溃恢复器：
/// 当会话停留在 <see cref="OptimizationSessionStatus.Adopting"/> 或
/// <see cref="OptimizationSessionStatus.RecoveryRequired"/> 时，结合持久化采纳账本与
/// <see cref="JobStore"/> 中按幂等备注前缀记录的版本号，恢复为最终一致状态，
/// 保证已创建的配方版本不会被重复创建。
/// </summary>
public sealed class OptimizationAdoptionRecovery(
    IOptimizationHistoryStore history,
    OptimizationAdoptionTransaction transactions,
    JobStore jobs)
{
    public async Task<OptimizationSession> RecoverAsync(
        OptimizationSession session,
        string? requestedJobId = null,
        CancellationToken ct = default)
    {
        if (session.Status is not (OptimizationSessionStatus.Adopting or OptimizationSessionStatus.RecoveryRequired))
            return session;

        var tx = await transactions.GetBySessionAsync(session.SessionId, ct);
        var candidateId = tx?.CandidateId
            ?? session.AdoptedCandidateId
            ?? session.Report?.Recommended?.CandidateId;
        var jobId = tx?.JobId
            ?? session.AdoptedJobId
            ?? (string.IsNullOrWhiteSpace(requestedJobId) ? null : requestedJobId.Trim());

        int? existingVersion = tx?.CreatedJobVersion ?? session.AdoptedJobVersion;
        if (existingVersion is null && !string.IsNullOrWhiteSpace(jobId) && !string.IsNullOrWhiteSpace(candidateId))
        {
            var notePrefix = OptimizationAdoptionTransaction.BuildVersionNotePrefix(session.SessionId, candidateId);
            existingVersion = await jobs.FindVersionByNotePrefixAsync(jobId, notePrefix, ct);
        }

        var now = DateTimeOffset.UtcNow;
        if (existingVersion is not null || tx?.State is OptimizationAdoptionTransactionState.VersionCreated or OptimizationAdoptionTransactionState.Completed)
        {
            var key = tx?.IdempotencyKey
                ?? session.AdoptionIdempotencyKey
                ?? (candidateId is not null
                    ? OptimizationAdoptionTransaction.BuildIdempotencyKey(session.SessionId, candidateId, jobId)
                    : null);
            if (tx is not null && tx.State != OptimizationAdoptionTransactionState.Completed)
                await transactions.MarkCompletedAsync(tx.IdempotencyKey, existingVersion, ct);

            return await history.UpdateAsync(session.SessionId, item => item with
            {
                Status = OptimizationSessionStatus.Adopted,
                AdoptedCandidateId = candidateId ?? item.AdoptedCandidateId,
                AdoptedJobId = jobId ?? item.AdoptedJobId,
                AdoptedJobVersion = existingVersion ?? item.AdoptedJobVersion,
                AdoptionIdempotencyKey = key ?? item.AdoptionIdempotencyKey,
                DecidedBy = item.DecidedBy ?? tx?.Actor,
                DecidedAt = item.DecidedAt ?? tx?.UpdatedAt ?? now,
                DecisionNote = item.DecisionNote ?? tx?.Note,
                Error = null,
                UpdatedAt = now
            }, ct);
        }

        if (session.Status == OptimizationSessionStatus.Adopting)
        {
            return await history.UpdateAsync(session.SessionId, item => item with
            {
                Status = OptimizationSessionStatus.RecoveryRequired,
                Error = "采纳事务在创建配方版本前中断，需要恢复或重新确认采纳。",
                UpdatedAt = now
            }, ct);
        }

        return session;
    }
}
