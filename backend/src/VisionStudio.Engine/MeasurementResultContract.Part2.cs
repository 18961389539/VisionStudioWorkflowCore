using System.Text.Json;
using System.Text.Json.Nodes;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine;

public static partial class MeasurementResultContract
{

    private static MeasurementResultFields Resolve(string type, NodeDefinition node, NodeExecutorResult result)
    {
        var o = result.Outputs;
        var s = result.Summary;
        var key = type.ToLowerInvariant();
        var f = new Fields();

        switch (key)
        {
            case "measure.regionintensity":
                f.Value = Num(o, "mean");
                f.Unit = "gray-level";
                var meanNominal = node.GetDouble("meanNominal", 0);
                if (node.GetBool("enableMeanNominal", meanNominal > 0))
                {
                    var meanTolerance = node.GetDouble("tolerance", 0);
                    f.Nominal = meanNominal;
                    if (meanTolerance > 0) f.Tolerance = meanTolerance;
                    if (f.Value is { } mean) f.Deviation = mean - meanNominal;
                }
                f.SampleCount = Int(o, "pixelCount");
                break;

            case "measure.arcfit":
                f.Value = Num(o, "radius");
                f.Unit = "px";
                f.Uncertainty = Num(o, "radiusUncertainty");
                f.SampleCount = Int(o, "sampleCount");
                f.InlierCount = Int(o, "inlierCount");
                f.OutlierCount = Int(o, "rejectedPointCount");
                if (node.GetDouble("maxDeviation", 0) > 0)
                {
                    f.Nominal = 0;
                    f.Tolerance = node.GetDouble("maxDeviation", 0);
                    f.Deviation = Num(o, "deviation");
                }
                break;

            case "measure.bestfitalign":
                f.Unit = "px";
                f.Deviation = Num(o, "rmsError");
                f.SampleCount = Int(o, "pointCount");
                f.InlierCount = Int(o, "inlierCount");
                if (Int(o, "pointCount") is { } total && Int(o, "inlierCount") is { } kept)
                    f.OutlierCount = Math.Max(0, total - kept);
                break;

            case "measure.caliperarray":
                f.Value = Num(o, "value") ?? Num(o, "widthMean");
                f.Unit = Str(o, "unit") ?? "px";
                f.Uncertainty = Num(o, "uncertainty") ?? Num(o, "widthUncertainty");
                f.Repeatability = Num(o, "widthStd");
                f.SampleCount = Int(o, "validCount");
                if (Int(o, "caliperCount") is { } stations && Int(o, "validCount") is { } valid)
                {
                    f.InlierCount = valid;
                    f.OutlierCount = Math.Max(0, stations - valid);
                }
                if (Bool(o, "toleranceEnabled") == true)
                {
                    f.Nominal = Num(o, "nominal") ?? node.GetDouble("nominalWidth", 0);
                    f.Tolerance = EnvelopeTolerance(node.GetDouble("lowerTolerance", 0), node.GetDouble("upperTolerance", 0));
                    f.Deviation = Num(o, "widthDeviation");
                }
                break;

            case "measure.calipercircle":
                f.Value = Num(o, "value") ?? Num(o, "radius");
                f.Unit = Str(o, "unit") ?? "px";
                f.Uncertainty = Num(o, "uncertainty") ?? Num(o, "radiusUncertainty");
                f.SampleCount = Int(o, "sampleCount");
                if (Int(o, "sampleCount") is { } used && Int(o, "ignoredCount") is { } ignored)
                {
                    f.InlierCount = used;
                    f.OutlierCount = ignored;
                }
                break;

            case "measure.caliperline":
                f.Value = Num(o, "value") ?? Num(o, "lineSpan");
                f.Unit = Str(o, "unit") ?? "px";
                f.Uncertainty = Num(o, "uncertainty");
                f.SampleCount = Int(o, "sampleCount");
                if (Int(o, "sampleCount") is { } fitUsed && Int(o, "ignoredCount") is { } ignoredStations)
                {
                    f.InlierCount = fitUsed;
                    f.OutlierCount = ignoredStations;
                }
                break;

            case "measure.caliper":
                f.Unit = Str(o, "unit") ?? "px";
                f.SampleCount = Int(o, "sampleCount");
                f.Uncertainty = Num(o, "uncertainty") ?? Num(o, "positionUncertainty");
                if (Num(o, "value") is { } calibratedValue)
                    f.Value = calibratedValue;
                else if (TryGet(o, "point", out var pointValue) && pointValue.Value is VisionPoint2D edgePoint
                    && TryGet(o, "effectiveSearchLine", out var lineValue) && lineValue.Value is VisionLine2D searchLine)
                    f.Value = MeasurementMath.Hypot(edgePoint.X - searchLine.Start.X, edgePoint.Y - searchLine.Start.Y);
                else if (SummaryNum(s, "position") is { } position)
                    f.Value = position;
                break;

            case "measure.caliperwidth":
                f.Value = Num(o, "value") ?? Num(o, "width");
                f.Unit = Str(o, "unit") ?? "px";
                f.Uncertainty = Num(o, "uncertainty") ?? Num(o, "widthUncertainty");
                f.SampleCount = Int(o, "sampleCount");
                if (Bool(o, "toleranceEnabled") == true)
                {
                    f.Nominal = Num(o, "nominal") ?? node.GetDouble("nominalWidth", 0);
                    f.Tolerance = EnvelopeTolerance(node.GetDouble("lowerTolerance", 0), node.GetDouble("upperTolerance", 0));
                    f.Deviation = Num(o, "widthDeviation");
                }
                break;

            case "measure.concentricity":
                f.Value = Num(o, "measuredValue") ?? Num(o, "centerDistance");
                f.Unit = Str(o, "unit") ?? "px";
                f.Uncertainty = Num(o, "centerUncertaintyPx");
                if (Int(o, "sampleCountA") is { } samplesA && Int(o, "sampleCountB") is { } samplesB)
                    f.SampleCount = samplesA + samplesB;
                else
                    f.SampleCount = Int(o, "sampleCountA") ?? Int(o, "sampleCountB");
                if (Bool(o, "toleranceEnabled") == true && f.Value is { } distance)
                {
                    f.Nominal = 0;
                    f.Tolerance = Num(o, "toleranceLimit") ?? node.GetDouble("maxCenterDistance", 0);
                    f.Deviation = distance;
                }
                break;

            case "measure.circlespacing":
                f.Found = Bool(o, "gapValid") ?? true;
                f.Value = Num(o, "gap");
                f.Unit = "px";
                f.Uncertainty = Num(o, "gapUncertaintyPx");
                var maxGap = node.GetDouble("maxGap", 0);
                if (maxGap > 0 && f.Value is { } gap)
                {
                    f.Nominal = 0;
                    f.Tolerance = maxGap;
                    f.Deviation = gap;
                }
                break;

            case "measure.colordifference":
                f.Value = Num(o, "deltaE");
                f.Unit = "deltaE";
                f.SampleCount = Int(o, "histogramSampleCount");
                if (Bool(o, "thresholdEnabled") == true && f.Value is { } deltaE)
                {
                    f.Nominal = 0;
                    f.Tolerance = node.GetDouble("deltaEThreshold", 0);
                    f.Deviation = deltaE;
                }
                break;

            case "measure.curvature":
                f.Value = Num(o, "minRadius");
                f.Unit = "px";
                f.SampleCount = Int(o, "sampleCount");
                break;

            case "measure.contourdeviation":
                f.Value = Num(o, "deviation");
                f.Unit = "px";
                f.SampleCount = Int(o, "sampleCount");
                if (node.GetDouble("maxDeviation", 0) > 0 && f.Value is { } contourDeviation)
                {
                    f.Nominal = 0;
                    f.Tolerance = node.GetDouble("maxDeviation", 0);
                    f.Deviation = contourDeviation;
                }
                break;

            case "measure.contourdistance":
                f.Value = Num(o, "distance");
                f.Unit = "px";
                f.SampleCount = Int(o, "sampleCount");
                var distanceLimit = node.GetDouble("limit", 0);
                if (distanceLimit > 0 && f.Value is { } distanceValue)
                {
                    f.Nominal = 0;
                    f.Tolerance = distanceLimit;
                    f.Deviation = distanceValue;
                }
                break;

            case "measure.contourthickness":
                f.Value = Num(o, "meanThickness");
                f.Unit = Str(o, "unit") ?? "px";
                f.Uncertainty = Num(o, "thicknessUncertainty");
                f.Repeatability = Num(o, "stdThickness");
                f.SampleCount = Int(o, "sampleCount");
                f.OutlierCount = Int(o, "outlierCount");
                break;

            case "measure.fitellipse":
                f.Value = Num(o, "semiMajor");
                f.Unit = "px";
                f.Uncertainty = Num(o, "majorAxisStdDev");
                f.Confidence = Num(o, "confidence");
                f.SampleCount = Int(o, "supportPointCount") ?? Int(o, "count");
                f.InlierCount = Int(o, "inlierCount");
                f.OutlierCount = Int(o, "outlierCount");
                break;

            case "measure.fitcircle":
                f.Value = Num(o, "radius");
                f.Unit = "px";
                f.Uncertainty = Num(o, "radiusStdDev");
                f.Confidence = Num(o, "radiusConfidence");
                f.SampleCount = Int(o, "pointCount");
                f.InlierCount = Int(o, "inlierCount");
                f.OutlierCount = Int(o, "outlierCount");
                break;

            case "measure.fitline":
                f.Value = Num(o, "length");
                f.Unit = "px";
                f.Uncertainty = Num(o, "positionStdDev");
                f.Confidence = Num(o, "confidence");
                f.SampleCount = Int(o, "pointCount");
                f.InlierCount = Int(o, "inlierCount");
                f.OutlierCount = Int(o, "outlierCount");
                break;

            case "measure.fitgeometry":
                f.Value = Num(o, "radius") ?? Num(o, "semiMajor") ?? Num(o, "length");
                f.Unit = Str(o, "unit") ?? "px";
                f.Uncertainty = Num(o, "radiusUncertainty") ?? Num(o, "majorAxisStdDev") ?? Num(o, "positionStdDev");
                f.Confidence = Num(o, "confidence");
                f.SampleCount = Int(o, "pointCount");
                f.InlierCount = Int(o, "inlierCount");
                f.OutlierCount = Int(o, "outlierCount");
                break;

            case "measure.fitcirclefixedradius":
                f.Value = Num(o, "radius");
                f.Unit = "px";
                f.Uncertainty = Num(o, "radiusUncertainty") ?? Num(o, "centerUncertaintyPx");
                f.SampleCount = Int(o, "pointCount");
                break;

            case "measure.fitrectangle":
                if (TryGet(o, "rectangle", out var rectangleValue) && rectangleValue.Value is VisionRectangle2D fittedRectangle)
                    f.Value = fittedRectangle.Width;
                f.Unit = "px";
                f.SampleCount = Int(o, "evaluatedPointCount");
                if (Bool(o, "found") is { } rectangleFound && Bool(o, "usableForDimension") is { } usable)
                    f.Passed = rectangleFound && usable;
                break;

            case "measure.fuzzyedge":
                f.Value = Num(o, "x");
                f.Unit = "px";
                var expectedX = node.GetDouble("expectedX", -1);
                if (expectedX >= 0)
                {
                    f.Nominal = expectedX;
                    f.Tolerance = node.GetDouble("tolerance", 0);
                    if (f.Value is { } edgeX) f.Deviation = edgeX - expectedX;
                }
                break;

            case "measure.fuzzycaliper":
                f.Value = Num(o, "width");
                f.Unit = "px";
                var expectedWidth = node.GetDouble("expectedWidth", 0);
                if (expectedWidth > 0)
                {
                    f.Nominal = expectedWidth;
                    f.Tolerance = node.GetDouble("tolerance", 0);
                    if (f.Value is { } caliperWidth) f.Deviation = caliperWidth - expectedWidth;
                }
                break;

            case "measure.gear":
                f.Value = Num(o, "pitchDiameter");
                f.Unit = Str(o, "unit") ?? "px";
                break;

            case "measure.grayhistogram":
                f.Value = Num(o, "mean");
                f.Unit = "gray-level";
                f.SampleCount = Int(o, "pixelCount");
                break;

            case "measure.grayprojection":
                f.Unit = "gray-level";
                if (TryGet(o, "profile", out var profileValue) && profileValue.Value is IReadOnlyList<double> profile)
                    f.SampleCount = profile.Count;
                break;

            case "measure.linespacing":
                f.Value = Num(o, "distance");
                f.Unit = "px";
                f.Repeatability = Num(o, "stdDev");
                f.SampleCount = Int(o, "sampleCount") ?? Int(o, "validSampleCount");
                var lineNominal = node.GetDouble("nominalDistance", 0);
                if (lineNominal > 0)
                {
                    f.Nominal = lineNominal;
                    f.Tolerance = node.GetDouble("tolerance", 0);
                    f.Deviation = Num(o, "deviation");
                }
                break;

            case "measure.metrology":
                f.Unit = "px";
                break;

            case "measure.metrologymodel":
                f.Unit = "1";
                break;

            case "measure.metrologyresult":
                f.Unit = "px";
                f.Value = Num(o, "radius");
                if (Str(o, "qualityStatus") is { } qualityStatus)
                {
                    var normalizedStatus = qualityStatus.Trim().ToLowerInvariant();
                    f.Passed = Bool(o, "found") == true
                        && normalizedStatus is not ("unknown" or "residual-exceeded" or "fail" or "failed" or "add-failure" or "add-failed" or "addfailed");
                }
                break;

            case "measure.mzcircle":
                f.Unit = "px";
                var gateMetric = Str(o, "gateMetric") ?? "none";
                if (gateMetric == "zoneWidth")
                {
                    f.Value = Num(o, "zoneWidth");
                    f.Nominal = 0;
                    f.Tolerance = node.GetDouble("maxZoneWidth", 0);
                    f.Deviation = Num(o, "zoneWidth");
                }
                else
                {
                    f.Value = Num(o, "radius");
                    if (gateMetric == "radius")
                    {
                        var nominalRadius = node.GetDouble("nominalRadius", 0);
                        f.Nominal = nominalRadius;
                        f.Tolerance = node.GetDouble("radiusTolerance", 0);
                        if (f.Value is { } fittedRadius) f.Deviation = fittedRadius - nominalRadius;
                    }
                }
                f.SampleCount = Int(o, "sampleCount");
                break;

            case "measure.parallelism":
                f.Value = Num(o, "angleError");
                f.Unit = "deg";
                f.Found = true;
                if (Bool(o, "toleranceEnabled") == true && f.Value is { } angleError)
                {
                    f.Nominal = 0;
                    f.Tolerance = node.GetDouble("maxAngleErrorDeg", 0);
                    // 原有 deviation 端口表示像素端漂移（orientationDeviation），保留其语义；
                    // 角度偏差由 value/nominal/tolerance 表达。
                }
                break;

            case "measure.blobs":
                f.Value = Num(o, "area");
                f.Unit = "px^2";
                break;

            case "measure.pointlinedistance":
                f.Value = Num(o, "distance");
                f.Unit = Str(o, "resultUnit") ?? Str(o, "sourceUnit") ?? Str(s, "unit") ?? node.GetString("sourceUnit", "px");
                if (node.GetDouble("maxDistance", 0) > 0 && f.Value is { } pointDistance)
                {
                    f.Nominal = 0;
                    f.Tolerance = node.GetDouble("maxDistance", 0);
                    f.Deviation = pointDistance;
                }
                break;

            case "measure.profilefilter":
                f.Value = Num(o, "residualRms");
                f.Unit = Str(o, "unit") ?? "px";
                f.SampleCount = Int(o, "sampleCount");
                break;

            case "measure.roughness":
                f.Value = Num(o, "ra");
                f.Unit = Str(o, "unit") ?? "px";
                f.SampleCount = Int(o, "sampleCount");
                var maxRa = node.GetDouble("maxRa", 0);
                if (maxRa > 0 && f.Value is { } roughness)
                {
                    f.Nominal = 0;
                    f.Tolerance = maxRa;
                    f.Deviation = roughness;
                }
                break;

            case "measure.rotatedrect":
                if (TryGet(o, "rectangle", out var rotatedValue) && rotatedValue.Value is VisionRectangle2D rotatedRectangle)
                    f.Value = rotatedRectangle.Width;
                f.Unit = Str(o, "unit") ?? "px";
                f.Found = true;
                break;

            case "measure.roundness":
                f.Value = Num(o, "deviation");
                f.Unit = Str(o, "unit") ?? "px";
                f.SampleCount = Int(o, "sampleCount");
                if (Bool(o, "toleranceEnabled") == true && f.Value is { } roundnessDeviation)
                {
                    f.Nominal = 0;
                    f.Tolerance = node.GetDouble("maxDeviation", 0);
                    f.Deviation = roundnessDeviation;
                }
                break;

            case "measure.straightness":
                f.Value = Num(o, "deviation");
                f.Unit = "px";
                f.SampleCount = Int(o, "sampleCount");
                if (node.GetDouble("maxDeviation", 0) > 0 && f.Value is { } straightnessDeviation)
                {
                    f.Nominal = 0;
                    f.Tolerance = node.GetDouble("maxDeviation", 0);
                    f.Deviation = straightnessDeviation;
                }
                break;

            case "measure.textureentropy":
                f.Value = Num(o, "entropy");
                f.Unit = "bit";
                f.SampleCount = Int(o, "count");
                f.Found = true;
                break;

            case "measure.thread":
                f.Value = Num(o, "pitchDiameter");
                f.Unit = "px";
                f.Uncertainty = Num(o, "pitchDiameterErrorBoundPx");
                f.Confidence = Num(o, "polarityConfidence");
                f.SampleCount = Int(o, "sampleCount");
                break;

            case "measure.wallthickness":
                f.Unit = Str(o, "unit") ?? "px";
                f.Value = Num(o, "meanThickness");
                f.Uncertainty = Num(o, "thicknessUncertainty");
                f.Repeatability = Num(o, "stdThickness");
                f.SampleCount = Int(o, "sampleCount");
                f.OutlierCount = Int(o, "outlierCount");
                var wallNominal = node.GetDouble("nominalThickness", 0);
                if (wallNominal > 0 && f.Value is { } meanThickness)
                {
                    f.Nominal = wallNominal;
                    f.Tolerance = node.GetDouble("tolerance", 0);
                    f.Deviation = meanThickness - wallNominal;
                }
                break;

            case "tolerance.datum":
                f.Value = Num(o, "length");
                f.Unit = Str(o, "unit") ?? "px";
                f.Uncertainty = Num(o, "originUncertainty");
                f.SampleCount = Int(o, "qualitySampleCount");
                break;

            case "tolerance.drf":
                f.Value = Num(o, "orthogonalityErrorDeg");
                f.Unit = "deg";
                var drfLimit = node.GetDouble("maxOrthogonalityErrorDeg", 0);
                if (drfLimit > 0 && f.Value is { } orthogonality)
                {
                    f.Nominal = 0;
                    f.Tolerance = drfLimit;
                    f.Deviation = orthogonality;
                }
                if (Bool(o, "found") is { } drfFound && Bool(o, "datumValid") is { } datumValid)
                    f.Passed = drfFound && datumValid;
                break;

            case "tolerance.profile":
                f.Value = Num(o, "profile");
                f.Unit = Str(o, "unit") ?? "px";
                f.SampleCount = Int(o, "sampleCount");
                var profileTolerance = node.GetDouble("tolerance", 0);
                if (profileTolerance > 0)
                {
                    f.Tolerance = profileTolerance;
                    f.Deviation = f.Value;
                }
                break;

            case "tolerance.runout":
                f.Value = Num(o, "runout");
                f.Unit = Str(o, "unit") ?? "px";
                f.SampleCount = Int(o, "sampleCount");
                var runoutTolerance = node.GetDouble("tolerance", 0);
                if (runoutTolerance > 0 && f.Value is { } runout)
                {
                    f.Nominal = 0;
                    f.Tolerance = runoutTolerance;
                    f.Deviation = runout;
                }
                break;

            case "tolerance.stackup":
                f.Unit = Str(o, "unit") ?? "px";
                f.Value = Num(o, "nominal");
                f.Nominal = Num(o, "nominal");
                f.Tolerance = node.GetDouble("tolerance", 0);
                f.Deviation = Num(o, "evaluatedDeviation");
                if (Int(o, "monteCarloSampleCount") is { } monteCarloSamples && monteCarloSamples > 0)
                    f.SampleCount = monteCarloSamples;
                break;

            case "tolerance.position":
                f.Value = Num(o, "positionDeviation");
                f.Unit = Str(o, "unit") ?? "px";
                if (Bool(o, "gateEnabled") == true && f.Value is { } positionDeviation)
                {
                    f.Nominal = 0;
                    f.Tolerance = Num(o, "effectiveTolerance") ?? node.GetDouble("diameterTolerance", 0);
                    f.Deviation = positionDeviation;
                }
                break;

            case "jlvision.measure1d":
                f.Unit = "px";
                f.SampleCount = Int(o, "validCount");
                f.OutlierCount = Int(o, "invalidCount");
                if (Bool(o, "found") is { } measureFound && Bool(o, "measurementValid") is { } measurementValid)
                    f.Passed = measureFound && measurementValid;
                break;
        }

        // ---- 通用回退：只做不会误读语义的安全推断 ----
        var found = f.Found ?? Bool(o, Found) ?? true;
        var unit = f.Unit ?? Str(o, Unit) ?? Str(s, Unit) ?? node.GetString("unit", string.Empty);
        if (string.IsNullOrWhiteSpace(unit)) unit = DefaultUnit(key);
        f.SampleCount ??= Int(o, SampleCount);
        f.InlierCount ??= Int(o, InlierCount);
        f.OutlierCount ??= Int(o, OutlierCount);
        f.Confidence ??= Num(o, Confidence);
        f.Value ??= Num(o, Value);
        EnrichQualityEvidence(key, o, f);
        EnrichTrustEvidence(key, s, node, o, f);

        var passed = f.Passed ?? ResolvePassed(o, found);
        if (!found) passed = false;
        // 3.2：质量证据不足时即使尺寸在公差内也不得放行。质量判定先于 passed 定稿，
        // 任何非 Pass 质量等级都把 passed 拉回 false（Fail 表示超差，Uncertain/Invalid/Skipped 表示不可放行）。
        AssessQuality(key, o, s, f, found, passed);
        // 第 9 项：在质量等级之后推导统一可信度判定（OK/NG/Review/Error）、可信条件与人工复核需求。
        AssessTrust(o, f, found);
        if (f.QualityGrade is not null and not nameof(VisionStudio.Abstractions.AlgorithmOutcome.Pass)) passed = false;

        if (f.FitResidual is { } fitResidual && !double.IsFinite(fitResidual)) f.FitResidual = null;
        if (f.InlierRatio is { } inlierRatio && !double.IsFinite(inlierRatio)) f.InlierRatio = null;
        if (f.EdgeStrength is { } edgeStrength && !double.IsFinite(edgeStrength)) f.EdgeStrength = null;
        if (f.Coverage is { } coverageValue && !double.IsFinite(coverageValue)) f.Coverage = null;
        if (f.Nominal is { } nominal && !double.IsFinite(nominal)) f.Nominal = null;
        if (f.Tolerance is { } tolerance && (!double.IsFinite(tolerance) || tolerance < 0)) f.Tolerance = null;
        if (f.Deviation is { } deviation && !double.IsFinite(deviation)) f.Deviation = null;
        if (f.Uncertainty is { } uncertainty && !double.IsFinite(uncertainty)) f.Uncertainty = null;
        if (f.Repeatability is { } repeatability && !double.IsFinite(repeatability)) f.Repeatability = null;
        if (f.Confidence is { } confidenceValue && !double.IsFinite(confidenceValue)) f.Confidence = null;
        if (f.Value is { } valueNumber && !double.IsFinite(valueNumber)) f.Value = null;

        f.ConfidenceIntervalLower ??= Num(o, ConfidenceIntervalLower);
        f.ConfidenceIntervalUpper ??= Num(o, ConfidenceIntervalUpper);
        f.ConfidenceLevel ??= Num(o, ConfidenceLevel);
        if (f.ConfidenceIntervalLower is null && f.ConfidenceIntervalUpper is null
            && f.Value is { } val && f.Uncertainty is { } unc && unc > 0)
        {
            const double z95 = 1.959963984540054;
            f.ConfidenceIntervalLower = val - z95 * unc;
            f.ConfidenceIntervalUpper = val + z95 * unc;
            f.ConfidenceLevel ??= 0.95;
        }
        f.ReleaseBlocked ??= Bool(o, ReleaseBlocked)
            ?? (f.IsReliable == false || f.Decision is DecisionReview or DecisionError);
        f.ModelVersion ??= Str(o, ModelVersion) ?? Str(s, ModelVersion);
        f.TemplateVersion ??= Str(o, TemplateVersion) ?? Str(s, TemplateVersion);
        f.ThresholdVersion ??= Str(o, ThresholdVersion) ?? Str(s, ThresholdVersion);
        if (f.SampleCount is < 0) f.SampleCount = null;
        if (f.InlierCount is < 0) f.InlierCount = null;
        if (f.OutlierCount is < 0) f.OutlierCount = null;

        var backend = Str(s, AlgorithmBackend) ?? Str(o, AlgorithmBackend)
            ?? VisionAlgorithmRuntime.BackendFor(type)
            ?? NodeContractCatalog.ResolveBackend(type);
        if (string.IsNullOrWhiteSpace(backend)) backend = "managed";

        var diagnosticsJson = BuildDiagnosticsJson(type, o, s, f, found, passed, unit, backend);

        return new MeasurementResultFields(found, passed, f.Value, unit, f.Nominal, f.Tolerance, f.Deviation,
            f.Uncertainty, f.Repeatability, f.Confidence, f.SampleCount, f.InlierCount, f.OutlierCount, backend,
            diagnosticsJson, f.QualityGrade ?? nameof(VisionStudio.Abstractions.AlgorithmOutcome.Uncertain),
            f.ReasonCode ?? "none", f.ResidualRms, f.CoverageRatio, f.QualityScore, f.CalibrationStatus ?? "NotRequired",
            f.Decision ?? DecisionReview, f.IsReliable ?? false, f.ConditionsMet ?? false,
            f.RequiresManualReview ?? false, f.FailureReason ?? "qualityGateFailed",
            f.FitResidual, f.InlierRatio, f.EdgeStrength, f.Coverage, f.CalibrationId, f.CalibrationVersion,
            f.UncertaintyKind ?? UncertaintyNotAvailable,
            f.ConfidenceIntervalLower, f.ConfidenceIntervalUpper, f.ConfidenceLevel,
            f.ReleaseBlocked, f.ModelVersion, f.TemplateVersion, f.ThresholdVersion);
    }

