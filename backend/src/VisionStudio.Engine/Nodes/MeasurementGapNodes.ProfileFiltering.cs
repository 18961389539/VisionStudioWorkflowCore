using System.Diagnostics;
using System.Text.Json;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed class ProfileFilterNode : IVisionNodeExecutor
{
    public string Type => "measure.profileFilter";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var step = node.GetDouble("sampleStep", 1);
        if (!double.IsFinite(step) || step is <= 0 or > 10000) throw new InvalidOperationException("measure.profileFilter sampleStep must be within 0.01..10000 px.");
        var cutoffParam = node.GetDouble("cutoffWavelength", 0);
        if (!double.IsFinite(cutoffParam) || cutoffParam < 0) throw new InvalidOperationException("measure.profileFilter cutoffWavelength must be finite and >= 0 (0 derives length/5).");
        var unit = node.GetString("unit", "px").Trim();
        if (unit.Length is < 1 or > 16) throw new InvalidOperationException("measure.profileFilter unit must be 1..16 characters (label only).");
        var calibrationScale = node.GetDouble("calibrationScale", 1);
        if (!double.IsFinite(calibrationScale) || calibrationScale <= 0)
            throw new InvalidOperationException("measure.profileFilter calibrationScale must be finite and > 0 (physical units per pixel).");
        var cutoffPhysical = node.GetDouble("cutoffPhysical", 0);
        if (!double.IsFinite(cutoffPhysical) || cutoffPhysical < 0)
            throw new InvalidOperationException("measure.profileFilter cutoffPhysical must be finite and >= 0 (0=off).");
        var calibrated = !unit.Equals("px", StringComparison.OrdinalIgnoreCase);
        if (!calibrated && cutoffPhysical > 0)
            throw new InvalidOperationException("measure.profileFilter cutoffPhysical requires a non-px unit and calibrationScale.");
        var endEffect = node.GetString("endEffect", "reflect").ToLowerInvariant();
        if (endEffect is not ("reflect" or "discard")) throw new InvalidOperationException($"measure.profileFilter endEffect '{endEffect}' is not supported (reflect | discard).");
        var closed = node.GetBool("closed", false);
        var minUsableLength = node.GetDouble("minUsableLength", 0);
        var minRetainedPoints = node.GetInt("minRetainedPoints", 0);
        var allowTruncatedKernel = node.GetBool("allowTruncatedKernel", false);
        var reflectTruncationPolicy = (node.GetString("reflectTruncationPolicy", "report") ?? "report").Trim().ToLowerInvariant();
        if (reflectTruncationPolicy is not ("report" or "fail"))
            throw new InvalidOperationException("measure.profileFilter reflectTruncationPolicy must be report or fail.");
        if (!double.IsFinite(minUsableLength) || minUsableLength < 0 || minRetainedPoints is < 0 or > 10000000)
            throw new InvalidOperationException("measure.profileFilter minUsableLength/minRetainedPoints must be >= 0 (0 disables each).");
        var nominalForm = (node.GetString("nominalForm", "none") ?? "none").Trim().ToLowerInvariant();
        if (nominalForm is not ("none" or "line" or "circle" or "spline"))
            throw new InvalidOperationException("measure.profileFilter nominalForm must be none, line, circle or spline.");
        var nominalSplineSegments = node.GetInt("nominalSplineSegments", 8);
        if (nominalSplineSegments is < 2 or > 64)
            throw new InvalidOperationException("measure.profileFilter nominalSplineSegments must be within 2..64.");
        var maxNominalFormResidual = node.GetDouble("maxNominalFormResidual", 0);
        if (!double.IsFinite(maxNominalFormResidual) || maxNominalFormResidual < 0)
            throw new InvalidOperationException("measure.profileFilter maxNominalFormResidual must be finite and >= 0 (0=off).");
        if (closed && nominalForm != "none")
            throw new InvalidOperationException("measure.profileFilter nominalForm requires an open profile; closed=true only supports nominalForm=none.");

        var points = ProfileMath.SelectContour(context, node, closed);
        if (points.Length < 3) return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "insufficient-points", nodeType: Type));

        var (inputU, inputZ, origin, ux, uy, inputGap) = ProfileMath.ProjectWithGap(points);
        if (ProfileMath.CheckInputGap(node, inputGap, points.Length, step, inputU) is { } gapFailure) return ValueTask.FromResult(gapFailure);
        var (u, z) = ProfileMath.Uniformize(inputU, inputZ, step, ToleranceGeometry.MaxPoints);
        var length = u[^1] - u[0];
        var actualStep = length / (u.Length - 1);

        // ISO 16610-21 要求名义直线轮廓：曲面/圆弧/样条先拟合并扣除名义形状，避免形状误差混入波纹度。
        var nominalApplied = nominalForm != "none";
        var nominal = new double[u.Length];
        var nominalFit = new NominalFormFit();
        if (nominalApplied)
        {
            if (!ProfileMath.TryFitNominalForm(nominalForm, u, z, nominalSplineSegments, out nominalFit))
                return ValueTask.FromResult(ToleranceGeometry.Missing(u.Length, "nominal-form-fit-failed", new()
                {
                    ["nominalForm"] = VisionValue.String(nominalForm),
                    ["nominalFormMessage"] = VisionValue.String($"Could not fit a {nominalForm} nominal datum to the projected profile.")
                }, nodeType: Type));
            if (maxNominalFormResidual > 0 && nominalFit.Rms > maxNominalFormResidual + 1e-9)
                return ValueTask.FromResult(ToleranceGeometry.Missing(u.Length, "nominal-form-fit-poor", new()
                {
                    ["nominalForm"] = VisionValue.String(nominalForm),
                    ["nominalFormRms"] = VisionValue.Double(nominalFit.Rms),
                    ["maxNominalFormResidual"] = VisionValue.Double(maxNominalFormResidual),
                    ["nominalFormJson"] = VisionValue.String(nominalFit.FitJson)
                }, nodeType: Type));
            Array.Copy(nominalFit.Nominal, nominal, nominal.Length);
        }
        var zForFilter = nominalApplied ? new double[u.Length] : z;
        if (nominalApplied)
            for (var i = 0; i < u.Length; i++) zForFilter[i] = z[i] - nominal[i];

        // 物理截止优先；否则显式像素截止；最后才按评价长度 /5 自动推导，并输出推导输入。
        var cutoff = cutoffPhysical > 0 ? cutoffPhysical / calibrationScale
            : cutoffParam > 0 ? cutoffParam
            : length / 5;
        var cutoffSource = cutoffPhysical > 0 ? "physical" : cutoffParam > 0 ? "pixel-parameter" : "auto-length/5";
        var cutoffDerivationInput = cutoffPhysical > 0 ? cutoffPhysical : cutoffParam > 0 ? cutoffParam : length;
        if (cutoff <= actualStep * 2) throw new InvalidOperationException("measure.profileFilter cutoffWavelength must exceed two sample steps. Lower sampleStep or raise the cutoff.");
        var reflect = endEffect == "reflect";
        var requestedRadius = ProfileMath.GaussianRadius(cutoff, actualStep);
        if (!reflect && requestedRadius > (u.Length - 2) / 2)
            return ValueTask.FromResult(ToleranceGeometry.Missing(u.Length, "insufficient-gaussian-support", nodeType: Type));
        var mean = ProfileMath.Gaussian(zForFilter, cutoff, actualStep, reflect, cancellationToken, out var edge);
        var start = reflect ? 0 : edge;
        var end = reflect ? u.Length : u.Length - edge;
        var removed = u.Length - (end - start);
        var usableLength = u[end - 1] - u[start];
        var kernelTruncated = edge < requestedRadius;
        var retainedPointCount = end - start;
        var droppedHeadLength = u[start] - u[0];
        var droppedTailLength = u[^1] - u[end - 1];
        var usableLengthRatio = length > 1e-12 ? usableLength / length : 0;
        // discard 模式下核被截断意味着边缘支撑不足：默认拒绝，只有显式声明才允许。
        // reflect 模式的核截断此前被静默接受；默认至少显式报告，可配置为失败。
        if (reflect && kernelTruncated && reflectTruncationPolicy == "fail" && !allowTruncatedKernel)
            return ValueTask.FromResult(ToleranceGeometry.Missing(retainedPointCount, "kernel-truncated-reflect", new()
            {
                ["requestedKernelRadius"] = VisionValue.Integer(requestedRadius),
                ["effectiveKernelRadius"] = VisionValue.Integer(edge),
                ["reflectTruncationPolicy"] = VisionValue.String(reflectTruncationPolicy)
            }, nodeType: Type));
        if (!reflect && kernelTruncated && !allowTruncatedKernel)
            return ValueTask.FromResult(ToleranceGeometry.Missing(retainedPointCount, "kernel-truncated", new()
            {
                ["usableLength"] = VisionValue.Double(usableLength),
                ["kernelTruncated"] = VisionValue.Boolean(true),
                ["requestedKernelRadius"] = VisionValue.Integer(requestedRadius),
                ["effectiveKernelRadius"] = VisionValue.Integer(edge)
            }, nodeType: Type));
        if ((minUsableLength > 0 && usableLength < minUsableLength - 1e-9) ||
            (minRetainedPoints > 0 && retainedPointCount < minRetainedPoints))
            return ValueTask.FromResult(ToleranceGeometry.Missing(retainedPointCount, "insufficient-usable-length", new()
            {
                ["usableLength"] = VisionValue.Double(usableLength),
                ["usableLengthRatio"] = VisionValue.Double(usableLengthRatio),
                ["minUsableLength"] = VisionValue.Double(minUsableLength),
                ["minRetainedPoints"] = VisionValue.Integer(minRetainedPoints)
            }, nodeType: Type));

        var waviness = new VisionPoint2D[end - start];
        var residual = new VisionPoint2D[end - start];
        var residualPeak = 0.0; var wavinessPeak = 0.0; var sumSquares = 0.0;
        for (var i = start; i < end; i++)
        {
            var baseZ = nominalApplied ? nominal[i] : 0;
            var deviation = zForFilter[i] - mean[i];
            waviness[i - start] = ProfileMath.Unproject(origin, ux, uy, u[i], baseZ + mean[i]);
            residual[i - start] = ProfileMath.Unproject(origin, ux, uy, u[i], baseZ + deviation);
            residualPeak = Math.Max(residualPeak, Math.Abs(deviation));
            wavinessPeak = Math.Max(wavinessPeak, Math.Abs(mean[i]));
            sumSquares += deviation * deviation;
        }
        // 幅值单独出标量：PointList 是像素坐标（含主轴倾角），直接量 Y 会混入线性趋势
        var residualRms = end > start ? Math.Sqrt(sumSquares / (end - start)) : 0;
        var diagnostics = CoordinateValidation.Diagnostics(Type, ("found", true), ("sampleCount", residual.Length),
            ("cutoff", cutoff), ("length", length), ("removedPointCount", removed), ("endEffect", endEffect),
            ("actualSampleStep", actualStep), ("maxObservedInputGap", inputGap),
            ("usableLength", usableLength), ("kernelTruncated", kernelTruncated), ("unit", unit),
            ("cutoffSource", cutoffSource), ("cutoffDerivationInput", cutoffDerivationInput),
            ("calibrationScale", calibrationScale), ("unitConversionSource", calibrated ? "calibrationScale" : "pixel"),
            ("retainedPointCount", retainedPointCount), ("droppedHeadLength", droppedHeadLength),
            ("droppedTailLength", droppedTailLength), ("usableLengthRatio", usableLengthRatio),
            ("minUsableLength", minUsableLength), ("minRetainedPoints", minRetainedPoints),
            ("nominalForm", nominalForm), ("nominalFormApplied", nominalApplied),
            ("nominalFormRms", nominalApplied ? nominalFit.Rms : 0),
            ("nominalFormPeak", nominalApplied ? nominalFit.Peak : 0),
            ("nominalSplineSegments", nominalSplineSegments), ("maxNominalFormResidual", maxNominalFormResidual),
            ("residualPeak", residualPeak), ("wavinessPeak", wavinessPeak));
        var filterOutputs = new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true), ["sampleCount"] = VisionValue.Integer(residual.Length),
                ["cutoff"] = VisionValue.Double(cutoff), ["waviness"] = VisionValue.PointList(waviness),
                ["residual"] = VisionValue.PointList(residual), ["length"] = VisionValue.Double(length),
                ["residualPeak"] = VisionValue.Double(residualPeak), ["wavinessPeak"] = VisionValue.Double(wavinessPeak),
                ["residualRms"] = VisionValue.Double(residualRms),
                ["actualSampleStep"] = VisionValue.Double(actualStep), ["maxObservedInputGap"] = VisionValue.Double(inputGap),
                ["usableLength"] = VisionValue.Double(usableLength), ["kernelTruncated"] = VisionValue.Boolean(kernelTruncated),
                ["retainedPointCount"] = VisionValue.Integer(retainedPointCount),
                ["droppedHeadLength"] = VisionValue.Double(droppedHeadLength),
                ["droppedTailLength"] = VisionValue.Double(droppedTailLength),
                ["usableLengthRatio"] = VisionValue.Double(usableLengthRatio),
                ["removedPointCount"] = VisionValue.Integer(removed),
                ["unit"] = VisionValue.String(unit), ["cutoffSource"] = VisionValue.String(cutoffSource),
                ["cutoffDerivationInput"] = VisionValue.Double(cutoffDerivationInput),
                ["autoCutoffInputLength"] = VisionValue.Double(length),
                ["calibrationScale"] = VisionValue.Double(calibrationScale),
                ["unitConversionSource"] = VisionValue.String(calibrated ? "calibrationScale" : "pixel"),
                ["nominalForm"] = VisionValue.String(nominalForm),
                ["nominalFormApplied"] = VisionValue.Boolean(nominalApplied),
                ["nominalFormRms"] = VisionValue.Double(nominalApplied ? nominalFit.Rms : 0),
                ["nominalFormPeak"] = VisionValue.Double(nominalApplied ? nominalFit.Peak : 0),
                ["nominalFormJson"] = VisionValue.String(nominalApplied ? nominalFit.FitJson : "{}"),
                ["diagnostics"] = VisionValue.String(diagnostics)
            };
        if (calibrated)
        {
            // 像素幅值不能直接与物理图纸公差比较：标定后同时给出物理量，供下游判定直接引用。
            filterOutputs["cutoffPhysical"] = VisionValue.Double(cutoff * calibrationScale);
            filterOutputs["residualPeakPhysical"] = VisionValue.Double(residualPeak * calibrationScale);
            filterOutputs["residualRmsPhysical"] = VisionValue.Double(residualRms * calibrationScale);
            filterOutputs["wavinessPeakPhysical"] = VisionValue.Double(wavinessPeak * calibrationScale);
            filterOutputs["usableLengthPhysical"] = VisionValue.Double(usableLength * calibrationScale);
            filterOutputs["actualSampleStepPhysical"] = VisionValue.Double(actualStep * calibrationScale);
            filterOutputs["physicalUnit"] = VisionValue.String(unit);
        }
        return ValueTask.FromResult(new NodeExecutorResult(filterOutputs,
            new Dictionary<string, object?>
            {
                ["found"] = true, ["cutoff"] = cutoff, ["length"] = length, ["sampleCount"] = residual.Length,
                ["removedPointCount"] = removed, ["endEffect"] = endEffect, ["residualPeak"] = residualPeak,
                ["actualSampleStep"] = actualStep, ["maxObservedInputGap"] = inputGap,
                ["usableLength"] = usableLength, ["kernelTruncated"] = kernelTruncated,
                ["wavinessPeak"] = wavinessPeak, ["residualRms"] = residualRms, ["unit"] = unit,
                ["cutoffSource"] = cutoffSource, ["cutoffDerivationInput"] = cutoffDerivationInput,
                ["calibrationScale"] = calibrationScale, ["unitConversionSource"] = calibrated ? "calibrationScale" : "pixel",
                ["residualPeakPhysical"] = calibrated ? residualPeak * calibrationScale : (double?)null,
                ["residualRmsPhysical"] = calibrated ? residualRms * calibrationScale : (double?)null,
                ["wavinessPeakPhysical"] = calibrated ? wavinessPeak * calibrationScale : (double?)null,
                ["usableLengthPhysical"] = calibrated ? usableLength * calibrationScale : (double?)null,
                ["physicalUnit"] = calibrated ? unit : "px",
                ["nominalForm"] = nominalForm,
                ["nominalFormApplied"] = nominalApplied,
                ["nominalFormRms"] = nominalApplied ? nominalFit.Rms : 0,
                ["nominalFormPeak"] = nominalApplied ? nominalFit.Peak : 0,
                ["nominalFormJson"] = nominalApplied ? nominalFit.FitJson : "{}",
                ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            }));
    }
}

