using VisionStudio.Engine.Nodes;

namespace VisionStudio.Api;

internal sealed record HandEye3DAxisCluster(double X, double Y, double Z, int Count, double MaxAngleDeg, double Share);
internal sealed record HandEye3DPoseCoverage(int SampleCount, int ReferenceIndex, int MotionCount, int AxisCount, double MaxSeparationDeg, bool Valid, bool SingleAxis, IReadOnlyList<HandEye3DAxisCluster> Axes);
internal sealed record HandEye3DHeldOutSample(int Index, double TranslationError, double RotationErrorDeg);

/// <summary>
/// Wizard-side diagnostics for the 3D hand-eye solve: how the kept poses cover rotation axes,
/// and a leave-one-out closed-loop check that evaluates each held-out board pose with a transform
/// fitted on the remaining samples only. Kept out of the engine node so production runs do not pay
/// for validation solves that only the calibration page consumes.
/// </summary>
internal static class HandEye3DInsights
{
    public const int MaxHoldOutChecks = 32;
    private const double MinMotionAngleDeg = 3.0;
    private const double ParallelAxisDot = 0.95;
    private const double Epsilon = 1e-9;

    public static HandEye3DPoseCoverage AnalyzeCoverage(IReadOnlyList<HandEye3DSample> samples, IReadOnlyList<int> indices)
    {
        if (indices.Count == 0) return new(0, -1, 0, 0, 0, false, false, []);
        var reference = samples[indices[0]].RobotToBase;
        var motions = new List<(double[] Axis, double AngleDeg)>();
        for (var k = 1; k < indices.Count; k++)
        {
            var relative = Multiply(Inverse(reference), samples[indices[k]].RobotToBase);
            var angle = RotationAngle(relative);
            if (angle < MinMotionAngleDeg * Math.PI / 180) continue;
            var axis = RotationAxis(relative, angle);
            if (axis is not null) motions.Add((Canonicalize(axis), angle * 180 / Math.PI));
        }
        var clusters = BuildClusters(motions);
        var maxSeparationDeg = 0d;
        var hasNonParallelPair = false;
        for (var i = 0; i < clusters.Count; i++)
        {
            for (var j = i + 1; j < clusters.Count; j++)
            {
                var dot = Math.Abs(Dot(clusters[i].Axis, clusters[j].Axis));
                if (dot < ParallelAxisDot) hasNonParallelPair = true;
                maxSeparationDeg = Math.Max(maxSeparationDeg, Math.Acos(Math.Clamp(dot, -1, 1)) * 180 / Math.PI);
            }
        }
        var axes = clusters.Select(c => new HandEye3DAxisCluster(
            c.Axis[0], c.Axis[1], c.Axis[2], c.Count, c.MaxAngleDeg, motions.Count == 0 ? 0 : (double)c.Count / motions.Count)).ToArray();
        return new HandEye3DPoseCoverage(
            indices.Count, indices[0], motions.Count, clusters.Count, maxSeparationDeg,
            clusters.Count >= 2 && hasNonParallelPair, clusters.Count == 1, axes);
    }

    public static IReadOnlyList<int> SelectHoldOutCandidates(IReadOnlyList<int> kept)
    {
        if (kept.Count <= MaxHoldOutChecks) return kept.ToArray();
        var selected = new List<int>(MaxHoldOutChecks);
        var used = new HashSet<int>();
        for (var i = 0; i < MaxHoldOutChecks; i++)
        {
            var position = (int)Math.Round(i * (kept.Count - 1) / (double)(MaxHoldOutChecks - 1));
            if (used.Add(position)) selected.Add(kept[position]);
        }
        return selected;
    }

