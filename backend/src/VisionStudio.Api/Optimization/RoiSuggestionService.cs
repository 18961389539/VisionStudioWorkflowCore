namespace VisionStudio.Api.Optimization;

public sealed record RoiRect(double X, double Y, double Width, double Height)
{
    public double Area => Math.Max(0, Width) * Math.Max(0, Height);

    public bool Intersects(RoiRect other) =>
        X < other.X + other.Width && X + Width > other.X &&
        Y < other.Y + other.Height && Y + Height > other.Y;

    public double IntersectionArea(RoiRect other)
    {
        var ix0 = Math.Max(X, other.X);
        var iy0 = Math.Max(Y, other.Y);
        var ix1 = Math.Min(X + Width, other.X + other.Width);
        var iy1 = Math.Min(Y + Height, other.Y + other.Height);
        return Math.Max(0, ix1 - ix0) * Math.Max(0, iy1 - iy0);
    }

    public double Iou(RoiRect other)
    {
        var inter = IntersectionArea(other);
        var union = Area + other.Area - inter;
        return union > 1e-9 ? inter / union : 0.0;
    }
}

public sealed record RoiSampleInput(
    string SampleId,
    string PartId,
    string BatchId,
    bool IsPositive,
    RoiRect? TargetBoxInSample,
    double Dx,
    double Dy,
    double AngleDeg,
    bool Occluded = false,
    double EdgeContrast = 40.0,
    double TextureUniqueness = 0.8);

public sealed record RoiSuggestionRequest(
    string WorkflowId,
    string NodeId,
    string ReferenceVersion,
    string TaskKind,
    RoiRect SearchBounds,
    IReadOnlyList<RoiRect> ExcludeZones,
    IReadOnlyList<RoiSampleInput> Samples,
    double ValidationFraction = 0.2,
    int Seed = 42);

public sealed record RoiCandidateScoreBreakdown(
    double TargetCoverage,
    double FalsePositiveRate,
    double EdgeOrTextureScore,
    double StabilityScore,
    double OverallScore);

public sealed record RoiCandidateSuggestion(
    string CandidateId,
    RoiRect Rect,
    RoiCandidateScoreBreakdown ScoreBreakdown,
    IReadOnlyList<string> FailedSampleIds,
    string ReferenceVersion);

public sealed record RoiSuggestionResult(
    IReadOnlyList<RoiCandidateSuggestion> Candidates,
    int DevSampleCount,
    int ValSampleCount,
    int CrossSetPartLeakCount,
    bool HasUsableCandidates,
    string Reason);

public sealed record RoiApplyRequest(
    string ExpectedReferenceVersion,
    string CurrentReferenceVersion,
    bool ManuallyModifiedAfterSuggestion,
    RoiRect? ExistingManualRoi,
    RoiCandidateSuggestion SelectedCandidate);

public sealed record RoiApplyResult(
    bool Applied,
    bool Invalidated,
    RoiRect? ResultingRoi,
    string Reason);

public sealed class RoiSuggestionService
{
    public RoiSuggestionResult Suggest(RoiSuggestionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Samples.Count == 0)
            return new RoiSuggestionResult([], 0, 0, 0, false, "no-samples");

