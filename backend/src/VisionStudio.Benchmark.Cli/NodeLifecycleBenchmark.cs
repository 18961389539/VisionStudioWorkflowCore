using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Benchmark.Cli;

/// <summary>
/// 生命周期资源释放检查：取消执行、超时取消与节点异常后释放输出图像、输入保持可用且进程保留内存不持续增长。
/// 对应第 11 项验收目标“异常退出、取消执行和超时后能够释放图像资源”。
/// </summary>
internal static class NodeLifecycleBenchmark
{
    private const int ExitSuccess = 0;
    private const int ExitFailed = 11;
    private const int ExitInfrastructure = 12;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        try
        {
            return RunCore(args, stdout, stderr);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {
            stderr.WriteLine($"NODE LIFECYCLE ERROR: {ex.Message}");
            return ExitInfrastructure;
        }
    }

    private static int RunCore(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var outputPath = "artifacts/node-lifecycle-result.json";
        var maxGrowthMb = 64.0;
        var iterations = 30;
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
                case "--node-lifecycle-check":
                    break;
                case "--output":
                    outputPath = Value();
                    break;
                case "--max-growth-mb":
                    maxGrowthMb = double.Parse(Value(), CultureInfo.InvariantCulture);
                    break;
                case "--iterations":
                    iterations = int.Parse(Value(), CultureInfo.InvariantCulture);
                    break;
                case "-h":
                case "--help":
                    stdout.WriteLine("Node lifecycle resource-release check (cancel / timeout / exception)");
                    stdout.WriteLine("  dotnet run --project backend/src/VisionStudio.Benchmark.Cli -- --node-lifecycle-check [--output FILE] [--iterations N] [--max-growth-mb N]");
                    return ExitSuccess;
                default:
                    throw new ArgumentException($"Unknown lifecycle check argument '{arg}'.");
            }
        }
        if (!double.IsFinite(maxGrowthMb) || maxGrowthMb < 1) throw new ArgumentException("--max-growth-mb must be >= 1.");
        if (iterations is < 1 or > 10000) throw new ArgumentException("--iterations must be between 1 and 10000.");
        var maxGrowthBytes = (long)(maxGrowthMb * 1024 * 1024);
        outputPath = Path.GetFullPath(outputPath);

        var hardware = NodeBenchmarkCases.Hardware();
        var gaussianNode = new NodeDefinition("lifecycle", "image.blur.gaussian", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"kernelSize":5}""")!);
        var invalidCaliperNode = new NodeDefinition("lifecycle", "measure.caliperWidth", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"startX":10,"startY":10,"endX":10,"endY":10}""")!);
        var gaussian = new GaussianBlurNode();
        var caliper = new CaliperWidthNode();
        var process = Process.GetCurrentProcess();

        using var image = NodeBenchmarkImages.Create("gray8", 2448, 2048);
        var inputIntact = true;
        // 预热 JIT/OpenCV/JLVision 一次性缓存，避免把进程首次加载开销误判为资源泄漏。
        for (var index = 0; index < 2; index++)
        {
            var (_, _, warmupResult) = Execute(gaussian, gaussianNode, image, CancellationToken.None);
            if (warmupResult is not null) NodeBenchmarkMetrics.DisposeOutputs(warmupResult);
        }

        var cancellation = RunPhase("cancellation", iterations, maxGrowthBytes, stdout, () =>
        {
            var (success, error, result) = Execute(gaussian, gaussianNode, image, new CancellationToken(canceled: true));
            if (result is not null) NodeBenchmarkMetrics.DisposeOutputs(result);
            if (success) return PhaseOutcome.UnexpectedSuccess;
            return error is OperationCanceledException ? PhaseOutcome.ExpectedFailure : PhaseOutcome.UnexpectedError;
        });
        inputIntact &= image.Width == 2448 && image.Height == 2048 && !image.Empty();

        var timeout = RunPhase("timeout", Math.Max(5, iterations / 3), maxGrowthBytes, stdout, () =>
        {
            using var timeoutSource = new CancellationTokenSource();
            timeoutSource.CancelAfter(1);
            var (success, error, result) = Execute(gaussian, gaussianNode, image, timeoutSource.Token);
            if (result is not null) NodeBenchmarkMetrics.DisposeOutputs(result);
            if (success) return PhaseOutcome.CompletedAndDisposed;
            return error is OperationCanceledException ? PhaseOutcome.ExpectedFailure : PhaseOutcome.UnexpectedError;
        });
        inputIntact &= image.Width == 2448 && image.Height == 2048 && !image.Empty();

        var exception = RunPhase("exception", iterations, maxGrowthBytes, stdout, () =>
        {
            var (success, error, result) = Execute(caliper, invalidCaliperNode, image, CancellationToken.None);
            if (result is not null) NodeBenchmarkMetrics.DisposeOutputs(result);
            if (success) return PhaseOutcome.UnexpectedSuccess;
            return error is InvalidOperationException ? PhaseOutcome.ExpectedFailure : PhaseOutcome.UnexpectedError;
        });
        inputIntact &= image.Width == 2448 && image.Height == 2048 && !image.Empty();

        var passed = cancellation.Passed && timeout.Passed && exception.Passed && inputIntact;
        var evidence = new NodeLifecycleEvidence(
            SchemaVersion: 1,
            Mode: "node-lifecycle-check",
            Machine: Environment.MachineName,
            Hardware: hardware,
            EvaluatedAt: DateTimeOffset.UtcNow,
            Status: passed ? "PASS" : "FAIL",
            MaxAllowedGrowthBytes: maxGrowthBytes,
            InputImageIntact: inputIntact,
            ProcessCrashSemantics: "Exception/cancellation/timeout phases run in-process; unhandled process crash is covered by --node-soak completion evidence and the 72h soak target.",
            Phases: [cancellation, timeout, exception]);
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        File.WriteAllText(outputPath, JsonSerializer.Serialize(evidence, Json) + Environment.NewLine);

        stdout.WriteLine($"Lifecycle resource-release check: {evidence.Status} (inputIntact={inputIntact})");
        foreach (var phase in evidence.Phases)
        {
            stdout.WriteLine($"  {phase.Name,-12} iterations={phase.Iterations} expected={phase.ExpectedFailures} unexpectedSuccess={phase.UnexpectedSuccesses} " +
                             $"unexpectedErrors={phase.UnexpectedErrors} wsDelta={phase.WorkingSetDeltaBytes / 1024d:0.0} KB managedDelta={phase.ManagedHeapDeltaBytes / 1024d:0.0} KB passed={phase.Passed}");
        }
        stdout.WriteLine($"Evidence: {outputPath}");
        if (!passed)
        {
            stderr.WriteLine("Node lifecycle resource-release check FAILED.");
            return ExitFailed;
        }
        stdout.WriteLine("Node lifecycle resource-release check PASSED.");
        return ExitSuccess;
    }

    private enum PhaseOutcome
    {
        ExpectedFailure,
        CompletedAndDisposed,
        UnexpectedSuccess,
        UnexpectedError
    }

    private static NodeLifecyclePhase RunPhase(string name, int iterations, long maxGrowthBytes, TextWriter stdout, Func<PhaseOutcome> action)
    {
        var process = Process.GetCurrentProcess();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        process.Refresh();
        var workingSetBefore = process.WorkingSet64;
        var expected = 0;
        var completed = 0;
        var unexpectedSuccess = 0;
        var unexpectedErrors = 0;
        for (var index = 0; index < iterations; index++)
        {
            var outcome = action();
            switch (outcome)
            {
                case PhaseOutcome.ExpectedFailure: expected++; break;
                case PhaseOutcome.CompletedAndDisposed: completed++; break;
                case PhaseOutcome.UnexpectedSuccess: unexpectedSuccess++; break;
                default: unexpectedErrors++; break;
            }
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        process.Refresh();
        var workingSetDelta = Math.Max(0, process.WorkingSet64 - workingSetBefore);
        var managedHeap = GC.GetTotalMemory(forceFullCollection: true);
        var passed = unexpectedSuccess == 0 && unexpectedErrors == 0 && workingSetDelta <= maxGrowthBytes;
        var detail = name switch
        {
            "cancellation" => "pre-cancelled token must throw OperationCanceledException every iteration",
            "timeout" => "1 ms token timeout either cancels with OperationCanceledException or completes with output disposed; no other errors",
            _ => "invalid caliper search line must throw InvalidOperationException every iteration and dispose any partial outputs"
        };
        return new NodeLifecyclePhase(name, iterations, expected, completed, unexpectedSuccess, unexpectedErrors,
            workingSetDelta, managedHeap, passed, detail);
    }

    private static (bool Success, Exception? Error, NodeExecutorResult? Result) Execute(
        IVisionNodeExecutor executor, NodeDefinition node, OpenCvSharp.Mat mat, CancellationToken cancellationToken)
    {
        var inputs = new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(VisionImage.Borrow(mat)) };
        var context = new NodeExecutionContext(inputs);
        try
        {
            var result = executor.ExecuteAsync(context, node, cancellationToken).GetAwaiter().GetResult();
            return (true, null, result);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return (false, exception, null);
        }
    }
}

internal sealed record NodeLifecyclePhase(
    string Name,
    int Iterations,
    int ExpectedFailures,
    int CompletedAndDisposed,
    int UnexpectedSuccesses,
    int UnexpectedErrors,
    long WorkingSetDeltaBytes,
    long ManagedHeapDeltaBytes,
    bool Passed,
    string Detail);

internal sealed record NodeLifecycleEvidence(
    int SchemaVersion,
    string Mode,
    string Machine,
    NodeBenchmarkHardware Hardware,
    DateTimeOffset EvaluatedAt,
    string Status,
    long MaxAllowedGrowthBytes,
    bool InputImageIntact,
    string ProcessCrashSemantics,
    IReadOnlyList<NodeLifecyclePhase> Phases);