public sealed class ProfileRoughnessNode : IVisionNodeExecutor
{
    public string Type => "measure.roughness";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var step = node.GetDouble("sampleStep", 1);
        if (!double.IsFinite(step) || step is <= 0 or > 10000) throw new InvalidOperationException("measure.roughness sampleStep must be within 0.01..10000 px.");
        var cutoffParam = node.GetDouble("cutoffWavelength", 0);
        if (!double.IsFinite(cutoffParam) || cutoffParam < 0) throw new InvalidOperationException("measure.roughness cutoffWavelength must be finite and >= 0 (0 derives length/5).");
        var evaluationParam = node.GetDouble("evaluationLength", 0);
        if (!double.IsFinite(evaluationParam) || evaluationParam < 0) throw new InvalidOperationException("measure.roughness evaluationLength must be finite and >= 0 (0 uses the whole profile).");
        var unit = node.GetString("unit", "px").Trim();
        if (unit.Length is < 1 or > 16) throw new InvalidOperationException("measure.roughness unit must be 1..16 characters (label only).");
        var calibrationScale = node.GetDouble("calibrationScale", 1);
        if (!double.IsFinite(calibrationScale) || calibrationScale <= 0)
            throw new InvalidOperationException("measure.roughness calibrationScale must be finite and > 0 (physical units per pixel).");
        var cutoffPhysical = node.GetDouble("cutoffPhysical", 0);
        var evaluationPhysical = node.GetDouble("evaluationLengthPhysical", 0);
        if (!double.IsFinite(cutoffPhysical) || cutoffPhysical < 0 || !double.IsFinite(evaluationPhysical) || evaluationPhysical < 0)
            throw new InvalidOperationException("measure.roughness physical cutoff/evaluation length must be finite and >= 0 (0=off).");
        if (unit.Equals("px", StringComparison.OrdinalIgnoreCase) && (cutoffPhysical > 0 || evaluationPhysical > 0))
            throw new InvalidOperationException("measure.roughness physical cutoff/evaluation length requires a non-px unit and calibrationScale.");
        var calibrated = !unit.Equals("px", StringComparison.OrdinalIgnoreCase);
        var maxRa = node.GetDouble("maxRa", 0);
        if (!double.IsFinite(maxRa) || maxRa < 0) throw new InvalidOperationException("measure.roughness maxRa must be finite and >= 0 (0 disables the gate).");
        var maxRz = node.GetDouble("maxRz", 0);
        if (!double.IsFinite(maxRz) || maxRz < 0) throw new InvalidOperationException("measure.roughness maxRz must be finite and >= 0 (0 disables the gate).");
        var evaluationStartPx = node.GetDouble("evaluationStartPx", -1);
        if (!double.IsFinite(evaluationStartPx)) throw new InvalidOperationException("measure.roughness evaluationStartPx must be finite (-1 uses the trailing window).");
        var endEffect = node.GetString("endEffect", "reflect").Trim().ToLowerInvariant();
        if (endEffect is not ("reflect" or "discard"))
            throw new InvalidOperationException("measure.roughness endEffect must be reflect or discard.");
        var maxInputStraightness = node.GetDouble("maxInputStraightness", 0);
        if (!double.IsFinite(maxInputStraightness) || maxInputStraightness < 0)
            throw new InvalidOperationException("measure.roughness maxInputStraightness must be finite and >= 0 (0=report-only warning).");