    /// <summary>
    /// 3.2 质量证据映射：只搬运节点已经算出的残差/覆盖率/边缘评分，不重新解释算法结果。
    /// 没有证据的节点保持 null，由统一契约省略端口而不是伪造 0。
    /// </summary>
    private static void EnrichQualityEvidence(string key, IReadOnlyDictionary<string, VisionValue> o, Fields f)
    {
        static double? Ratio(double? value, double denominator)
            => value is { } v && denominator > 0 ? Math.Clamp(v / denominator, 0, 1) : null;

        switch (key)
        {
            case "measure.fitcircle":
            case "measure.fitcirclefixedradius":
                f.ResidualRms ??= Num(o, "rmsError");
                f.CoverageRatio ??= Ratio(Num(o, "angleCoverageDeg") ?? Num(o, "arcCoverageDeg"), 360);
                f.QualityScore ??= Num(o, "inlierRatio");
                break;
            case "measure.fitline":
            case "measure.bestfitalign":
                f.ResidualRms ??= Num(o, "rmsError");
                f.QualityScore ??= Num(o, "inlierRatio");
                break;
            case "measure.fitellipse":
                f.ResidualRms ??= Num(o, "rmsError");
                f.CoverageRatio ??= Ratio(Num(o, "coverageDeg"), 360);
                f.QualityScore ??= Num(o, "inlierRatio") ?? Num(o, "confidence");
                break;
            case "measure.fitgeometry":
                f.ResidualRms ??= Num(o, "residual") ?? Num(o, "rmsError");
                f.CoverageRatio ??= Ratio(Num(o, "angleCoverageDeg") ?? Num(o, "coverageDeg"), 360);
                f.QualityScore ??= Num(o, "inlierRatio") ?? Num(o, "confidence");
                break;
            case "measure.arcfit":
                f.ResidualRms ??= Num(o, "rmsError") ?? Num(o, "deviation");
                f.CoverageRatio ??= Ratio(Num(o, "angleCoverageDeg"), 360);
                f.QualityScore ??= Num(o, "inlierRatio");
                break;
            case "measure.caliperarray":
                f.CoverageRatio ??= Num(o, "continuousRatio") ?? Num(o, "coverageRatio");
                f.QualityScore ??= Num(o, "validRatio");
                break;
            case "measure.caliperwidth":
                f.QualityScore ??= Num(o, "measurementQuality");
                if (f.QualityScore is null && Num(o, "edge1Quality") is { } edge1 && Num(o, "edge2Quality") is { } edge2)
                    f.QualityScore = Math.Min(edge1, edge2);
                break;
            case "measure.caliper":
                f.QualityScore ??= Num(o, "edgeQuality") ?? Num(o, "qualityScore");
                f.ResidualRms ??= Num(o, "fitError");
                break;
            case "measure.calipercircle":
                f.QualityScore ??= Num(o, "edgeQuality") ?? Num(o, "qualityScore");
                f.ResidualRms ??= Num(o, "fitError") ?? Num(o, "robustRms");
                f.CoverageRatio ??= Ratio(Num(o, "coverageDeg"), 360);
                break;
            case "measure.caliperline":
                f.QualityScore ??= Num(o, "edgeQuality") ?? Num(o, "qualityScore");
                f.ResidualRms ??= Num(o, "fitError") ?? Num(o, "robustRms");
                f.CoverageRatio ??= Num(o, "axialCoverageRatio");
                break;
            case "tolerance.profile":
                f.ResidualRms ??= Num(o, "rmsDeviation");
                f.CoverageRatio ??= Num(o, "nominalExtentCoveredRatio");
                break;
            case "measure.profilefilter":
                f.ResidualRms ??= Num(o, "residualRms");
                break;
            case "measure.roundness":
            case "measure.straightness":
            case "measure.contourdeviation":
                f.ResidualRms ??= Num(o, "rmsError") ?? Num(o, "deviation");
                break;
            case "measure.wallthickness":
            case "measure.contourthickness":
                f.ResidualRms ??= Num(o, "rmsError");
                break;
            case "measure.metrologyresult":
                f.ReasonCode ??= NormalizeReasonCode(Str(o, "qualityStatus"));
                break;
        }
    }