    /// <summary>
    /// Closed-loop error of a held-out sample: fit the transform on the training samples, average the
    /// stationary target pose they imply, then apply that transform to the held-out robot pose and
    /// compare the resulting target pose with the measured board pose.
    /// </summary>
    public static HandEye3DHeldOutSample EvaluateHeldOut(
        IReadOnlyList<HandEye3DSample> samples, IReadOnlyList<int> trainingIndices, int heldOutIndex, double[] matrix, bool eyeInHand)
    {
        var stationary = trainingIndices.Select(i => StationaryPose(samples[i], matrix, eyeInHand)).ToArray();
        var mean = MeanRigid(stationary);
        var heldOutPose = StationaryPose(samples[heldOutIndex], matrix, eyeInHand);
        return new HandEye3DHeldOutSample(heldOutIndex, TranslationDistance(heldOutPose, mean), RotationDistanceDeg(heldOutPose, mean));
    }

    private sealed class AxisCluster
    {
        public double[] Axis { get; set; } = [1, 0, 0];
        public double[] Sum { get; init; } = [0, 0, 0];
        public int Count { get; set; }
        public double MaxAngleDeg { get; set; }
    }

    private static List<AxisCluster> BuildClusters(List<(double[] Axis, double AngleDeg)> motions)
    {
        var clusters = new List<AxisCluster>();
        foreach (var (axis, angleDeg) in motions)
        {
            var canonical = Canonicalize(axis);
            var match = clusters.FirstOrDefault(c => Math.Abs(Dot(c.Axis, canonical)) >= ParallelAxisDot);
            if (match is null)
            {
                match = new AxisCluster { Axis = canonical, Sum = new double[3] };
                clusters.Add(match);
            }
            var aligned = Dot(match.Axis, canonical) >= 0 ? canonical : canonical.Select(v => -v).ToArray();
            for (var i = 0; i < 3; i++) match.Sum[i] += aligned[i];
            match.Count++;
            match.MaxAngleDeg = Math.Max(match.MaxAngleDeg, angleDeg);
        }
        foreach (var cluster in clusters)
        {
            var length = Math.Sqrt(Dot(cluster.Sum, cluster.Sum));
            if (length > Epsilon) cluster.Axis = Canonicalize(cluster.Sum.Select(v => v / length).ToArray());
        }
        return clusters.OrderByDescending(c => c.Count).ThenByDescending(c => c.MaxAngleDeg).ToList();
    }

    private static double[] Canonicalize(double[] axis)
    {
        var normalized = Normalize(axis);
        var dominant = 0;
        for (var i = 1; i < 3; i++)
            if (Math.Abs(normalized[i]) > Math.Abs(normalized[dominant])) dominant = i;
        if (normalized[dominant] < 0)
            for (var i = 0; i < 3; i++) normalized[i] = -normalized[i];
        return normalized;
    }

    private static double[] Normalize(double[] v)
    {
        var length = Math.Sqrt(Dot(v, v));
        return length < Epsilon ? [0, 0, 0] : [v[0] / length, v[1] / length, v[2] / length];
    }

    private static double[] StationaryPose(HandEye3DSample sample, double[] cameraToRobot, bool eyeInHand)
        => eyeInHand
            ? Multiply(Multiply(sample.RobotToBase, cameraToRobot), sample.TargetToCamera)
            : Multiply(Multiply(Inverse(sample.RobotToBase), cameraToRobot), sample.TargetToCamera);

    private static double[] Identity() => [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];

    private static double[] Inverse(double[] t)
    {
        var result = Identity();
        for (var r = 0; r < 3; r++) for (var c = 0; c < 3; c++) result[r * 4 + c] = t[c * 4 + r];
        for (var r = 0; r < 3; r++) result[r * 4 + 3] = -(result[r * 4] * t[3] + result[r * 4 + 1] * t[7] + result[r * 4 + 2] * t[11]);
        return result;
    }

    private static double[] InverseRotation(double[] t)
    {
        var result = Identity();
        for (var r = 0; r < 3; r++) for (var c = 0; c < 3; c++) result[r * 4 + c] = t[c * 4 + r];
        return result;
    }

    private static double[] Multiply(double[] a, double[] b)
    {
        var result = Identity();
        for (var r = 0; r < 3; r++)
        {
            for (var c = 0; c < 3; c++) result[r * 4 + c] = a[r * 4] * b[c] + a[r * 4 + 1] * b[4 + c] + a[r * 4 + 2] * b[8 + c];
            result[r * 4 + 3] = a[r * 4] * b[3] + a[r * 4 + 1] * b[7] + a[r * 4 + 2] * b[11] + a[r * 4 + 3];
        }
        return result;
    }