        // Group by PartId + BatchId and isolate validation set (zero PartId overlap)
        var partGroups = request.Samples
            .GroupBy(s => s.PartId, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var valPartCount = partGroups.Length > 1
            ? Math.Max(1, (int)Math.Round(partGroups.Length * Math.Clamp(request.ValidationFraction, 0.0, 0.5)))
            : 0;

        var valParts = new HashSet<string>(
            partGroups.Take(valPartCount).Select(g => g.Key),
            StringComparer.OrdinalIgnoreCase);

        var devSamples = request.Samples.Where(s => !valParts.Contains(s.PartId)).ToArray();
        var valSamples = request.Samples.Where(s => valParts.Contains(s.PartId)).ToArray();

        var devPartSet = new HashSet<string>(devSamples.Select(s => s.PartId), StringComparer.OrdinalIgnoreCase);
        var crossLeak = valSamples.Count(s => devPartSet.Contains(s.PartId));

        // Transform positive dev samples back to canonical reference frame
        var refBoxes = new List<RoiRect>();
        var occludedIds = new List<string>();
        foreach (var s in devSamples.Where(s => s.IsPositive))
        {
            if (s.Occluded || s.TargetBoxInSample is null)
            {
                occludedIds.Add(s.SampleId);
                continue;
            }
            var tb = s.TargetBoxInSample;
            // Inverse translation back to reference frame
            refBoxes.Add(new RoiRect(tb.X - s.Dx, tb.Y - s.Dy, tb.Width, tb.Height));
        }

        if (refBoxes.Count == 0)
            return new RoiSuggestionResult([], devSamples.Length, valSamples.Length, crossLeak, false, "all-samples-occluded");

        // Bounding union of reference boxes + multi-scale candidates
        var minX = Math.Max(request.SearchBounds.X, refBoxes.Min(b => b.X));
        var minY = Math.Max(request.SearchBounds.Y, refBoxes.Min(b => b.Y));
        var maxX = Math.Min(request.SearchBounds.X + request.SearchBounds.Width, refBoxes.Max(b => b.X + b.Width));
        var maxY = Math.Min(request.SearchBounds.Y + request.SearchBounds.Height, refBoxes.Max(b => b.Y + b.Height));

        var baseW = Math.Max(4.0, maxX - minX);
        var baseH = Math.Max(4.0, maxY - minY);
        var cx = minX + baseW * 0.5;
        var cy = minY + baseH * 0.5;

        var scales = new[] { 1.0, 1.1, 1.25, 0.9 };
        var scored = new List<RoiCandidateSuggestion>();

        for (var i = 0; i < scales.Length; i++)
        {
            var sc = scales[i];
            var cw = baseW * sc;
            var ch = baseH * sc;
            var cand = ClampToBounds(new RoiRect(cx - cw * 0.5, cy - ch * 0.5, cw, ch), request.SearchBounds);
            if (cand.Area <= 0) continue;

            // Reject candidates intersecting any hard exclude zone
            if (request.ExcludeZones.Any(ez => cand.Intersects(ez)))
                continue;

            var failedIds = new List<string>(occludedIds);
            var covSum = 0.0;
            var posCount = 0;
            foreach (var s in devSamples.Where(s => s.IsPositive && !s.Occluded && s.TargetBoxInSample is not null))
            {
                posCount++;
                var tbRef = new RoiRect(s.TargetBoxInSample!.X - s.Dx, s.TargetBoxInSample.Y - s.Dy,
                    s.TargetBoxInSample.Width, s.TargetBoxInSample.Height);
                var cov = tbRef.Area > 0 ? cand.IntersectionArea(tbRef) / tbRef.Area : 0.0;
                covSum += cov;
                if (cov < 0.90) failedIds.Add(s.SampleId);
            }

            var avgCov = posCount > 0 ? covSum / posCount : 0.0;
            var negSamples = devSamples.Where(s => !s.IsPositive).ToArray();
            var fpRate = negSamples.Length > 0
                ? (double)negSamples.Count(n => n.TargetBoxInSample is not null && cand.Intersects(n.TargetBoxInSample)) / negSamples.Length
                : 0.0;

            var qualityScore = request.TaskKind.ToLowerInvariant() switch
            {
                "caliper" => devSamples.Average(s => Math.Clamp(s.EdgeContrast / 100.0, 0, 1)),
                "template" => devSamples.Average(s => Math.Clamp(s.TextureUniqueness, 0, 1)),
                _ => avgCov
            };

            var overall = Math.Clamp(avgCov * 0.6 + qualityScore * 0.3 + (1.0 - fpRate) * 0.1, 0.0, 1.0);
            scored.Add(new RoiCandidateSuggestion(
                CandidateId: $"roi-cand-{i + 1}",
                Rect: cand,
                ScoreBreakdown: new RoiCandidateScoreBreakdown(avgCov, fpRate, qualityScore, 1.0 - fpRate, overall),
                FailedSampleIds: failedIds,
                ReferenceVersion: request.ReferenceVersion));
        }

        // Deduplicate highly overlapping candidates (IoU > 0.85), keep at most 3
        var deduped = new List<RoiCandidateSuggestion>();
        foreach (var cand in scored.OrderByDescending(c => c.ScoreBreakdown.OverallScore))
        {
            if (deduped.Any(existing => existing.Rect.Iou(cand.Rect) > 0.85))
                continue;
            deduped.Add(cand);
            if (deduped.Count == 3) break;
        }

        return new RoiSuggestionResult(
            Candidates: deduped,
            DevSampleCount: devSamples.Length,
            ValSampleCount: valSamples.Length,
            CrossSetPartLeakCount: crossLeak,
            HasUsableCandidates: deduped.Count > 0,
            Reason: deduped.Count > 0 ? "ok" : "no-valid-candidate-outside-exclude-zones");
    }

    public RoiApplyResult ApplySuggestion(RoiApplyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!string.Equals(request.ExpectedReferenceVersion, request.CurrentReferenceVersion, StringComparison.Ordinal))
        {
            return new RoiApplyResult(false, true, request.ExistingManualRoi, "reference-changed-invalidated");
        }
        if (request.ManuallyModifiedAfterSuggestion)
        {
            return new RoiApplyResult(false, false, request.ExistingManualRoi, "manual-roi-protected");
        }
        return new RoiApplyResult(true, false, request.SelectedCandidate.Rect, "applied");
    }

    private static RoiRect ClampToBounds(RoiRect r, RoiRect bounds)
    {
        var x0 = Math.Max(bounds.X, r.X);
        var y0 = Math.Max(bounds.Y, r.Y);
        var x1 = Math.Min(bounds.X + bounds.Width, r.X + r.Width);
        var y1 = Math.Min(bounds.Y + bounds.Height, r.Y + r.Height);
        return new RoiRect(x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
    }
}
