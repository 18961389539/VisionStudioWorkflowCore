using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using System.Text.Json;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class RegionIntensityNode : IVisionNodeExecutor, IVisionNodeDefinitionValidator
{
    public string Type => "measure.regionIntensity";

    void IVisionNodeDefinitionValidator.ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
        => _ = ReadSettings(node);


    private sealed record Settings(double Nominal, double Tolerance, double MinimumMean, double MaximumMean,
        double MinimumArea, double MaximumStd, double MaximumCv, string EmptyPolicy, string DiagnosticsLevel, bool NominalEnabled);

    private static Settings ReadSettings(NodeDefinition node)
    {
        double Number(string name, double maximum)
        {
            var value = node.Parameters?.ContainsKey(name) == true ? node.GetDouble(name, double.NaN) : 0;
            if (!double.IsFinite(value) || value < 0 || value > maximum)
                throw new InvalidOperationException($"measure.regionIntensity {name} must be finite and in 0..{maximum} (0 disables the gate).");
            return value;
        }
        var nominal = Number("meanNominal", 65535);
        var nominalEnabled = node.GetBool("enableMeanNominal", nominal > 0);
        var tolerance = Number("tolerance", 65535);
        var minimumMean = Number("minMean", 65535);
        var maximumMean = Number("maxMean", 65535);
        var minimumArea = Number("minArea", 1e9);
        var maximumStd = Number("maxStd", 65535);
        var maximumCv = Number("maxCv", 100);
        if (minimumMean > 0 && maximumMean > 0 && minimumMean > maximumMean)
            throw new InvalidOperationException("measure.regionIntensity minMean must not exceed maxMean when both limits are enabled.");
        if (nominalEnabled && tolerance <= 0)
            throw new InvalidOperationException("measure.regionIntensity tolerance must be > 0 when meanNominal is set.");
        if (nominalEnabled && (minimumMean > 0 && nominal + tolerance < minimumMean
            || maximumMean > 0 && nominal - tolerance > maximumMean))
            throw new InvalidOperationException("measure.regionIntensity nominal tolerance and mean limits must have an overlapping acceptance range.");
        // The explicit policy wins over the historical duplicate checkbox.
        var legacyPolicy = node.GetBool("requireNonEmpty", false) ? "fail" : "zeros";
        var emptyPolicy = ResultFileWriter.Choice(node, "emptyPolicy", legacyPolicy, "zeros", "fail");
        return new(nominal, tolerance, minimumMean, maximumMean, minimumArea, maximumStd, maximumCv,
            emptyPolicy, NodeCompletionGuards.DiagnosticsLevel(node), nominalEnabled);
    }

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(node);
        cancellationToken.ThrowIfCancellationRequested();
        return ExecuteCoreAsync(context, node, cancellationToken);
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private ValueTask<NodeExecutorResult> ExecuteCoreAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var settings = ReadSettings(node);
        var (source, scoped) = RegionNodeHelpers.Source(context);
        if (source.Mat.Empty()) throw new InvalidOperationException("measure.regionIntensity requires a non-empty image.");
        var mat = source.Mat;
        var channels = mat.Channels();
        if (channels == 1 && mat.Depth() is not (MatType.CV_8U or MatType.CV_16U or MatType.CV_16S or MatType.CV_32F or MatType.CV_32S))
            throw new InvalidOperationException($"measure.regionIntensity.unsupportedPixelType: single-channel depth {mat.Depth()} is unsupported; supported depths are 8U, 16U, 16S, 32F and 32S. No implicit conversion is performed.");
        if (channels is 3 or 4 && mat.Depth() != MatType.CV_8U)
            throw new InvalidOperationException($"measure.regionIntensity.unsupportedPixelType: color depth {mat.Depth()} is unsupported; only 8U BGR/BGRA is converted to gray.");
        if (channels is < 1 or > 4 || channels == 2)
            throw new InvalidOperationException($"measure.regionIntensity.unsupportedLayout: {channels} channels are unsupported.");
        if (mat.Depth() == MatType.CV_32F && !AdvancedImageValidation.FiniteFloatImage(mat))
            throw new InvalidOperationException("measure.regionIntensity requires finite real image pixels.");
        var sourceRegion = context.Require<VisionRegion>("region");
        if (sourceRegion.CoordinateSystem != VisionRegion.ImagePixelCenterContract || sourceRegion.SchemaVersion != 1)
            throw new InvalidOperationException($"measure.regionIntensity.sourceCoordinateContract: region must use '{VisionRegion.ImagePixelCenterContract}' schemaVersion=1; actual='{sourceRegion.CoordinateSystem}' schemaVersion={sourceRegion.SchemaVersion}.");
        if (scoped is not null && (scoped.CoordinateSystem != VisionRegion.ImagePixelCenterContract || scoped.SchemaVersion != 1))
            throw new InvalidOperationException($"measure.regionIntensity.sourceCoordinateContract: domainImage.Domain must use '{VisionRegion.ImagePixelCenterContract}' schemaVersion=1; actual='{scoped.CoordinateSystem}' schemaVersion={scoped.SchemaVersion}.");
        if (string.IsNullOrWhiteSpace(source.CoordinateFrame))
            throw new InvalidOperationException("measure.regionIntensity.sourceCoordinateContract: the source image coordinate frame is required.");
        var sourcePixelType = mat.Depth() switch
        {
            MatType.CV_8U => "byte", MatType.CV_16U => "uint2", MatType.CV_16S => "int2",
            MatType.CV_32F => "real", MatType.CV_32S => "int4", _ => "unsupported"
        };
        var grayConversion = channels == 1 ? "none" : "Rgb1ToGray(byte BGR/BGRA)";
        using var image = DefectNodeHelpers.Gray(source, true);
        using var domain = DefectNodeHelpers.Domain(image, source.Width, source.Height, scoped, context);
        var region = JLVisionRegions.FromNative(domain, source.Width, source.Height, cancellationToken);
        var pixelCount = checked((long)JLVisionRegions.PixelArea(region));
        var found = pixelCount > 0;
        if (!found && settings.EmptyPolicy == "fail")
            throw new InvalidOperationException("measure.regionIntensity effective region is empty and emptyPolicy=fail.");

        var stats = found ? DefectNodeHelpers.Statistics(image, domain) : (Mean: 0d, Deviation: 0d, Min: 0d, Max: 0d);
        // CV is undefined for a zero-mean signal with nonzero variation; never label that signal as CV=0.
        double? cv = !found || stats.Mean == 0 && stats.Deviation == 0 ? 0
            : stats.Mean == 0 ? null : stats.Deviation / Math.Abs(stats.Mean);
        if (cv is { } coefficient && !double.IsFinite(coefficient)) cv = null;

        // 分位数、饱和比、均匀性、基准对比、SNR（2026-12-18）。
        var percentileList = new double[] { 0.01, 0.05, 0.5, 0.95, 0.99 };
        double p1 = 0, p5 = 0, p50 = 0, p95 = 0, p99 = 0;
        long saturatedCount = 0, validPixelCount = pixelCount;
        double uniformity = 0, snr = 0, contrast = 0, grayDifference = 0;
        if (found)
        {
            using var domainImage = image.ReduceDomain(domain);
            using var matGray = JLVisionImages.ToMat(domainImage);
            // 采样最多 1M 像素估分位数，避免大图排序开销。
            matGray.GetArray(out float[] samples);
            var step = Math.Max(1, samples.Length / 1_000_000);
            var values = new List<double>(Math.Min(samples.Length, 1_000_000));
            var fullScale = mat.Depth() == MatType.CV_8U ? 255.0 : mat.Depth() == MatType.CV_16U ? 65535.0 : stats.Max > 0 ? stats.Max : 1.0;
            for (int i = 0; i < samples.Length; i += step)
            {
                if (!float.IsFinite(samples[i])) continue;
                values.Add(samples[i]);
                if (samples[i] >= fullScale * 0.99) saturatedCount++;
            }
            values.Sort();
            if (values.Count > 0)
            {
                p1 = Percentile(values, 0.01); p5 = Percentile(values, 0.05); p50 = Percentile(values, 0.5);
                p95 = Percentile(values, 0.95); p99 = Percentile(values, 0.99);
            }
            validPixelCount = values.Count > 0 ? (long)(pixelCount * (double)values.Count / Math.Max(1, samples.Length / step)) : pixelCount;
            // 局部亮度均匀性：1 - std/range，越接近 1 越均匀。
            var range = stats.Max - stats.Min;
            uniformity = range > 1e-9 ? Math.Clamp(1 - stats.Deviation / range, 0, 1) : 1;
            // 对比度与 SNR
            contrast = range > 1e-9 ? stats.Deviation / range : 0;
            snr = stats.Deviation > 1e-9 ? stats.Mean / stats.Deviation : 0;
        }
        var saturationRatio = pixelCount > 0 ? (double)saturatedCount / Math.Max(1, validPixelCount) : 0;
        // 良品基准比较
        var baselineMean = node.GetDouble("baselineMean", 0);
        var baselineStd = node.GetDouble("baselineStd", 0);
        if (baselineMean > 0 && found) grayDifference = stats.Mean - baselineMean;
        if (baselineStd > 0 && found) snr = baselineStd > 1e-9 ? Math.Abs(stats.Mean - baselineMean) / baselineStd : 0;

        // 空/小区域置信度警告
        var confidenceWarnings = new List<string>();
        if (!found) confidenceWarnings.Add("empty-region:stats-invalid");
        else if (pixelCount < 30) confidenceWarnings.Add($"small-region:pixelCount={pixelCount}<30;stats-unreliable");
        else if (pixelCount < 100) confidenceWarnings.Add($"small-region:pixelCount={pixelCount}<100;use-with-caution");
        if (saturationRatio > 0.05) confidenceWarnings.Add($"high-saturation:{saturationRatio:P1}");

        var failedGates = new List<string>();
        var gateReasons = new List<object>();
        if (!found) { failedGates.Add("emptyRegion"); gateReasons.Add(new { gate = "emptyRegion", reason = "no-pixels-after-domain-intersection" }); }
        else
        {
            if (settings.NominalEnabled && Math.Abs(stats.Mean - settings.Nominal) > settings.Tolerance)
            {
                failedGates.Add("meanNominal");
                gateReasons.Add(new { gate = "meanNominal", reason = "absolute-mean-error-exceeds-tolerance", actual = stats.Mean, nominal = settings.Nominal, limit = settings.Tolerance });
            }
            if (settings.MinimumMean > 0 && stats.Mean < settings.MinimumMean)
            {
                failedGates.Add("minMean");
                gateReasons.Add(new { gate = "minMean", reason = "mean-below-minimum", actual = stats.Mean, limit = settings.MinimumMean });
            }
            if (settings.MaximumMean > 0 && stats.Mean > settings.MaximumMean)
            {
                failedGates.Add("maxMean");
                gateReasons.Add(new { gate = "maxMean", reason = "mean-above-maximum", actual = stats.Mean, limit = settings.MaximumMean });
            }
            if (settings.MaximumStd > 0 && stats.Deviation > settings.MaximumStd)
            {
                failedGates.Add("maxStd");
                gateReasons.Add(new { gate = "maxStd", reason = "stddev-above-maximum", actual = stats.Deviation, limit = settings.MaximumStd });
            }
            if (settings.MaximumCv > 0 && (cv is null || cv > settings.MaximumCv))
            {
                failedGates.Add("maxCv");
                gateReasons.Add(new { gate = "maxCv", reason = cv is null ? "cv-undefined-zero-mean-nonzero-variance" : "cv-above-maximum", actual = (double?)cv, limit = settings.MaximumCv });
            }
        }
        if (settings.MinimumArea > 0 && pixelCount < settings.MinimumArea)
        {
            failedGates.Add("minArea");
            gateReasons.Add(new { gate = "minArea", reason = "pixel-count-below-minimum", actual = pixelCount, limit = settings.MinimumArea });
        }
        var within = failedGates.Count == 0;
        var cvDefined = found && cv is not null;
        var diagnostics = NodeCompletionGuards.BuildDiagnostics(Type, settings.DiagnosticsLevel, found && !cvDefined ? 1 : 0, 1,
            ("found", found), ("statsValid", found), ("empty", !found), ("withinTolerance", within), ("failedGates", failedGates), ("gateReasons", gateReasons), ("pixelCount", pixelCount),
            ("sourcePixelType", sourcePixelType), ("sourceDepth", mat.Depth()), ("sourceChannels", channels),
            ("grayConversion", grayConversion), ("intensityScale", 1d), ("implicitIntensityScaling", false),
            ("sourceCoordinateFrame", source.CoordinateFrame), ("regionCoordinateSystem", sourceRegion.CoordinateSystem),
            ("coordinateContract", VisionRegion.ImagePixelCenterContract), ("regionSchemaVersion", sourceRegion.SchemaVersion),
            ("domainCoordinateSystem", scoped?.CoordinateSystem), ("domainSchemaVersion", scoped?.SchemaVersion),
            ("samplingDomain", "region-intersect-image-domain"), ("emptyPolicy", settings.EmptyPolicy),
            ("mean", stats.Mean), ("stdDev", stats.Deviation), ("min", stats.Min), ("max", stats.Max),
            ("range", stats.Max - stats.Min), ("cv", cv), ("cvDefined", cvDefined),
            ("meanNominal", settings.Nominal), ("enableMeanNominal", settings.NominalEnabled), ("tolerance", settings.Tolerance), ("minMean", settings.MinimumMean),
            ("maxMean", settings.MaximumMean), ("minArea", settings.MinimumArea), ("maxStd", settings.MaximumStd), ("maxCv", settings.MaximumCv),
            ("width", source.Width), ("height", source.Height));
        cancellationToken.ThrowIfCancellationRequested();
        var result = RegionNodeHelpers.Result(region, cancellationToken);
        try
        {
            var values = new Dictionary<string, double>
            {
                ["mean"] = stats.Mean, ["stdDev"] = stats.Deviation, ["min"] = stats.Min, ["max"] = stats.Max,
                ["range"] = stats.Max - stats.Min,
                ["p1"] = p1, ["p5"] = p5, ["p50"] = p50, ["p95"] = p95, ["p99"] = p99,
                ["saturationRatio"] = saturationRatio,
                ["uniformity"] = uniformity, ["contrast"] = contrast, ["snr"] = snr,
                ["grayDifference"] = grayDifference
            };
            if (cv is { } cvValue) values["cv"] = cvValue;
            var outputs = new Dictionary<string, VisionValue>(result.Outputs)
            {
                ["pixelCount"] = VisionValue.Integer(pixelCount),
                ["validPixelCount"] = VisionValue.Integer(validPixelCount),
                ["withinTolerance"] = VisionValue.Boolean(within),
                ["statsValid"] = VisionValue.Boolean(found), ["empty"] = VisionValue.Boolean(!found),
                ["cvDefined"] = VisionValue.Boolean(cvDefined),
                ["saturationRatio"] = VisionValue.Double(saturationRatio),
                ["uniformity"] = VisionValue.Double(uniformity),
                ["contrast"] = VisionValue.Double(contrast),
                ["snr"] = VisionValue.Double(snr),
                ["grayDifference"] = VisionValue.Double(grayDifference),
                ["confidenceWarnings"] = VisionValue.String(JsonSerializer.Serialize(confidenceWarnings)),
                ["warningCount"] = VisionValue.Integer(found && !cvDefined ? 1 + confidenceWarnings.Count : confidenceWarnings.Count),
                ["diagnostics"] = VisionValue.String(diagnostics)
            };
            var summary = new Dictionary<string, object?>(result.Summary)
            {
                ["pixelCount"] = pixelCount, ["validPixelCount"] = validPixelCount,
                ["withinTolerance"] = within, ["cvDefined"] = cvDefined,
                ["statsValid"] = found, ["empty"] = !found, ["enableMeanNominal"] = settings.NominalEnabled,
                ["meanNominal"] = settings.Nominal, ["failedGates"] = failedGates, ["gateReasons"] = gateReasons, ["diagnostics"] = diagnostics,
                ["saturationRatio"] = saturationRatio, ["uniformity"] = uniformity,
                ["contrast"] = contrast, ["snr"] = snr, ["grayDifference"] = grayDifference,
                ["confidenceWarnings"] = confidenceWarnings,
                ["samplingDomain"] = "region-intersect-image-domain", ["warningCount"] = confidenceWarnings.Count,
                ["sourcePixelType"] = sourcePixelType, ["sourceChannels"] = channels, ["grayConversion"] = grayConversion,
                ["intensityScale"] = 1d, ["implicitIntensityScaling"] = false,
                ["sourceCoordinateFrame"] = source.CoordinateFrame, ["regionCoordinateSystem"] = sourceRegion.CoordinateSystem,
                ["coordinateContract"] = VisionRegion.ImagePixelCenterContract,
                ["regionSchemaVersion"] = sourceRegion.SchemaVersion,
                ["domainCoordinateSystem"] = scoped?.CoordinateSystem, ["domainSchemaVersion"] = scoped?.SchemaVersion
            };
            foreach (var (key, value) in values) { outputs[key] = VisionValue.Double(value); summary[key] = value; }
            return ValueTask.FromResult(result with { Outputs = outputs, Summary = summary });
        }
        catch { result.Outputs["image"].Require<VisionImage>("image").Dispose(); throw; }
    }

    private static double Percentile(List<double> sorted, double q)
    {
        if (sorted.Count == 0) return 0;
        var idx = q * (sorted.Count - 1);
        var lo = (int)Math.Floor(idx); var hi = (int)Math.Ceiling(idx);
        if (lo < 0) lo = 0;
        if (hi >= sorted.Count) hi = sorted.Count - 1;
        return lo == hi ? sorted[lo] : sorted[lo] + (idx - lo) * (sorted[hi] - sorted[lo]);
    }
}
