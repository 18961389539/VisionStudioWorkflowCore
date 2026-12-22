using System.Diagnostics;

namespace VisionStudio.Algorithms.OpenCv.Matching;

public sealed record AssignmentPairResult(
    string ReferenceId,
    int ReferenceIndex,
    int MeasuredOriginalIndex,
    string? MeasuredId,
    double ReferenceX,
    double ReferenceY,
    double MeasuredX,
    double MeasuredY,
    double Dx,
    double Dy,
    double Distance,
    double TotalCost,
    double DistanceTerm,
    double AngleTerm,
    double SizeTerm,
    double ClassPenaltyTerm,
    bool Ambiguous);

public sealed record AssignmentUnmatchedReference(
    string ReferenceId,
    int ReferenceIndex,
    double X,
    double Y);

public sealed record AssignmentUnmatchedDetected(
    int OriginalIndex,
    string? MeasuredId,
    double X,
    double Y);

public sealed record AssignmentSolveResult(
    IReadOnlyList<AssignmentPairResult> Pairs,
    IReadOnlyList<AssignmentUnmatchedReference> UnmatchedReferences,
    IReadOnlyList<AssignmentUnmatchedDetected> UnmatchedDetected,
    double TotalCost,
    bool Ambiguous,
    bool AmbiguityUnknown,
    bool AssignmentValid,
    string Reason,
    int AmbiguityCheckCount,
    double ElapsedMs);

public static class AssignmentSolver
{
    public const int HardMaxObjectsPerSide = 256;

