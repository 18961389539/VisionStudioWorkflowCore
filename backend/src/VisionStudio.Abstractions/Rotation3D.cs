namespace VisionStudio.Abstractions;

/// <summary>
/// Explicit 3D orientation conventions shared by pose nodes and tests.
/// <para>
/// Euler angles are always named by axis (eulerX, eulerY, eulerZ) and interpreted through both
/// <c>eulerOrder</c> (the sequence of three distinct axes, e.g. "ZYX") and <c>eulerConvention</c>:
/// <list type="bullet">
///   <item><description><b>intrinsic</b> (body axes): R = R_first(t_first) * R_second(t_second) * R_third(t_third).
///   For order ZYX this is R = Rz(rz) * Ry(ry) * Rx(rx), the robotics yaw-pitch-roll form.</description></item>
///   <item><description><b>extrinsic</b> (fixed axes): R = R_third(t_third) * R_second(t_second) * R_first(t_first).
///   For order ZYX this is R = Rx(rx) * Ry(ry) * Rz(rz).</description></item>
/// </list>
/// Rotation matrices are 3x3 row-major (<c>[r00,r01,r02,r10,...]</c>), active, column-vector:
/// <c>p_frame = R * p_local</c>. Quaternions are Hamilton (w, x, y, z), w first, unit length,
/// canonicalized to w &gt;= 0, representing the same active rotation as R. Angles are degrees,
/// normalized to (-180, 180].
/// </para>
/// </summary>
public static class VisionRotation3D
{
    public const string AngleUnit = "deg";
    public const string AngleRange = "(-180,180]";
    public const string Intrinsic = "intrinsic";
    public const string Extrinsic = "extrinsic";

    public static readonly string[] EulerOrders = ["ZYX", "XYZ", "YXZ", "ZXY", "YZX", "XZY"];

    public static string RequireEulerOrder(string? order, string name = "eulerOrder")
    {
        var normalized = (order ?? string.Empty).Trim().ToUpperInvariant();
        if (!EulerOrders.Contains(normalized, StringComparer.Ordinal))
            throw new InvalidOperationException($"{name} '{order}' is not supported; allowed orders: {string.Join(", ", EulerOrders)}.");
        return normalized;
    }

    public static string RequireEulerConvention(string? convention, string name = "eulerConvention")
    {
        var normalized = (convention ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized is not (Intrinsic or Extrinsic))
            throw new InvalidOperationException($"{name} '{convention}' is not supported; allowed conventions: {Intrinsic}, {Extrinsic}.");
        return normalized;
    }

    /// <summary>Explicit matrix product for the selected order and convention, e.g. "R = Rz * Ry * Rx (intrinsic ZYX)".</summary>
    public static string Composition(string order, string convention)
    {
        var normalizedOrder = RequireEulerOrder(order);
        var normalizedConvention = RequireEulerConvention(convention);
        var axes = normalizedOrder.ToCharArray();
        // intrinsic: R = R_axis1 * R_axis2 * R_axis3; extrinsic: R = R_axis3 * R_axis2 * R_axis1.
        var product = normalizedConvention == Intrinsic
            ? new[] { axes[0], axes[1], axes[2] }
            : new[] { axes[2], axes[1], axes[0] };
        return $"R = R{char.ToLowerInvariant(product[0])} * R{char.ToLowerInvariant(product[1])} * R{char.ToLowerInvariant(product[2])} ({normalizedConvention} {normalizedOrder})";
    }

    /// <summary>Normalize to (-180, 180] — the integer degree range used by every pose node in this codebase.</summary>
    public static double NormalizeAngleDeg(double angleDeg)
    {
        var normalized = VisionTransform2D.NormalizeAngleDeg(angleDeg);
        return normalized == 0 ? 0 : normalized;
    }

