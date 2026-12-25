using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Api.Storage.EfCore.Entities;

namespace VisionStudio.Api.Endpoints;

public static class ModelGovernanceEndpoints
{
    public sealed record RegisterOnnxModelVersionRequest(
        string PackageId,
        string ModelName,
        string Version,
        string ExpectedSha256,
        bool Activate = false,
        string? Author = null,
        string? Note = null);

    public sealed record ModelSha256VerificationResult(
        string Id,
        string PackageId,
        string ModelName,
        string Version,
        string ExpectedSha256,
        string? ActualSha256,
        bool Verified,
        bool IsTampered,
        DateTimeOffset CheckedAt,
        string Details);

    public sealed record CreateOnnxShadowComparisonRequest(
        string PrimaryModelId,
        string ShadowModelId,
        string SampleRef,
        string PrimaryLabel,
        string ShadowLabel,
        double PrimaryConfidence,
        double ShadowConfidence,
        double PrimaryLatencyMs = 0,
        double ShadowLatencyMs = 0,
        bool? Agreed = null);

    public static IEndpointRouteBuilder MapModelGovernanceEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/model-packages/versions", async (
            string? packageId,
            string? modelName,
            IVisionStudioDbFactory dbFactory,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var query = db.OnnxModelVersions.AsNoTracking().AsQueryable();
            if (!string.IsNullOrWhiteSpace(packageId))
                query = query.Where(x => x.PackageId == packageId);
            if (!string.IsNullOrWhiteSpace(modelName))
                query = query.Where(x => x.ModelName == modelName);

