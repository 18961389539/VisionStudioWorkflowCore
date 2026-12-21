namespace VisionStudio.Engine.Nodes;

internal static class CameraDistortion
{
    public static string ResolveMode(LoadedCalibration? calibration, string option)
    {
        if (calibration is null)
        {
            if (option is "auto" or "none") return "none";
            throw new InvalidOperationException("coordinate.transformPoint.calibrationRequired: distortionMode requires a connected or parameter calibrationJson camera model.");
        }
        var lens = calibration.LensModel;
        var native = calibration.Model.NativeCameraType is not null || lens is "area_scan_polynomial" or "area_scan_telecentric_polynomial";
        if (option == "none") return "none";
        if (native)
            throw new InvalidOperationException($"coordinate.transformPoint.unsupportedDistortionModel: native JLVision lens model '{lens}' is not supported by managed point undistortion; undistort the image upstream with image.undistort or use a Brown-Conrady / OpenCV fisheye calibration model.");
        if (lens == "opencv_fisheye" && calibration.Model.DistCoeffs.Length != 4)
            throw new InvalidOperationException("coordinate.transformPoint.unsupportedDistortionModel: opencv_fisheye calibration requires exactly 4 distortion coefficients.");
        if (option == "auto") return lens == "opencv_fisheye" ? "opencv_fisheye" : "brown_conrady";
        if (option == "opencv_fisheye" && calibration.Model.DistCoeffs.Length != 4)
            throw new InvalidOperationException("coordinate.transformPoint.unsupportedDistortionModel: fisheye undistortion requires exactly 4 coefficients (k1,k2,k3,k4).");
        return option;
    }

    public static (double X, double Y) UndistortPoint(LoadedCalibration? calibration, string mode, double u, double v)
    {
        if (mode == "none" || calibration is null) return (u, v);
        var model = calibration.Model;
        var m = model.CameraMatrix;
        var fx = m[0][0]; var skew = m[0][1]; var cx = m[0][2]; var fy = m[1][1]; var cy = m[1][2];
        var yd = (v - cy) / fy;
        var xd = (u - cx - skew * yd) / fx;
        double xu, yu;
        if (mode == "opencv_fisheye")
        {
            var rd = Math.Sqrt(xd * xd + yd * yd);
            if (rd < 1e-15) { xu = 0; yu = 0; }
            else
            {
                var d = model.DistCoeffs;
                var k1 = d[0]; var k2 = d[1]; var k3 = d[2]; var k4 = d[3];
                var theta = rd;
                for (var i = 0; i < 50; i++)
                {
                    var t2 = theta * theta;
                    var f = theta * (1 + t2 * (k1 + t2 * (k2 + t2 * (k3 + t2 * k4)))) - rd;
                    var df = 1 + t2 * (3 * k1 + t2 * (5 * k2 + t2 * (7 * k3 + t2 * 9 * k4)));
                    if (Math.Abs(df) < 1e-15) break;
                    var step = f / df;
                    theta -= step;
                    if (Math.Abs(step) < 1e-14) break;
                }
                var t2Final = theta * theta;
                var residual = theta * (1 + t2Final * (k1 + t2Final * (k2 + t2Final * (k3 + t2Final * k4)))) - rd;
                if (!double.IsFinite(theta) || Math.Abs(residual) > 1e-8 || Math.Abs(theta) > 1.553)
                    throw new InvalidOperationException($"coordinate.transformPoint.distortionInversionFailed: fisheye distortion inversion did not converge (theta={theta:0.######}, residual={residual:0.###e0}); the pixel lies outside the invertible lens field.");
                var scale = Math.Tan(theta) / rd;
                if (!double.IsFinite(scale))
                    throw new InvalidOperationException("coordinate.transformPoint.distortionInversionFailed: fisheye undistorted radius is not finite.");
                xu = xd * scale; yu = yd * scale;
            }
        }
        else (xu, yu) = UndistortBrown(xd, yd, model.DistCoeffs);
        var uu = fx * xu + skew * yu + cx;
        var vv = fy * yu + cy;
        if (!double.IsFinite(uu) || !double.IsFinite(vv))
            throw new InvalidOperationException("coordinate.transformPoint.distortionInversionFailed: undistorted pixel is not finite.");
        return (uu, vv);
    }

    private static (double X, double Y) UndistortBrown(double xd, double yd, double[] coefficients)
    {
        var d = new double[14];
        Array.Copy(coefficients, d, coefficients.Length);
        if (d.All(v => v == 0)) return (xd, yd);
        var x = xd; var y = yd;
        for (var i = 0; i < 60; i++)
        {
            var forward = DistortBrown(x, y, d);
            var ex = forward.X - xd; var ey = forward.Y - yd;
            if (double.Hypot(ex, ey) < 1e-13) return (x, y);
            const double h = 1e-7;
            var px = DistortBrown(x + h, y, d);
            var py = DistortBrown(x, y + h, d);
            var j11 = (px.X - forward.X) / h; var j21 = (px.Y - forward.Y) / h;
            var j12 = (py.X - forward.X) / h; var j22 = (py.Y - forward.Y) / h;
            var det = j11 * j22 - j12 * j21;
            if (!double.IsFinite(det) || Math.Abs(det) < 1e-14) break;
            var dx = (j22 * ex - j12 * ey) / det;
            var dy = (-j21 * ex + j11 * ey) / det;
            if (!double.IsFinite(dx) || !double.IsFinite(dy)) break;
            x -= dx; y -= dy;
            if (Math.Abs(x) > 1e6 || Math.Abs(y) > 1e6) break;
        }
        var finalForward = DistortBrown(x, y, d);
        if (double.IsFinite(x) && double.IsFinite(y) && double.Hypot(finalForward.X - xd, finalForward.Y - yd) < 1e-9) return (x, y);
        throw new InvalidOperationException($"coordinate.transformPoint.distortionInversionFailed: Brown-Conrady distortion inversion did not converge for distorted pixel ({xd:0.######}, {yd:0.######}); the point may lie outside the model's invertible field.");
    }

    private static (double X, double Y) DistortBrown(double x, double y, double[] d)
    {
        var r2 = x * x + y * y; var r4 = r2 * r2; var r6 = r4 * r2;
        var denominator = 1 + d[5] * r2 + d[6] * r4 + d[7] * r6;
        if (Math.Abs(denominator) < 1e-15) return (double.NaN, double.NaN);
        var radial = (1 + d[0] * r2 + d[1] * r4 + d[4] * r6) / denominator;
        var xdist = x * radial + 2 * d[2] * x * y + d[3] * (r2 + 2 * x * x) + d[8] * r2 + d[9] * r4;
        var ydist = y * radial + d[2] * (r2 + 2 * y * y) + 2 * d[3] * x * y + d[10] * r2 + d[11] * r4;
        if (d[12] != 0 || d[13] != 0)
        {
            var tx = d[12]; var ty = d[13];
            var ctx = Math.Cos(tx); var stx = Math.Sin(tx); var cty = Math.Cos(ty); var sty = Math.Sin(ty);
            var xx = cty * xdist + sty * stx * ydist - sty * ctx;
            var yy = ctx * ydist + stx;
            var zz = sty * xdist - cty * stx * ydist + cty * ctx;
            if (Math.Abs(zz) < 1e-15) return (double.NaN, double.NaN);
            xdist = (cty * ctx * xx + sty * ctx * zz) / zz;
            ydist = (cty * ctx * yy - stx * zz) / zz;
        }
        return (xdist, ydist);
    }
}
