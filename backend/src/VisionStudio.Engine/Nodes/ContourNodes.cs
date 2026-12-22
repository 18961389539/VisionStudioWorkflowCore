using System.Text.Json;
using VisionStudio.Algorithms;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 5A-3 · contour.properties：计算轮廓派生几何属性，输出结构化属性列表 +
/// DetectionList（复用集合/循环节点）+ 选中轮廓的快捷几何输出。
/// </summary>
public sealed class ContourPropertiesNode : IVisionNodeExecutor
{
    public string Type => "contour.properties";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var contours = ContourNodesHelper.ReadContours(context, cancellationToken);
        var selectBy = node.GetString("selectBy", "largest").Trim().ToLowerInvariant();
        var indexRaw = selectBy == "index" ? node.GetDouble("index", 0) : 0;
        if (selectBy is not ("largest" or "smallest" or "first" or "last" or "index"))
            throw new InvalidOperationException("contour.properties selectBy must be largest, smallest, first, last or index.");
        if (selectBy == "index" && (!double.IsFinite(indexRaw) || indexRaw < 0 || indexRaw != Math.Truncate(indexRaw)))
            throw new InvalidOperationException($"contour.properties error=invalid-index: requestedIndex={indexRaw}; expected a nonnegative integer.");
        if (selectBy == "index" && indexRaw > int.MaxValue)
            throw new InvalidOperationException($"contour.properties error=invalid-index: requestedIndex={indexRaw}; expected a nonnegative Int32.");
        var index=(int)indexRaw;

