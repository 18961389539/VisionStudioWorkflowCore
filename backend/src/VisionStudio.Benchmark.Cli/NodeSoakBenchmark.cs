using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Benchmark.Cli;

/// <summary>
/// 节点长时间稳定性/资源泄漏浸泡模式（--node-soak）。
/// 默认持续运行固定节点集合，周期性采样工作集/私有字节/托管堆与 GC 次数；结束后做线性回归与前后三分位对比。
/// 24 小时（--duration-minutes 1440）与 72 小时（--duration-minutes 4320）为建议验收目标，需在目标硬件上执行。
/// </summary>
internal static class NodeSoakBenchmark
{
    private const int ExitSuccess = 0;
    private const int ExitMemoryGrowth = 10;
    private const int ExitException = 11;
    private const int ExitInfrastructure = 12;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public const string AcceptanceTargets =
        "Recommended targets (not yet validated on production hardware): 24h run (--duration-minutes 1440) without sustained memory growth; " +
        "72h run (--duration-minutes 4320) without unhandled exceptions or process crash; evidence file 'completed=true' is the crash completion marker.";

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        try
        {
            return RunCore(args, stdout, stderr);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {
            stderr.WriteLine($"NODE SOAK ERROR: {ex.Message}");
            return ExitInfrastructure;
        }
    }