    /// <summary>
    /// 第 9 项：可信度证据映射。只搬运节点已输出的证据：
    /// fitResidual/coverage 与 residualRms/coverageRatio 同值；inlierRatio 优先用节点显式输出，其次由 inlierCount/(inlierCount+outlierCount) 推导；
    /// edgeStrength 取 edgeQuality / min(edge1Quality,edge2Quality) / 模糊边缘 score；calibrationId·Version 取输出、摘要或节点参数；
    /// uncertaintyKind 严格区分「节点估计（AlgorithmEstimate）」与「显式验证（Validated）」，绝不把拟合残差当不确定度。
    /// </summary>
    private static void EnrichTrustEvidence(
        string key,
        IReadOnlyDictionary<string, object?> summary,
        NodeDefinition node,
        IReadOnlyDictionary<string, VisionValue> o,
        Fields f)
    {
        f.FitResidual ??= Num(o, FitResidual) ?? f.ResidualRms;
        f.Coverage ??= Num(o, Coverage) ?? f.CoverageRatio;
        f.EdgeStrength ??= ResolveEdgeStrength(key, o);

        f.InlierRatio ??= Num(o, InlierRatio);
        if (f.InlierRatio is null && f.InlierCount is { } inliers && f.OutlierCount is { } outliers
            && inliers >= 0 && outliers >= 0 && inliers + outliers > 0)
        {
            f.InlierRatio = Math.Clamp(inliers / (double)(inliers + outliers), 0, 1);
        }
        if (f.InlierRatio is { } ratio && (!double.IsFinite(ratio) || ratio < 0)) f.InlierRatio = null;

        f.CalibrationId ??= Str(o, CalibrationId) ?? Str(o, "calibrationAsset") ?? Str(o, "calibrationAssetId")
            ?? Str(summary, CalibrationId) ?? Str(summary, "calibrationAsset")
            ?? ParamText(node, CalibrationId, "calibrationAsset");
        f.CalibrationVersion ??= Str(o, CalibrationVersion) ?? Str(summary, CalibrationVersion)
            ?? ParamText(node, CalibrationVersion);

        f.UncertaintySource ??= ResolveUncertaintySource(o);
        var explicitValidated = Bool(o, "uncertaintyValidated") == true
            || string.Equals(Str(o, UncertaintyKind), UncertaintyValidated, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Str(summary, UncertaintyKind), UncertaintyValidated, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Str(o, UncertaintyKind), "msaValidated", StringComparison.OrdinalIgnoreCase);
        // 没有不确定度数值时一律 NotAvailable；只有节点显式声明 validated 才标 Validated，其余节点统计/误差传播值均为 AlgorithmEstimate。
        f.UncertaintyKind = f.Uncertainty is null
            ? UncertaintyNotAvailable
            : explicitValidated ? UncertaintyValidated : UncertaintyAlgorithmEstimate;
    }

