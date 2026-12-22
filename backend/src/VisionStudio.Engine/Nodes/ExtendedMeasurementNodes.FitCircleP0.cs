using System.Globalization;
using System.Text.Json;
using VisionStudio.Algorithms;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

public sealed partial class FitCircleNode
{
    private const double ConfidenceEllipseLevel = 0.95;

    private sealed record CircleCompetition(
        double PrimaryScore,
        double RunnerUpScore,
        double ScoreGap,
        int SupportGap,
        double RmsGap,
        double OverlapRatio,
        bool Concentric,
        double CenterDistance,
        double RadiusDifference,
        string PrimaryEdgePolarity,
        string RunnerUpEdgePolarity,
        string InnerOuterPolarity,
        bool GeometryClose,
        bool CloseSupport,
        bool CloseRms,
        bool Ambiguous,
        bool HasRunnerUp,
        double? RunnerUpRadius,
        int? RunnerUpInlierCount,
        double? RunnerUpRmsError,
        double? RunnerUpCenterX,
        double? RunnerUpCenterY,
        double? RunnerUpTheoreticalRadiusDeviation,
        double? RunnerUpExpectedCenterDistance,
        double? RunnerUpCenterConsistency);

    private static VisionPoint2D? ResolveExpectedCenter(NodeExecutionContext context, NodeDefinition node)
    {
        if (context.TryGetValue("expectedCenter", out var input))
        {
            var point = input.Require<VisionPoint2D>("expectedCenter");
            if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
                throw new InvalidOperationException("measure.fitCircle expectedCenter must be finite.");
            return point;
        }
        var raw = (node.GetString("expectedCenter", string.Empty) ?? string.Empty).Trim();
        if (raw.Length > 0)
        {
            VisionPoint2D? parsed = null;
            try
            {
                using var document = JsonDocument.Parse(raw);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("x", out var xElement) && root.TryGetProperty("y", out var yElement)
                    && xElement.TryGetDouble(out var x) && yElement.TryGetDouble(out var y))
                    parsed = new VisionPoint2D(x, y);
                else if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() >= 2
                    && root[0].TryGetDouble(out var ax) && root[1].TryGetDouble(out var ay))
                    parsed = new VisionPoint2D(ax, ay);
            }
            catch (JsonException)
            {
                var parts = raw.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2
                    && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var sx)
                    && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var sy))
                    parsed = new VisionPoint2D(sx, sy);
            }
            if (parsed is null)
                throw new InvalidOperationException("measure.fitCircle expectedCenter must be a point, [x,y] or {\"x\":...,\"y\":...} JSON.");
            if (!double.IsFinite(parsed.Value.X) || !double.IsFinite(parsed.Value.Y))
                throw new InvalidOperationException("measure.fitCircle expectedCenter must be finite.");
            return parsed;
        }
        return null;
    }

    private static string NormalizeSmallArcPolicy(string raw)
    {
        var text = (raw ?? string.Empty).Trim().ToLowerInvariant().Replace("-", string.Empty).Replace("_", string.Empty);
        return text switch
        {
            "" or "auto" or "standard" => "auto",
            "allow" or "off" or "none" => "allow",
            "warn" or "warning" => "warn",
            "requireprior" or "priorrequired" or "prior" or "priors" => "requirePrior",
            "reject" or "disallow" => "reject",
            "warnonly" => "warn",
            "strict" => "strict",
            _ => throw new InvalidOperationException("measure.fitCircle smallArcPolicy must be auto, allow, warn, requirePrior, reject or strict.")
        };
    }

    private static string ArcRiskLevel(double coverageDeg) => coverageDeg switch
    {
        >= 270 => "normal",
        >= 180 => "checkDistribution",
        >= 90 => "enhancedStability",
        >= 45 => "priorRecommended",
        _ => "highRisk"
    };

    private static double CandidateScore(CircleFitting.CircleCandidate candidate)
    {
        var radius = Math.Max(1e-9, candidate.Circle.Radius);
        var penalty = Math.Min(0.9, candidate.RmsError / radius);
        return candidate.InlierCount * (1 - penalty);
    }

    private static string CandidateEdgePolarity(int index, IReadOnlyList<CircleFitting.CircleCandidate> candidates)
    {
        var candidate = candidates[index];
        var bestOther = -1;
        var bestDistance = double.PositiveInfinity;
        for (var j = 0; j < candidates.Count; j++)
        {
            if (j == index) continue;
            var other = candidates[j];
            var distance = Math.Sqrt((candidate.Circle.X - other.Circle.X) * (candidate.Circle.X - other.Circle.X)
                + (candidate.Circle.Y - other.Circle.Y) * (candidate.Circle.Y - other.Circle.Y));
            if (distance < bestDistance) { bestDistance = distance; bestOther = j; }
        }
        if (bestOther < 0) return "standalone";
        var reference = candidates[bestOther];
        var tolerance = Math.Max(1.0, 0.05 * Math.Max(candidate.Circle.Radius, reference.Circle.Radius));
        if (bestDistance > tolerance) return "standalone";
        var radiusTolerance = Math.Max(1e-6, 0.01 * Math.Max(candidate.Circle.Radius, reference.Circle.Radius));
        if (candidate.Circle.Radius < reference.Circle.Radius - radiusTolerance) return "inner";
        if (candidate.Circle.Radius > reference.Circle.Radius + radiusTolerance) return "outer";
        return "same";
    }

    private static double DiskOverlapRatio(VisionCircle first, VisionCircle second)
    {
        var r1 = Math.Max(0, first.Radius);
        var r2 = Math.Max(0, second.Radius);
        if (r1 <= 1e-12 || r2 <= 1e-12) return 0;
        var dx = first.X - second.X;
        var dy = first.Y - second.Y;
        var d = Math.Sqrt(dx * dx + dy * dy);
        var area1 = Math.PI * r1 * r1;
        var area2 = Math.PI * r2 * r2;
        if (d >= r1 + r2 - 1e-12) return 0;
        if (d <= Math.Abs(r1 - r2) + 1e-12)
        {
            var small = Math.Min(r1, r2);
            var large = Math.Max(r1, r2);
            return (small * small) / (large * large);
        }
        var cos1 = Math.Clamp((d * d + r1 * r1 - r2 * r2) / (2 * d * r1), -1, 1);
        var cos2 = Math.Clamp((d * d + r2 * r2 - r1 * r1) / (2 * d * r2), -1, 1);
        var term = (-d + r1 + r2) * (d + r1 - r2) * (d - r1 + r2) * (d + r1 + r2);
        var intersection = r1 * r1 * Math.Acos(cos1) + r2 * r2 * Math.Acos(cos2) - 0.5 * Math.Sqrt(Math.Max(0, term));
        var union = area1 + area2 - intersection;
        return union > 1e-12 ? Math.Clamp(intersection / union, 0, 1) : 0;
    }

    private static CircleCompetition EvaluateCompetition(
        IReadOnlyList<CircleFitting.CircleCandidate> candidates, double expectedRadius, VisionPoint2D? expectedCenter)
    {
        if (candidates.Count == 0)
            return new(0, 0, 0, 0, 0, 0, false, 0, 0, "standalone", "standalone", "none", false, false, false, false, false,
                null, null, null, null, null, null, null, null);
        var primary = candidates[0];
        var primaryScore = CandidateScore(primary);
        var primaryPolarity = CandidateEdgePolarity(0, candidates);
        if (candidates.Count == 1)
            return new(primaryScore, 0, primaryScore, 0, 0, 0, false, 0, 0, primaryPolarity, "standalone", "none", false, false, false, false, false,
                null, null, null, null, null, null, null, null);
        var runner = candidates[1];
        var runnerScore = CandidateScore(runner);
        var dx = primary.Circle.X - runner.Circle.X;
        var dy = primary.Circle.Y - runner.Circle.Y;
        var centerDistance = Math.Sqrt(dx * dx + dy * dy);
        var radiusDifference = primary.Circle.Radius - runner.Circle.Radius;
        var maxRadius = Math.Max(primary.Circle.Radius, runner.Circle.Radius);
        var maxRms = Math.Max(primary.RmsError, runner.RmsError);
        var overlap = DiskOverlapRatio(primary.Circle, runner.Circle);
        var concentricTolerance = Math.Max(1.0, 0.05 * maxRadius);
        var concentric = centerDistance <= concentricTolerance;
        var radiusTolerance = Math.Max(1e-6, 0.01 * maxRadius);
        var primaryPolarityForPair = concentric
            ? (primary.Circle.Radius < runner.Circle.Radius - radiusTolerance ? "inner"
                : primary.Circle.Radius > runner.Circle.Radius + radiusTolerance ? "outer" : "same")
            : primaryPolarity;
        var runnerPolarity = concentric
            ? (runner.Circle.Radius < primary.Circle.Radius - radiusTolerance ? "inner"
                : runner.Circle.Radius > primary.Circle.Radius + radiusTolerance ? "outer" : "same")
            : CandidateEdgePolarity(1, candidates);
        var innerOuter = concentric
            ? (primary.Circle.Radius < runner.Circle.Radius - radiusTolerance ? "primary-inner-edge"
                : primary.Circle.Radius > runner.Circle.Radius + radiusTolerance ? "primary-outer-edge" : "same-radius")
            : "non-concentric";
        var supportGap = primary.InlierCount - runner.InlierCount;
        var rmsGap = runner.RmsError - primary.RmsError;
        var closeSupport = runner.InlierCount >= primary.InlierCount - Math.Max(2, (int)Math.Ceiling(0.1 * primary.InlierCount));
        var closeRms = Math.Abs(rmsGap) <= Math.Max(0.05, 0.25 * maxRms);
        var geometryClose = centerDistance <= Math.Max(2.0, Math.Max(2 * maxRms, 0.05 * maxRadius))
            && Math.Abs(radiusDifference) <= Math.Max(2.0, Math.Max(3 * maxRms, 0.05 * maxRadius));
        var ambiguous = overlap >= 0.8 || geometryClose || (closeSupport && (closeRms || concentric));
        double? runnerTheoretical = expectedRadius > 0 ? Math.Round(runner.Circle.Radius - expectedRadius, 6) : null;
        double? runnerExpectedDistance = expectedCenter is { } ec
            ? Math.Round(Math.Sqrt((runner.Circle.X - ec.X) * (runner.Circle.X - ec.X) + (runner.Circle.Y - ec.Y) * (runner.Circle.Y - ec.Y)), 6)
            : null;
        return new(
            Math.Round(primaryScore, 6),
            Math.Round(runnerScore, 6),
            Math.Round(primaryScore - runnerScore, 6),
            supportGap,
            Math.Round(rmsGap, 6),
            Math.Round(overlap, 6),
            concentric,
            Math.Round(centerDistance, 6),
            Math.Round(radiusDifference, 6),
            primaryPolarityForPair,
            runnerPolarity,
            innerOuter,
            geometryClose,
            closeSupport,
            closeRms,
            ambiguous,
            true,
            Math.Round(runner.Circle.Radius, 6),
            runner.InlierCount,
            Math.Round(runner.RmsError, 6),
            Math.Round(runner.Circle.X, 6),
            Math.Round(runner.Circle.Y, 6),
            runnerTheoretical,
            runnerExpectedDistance,
            Math.Round(centerDistance, 6));
    }
}