    private static int RunCore(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var outputPath = "artifacts/node-soak-result.json";
        var durationMinutes = 1.0;
        var intervalSeconds = 10.0;
        var maxGrowthMb = 64.0;
        var maxGrowthPercent = 10.0;
        var warmupSeconds = 5.0;
        string? only = null;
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
                case "--node-soak":
                    break;
                case "--output":
                    outputPath = Value();
                    break;
                case "--duration-minutes":
                    durationMinutes = double.Parse(Value(), CultureInfo.InvariantCulture);
                    break;
                case "--interval-seconds":
                    intervalSeconds = double.Parse(Value(), CultureInfo.InvariantCulture);
                    break;
                case "--max-growth-mb":
                    maxGrowthMb = double.Parse(Value(), CultureInfo.InvariantCulture);
                    break;
                case "--max-growth-percent":
                    maxGrowthPercent = double.Parse(Value(), CultureInfo.InvariantCulture);
                    break;
                case "--warmup-seconds":
                    warmupSeconds = double.Parse(Value(), CultureInfo.InvariantCulture);
                    break;
                case "--only":
                    only = Value();
                    break;
                case "-h":
                case "--help":
                    stdout.WriteLine("Node soak / memory-stability mode");
                    stdout.WriteLine("  dotnet run --project backend/src/VisionStudio.Benchmark.Cli -- --node-soak --duration-minutes 1440 --interval-seconds 60");
                    stdout.WriteLine("  --duration-minutes N   Run duration in minutes (24h=1440, 72h=4320; smoke test e.g. 0.2)");
                    stdout.WriteLine("  --interval-seconds N   Memory sample interval in seconds");
                    stdout.WriteLine("  --max-growth-mb N      Absolute retained growth allowed after warmup (default 64 MiB)");
                    stdout.WriteLine("  --max-growth-percent N Relative growth from first third to last third (default 10%)");
                    stdout.WriteLine("  --warmup-seconds N     Untimed warmup before sampling (default 5, capped at run duration)");
                    stdout.WriteLine("  --output FILE          Evidence JSON (default artifacts/node-soak-result.json)");
                    stdout.WriteLine("  " + AcceptanceTargets);
                    return ExitSuccess;
            }
        }
        if (!double.IsFinite(durationMinutes) || durationMinutes <= 0 || durationMinutes > 7 * 24 * 60)
            throw new ArgumentException("--duration-minutes must be > 0 and <= 10080 (7 days).");
        if (!double.IsFinite(intervalSeconds) || intervalSeconds is < 0.05 or > 3600)
            throw new ArgumentException("--interval-seconds must be between 0.05 and 3600.");
        if (!double.IsFinite(maxGrowthMb) || maxGrowthMb < 1) throw new ArgumentException("--max-growth-mb must be >= 1.");
        if (!double.IsFinite(maxGrowthPercent) || maxGrowthPercent is < 0.1 or > 100) throw new ArgumentException("--max-growth-percent must be within 0.1..100.");
        if (!double.IsFinite(warmupSeconds) || warmupSeconds is < 0 or > 300) throw new ArgumentException("--warmup-seconds must be within 0..300.");
        outputPath = Path.GetFullPath(outputPath);

        var cases = NodeBenchmarkCases.Build("quick", only)
            .Where(item => item.Scenario is "full" or "largeRoi" or "multiRoi")
            .ToArray();
        if (cases.Length == 0) throw new InvalidOperationException("No soak workload case matched the requested filter.");
        var plannedSeconds = durationMinutes * 60;
        var maxGrowthBytes = (long)(maxGrowthMb * 1024 * 1024);
        var hardware = NodeBenchmarkCases.Hardware();
        var process = Process.GetCurrentProcess();
        var images = new Dictionary<(string Format, int Width, int Height), OpenCvSharp.Mat>();
        var samples = new List<SoakMemorySample>();
        var errors = new List<SoakError>();
        var startedAt = DateTimeOffset.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        var nextSampleAt = 0.0;
        long iterations = 0;
        long completedIterations = 0;

        try
        {
            // 预加载固定数据集（不计入浸泡计时/内存增长），保证采样的是节点执行期间的保留内存。
            foreach (var benchCase in cases)
            {
                var key = (benchCase.PixelFormat, benchCase.Width, benchCase.Height);
                if (!images.ContainsKey(key))
                    images[key] = NodeBenchmarkImages.Create(benchCase.PixelFormat, benchCase.Width, benchCase.Height);
            }
            // 预热不计入计时/增长分析：排除 JIT、首次原生缓存以及 GC 大对象堆的首次扩张。
            var warmupTarget = Math.Min(warmupSeconds, plannedSeconds);
            var warmupWatch = Stopwatch.StartNew();
            long warmupIterations = 0;
            while (warmupWatch.Elapsed.TotalSeconds < warmupTarget && errors.Count == 0)
            {
                var benchCase = cases[(int)(warmupIterations++ % cases.Length)];
                ExecuteCase(benchCase, -1);
            }
            warmupWatch.Stop();

            stopwatch.Restart();
            startedAt = DateTimeOffset.UtcNow;
            samples.Add(Sample(process, 0, forced: false));
            nextSampleAt = intervalSeconds;

            while (errors.Count == 0 && stopwatch.Elapsed.TotalSeconds < plannedSeconds)
            {
                var benchCase = cases[(int)(iterations % cases.Length)];
                ExecuteCase(benchCase, iterations);
                if (errors.Count > 0) break;
                iterations++;
                var elapsed = stopwatch.Elapsed.TotalSeconds;
                if (elapsed >= nextSampleAt)
                {
                    samples.Add(Sample(process, elapsed, forced: false));
                    nextSampleAt = elapsed + intervalSeconds;
                }
            }

            stopwatch.Stop();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            samples.Add(Sample(process, stopwatch.Elapsed.TotalSeconds, forced: true));
        }
        finally
        {
            foreach (var image in images.Values) image.Dispose();
        }

        void ExecuteCase(NodeBenchCase benchCase, long iteration)
        {
            try
            {
                var key = (benchCase.PixelFormat, benchCase.Width, benchCase.Height);
                if (!images.TryGetValue(key, out var image))
                {
                    image = NodeBenchmarkImages.Create(benchCase.PixelFormat, benchCase.Width, benchCase.Height);
                    images[key] = image;
                }
                var inputs = new Dictionary<string, VisionValue>
                {
                    ["image"] = VisionValue.Image(VisionImage.Borrow(image))
                };
                if (benchCase.Region is not null) inputs["region"] = VisionValue.Region(benchCase.Region);
                var context = new NodeExecutionContext(inputs);
                var result = benchCase.Executor.ExecuteAsync(context, benchCase.Node, CancellationToken.None).GetAwaiter().GetResult();
                try
                {
                    benchCase.Verify(result);
                }
                finally
                {
                    NodeBenchmarkMetrics.DisposeOutputs(result);
                }
                if (iteration >= 0) completedIterations++;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                errors.Add(new SoakError(iteration, benchCase.Id, exception.GetType().Name, exception.Message));
            }
        }

        var analysis = AnalyzeSamples(samples, stopwatch.Elapsed.TotalSeconds, maxGrowthBytes, maxGrowthPercent);
        var status = errors.Count > 0 ? "EXCEPTION" : analysis.SustainedGrowth ? "MEMORY_GROWTH" : "PASS";
        var evidence = new NodeSoakEvidence(
            SchemaVersion: 1,
            Mode: "node-soak",
            DatasetVersion: NodeBenchmarkImages.DatasetVersion,
            Machine: Environment.MachineName,
            Hardware: hardware,
            StartedAt: startedAt,
            Completed: true,
            PlannedDurationSeconds: plannedSeconds,
            ElapsedSeconds: stopwatch.Elapsed.TotalSeconds,
            Iterations: iterations,
            CompletedIterations: completedIterations,
            Status: status,
            AcceptanceTargets: AcceptanceTargets,
            Thresholds: new SoakThresholds(maxGrowthBytes, maxGrowthPercent),
            Errors: errors,
            Samples: samples,
            Analysis: analysis);
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        File.WriteAllText(outputPath, JsonSerializer.Serialize(evidence, Json) + Environment.NewLine);

        stdout.WriteLine($"Node soak: {status} iterations={iterations} elapsed={stopwatch.Elapsed.TotalSeconds:0.0}s");
        stdout.WriteLine($"  workingSet growth={analysis.WorkingSetGrowthBytes / 1024d:0.0} KB ({analysis.WorkingSetGrowthPercent:0.00}%), " +
                         $"slope={analysis.WorkingSetSlopeBytesPerHour / 1024d:0.0} KB/h, managedHeapDelta={analysis.ManagedHeapDeltaBytes / 1024d:0.0} KB, errors={errors.Count}");
        stdout.WriteLine($"Evidence: {outputPath}");
        if (errors.Count > 0)
        {
            stderr.WriteLine($"Node soak FAILED: {errors[0].CaseId}: {errors[0].Type}: {errors[0].Message}");
            return ExitException;
        }
        if (analysis.SustainedGrowth)
        {
            stderr.WriteLine("Node soak FAILED: sustained working-set growth exceeds thresholds.");
            return ExitMemoryGrowth;
        }
        stdout.WriteLine("Node soak PASSED.");
        return ExitSuccess;
    }

    private static SoakMemorySample Sample(Process process, double elapsedSeconds, bool forced)
    {
        // 每次采样前强制完整回收：可达泄漏对象/原生分配不会被回收，仍会表现为保留内存增长；
        // 这样可排除 GC 尚未触发的瞬时堆扩张，避免把正常分配波动误判为 24h/72h 持续增长。
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        process.Refresh();
        return new SoakMemorySample(
            Math.Round(elapsedSeconds, 3),
            process.WorkingSet64,
            process.PrivateMemorySize64,
            GC.GetTotalMemory(forceFullCollection: false),
            GC.CollectionCount(0),
            GC.CollectionCount(1),
            GC.CollectionCount(2),
            forced);
    }

    private static SoakAnalysis AnalyzeSamples(IReadOnlyList<SoakMemorySample> samples, double elapsedSeconds,
        long maxGrowthBytes, double maxGrowthPercent)
    {
        var ordered = samples.OrderBy(sample => sample.ElapsedSeconds).ToList();
        // 起始采样发生在预热之后、计时工作负载之前；存在后续采样时丢弃该基线点。
        if (ordered.Count > 1 && ordered[0].ElapsedSeconds <= 0)
            ordered = ordered.SkipWhile(sample => sample.ElapsedSeconds <= 0).ToList();
        var skip = ordered.Count >= 3 ? Math.Max(1, ordered.Count / 10) : 0;
        var active = ordered.Skip(skip).ToList();
        if (active.Count == 0) active = ordered;

        static double Median(IEnumerable<long> values)
        {
            var array = values.OrderBy(value => value).ToArray();
            return array.Length == 0 ? 0 : array.Length % 2 == 1 ? array[array.Length / 2] : (array[array.Length / 2 - 1] + array[array.Length / 2]) / 2d;
        }
        var third = Math.Max(1, active.Count / 3);
        var firstMedian = Median(active.Take(third).Select(sample => sample.WorkingSetBytes));
        var lastMedian = Median(active.Skip(Math.Max(0, active.Count - third)).Select(sample => sample.WorkingSetBytes));
        var growthBytes = (long)Math.Round(lastMedian - firstMedian);
        var growthPercent = firstMedian <= 0 ? 0 : growthBytes / firstMedian * 100d;

        // 线性回归（每秒采样时间 vs 工作集字节）→ 每小时增长斜率。
        var meanX = active.Average(sample => sample.ElapsedSeconds);
        var meanY = active.Average(sample => (double)sample.WorkingSetBytes);
        double covariance = 0, variance = 0;
        foreach (var sample in active)
        {
            var dx = sample.ElapsedSeconds - meanX;
            covariance += dx * ((double)sample.WorkingSetBytes - meanY);
            variance += dx * dx;
        }
        var slopePerSecond = variance > 1e-9 ? covariance / variance : 0;
        var slopePerHour = slopePerSecond * 3600d;
        var managedDelta = samples.Count >= 2 ? samples[^1].ManagedHeapBytes - samples[0].ManagedHeapBytes : 0;
        var sustained = growthBytes > maxGrowthBytes || (growthPercent > maxGrowthPercent && growthBytes > 8L * 1024 * 1024);
        return new SoakAnalysis(
            SampleCount: samples.Count,
            SteadySampleCount: ordered.Count,
            FirstThirdMedianWorkingSetBytes: (long)Math.Round(firstMedian),
            LastThirdMedianWorkingSetBytes: (long)Math.Round(lastMedian),
            WorkingSetGrowthBytes: growthBytes,
            WorkingSetGrowthPercent: Math.Round(growthPercent, 4),
            WorkingSetSlopeBytesPerHour: Math.Round(slopePerHour, 1),
            ManagedHeapDeltaBytes: managedDelta,
            MaxGrowthBytes: maxGrowthBytes,
            MaxGrowthPercent: maxGrowthPercent,
            SustainedGrowth: sustained);
    }
}

