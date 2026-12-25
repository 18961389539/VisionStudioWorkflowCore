using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VisionStudio.Algorithms;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Api.Storage.EfCore.Entities;
using VisionStudio.Engine.ExternalTrain;

namespace VisionStudio.Api.Modules.ModelPackage;

public sealed class ModelPackageApplicationService(
    ModelPackageService packages,
    ShapeModelAssetStore shapeAssets,
    ShapeModelAssetPackageService shapeAssetPackages,
    ShapeModelAssetGc shapeAssetGc,
    ShapeModelAssetExtraction shapeAssetExtraction,
    TemplateAssetStore templateAssets,
    WorkflowStore workflows,
    IVisionStudioDbFactory dbFactory,
    ModelPackageValidator validator)
{
    // --- Model Packages ---

    public IReadOnlyList<ModelPackageSummary> ListPackages() => packages.List();
    public ModelPackageDetail GetPackage(string id) => packages.Get(id);
    public ExternalTrainManifest PreflightPackage(ModelPackageImportRequest request) => packages.Preflight(request.SourcePath, request.ExpectedKind);
    public ModelPackageDetail ImportPackage(ModelPackageImportRequest request) => packages.Import(request);
    public ExternalTrainSmokeResult SmokePackage(string id, bool openOnnxSession) => packages.Smoke(id, openOnnxSession);
    public void DeletePackage(string id) => packages.Delete(id);

    // --- Model Governance (ONNX versions, SHA256, shadow comparisons, promote/rollback) ---

    public async Task<IReadOnlyList<OnnxModelVersionEntity>> ListOnnxModelVersionsAsync(
        string? packageId,
        string? modelName,
        CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var query = db.OnnxModelVersions.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(packageId))
            query = query.Where(x => x.PackageId == packageId);
        if (!string.IsNullOrWhiteSpace(modelName))
            query = query.Where(x => x.ModelName == modelName);

        return await query
            .OrderByDescending(x => x.CreatedAt)
            .Take(200)
            .ToListAsync(ct);
    }

    public async Task<OnnxModelVersionEntity> RegisterOnnxModelVersionAsync(
        RegisterOnnxModelVersionRequest request,
        string? actorName,
        CancellationToken ct)
    {
        validator.ValidateRegisterOnnxModelVersion(request);

        var actor = !string.IsNullOrWhiteSpace(request.Author)
            ? request.Author.Trim()
            : actorName ?? "system";
        var now = DateTimeOffset.UtcNow;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await dbFactory.BeginImmediateTransactionAsync(db, ct);

        var currentActive = await db.OnnxModelVersions.AsNoTracking()
            .FirstOrDefaultAsync(x => x.ModelName == request.ModelName.Trim() && x.IsActive, ct);

        var entity = new OnnxModelVersionEntity
        {
            Id = Guid.NewGuid().ToString("N"),
            PackageId = request.PackageId.Trim(),
            ModelName = request.ModelName.Trim(),
            Version = request.Version.Trim(),
            ExpectedSha256 = request.ExpectedSha256.Trim().ToLowerInvariant(),
            ActualSha256 = null,
            IsActive = false,
            IsTampered = false,
            Author = actor,
            Note = request.Note,
            CreatedAt = now,
            TrainingSetVersion = request.TrainingSetVersion,
            SampleSource = request.SampleSource,
            PromotionStatus = "Candidate"
        };

        db.OnnxModelVersions.Add(entity);
        if (currentActive is not null)
        {
            var comparison = await BuildComparisonReportAsync(db, currentActive, entity, null, actor, now, ct);
            db.DefectModelComparisonReports.Add(comparison);
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return entity;
    }

    public async Task<OnnxModelVersionEntity?> RollbackOnnxModelAsync(string id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await dbFactory.BeginImmediateTransactionAsync(db, ct);

        var target = await db.OnnxModelVersions.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id || x.PackageId == id, ct);
        if (target is null)
            return null;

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
        return target;
    }

    public async Task<ModelSha256VerificationResult?> VerifyOnnxModelSha256Async(string id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var target = await db.OnnxModelVersions.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id || x.PackageId == id, ct);
        if (target is null)
            return null;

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

        return new ModelSha256VerificationResult(
            target.Id,
            target.PackageId,
            target.ModelName,
            target.Version,
            target.ExpectedSha256,
            actualSha256,
            verified,
            isTampered,
            DateTimeOffset.UtcNow,
            details);
    }

    public async Task<IReadOnlyList<OnnxShadowComparisonEntity>> ListShadowComparisonsAsync(
        string? primaryModelId,
        string? shadowModelId,
        bool? disagreementsOnly,
        int? limit,
        CancellationToken ct)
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
        return await query
            .OrderByDescending(x => x.CreatedAt)
            .Take(take)
            .ToListAsync(ct);
    }

    public async Task<OnnxShadowComparisonEntity> RecordShadowComparisonAsync(
        CreateOnnxShadowComparisonRequest request,
        CancellationToken ct)
    {
        validator.ValidateCreateShadowComparison(request);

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
        return entity;
    }

    public async Task<(string? CandidateId, DefectModelComparisonReportEntity? Report)> CompareOnnxModelAsync(
        string id,
        CompareOnnxModelRequest? request,
        string? actorName,
        CancellationToken ct)
    {
        var actor = actorName ?? "system";
        var now = DateTimeOffset.UtcNow;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var candidate = await db.OnnxModelVersions.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id || x.PackageId == id, ct);
        if (candidate is null)
            return (null, null);

        OnnxModelVersionEntity? baseline = null;
        if (!string.IsNullOrWhiteSpace(request?.BaselineModelId))
        {
            baseline = await db.OnnxModelVersions.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == request.BaselineModelId || x.PackageId == request.BaselineModelId, ct);
        }
        baseline ??= await db.OnnxModelVersions.AsNoTracking()
            .Where(x => x.ModelName == candidate.ModelName && x.IsActive && x.Id != candidate.Id)
            .FirstOrDefaultAsync(ct);

        var report = await BuildComparisonReportAsync(db, baseline, candidate, request, actor, now, ct);
        db.DefectModelComparisonReports.Add(report);
        await db.SaveChangesAsync(ct);
        return (candidate.Id, report);
    }

    public async Task<IReadOnlyList<DefectModelComparisonReportEntity>?> ListModelComparisonsAsync(string id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var candidate = await db.OnnxModelVersions.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id || x.PackageId == id, ct);
        if (candidate is null)
            return null;

        return await db.DefectModelComparisonReports.AsNoTracking()
            .Where(x => x.CandidateModelId == candidate.Id)
            .OrderByDescending(x => x.CreatedAt)
            .Take(50)
            .ToListAsync(ct);
    }

    public async Task<OnnxModelVersionEntity?> PromoteOnnxModelAsync(string id, string? actorName, CancellationToken ct)
    {
        var actor = actorName ?? "system";
        var now = DateTimeOffset.UtcNow;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await dbFactory.BeginImmediateTransactionAsync(db, ct);

        var target = await db.OnnxModelVersions.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id || x.PackageId == id, ct);
        if (target is null)
            return null;

        if (target.IsTampered)
            throw new ApiValidationException($"Model version '{target.Id}' failed SHA256 integrity verification and cannot be promoted.");

        var baseline = await db.OnnxModelVersions.AsNoTracking()
            .FirstOrDefaultAsync(x => x.ModelName == target.ModelName && x.IsActive && x.Id != target.Id, ct);

        var latestReport = await db.DefectModelComparisonReports.AsNoTracking()
            .Where(x => x.CandidateModelId == target.Id)
            .OrderByDescending(x => x.CreatedAt)
            .FirstOrDefaultAsync(ct);

        if (latestReport is null)
        {
            latestReport = await BuildComparisonReportAsync(db, baseline, target, null, actor, now, ct);
            db.DefectModelComparisonReports.Add(latestReport);
            await db.SaveChangesAsync(ct);
        }

        if (!latestReport.Passed)
            throw new ApiValidationException($"Model version '{target.Id}' failed upgrade comparison check: {latestReport.Summary}");

        await db.OnnxModelVersions
            .Where(x => x.ModelName == target.ModelName && x.IsActive && x.Id != target.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.IsActive, false)
                .SetProperty(x => x.PromotionStatus, "RolledBack"), ct);

        await db.OnnxModelVersions
            .Where(x => x.Id == target.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.IsActive, true)
                .SetProperty(x => x.PromotionStatus, "Active"), ct);

        await tx.CommitAsync(ct);
        target.IsActive = true;
        target.PromotionStatus = "Active";
        return target;
    }

    // --- Shape Model Assets ---

    public Task<IReadOnlyList<ShapeModelAssetDescriptor>> ListShapeModelAssetsAsync(CancellationToken ct)
        => shapeAssets.ListAsync(ct);

    public Task<ShapeModelAssetDescriptor> CreateShapeModelAssetAsync(CreateShapeModelAssetRequest request, CancellationToken ct)
        => shapeAssets.CreateAsync(request, ct);

    public Task<ShapeModelAssetDescriptor?> GetShapeModelAssetAsync(string id, CancellationToken ct)
        => shapeAssets.GetAsync(id, ct);

    public Task<ShapeModelVersionInfo> AppendShapeModelVersionAsync(string id, AppendShapeModelVersionRequest request, CancellationToken ct)
        => shapeAssets.AppendVersionAsync(id, request, ct);

    public Task<ShapeModelVersionInfo?> GetShapeModelVersionAsync(string id, int version, CancellationToken ct)
        => shapeAssets.GetVersionAsync(id, version, ct);

    public Task<byte[]?> ReadShapeModelBytesAsync(string id, int version, CancellationToken ct)
        => shapeAssets.ReadBytesAsync(id, version, ct);

    public Task<(ShapeModelAssetPackage Package, byte[] Bytes)> ExportShapeModelAsync(string id, int version, CancellationToken ct)
        => shapeAssetPackages.ExportAsync(id, version, ct);

    public Task<ShapeModelAssetDescriptor> ImportShapeModelAsync(ShapeModelAssetPackage package, CancellationToken ct)
        => shapeAssetPackages.ImportAsync(package, ct);

    public Task<ShapeModelAssetGcPlan> PreviewShapeModelGcAsync(CancellationToken ct)
        => shapeAssetGc.PlanAsync(ct);

    public Task<ShapeModelAssetGcPlan> ApplyShapeModelGcAsync(GcApplyRequest request, CancellationToken ct)
    {
        validator.ValidateGcApply(request);
        return shapeAssetGc.ApplyAsync(ct);
    }

    public Task<ShapeModelAssetDescriptor?> UpdateShapeModelAssetAsync(string id, UpdateShapeModelAssetRequest request, CancellationToken ct)
        => shapeAssets.UpdateAsync(id, request.Name, request.Description, ct);

    public async Task<IReadOnlyList<ShapeModelAssetReference>?> GetShapeModelReferencesAsync(string id, CancellationToken ct)
    {
        if (await shapeAssets.GetAsync(id, ct) is null)
            return null;
        return await FindShapeModelReferencesAsync(id, workflows, ct);
    }

    public async Task<bool> DeleteShapeModelAssetAsync(string id, CancellationToken ct)
    {
        var references = await FindShapeModelReferencesAsync(id, workflows, ct);
        if (references.Count > 0)
            throw new ApiConflictException(
                $"Shape model asset '{id}' is referenced by {references.Count} workflow node(s): " +
                $"{string.Join(", ", references.Take(8).Select(x => $"{x.WorkflowId}/{x.NodeId}"))}. " +
                "Repoint or clear those nodes before deleting the asset.");
        return await shapeAssets.DeleteAsync(id, ct);
    }

    public async Task<ExtractShapeModelAssetResponse> ExtractShapeModelAssetAsync(ExtractShapeModelAssetRequest request, CancellationToken ct)
    {
        var result = await shapeAssetExtraction.ExtractAsync(
            request.WorkflowId, request.NodeId, request.Name, request.SourceImageSha256, request.CreatedBy, ct);
        return new ExtractShapeModelAssetResponse(
            result.AssetId, result.Version, result.Sha256, result.SizeBytes, result.Revision, result.RevisionRecordDeferred);
    }

    // --- Template Assets ---

    public Task<IReadOnlyList<TemplateAssetDescriptor>> ListTemplateAssetsAsync(CancellationToken ct)
        => templateAssets.ListAsync(ct);

    public Task<TemplateAssetDescriptor> CreateTemplateAssetAsync(CreateTemplateAssetRequest request, CancellationToken ct)
        => templateAssets.CreateAsync(request, ct);

    public Task<TemplateAssetDescriptor?> GetTemplateAssetAsync(string id, CancellationToken ct)
        => templateAssets.GetAsync(id, ct);

    public Task<TemplateAssetVersionInfo> AppendTemplateAssetVersionAsync(string id, AppendTemplateAssetVersionRequest request, CancellationToken ct)
        => templateAssets.AppendVersionAsync(id, request, ct);

    public Task<byte[]?> ReadTemplateAssetImageAsync(string id, int version, CancellationToken ct)
        => templateAssets.ReadImageAsync(id, version, ct);

    public async Task<bool> DeleteTemplateAssetAsync(string id, CancellationToken ct)
    {
        if (await templateAssets.GetAsync(id, ct) is null)
            return false;
        var references = await FindTemplateAssetReferencesAsync(id, workflows, ct);
        if (references.Count > 0)
            throw new ApiConflictException(
                $"Template asset '{id}' is referenced by {references.Count} workflow node(s): " +
                $"{string.Join(", ", references.Take(8).Select(x => $"{x.WorkflowId}/{x.NodeId}"))}. " +
                "Repoint or clear those nodes before deleting the asset.");
        return await templateAssets.DeleteAsync(id, ct);
    }

    internal static async Task<IReadOnlyList<ShapeModelAssetReference>> FindShapeModelReferencesAsync(
        string assetId, WorkflowStore workflows, CancellationToken ct)
    {
        var references = new List<ShapeModelAssetReference>();
        foreach (var summary in await workflows.ListAsync(ct))
        {
            var workflow = await workflows.LoadAsync(summary.Id, ct);
            if (workflow is null) continue;
            foreach (var node in workflow.Nodes)
            {
                if (node.Parameters is null || !node.Parameters.TryGetValue("modelAssetId", out var value)) continue;
                var text = value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
                if (string.Equals(text, assetId, StringComparison.OrdinalIgnoreCase))
                    references.Add(new ShapeModelAssetReference(workflow.Id, node.Id));
            }
        }
        return references;
    }

    internal static async Task<IReadOnlyList<TemplateAssetReference>> FindTemplateAssetReferencesAsync(
        string assetId, WorkflowStore workflows, CancellationToken ct)
    {
        var references = new List<TemplateAssetReference>();
        foreach (var summary in await workflows.ListAsync(ct))
        {
            var workflow = await workflows.LoadAsync(summary.Id, ct);
            if (workflow is null) continue;
            foreach (var node in workflow.Nodes)
            {
                if (!MatchingTemplateAsset.SupportsNode(node.Type) || node.Parameters is null) continue;
                if (!node.Parameters.TryGetValue("templateAssetId", out var value)) continue;
                var text = value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
                if (string.Equals(text?.Trim(), assetId, StringComparison.OrdinalIgnoreCase))
                    references.Add(new TemplateAssetReference(workflow.Id, node.Id));
            }
        }
        return references;
    }

    private static async Task<DefectModelComparisonReportEntity> BuildComparisonReportAsync(
        VisionStudioDbContext db,
        OnnxModelVersionEntity? baseline,
        OnnxModelVersionEntity candidate,
        CompareOnnxModelRequest? request,
        string actor,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var shadowRows = baseline is null
            ? new List<OnnxShadowComparisonEntity>()
            : await db.OnnxShadowComparisons.AsNoTracking()
                .Where(x => (x.PrimaryModelId == baseline.Id || x.PrimaryModelId == $"{baseline.ModelName}:{baseline.Version}")
                         && (x.ShadowModelId == candidate.Id || x.ShadowModelId == $"{candidate.ModelName}:{candidate.Version}"))
                .OrderByDescending(x => x.CreatedAt)
                .Take(500)
                .ToListAsync(ct);

        var baselineLatency = shadowRows.Count > 0 ? Math.Round(shadowRows.Average(x => x.PrimaryLatencyMs), 3) : 0.0;
        var candidateLatency = request?.CandidateLatencyMs
            ?? (shadowRows.Count > 0 ? Math.Round(shadowRows.Average(x => x.ShadowLatencyMs), 3) : 0.0);

        var baselineReviews = baseline is null
            ? new List<DefectReviewItemEntity>()
            : await db.DefectReviewItems.AsNoTracking()
                .Where(x => x.ModelVersion == baseline.Version && x.ReviewStatus != "Pending")
                .ToListAsync(ct);
        var candidateReviews = await db.DefectReviewItems.AsNoTracking()
            .Where(x => x.ModelVersion == candidate.Version && x.ReviewStatus != "Pending")
            .ToListAsync(ct);

        static (double fpr, double fnr, double acc) ComputeMetrics(List<DefectReviewItemEntity> rows)
        {
            if (rows.Count == 0) return (0.0, 0.0, 1.0);
            var fp = rows.Count(x => (x.ReviewResult ?? x.ReviewStatus) == "FalsePositive");
            var fn = rows.Count(x => (x.ReviewResult ?? x.ReviewStatus) == "MissedDefect");
            var total = (double)rows.Count;
            return (Math.Round(fp / total, 6), Math.Round(fn / total, 6), Math.Round(Math.Max(0, (total - fp - fn) / total), 6));
        }

        var (bFpr, bFnr, bAcc) = ComputeMetrics(baselineReviews);
        var (cFpr, cFnr, cAcc) = ComputeMetrics(candidateReviews);
        if (request?.CandidateFalsePositiveRate is { } reqFpr) cFpr = reqFpr;
        if (request?.CandidateFalseNegativeRate is { } reqFnr) cFnr = reqFnr;
        if (request?.CandidateAccuracy is { } reqAcc) cAcc = reqAcc;

        var maxFpr = request?.MaxFalsePositiveRate ?? 0.05;
        var maxFnr = request?.MaxFalseNegativeRate ?? 0.02;
        var passed = !candidate.IsTampered && cFpr <= maxFpr && cFnr <= maxFnr;
        var summary = passed
            ? $"Candidate {candidate.ModelName}:{candidate.Version} passed upgrade comparison (FPR={cFpr:P2}, FNR={cFnr:P2}, Acc={cAcc:P2})."
            : $"Candidate {candidate.ModelName}:{candidate.Version} failed upgrade comparison (FPR={cFpr:P2}<= {maxFpr:P2}, FNR={cFnr:P2}<= {maxFnr:P2}, tampered={candidate.IsTampered}).";

        var reportJson = JsonSerializer.Serialize(new
        {
            modelName = candidate.ModelName,
            baseline = baseline is null ? null : new { baseline.Id, baseline.Version, fpr = bFpr, fnr = bFnr, accuracy = bAcc, latencyMs = baselineLatency },
            candidate = new { candidate.Id, candidate.Version, fpr = cFpr, fnr = cFnr, accuracy = cAcc, latencyMs = candidateLatency },
            shadowSampleCount = shadowRows.Count,
            agreementRate = shadowRows.Count > 0 ? Math.Round(shadowRows.Count(x => x.Agreed) / (double)shadowRows.Count, 4) : (double?)null,
            passed,
            summary
        });

        return new DefectModelComparisonReportEntity
        {
            Id = Guid.NewGuid().ToString("N"),
            ModelName = candidate.ModelName,
            BaselineModelId = baseline?.Id,
            BaselineVersion = baseline?.Version,
            CandidateModelId = candidate.Id,
            CandidateVersion = candidate.Version,
            BaselineFalsePositiveRate = bFpr,
            CandidateFalsePositiveRate = cFpr,
            BaselineFalseNegativeRate = bFnr,
            CandidateFalseNegativeRate = cFnr,
            BaselineAccuracy = bAcc,
            CandidateAccuracy = cAcc,
            BaselineLatencyMs = baselineLatency,
            CandidateLatencyMs = candidateLatency,
            Passed = passed,
            Summary = summary,
            ReportJson = reportJson,
            GeneratedBy = actor,
            CreatedAt = now
        };
    }
}
