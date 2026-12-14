using OpenCvSharp;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

internal sealed partial class InspectionRun
{
    internal void Glue(Mat gray, bool closed)
    {
        int components, ends, branches;
        using var skeleton = new Mat();
        if (Native)
        {
            using var image = JLVisionImages.FromMat(gray);
            using var bead = image.Threshold(p["threshold"], 255);
            using var parts = bead.Connection();
            components = parts.CountObj();
            using var thin = bead.Skeleton();
            using var tips = thin.JunctionsSkeleton(out var joints);
            using (joints)
            {
                ends = tips.AreaCenter(out double _, out double _);
                branches = joints.AreaCenter(out double _, out double _);
            }
            using var binary = thin.RegionToBin(255, 0, gray.Width, gray.Height);
            using var mat = JLVisionImages.ToMat(binary);
            mat.CopyTo(skeleton);
        }
        else
        {
            using var mask = new Mat();
            using var labels = new Mat();
            Cv2.Threshold(gray, mask, p["threshold"] - 1, 255, ThresholdTypes.Binary);
            components = Cv2.ConnectedComponents(mask, labels) - 1;
            Cv2.XImgProc.Thinning(mask, skeleton);
            ends = branches = 0;
            // Count runs around each pixel, so a diagonal bend does not become a branch.
            Point[] ring = [new(-1,-1), new(0,-1), new(1,-1), new(1,0), new(1,1), new(0,1), new(-1,1), new(-1,0)];
            int cols = gray.Cols, rows = gray.Rows;
            bool On(int x, int y) => (uint)x < cols && (uint)y < rows && skeleton.At<byte>(y, x) != 0;
            for (int y = 0; y < rows; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < cols; x++)
                {
                    if (!On(x, y)) continue;
                    int runs = 0;
                    var last = On(x - 1, y);
                    foreach (var d in ring)
                    {
                        var current = On(x + d.X, y + d.Y);
                        if (current && !last) runs++;
                        last = current;
                    }
                    if (runs == 1) ends++;
                    if (runs > 2) branches++;
                }
            }
        }
        Found(components > 0);
        output["components"] = VisionValue.Integer(components);
        output["endpoints"] = VisionValue.Integer(ends);
        output["branches"] = VisionValue.Integer(branches);
        output["passed"] = VisionValue.Boolean(components == 1 && branches == 0 && ends == (closed ? 0 : 2)
            && Cv2.CountNonZero(skeleton) >= 3);
        Image(skeleton);
    }

    internal void Scratches(Mat gray)
    {
        if (p["low"] > p["high"]) throw new ArgumentException("low must not exceed high.");
        using var mask = new Mat(gray.Size(), MatType.CV_8UC1, Scalar.All(0));
        var lengths = new List<double>();
        if (Native)
        {
            using var image = JLVisionImages.FromMat(gray);
            using var lines = image.LinesGauss(p["sigma"], p["low"], p["high"], "dark", "false", "none", "false");
            using var sizes = lines.LengthXld();
            for (int i = 0; i < sizes.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                if (sizes[i].D < p["minLength"]) continue;
                using var line = lines.SelectObj(i + 1);
                line.GetContourXld(out var ys, out var xs);
                using (xs) using (ys)
                {
                    var path = Enumerable.Range(0, xs.Length).Select(j => new Point((int)Math.Round(xs[j].D), (int)Math.Round(ys[j].D))).ToArray();
                    Cv2.Polylines(mask, new[] { path }, false, Scalar.All(255));
                }
                lengths.Add(sizes[i].D);
            }
        }
        else
        {
            using var response = new Mat();
            using var weak = new Mat();
            var size = 2 * (int)Math.Ceiling(2 * p["sigma"]) + 1;
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(size, size));
            Cv2.MorphologyEx(gray, response, MorphTypes.BlackHat, kernel);
            Cv2.Threshold(response, weak, p["low"], 255, ThresholdTypes.Binary);
            Cv2.FindContours(weak, out Point[][] contours, out HierarchyIndex[] _, RetrievalModes.External, ContourApproximationModes.ApproxNone);
            foreach (var path in contours)
            {
                token.ThrowIfCancellationRequested();
                if (path.Length < 2) continue;
                var box = Cv2.MinAreaRect(path).Size;
                var length = Math.Max(box.Width, box.Height);
                if (length < p["minLength"] || length < 3 * Math.Max(1, Math.Min(box.Width, box.Height))) continue;
                using var region = new Mat(response, Cv2.BoundingRect(path));
                Cv2.MinMaxLoc(region, out _, out double peak);
                if (peak < p["high"]) continue;
                Cv2.FillPoly(mask, new[] { path }, Scalar.All(255));
                lengths.Add(length);
            }
        }
        Found(lengths.Count > 0);
        output["count"] = VisionValue.Integer(lengths.Count);
        output["lengths"] = VisionValue.NumberList(lengths);
        output["maxLength"] = VisionValue.Double(lengths.DefaultIfEmpty().Max());
        Image(mask);
    }
}