internal sealed record SoakThresholds(long MaxGrowthBytes, double MaxGrowthPercent);

internal sealed record SoakError(long Iteration, string CaseId, string Type, string Message);

internal sealed record SoakMemorySample(
    double ElapsedSeconds,
    long WorkingSetBytes,
    long PrivateBytes,
    long ManagedHeapBytes,
    int Gen0Collections,
    int Gen1Collections,
    int Gen2Collections,
    bool Forced);

internal sealed record SoakAnalysis(
    int SampleCount,
    int SteadySampleCount,
    long FirstThirdMedianWorkingSetBytes,
    long LastThirdMedianWorkingSetBytes,
    long WorkingSetGrowthBytes,
    double WorkingSetGrowthPercent,
    double WorkingSetSlopeBytesPerHour,
    long ManagedHeapDeltaBytes,
    long MaxGrowthBytes,
    double MaxGrowthPercent,
    bool SustainedGrowth);

internal sealed record NodeSoakEvidence(
    int SchemaVersion,
    string Mode,
    string DatasetVersion,
    string Machine,
    NodeBenchmarkHardware Hardware,
    DateTimeOffset StartedAt,
    bool Completed,
    double PlannedDurationSeconds,
    double ElapsedSeconds,
    long Iterations,
    long CompletedIterations,
    string Status,
    string AcceptanceTargets,
    SoakThresholds Thresholds,
    IReadOnlyList<SoakError> Errors,
    IReadOnlyList<SoakMemorySample> Samples,
    SoakAnalysis Analysis);
