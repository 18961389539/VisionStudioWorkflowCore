using VisionStudio.Algorithms.OpenCv.Matching;

namespace VisionStudio.Engine.Tests;

public sealed class AssignmentSolverTests
{
    private static AssignmentReferenceItem[] Build12PinReferences() =>
        Enumerable.Range(0, 12)
            .Select(i => new AssignmentReferenceItem($"P{i + 1:D2}", i * 2.54, 0.0, "PIN"))
            .ToArray();

    [Fact]
    public void A01_12Positions_Shuffled100Times_AlwaysRecoversAll12Ids()
    {
        var refs = Build12PinReferences();
        var rng = new Random(20261222);
        var options = new AssignmentOptions(MaxDistance: 0.80);

        for (var trial = 0; trial < 100; trial++)
        {
            var measured = refs
                .Select((r, idx) => new AssignmentMeasuredItem(idx, r.X, r.Y, null, "PIN"))
                .OrderBy(_ => rng.Next())
                .Select((m, newIdx) => m with { OriginalIndex = newIdx })
                .ToArray();

            var result = AssignmentSolver.Solve(refs, measured, options, "Workpiece", "mm", "Workpiece", "mm");
            Assert.True(result.AssignmentValid, $"Trial {trial} failed: {result.Reason}");
            Assert.False(result.Ambiguous);
            Assert.Equal(12, result.Pairs.Count);
            Assert.Empty(result.UnmatchedReferences);
            Assert.Empty(result.UnmatchedDetected);

            for (var i = 0; i < 12; i++)
            {
                Assert.Equal($"P{i + 1:D2}", result.Pairs[i].ReferenceId);
                Assert.Equal(0.0, result.Pairs[i].Distance, 9);
            }
        }
    }

    [Fact]
    public void A02_DeleteP05_AddExtraAtX40_Matches11Missing1Extra1()
    {
        var refs = Build12PinReferences();
        var measured = new List<AssignmentMeasuredItem>();
        var idx = 0;
        for (var i = 0; i < 12; i++)
        {
            if (i == 4) continue; // P05 missing
            measured.Add(new AssignmentMeasuredItem(idx++, i * 2.54, 0.0, null, "PIN"));
        }
        measured.Add(new AssignmentMeasuredItem(idx, 40.0, 0.0, null, "PIN"));

        var result = AssignmentSolver.Solve(
            refs,
            measured,
            new AssignmentOptions(MaxDistance: 0.80),
            "Workpiece", "mm", "Workpiece", "mm");

        Assert.True(result.AssignmentValid);
        Assert.Equal(11, result.Pairs.Count);
        Assert.Single(result.UnmatchedReferences);
        Assert.Equal("P05", result.UnmatchedReferences[0].ReferenceId);
        Assert.Single(result.UnmatchedDetected);
        Assert.Equal(40.0, result.UnmatchedDetected[0].X, 9);

        for (var i = 5; i < 12; i++)
        {
            var pair = result.Pairs.Single(p => p.ReferenceId == $"P{i + 1:D2}");
            Assert.Equal(i * 2.54, pair.MeasuredX, 9);
        }
    }

    [Fact]
    public void A03_P06Shifted020WithinRadius080_StillMatches12()
    {
        var refs = Build12PinReferences();
        var measured = refs
            .Select((r, idx) => new AssignmentMeasuredItem(
                idx,
                r.Id == "P06" ? r.X + 0.20 : r.X,
                r.Y,
                null,
                "PIN"))
            .ToArray();

        var result = AssignmentSolver.Solve(
            refs,
            measured,
            new AssignmentOptions(MaxDistance: 0.80),
            "Workpiece", "mm", "Workpiece", "mm");

        Assert.True(result.AssignmentValid);
        Assert.Equal(12, result.Pairs.Count);
        Assert.Empty(result.UnmatchedReferences);
        Assert.Empty(result.UnmatchedDetected);

        var p06 = result.Pairs.Single(p => p.ReferenceId == "P06");
        Assert.Equal(0.20, p06.Distance, 9);
        Assert.Equal(0.20, p06.Dx, 9);
    }

