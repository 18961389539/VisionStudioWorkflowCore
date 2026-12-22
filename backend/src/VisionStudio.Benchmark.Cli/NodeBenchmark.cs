using System.Globalization;
using System.Text.Json;
using OpenCvSharp;

namespace VisionStudio.Benchmark.Cli;

/// <summary>
/// 节点级性能基准与 P95 回归门禁（第 11 项）。
/// 同一固定机器 + 固定数据集（node-bench-v1）下记录每个节点用例的 avg/P50/P95/P99/first/max、托管分配、
/// 原生内存、图像复制次数、CPU 与 GPU 显存；默认 P95 退化超过 10% 进入人工复核并令门禁失败。
/// </summary>
internal static class NodeBenchmark
{
    private const int ExitSuccess = 0;
    private const int ExitRegression = 10;
    private const int ExitBenchmarkFailed = 11;
    private const int ExitInfrastructure = 12;
    public const string RegressionPolicy =
        "Same hardware + fixed dataset (node-bench-v1): core node P95 regression above tolerance (default 10%) requires review and fails the gate. " +
        "firstRun/avg/P50/P99/max, managed allocation, native memory, image copies, CPU and GPU memory are recorded for diagnosis.";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        try
        {
            return RunCore(args, stdout, stderr);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {
            stderr.WriteLine($"NODE BENCH ERROR: {ex.Message}");
            return ExitInfrastructure;
        }
    }

