using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Benchmark.Cli;

/// <summary>节点基准用例矩阵：6 分辨率 × 3 像素格式 × 核心节点，加上大尺寸 ROI、多 ROI 与多工站并发场景。</summary>
internal static class NodeBenchmarkCases
{
    public static NodeBenchmarkHardware Hardware()
    {
        var memory = 0L;
        try { memory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes; } catch (InvalidOperationException) { /* GC 内存信息不可用时保留 0，基准报告允许缺省。 */ }
        return new NodeBenchmarkHardware(
            Environment.MachineName,
            Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "unknown",
            Environment.ProcessorCount,
            memory,
            RuntimeInformation.OSDescription,
            RuntimeInformation.FrameworkDescription);
    }

    public static IReadOnlyList<NodeBenchCase> Build(string profile, string? only)
    {
        var cases = new List<NodeBenchCase>();
        var quick = string.Equals(profile, "quick", StringComparison.OrdinalIgnoreCase);
        var resolutions = quick
            ? NodeBenchmarkImages.Resolutions.Where(item => item.Name is "640x480" or "1920x1080").ToArray()
            : NodeBenchmarkImages.Resolutions.ToArray();
        var formats = quick
            ? new[] { "gray8", "bgr8" }
            : NodeBenchmarkImages.Formats.ToArray();

        foreach (var (resolutionName, width, height) in resolutions)
        foreach (var format in formats)
        {
            cases.Add(Case("image.blur.gaussian", "preprocess", resolutionName, width, height, format, "full", "image.blur.gaussian",
                new GaussianBlurNode(), new { kernelSize = 5 }, VerifyImageSize(width, height)));
            cases.Add(Case("image.threshold", "preprocess", resolutionName, width, height, format, "full", "image.threshold",
                new ThresholdNode(), new { threshold = 96, maxValue = 255, invert = false }, VerifyImageSize(width, height)));
            cases.Add(Case("measure.caliperWidth", "measurement", resolutionName, width, height, format, "full", "measure.caliperWidth",
                new CaliperWidthNode(), CaliperWidthParameters(width, height), VerifyCaliperFound));
        }

        // 大尺寸 ROI / 多 ROI：用 measure.regionIntensity 的单矩形与 4×4 多矩形区域统计。
        if (quick)
        {
            foreach (var format in new[] { "gray8", "bgr8" })
            {
                cases.Add(RoiCase("1920x1080", 1920, 1080, format, "largeRoi"));
                cases.Add(RoiCase("1920x1080", 1920, 1080, format, "multiRoi"));
            }
        }
        else
        {
            foreach (var format in NodeBenchmarkImages.Formats)
            {
                cases.Add(RoiCase("4096x3000", 4096, 3000, format, "largeRoi"));
                cases.Add(RoiCase("4096x3000", 4096, 3000, format, "multiRoi"));
            }
        }

        // 多工站并发：每工位独立图像副本，默认 4 工位（不超过逻辑核数）。
        var stations = Math.Clamp(Environment.ProcessorCount, 1, 4);
        var concurrencyResolution = quick ? ("640x480", 640, 480) : ("1920x1080", 1920, 1080);
        cases.Add(Case("image.blur.gaussian", "concurrency", concurrencyResolution.Item1, concurrencyResolution.Item2, concurrencyResolution.Item3,
            "gray8", $"concurrent{stations}", "image.blur.gaussian", new GaussianBlurNode(), new { kernelSize = 5 },
            VerifyImageSize(concurrencyResolution.Item2, concurrencyResolution.Item3), stations));
        cases.Add(Case("image.threshold", "concurrency", concurrencyResolution.Item1, concurrencyResolution.Item2, concurrencyResolution.Item3,
            "gray8", $"concurrent{stations}", "image.threshold", new ThresholdNode(), new { threshold = 96, maxValue = 255, invert = false },
            VerifyImageSize(concurrencyResolution.Item2, concurrencyResolution.Item3), stations));
        cases.Add(Case("measure.caliperWidth", "concurrency", concurrencyResolution.Item1, concurrencyResolution.Item2, concurrencyResolution.Item3,
            "gray8", $"concurrent{stations}", "measure.caliperWidth", new CaliperWidthNode(),
            CaliperWidthParameters(concurrencyResolution.Item2, concurrencyResolution.Item3), VerifyCaliperFound, stations));

        if (!string.IsNullOrWhiteSpace(only))
        {
            var tokens = only.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            cases = cases.Where(item => tokens.Any(token => item.Id.Contains(token, StringComparison.OrdinalIgnoreCase))).ToList();
        }
        return cases;
    }

