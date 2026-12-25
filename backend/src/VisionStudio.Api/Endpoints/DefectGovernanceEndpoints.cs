using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Api.Storage.EfCore.Entities;

namespace VisionStudio.Api.Endpoints;

public static class DefectGovernanceEndpoints
{
    public sealed record CreateDefectThresholdRequest(
        string RecipeId,
        string? NodeId,
        string ThresholdJson,
        string? Author = null,
        string? Note = null,
        bool Activate = false);

    public sealed record CreateDefectReviewItemRequest(
        string SampleRef,
        string? ImagePath = null,
        string? DatasetName = null,
        double Confidence = 0.0,
        string PredictedLabel = "Defect");

    public sealed record DecideDefectReviewRequest(
        string Decision,
        string? Reviewer = null,
        string? Note = null,
        bool FeedBackToDataset = false,
        string? TargetDatasetName = null);

    public static IEndpointRouteBuilder MapDefectGovernanceEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/defect/thresholds", async (
            string? recipeId,
            string? nodeId,
            bool? activeOnly,
            IVisionStudioDbFactory dbFactory,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var query = db.DefectThresholdVersions.AsNoTracking().AsQueryable();
            if (!string.IsNullOrWhiteSpace(recipeId))
                query = query.Where(x => x.RecipeId == recipeId);
            if (!string.IsNullOrWhiteSpace(nodeId))
                query = query.Where(x => x.NodeId == nodeId);
            if (activeOnly == true)
                query = query.Where(x => x.IsActive);