    private static int RunCore(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var options = NodeBenchOptions.Parse(args);
        if (options.ShowHelp)
        {
            NodeBenchOptions.PrintHelp(stdout);
            return ExitSuccess;
        }

        var root = FindRepositoryRoot();
        var baselinePath = Path.GetFullPath(options.Baseline ?? Path.Combine(root, "ci", "node-benchmark-baseline.json"));
        var outputPath = Path.GetFullPath(options.Output ?? Path.Combine("artifacts", "node-benchmark-result.json"));
        var cases = NodeBenchmarkCases.Build(options.Profile, options.Only);
        if (cases.Count == 0)
            throw new InvalidOperationException("No node benchmark case matched the requested profile/--only filter.");
        var hardware = NodeBenchmarkCases.Hardware();

        stdout.WriteLine("Node-level performance benchmark (fixed synthetic dataset node-bench-v1)");
        stdout.WriteLine($"  Machine:  {options.MachineLabel} ({hardware.ProcessorName}, {hardware.LogicalProcessors} logical CPUs, {hardware.TotalPhysicalMemoryBytes / (1024 * 1024 * 1024)} GiB)");
        stdout.WriteLine($"  Dataset:  {NodeBenchmarkImages.DatasetVersion} sha256={NodeBenchmarkImages.DatasetFingerprint}");
        stdout.WriteLine($"  Profile:  {options.Profile} ({cases.Count} cases)");
        stdout.WriteLine($"  Baseline: {baselinePath}");
        stdout.WriteLine($"  Samples:  {options.Samples} (warmup {options.Warmup}, P95 tolerance +{options.P95TolerancePercent.ToString("0.#", CultureInfo.InvariantCulture)}%)");
        stdout.WriteLine();

        var measurements = new List<NodeBenchmarkMeasurement>(cases.Count);
        foreach (var benchCase in cases)
        {
            NodeBenchmarkMeasurement measurement;
            try
            {
                using var image = NodeBenchmarkImages.Create(benchCase.PixelFormat, benchCase.Width, benchCase.Height);
                measurement = NodeBenchmarkMetrics.Measure(benchCase, image, options.Warmup, options.Samples);
            }
            catch (Exception ex) when (ex is not IOException)
            {
                stderr.WriteLine($"NODE BENCHMARK FAILED: {benchCase.Id}: {ex.Message}");
                return ExitBenchmarkFailed;
            }
            measurements.Add(measurement);
            var gpu = measurement.GpuMemoryBytes is { } gpuBytes
                ? $"{gpuBytes / (1024 * 1024)} MiB"
                : measurement.GpuMemoryStatus;
            stdout.WriteLine(
                $"  {measurement.Id,-58} avg {measurement.AvgMs,8:0.000}  p50 {measurement.P50Ms,8:0.000}  p95 {measurement.P95Ms,8:0.000}  " +
                $"p99 {measurement.P99Ms,8:0.000}  first {measurement.FirstRunMs,8:0.000}  max {measurement.MaxMs,8:0.000}  " +
                $"alloc {measurement.ManagedAllocatedBytesPerRun / 1024d,8:0.0} KB  native {measurement.NativeMemoryBytes / 1024d,8:0.0} KB  " +
                $"copies {measurement.ImageCopyCountPerRun,4:0.0}  cpu {measurement.CpuPercent,5:0.0}%  gpu {gpu}");
        }
        stdout.WriteLine();

        var evaluatedAt = DateTimeOffset.UtcNow;
        if (options.UpdateBaseline)
        {
            var baseline = new NodeBenchBaselineFile(
                SchemaVersion: 1,
                DatasetVersion: NodeBenchmarkImages.DatasetVersion,
                DatasetFingerprint: NodeBenchmarkImages.DatasetFingerprint,
                Machine: options.MachineLabel,
                Hardware: hardware,
                RecordedAt: evaluatedAt,
                Profile: options.Profile,
                Samples: options.Samples,
                Warmup: options.Warmup,
                P95TolerancePercent: options.P95TolerancePercent,
                Cases: measurements.ToDictionary(
                    item => item.Id,
                    item => new NodeBenchBaselineCase(item.AvgMs, item.P50Ms, item.P95Ms, item.P99Ms, item.ManagedAllocatedBytesPerRun, item.NativeMemoryBytes),
                    StringComparer.Ordinal));
            WriteJson(baselinePath, baseline);
            var updateRows = measurements.Select(item => Row(item, null, null, true, false, "baseline updated")).ToArray();
            WriteEvidence(outputPath, options, hardware, measurements, updateRows, "BASELINE_UPDATED", gated: false, machineMismatch: false);
            stdout.WriteLine($"Baseline written to {baselinePath}");
            stdout.WriteLine("Commit this file after the dedicated benchmark machine produced it; timings are only comparable on the same machine and dataset.");
            return ExitSuccess;
        }

        if (!File.Exists(baselinePath))
            throw new InvalidOperationException($"Baseline '{baselinePath}' was not found. Run once with --update-baseline on the dedicated benchmark machine.");

        var loaded = JsonSerializer.Deserialize<NodeBenchBaselineFile>(File.ReadAllText(baselinePath), Json)
            ?? throw new InvalidOperationException($"Baseline '{baselinePath}' is empty or not valid JSON.");
        if (loaded.SchemaVersion != 1)
            throw new InvalidOperationException($"Unsupported node benchmark baseline schemaVersion {loaded.SchemaVersion}; expected 1.");

        if (!string.Equals(loaded.DatasetVersion, NodeBenchmarkImages.DatasetVersion, StringComparison.Ordinal)
            || !string.Equals(loaded.DatasetFingerprint, NodeBenchmarkImages.DatasetFingerprint, StringComparison.Ordinal))
        {
            var mismatchRows = measurements.Select(item => Row(item, null, null, true, false, "dataset mismatch - gate skipped")).ToArray();
            WriteEvidence(outputPath, options, hardware, measurements, mismatchRows, "DATASET_MISMATCH", gated: false, machineMismatch: false);
            stderr.WriteLine($"NODE BENCH DATASET MISMATCH: baseline dataset '{loaded.DatasetVersion}' ({loaded.DatasetFingerprint}) does not match current '{NodeBenchmarkImages.DatasetVersion}' ({NodeBenchmarkImages.DatasetFingerprint}); re-record the baseline before gating.");
            return ExitInfrastructure;
        }

        if (!string.Equals(loaded.Machine, options.MachineLabel, StringComparison.Ordinal))
        {
            stdout.WriteLine($"WARNING: baseline was recorded on '{loaded.Machine}' but this machine is '{options.MachineLabel}'.");
            stdout.WriteLine("         Absolute timings are not comparable across machines, so the node regression gate is skipped.");
            stdout.WriteLine("         Run once with --update-baseline on this machine to establish its baseline.");
            var skipRows = measurements.Select(item => Row(item, null, null, true, false, "machine mismatch - gate skipped")).ToArray();
            WriteEvidence(outputPath, options, hardware, measurements, skipRows, "MACHINE_MISMATCH", gated: false, machineMismatch: true);
            return ExitSuccess;
        }

        var tolerance = options.P95TolerancePercent;
        var rows = new List<NodeBenchCaseResult>(measurements.Count);
        var regressions = new List<string>();
        foreach (var measurement in measurements)
        {
            if (!loaded.Cases.TryGetValue(measurement.Id, out var baselineCase) || baselineCase.P95Ms <= 0)
            {
                rows.Add(Row(measurement, null, null, true, false, "no baseline entry (new case)"));
                continue;
            }
            var deltaP95 = (measurement.P95Ms - baselineCase.P95Ms) / baselineCase.P95Ms * 100d;
            var passed = deltaP95 <= tolerance;
            var requiresReview = !passed;
            if (requiresReview)
            {
                regressions.Add(
                    $"{measurement.Id}: P95 {measurement.P95Ms:0.000} ms vs baseline {baselineCase.P95Ms:0.000} ms (+{deltaP95:0.0}% > {tolerance:0.#}%) requires review");
            }
            rows.Add(Row(measurement, baselineCase.P95Ms, deltaP95, passed, requiresReview, null));
        }

        stdout.WriteLine($"Gate tolerance: +{tolerance.ToString("0.#", CultureInfo.InvariantCulture)}% P95 regression requires review");
        if (regressions.Count > 0)
        {
            foreach (var regression in regressions)
                stderr.WriteLine($"REVIEW REQUIRED: {regression}");
            WriteEvidence(outputPath, options, hardware, measurements, rows.ToArray(), "REVIEW_REQUIRED", gated: true, machineMismatch: false);
            stderr.WriteLine("Node performance gate FAILED: P95 regression requires review.");
            return ExitRegression;
        }

        WriteEvidence(outputPath, options, hardware, measurements, rows.ToArray(), "PASS", gated: true, machineMismatch: false);
        stdout.WriteLine("Node performance gate PASSED.");
        return ExitSuccess;
    }

    private static NodeBenchCaseResult Row(
        NodeBenchmarkMeasurement item, double? baselineP95Ms, double? deltaP95Percent, bool passed, bool requiresReview, string? note)
        => new(item.Id, item.NodeType, item.Category, item.Resolution, item.PixelFormat, item.Scenario, item.Concurrency,
            item.AvgMs, item.P50Ms, item.P95Ms, item.P99Ms, item.FirstRunMs, item.MaxMs,
            item.ManagedAllocatedBytesPerRun, item.ImageCopyCountPerRun, item.NativeMemoryBytes,
            item.CpuPercent, item.GpuMemoryBytes, item.GpuMemoryStatus,
            baselineP95Ms, deltaP95Percent, passed, requiresReview, note);

    private static void WriteEvidence(
        string path, NodeBenchOptions options, NodeBenchmarkHardware hardware,
        IReadOnlyList<NodeBenchmarkMeasurement> measurements, IReadOnlyList<NodeBenchCaseResult> cases,
        string gateStatus, bool gated, bool machineMismatch)
    {
        WriteJson(path, new NodeBenchEvidenceFile(
            SchemaVersion: 1,
            Mode: "node-benchmark",
            DatasetVersion: NodeBenchmarkImages.DatasetVersion,
            DatasetFingerprint: NodeBenchmarkImages.DatasetFingerprint,
            Machine: options.MachineLabel,
            Hardware: hardware,
            Profile: options.Profile,
            EvaluatedAt: DateTimeOffset.UtcNow,
            Samples: options.Samples,
            Warmup: options.Warmup,
            P95TolerancePercent: options.P95TolerancePercent,
            Gated: gated,
            MachineMismatch: machineMismatch,
            GateStatus: gateStatus,
            RegressionPolicy: RegressionPolicy,
            Measurements: measurements,
            Cases: cases));
    }

    internal static void WriteJson<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(value, Json) + Environment.NewLine);
    }

