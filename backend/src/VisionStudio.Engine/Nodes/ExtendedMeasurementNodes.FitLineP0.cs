using System.Globalization;
using System.Text.Json;
using VisionStudio.Algorithms;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

public sealed partial class FitLineNode
{
    private sealed record LineCandidateInfo(
        int Index,
        LineFittingMethods.Result Result,
        bool[] SupportMask,
        double AngleMod180,
        double SignedOffset,
        double AngleErrorDeg,
        double PositionError,
        double Score,
        bool Eligible,
        bool Selected);

    private sealed record MultiLineSelection(
        LineFittingMethods.Result Selected,
        List<LineCandidateInfo> Candidates,
        int SelectedIndex,
        bool ExpectedAngleMatched);

    private sealed record DirectionResolution(
        VisionLine2D Line,
        string PolicyName,
        double DirectionAngleDeg,
        double Ux,
        double Uy,
        double Nx,
        double Ny,
        bool Flipped,
        bool ReferenceUsed,
        double? ReferenceAngleDeg);

    private static double? OptionalDouble(NodeDefinition node, params string[] names)
    {
        foreach (var name in names)
        {
            if (node.Parameters?.ContainsKey(name) != true) continue;
            var value = node.GetDouble(name, double.NaN);
            if (!double.IsFinite(value))
                throw new InvalidOperationException($"measure.fitLine {name} must be finite.");
            return value;
        }
        return null;
    }

    private static string NormalizeDirectionPolicy(string? raw)
    {
        var key = (raw ?? "legacy").Trim().ToLowerInvariant().Replace("-", string.Empty).Replace("_", string.Empty);
        return key switch
        {
            "" or "legacy" or "preserve" or "inputorder" or "pointorder" => "legacy",
            "lefttoright" or "ltr" or "horizontal" => "leftToRight",
            "toptobottom" or "ttb" or "vertical" => "topToBottom",
            "reference" or "referencedirection" or "closestreference" or "nearestreference" => "referenceDirection",
            "previous" or "previousdirection" or "lastdirection" or "continuity" or "closestprevious" or "closestlast" => "previousDirection",
            "normal" or "normalvector" or "specifiednormal" or "bynormal" => "normalVector",
            _ => throw new InvalidOperationException("measure.fitLine directionPolicy must be legacy, leftToRight, topToBottom, referenceDirection, previousDirection or normalVector.")
        };
    }

    private static string NormalizeLineSelection(string? raw)
    {
        var key = (raw ?? "maxSupport").Trim().ToLowerInvariant().Replace("-", string.Empty).Replace("_", string.Empty);
        return key switch
        {
            "" or "maxsupport" or "support" or "largest" => "maxSupport",
            "longest" or "maxspan" or "largestspan" => "longest",
            "bestrms" or "lowestrms" or "bestfit" => "bestRms",
            "expectedangle" or "closestangle" or "nearestangle" or "angle" or "closesttoexpectedangle" => "expectedAngle",
            "expectedposition" or "closestposition" or "nearestposition" or "position" or "closesttoexpectedposition" => "expectedPosition",
            "expected" or "bestmatch" or "expectedmatch" or "combined" or "nearestexpected" or "expectedscore" or "bestexpected" => "expected",
            _ => throw new InvalidOperationException("measure.fitLine lineSelection must be maxSupport, longest, bestRms, expectedAngle, expectedPosition or expected.")
        };
    }