            var list = await query
                .OrderByDescending(x => x.CreatedAt)
                .Take(200)
                .ToListAsync(ct);
            return Results.Ok(list);
        }).Produces<IReadOnlyList<OnnxModelVersionEntity>>()
          .RequireAuthorization(SecurityPolicies.Engineer);

        app.MapPost("/api/model-packages/versions", async (
            RegisterOnnxModelVersionRequest request,
            HttpContext http,
            IVisionStudioDbFactory dbFactory,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.PackageId))
                throw new ApiValidationException("packageId is required.");
            if (string.IsNullOrWhiteSpace(request.ModelName))
                throw new ApiValidationException("modelName is required.");
            if (string.IsNullOrWhiteSpace(request.Version))
                throw new ApiValidationException("version is required.");
            if (string.IsNullOrWhiteSpace(request.ExpectedSha256))
                throw new ApiValidationException("expectedSha256 is required.");

            var actor = !string.IsNullOrWhiteSpace(request.Author)
                ? request.Author.Trim()
                : http.User.Identity?.Name ?? "system";
            var now = DateTimeOffset.UtcNow;

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await using var tx = await dbFactory.BeginImmediateTransactionAsync(db, ct);

            if (request.Activate)
            {
                await db.OnnxModelVersions
                    .Where(x => x.ModelName == request.ModelName.Trim() && x.IsActive)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false), ct);
            }

            var entity = new OnnxModelVersionEntity
            {
                Id = Guid.NewGuid().ToString("N"),
                PackageId = request.PackageId.Trim(),
                ModelName = request.ModelName.Trim(),
                Version = request.Version.Trim(),
                ExpectedSha256 = request.ExpectedSha256.Trim().ToLowerInvariant(),
                ActualSha256 = null,
                IsActive = request.Activate,
                IsTampered = false,
                Author = actor,
                Note = request.Note,
                CreatedAt = now
            };

            db.OnnxModelVersions.Add(entity);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Results.Created($"/api/model-packages/versions/{entity.Id}", entity);
        }).Produces<OnnxModelVersionEntity>(StatusCodes.Status201Created)
          .RequireEngineer("model-package.version.create", "model-package");

        app.MapPost("/api/model-packages/{id}/rollback", async (
            string id,
            IVisionStudioDbFactory dbFactory,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await using var tx = await dbFactory.BeginImmediateTransactionAsync(db, ct);

            var target = await db.OnnxModelVersions.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == id || x.PackageId == id, ct);
            if (target is null)
                return Results.NotFound();

            if (target.IsTampered)
                throw new ApiValidationException($"Model version '{target.Id}' failed SHA256 integrity verification and cannot be rolled back.");

            await db.OnnxModelVersions
                .Where(x => x.ModelName == target.ModelName && x.IsActive && x.Id != target.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false), ct);

            await db.OnnxModelVersions
                .Where(x => x.Id == target.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, true), ct);

            await tx.CommitAsync(ct);
            target.IsActive = true;
            return Results.Ok(target);
        }).Produces<OnnxModelVersionEntity>()
          .Produces(StatusCodes.Status404NotFound)
          .RequireEngineer("model-package.rollback", "model-package");

        app.MapGet("/api/model-packages/{id}/verify-sha256", async (
            string id,
            IVisionStudioDbFactory dbFactory,
            ModelPackageService packages,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var target = await db.OnnxModelVersions.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == id || x.PackageId == id, ct);
            if (target is null)
                return Results.NotFound();

            string? actualSha256 = target.ActualSha256;
            var details = "Checked against stored record.";

            var packageDir = Path.Combine(packages.Root, target.PackageId);
            if (Directory.Exists(packageDir))
            {
                var onnxFiles = Directory.GetFiles(packageDir, "*.onnx", SearchOption.AllDirectories);
                if (onnxFiles.Length > 0)
                {
                    await using var stream = File.OpenRead(onnxFiles[0]);
                    var hash = await SHA256.HashDataAsync(stream, ct);
                    actualSha256 = Convert.ToHexString(hash).ToLowerInvariant();
                    details = $"Computed SHA256 from '{Path.GetFileName(onnxFiles[0])}'.";
                }
                else
                {
                    details = "Package directory exists but contains no .onnx file.";
                }
            }

            var verified = !string.IsNullOrWhiteSpace(actualSha256) &&
                           string.Equals(actualSha256, target.ExpectedSha256, StringComparison.OrdinalIgnoreCase);
            var isTampered = !string.IsNullOrWhiteSpace(actualSha256) && !verified;

            await db.OnnxModelVersions
                .Where(x => x.Id == target.Id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.ActualSha256, actualSha256)
                    .SetProperty(x => x.IsTampered, isTampered), ct);

            return Results.Ok(new ModelSha256VerificationResult(
                target.Id,
                target.PackageId,
                target.ModelName,
                target.Version,
                target.ExpectedSha256,
                actualSha256,
                verified,
                isTampered,
                DateTimeOffset.UtcNow,
                details));
        }).Produces<ModelSha256VerificationResult>()
          .Produces(StatusCodes.Status404NotFound)
          .RequireAuthorization(SecurityPolicies.Engineer);

        app.MapGet("/api/onnx/shadow-comparisons", async (
            string? primaryModelId,
            string? shadowModelId,
            bool? disagreementsOnly,
            int? limit,
            IVisionStudioDbFactory dbFactory,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var query = db.OnnxShadowComparisons.AsNoTracking().AsQueryable();
            if (!string.IsNullOrWhiteSpace(primaryModelId))
                query = query.Where(x => x.PrimaryModelId == primaryModelId);
            if (!string.IsNullOrWhiteSpace(shadowModelId))
                query = query.Where(x => x.ShadowModelId == shadowModelId);
            if (disagreementsOnly == true)
                query = query.Where(x => !x.Agreed);

            var take = Math.Clamp(limit ?? 200, 1, 500);
            var list = await query
                .OrderByDescending(x => x.CreatedAt)
                .Take(take)
                .ToListAsync(ct);
            return Results.Ok(list);
        }).Produces<IReadOnlyList<OnnxShadowComparisonEntity>>()
          .RequireAuthorization(SecurityPolicies.Engineer);

        app.MapPost("/api/onnx/shadow-comparisons", async (
            CreateOnnxShadowComparisonRequest request,
            IVisionStudioDbFactory dbFactory,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.PrimaryModelId) || string.IsNullOrWhiteSpace(request.ShadowModelId))
                throw new ApiValidationException("primaryModelId and shadowModelId are required.");
            if (string.IsNullOrWhiteSpace(request.SampleRef))
                throw new ApiValidationException("sampleRef is required.");

            var agreed = request.Agreed ?? string.Equals(request.PrimaryLabel, request.ShadowLabel, StringComparison.OrdinalIgnoreCase);
            var entity = new OnnxShadowComparisonEntity
            {
                Id = Guid.NewGuid().ToString("N"),
                PrimaryModelId = request.PrimaryModelId.Trim(),
                ShadowModelId = request.ShadowModelId.Trim(),
                SampleRef = request.SampleRef.Trim(),
                PrimaryLabel = request.PrimaryLabel,
                ShadowLabel = request.ShadowLabel,
                PrimaryConfidence = request.PrimaryConfidence,
                ShadowConfidence = request.ShadowConfidence,
                Agreed = agreed,
                PrimaryLatencyMs = request.PrimaryLatencyMs,
                ShadowLatencyMs = request.ShadowLatencyMs,
                CreatedAt = DateTimeOffset.UtcNow
            };

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            db.OnnxShadowComparisons.Add(entity);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/onnx/shadow-comparisons/{entity.Id}", entity);
        }).Produces<OnnxShadowComparisonEntity>(StatusCodes.Status201Created)
          .RequireEngineer("onnx.shadow.record", "onnx-shadow");

        return app;
    }
}