    private static NodeBenchCase RoiCase(string resolution, int width, int height, string format, string scenario)
    {
        var region = NodeBenchmarkImages.CreateRegion(width, height, multiRoi: scenario == "multiRoi");
        return Case("measure.regionIntensity", "roi", resolution, width, height, format, scenario, "measure.regionIntensity",
            new RegionIntensityNode(), new { emptyPolicy = "zeros" }, VerifyRegionMean, concurrency: 1, region: region);
    }

    private static NodeBenchCase Case(
        string nodeKey, string category, string resolution, int width, int height, string format, string scenario,
        string nodeType, IVisionNodeExecutor executor, object parameters, Action<NodeExecutorResult> verify,
        int concurrency = 1, VisionRegion? region = null)
    {
        var json = JsonSerializer.Serialize(parameters);
        var node = new NodeDefinition("bench", nodeType, null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)
                ?? throw new InvalidOperationException($"Node benchmark parameters for '{nodeType}' did not parse."));
        var id = $"{nodeKey}.{resolution}.{format}.{scenario}";
        return new NodeBenchCase(id, nodeType, category, resolution, format, scenario, width, height,
            Math.Max(1, concurrency), executor, node, region, verify);
    }

    private static object CaliperWidthParameters(int width, int height) => new
    {
        startX = width * 0.2,
        startY = height * 0.5,
        endX = width * 0.8,
        endY = height * 0.5,
        sampleWidth = 5,
        edgeThreshold = 20,
        polarity = "any",
        direction = "closestwidth",
        nominalWidth = width * 0.16,
        lowerTolerance = 0,
        upperTolerance = 0
    };

    private static Action<NodeExecutorResult> VerifyImageSize(int width, int height) => result =>
    {
        var image = result.Outputs.TryGetValue("image", out var value)
            ? value.Value as VisionImage
            : throw new InvalidOperationException("Node benchmark case produced no image output.");
        if (image is null)
            throw new InvalidOperationException("Node benchmark case image output is not a VisionImage.");
        if (image.Width != width || image.Height != height)
            throw new InvalidOperationException($"Output image is {image.Width}x{image.Height}, expected {width}x{height}.");
    };

    private static void VerifyCaliperFound(NodeExecutorResult result)
    {
        if (!result.Outputs.TryGetValue("found", out var foundValue) || foundValue.Value is not true)
            throw new InvalidOperationException("measure.caliperWidth benchmark fixture did not find the synthetic central band.");
    }

    private static void VerifyRegionMean(NodeExecutorResult result)
    {
        if (!result.Outputs.TryGetValue("mean", out var meanValue) || meanValue.Value is not double mean || !double.IsFinite(mean))
            throw new InvalidOperationException("measure.regionIntensity benchmark did not produce a finite region mean.");
        if (!result.Outputs.TryGetValue("pixelCount", out var countValue) || countValue.Value is not long count || count <= 0)
            throw new InvalidOperationException("measure.regionIntensity benchmark ROI selected no pixels.");
    }
}