    private static VisionPoint2D ResolveDirectionReference(NodeExecutionContext context, NodeDefinition node, string policy)
    {
        VisionPoint2D VectorFromLine(VisionValue value, string name)
        {
            var line = value.Require<VisionLine2D>(name);
            var dx = line.End.X - line.Start.X;
            var dy = line.End.Y - line.Start.Y;
            if (!double.IsFinite(dx) || !double.IsFinite(dy) || Math.Sqrt(dx * dx + dy * dy) < 1e-12)
                throw new InvalidOperationException($"measure.fitLine {name} must be a non-degenerate line.");
            return new VisionPoint2D(dx, dy);
        }
        VisionPoint2D VectorFromDegrees(double degrees)
        {
            var radians = degrees * Math.PI / 180;
            return new VisionPoint2D(Math.Cos(radians), Math.Sin(radians));
        }
        if (policy == "referenceDirection")
        {
            if (context.TryGetValue("referenceDirection", out var referenceValue))
                return VectorFromLine(referenceValue, "referenceDirection");
            var degrees = OptionalDouble(node, "referenceDirectionDeg", "referenceAngleDeg", "expectedDirectionDeg");
            if (degrees is null)
                throw new InvalidOperationException("measure.fitLine directionPolicy=referenceDirection requires referenceDirection input or referenceDirectionDeg parameter.");
            return VectorFromDegrees(degrees.Value);
        }
        if (policy == "previousDirection")
        {
            if (context.TryGetValue("previousDirection", out var previousValue))
                return VectorFromLine(previousValue, "previousDirection");
            var degrees = OptionalDouble(node, "previousDirectionDeg", "lastDirectionDeg");
            if (degrees is null)
                throw new InvalidOperationException("measure.fitLine directionPolicy=previousDirection requires previousDirection input or previousDirectionDeg parameter.");
            return VectorFromDegrees(degrees.Value);
        }
        if (policy == "normalVector")
        {
            if (context.TryGetValue("normalVector", out var normalValue))
            {
                var point = normalValue.Require<VisionPoint2D>("normalVector");
                if (!double.IsFinite(point.X) || !double.IsFinite(point.Y) || Math.Sqrt(point.X * point.X + point.Y * point.Y) < 1e-12)
                    throw new InvalidOperationException("measure.fitLine normalVector must be a finite non-zero vector.");
                return point;
            }
            var raw = (node.GetString("normalVector", string.Empty) ?? string.Empty).Trim();
            if (raw.Length == 0)
                throw new InvalidOperationException("measure.fitLine directionPolicy=normalVector requires normalVector input or parameter.");
            try
            {
                using var document = JsonDocument.Parse(raw);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("x", out var xElement) && root.TryGetProperty("y", out var yElement)
                    && xElement.TryGetDouble(out var nx) && yElement.TryGetDouble(out var ny))
                    return ValidateVector(nx, ny);
                if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() >= 2
                    && root[0].TryGetDouble(out var ax) && root[1].TryGetDouble(out var ay))
                    return ValidateVector(ax, ay);
            }
            catch (JsonException)
            {
                var parts = raw.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2
                    && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var sx)
                    && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var sy))
                    return ValidateVector(sx, sy);
            }
            throw new InvalidOperationException("measure.fitLine normalVector must be [x,y], {\"x\":...,\"y\":...} or \"x,y\".");
        }
        return new VisionPoint2D(1, 0);
    }

    private static VisionPoint2D ValidateVector(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || Math.Sqrt(x * x + y * y) < 1e-12)
            throw new InvalidOperationException("measure.fitLine direction vector must be finite and non-zero.");
        return new VisionPoint2D(x, y);
    }

    private static DirectionResolution ApplyDirectionPolicy(
        VisionLine2D original, string policy, VisionPoint2D? referenceVector)
    {
        var dx = original.End.X - original.Start.X;
        var dy = original.End.Y - original.Start.Y;
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (!(length > 1e-12) || !double.IsFinite(length))
            throw new InvalidOperationException("measure.fitLine produced a degenerate line.");
        var ux = dx / length; var uy = dy / length;
        var flip = false;
        var referenceUsed = false;
        switch (policy)
        {
            case "leftToRight":
                flip = ux < 0 || (Math.Abs(ux) < 1e-12 && uy < 0);
                break;
            case "topToBottom":
                flip = uy < 0 || (Math.Abs(uy) < 1e-12 && ux < 0);
                break;
            case "referenceDirection":
            case "previousDirection":
                if (referenceVector is not { } reference)
                    throw new InvalidOperationException("measure.fitLine direction reference is missing.");
                var referenceLength = Math.Sqrt(reference.X * reference.X + reference.Y * reference.Y);
                var rx = reference.X / referenceLength; var ry = reference.Y / referenceLength;
                var dot = ux * rx + uy * ry;
                flip = dot < 0 || (Math.Abs(dot) < 1e-12 && ux * ry - uy * rx > 0);
                referenceUsed = true;
                break;
            case "normalVector":
                if (referenceVector is not { } normal)
                    throw new InvalidOperationException("measure.fitLine normalVector is missing.");
                // Specify the positive side with the line's left normal (-uy, ux).
                var normalDot = (-uy) * normal.X + ux * normal.Y;
                flip = normalDot < 0;
                referenceUsed = true;
                break;
        }
        var line = flip ? new VisionLine2D(original.End, original.Start) : original;
        var ox = line.End.X - line.Start.X; var oy = line.End.Y - line.Start.Y;
        var olen = Math.Sqrt(ox * ox + oy * oy);
        var oux = ox / olen; var ouy = oy / olen;
        var angleDeg = Math.Atan2(ouy, oux) * 180 / Math.PI;
        if (angleDeg < 0) angleDeg += 360;
        var nx = -ouy; var ny = oux;
        return new DirectionResolution(line, policy, angleDeg, oux, ouy, nx, ny, flip, referenceUsed, null);
    }

    private static MultiLineSelection SelectMultipleLines(
        VisionPoint2D[] fitPoints, double[]? fitWeights, string fitMethod, double threshold, int maxLines,
        int maxIterations, double ransacConfidence, int randomSeed, double? expectedAngleDeg, double angleToleranceDeg,
        double? expectedPosition, double minimumLineSeparation, string lineSelection, CancellationToken cancellationToken)
    {
        var n = fitPoints.Length;
        var remaining = new bool[n];
        Array.Fill(remaining, true);
        var raw = new List<LineCandidateInfo>();
        for (var round = 0; round < maxLines; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remainingIndices = Enumerable.Range(0, n).Where(i => remaining[i]).ToArray();
            if (remainingIndices.Length < 2) break;
            var remPoints = remainingIndices.Select(i => fitPoints[i]).ToArray();
            var remWeights = fitWeights is null ? null : remainingIndices.Select(i => fitWeights[i]).ToArray();
            LineFittingMethods.Result extraction;
            try
            {
                extraction = LineFittingMethods.Fit(remPoints, new LineFittingMethods.Options(
                    "ransac", threshold, remWeights, maxIterations, ransacConfidence, randomSeed + round * 7919), cancellationToken);
            }
            catch (InvalidOperationException) { break; }
            var supportIndices = new List<int>();
            for (var k = 0; k < remainingIndices.Length; k++)
                if (extraction.InlierMask[k]) supportIndices.Add(remainingIndices[k]);
            if (supportIndices.Count < 2) break;
            var subsetPoints = supportIndices.Select(i => fitPoints[i]).ToArray();
            var subsetWeights = fitWeights is null ? null : supportIndices.Select(i => fitWeights[i]).ToArray();
            var refineMethod = fitMethod == "ransac" ? "ransac" : fitMethod;
            LineFittingMethods.Result refined;
            try
            {
                refined = LineFittingMethods.Fit(subsetPoints, new LineFittingMethods.Options(
                    refineMethod, threshold, subsetWeights, maxIterations, ransacConfidence, randomSeed + round * 7919), cancellationToken);
            }
            catch (InvalidOperationException) { refined = extraction; }
            var mask = new bool[n];
            foreach (var index in supportIndices) mask[index] = true;
            LineFittingMethods.Result candidate;
            try
            {
                candidate = LineFittingMethods.BuildResult(fitPoints, fitWeights, refined.CenterX, refined.CenterY,
                    refined.DirectionX, refined.DirectionY, threshold, fitMethod, refined.Iterations + extraction.Iterations,
                    refined.ElapsedMs + extraction.ElapsedMs, fixedMask: mask, fixedLine: null, cancellationToken: cancellationToken);
            }
            catch (InvalidOperationException) { break; }
            var candidateAngle = candidate.Line.AngleDeg % 180;
            if (candidateAngle < 0) candidateAngle += 180;
            var signedOffset = CanonicalLineOffset(candidate.Line);
            if (minimumLineSeparation > 0 && raw.Any(existing => LinesTooClose(existing, candidateAngle, signedOffset, minimumLineSeparation)))
            {
                foreach (var index in supportIndices) remaining[index] = false;
                continue;
            }
            var angleError = expectedAngleDeg.HasValue ? AngularDistance(candidateAngle, expectedAngleDeg.Value) : 0d;
            var positionError = expectedPosition.HasValue ? Math.Abs(signedOffset - expectedPosition.Value) : 0d;
            var eligible = !expectedAngleDeg.HasValue || angleToleranceDeg <= 0 || angleError <= angleToleranceDeg + 1e-9;
            var score = candidate.InlierCount * (1 - Math.Min(0.9, candidate.RmsError / Math.Max(threshold, 1e-9) * 0.1));
            raw.Add(new LineCandidateInfo(raw.Count, candidate, mask, candidateAngle, signedOffset, angleError, positionError,
                Math.Round(score, 6), eligible, false));
            // Peel the full support band of this line so fragments cannot seed duplicate candidates.
            var candidateDx = candidate.Line.End.X - candidate.Line.Start.X;
            var candidateDy = candidate.Line.End.Y - candidate.Line.Start.Y;
            var candidateLength = Math.Sqrt(candidateDx * candidateDx + candidateDy * candidateDy);
            for (var i = 0; i < n; i++)
            {
                if (!remaining[i]) continue;
                var distance = Math.Abs((fitPoints[i].X - candidate.Line.Start.X) * candidateDy
                    - (fitPoints[i].Y - candidate.Line.Start.Y) * candidateDx) / candidateLength;
                if (distance <= threshold) remaining[i] = false;
            }
        }
        if (raw.Count == 0)
            return new MultiLineSelection(default!, [], 0, true);
        var eligibleCandidates = raw.Where(c => c.Eligible).ToList();
        var expectedMatched = eligibleCandidates.Count > 0;
        var pool = expectedMatched ? eligibleCandidates : raw;
        var maxSpan = Math.Max(1.0, pool.Max(c => c.Result.SupportSpan));
        IEnumerable<LineCandidateInfo> ordered = lineSelection switch
        {
            "longest" => pool.OrderByDescending(c => c.Result.SupportSpan).ThenByDescending(c => c.Result.InlierCount).ThenBy(c => c.Result.RmsError),
            "bestRms" => pool.OrderBy(c => c.Result.RmsError).ThenByDescending(c => c.Result.InlierCount),
            "expectedAngle" when expectedAngleDeg.HasValue => pool.OrderBy(c => c.AngleErrorDeg).ThenBy(c => c.PositionError).ThenByDescending(c => c.Result.InlierCount),
            "expectedPosition" when expectedPosition.HasValue => pool.OrderBy(c => c.PositionError).ThenBy(c => c.AngleErrorDeg).ThenByDescending(c => c.Result.InlierCount),
            "expected" when expectedAngleDeg.HasValue || expectedPosition.HasValue => pool.OrderBy(c =>
                    (expectedAngleDeg.HasValue ? c.AngleErrorDeg / Math.Max(angleToleranceDeg > 0 ? angleToleranceDeg : 5.0, 1e-9) : 0)
                    + (expectedPosition.HasValue ? c.PositionError / maxSpan : 0))
                .ThenByDescending(c => c.Result.InlierCount).ThenBy(c => c.Result.RmsError),
            _ => pool.OrderByDescending(c => c.Result.InlierCount).ThenBy(c => c.Result.RmsError).ThenByDescending(c => c.Result.SupportSpan)
        };
        var selectedSource = ordered.First();
        var selectedIndex = selectedSource.Index;
        var updated = raw.Select(c => c.Index == selectedIndex ? c with { Selected = true } : c).ToList();
        return new MultiLineSelection(selectedSource.Result, updated, selectedIndex, expectedMatched || !expectedAngleDeg.HasValue || angleToleranceDeg <= 0);
    }

    /// <summary>Signed normal offset: horizontal lines report +y, vertical lines report +x (normal points to the positive dominant axis).</summary>
    private static double CanonicalLineOffset(VisionLine2D line)
    {
        var dx = line.End.X - line.Start.X;
        var dy = line.End.Y - line.Start.Y;
        if (dx < 0 || (Math.Abs(dx) < 1e-15 && dy < 0)) { dx = -dx; dy = -dy; }
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (!(length > 1e-15)) return 0;
        var nx = -dy / length; var ny = dx / length;
        if (Math.Abs(nx) >= Math.Abs(ny) ? nx < 0 : ny < 0) { nx = -nx; ny = -ny; }
        return nx * line.Start.X + ny * line.Start.Y;
    }

    private static bool LinesTooClose(LineCandidateInfo existing, double angleDeg, double offset, double minimumSeparation)
    {
        var angleDiff = AngularDistance(existing.AngleMod180, angleDeg);
        return angleDiff <= 5.0 && Math.Abs(existing.SignedOffset - offset) < minimumSeparation;
    }

    private static double AngularDistance(double firstDeg, double secondDeg)
    {
        var diff = Math.Abs(firstDeg - secondDeg) % 180;
        return diff > 90 ? 180 - diff : diff;
    }
}