    private static double RotationAngle(double[] t) => Math.Acos(Math.Clamp((t[0] + t[5] + t[10] - 1) / 2, -1, 1));

    private static double[]? RotationAxis(double[] t, double angle)
    {
        var s = 2 * Math.Sin(angle);
        if (Math.Abs(s) < 1e-7) return null;
        var axis = new[] { (t[9] - t[6]) / s, (t[2] - t[8]) / s, (t[4] - t[1]) / s };
        var length = Math.Sqrt(Dot(axis, axis));
        return length < Epsilon ? null : axis.Select(x => x / length).ToArray();
    }

    private static double Dot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
    private static double Dot4(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2] + a[3] * b[3];

    private static double TranslationDistance(double[] a, double[] b)
    {
        var x = a[3] - b[3]; var y = a[7] - b[7]; var z = a[11] - b[11];
        return Math.Sqrt(x * x + y * y + z * z);
    }

    private static double RotationDistanceDeg(double[] a, double[] b)
        => RotationAngle(Multiply(InverseRotation(a), b)) * 180 / Math.PI;

    private static double[] MeanRigid(IReadOnlyList<double[]> poses)
    {
        var mean = Identity();
        for (var r = 0; r < 3; r++) mean[r * 4 + 3] = poses.Average(p => p[r * 4 + 3]);
        var reference = ToQuaternion(poses[0]);
        var sum = new double[4];
        foreach (var pose in poses)
        {
            var q = ToQuaternion(pose);
            if (Dot4(q, reference) < 0) for (var i = 0; i < 4; i++) q[i] = -q[i];
            for (var i = 0; i < 4; i++) sum[i] += q[i];
        }
        var norm = Math.Sqrt(sum.Sum(x => x * x));
        if (norm < Epsilon) return poses[0];
        for (var i = 0; i < 4; i++) sum[i] /= norm;
        var w = sum[0]; var x = sum[1]; var y = sum[2]; var z = sum[3];
        mean[0] = 1 - 2 * (y * y + z * z); mean[1] = 2 * (x * y - z * w); mean[2] = 2 * (x * z + y * w);
        mean[4] = 2 * (x * y + z * w); mean[5] = 1 - 2 * (x * x + z * z); mean[6] = 2 * (y * z - x * w);
        mean[8] = 2 * (x * z - y * w); mean[9] = 2 * (y * z + x * w); mean[10] = 1 - 2 * (x * x + y * y);
        return mean;
    }

    private static double[] ToQuaternion(double[] m)
    {
        var trace = m[0] + m[5] + m[10];
        double w, x, y, z;
        if (trace > 0)
        {
            var s = Math.Sqrt(trace + 1) * 2; w = 0.25 * s; x = (m[9] - m[6]) / s; y = (m[2] - m[8]) / s; z = (m[4] - m[1]) / s;
        }
        else if (m[0] > m[5] && m[0] > m[10])
        {
            var s = Math.Sqrt(1 + m[0] - m[5] - m[10]) * 2; w = (m[9] - m[6]) / s; x = 0.25 * s; y = (m[1] + m[4]) / s; z = (m[2] + m[8]) / s;
        }
        else if (m[5] > m[10])
        {
            var s = Math.Sqrt(1 + m[5] - m[0] - m[10]) * 2; w = (m[2] - m[8]) / s; x = (m[1] + m[4]) / s; y = 0.25 * s; z = (m[6] + m[9]) / s;
        }
        else
        {
            var s = Math.Sqrt(1 + m[10] - m[0] - m[5]) * 2; w = (m[4] - m[1]) / s; x = (m[2] + m[8]) / s; y = (m[6] + m[9]) / s; z = 0.25 * s;
        }
        var norm = Math.Sqrt(w * w + x * x + y * y + z * z);
        return [w / norm, x / norm, y / norm, z / norm];
    }
}