    private static string FindRepositoryRoot()
    {
        foreach (var start in new[] { new DirectoryInfo(AppContext.BaseDirectory), new DirectoryInfo(Directory.GetCurrentDirectory()) })
        {
            for (var directory = start; directory is not null; directory = directory.Parent)
                if (Directory.Exists(Path.Combine(directory.FullName, "backend")) && Directory.Exists(Path.Combine(directory.FullName, "docs")))
                    return directory.FullName;
        }
        throw new InvalidOperationException("Could not locate the repository root (a directory containing backend/ and docs/).");
    }
}

internal sealed record NodeBenchBaselineCase(
    double AvgMs, double P50Ms, double P95Ms, double P99Ms, double ManagedAllocatedBytesPerRun, long NativeMemoryBytes);

internal sealed record NodeBenchBaselineFile(
    int SchemaVersion,
    string DatasetVersion,
    string DatasetFingerprint,
    string Machine,
    NodeBenchmarkHardware Hardware,
    DateTimeOffset RecordedAt,
    string Profile,
    int Samples,
    int Warmup,
    double P95TolerancePercent,
    Dictionary<string, NodeBenchBaselineCase> Cases);

internal sealed record NodeBenchCaseResult(
    string Id,
    string NodeType,
    string Category,
    string Resolution,
    string PixelFormat,
    string Scenario,
    int Concurrency,
    double AvgMs,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    double FirstRunMs,
    double MaxMs,
    double ManagedAllocatedBytesPerRun,
    double ImageCopyCountPerRun,
    long NativeMemoryBytes,
    double CpuPercent,
    long? GpuMemoryBytes,
    string GpuMemoryStatus,
    double? BaselineP95Ms,
    double? DeltaP95Percent,
    bool Passed,
    bool RequiresReview,
    string? Note);

internal sealed record NodeBenchEvidenceFile(
    int SchemaVersion,
    string Mode,
    string DatasetVersion,
    string DatasetFingerprint,
    string Machine,
    NodeBenchmarkHardware Hardware,
    string Profile,
    DateTimeOffset EvaluatedAt,
    int Samples,
    int Warmup,
    double P95TolerancePercent,
    bool Gated,
    bool MachineMismatch,
    string GateStatus,
    string RegressionPolicy,
    IReadOnlyList<NodeBenchmarkMeasurement> Measurements,
    IReadOnlyList<NodeBenchCaseResult> Cases);