    public static AssignmentSolveResult Solve(
        IReadOnlyList<AssignmentReferenceItem> references,
        IReadOnlyList<AssignmentMeasuredItem> measured,
        AssignmentOptions? options = null,
        string? referenceFrame = null,
        string? referenceUnit = null,
        string? measuredFrame = null,
        string? measuredUnit = null,
        bool captureValid = true,
        bool alignmentValid = true,
        bool inputTruncated = false)
    {
        var sw = Stopwatch.StartNew();
        options ??= new AssignmentOptions();

        ValidateInputs(
            references,
            measured,
            options,
            referenceFrame,
            referenceUnit,
            measuredFrame,
            measuredUnit);

        if (!captureValid)
        {
            return new AssignmentSolveResult(
                Pairs: [],
                UnmatchedReferences: references.Select((r, i) => new AssignmentUnmatchedReference(r.Id, i, r.X, r.Y)).ToArray(),
                UnmatchedDetected: [],
                TotalCost: 0,
                Ambiguous: false,
                AmbiguityUnknown: false,
                AssignmentValid: false,
                Reason: "capture-invalid",
                AmbiguityCheckCount: 0,
                ElapsedMs: sw.Elapsed.TotalMilliseconds);
        }

        if (!alignmentValid)
        {
            return new AssignmentSolveResult(
                Pairs: [],
                UnmatchedReferences: references.Select((r, i) => new AssignmentUnmatchedReference(r.Id, i, r.X, r.Y)).ToArray(),
                UnmatchedDetected: measured.Select(m => new AssignmentUnmatchedDetected(m.OriginalIndex, m.Id, m.X, m.Y)).ToArray(),
                TotalCost: 0,
                Ambiguous: false,
                AmbiguityUnknown: false,
                AssignmentValid: false,
                Reason: "alignment-invalid",
                AmbiguityCheckCount: 0,
                ElapsedMs: sw.Elapsed.TotalMilliseconds);
        }

        if (inputTruncated)
        {
            return new AssignmentSolveResult(
                Pairs: [],
                UnmatchedReferences: references.Select((r, i) => new AssignmentUnmatchedReference(r.Id, i, r.X, r.Y)).ToArray(),
                UnmatchedDetected: measured.Select(m => new AssignmentUnmatchedDetected(m.OriginalIndex, m.Id, m.X, m.Y)).ToArray(),
                TotalCost: 0,
                Ambiguous: false,
                AmbiguityUnknown: false,
                AssignmentValid: false,
                Reason: "input-truncated",
                AmbiguityCheckCount: 0,
                ElapsedMs: sw.Elapsed.TotalMilliseconds);
        }

        var n = references.Count;
        var m = measured.Count;

        if (n == 0 && m == 0)
        {
            return new AssignmentSolveResult(
                Pairs: [],
                UnmatchedReferences: [],
                UnmatchedDetected: [],
                TotalCost: 0,
                Ambiguous: false,
                AmbiguityUnknown: false,
                AssignmentValid: true,
                Reason: "ok-empty",
                AmbiguityCheckCount: 0,
                ElapsedMs: sw.Elapsed.TotalMilliseconds);
        }

        if (m == 0)
        {
            return new AssignmentSolveResult(
                Pairs: [],
                UnmatchedReferences: references.Select((r, i) => new AssignmentUnmatchedReference(r.Id, i, r.X, r.Y)).ToArray(),
                UnmatchedDetected: [],
                TotalCost: n * options.MissingCost,
                Ambiguous: false,
                AmbiguityUnknown: false,
                AssignmentValid: true,
                Reason: "all-missing-valid-capture",
                AmbiguityCheckCount: 0,
                ElapsedMs: sw.Elapsed.TotalMilliseconds);
        }

        if (n == 0)
        {
            return new AssignmentSolveResult(
                Pairs: [],
                UnmatchedReferences: [],
                UnmatchedDetected: measured.Select(d => new AssignmentUnmatchedDetected(d.OriginalIndex, d.Id, d.X, d.Y)).ToArray(),
                TotalCost: m * options.ExtraCost,
                Ambiguous: false,
                AmbiguityUnknown: false,
                AssignmentValid: true,
                Reason: "all-extra",
                AmbiguityCheckCount: 0,
                ElapsedMs: sw.Elapsed.TotalMilliseconds);
        }

        // Stable canonical ordering before solving; indices are restored afterwards.
        var sortedRefs = references
            .Select((item, index) => (Item: item, OrigIndex: index))
            .OrderBy(x => x.Item.Id, StringComparer.Ordinal)
            .ThenBy(x => x.OrigIndex)
            .ToArray();

        var sortedDet = measured
            .Select((item, index) => (Item: item, InputOrder: index))
            .OrderBy(x => x.Item.X)
            .ThenBy(x => x.Item.Y)
            .ThenBy(x => x.Item.OriginalIndex)
            .ThenBy(x => x.InputOrder)
            .ToArray();

        var size = n + m;
        var allUnmatchedCost = n * options.MissingCost + m * options.ExtraCost;
        var forbiddenCost = Math.Max(1000.0, (allUnmatchedCost + 10.0) * 100.0);

        var matrix = new double[size, size];
        var breakdowns = new AssignmentEdgeCostBreakdown[n, m];

        for (var i = 0; i < size; i++)
        {
            for (var j = 0; j < size; j++)
            {
                matrix[i, j] = forbiddenCost;
            }
        }

        // Top-left N x M: real edges
        for (var i = 0; i < n; i++)
        {
            for (var j = 0; j < m; j++)
            {
                var bd = AssignmentCost.Evaluate(sortedRefs[i].Item, sortedDet[j].Item, options);
                breakdowns[i, j] = bd;
                matrix[i, j] = bd.Allowed ? bd.TotalCost : forbiddenCost;
            }
        }

        // Top-right N x N: diagonal = missingCost
        for (var i = 0; i < n; i++)
        {
            matrix[i, m + i] = options.MissingCost;
        }

        // Bottom-left M x M: diagonal = extraCost
        for (var j = 0; j < m; j++)
        {
            matrix[n + j, j] = options.ExtraCost;
        }

        // Bottom-right M x N: 0.0 (dummy-to-dummy)
        for (var i = n; i < size; i++)
        {
            for (var j = m; j < size; j++)
            {
                matrix[i, j] = 0.0;
            }
        }

        var colAssignment = SolveHungarian(matrix, size);

        // Assert no forbidden edge was selected and compute real total cost
        var realTotalCost = 0.0;
        var matchedPairs = new List<(int SortedRefIdx, int SortedDetIdx)>();
        var refMatched = new bool[n];
        var detMatched = new bool[m];

        for (var i = 0; i < size; i++)
        {
            var j = colAssignment[i];
            if (j < 0 || j >= size)
                throw new InvalidOperationException("Hungarian solver returned invalid assignment.");

            var cellCost = matrix[i, j];
            if (cellCost >= forbiddenCost * 0.5)
                throw new InvalidOperationException("Assignment solver selected a forbidden edge.");

            if (i < n)
            {
                realTotalCost += cellCost;
                if (j < m)
                {
                    if (!breakdowns[i, j].Allowed)
                        throw new InvalidOperationException("Assignment solver selected a disallowed real edge.");
                    matchedPairs.Add((i, j));
                    refMatched[i] = true;
                    detMatched[j] = true;
                }
            }
            else if (j < m)
            {
                realTotalCost += cellCost;
            }
        }

        // Ambiguity detection on real correspondences only (ignore dummy-to-dummy swaps)
        var ambiguousEdges = new HashSet<(int, int)>();
        var anyAmbiguous = false;
        var ambiguityUnknown = false;
        var ambiguityChecks = 0;

        if (options.TimeBudgetMs <= 0)
        {
            ambiguityUnknown = matchedPairs.Count > 0;
        }
        else if (matchedPairs.Count > 0)
        {
            var altMatrix = (double[,])matrix.Clone();
            foreach (var (ri, dj) in matchedPairs)
            {
                if (sw.Elapsed.TotalMilliseconds >= options.TimeBudgetMs)
                {
                    ambiguityUnknown = true;
                    break;
                }

                var originalCost = altMatrix[ri, dj];
                altMatrix[ri, dj] = forbiddenCost;
                var altAssign = SolveHungarian(altMatrix, size);
                ambiguityChecks++;

                var altCost = ComputeAssignmentCost(altMatrix, altAssign, size);
                altMatrix[ri, dj] = originalCost;

                if (altCost < forbiddenCost * 0.5 && (altCost - realTotalCost) <= options.AmbiguityMargin)
                {
                    ambiguousEdges.Add((ri, dj));
                    anyAmbiguous = true;
                }
            }
        }

        // Restore original reference ordering for stable output
        var pairsOut = matchedPairs
            .Select(p =>
            {
                var r = sortedRefs[p.SortedRefIdx];
                var d = sortedDet[p.SortedDetIdx];
                var bd = breakdowns[p.SortedRefIdx, p.SortedDetIdx];
                var isAmb = ambiguousEdges.Contains(p);
                return new AssignmentPairResult(
                    ReferenceId: r.Item.Id,
                    ReferenceIndex: r.OrigIndex,
                    MeasuredOriginalIndex: d.Item.OriginalIndex,
                    MeasuredId: d.Item.Id,
                    ReferenceX: r.Item.X,
                    ReferenceY: r.Item.Y,
                    MeasuredX: d.Item.X,
                    MeasuredY: d.Item.Y,
                    Dx: d.Item.X - r.Item.X,
                    Dy: d.Item.Y - r.Item.Y,
                    Distance: bd.Distance,
                    TotalCost: bd.TotalCost,
                    DistanceTerm: bd.DistanceTerm,
                    AngleTerm: bd.AngleTerm,
                    SizeTerm: bd.SizeTerm,
                    ClassPenaltyTerm: bd.ClassPenaltyTerm,
                    Ambiguous: isAmb);
            })
            .OrderBy(p => p.ReferenceIndex)
            .ToArray();

        var unmatchedRefsOut = Enumerable.Range(0, n)
            .Where(i => !refMatched[i])
            .Select(i => new AssignmentUnmatchedReference(
                sortedRefs[i].Item.Id,
                sortedRefs[i].OrigIndex,
                sortedRefs[i].Item.X,
                sortedRefs[i].Item.Y))
            .OrderBy(r => r.ReferenceIndex)
            .ToArray();

        var unmatchedDetOut = Enumerable.Range(0, m)
            .Where(j => !detMatched[j])
            .Select(j => new AssignmentUnmatchedDetected(
                sortedDet[j].Item.OriginalIndex,
                sortedDet[j].Item.Id,
                sortedDet[j].Item.X,
                sortedDet[j].Item.Y))
            .OrderBy(d => d.OriginalIndex)
            .ToArray();

        var reason = ambiguityUnknown
            ? "ambiguity-unknown"
            : anyAmbiguous
                ? "ambiguous-match"
                : "ok";

        return new AssignmentSolveResult(
            Pairs: pairsOut,
            UnmatchedReferences: unmatchedRefsOut,
            UnmatchedDetected: unmatchedDetOut,
            TotalCost: realTotalCost,
            Ambiguous: anyAmbiguous || ambiguityUnknown,
            AmbiguityUnknown: ambiguityUnknown,
            AssignmentValid: true,
            Reason: reason,
            AmbiguityCheckCount: ambiguityChecks,
            ElapsedMs: sw.Elapsed.TotalMilliseconds);
    }