            var list = await query
                .OrderByDescending(x => x.CreatedAt)
                .ThenByDescending(x => x.Version)
                .Take(200)
                .ToListAsync(ct);
            return Results.Ok(list);
        }).Produces<IReadOnlyList<DefectThresholdVersionEntity>>()
          .RequireAuthorization(SecurityPolicies.Engineer);

        app.MapPost("/api/defect/thresholds", async (
            CreateDefectThresholdRequest request,
            HttpContext http,
            IVisionStudioDbFactory dbFactory,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.RecipeId))
                throw new ApiValidationException("recipeId is required.");

            var thresholdJson = string.IsNullOrWhiteSpace(request.ThresholdJson) ? "{}" : request.ThresholdJson.Trim();
            try
            {
                using var _ = JsonDocument.Parse(thresholdJson);
            }
            catch (JsonException ex)
            {
                throw new ApiValidationException($"thresholdJson must be valid JSON: {ex.Message}");
            }

            var actor = !string.IsNullOrWhiteSpace(request.Author)
                ? request.Author.Trim()
                : http.User.Identity?.Name ?? "system";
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

            db.DefectThresholdVersions.Add(entity);
            db.DefectThresholdAudits.Add(new DefectThresholdAuditEntity
            {
                Id = Guid.NewGuid().ToString("N"),
                VersionId = entity.Id,
                Action = request.Activate ? "CreatedAndActivated" : "Created",
                BeforeJson = previousActiveJson,
                AfterJson = JsonSerializer.Serialize(entity),
                Actor = actor,
                Timestamp = now
            });

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Results.Created($"/api/defect/thresholds/{entity.Id}", entity);
        }).Produces<DefectThresholdVersionEntity>(StatusCodes.Status201Created)
          .RequireEngineer("defect.threshold.create", "defect-threshold");

        app.MapPost("/api/defect/thresholds/{id}/activate", async (
            string id,
            HttpContext http,
            IVisionStudioDbFactory dbFactory,
            CancellationToken ct) =>
        {
            var actor = http.User.Identity?.Name ?? "system";
            var now = DateTimeOffset.UtcNow;

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await using var tx = await dbFactory.BeginImmediateTransactionAsync(db, ct);

            var target = await db.DefectThresholdVersions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (target is null)
                return Results.NotFound();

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
                Timestamp = now
            });

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Results.Ok(target);
        }).Produces<DefectThresholdVersionEntity>()
          .Produces(StatusCodes.Status404NotFound)
          .RequireEngineer("defect.threshold.activate", "defect-threshold");

        app.MapGet("/api/defect/thresholds/audits", async (
            string? versionId,
            int? limit,
            IVisionStudioDbFactory dbFactory,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var query = db.DefectThresholdAudits.AsNoTracking().AsQueryable();
            if (!string.IsNullOrWhiteSpace(versionId))
                query = query.Where(x => x.VersionId == versionId);

            var take = Math.Clamp(limit ?? 100, 1, 500);
            var audits = await query
                .OrderByDescending(x => x.Timestamp)
                .Take(take)
                .ToListAsync(ct);
            return Results.Ok(audits);
        }).Produces<IReadOnlyList<DefectThresholdAuditEntity>>()
          .RequireAuthorization(SecurityPolicies.Engineer);

        app.MapGet("/api/defect/reviews", async (
            string? status,
            string? datasetName,
            int? limit,
            IVisionStudioDbFactory dbFactory,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var query = db.DefectReviewItems.AsNoTracking().AsQueryable();
            if (!string.IsNullOrWhiteSpace(status))
                query = query.Where(x => x.ReviewStatus == status);
            if (!string.IsNullOrWhiteSpace(datasetName))
                query = query.Where(x => x.DatasetName == datasetName);

            var take = Math.Clamp(limit ?? 200, 1, 500);
            var items = await query
                .OrderByDescending(x => x.CreatedAt)
                .Take(take)
                .ToListAsync(ct);
            return Results.Ok(items);
        }).Produces<IReadOnlyList<DefectReviewItemEntity>>()
          .RequireAuthorization(SecurityPolicies.Engineer);

        app.MapPost("/api/defect/reviews", async (
            CreateDefectReviewItemRequest request,
            IVisionStudioDbFactory dbFactory,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.SampleRef))
                throw new ApiValidationException("sampleRef is required.");

            var entity = new DefectReviewItemEntity
            {
                Id = Guid.NewGuid().ToString("N"),
                SampleRef = request.SampleRef.Trim(),
                ImagePath = request.ImagePath,
                DatasetName = request.DatasetName,
                Confidence = request.Confidence,
                PredictedLabel = string.IsNullOrWhiteSpace(request.PredictedLabel) ? "Defect" : request.PredictedLabel.Trim(),
                ReviewStatus = "Pending",
                CreatedAt = DateTimeOffset.UtcNow
            };

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            db.DefectReviewItems.Add(entity);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/defect/reviews/{entity.Id}", entity);
        }).Produces<DefectReviewItemEntity>(StatusCodes.Status201Created)
          .RequireEngineer("defect.review.create", "defect-review");

        app.MapPost("/api/defect/reviews/{id}/decide", async (
            string id,
            DecideDefectReviewRequest request,
            HttpContext http,
            IVisionStudioDbFactory dbFactory,
            CancellationToken ct) =>
        {
            var normalizedDecision = request.Decision?.Trim() switch
            {
                "ConfirmedDefect" => "ConfirmedDefect",
                "FalsePositive" => "FalsePositive",
                _ => throw new ApiValidationException("decision must be 'ConfirmedDefect' or 'FalsePositive'.")
            };

            var reviewer = !string.IsNullOrWhiteSpace(request.Reviewer)
                ? request.Reviewer.Trim()
                : http.User.Identity?.Name ?? "engineer";
            var now = DateTimeOffset.UtcNow;

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await using var tx = await dbFactory.BeginImmediateTransactionAsync(db, ct);

            var existing = await db.DefectReviewItems.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (existing is null)
                return Results.NotFound();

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
                var expectedDisposition = normalizedDecision == "ConfirmedDefect" ? "NG" : "OK";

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
                    .SetProperty(x => x.ReviewStatus, normalizedDecision)
                    .SetProperty(x => x.Reviewer, reviewer)
                    .SetProperty(x => x.ReviewedAt, now)
                    .SetProperty(x => x.FedBackToDataset, fedBack)
                    .SetProperty(x => x.Note, request.Note ?? existing.Note), ct);

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            existing.ReviewStatus = normalizedDecision;
            existing.Reviewer = reviewer;
            existing.ReviewedAt = now;
            existing.FedBackToDataset = fedBack;
            existing.Note = request.Note ?? existing.Note;
            return Results.Ok(existing);
        }).Produces<DefectReviewItemEntity>()
          .Produces(StatusCodes.Status404NotFound)
          .RequireEngineer("defect.review.decide", "defect-review");

        return app;
    }
}
