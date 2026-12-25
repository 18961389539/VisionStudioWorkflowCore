using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Api.Storage.EfCore.Entities;

namespace VisionStudio.Api.Endpoints;

public static class OcrTemplateEndpoints
{
    public sealed record CreateOcrTemplateRequest(
        string TemplateName,
        string? ExpectedText = null,
        string? Charset = null,
        string? RegexPattern = null,
        string? PositionalPattern = null,
        string? ExpectedPositionsJson = null,
        double MinCharConfidence = 0.6,
        bool Activate = false,
        string? Author = null);

    public static IEndpointRouteBuilder MapOcrTemplateEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/ocr/templates", async (
            string? templateName,
            bool? activeOnly,
            IVisionStudioDbFactory dbFactory,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var query = db.OcrTemplateVersions.AsNoTracking().AsQueryable();
            if (!string.IsNullOrWhiteSpace(templateName))
                query = query.Where(x => x.TemplateName == templateName);
            if (activeOnly == true)
                query = query.Where(x => x.IsActive);

            var list = await query
                .OrderByDescending(x => x.CreatedAt)
                .ThenByDescending(x => x.Version)
                .Take(200)
                .ToListAsync(ct);
            return Results.Ok(list);
        }).Produces<IReadOnlyList<OcrTemplateVersionEntity>>()
          .RequireAuthorization(SecurityPolicies.Engineer);

        app.MapPost("/api/ocr/templates", async (
            CreateOcrTemplateRequest request,
            HttpContext http,
            IVisionStudioDbFactory dbFactory,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.TemplateName))
                throw new ApiValidationException("templateName is required.");

            var positionsJson = string.IsNullOrWhiteSpace(request.ExpectedPositionsJson) ? "[]" : request.ExpectedPositionsJson.Trim();
            try
            {
                using var _ = JsonDocument.Parse(positionsJson);
            }
            catch (JsonException ex)
            {
                throw new ApiValidationException($"expectedPositionsJson must be valid JSON: {ex.Message}");
            }

            var actor = !string.IsNullOrWhiteSpace(request.Author)
                ? request.Author.Trim()
                : http.User.Identity?.Name ?? "system";
            var now = DateTimeOffset.UtcNow;
            var name = request.TemplateName.Trim();

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await using var tx = await dbFactory.BeginImmediateTransactionAsync(db, ct);

            var latestVersion = await db.OcrTemplateVersions
                .Where(x => x.TemplateName == name)
                .Select(x => (int?)x.Version)
                .MaxAsync(ct) ?? 0;

            if (request.Activate)
            {
                await db.OcrTemplateVersions
                    .Where(x => x.TemplateName == name && x.IsActive)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false), ct);
            }

            var entity = new OcrTemplateVersionEntity
            {
                Id = Guid.NewGuid().ToString("N"),
                TemplateName = name,
                Version = latestVersion + 1,
                ExpectedText = request.ExpectedText,
                Charset = request.Charset,
                RegexPattern = request.RegexPattern,
                PositionalPattern = request.PositionalPattern,
                ExpectedPositionsJson = positionsJson,
                MinCharConfidence = Math.Clamp(request.MinCharConfidence, 0.0, 1.0),
                IsActive = request.Activate,
                Author = actor,
                CreatedAt = now
            };

            db.OcrTemplateVersions.Add(entity);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Results.Created($"/api/ocr/templates/{entity.Id}", entity);
        }).Produces<OcrTemplateVersionEntity>(StatusCodes.Status201Created)
          .RequireEngineer("ocr.template.create", "ocr-template");

        app.MapPost("/api/ocr/templates/{id}/activate", async (
            string id,
            IVisionStudioDbFactory dbFactory,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await using var tx = await dbFactory.BeginImmediateTransactionAsync(db, ct);

            var target = await db.OcrTemplateVersions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (target is null)
                return Results.NotFound();

            await db.OcrTemplateVersions
                .Where(x => x.TemplateName == target.TemplateName && x.IsActive && x.Id != id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false), ct);

            await db.OcrTemplateVersions
                .Where(x => x.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, true), ct);

            await tx.CommitAsync(ct);
            target.IsActive = true;
            return Results.Ok(target);
        }).Produces<OcrTemplateVersionEntity>()
          .Produces(StatusCodes.Status404NotFound)
          .RequireEngineer("ocr.template.activate", "ocr-template");

        return app;
    }
}