    private static double? ResolveEdgeStrength(string key, IReadOnlyDictionary<string, VisionValue> o)
    {
        if (Num(o, EdgeStrength) is { } explicitStrength) return explicitStrength;
        if (Num(o, "edgeQuality") is { } edgeQuality) return edgeQuality;
        if (Num(o, "edge1Quality") is { } edge1 && Num(o, "edge2Quality") is { } edge2) return Math.Min(edge1, edge2);
        if (key is "measure.fuzzyedge" or "measure.fuzzycaliper" && Num(o, "score") is { } fuzzyScore) return fuzzyScore;
        return null;
    }

    private static string? ResolveUncertaintySource(IReadOnlyDictionary<string, VisionValue> o)
    {
        foreach (var name in new[]
                 {
                     "radiusUncertainty", "widthUncertainty", "positionUncertainty", "gapUncertaintyPx",
                     "centerUncertaintyPx", "thicknessUncertainty", "radiusStdDev", "majorAxisStdDev",
                     "positionStdDev", "pitchDiameterErrorBoundPx", "originUncertainty", "uncertainty"
                 })
        {
            if (Num(o, name) is not null) return name;
        }
        return null;
    }

    private static string? ParamText(NodeDefinition node, params string[] names)
    {
        foreach (var name in names)
        {
            var value = node.GetString(name, string.Empty).Trim();
            if (value.Length > 0) return value;
        }
        return null;
    }
}
