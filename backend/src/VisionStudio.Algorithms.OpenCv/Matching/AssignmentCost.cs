namespace VisionStudio.Algorithms.OpenCv.Matching;

public enum AssignmentClassPolicy
{
    Ignore = 0,
    Prefer = 1,
    Strict = 2
}

public sealed record AssignmentReferenceItem(
    string Id,
    double X,
    double Y,
    string? Class = null,
    double? AngleDeg = null,
    double? Size = null);

public sealed record AssignmentMeasuredItem(
    int OriginalIndex,
    double X,
    double Y,
    string? Id = null,
    string? Class = null,
    double? AngleDeg = null,
    double? Size = null);

public sealed record AssignmentWeights(
    double Distance = 1.0,
    double Angle = 0.0,
    double Size = 0.0,
    double ClassMismatchPenalty = 0.25);

public sealed record AssignmentOptions(
    double MaxDistance = 0.80,
    AssignmentClassPolicy ClassPolicy = AssignmentClassPolicy.Strict,
    double AnglePeriodDeg = 360.0,
    double MaxAngleDeg = 0.0,
    double MaxSizeRatio = 0.0,
    AssignmentWeights? Weights = null,
    double MissingCost = 0.65,
    double ExtraCost = 0.65,
    double AmbiguityMargin = 1e-4,
    int MaxObjects = 256,
    int TimeBudgetMs = 50,
    bool RequireAngleWhenWeighted = false,
    bool RequireSizeWhenWeighted = false);

public sealed record AssignmentEdgeCostBreakdown(
    bool Allowed,
    double TotalCost,
    double Distance,
    double DistanceTerm,
    double AngleDiffDeg,
    double AngleTerm,
    double SizeRatio,
    double SizeTerm,
    double ClassPenaltyTerm,
    string? RejectReason = null);

public static class AssignmentCost
{
    public static double PeriodicAngleDifferenceDeg(double aDeg, double bDeg, double periodDeg)
    {
        if (!double.IsFinite(aDeg) || !double.IsFinite(bDeg))
            throw new ArgumentException("Angles must be finite.");
        if (!double.IsFinite(periodDeg) || periodDeg <= 0)
            throw new ArgumentException("Angle period must be positive and finite.");

        var raw = (aDeg - bDeg) % periodDeg;
        if (raw < 0) raw += periodDeg;
        return Math.Min(raw, periodDeg - raw);
    }

    public static AssignmentEdgeCostBreakdown Evaluate(
        AssignmentReferenceItem reference,
        AssignmentMeasuredItem measured,
        AssignmentOptions options)
    {
        var weights = options.Weights ?? new AssignmentWeights();

        var dx = measured.X - reference.X;
        var dy = measured.Y - reference.Y;
        var distance = Math.Sqrt(dx * dx + dy * dy);
        if (!double.IsFinite(distance))
            return Reject("non-finite-distance");

        if (distance > options.MaxDistance)
            return Reject("exceeds-max-distance");

        var hasRefClass = !string.IsNullOrWhiteSpace(reference.Class);
        var hasDetClass = !string.IsNullOrWhiteSpace(measured.Class);
        var classMismatch = false;
        if (options.ClassPolicy == AssignmentClassPolicy.Strict)
        {
            if (hasRefClass && hasDetClass)
            {
                if (!string.Equals(reference.Class!.Trim(), measured.Class!.Trim(), StringComparison.OrdinalIgnoreCase))
                    return Reject("class-mismatch");
            }
            else if (hasRefClass != hasDetClass && hasRefClass)
            {
                return Reject("class-missing");
            }
        }
        else if (options.ClassPolicy == AssignmentClassPolicy.Prefer && hasRefClass && hasDetClass)
        {
            classMismatch = !string.Equals(reference.Class!.Trim(), measured.Class!.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        var angleDiff = 0.0;
        var hasBothAngles = reference.AngleDeg.HasValue && measured.AngleDeg.HasValue;
        if (hasBothAngles)
        {
            angleDiff = PeriodicAngleDifferenceDeg(reference.AngleDeg!.Value, measured.AngleDeg!.Value, options.AnglePeriodDeg);
            if (options.MaxAngleDeg > 0 && angleDiff > options.MaxAngleDeg)
                return Reject("exceeds-max-angle");
        }
        else if (options.RequireAngleWhenWeighted && weights.Angle > 0)
        {
            return Reject("missing-mandatory-angle");
        }

        var sizeRatio = 1.0;
        var hasBothSizes = reference.Size.HasValue && measured.Size.HasValue;
        if (hasBothSizes)
        {
            var refSize = reference.Size!.Value;
            var detSize = measured.Size!.Value;
            if (refSize <= 0 || detSize <= 0)
                return Reject("non-positive-size");
            sizeRatio = Math.Max(refSize / detSize, detSize / refSize);
            if (options.MaxSizeRatio > 1.0 && sizeRatio > options.MaxSizeRatio)
                return Reject("exceeds-max-size-ratio");
        }
        else if (options.RequireSizeWhenWeighted && weights.Size > 0)
        {
            return Reject("missing-mandatory-size");
        }

        var distanceTerm = distance / options.MaxDistance;
        var angleTerm = hasBothAngles && options.MaxAngleDeg > 0 ? angleDiff / options.MaxAngleDeg : 0.0;
        var sizeTerm = hasBothSizes && options.MaxSizeRatio > 1.0
            ? Math.Abs(Math.Log(measured.Size!.Value / reference.Size!.Value)) / Math.Log(options.MaxSizeRatio)
            : 0.0;
        var classTerm = classMismatch ? weights.ClassMismatchPenalty : 0.0;

        var weightSum = Math.Max(0.0, weights.Distance);
        var weightedSum = Math.Max(0.0, weights.Distance) * distanceTerm;

        if (hasBothAngles && options.MaxAngleDeg > 0 && weights.Angle > 0)
        {
            weightSum += weights.Angle;
            weightedSum += weights.Angle * angleTerm;
        }
        if (hasBothSizes && options.MaxSizeRatio > 1.0 && weights.Size > 0)
        {
            weightSum += weights.Size;
            weightedSum += weights.Size * sizeTerm;
        }

        var normalizedBase = weightSum > 0 ? weightedSum / weightSum : distanceTerm;
        var totalCost = Math.Max(0.0, normalizedBase + classTerm);
        if (!double.IsFinite(totalCost))
            return Reject("non-finite-cost");

        return new AssignmentEdgeCostBreakdown(
            Allowed: true,
            TotalCost: totalCost,
            Distance: distance,
            DistanceTerm: distanceTerm,
            AngleDiffDeg: angleDiff,
            AngleTerm: angleTerm,
            SizeRatio: sizeRatio,
            SizeTerm: sizeTerm,
            ClassPenaltyTerm: classTerm);

        AssignmentEdgeCostBreakdown Reject(string reason) => new(
            Allowed: false,
            TotalCost: double.PositiveInfinity,
            Distance: distance,
            DistanceTerm: 0,
            AngleDiffDeg: 0,
            AngleTerm: 0,
            SizeRatio: 1,
            SizeTerm: 0,
            ClassPenaltyTerm: 0,
            RejectReason: reason);
    }
}