    private static double ComputeAssignmentCost(double[,] matrix, int[] assignment, int size)
    {
        var sum = 0.0;
        for (var i = 0; i < size; i++)
        {
            sum += matrix[i, assignment[i]];
        }
        return sum;
    }

    private static void ValidateInputs(
        IReadOnlyList<AssignmentReferenceItem> references,
        IReadOnlyList<AssignmentMeasuredItem> measured,
        AssignmentOptions options,
        string? referenceFrame,
        string? referenceUnit,
        string? measuredFrame,
        string? measuredUnit)
    {
        ArgumentNullException.ThrowIfNull(references);
        ArgumentNullException.ThrowIfNull(measured);

        if (!double.IsFinite(options.MaxDistance) || options.MaxDistance <= 0)
            throw new ArgumentException("maxDistance must be positive and finite.");
        if (!double.IsFinite(options.AnglePeriodDeg) || options.AnglePeriodDeg <= 0)
            throw new ArgumentException("anglePeriodDeg must be positive and finite.");
        if (!double.IsFinite(options.MaxAngleDeg) || options.MaxAngleDeg < 0)
            throw new ArgumentException("maxAngle must be non-negative and finite.");
        if (!double.IsFinite(options.MaxSizeRatio) || options.MaxSizeRatio < 0)
            throw new ArgumentException("maxSizeRatio must be non-negative and finite.");
        if (!double.IsFinite(options.MissingCost) || options.MissingCost < 0)
            throw new ArgumentException("missingCost must be non-negative and finite.");
        if (!double.IsFinite(options.ExtraCost) || options.ExtraCost < 0)
            throw new ArgumentException("extraCost must be non-negative and finite.");
        if (!double.IsFinite(options.AmbiguityMargin) || options.AmbiguityMargin < 0)
            throw new ArgumentException("ambiguityMargin must be non-negative and finite.");

        var maxAllowed = Math.Min(HardMaxObjectsPerSide, options.MaxObjects);
        if (options.MaxObjects <= 0 || options.MaxObjects > HardMaxObjectsPerSide)
            throw new ArgumentException($"maxObjects must be between 1 and {HardMaxObjectsPerSide}.");
        if (references.Count > maxAllowed)
            throw new ArgumentException($"Reference count ({references.Count}) exceeds maxObjects ({maxAllowed}).");
        if (measured.Count > maxAllowed)
            throw new ArgumentException($"Measured count ({measured.Count}) exceeds maxObjects ({maxAllowed}).");

        if (!string.IsNullOrWhiteSpace(referenceUnit) && !string.IsNullOrWhiteSpace(measuredUnit)
            && !string.Equals(referenceUnit.Trim(), measuredUnit.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Unit mismatch: reference='{referenceUnit}', measured='{measuredUnit}'.");
        }

        if (!string.IsNullOrWhiteSpace(referenceFrame) && !string.IsNullOrWhiteSpace(measuredFrame)
            && !string.Equals(referenceFrame.Trim(), measuredFrame.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Frame mismatch: reference='{referenceFrame}', measured='{measuredFrame}'.");
        }

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in references)
        {
            if (string.IsNullOrWhiteSpace(r.Id))
                throw new ArgumentException("Reference item ID cannot be empty.");
            if (!seenIds.Add(r.Id))
                throw new ArgumentException($"Duplicate reference ID '{r.Id}'.");
            if (!double.IsFinite(r.X) || !double.IsFinite(r.Y))
                throw new ArgumentException($"Reference '{r.Id}' has non-finite coordinates.");
            if (r.AngleDeg.HasValue && !double.IsFinite(r.AngleDeg.Value))
                throw new ArgumentException($"Reference '{r.Id}' has non-finite angle.");
            if (r.Size.HasValue && (!double.IsFinite(r.Size.Value) || r.Size.Value <= 0))
                throw new ArgumentException($"Reference '{r.Id}' has invalid size.");
        }

        foreach (var d in measured)
        {
            if (!double.IsFinite(d.X) || !double.IsFinite(d.Y))
                throw new ArgumentException($"Measured item {d.OriginalIndex} has non-finite coordinates.");
            if (d.AngleDeg.HasValue && !double.IsFinite(d.AngleDeg.Value))
                throw new ArgumentException($"Measured item {d.OriginalIndex} has non-finite angle.");
            if (d.Size.HasValue && (!double.IsFinite(d.Size.Value) || d.Size.Value <= 0))
                throw new ArgumentException($"Measured item {d.OriginalIndex} has invalid size.");
        }
    }

    /// <summary>
    /// O(n^3) Jonker-Volgenant / Hungarian shortest augmenting path solver for square non-negative cost matrices.
    /// </summary>
    public static int[] SolveHungarian(double[,] cost, int n)
    {
        var u = new double[n + 1];
        var v = new double[n + 1];
        var p = new int[n + 1];
        var way = new int[n + 1];

        for (var i = 1; i <= n; i++)
        {
            p[0] = i;
            var j0 = 0;
            var minv = new double[n + 1];
            var used = new bool[n + 1];
            Array.Fill(minv, double.PositiveInfinity);

            do
            {
                used[j0] = true;
                var i0 = p[j0];
                var delta = double.PositiveInfinity;
                var j1 = 0;

                for (var j = 1; j <= n; j++)
                {
                    if (used[j]) continue;
                    var cur = cost[i0 - 1, j - 1] - u[i0] - v[j];
                    if (cur < minv[j])
                    {
                        minv[j] = cur;
                        way[j] = j0;
                    }
                    if (minv[j] < delta)
                    {
                        delta = minv[j];
                        j1 = j;
                    }
                }

                for (var j = 0; j <= n; j++)
                {
                    if (used[j])
                    {
                        u[p[j]] += delta;
                        v[j] -= delta;
                    }
                    else
                    {
                        minv[j] -= delta;
                    }
                }

                j0 = j1;
            } while (p[j0] != 0);

            do
            {
                var j1 = way[j0];
                p[j0] = p[j1];
                j0 = j1;
            } while (j0 != 0);
        }

        var result = new int[n];
        for (var j = 1; j <= n; j++)
        {
            if (p[j] > 0)
                result[p[j] - 1] = j - 1;
        }
        return result;
    }
}
