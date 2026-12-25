using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VisionStudio.Api.Security;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Api.Storage.EfCore.Entities;
using VisionStudio.Engine.Maintenance;

namespace VisionStudio.Api.Modules.Defect;

public sealed class DefectApplicationService(
    IVisionStudioDbFactory dbFactory,
    DefectValidator validator,
    CriticalActionApprovalStore? approvals = null)
{
    public async Task<IReadOnlyList<DefectThresholdVersionEntity>> ListThresholdsAsync(
        string? recipeId,
        string? nodeId,
        bool? activeOnly,
        CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var query = db.DefectThresholdVersions.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(recipeId))
            query = query.Where(x => x.RecipeId == recipeId);
        if (!string.IsNullOrWhiteSpace(nodeId))
            query = query.Where(x => x.NodeId == nodeId);
        if (activeOnly == true)
            query = query.Where(x => x.IsActive);

        return await query
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Version)
            .Take(200)
            .ToListAsync(ct);
    }

    public async Task<DefectThresholdVersionEntity> CreateThresholdAsync(
        CreateDefectThresholdRequest request,
        string? actorName,
        string? headerApprovalId,
        CancellationToken ct)
    {
        var thresholdJson = validator.ValidateCreateThreshold(request);
        var actor = !string.IsNullOrWhiteSpace(request.Author)
            ? request.Author.Trim()
            : actorName ?? "system";
        var now = DateTimeOffset.UtcNow;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await dbFactory.BeginImmediateTransactionAsync(db, ct);

        var latestVersion = await db.DefectThresholdVersions
            .Where(x => x.RecipeId == request.RecipeId && x.NodeId == request.NodeId)
            .Select(x => (int?)x.Version)
            .MaxAsync(ct) ?? 0;

        string? previousActiveJson = null;
        if (request.Activate)
        {
            var previousActives = await db.DefectThresholdVersions
                .Where(x => x.RecipeId == request.RecipeId && x.NodeId == request.NodeId && x.IsActive)
                .ToListAsync(ct);
            if (previousActives.Count > 0)
                previousActiveJson = JsonSerializer.Serialize(previousActives[0]);

            await db.DefectThresholdVersions
                .Where(x => x.RecipeId == request.RecipeId && x.NodeId == request.NodeId && x.IsActive)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false), ct);
        }

        var entity = new DefectThresholdVersionEntity
        {
            Id = Guid.NewGuid().ToString("N"),
            RecipeId = request.RecipeId.Trim(),
            NodeId = string.IsNullOrWhiteSpace(request.NodeId) ? null : request.NodeId.Trim(),
            Version = latestVersion + 1,
            ThresholdJson = thresholdJson,
            Author = actor,
            Note = request.Note,
            CreatedAt = now,
            IsActive = request.Activate
        };

        var approvalId = !string.IsNullOrWhiteSpace(request.ApprovalId)
            ? request.ApprovalId.Trim()
            : headerApprovalId;
        var (approvedBy, approvalReason) = await ResolveApprovalMetadataAsync(
            approvalId,
            request.ApprovedBy,
            request.ApprovalReason,
            ct);

        db.DefectThresholdVersions.Add(entity);
        db.DefectThresholdAudits.Add(new DefectThresholdAuditEntity
        {
            Id = Guid.NewGuid().ToString("N"),
            VersionId = entity.Id,
            Action = request.Activate ? "CreatedAndActivated" : "Created",
            BeforeJson = previousActiveJson,
            AfterJson = JsonSerializer.Serialize(entity),
            Actor = actor,
            Timestamp = now,
            ApprovalId = approvalId,
            ApprovedBy = approvedBy,
            ApprovalReason = approvalReason
        });

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return entity;
    }

    public async Task<DefectThresholdVersionEntity?> ActivateThresholdAsync(
        string id,
        ActivateDefectThresholdRequest? request,
        string? actorName,
        string? headerApprovalId,
        CancellationToken ct)
    {
        var actor = actorName ?? "system";
        var now = DateTimeOffset.UtcNow;

        var approvalId = !string.IsNullOrWhiteSpace(request?.ApprovalId)
            ? request!.ApprovalId!.Trim()
            : headerApprovalId;
        var (approvedBy, approvalReason) = await ResolveApprovalMetadataAsync(
            approvalId,
            request?.ApprovedBy,
            request?.Reason,
            ct);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await dbFactory.BeginImmediateTransactionAsync(db, ct);

        var target = await db.DefectThresholdVersions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (target is null)
            return null;

        var previousActive = await db.DefectThresholdVersions.AsNoTracking()
            .FirstOrDefaultAsync(x => x.RecipeId == target.RecipeId && x.NodeId == target.NodeId && x.IsActive && x.Id != id, ct);

        await db.DefectThresholdVersions
            .Where(x => x.RecipeId == target.RecipeId && x.NodeId == target.NodeId && x.IsActive && x.Id != id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false), ct);

        await db.DefectThresholdVersions
            .Where(x => x.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, true), ct);

        target.IsActive = true;

        db.DefectThresholdAudits.Add(new DefectThresholdAuditEntity
        {
            Id = Guid.NewGuid().ToString("N"),
            VersionId = id,
            Action = "Activated",
            BeforeJson = previousActive is null ? null : JsonSerializer.Serialize(previousActive),
            AfterJson = JsonSerializer.Serialize(target),
            Actor = actor,
            Timestamp = now,
            ApprovalId = approvalId,
            ApprovedBy = approvedBy,
            ApprovalReason = approvalReason
        });

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return target;
    }

    public async Task<IReadOnlyList<DefectThresholdAuditEntity>> ListThresholdAuditsAsync(
        string? versionId,
        int? limit,
        CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var query = db.DefectThresholdAudits.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(versionId))
            query = query.Where(x => x.VersionId == versionId);

        var take = Math.Clamp(limit ?? 100, 1, 500);
        return await query
            .OrderByDescending(x => x.Timestamp)
            .Take(take)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<DefectReviewItemEntity>> ListReviewsAsync(
        string? status,
        string? datasetName,
        int? limit,
        CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var query = db.DefectReviewItems.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(x => x.ReviewStatus == status);
        if (!string.IsNullOrWhiteSpace(datasetName))
            query = query.Where(x => x.DatasetName == datasetName);

        var take = Math.Clamp(limit ?? 200, 1, 500);
        return await query
            .OrderByDescending(x => x.CreatedAt)
            .Take(take)
            .ToListAsync(ct);
    }

    public async Task<DefectReviewItemEntity> CreateReviewAsync(
        CreateDefectReviewItemRequest request,
        CancellationToken ct)
    {
        validator.ValidateCreateReview(request);

        var entity = new DefectReviewItemEntity
        {
            Id = Guid.NewGuid().ToString("N"),
            SampleRef = request.SampleRef.Trim(),
            ImagePath = request.ImagePath,
            DatasetName = request.DatasetName,
            Confidence = request.Confidence,
            PredictedLabel = string.IsNullOrWhiteSpace(request.PredictedLabel) ? "Defect" : request.PredictedLabel.Trim(),
            ReviewStatus = "Pending",
            SampleSource = string.IsNullOrWhiteSpace(request.SampleSource) ? "manual" : request.SampleSource.Trim(),
            ModelVersion = request.ModelVersion,
            ThresholdVersion = request.ThresholdVersion,
            TrainingSetVersion = request.TrainingSetVersion,
            DefectType = request.DefectType,
            HardSample = request.HardSample,
            EvidenceJson = request.EvidenceJson,
            CreatedAt = DateTimeOffset.UtcNow
        };

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.DefectReviewItems.Add(entity);
        await db.SaveChangesAsync(ct);
        return entity;
    }

    public async Task<DefectReviewItemEntity?> DecideReviewAsync(
        string id,
        DecideDefectReviewRequest request,
        string? actorName,
        CancellationToken ct)
    {
        var normalizedDecision = validator.ValidateAndNormalizeDecision(request);
        var statusValue = normalizedDecision == "MissedDefect" ? "ConfirmedDefect" : normalizedDecision;

        var reviewer = !string.IsNullOrWhiteSpace(request.Reviewer)
            ? request.Reviewer.Trim()
            : actorName ?? "engineer";
        var now = DateTimeOffset.UtcNow;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await dbFactory.BeginImmediateTransactionAsync(db, ct);

        var existing = await db.DefectReviewItems.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (existing is null)
            return null;

        var fedBack = existing.FedBackToDataset;
        if (request.FeedBackToDataset)
        {
            var targetDatasetName = !string.IsNullOrWhiteSpace(request.TargetDatasetName)
                ? request.TargetDatasetName.Trim()
                : !string.IsNullOrWhiteSpace(existing.DatasetName)
                    ? existing.DatasetName!
                    : "defect-review-feedback";

            var dataset = await db.ValidationDatasets.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Name == targetDatasetName, ct);
            if (dataset is null)
            {
                dataset = new ValidationDatasetEntity
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = targetDatasetName,
                    Description = "Auto-created from defect false-positive/confirmed-defect review feedback",
                    CreatedAt = now,
                    UpdatedAt = now
                };
                db.ValidationDatasets.Add(dataset);
            }

            var sourceKind = !string.IsNullOrWhiteSpace(existing.ImagePath) ? "MEDIA" : "TRACE";
            var sourceRef = existing.SampleRef;
            var expectedDisposition = normalizedDecision is "ConfirmedDefect" or "MissedDefect" ? "NG" : "OK";

            var existingItem = await db.ValidationDatasetItems.AsNoTracking()
                .FirstOrDefaultAsync(x => x.DatasetId == dataset.Id && x.SourceKind == sourceKind && x.SourceRef == sourceRef, ct);
            if (existingItem is null)
            {
                var maxSort = await db.ValidationDatasetItems
                    .Where(x => x.DatasetId == dataset.Id)
                    .Select(x => (int?)x.SortOrder)
                    .MaxAsync(ct) ?? 0;

                db.ValidationDatasetItems.Add(new ValidationDatasetItemEntity
                {
                    DatasetId = dataset.Id,
                    ItemId = Guid.NewGuid().ToString("N"),
                    SourceKind = sourceKind,
                    SourceRef = sourceRef,
                    ExpectedDisposition = expectedDisposition,
                    Note = $"Reviewed as {normalizedDecision} by {reviewer}" + (string.IsNullOrWhiteSpace(request.Note) ? "" : $": {request.Note}"),
                    SortOrder = maxSort + 1,
                    AddedAt = now,
                    DefectAnnotationsJson = "[]"
                });
            }
            else
            {
                await db.ValidationDatasetItems
                    .Where(x => x.DatasetId == dataset.Id && x.ItemId == existingItem.ItemId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.ExpectedDisposition, expectedDisposition)
                        .SetProperty(x => x.Note, $"Reviewed as {normalizedDecision} by {reviewer}"), ct);
            }

            fedBack = true;
        }

        await db.DefectReviewItems
            .Where(x => x.Id == id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.ReviewStatus, statusValue)
                .SetProperty(x => x.ReviewResult, normalizedDecision)
                .SetProperty(x => x.Reviewer, reviewer)
                .SetProperty(x => x.ReviewedAt, now)
                .SetProperty(x => x.FedBackToDataset, fedBack)
                .SetProperty(x => x.Note, request.Note ?? existing.Note), ct);

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        existing.ReviewStatus = statusValue;
        existing.ReviewResult = normalizedDecision;
        existing.Reviewer = reviewer;
        existing.ReviewedAt = now;
        existing.FedBackToDataset = fedBack;
        existing.Note = request.Note ?? existing.Note;
        return existing;
    }

    public async Task<DefectErrorRateSummary> GetErrorRatesAsync(
        string? modelVersion,
        string? datasetName,
        double? maxFalsePositiveRate,
        double? maxFalseNegativeRate,
        CancellationToken ct)
    {
        var targetFpr = Math.Clamp(maxFalsePositiveRate ?? 0.05, 0.0, 1.0);
        var targetFnr = Math.Clamp(maxFalseNegativeRate ?? 0.02, 0.0, 1.0);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var reviewQuery = db.DefectReviewItems.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(modelVersion))
            reviewQuery = reviewQuery.Where(x => x.ModelVersion == modelVersion);
        if (!string.IsNullOrWhiteSpace(datasetName))
            reviewQuery = reviewQuery.Where(x => x.DatasetName == datasetName);

        var reviews = await reviewQuery.ToListAsync(ct);
        long tp = 0, fp = 0, tn = 0, fn = 0;
        long pending = 0, hard = 0, reviewed = 0;
        foreach (var r in reviews)
        {
            if (r.HardSample) hard++;
            if (r.ReviewStatus == "Pending")
            {
                pending++;
                continue;
            }
            reviewed++;
            var decision = r.ReviewResult ?? r.ReviewStatus;
            switch (decision)
            {
                case "ConfirmedDefect":
                    tp++;
                    break;
                case "FalsePositive":
                    fp++;
                    break;
                case "MissedDefect":
                    fn++;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(modelVersion))
        {
            var valItems = await db.ValidationResults.AsNoTracking().Take(2000).ToListAsync(ct);
            foreach (var v in valItems)
            {
                if (v.ExpectedDisposition == "OK" && v.ActualDisposition == "OK") tn++;
                else if (v.ExpectedDisposition == "OK" && v.ActualDisposition == "NG") fp++;
                else if (v.ExpectedDisposition == "NG" && v.ActualDisposition == "NG") tp++;
                else if (v.ExpectedDisposition == "NG" && v.ActualDisposition == "OK") fn++;
            }
        }

        var fpr = (fp + tn) > 0 ? Math.Round(fp / (double)(fp + tn), 6) : 0.0;
        var fnr = (tp + fn) > 0 ? Math.Round(fn / (double)(tp + fn), 6) : 0.0;

        return new DefectErrorRateSummary(
            TruePositiveCount: tp,
            FalsePositiveCount: fp,
            TrueNegativeCount: tn,
            FalseNegativeCount: fn,
            FalsePositiveRate: fpr,
            FalseNegativeRate: fnr,
            TargetFalsePositiveRate: targetFpr,
            TargetFalseNegativeRate: targetFnr,
            FalsePositiveRateMet: fpr <= targetFpr,
            FalseNegativeRateMet: fnr <= targetFnr,
            PendingReviewCount: pending,
            HardSampleCount: hard,
            TotalReviewedCount: reviewed);
    }

    public async Task<ModelDriftReport> AnalyzeDriftAsync(
        string? modelId,
        string? modelVersion,
        int? windowSize,
        CancellationToken ct)
    {
        var take = Math.Clamp(windowSize ?? 200, 10, 2000);
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var reviewQuery = db.DefectReviewItems.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(modelVersion))
            reviewQuery = reviewQuery.Where(x => x.ModelVersion == modelVersion);

        var items = await reviewQuery
            .OrderByDescending(x => x.CreatedAt)
            .Take(take)
            .ToListAsync(ct);

        var baselineBins = new double[10];
        var currentBins = new double[10];
        var split = items.Count / 2;
        for (var i = 0; i < items.Count; i++)
        {
            var bin = Math.Clamp((int)Math.Floor(items[i].Confidence * 10), 0, 9);
            if (i < split) currentBins[bin]++;
            else baselineBins[bin]++;
        }

        if (baselineBins.Sum() == 0 && currentBins.Sum() > 0)
            Array.Copy(currentBins, baselineBins, 10);

        var features = new[]
        {
            new HistogramDriftInput("confidence", baselineBins, currentBins)
        };

        PerformanceDriftInput? perfInput = null;
        if (items.Count >= 4)
        {
            var baselineSlice = items.Skip(split).ToList();
            var currentSlice = items.Take(split).ToList();
            static (double acc, double miss, double fa) Stats(List<DefectReviewItemEntity> slice)
            {
                var judged = slice.Where(x => x.ReviewStatus != "Pending").ToList();
                if (judged.Count == 0) return (1.0, 0.0, 0.0);
                var fp = judged.Count(x => (x.ReviewResult ?? x.ReviewStatus) == "FalsePositive");
                var fn = judged.Count(x => (x.ReviewResult ?? x.ReviewStatus) == "MissedDefect");
                var total = (double)judged.Count;
                return (Math.Max(0, (total - fp - fn) / total), fn / total, fp / total);
            }

            var b = Stats(baselineSlice);
            var c = Stats(currentSlice);
            perfInput = new PerformanceDriftInput(
                ModelId: string.IsNullOrWhiteSpace(modelId) ? "defect-default" : modelId.Trim(),
                ModelVersion: modelVersion,
                BaselineAccuracy: b.acc,
                CurrentAccuracy: c.acc,
                BaselineMissRate: b.miss,
                CurrentMissRate: c.miss,
                BaselineFalseAlarmRate: b.fa,
                CurrentFalseAlarmRate: c.fa);
        }

        return ModelDriftAnalyzer.Analyze(features, perfInput);
    }

    private async Task<(string? ApprovedBy, string? ApprovalReason)> ResolveApprovalMetadataAsync(
        string? approvalId,
        string? approvedBy,
        string? approvalReason,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(approvalId) && string.IsNullOrWhiteSpace(approvedBy) && approvals is not null)
        {
            var approval = await approvals.GetAsync(approvalId, ct);
            approvedBy ??= approval?.DecidedBy;
            approvalReason ??= approval?.Note ?? approval?.Summary;
        }
        return (approvedBy, approvalReason);
    }
}