/// <summary>--node-bench 参数。</summary>
internal sealed record NodeBenchOptions(
    string? Baseline,
    string? Output,
    bool UpdateBaseline,
    string Profile,
    string? Only,
    int Samples,
    int Warmup,
    double P95TolerancePercent,
    string MachineLabel,
    bool ShowHelp)
{
    public const double DefaultP95TolerancePercent = 10;

    public static NodeBenchOptions Parse(string[] args)
    {
        string? baseline = null;
        string? output = null;
        string? only = null;
        var updateBaseline = false;
        var profile = "standard";
        var samples = 5;
        var warmup = 2;
        var tolerance = DefaultP95TolerancePercent;
        var machineLabel = Environment.MachineName;
        var showHelp = false;
        for (var index = 0; index < args.Length; index++)
        {
            var arg = args[index];
            string Value()
            {
                if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"Missing value for {arg}.");
                return args[++index];
            }

            switch (arg)
            {
                case "--node-bench":
                    break;
                case "--baseline":
                    baseline = Value();
                    break;
                case "--output":
                    output = Value();
                    break;
                case "--update-baseline":
                    updateBaseline = true;
                    break;
                case "--profile":
                    profile = Value().Trim().ToLowerInvariant();
                    break;
                case "--only":
                    only = Value();
                    break;
                case "--samples":
                    samples = int.TryParse(Value(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSamples)
                        ? parsedSamples : throw new ArgumentException("--samples must be an integer.");
                    break;
                case "--warmup":
                    warmup = int.TryParse(Value(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedWarmup)
                        ? parsedWarmup : throw new ArgumentException("--warmup must be an integer.");
                    break;
                case "--p95-tolerance-percent":
                    tolerance = double.TryParse(Value(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedTolerance)
                        ? parsedTolerance : throw new ArgumentException("--p95-tolerance-percent must be a number.");
                    break;
                case "--machine-label":
                    machineLabel = Value();
                    break;
                case "-h":
                case "--help":
                    showHelp = true;
                    break;
                default:
                    throw new ArgumentException($"Unknown node benchmark argument '{arg}'.");
            }
        }
        if (profile is not ("quick" or "standard"))
            throw new ArgumentException("--profile must be quick or standard.");
        if (samples is < 1 or > 51) throw new ArgumentException("--samples must be between 1 and 51.");
        if (warmup is < 0 or > 20) throw new ArgumentException("--warmup must be between 0 and 20.");
        if (!double.IsFinite(tolerance) || tolerance is < 1 or > 200)
            throw new ArgumentException("--p95-tolerance-percent must be between 1 and 200.");
        if (string.IsNullOrWhiteSpace(machineLabel)) throw new ArgumentException("--machine-label must not be empty.");
        return new NodeBenchOptions(baseline, output, updateBaseline, profile, only, samples, warmup, tolerance, machineLabel, showHelp);
    }

    public static void PrintHelp(TextWriter output)
    {
        output.WriteLine("Node-level performance benchmark (node-bench-v1 synthetic dataset, P95 regression gate)");
        output.WriteLine();
        output.WriteLine("Usage:");
        output.WriteLine("  dotnet run --project backend/src/VisionStudio.Benchmark.Cli -- --node-bench [options]");
        output.WriteLine();
        output.WriteLine("Coverage: 640x480, 1920x1080, 2448x2048, 4096x3000, 5472x3648, 7680x4320;");
        output.WriteLine("          gray8, gray16, bgr8; full image, large ROI, multi ROI, multi-station concurrency.");
        output.WriteLine("Options:");
        output.WriteLine("  --baseline FILE             Baseline JSON (default ci/node-benchmark-baseline.json)");
        output.WriteLine("  --output FILE               Evidence JSON (default artifacts/node-benchmark-result.json)");
        output.WriteLine("  --profile quick|standard    quick=smaller matrix for dev smoke; standard=full six-resolution matrix");
        output.WriteLine("  --only TEXT                 Comma-separated case id substrings to run a subset");
        output.WriteLine("  --update-baseline           Record current run as baseline and exit 0");
        output.WriteLine("  --samples N                 Timed rounds per case (default 5, 1..51)");
        output.WriteLine("  --warmup N                  Warmup rounds per case (default 2, 0..20)");
        output.WriteLine("  --p95-tolerance-percent N   Allowed P95 regression before review/failure (default 10)");
        output.WriteLine("  --machine-label NAME        Machine identity stored in baseline (default Environment.MachineName)");
        output.WriteLine();
        output.WriteLine("Exit codes: 0=pass/baseline updated/machine mismatch skip, 10=P95 regression requires review, 11=sanity failure, 12=config/infrastructure error.");
    }
}