    [Fact]
    public void A04_GlobalOptimalBeatsGreedyNearestEdge()
    {
        var refs = new[]
        {
            new AssignmentReferenceItem("R1", 0.0, 0.0),
            new AssignmentReferenceItem("R2", 3.0, 0.0)
        };
        var measured = new[]
        {
            new AssignmentMeasuredItem(0, 2.0, 0.0),
            new AssignmentMeasuredItem(1, 4.5, 0.0)
        };

        var result = AssignmentSolver.Solve(
            refs,
            measured,
            new AssignmentOptions(MaxDistance: 2.1, ClassPolicy: AssignmentClassPolicy.Ignore),
            "Workpiece", "mm", "Workpiece", "mm");

        Assert.True(result.AssignmentValid);
        Assert.Equal(2, result.Pairs.Count);
        var p1 = result.Pairs.Single(p => p.ReferenceId == "R1");
        var p2 = result.Pairs.Single(p => p.ReferenceId == "R2");
        Assert.Equal(0, p1.MeasuredOriginalIndex); // 0 -> 2.0
        Assert.Equal(1, p2.MeasuredOriginalIndex); // 3 -> 4.5
    }

    [Fact]
    public void A05_EquidistantSymmetricReferences_FlagsAmbiguity()
    {
        var refs = new[]
        {
            new AssignmentReferenceItem("P01", 0.0, 0.0),
            new AssignmentReferenceItem("P02", 2.0, 0.0)
        };
        var measured = new[]
        {
            new AssignmentMeasuredItem(0, 1.0, 0.0)
        };

        var result = AssignmentSolver.Solve(
            refs,
            measured,
            new AssignmentOptions(MaxDistance: 1.5, ClassPolicy: AssignmentClassPolicy.Ignore),
            "Workpiece", "mm", "Workpiece", "mm");

        Assert.True(result.AssignmentValid);
        Assert.True(result.Ambiguous);
        Assert.Equal("ambiguous-match", result.Reason);
    }

    [Fact]
    public void A06_EmptyMeasured_ValidCaptureVsInvalidCapture()
    {
        var refs = Build12PinReferences();

        var validEmpty = AssignmentSolver.Solve(
            refs,
            Array.Empty<AssignmentMeasuredItem>(),
            new AssignmentOptions(MaxDistance: 0.80),
            "Workpiece", "mm", "Workpiece", "mm",
            captureValid: true);

        Assert.True(validEmpty.AssignmentValid);
        Assert.Empty(validEmpty.Pairs);
        Assert.Equal(12, validEmpty.UnmatchedReferences.Count);
        Assert.Equal("all-missing-valid-capture", validEmpty.Reason);

        var invalidCapture = AssignmentSolver.Solve(
            refs,
            Array.Empty<AssignmentMeasuredItem>(),
            new AssignmentOptions(MaxDistance: 0.80),
            "Workpiece", "mm", "Workpiece", "mm",
            captureValid: false);

        Assert.False(invalidCapture.AssignmentValid);
        Assert.Equal("capture-invalid", invalidCapture.Reason);
    }

    [Fact]
    public void A07_InvalidUnitDuplicateIdNaNNegativeCost_ThrowsExplicitError()
    {
        var refs = new[] { new AssignmentReferenceItem("P01", 0, 0) };
        var measured = new[] { new AssignmentMeasuredItem(0, 0, 0) };

        Assert.Throws<ArgumentException>(() =>
            AssignmentSolver.Solve(refs, measured, new AssignmentOptions(), "Workpiece", "mm", "Workpiece", "px"));

        var dupRefs = new[]
        {
            new AssignmentReferenceItem("P01", 0, 0),
            new AssignmentReferenceItem("P01", 1, 0)
        };
        Assert.Throws<ArgumentException>(() =>
            AssignmentSolver.Solve(dupRefs, measured, new AssignmentOptions()));

        var nanRefs = new[] { new AssignmentReferenceItem("P01", double.NaN, 0) };
        Assert.Throws<ArgumentException>(() =>
            AssignmentSolver.Solve(nanRefs, measured, new AssignmentOptions()));

        Assert.Throws<ArgumentException>(() =>
            AssignmentSolver.Solve(refs, measured, new AssignmentOptions(MissingCost: -0.1)));
    }

