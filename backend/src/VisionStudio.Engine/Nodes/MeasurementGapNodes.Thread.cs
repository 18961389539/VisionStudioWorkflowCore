using System.Text.Json;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed class ThreadMeasurementNode : IVisionNodeExecutor
{
    private const string ArithmeticPitchDiameterMethod = "arithmeticMeanOfMajorAndMinor";
    private const string GeometricPitchDiameterMethod = "flankAnglePitchBasicProfile";

    public string Type => "measure.thread";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var polarity = node.GetString("polarity", "profile").ToLowerInvariant();
        if (polarity is not ("profile" or "inverted")) throw new InvalidOperationException($"measure.thread polarity '{polarity}' is not supported (profile | inverted).");
        var minCrests = node.GetInt("minCrests", 3);
        if (minCrests is < 2 or > 500) throw new InvalidOperationException("measure.thread minCrests must be within 2..500.");
        var pitchTolerance = node.GetDouble("pitchTolerance", 0);
        if (!double.IsFinite(pitchTolerance) || pitchTolerance < 0) throw new InvalidOperationException("measure.thread pitchTolerance must be finite and >= 0 (0 disables the gate).");
        var step = node.GetDouble("sampleStep", 1);
        if (!double.IsFinite(step) || step is <= 0 or > 10000) throw new InvalidOperationException("measure.thread sampleStep must be within 0.01..10000 px.");
        var minValidIntervals = node.GetInt("minValidIntervals", 0);
        var expectedThreadAngleDeg = node.GetDouble("expectedThreadAngleDeg", 60);
        var threadAngleToleranceDeg = node.GetDouble("threadAngleToleranceDeg", 0);
        var minPolarityConfidence = node.GetDouble("minPolarityConfidence", 0);
        var certifyPitchDiameter = node.GetBool("certifyPitchDiameter", false);
        if (minValidIntervals is < 0 or > 500 ||
            !double.IsFinite(expectedThreadAngleDeg) || expectedThreadAngleDeg is < 1 or > 120 ||
            !double.IsFinite(threadAngleToleranceDeg) || threadAngleToleranceDeg is < 0 or > 120 ||
            !double.IsFinite(minPolarityConfidence) || minPolarityConfidence is < 0 or > 1)
            throw new InvalidOperationException("measure.thread interval/angle/polarity gates are invalid.");
        var requiredIntervals = minValidIntervals > 0 ? minValidIntervals : Math.Max(2, minCrests - 1);

        var (axis, dx, dy, axisLength) = ToleranceGeometry.Line(context, "axis");
        var normalX = -dy; var normalY = dx;
        var origin = axis.Start;

        var points = ProfileMath.SelectContour(context, node, false);
        if (points.Length < 8) return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "insufficient-points", nodeType: Type));
        var projectedU = new double[points.Length]; var projectedZ = new double[points.Length];
        for (var i = 0; i < points.Length; i++)
        {
            var px = points[i].X - origin.X; var py = points[i].Y - origin.Y;
            projectedU[i] = px * dx + py * dy;
            projectedZ[i] = (px * normalX + py * normalY) * (polarity == "inverted" ? -1 : 1);
        }
        // 沿给定轴线等距重采样（不是等弧长）：齿距是轴向长度，采样间隔必须与轴向一致
        var order = Enumerable.Range(0, projectedU.Length).OrderBy(i => projectedU[i]).ToArray();
        var sortedU = order.Select(i => projectedU[i]).ToArray();
        var sortedZ = order.Select(i => projectedZ[i]).ToArray();
        var (u, z) = ProfileMath.Uniformize(sortedU, sortedZ, step, 20000);
        var actualStep = u.Length > 1 ? (u[^1] - u[0]) / (u.Length - 1) : step;
        var maxObservedInputGap = 0d;
        for (var i = 1; i < sortedU.Length; i++)
            maxObservedInputGap = Math.Max(maxObservedInputGap, sortedU[i] - sortedU[i - 1]);
        var samples = new VisionPoint2D[u.Length];
        for (var i = 0; i < u.Length; i++)
            samples[i] = new VisionPoint2D(origin.X + u[i] * dx + normalX * z[i], origin.Y + u[i] * dy + normalY * z[i]);

        // 轻量三点平滑，抑制边缘抖动造成的伪极值
        var smooth = new double[z.Length];
        for (var i = 0; i < z.Length; i++)
        {
            var from = Math.Max(0, i - 1); var to = Math.Min(z.Length - 1, i + 1);
            var sum = 0.0; for (var k = from; k <= to; k++) sum += z[k];
            smooth[i] = sum / (to - from + 1);
        }
        var threshold = smooth.Min() + .6 * (smooth.Max() - smooth.Min());
        var minSpacing = Math.Max(2, z.Length / 200);
        var crests = new List<int>(); var valleys = new List<int>();
        for (var i = 1; i < smooth.Length - 1; i++)
        {
            if (smooth[i] >= smooth[i - 1] && smooth[i] > smooth[i + 1] && smooth[i] >= threshold)
            {
                if (crests.Count == 0 || i - crests[^1] >= minSpacing) crests.Add(i);
                else if (smooth[i] > smooth[crests[^1]]) crests[^1] = i;
            }
            else if (smooth[i] <= smooth[i - 1] && smooth[i] < smooth[i + 1])
            {
                if (valleys.Count == 0 || i - valleys[^1] >= minSpacing) valleys.Add(i);
                else if (smooth[i] < smooth[valleys[^1]]) valleys[^1] = i;
            }
        }
        if (crests.Count < minCrests)
            return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, $"thread-crests-{crests.Count}",
                new() { ["crestCount"] = VisionValue.Integer(crests.Count) }, nodeType: Type));

        // 亚像素峰谷细化：三点抛物线求极值偏移，消除“峰正好落在采样点上”的量化偏差。
        var refinedCrestU = crests.Select(index => RefineExtremum(u, z, index, actualStep).U).ToArray();
        var refinedCrestZ = crests.Select(index => RefineExtremum(u, z, index, actualStep).Z).ToArray();
        var refinedValleyU = valleys.Select(index => RefineExtremum(u, z, index, actualStep).U).ToArray();
        var refinedValleyZ = valleys.Select(index => RefineExtremum(u, z, index, actualStep).Z).ToArray();

        // 直径取**原始** z（不平滑）：平滑会削峰，直接用会让大径系统偏小一个百分点量级
        var crestZ = refinedCrestZ.Order().ToArray();
        var valleyZ = refinedValleyZ.Length > 0 ? refinedValleyZ.Order().ToArray() : crestZ;
        var major = 2 * Median(crestZ);
        var minor = 2 * Median(valleyZ);
        var pitches = new List<double>();
        for (var i = 1; i < crests.Count; i++) pitches.Add(refinedCrestU[i] - refinedCrestU[i - 1]);
        var pitch = Median(pitches.Order().ToArray());
        var halfAngles = new List<double>();
        var valleyPositions = valleys.Select((index, position) => (index, position)).ToDictionary(item => item.index, item => item.position);
        for (var i = 0; i < crests.Count - 1; i++)
        {
            var between = valleys.Where(v => v > crests[i] && v < crests[i + 1]).ToArray();
            if (between.Length == 0) continue;
            var valley = between.OrderByDescending(v => u[crests[i + 1]] - u[v]).First();
            var du = refinedValleyU[valleyPositions[valley]] - refinedCrestU[i];
            var dz = smooth[crests[i]] - smooth[valley];
            if (du > 1e-9 && dz > 1e-9) halfAngles.Add(Math.Atan2(dz, du) * 180 / Math.PI);
        }
        var threadAngle = halfAngles.Count > 0 ? 2 * Median(halfAngles.Order().ToArray()) : 0;
        // 实际牙侧斜率：在峰谷之间取 z 中间带（避开牙顶/牙底平台）做线性回归，剔除平台影响。
        // 对称 V 牙型中若牙侧对轴向斜率绝对值为 m，则包含角 θ = 180° - 2·atan(m)（60° 公制牙 m=tan60°）。
        var flankSlopes = new List<double>();
        void CollectFlank(int from, int to)
        {
            if (from > to) (from, to) = (to, from);
            if (to - from < 3) return;
            var minZ = double.PositiveInfinity; var maxZ = double.NegativeInfinity;
            for (var k = from; k <= to; k++) { minZ = Math.Min(minZ, z[k]); maxZ = Math.Max(maxZ, z[k]); }
            var span = maxZ - minZ;
            if (!(span > 1e-9)) return;
            var low = minZ + 0.2 * span; var high = maxZ - 0.2 * span;
            double meanU = 0, meanZ = 0; var count = 0;
            for (var k = from; k <= to; k++)
                if (z[k] >= low && z[k] <= high) { meanU += u[k]; meanZ += z[k]; count++; }
            if (count < 3) return;
            meanU /= count; meanZ /= count;
            double suu = 0, suz = 0;
            for (var k = from; k <= to; k++)
            {
                if (z[k] < low || z[k] > high) continue;
                var du = u[k] - meanU;
                suu += du * du; suz += du * (z[k] - meanZ);
            }
            if (!(suu > 1e-18)) return;
            var slope = suz / suu;
            if (double.IsFinite(slope) && Math.Abs(slope) > 1e-9) flankSlopes.Add(Math.Abs(slope));
        }
        for (var i = 0; i < crests.Count; i++)
        {
            var rightValley = valleys.Where(v => v > crests[i]).DefaultIfEmpty(-1).Min();
            if (rightValley >= 0) CollectFlank(crests[i], rightValley);
            var leftValley = valleys.Where(v => v < crests[i]).DefaultIfEmpty(-1).Max();
            if (leftValley >= 0) CollectFlank(leftValley, crests[i]);
        }
        var flankSlopeMedian = flankSlopes.Count > 0 ? Median(flankSlopes.Order().ToArray()) : double.NaN;
        var flankIncludedAngleDeg = double.IsFinite(flankSlopeMedian) && flankSlopeMedian > 0
            ? 180 - 2 * Math.Atan(flankSlopeMedian) * 180 / Math.PI
            : 0;
        var geometryAngleDeg = double.IsFinite(flankSlopeMedian) && flankIncludedAngleDeg > 1 && flankIncludedAngleDeg < 179
            ? flankIncludedAngleDeg
            : threadAngle;
        var maxPitchDeviation = pitches.Count > 0 ? pitches.Max(pitchValue => Math.Abs(pitchValue - pitch)) : 0;
        var crestPositionsJson = JsonSerializer.Serialize(refinedCrestU.Select(value => Math.Round(value, 6)).ToArray());
        var pitchIntervalsJson = JsonSerializer.Serialize(pitches.Select(value => Math.Round(value, 6)).ToArray());
        // 每个栅距 interval 的源索引必须可追溯：crest 序号 + 采样网格索引 + 亚像素位置。
        var pitchIntervalSourcesJson = JsonSerializer.Serialize(pitches.Select((value, interval) => new
        {
            fromCrestIndex = interval,
            toCrestIndex = interval + 1,
            fromSampleIndex = crests[interval],
            toSampleIndex = crests[interval + 1],
            fromRefinedU = Math.Round(refinedCrestU[interval], 6),
            toRefinedU = Math.Round(refinedCrestU[interval + 1], 6),
            pitch = Math.Round(value, 6)
        }));
        // 亚像素细化只消除量化主项，残余定位不确定度按半个采样步估计；栅距是两点之差。
        var crestLocalizationUncertaintyPx = actualStep / 2;
        var pitchUncertaintyPx = Math.Sqrt(2) * crestLocalizationUncertaintyPx;
        var validIntervalCount = pitches.Count;
        if (validIntervalCount < requiredIntervals)
            return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "insufficient-pitch-intervals", new()
            {
                ["crestCount"] = VisionValue.Integer(crests.Count),
                ["validIntervalCount"] = VisionValue.Integer(validIntervalCount),
                ["requiredIntervals"] = VisionValue.Integer(requiredIntervals),
                ["crestPositionsJson"] = VisionValue.String(crestPositionsJson),
                ["pitchIntervalsJson"] = VisionValue.String(pitchIntervalsJson)
            }, nodeType: Type));

        // 极性不能靠肉眼 overlay 判断：C/V 交替性 + 峰谷显著性 + 牙型角合理性给出可复现的置信度。
        var orderedFeatures = crests.Select(index => (Index: index, Kind: "crest"))
            .Concat(valleys.Select(index => (Index: index, Kind: "valley")))
            .OrderBy(feature => feature.Index).ToArray();
        var flips = 0;
        for (var i = 1; i < orderedFeatures.Length; i++)
            if (orderedFeatures[i].Kind != orderedFeatures[i - 1].Kind) flips++;
        var alternationRatio = orderedFeatures.Length > 1 ? flips / (double)(orderedFeatures.Length - 1) : 0;
        var salienceSpan = Math.Max(1e-9, smooth.Max() - smooth.Min());
        var peakValleySalience = Math.Clamp((Median(crestZ) - Median(valleyZ)) / salienceSpan, 0, 1);
        var threadAnglePlausible = geometryAngleDeg > 0 &&
            (threadAngleToleranceDeg <= 0 || Math.Abs(geometryAngleDeg - expectedThreadAngleDeg) <= threadAngleToleranceDeg + 1e-9);
        var polarityConfidence = 0.4 * alternationRatio + 0.3 * peakValleySalience + 0.3 * (threadAnglePlausible ? 1 : 0);
        if (polarityConfidence + 1e-9 < minPolarityConfidence)
            return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "thread-pattern-incomplete", new()
            {
                ["polarityConfidence"] = VisionValue.Double(polarityConfidence),
                ["crestValleyAlternation"] = VisionValue.Double(alternationRatio),
                ["peakValleySalience"] = VisionValue.Double(peakValleySalience),
                ["threadAnglePlausible"] = VisionValue.Boolean(threadAnglePlausible)
            }, nodeType: Type));

        // 中径估算：轮廓法看不到中径牙根，但比纯算术平均更接近几何定义——
        // 基本牙型中，大径到中径径向深度 = 3/8 H，中径到小径 = 1/4 H，H = P / (2 tan(θ/2))。
        // 用牙侧斜率反算的包含角 θ 与齿距 P 推算；若推算值落在 [小径, 大径] 之外或两侧不一致，
        // 回退算术平均并放大误差界。
        var arithmeticMean = (major + minor) / 2;
        // 只有落在常见螺纹牙型角范围内的几何角才用于中径推算：>100° 更像浅三角轮廓，
        // 按基本牙型公式会把牙深算小，必须回退算术平均并放大误差界。
        var angleUsable = geometryAngleDeg is > 15 and < 100 && pitch > 1e-9;
        var halfAngleRad = geometryAngleDeg * Math.PI / 360;
        var fundamentalHeight = angleUsable ? pitch / (2 * Math.Tan(halfAngleRad)) : double.NaN;
        var fromMajor = angleUsable ? major - 0.75 * fundamentalHeight : double.NaN;
        var fromMinor = angleUsable ? minor + 0.5 * fundamentalHeight : double.NaN;
        var geometryValid = double.IsFinite(fromMajor) && double.IsFinite(fromMinor)
            && fromMajor > minor && fromMajor < major
            && fromMinor > minor && fromMinor < major
            && Math.Abs(fromMajor - fromMinor) <= 0.5 * (major - minor) + 1e-9;
        double pitchDiameter;
        double pitchDiameterErrorBoundPx;
        string pitchDiameterMethod;
        if (geometryValid)
        {
            pitchDiameter = (fromMajor + fromMinor) / 2;
            pitchDiameterMethod = GeometricPitchDiameterMethod;
            // 模型不确定度 = 大径侧/小径侧推算的差之半；采样项 = 峰/谷各 ±step/2，合到直径 = ±step。
            pitchDiameterErrorBoundPx = Math.Abs(fromMajor - fromMinor) / 2 + actualStep;
        }
        else
        {
            pitchDiameter = arithmeticMean;
            pitchDiameterMethod = ArithmeticPitchDiameterMethod;
            // 算术平均的截顶不对称误差上界：基本牙型与平均法的差 = 0.125 H；角度不可用时退化为半牙高。
            var modelBound = angleUsable && double.IsFinite(fundamentalHeight)
                ? 0.125 * fundamentalHeight
                : (major - minor) / 2;
            pitchDiameterErrorBoundPx = modelBound + actualStep;
        }
        var pitchDiameterErrorBoundPct = major > 1e-12 ? pitchDiameterErrorBoundPx / major * 100 : 0;
        var pitchDiameterErrorIntervalLower = pitchDiameter - pitchDiameterErrorBoundPx;
        var pitchDiameterErrorIntervalUpper = pitchDiameter + pitchDiameterErrorBoundPx;
        var pitchDiameterErrorBasis = geometryValid
            ? "basic-profile: crest-to-pitch=3/8H, pitch-to-root=1/4H, H=pitch/(2*tan(flankIncludedAngle/2)); bound=|fromMajor-fromMinor|/2+sampleStep"
            : "fallback-arithmetic-mean: bound=0.125*H+sampleStep (H from flank-angle/pitch geometry; half tooth height if angle unusable)";

        // pitchTolerance 只检查“栅距是否一致”，与 pitchDiameter 是否可以放行是两件事。
        // 采样/细化不确定度参与判定：贴限时先要求加密复测，而不是直接放行。
        var conservativePitchDeviation = maxPitchDeviation + pitchUncertaintyPx;
        var pitchWithinRaw = pitchTolerance <= 0 || maxPitchDeviation <= pitchTolerance;
        var pitchWithin = pitchTolerance <= 0 || conservativePitchDeviation <= pitchTolerance;
        var denseResampleRequired = pitchTolerance > 0 && pitchWithinRaw && !pitchWithin;
        var within = pitchWithin;
        // 影像法只能给出节径估计（大小径几何推算），不能开启计量认证语义；认证节径必须来自专用量具。
        var certifiedUseAllowed = false;
        var diagnostics = CoordinateValidation.Diagnostics(Type, ("found", true), ("crestCount", crests.Count),
            ("sampleCount", samples.Length), ("pitch", pitch), ("majorDiameter", major), ("minorDiameter", minor),
            ("pitchDiameter", pitchDiameter), ("pitchDiameterMethod", pitchDiameterMethod),
            ("pitchDiameterArithmeticMean", arithmeticMean),
            ("pitchDiameterFromMajor", double.IsFinite(fromMajor) ? fromMajor : (double?)null),
            ("pitchDiameterFromMinor", double.IsFinite(fromMinor) ? fromMinor : (double?)null),
            ("pitchDiameterGeometryValid", geometryValid),
            ("fundamentalTriangleHeight", double.IsFinite(fundamentalHeight) ? fundamentalHeight : (double?)null),
            ("pitchDiameterErrorBoundPx", pitchDiameterErrorBoundPx),
            ("pitchDiameterErrorBoundPct", pitchDiameterErrorBoundPct),
            ("pitchDiameterErrorBasis", pitchDiameterErrorBasis),
            ("pitchDiameterIsEstimate", true), ("certifiedUseAllowed", certifiedUseAllowed),
            ("maxPitchDeviation", maxPitchDeviation), ("validIntervalCount", validIntervalCount),
            ("pitchIntervalSourcesJson", pitchIntervalSourcesJson),
            ("actualSampleStep", actualStep), ("maxObservedInputGap", maxObservedInputGap),
            ("crestLocalizationUncertaintyPx", crestLocalizationUncertaintyPx),
            ("pitchUncertaintyPx", pitchUncertaintyPx),
            ("conservativePitchDeviation", conservativePitchDeviation),
            ("denseResampleRequired", denseResampleRequired),
            ("crestValleyAlternation", alternationRatio), ("peakValleySalience", peakValleySalience),
            ("threadAnglePlausible", threadAnglePlausible), ("polarityConfidence", polarityConfidence),
            ("threadAngleDeg", threadAngle), ("flankIncludedAngleDeg", flankIncludedAngleDeg),
            ("flankSlopeMedian", double.IsFinite(flankSlopeMedian) ? flankSlopeMedian : (double?)null),
            ("geometryAngleDeg", geometryAngleDeg),
            ("axisLength", axisLength), ("withinTolerance", within));
        var threadOutputs = new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true), ["crestCount"] = VisionValue.Integer(crests.Count),
                ["sampleCount"] = VisionValue.Integer(samples.Length), ["pitch"] = VisionValue.Double(pitch),
                ["majorDiameter"] = VisionValue.Double(major), ["minorDiameter"] = VisionValue.Double(minor),
                ["pitchDiameter"] = VisionValue.Double(pitchDiameter), ["pitchDiameterMethod"] = VisionValue.String(pitchDiameterMethod),
                ["pitchDiameterEstimate"] = VisionValue.Double(pitchDiameter), ["pitchDiameterIsEstimate"] = VisionValue.Boolean(true),
                ["pitchDiameterArithmeticMean"] = VisionValue.Double(arithmeticMean),
                ["pitchDiameterGeometryValid"] = VisionValue.Boolean(geometryValid),
                ["pitchDiameterErrorBoundPx"] = VisionValue.Double(pitchDiameterErrorBoundPx),
                ["pitchDiameterErrorBoundPct"] = VisionValue.Double(pitchDiameterErrorBoundPct),
                ["pitchDiameterErrorIntervalLower"] = VisionValue.Double(pitchDiameterErrorIntervalLower),
                ["pitchDiameterErrorIntervalUpper"] = VisionValue.Double(pitchDiameterErrorIntervalUpper),
                ["pitchDiameterErrorBasis"] = VisionValue.String(pitchDiameterErrorBasis),
                ["certifiedUseAllowed"] = VisionValue.Boolean(certifiedUseAllowed),
                ["crestPositionsJson"] = VisionValue.String(crestPositionsJson),
                ["pitchIntervalsJson"] = VisionValue.String(pitchIntervalsJson),
                ["pitchIntervalSourcesJson"] = VisionValue.String(pitchIntervalSourcesJson),
                ["maxPitchDeviation"] = VisionValue.Double(maxPitchDeviation),
                ["actualSampleStep"] = VisionValue.Double(actualStep),
                ["maxObservedInputGap"] = VisionValue.Double(maxObservedInputGap),
                ["crestLocalizationUncertaintyPx"] = VisionValue.Double(crestLocalizationUncertaintyPx),
                ["pitchUncertaintyPx"] = VisionValue.Double(pitchUncertaintyPx),
                ["conservativePitchDeviation"] = VisionValue.Double(conservativePitchDeviation),
                ["denseResampleRequired"] = VisionValue.Boolean(denseResampleRequired),
                ["validIntervalCount"] = VisionValue.Integer(validIntervalCount),
                ["crestValleyAlternation"] = VisionValue.Double(alternationRatio),
                ["peakValleySalience"] = VisionValue.Double(peakValleySalience),
                ["threadAnglePlausible"] = VisionValue.Boolean(threadAnglePlausible),
                ["polarityConfidence"] = VisionValue.Double(polarityConfidence),
                ["threadAngleDeg"] = VisionValue.Double(threadAngle),
                ["flankIncludedAngleDeg"] = VisionValue.Double(flankIncludedAngleDeg),
                ["geometryAngleDeg"] = VisionValue.Double(geometryAngleDeg),
                ["threadDepth"] = VisionValue.Double((major - minor) / 2), ["withinTolerance"] = VisionValue.Boolean(within),
                ["diagnostics"] = VisionValue.String(diagnostics)
            };
        if (double.IsFinite(fromMajor)) threadOutputs["pitchDiameterFromMajor"] = VisionValue.Double(fromMajor);
        if (double.IsFinite(fromMinor)) threadOutputs["pitchDiameterFromMinor"] = VisionValue.Double(fromMinor);
        if (double.IsFinite(fundamentalHeight)) threadOutputs["fundamentalTriangleHeight"] = VisionValue.Double(fundamentalHeight);
        if (double.IsFinite(flankSlopeMedian)) threadOutputs["flankSlopeMedian"] = VisionValue.Double(flankSlopeMedian);
        return ValueTask.FromResult(new NodeExecutorResult(
            threadOutputs,
            new Dictionary<string, object?>
            {
                ["found"] = true, ["crestCount"] = crests.Count, ["pitch"] = pitch, ["majorDiameter"] = major,
                ["minorDiameter"] = minor, ["pitchDiameter"] = pitchDiameter, ["pitchDiameterMethod"] = pitchDiameterMethod,
                ["pitchDiameterArithmeticMean"] = arithmeticMean,
                ["pitchDiameterGeometryValid"] = geometryValid,
                ["pitchDiameterErrorBoundPx"] = pitchDiameterErrorBoundPx,
                ["pitchDiameterErrorBoundPct"] = pitchDiameterErrorBoundPct,
                ["pitchDiameterErrorBasis"] = pitchDiameterErrorBasis,
                ["pitchDiameterIsEstimate"] = true, ["certifiedUseAllowed"] = certifiedUseAllowed,
                ["maxPitchDeviation"] = maxPitchDeviation, ["validIntervalCount"] = validIntervalCount,
                ["pitchIntervalSourcesJson"] = pitchIntervalSourcesJson,
                ["actualSampleStep"] = actualStep, ["maxObservedInputGap"] = maxObservedInputGap,
                ["crestLocalizationUncertaintyPx"] = crestLocalizationUncertaintyPx,
                ["pitchUncertaintyPx"] = pitchUncertaintyPx,
                ["conservativePitchDeviation"] = conservativePitchDeviation,
                ["denseResampleRequired"] = denseResampleRequired,
                ["crestValleyAlternation"] = alternationRatio, ["peakValleySalience"] = peakValleySalience,
                ["threadAnglePlausible"] = threadAnglePlausible, ["polarityConfidence"] = polarityConfidence,
                ["threadAngleDeg"] = threadAngle,
                ["flankIncludedAngleDeg"] = flankIncludedAngleDeg,
                ["flankSlopeMedian"] = double.IsFinite(flankSlopeMedian) ? flankSlopeMedian : (double?)null,
                ["geometryAngleDeg"] = geometryAngleDeg,
                ["sampleCount"] = samples.Length, ["withinTolerance"] = within, ["unit"] = "px",
                ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            },
            crests.Select((_, k) => new VisionOverlay($"crest-{k}", VisionOverlayType.Point,
                X: origin.X + refinedCrestU[k] * dx + normalX * refinedCrestZ[k],
                Y: origin.Y + refinedCrestU[k] * dy + normalY * refinedCrestZ[k],
                Label: k == 0 ? "crest" : null)).ToArray()));
    }

    /// <summary>三点抛物线细化：返回亚像素 u/z 与相对采样点的偏移（-0.5..0.5 个采样步）。</summary>
    private static (double U, double Z, double Offset) RefineExtremum(double[] u, double[] z, int index, double step)
    {
        if (index <= 0 || index >= z.Length - 1) return (u[index], z[index], 0);
        var before = z[index - 1];
        var center = z[index];
        var after = z[index + 1];
        var denominator = before - 2 * center + after;
        var offset = Math.Abs(denominator) < 1e-12 ? 0 : 0.5 * (before - after) / denominator;
        offset = Math.Clamp(offset, -0.5, 0.5);
        return (u[index] + offset * step, center - 0.25 * (before - after) * offset, offset);
    }

    private static double Median(double[] sorted)
        => sorted.Length == 0 ? 0 : sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
}