        if (contours.Count == 0)
            throw new InvalidOperationException("contour.properties error=empty-contours: at least one contour is required (requestedIndex=0; candidateCount=0).");
        if (selectBy == "index" && index >= contours.Count)
            throw new InvalidOperationException($"contour.properties error=index-out-of-range: requestedIndex={index}; candidateCount={contours.Count}.");
        foreach (var c in contours)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (c.Points.Count < 3) throw new InvalidOperationException("contour.properties requires every contour to have at least 3 points.");
        }

        var metadataPolicy = node.GetString("metadataPolicy", "report").Trim().ToLowerInvariant();
        if (metadataPolicy is not ("report" or "reject"))
            throw new InvalidOperationException("contour.properties metadataPolicy must be report or reject.");

        var holeCountsByParent = new Dictionary<int, int>();
        var holeAreaSumByParent = new Dictionary<int, double>();
        var contoursByIndex = contours.ToDictionary(c => c.Index);
        foreach (var c in contours)
        {
            if (c.IsHole && c.ParentIndex >= 0)
            {
                holeCountsByParent[c.ParentIndex] = holeCountsByParent.GetValueOrDefault(c.ParentIndex) + 1;
                holeAreaSumByParent[c.ParentIndex] = holeAreaSumByParent.GetValueOrDefault(c.ParentIndex) + c.Area;
            }
        }

        var properties = contours.Select((c, i) => Compute(
            i,
            c,
            holeCountsByParent.GetValueOrDefault(c.Index),
            holeAreaSumByParent.GetValueOrDefault(c.Index),
            c.IsHole && c.ParentIndex >= 0 && contoursByIndex.TryGetValue(c.ParentIndex, out var parentContour) ? parentContour.Area : 0d,
            cancellationToken)).ToArray();
        var mismatched = properties.Where(property => !property.MetadataConsistent).ToArray();
        if (metadataPolicy == "reject" && mismatched.Length > 0)
            throw new InvalidOperationException(
                $"contour.properties stage=metadata-consistency: {mismatched.Length} contour(s) have Area/Perimeter/BoundingBox that disagree with their current points; " +
                $"first contradicted fields: {string.Join(",", mismatched[0].MetadataMismatches)} (contour {mismatched[0].Index}). Recompute the contour metadata or set metadataPolicy=report.");

        var selectedIndex = selectBy switch
        {
            "smallest" => IndexOfExtreme(contours, x => x.Area, ascending: true, cancellationToken),
            "first" => 0,
            "last" => contours.Count - 1,
            "index" => index,
            _ => IndexOfExtreme(contours, x => x.Area, ascending: false, cancellationToken)
        };
        var selectedProperties = properties[selectedIndex];

        var detections = properties.Select((p, i) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new VisionDetection(
                Index: i,
                X: p.BoundingBox.X,
                Y: p.BoundingBox.Y,
                Width: p.BoundingBox.Width,
                Height: p.BoundingBox.Height,
                Area: p.Area,
                Perimeter: p.Perimeter,
                Circularity: p.Circularity,
                Circle: p.MinEnclosingCircle,
                BoundingBox: p.BoundingBox);
        }).ToArray();

        var outputs = new Dictionary<string, VisionValue>
        {
            ["properties"] = VisionValue.ContourProperties(properties),
            ["detections"] = VisionValue.Detections(detections),
            ["count"] = VisionValue.Integer(properties.Length),
            ["selected"] = VisionValue.Integer(selectedProperties.Index),
            ["center"] = VisionValue.Point(selectedProperties.Centroid),
            ["circle"] = VisionValue.Circle(selectedProperties.MinEnclosingCircle),
            ["rectangle"] = VisionValue.Rectangle(selectedProperties.MinAreaRect),
            ["pose"] = VisionValue.Pose(new VisionPose2D(selectedProperties.Centroid.X, selectedProperties.Centroid.Y, selectedProperties.MinAreaRect.AngleDeg)),
            ["area"] = VisionValue.Double(selectedProperties.Area),
            ["circularity"] = VisionValue.Double(selectedProperties.Circularity),
            ["perimeter"] = VisionValue.Double(selectedProperties.Perimeter),
            ["solidity"] = VisionValue.Double(selectedProperties.Solidity),
            ["extent"] = VisionValue.Double(selectedProperties.Extent),
            ["aspectRatio"] = VisionValue.Double(selectedProperties.AspectRatio),
            ["equivalentDiameter"] = VisionValue.Double(selectedProperties.EquivalentDiameter),
            ["rectangularity"] = VisionValue.Double(selectedProperties.Rectangularity),
            ["majorAxisLength"] = VisionValue.Double(selectedProperties.MajorAxisLength),
            ["minorAxisLength"] = VisionValue.Double(selectedProperties.MinorAxisLength),
            ["principalAngleDeg"] = VisionValue.Double(selectedProperties.PrincipalAngleDeg),
            ["maxCurvature"] = VisionValue.Double(selectedProperties.MaxCurvature),
            ["holeCount"] = VisionValue.Integer(selectedProperties.HoleCount),
            ["startPoint"] = VisionValue.Point(selectedProperties.StartPoint),
            ["endPoint"] = VisionValue.Point(selectedProperties.EndPoint),
            ["isClosed"] = VisionValue.Boolean(selectedProperties.IsClosed),
            ["isSelfIntersecting"] = VisionValue.Boolean(selectedProperties.IsSelfIntersecting),
            ["orientation"] = VisionValue.String(selectedProperties.Orientation),
            ["pixelArea"] = VisionValue.Double(selectedProperties.PixelArea),
            ["geometricArea"] = VisionValue.Double(selectedProperties.GeometricArea),
            ["subpixelArea"] = VisionValue.Double(selectedProperties.SubpixelArea ?? 0d),
            ["externalArea"] = VisionValue.Double(selectedProperties.ExternalArea),
            ["netArea"] = VisionValue.Double(selectedProperties.NetArea),
            ["geometryValid"] = VisionValue.Boolean(selectedProperties.IsValid),
            ["invalidFields"] = VisionValue.String(JsonSerializer.Serialize(selectedProperties.InvalidFields)),
            ["metadataConsistent"] = VisionValue.Boolean(selectedProperties.MetadataConsistent),
            ["metadataMismatchedCount"] = VisionValue.Integer(mismatched.Length),
            ["geometrySource"] = VisionValue.String(selectedProperties.GeometrySource)
        };
        var diag = CoordinateValidation.Diagnostics(Type,
            ("count", properties.Length), ("selectBy", selectBy), ("selectedIndex", selectedProperties.Index),
            ("area", selectedProperties.Area), ("perimeter", selectedProperties.Perimeter),
            ("circularity", selectedProperties.Circularity), ("solidity", selectedProperties.Solidity),
            ("extent", selectedProperties.Extent), ("aspectRatio", selectedProperties.AspectRatio),
            ("equivalentDiameter", selectedProperties.EquivalentDiameter),
            ("geometryValid",selectedProperties.IsValid),("invalidFields",selectedProperties.InvalidFields),
            ("pointCount", selectedProperties.PointCount),
            ("metadataPolicy",metadataPolicy),("metadataConsistent",selectedProperties.MetadataConsistent),
            ("metadataConsistentCount",properties.Length-mismatched.Length),("metadataMismatchedCount",mismatched.Length),
            ("geometrySource",selectedProperties.GeometrySource),("metadataMismatches",selectedProperties.MetadataMismatches));
        outputs["diagnostics"] = VisionValue.String(diag);
        var overlays = new[]
        {
            new VisionOverlay("properties-center", VisionOverlayType.Point, X: selectedProperties.Centroid.X, Y: selectedProperties.Centroid.Y, Stroke: "#faad14", StrokeWidth: 3),
            new VisionOverlay("properties-rect", VisionOverlayType.Rectangle,
                Label: $"A={selectedProperties.Area:0} C={selectedProperties.Circularity:0.###} S={selectedProperties.Solidity:0.##}",
                X: selectedProperties.MinAreaRect.X, Y: selectedProperties.MinAreaRect.Y,
                Width: selectedProperties.MinAreaRect.Width, Height: selectedProperties.MinAreaRect.Height,
                AngleDeg: selectedProperties.MinAreaRect.AngleDeg, Stroke: "#faad14", StrokeWidth: 1.5),
            new VisionOverlay("properties-circle", VisionOverlayType.Circle,
                X: selectedProperties.MinEnclosingCircle.X, Y: selectedProperties.MinEnclosingCircle.Y,
                Radius: selectedProperties.MinEnclosingCircle.Radius, Stroke: "#13c2c2", StrokeWidth: 1)
        };

        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new NodeExecutorResult(
            outputs,
            new Dictionary<string, object?>
            {
                ["count"] = properties.Length,
                ["selectBy"] = selectBy,
                ["selectedIndex"] = selectedProperties.Index,
                ["selectedArea"] = Math.Round(selectedProperties.Area, 2),
                ["selectedCircularity"] = Math.Round(selectedProperties.Circularity, 4),
                ["selectedCentroid"] = $"{selectedProperties.Centroid.X:0.##},{selectedProperties.Centroid.Y:0.##}",
                ["selectedSolidity"] = Math.Round(selectedProperties.Solidity, 4),
                ["selectedAspectRatio"] = Math.Round(selectedProperties.AspectRatio, 4),
                ["selectedExtent"] = Math.Round(selectedProperties.Extent, 4),
                ["selectedEquivalentDiameter"] = Math.Round(selectedProperties.EquivalentDiameter, 4),
                ["metadataPolicy"] = metadataPolicy,
                ["metadataMismatchedCount"] = mismatched.Length,
                ["diagnostics"] = diag
            },
            overlays));
    }

    private static int IndexOfExtreme(IReadOnlyList<VisionContour> contours, Func<VisionContour, double> key, bool ascending, CancellationToken cancellationToken)
    {
        var best = 0;
        for (var i = 1; i < contours.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var compare = key(contours[i]).CompareTo(key(contours[best]));
            if (ascending ? compare < 0 : compare > 0) best = i;
        }
        return best;
    }

    private static VisionContourProperties Compute(
        int index,
        VisionContour contour,
        int holeCount,
        double childHoleAreaSum,
        double parentExternalArea,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var native = JlContourCodec.ToNative([contour]);
        var centroid = Centroid(contour, cancellationToken);
        native.SmallestRectangle2Xld(out double row, out double column, out double phi, out double length1, out double length2);
        var rotated = new VisionRectangle2D(column, row, length1 * 2, length2 * 2, -phi * 180 / Math.PI);
        using var hull = native.ShapeTransXld("convex");
        hull.GetContourXld(out var hullRows, out var hullColumns);
        double hullArea = 0;
        using (hullRows) using (hullColumns)
        {
            var originX = hullColumns.Length > 0 ? hullColumns[0].D : 0;
            var originY = hullRows.Length > 0 ? hullRows[0].D : 0;
            var compensation = 0d;
            for (var i = 0; i < hullRows.Length; i++)
            {
                if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                var j = (i + 1) % hullRows.Length;
                var x = hullColumns[i].D - originX; var y = hullRows[i].D - originY;
                var nextX = hullColumns[j].D - originX; var nextY = hullRows[j].D - originY;
                Add(ref hullArea, ref compensation, Math.FusedMultiplyAdd(x, nextY, -nextX * y));
            }
            hullArea = Math.Abs(hullArea) / 2;
        }
        // 元数据一致性：Area/Perimeter/BoundingBox 必须能由当前 Points 复现；抽稀后的轮廓会在此被标记。
        var mismatches = new List<string>();
        var recomputedArea = contour.Closed ? ClosedArea(contour.Points, cancellationToken) : contour.Area;
        var recomputedPerimeter = PolylineLength(contour.Points, contour.Closed, cancellationToken);
        var minX = double.MaxValue; var minY = double.MaxValue; var maxX = double.MinValue; var maxY = double.MinValue;
        for (var i = 0; i < contour.Points.Count; i++)
        {
            if ((i & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            var point = contour.Points[i];
            minX = Math.Min(minX, point.X); minY = Math.Min(minY, point.Y);
            maxX = Math.Max(maxX, point.X); maxY = Math.Max(maxY, point.Y);
        }
        if (contour.Closed && !Agrees(contour.Area, recomputedArea)) mismatches.Add("area");
        if (!Agrees(contour.Perimeter, recomputedPerimeter)) mismatches.Add("perimeter");
        if (!Agrees(contour.BoundingBox.X, minX) || !Agrees(contour.BoundingBox.Y, minY)
            || !Agrees(contour.BoundingBox.Width, maxX - minX) || !Agrees(contour.BoundingBox.Height, maxY - minY))
            mismatches.Add("boundingBox");
        var solidity = hullArea > 1e-9 ? Math.Min(1.0, contour.Area / hullArea) : 0;
        var boxArea = Math.Max(1e-9, contour.BoundingBox.Width * contour.BoundingBox.Height);
        var extent = Math.Min(1.0, contour.Area / boxArea);
        var longSide = Math.Max(rotated.Width, rotated.Height);
        var shortSide = Math.Max(1e-9, Math.Min(rotated.Width, rotated.Height));
        var equivalentDiameter = 2 * Math.Sqrt(contour.Area / Math.PI);
        var aspectRatio = longSide / shortSide;
        var rectArea = Math.Max(1e-9, rotated.Width * rotated.Height);
        var rectangularity = Math.Clamp(contour.Area / rectArea, 0d, 1d);
        var principalAngleDeg = rotated.AngleDeg;
        while (principalAngleDeg > 90d) principalAngleDeg -= 180d;
        while (principalAngleDeg <= -90d) principalAngleDeg += 180d;

        var maxCurvature = ComputeMaxCurvature(contour.Points, contour.IsClosed);
        var isSelfIntersecting = ContourCanonicalizer.FindSelfIntersection(contour.Points, contour.IsClosed, cancellationToken) is not null;
        var orientation = ContourCanonicalizer.ComputeOrientation(contour.Points, contour.IsClosed, contour.IsOrdered, contour.CoordinateFrame);
        var pixelArea = contour.IsClosed ? ContourNodeAlgorithms.ComputePixelArea(contour.Points, minX, minY, maxX, maxY, recomputedArea) : 0d;
        var geometricArea = contour.IsClosed ? recomputedArea : 0d;
        double? subpixelArea = contour.PixelOrSubpixel == ContourPrecision.Subpixel && contour.IsClosed ? recomputedArea : null;
        var externalArea = contour.IsHole ? parentExternalArea : contour.Area;
        var netArea = contour.IsHole ? 0d : Math.Max(0d, contour.Area - childHoleAreaSum);

        var invalid = new List<string>();
        if (contour.Area <= 1e-12) invalid.AddRange(["area","circularity","solidity","extent","equivalentDiameter"]);
        if (contour.Perimeter <= 1e-12) invalid.Add("circularity");
        if (hullArea <= 1e-9) invalid.Add("solidity");
        if (rotated.Width <= 1e-12 || rotated.Height <= 1e-12) invalid.Add("aspectRatio");
        if (contour.IsClosed && isSelfIntersecting) invalid.Add("selfIntersection");
        invalid=invalid.Distinct().ToList();
        if (new[] { centroid.X, centroid.Y, rotated.X, rotated.Y, rotated.Width, rotated.Height, rotated.AngleDeg,
            hullArea, solidity, extent, aspectRatio, equivalentDiameter }.Any(value => !double.IsFinite(value)))
            throw new InvalidOperationException("contour.properties geometry exceeds the finite numeric range; adjust coordinates or units.");
        cancellationToken.ThrowIfCancellationRequested();

        return new VisionContourProperties(
            index,
            contour.Points.Count,
            contour.Area,
            contour.Perimeter,
            contour.Circularity,
            centroid,
            contour.BoundingBox,
            contour.MinEnclosingCircle,
            rotated,
            solidity,
            extent,
            aspectRatio,
            equivalentDiameter)
        {
            IsValid = invalid.Count == 0,
            InvalidFields = invalid,
            MetadataConsistent = mismatches.Count == 0,
            MetadataMismatches = mismatches,
            GeometrySource = "declared-metadata+computed-from-points",
            Rectangularity = rectangularity,
            MajorAxisLength = longSide,
            MinorAxisLength = Math.Min(rotated.Width, rotated.Height),
            PrincipalAngleDeg = principalAngleDeg,
            MaxCurvature = maxCurvature,
            HoleCount = holeCount,
            StartPoint = contour.Points[0],
            EndPoint = contour.Points[^1],
            IsClosed = contour.IsClosed,
            IsSelfIntersecting = isSelfIntersecting,
            Orientation = orientation,
            PixelArea = pixelArea,
            GeometricArea = geometricArea,
            SubpixelArea = subpixelArea,
            ExternalArea = externalArea,
            NetArea = netArea
        };
    }

    private static double ComputeMaxCurvature(IReadOnlyList<VisionPoint2D> points, bool closed)
    {
        var n = points.Count;
        if (n < 3) return 0d;
        var maxK = 0d;
        for (var i = 0; i < n; i++)
        {
            if (!closed && (i == 0 || i == n - 1)) continue;
            var p0 = points[(i - 1 + n) % n];
            var p1 = points[i];
            var p2 = points[(i + 1) % n];
            var a = Math.Sqrt((p1.X - p0.X) * (p1.X - p0.X) + (p1.Y - p0.Y) * (p1.Y - p0.Y));
            var b = Math.Sqrt((p2.X - p1.X) * (p2.X - p1.X) + (p2.Y - p1.Y) * (p2.Y - p1.Y));
            var c = Math.Sqrt((p2.X - p0.X) * (p2.X - p0.X) + (p2.Y - p0.Y) * (p2.Y - p0.Y));
            var denom = a * b * c;
            if (denom <= 1e-12) continue;
            var twiceArea = Math.Abs((p1.X - p0.X) * (p2.Y - p0.Y) - (p1.Y - p0.Y) * (p2.X - p0.X));
            var k = (2d * twiceArea) / denom;
            if (k > maxK) maxK = k;
        }
        return maxK;
    }

    private static bool Agrees(double declared, double recomputed)
    {
        if (!double.IsFinite(declared) || !double.IsFinite(recomputed)) return false;
        var scale = Math.Max(1, Math.Max(Math.Abs(declared), Math.Abs(recomputed)));
        return Math.Abs(declared - recomputed) <= Math.Max(1e-6, 1e-4 * scale);
    }

    private static double ClosedArea(IReadOnlyList<VisionPoint2D> points, CancellationToken cancellationToken)
    {
        if (points.Count < 3) return 0;
        var sum = 0d; var compensation = 0d;
        var origin = points[0];
        for (var i = 0; i < points.Count; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var p = points[i]; var q = points[(i + 1) % points.Count];
            Add(ref sum, ref compensation, (p.X - origin.X) * (q.Y - origin.Y) - (q.X - origin.X) * (p.Y - origin.Y));
        }
        return Math.Abs(sum) / 2;
    }

    private static double PolylineLength(IReadOnlyList<VisionPoint2D> points, bool closed, CancellationToken cancellationToken)
    {
        var length = 0d; var compensation = 0d;
        for (var i = 1; i < points.Count; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            Add(ref length, ref compensation, MeasurementMath.Hypot(points[i].X - points[i - 1].X, points[i].Y - points[i - 1].Y));
        }
        if (closed && points.Count > 1)
            Add(ref length, ref compensation, MeasurementMath.Hypot(points[0].X - points[^1].X, points[0].Y - points[^1].Y));
        return length;
    }

    private static VisionPoint2D Centroid(VisionContour contour, CancellationToken cancellationToken)
    {
        // Translation removes the large common coordinate offset from products.
        // Compensated sums preserve small edges when a contour has many vertices.
        var origin = contour.Points[0];
        var twiceArea = 0d; var areaError = 0d;
        var momentX = 0d; var momentXError = 0d;
        var momentY = 0d; var momentYError = 0d;
        var meanX = 0d; var meanXError = 0d;
        var meanY = 0d; var meanYError = 0d;
        for (var i = 0; i < contour.Points.Count; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var p = contour.Points[i];
            var x = p.X - origin.X; var y = p.Y - origin.Y;
            Add(ref meanX, ref meanXError, x / contour.Points.Count);
            Add(ref meanY, ref meanYError, y / contour.Points.Count);
            if (!contour.Closed) continue;
            var q = contour.Points[(i + 1) % contour.Points.Count];
            var nextX = q.X - origin.X; var nextY = q.Y - origin.Y;
            var cross = Math.FusedMultiplyAdd(x, nextY, -nextX * y);
            Add(ref twiceArea, ref areaError, cross);
            Add(ref momentX, ref momentXError, (x + nextX) * cross);
            Add(ref momentY, ref momentYError, (y + nextY) * cross);
        }
        return contour.Closed && Math.Abs(twiceArea) > 1e-12
            ? new VisionPoint2D(origin.X + momentX / twiceArea / 3, origin.Y + momentY / twiceArea / 3)
            : new VisionPoint2D(origin.X + meanX, origin.Y + meanY);
    }

    private static void Add(ref double sum, ref double compensation, double value)
    {
        var corrected = value - compensation;
        var next = sum + corrected;
        compensation = (next - sum) - corrected;
        sum = next;
    }
}