    [Fact]
    public void A08_Random500Cases_MatchesBruteForceOptimalWithin1e9()
    {
        const int seed = 133742;
        var rng = new Random(seed);
        var options = new AssignmentOptions(
            MaxDistance: 2.5,
            ClassPolicy: AssignmentClassPolicy.Ignore,
            MissingCost: 0.65,
            ExtraCost: 0.65,
            TimeBudgetMs: 200);

        for (var trial = 0; trial < 500; trial++)
        {
            var n = rng.Next(0, 7);
            var m = rng.Next(0, 7);
            var refs = Enumerable.Range(0, n)
                .Select(i => new AssignmentReferenceItem($"R{i}", rng.NextDouble() * 5.0, rng.NextDouble() * 5.0))
                .ToArray();
            var measured = Enumerable.Range(0, m)
                .Select(j => new AssignmentMeasuredItem(j, rng.NextDouble() * 5.0, rng.NextDouble() * 5.0))
                .ToArray();

            var result = AssignmentSolver.Solve(refs, measured, options);
            Assert.True(result.AssignmentValid);

            var bruteBest = BruteForceOptimalCost(refs, measured, options);
            Assert.True(
                Math.Abs(result.TotalCost - bruteBest) <= 1e-9,
                $"Seed={seed}, Trial={trial}, N={n}, M={m}: solver={result.TotalCost}, brute={bruteBest}");

            Assert.Equal(n, result.Pairs.Count + result.UnmatchedReferences.Count);
            Assert.Equal(m, result.Pairs.Count + result.UnmatchedDetected.Count);
            Assert.Equal(result.Pairs.Count, result.Pairs.Select(p => p.ReferenceIndex).Distinct().Count());
            Assert.Equal(result.Pairs.Count, result.Pairs.Select(p => p.MeasuredOriginalIndex).Distinct().Count());
        }
    }

    [Fact]
    public void PeriodicAngle_179Vs1With180Period_Is2Degrees()
    {
        var diff = AssignmentCost.PeriodicAngleDifferenceDeg(179.0, 1.0, 180.0);
        Assert.Equal(2.0, diff, 9);
    }

    private static double BruteForceOptimalCost(
        AssignmentReferenceItem[] refs,
        AssignmentMeasuredItem[] measured,
        AssignmentOptions options)
    {
        var n = refs.Length;
        var m = measured.Length;
        var best = double.PositiveInfinity;
        var usedDet = new bool[m];

        void Dfs(int refIdx, double accCost)
        {
            if (accCost >= best) return;
            if (refIdx == n)
            {
                var unmatchedDet = 0;
                for (var j = 0; j < m; j++)
                    if (!usedDet[j]) unmatchedDet++;
                var total = accCost + unmatchedDet * options.ExtraCost;
                if (total < best) best = total;
                return;
            }

            // Option 1: refIdx unmatched
            Dfs(refIdx + 1, accCost + options.MissingCost);

            // Option 2: match refIdx to an unused detection
            for (var j = 0; j < m; j++)
            {
                if (usedDet[j]) continue;
                var bd = AssignmentCost.Evaluate(refs[refIdx], measured[j], options);
                if (!bd.Allowed) continue;
                usedDet[j] = true;
                Dfs(refIdx + 1, accCost + bd.TotalCost);
                usedDet[j] = false;
            }
        }

        Dfs(0, 0.0);
        return best;
    }
}