        VisionPoint2D[] points;
        if (context.TryGetValue("pointList", out var wired))
        {
            var list = wired.Require<IReadOnlyList<VisionPoint2D>>("pointList");
            if (list.Count > ToleranceGeometry.MaxPoints) throw new InvalidOperationException("Point list exceeds the 20000-point budget.");
            points = ToleranceGeometry.Points(list.ToArray(), closed: false);
        }
        else
        {
            points = ProfileMath.SelectContour(context, node, false);
        }
        if (points.Length < 4) return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "insufficient-points", nodeType: Type));

        var (inputU, inputZ, _, _, _, inputGap) = ProfileMath.ProjectWithGap(points);
        if (ProfileMath.CheckInputGap(node, inputGap, points.Length, step, inputU) is { } gapFailure) return ValueTask.FromResult(gapFailure);
        var (u, z) = ProfileMath.Uniformize(inputU, inputZ, step, ToleranceGeometry.MaxPoints);
        var length = u[^1] - u[0];
        var actualStep = length / (u.Length - 1);
        // 影像法 Ra/Rq/Rz 只对名义直线边有效：先对输入做最小二乘直线度前置校验。
        // 形状误差（圆弧/弯曲/折线）会混入粗糙度并系统性抬高幅值，必须校验并告警。
        ProfileMath.FitLineStats(u, z, out _, out var inputStraightnessSlope,
            out var inputStraightnessRms, out var inputStraightnessPeak);
        var inputStraightnessOk = maxInputStraightness <= 0 || inputStraightnessPeak <= maxInputStraightness + 1e-9;
        if (!inputStraightnessOk)
            return ValueTask.FromResult(ToleranceGeometry.Missing(u.Length, "input-profile-not-straight", new()
            {
                ["inputStraightnessPeakPx"] = VisionValue.Double(inputStraightnessPeak),
                ["inputStraightnessRmsPx"] = VisionValue.Double(inputStraightnessRms),
                ["inputStraightnessSlope"] = VisionValue.Double(inputStraightnessSlope),
                ["maxInputStraightness"] = VisionValue.Double(maxInputStraightness),
                ["inputStraightnessOk"] = VisionValue.Boolean(false),
                ["straightnessWarning"] = VisionValue.Boolean(true),
                ["straightnessWarningReason"] = VisionValue.String("input-straightness-exceeded"),
                ["inputStraightnessNote"] = VisionValue.String("roughness requires a nominally straight sampled edge; form error contaminates Ra/Rq/Rz")
            }, nodeType: Type));
        // 物理截止优先：锁定在配方里的物理波长不随视野/分辨率变化，像素参数保持只读兼容。
        var cutoff = cutoffPhysical > 0 ? cutoffPhysical / calibrationScale
            : cutoffParam > 0 ? cutoffParam
            : length / 5;
        var cutoffSource = cutoffPhysical > 0 ? "physical" : cutoffParam > 0 ? "pixel-parameter" : "auto-length/5";
        var cutoffDerivationInput = cutoffPhysical > 0 ? cutoffPhysical : cutoffParam > 0 ? cutoffParam : length;
        if (cutoff <= actualStep * 2) throw new InvalidOperationException("measure.roughness cutoffWavelength must exceed two sample steps. Lower sampleStep or raise the cutoff.");
        var reflect = endEffect == "reflect";
        var requestedRadius = ProfileMath.GaussianRadius(cutoff, actualStep);
        if (!reflect && requestedRadius > (u.Length - 3) / 2)
            return ValueTask.FromResult(ToleranceGeometry.Missing(u.Length, "insufficient-gaussian-support", nodeType: Type));
        var start = reflect ? 0 : requestedRadius;
        var end = reflect ? u.Length : u.Length - requestedRadius;
        var available = u[end - 1] - u[start];
        var evaluationPx = evaluationPhysical > 0 ? evaluationPhysical / calibrationScale : evaluationParam;
        var requestedLength = evaluationPx > 0 ? Math.Min(evaluationPx, available) : available;
        var wantedSamples = (int)Math.Floor(requestedLength / actualStep + 1e-9) + 1;
        // 默认取尾部窗口；显式 evaluationStartPx 固定起点，便于对多个窗口做可比复测。
        var windowStart = end - Math.Min(end - start, wantedSamples);
        var evaluationStartTruncated = false;
        if (evaluationStartPx >= 0)
        {
            var candidate = start + (int)Math.Round((evaluationStartPx - u[start]) / Math.Max(actualStep, 1e-12));
            evaluationStartTruncated = candidate < start;
            windowStart = Math.Clamp(candidate, start, Math.Max(start, end - 3));
        }
        var windowEnd = Math.Min(end, windowStart + Math.Max(3, wantedSamples));
        var keep = windowEnd - windowStart;
        if (keep < 3)
            return ValueTask.FromResult(ToleranceGeometry.Missing(keep, "insufficient-evaluation-samples", nodeType: Type));

        var mean = ProfileMath.Gaussian(z, cutoff, actualStep, reflect, cancellationToken, out var edge);
        var kernelTruncated = edge < requestedRadius;
        var evaluated = u[windowEnd - 1] - u[windowStart];
        var window = new double[keep];
        for (var i = 0; i < keep; i++)
        {
            var sample = windowStart + i;
            window[i] = z[sample] - mean[sample];
        }
        var ra = window.Average(Math.Abs);
        var rq = Math.Sqrt(window.Average(v => v * v));
        var rp = window.Max();
        var rv = -window.Min();
        var rmax = rp + rv;
        var segments = 5;
        var per = Math.Max(1, window.Length / segments);
        var rzValues = new List<double>();
        for (var s = 0; s < segments; s++)
        {
            var from = s * per; var to = s == segments - 1 ? window.Length : Math.Min(window.Length, from + per);
            if (to - from < 2) break;
            var slice = window[from..to];
            rzValues.Add(slice.Max() + -slice.Min());
        }
        // 标准 Rz 是 5 个取样长度的峰谷均值；取样长度不足时只能给出整个评价窗口的极差，
        // 不能把两个不同定义的数都叫 rz 并直接拿标准限值判定。
        var rzWholeWindow = rmax;
        var rzValidForRating = rzValues.Count >= 3;
        var rz = rzValidForRating ? rzValues.Average() : 0;
        var crossings = 0;
        for (var i = 1; i < window.Length; i++) if (Math.Sign(window[i]) != Math.Sign(window[i - 1])) crossings++;
        var raOk = maxRa <= 0 || ra <= maxRa;
        var rzOk = maxRz <= 0 || rzValidForRating && rz <= maxRz;
        var within = raOk && rzOk;
        var gateEnabled = maxRa > 0 || maxRz > 0;
        var reason = !gateEnabled ? "tolerance-disabled" : raOk && rzOk ? "ok" : !raOk ? "ra-exceeded" : "rz-not-ratable-or-exceeded";
        // 横向采样率声明：每个截止波长只有少数几个采样点时，峰谷幅值会被系统性低估（混叠）。
        // 已强制 cutoff > 2*step（Nyquist 下限），但 2~5 点/波长仍属欠采样风险区。
        var samplesPerCutoff = cutoff / Math.Max(actualStep, 1e-12);
        var nyquistOk = samplesPerCutoff > 2;
        var undersampledRisk = nyquistOk && samplesPerCutoff < 5;
        // 输入直线度残差峰超过自身粗糙度峰谷值时，形状误差已主导读数，Ra/Rq/Rz 只能作趋势参考。
        var straightnessWarning = inputStraightnessPeak > Math.Max(rmax, 1e-9);
        var straightnessWarningReason = straightnessWarning ? "form-deviation-exceeds-roughness" : "none";
        var diagnostics = CoordinateValidation.Diagnostics(Type, ("found", true), ("sampleCount", window.Length),
            ("inputStraightnessPeakPx", inputStraightnessPeak),
            ("inputStraightnessRmsPx", inputStraightnessRms),
            ("inputStraightnessSlope", inputStraightnessSlope),
            ("inputStraightnessOk", inputStraightnessOk),
            ("maxInputStraightness", maxInputStraightness),
            ("straightnessWarning", straightnessWarning),
            ("straightnessWarningReason", straightnessWarningReason),
            ("cutoff", cutoff), ("evaluationLength", evaluated), ("ra", ra), ("rq", rq), ("rz", rz),
            ("rzWholeWindow", rzWholeWindow), ("rzValidForRating", rzValidForRating), ("rmax", rmax),
            ("samplingLengths", rzValues.Count), ("withinTolerance", within), ("gateEnabled", gateEnabled),
            ("raGateEnabled", maxRa > 0), ("rzGateEnabled", maxRz > 0),
            ("evaluationStartIndex", windowStart), ("evaluationEndIndex", windowEnd - 1),
            ("evaluationStartU", u[windowStart]), ("evaluationEndU", u[windowEnd - 1]),
            ("availableStartU", u[start]), ("evaluationStartTruncated", evaluationStartTruncated),
            ("actualSampleStep", actualStep), ("maxObservedInputGap", inputGap), ("endEffect", endEffect),
            ("kernelTruncated", kernelTruncated), ("unit", unit), ("measurementKind", calibrated ? "calibratedPhysical" : "pixelReadOnly"),
            ("calibrationScale", calibrationScale), ("calibrationSource", calibrated ? "parameter" : "pixel-default"),
            ("cutoffSource", cutoffSource), ("cutoffDerivationInput", cutoffDerivationInput),
            ("cutoffPhysical", calibrated ? cutoff * calibrationScale : null),
            ("evaluationLengthPhysical", calibrated ? evaluated * calibrationScale : null),
            ("samplesPerCutoff", samplesPerCutoff), ("nyquistOk", nyquistOk),
            ("nyquistDefinition", "cutoff must exceed 2 sample intervals; >=5 recommended for reliable amplitude"),
            ("undersampledRisk", undersampledRisk),
            ("amplitudeBiasRisk", undersampledRisk ? "Ra/Rz may be underestimated" : "none-declared"));
        var roughnessOutputs = new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true), ["sampleCount"] = VisionValue.Integer(window.Length),
                ["evaluationLength"] = VisionValue.Double(evaluated), ["cutoff"] = VisionValue.Double(cutoff),
                ["ra"] = VisionValue.Double(ra), ["rq"] = VisionValue.Double(rq), ["rz"] = VisionValue.Double(rz),
                ["rp"] = VisionValue.Double(rp), ["rv"] = VisionValue.Double(rv), ["rmax"] = VisionValue.Double(rmax),
                ["zeroCrossings"] = VisionValue.Integer(crossings), ["withinTolerance"] = VisionValue.Boolean(within),
                ["rzWholeWindow"] = VisionValue.Double(rzWholeWindow), ["rzValidForRating"] = VisionValue.Boolean(rzValidForRating),
                ["reason"] = VisionValue.String(reason),
                ["evaluationStartIndex"] = VisionValue.Integer(windowStart), ["evaluationEndIndex"] = VisionValue.Integer(windowEnd - 1),
                ["evaluationStartU"] = VisionValue.Double(u[windowStart]), ["evaluationEndU"] = VisionValue.Double(u[windowEnd - 1]),
                ["availableStartU"] = VisionValue.Double(u[start]),
                ["evaluationStartRequestedPx"] = VisionValue.Double(evaluationStartPx),
                ["evaluationStartTruncated"] = VisionValue.Boolean(evaluationStartTruncated),
                ["evaluationSpanRequested"] = VisionValue.Double(requestedLength),
                ["actualSampleStep"] = VisionValue.Double(actualStep), ["maxObservedInputGap"] = VisionValue.Double(inputGap),
                ["rzSamplingLengths"] = VisionValue.Integer(rzValues.Count), ["kernelTruncated"] = VisionValue.Boolean(kernelTruncated),
                ["gateEnabled"] = VisionValue.Boolean(gateEnabled), ["unit"] = VisionValue.String(unit),
                ["samplesPerCutoff"] = VisionValue.Double(samplesPerCutoff), ["nyquistOk"] = VisionValue.Boolean(nyquistOk),
                ["undersampledRisk"] = VisionValue.Boolean(undersampledRisk),
                ["measurementKind"] = VisionValue.String(calibrated ? "calibratedPhysical" : "pixelReadOnly"),
                ["calibrationScale"] = VisionValue.Double(calibrationScale), ["cutoffSource"] = VisionValue.String(cutoffSource),
                ["inputStraightnessPeakPx"] = VisionValue.Double(inputStraightnessPeak),
                ["inputStraightnessRmsPx"] = VisionValue.Double(inputStraightnessRms),
                ["inputStraightnessSlope"] = VisionValue.Double(inputStraightnessSlope),
                ["inputStraightnessOk"] = VisionValue.Boolean(inputStraightnessOk),
                ["maxInputStraightness"] = VisionValue.Double(maxInputStraightness),
                ["straightnessWarning"] = VisionValue.Boolean(straightnessWarning),
                ["straightnessWarningReason"] = VisionValue.String(straightnessWarningReason),
                ["diagnostics"] = VisionValue.String(diagnostics)
            };
        if (calibrated)
        {
            roughnessOutputs["raPhysical"] = VisionValue.Double(ra * calibrationScale);
            roughnessOutputs["rqPhysical"] = VisionValue.Double(rq * calibrationScale);
            roughnessOutputs["rzPhysical"] = VisionValue.Double(rz * calibrationScale);
            roughnessOutputs["rpPhysical"] = VisionValue.Double(rp * calibrationScale);
            roughnessOutputs["rvPhysical"] = VisionValue.Double(rv * calibrationScale);
            roughnessOutputs["rmaxPhysical"] = VisionValue.Double(rmax * calibrationScale);
            roughnessOutputs["cutoffPhysical"] = VisionValue.Double(cutoff * calibrationScale);
            roughnessOutputs["evaluationLengthPhysical"] = VisionValue.Double(evaluated * calibrationScale);
            roughnessOutputs["inputStraightnessPeakPhysical"] = VisionValue.Double(inputStraightnessPeak * calibrationScale);
            roughnessOutputs["inputStraightnessRmsPhysical"] = VisionValue.Double(inputStraightnessRms * calibrationScale);
        }
        return ValueTask.FromResult(new NodeExecutorResult(roughnessOutputs,
            new Dictionary<string, object?>
            {
                ["found"] = true, ["ra"] = ra, ["rq"] = rq, ["rz"] = rz, ["rp"] = rp, ["rv"] = rv, ["rmax"] = rmax,
                ["rzWholeWindow"] = rzWholeWindow, ["rzValidForRating"] = rzValidForRating,
                ["reason"] = reason, ["maxRa"] = maxRa, ["maxRz"] = maxRz,
                ["evaluationStartIndex"] = windowStart, ["evaluationEndIndex"] = windowEnd - 1,
                ["evaluationStartU"] = u[windowStart], ["evaluationEndU"] = u[windowEnd - 1],
                ["availableStartU"] = u[start], ["evaluationStartRequestedPx"] = evaluationStartPx,
                ["evaluationStartTruncated"] = evaluationStartTruncated, ["evaluationSpanRequested"] = requestedLength,
                ["cutoff"] = cutoff, ["evaluationLength"] = evaluated, ["sampleCount"] = window.Length,
                ["actualSampleStep"] = actualStep, ["maxObservedInputGap"] = inputGap, ["endEffect"] = endEffect,
                ["rzSamplingLengths"] = rzValues.Count, ["kernelTruncated"] = kernelTruncated,
                ["gateEnabled"] = gateEnabled, ["measurementKind"] = calibrated ? "calibratedPhysical" : "pixelReadOnly",
                ["zeroCrossings"] = crossings, ["withinTolerance"] = within, ["maxRa"] = maxRa,
                ["samplesPerCutoff"] = samplesPerCutoff, ["nyquistOk"] = nyquistOk,
                ["undersampledRisk"] = undersampledRisk,
                ["inputStraightnessPeakPx"] = inputStraightnessPeak,
                ["inputStraightnessRmsPx"] = inputStraightnessRms,
                ["inputStraightnessSlope"] = inputStraightnessSlope,
                ["inputStraightnessOk"] = inputStraightnessOk,
                ["maxInputStraightness"] = maxInputStraightness,
                ["straightnessWarning"] = straightnessWarning,
                ["straightnessWarningReason"] = straightnessWarningReason,
                ["unit"] = unit, ["calibrationScale"] = calibrationScale, ["cutoffSource"] = cutoffSource,
                ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            }));
    }
}