    /// <summary>
    /// Normalize a quaternion to unit length and a canonical sign (w &gt; 0, or w == 0 with the first
    /// non-zero component positive) so the same orientation always has one representation.
    /// A zero or non-finite quaternion is rejected rather than silently defaulted to identity.
    /// </summary>
    public static (double W, double X, double Y, double Z) NormalizeQuaternion(double w, double x, double y, double z, string name = "quaternion")
    {
        if (!double.IsFinite(w) || !double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
            throw new InvalidOperationException($"{name} components must be finite, got ({w}, {x}, {y}, {z}).");
        var norm = Math.Sqrt(w * w + x * x + y * y + z * z);
        if (!double.IsFinite(norm) || norm < 1e-12)
            throw new InvalidOperationException($"{name} has zero length and cannot represent an orientation; provide a non-zero (w,x,y,z).");
        w /= norm; x /= norm; y /= norm; z /= norm;
        if (w < 0 || (w == 0 && (x < 0 || (x == 0 && (y < 0 || (y == 0 && z < 0))))))
        {
            w = -w; x = -x; y = -y; z = -z;
        }
        // -0 and +0 compare equal but serialize differently; always emit positive zero.
        if (w == 0) w = 0;
        if (x == 0) x = 0;
        if (y == 0) y = 0;
        if (z == 0) z = 0;
        return (w, x, y, z);
    }

    /// <summary>Hamilton quaternion product (a ⊗ b), corresponding to rotation matrix product R(a) * R(b).</summary>
    public static (double W, double X, double Y, double Z) Multiply(
        (double W, double X, double Y, double Z) a, (double W, double X, double Y, double Z) b) => (
        a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z,
        a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
        a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
        a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W);

    /// <summary>Build the canonical unit quaternion for axis-indexed Euler angles (degrees).</summary>
    public static (double W, double X, double Y, double Z) EulerToQuaternion(
        string order, string convention, double angleXDeg, double angleYDeg, double angleZDeg)
    {
        var normalizedOrder = RequireEulerOrder(order);
        var normalizedConvention = RequireEulerConvention(convention);
        if (!double.IsFinite(angleXDeg) || !double.IsFinite(angleYDeg) || !double.IsFinite(angleZDeg))
            throw new InvalidOperationException("Euler angles must be finite.");
        var angles = new[] { angleXDeg, angleYDeg, angleZDeg };
        var axes = normalizedOrder.Select(AxisIndex).ToArray();
        // q(intrinsic a,b,c) = q_a ⊗ q_b ⊗ q_c; q(extrinsic a,b,c) = q_c ⊗ q_b ⊗ q_a.
        var sequence = normalizedConvention == Intrinsic ? axes : [axes[2], axes[1], axes[0]];
        var q = (W: 1.0, X: 0.0, Y: 0.0, Z: 0.0);
        foreach (var axis in sequence) q = Multiply(q, AxisAngleQuaternion(axis, angles[axis]));
        return NormalizeQuaternion(q.W, q.X, q.Y, q.Z);
    }

    /// <summary>Row-major 3x3 rotation matrix for a quaternion (active rotation, column vectors).</summary>
    public static double[] QuaternionToRotationMatrix(double w, double x, double y, double z)
    {
        var q = NormalizeQuaternion(w, x, y, z);
        var (qw, qx, qy, qz) = q;
        return
        [
            1 - 2 * (qy * qy + qz * qz), 2 * (qx * qy - qw * qz), 2 * (qx * qz + qw * qy),
            2 * (qx * qy + qw * qz), 1 - 2 * (qx * qx + qz * qz), 2 * (qy * qz - qw * qx),
            2 * (qx * qz - qw * qy), 2 * (qy * qz + qw * qx), 1 - 2 * (qx * qx + qy * qy)
        ];
    }

    /// <summary>Row-major 3x3 rotation matrix to canonical unit quaternion.</summary>
    public static (double W, double X, double Y, double Z) RotationMatrixToQuaternion(IReadOnlyList<double> rowMajor)
    {
        if (rowMajor.Count != 9 || rowMajor.Any(value => !double.IsFinite(value)))
            throw new InvalidOperationException("Rotation matrix must be 9 finite row-major values.");
        double r00 = rowMajor[0], r01 = rowMajor[1], r02 = rowMajor[2];
        double r10 = rowMajor[3], r11 = rowMajor[4], r12 = rowMajor[5];
        double r20 = rowMajor[6], r21 = rowMajor[7], r22 = rowMajor[8];
        double w, x, y, z;
        var trace = r00 + r11 + r22;
        if (trace > 0)
        {
            var s = Math.Sqrt(trace + 1.0) * 2;
            w = 0.25 * s; x = (r21 - r12) / s; y = (r02 - r20) / s; z = (r10 - r01) / s;
        }
        else if (r00 > r11 && r00 > r22)
        {
            var s = Math.Sqrt(1.0 + r00 - r11 - r22) * 2;
            w = (r21 - r12) / s; x = 0.25 * s; y = (r01 + r10) / s; z = (r02 + r20) / s;
        }
        else if (r11 > r22)
        {
            var s = Math.Sqrt(1.0 + r11 - r00 - r22) * 2;
            w = (r02 - r20) / s; x = (r01 + r10) / s; y = 0.25 * s; z = (r12 + r21) / s;
        }
        else
        {
            var s = Math.Sqrt(1.0 + r22 - r00 - r11) * 2;
            w = (r10 - r01) / s; x = (r02 + r20) / s; y = (r12 + r21) / s; z = 0.25 * s;
        }
        return NormalizeQuaternion(w, x, y, z, "rotation matrix");
    }

    /// <summary>
    /// Decompose a quaternion into axis-indexed Euler angles (degrees, normalized to (-180,180])
    /// using the explicit order and convention. At gimbal lock (middle axis angle ±90°) the
    /// redundant angle is set to zero; the resulting angles always rebuild the same rotation.
    /// </summary>
    public static (double X, double Y, double Z) QuaternionToEuler(
        double w, double x, double y, double z, string order, string convention)
    {
        var normalizedOrder = RequireEulerOrder(order);
        var normalizedConvention = RequireEulerConvention(convention);
        var matrix = QuaternionToRotationMatrix(w, x, y, z);
        return MatrixToEuler(matrix, normalizedOrder, normalizedConvention);
    }

    /// <summary>Decompose a row-major 3x3 rotation matrix into axis-indexed Euler angles (degrees).</summary>
    public static (double X, double Y, double Z) MatrixToEuler(IReadOnlyList<double> rowMajor, string order, string convention)
    {
        var normalizedOrder = RequireEulerOrder(order);
        var normalizedConvention = RequireEulerConvention(convention);
        if (rowMajor.Count != 9 || rowMajor.Any(value => !double.IsFinite(value)))
            throw new InvalidOperationException("Rotation matrix must be 9 finite row-major values.");
        var axes = normalizedOrder.Select(AxisIndex).ToArray();
        double[] axisAngles;
        if (normalizedConvention == Extrinsic)
        {
            // Extrinsic order (a1,a2,a3): R = R_a3(t3) R_a2(t2) R_a1(t1) -> t1,t2,t3 map to a1,a2,a3.
            var (t1, t2, t3) = ExtractExtrinsic(rowMajor, axes[0], axes[1], axes[2]);
            axisAngles = [t1, t2, t3];
        }
        else
        {
            // Intrinsic order (a1,a2,a3): R = R_a1(t1) R_a2(t2) R_a3(t3)
            // == extrinsic (a3,a2,a1) with angles (t3,t2,t1).
            var (t3, t2, t1) = ExtractExtrinsic(rowMajor, axes[2], axes[1], axes[0]);
            axisAngles = [t1, t2, t3];
        }
        var xyz = new double[3];
        for (var index = 0; index < 3; index++) xyz[axes[index]] = axisAngles[index];
        return (NormalizeAngleDeg(xyz[0]), NormalizeAngleDeg(xyz[1]), NormalizeAngleDeg(xyz[2]));
    }

    /// <summary>Geodesic rotation angle in degrees, in [0, 180], between two orientations.</summary>
    public static double RotationErrorDeg(
        double w1, double x1, double y1, double z1, double w2, double x2, double y2, double z2)
    {
        var a = NormalizeQuaternion(w1, x1, y1, z1, "pose quaternion");
        var b = NormalizeQuaternion(w2, x2, y2, z2, "reference quaternion");
        var dot = Math.Abs(a.W * b.W + a.X * b.X + a.Y * b.Y + a.Z * b.Z);
        var radians = 2.0 * Math.Acos(Math.Clamp(dot, 0.0, 1.0));
        return Math.Clamp(radians * 180.0 / Math.PI, 0.0, 180.0);
    }

    /// <summary>Row-major 4x4 homogeneous matrix [[R, t], [0, 1]] from rotation matrix and translation.</summary>
    public static double[] ToHomogeneousMatrix(double[] rotationRowMajor, double x, double y, double z)
    {
        if (rotationRowMajor.Length != 9)
            throw new InvalidOperationException("Rotation matrix must contain 9 values.");
        return
        [
            rotationRowMajor[0], rotationRowMajor[1], rotationRowMajor[2], x,
            rotationRowMajor[3], rotationRowMajor[4], rotationRowMajor[5], y,
            rotationRowMajor[6], rotationRowMajor[7], rotationRowMajor[8], z,
            0, 0, 0, 1
        ];
    }

    private static (double A, double B, double C) ExtractExtrinsic(IReadOnlyList<double> rowMajor, int axis1, int axis2, int axis3)
    {
        // Relabel (axis1,axis2,axis3) as canonical (x',y',z'): M = P^T R P is Rz(c) Ry(b) Rx(a).
        int[] axes = [axis1, axis2, axis3];
        double M(int row, int column) => rowMajor[axes[row] * 3 + axes[column]];
        var sinB = Math.Clamp(-M(2, 0), -1.0, 1.0);
        var b = Math.Asin(sinB);
        double a, c;
        if (Math.Abs(Math.Cos(b)) > 1e-9)
        {
            a = Math.Atan2(M(2, 1), M(2, 2));
            c = Math.Atan2(M(1, 0), M(0, 0));
        }
        else
        {
            // Gimbal lock: the rotations about the first and third canonical axes are coupled;
            // fix the third canonical angle to zero and solve the first.
            a = Math.Atan2(-M(1, 2), M(1, 1));
            c = 0;
        }
        const double toDegrees = 180.0 / Math.PI;
        // P = [e_axis1, e_axis2, e_axis3] can be an improper basis (odd axis permutation). Conjugating
        // a rotation by an improper orthogonal matrix keeps the axis but flips the angle sign, so the
        // canonical ZYX extraction above reads negated angles for odd permutations.
        var inversions = (axes[0] > axes[1] ? 1 : 0) + (axes[0] > axes[2] ? 1 : 0) + (axes[1] > axes[2] ? 1 : 0);
        var parity = inversions % 2 == 0 ? 1.0 : -1.0;
        return (parity * a * toDegrees, parity * b * toDegrees, parity * c * toDegrees);
    }

    private static (double W, double X, double Y, double Z) AxisAngleQuaternion(int axis, double angleDeg)
    {
        var half = angleDeg * Math.PI / 360.0;
        var s = Math.Sin(half);
        var c = Math.Cos(half);
        return axis switch
        {
            0 => (c, s, 0.0, 0.0),
            1 => (c, 0.0, s, 0.0),
            _ => (c, 0.0, 0.0, s)
        };
    }

    private static int AxisIndex(char axis) => axis switch
    {
        'X' => 0,
        'Y' => 1,
        'Z' => 2,
        _ => throw new InvalidOperationException($"Unknown Euler axis '{axis}'.")
    };
}
