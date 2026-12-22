using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Benchmark.Cli;

/// <summary>
/// 节点级性能测量内核：时间分布（avg/P50/P95/P99/first/max）、托管分配、原生内存、图像复制次数、CPU 与 GPU 显存。
/// 计时前先做一次冷启动（firstRunMs），再 warmup，最后计时 samples 轮；并发场景每个工位使用独立图像副本。
/// </summary>
internal static class NodeBenchmarkMetrics
{
    private readonly record struct ExecutionSample(double Ms, long ManagedBytes, int ImageCopies);

    public static NodeBenchmarkMeasurement Measure(NodeBenchCase benchCase, Mat image, int warmup, int samples)
    {
        ArgumentNullException.ThrowIfNull(benchCase);
        ArgumentNullException.ThrowIfNull(image);
        if (warmup < 0) throw new ArgumentOutOfRangeException(nameof(warmup));
        if (samples < 1) throw new ArgumentOutOfRangeException(nameof(samples));

        var process = Process.GetCurrentProcess();
        process.Refresh();
        var gpu = GpuMemoryProbe.Read();
        var concurrency = Math.Max(1, benchCase.Concurrency);
        Mat[] workers = concurrency == 1
            ? [image]
            : Enumerable.Range(0, concurrency).Select(_ => image.Clone()).ToArray();
        try
        {
            // 1) 冷启动首轮（包含 JIT/首次加载库/首次缓存分配），只记录不参与 P95 门禁。
            var firstRound = ExecuteRound(benchCase, workers, CancellationToken.None);
            var firstRunMs = firstRound.WallMs;

            // 2) 预热。
            for (var index = 0; index < warmup; index++)
                ExecuteRound(benchCase, workers, CancellationToken.None);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            process.Refresh();
            var workingSetBefore = process.WorkingSet64;
            var cpuBefore = process.TotalProcessorTime;
            var wall = Stopwatch.StartNew();
            var timings = new List<double>(samples * concurrency);
            var managed = new List<long>(samples * concurrency);
            var copies = new List<int>(samples * concurrency);
            for (var index = 0; index < samples; index++)
            {
                var round = ExecuteRound(benchCase, workers, CancellationToken.None);
                timings.AddRange(round.Timings);
                managed.AddRange(round.ManagedBytes);
                copies.AddRange(round.ImageCopies);
            }
            wall.Stop();
            var cpuAfter = process.TotalProcessorTime;

            timings.Sort();
            managed.Sort();
            copies.Sort();
            var wallSeconds = Math.Max(1e-6, wall.Elapsed.TotalSeconds);
            var cpuSeconds = Math.Max(0, (cpuAfter - cpuBefore).TotalSeconds);
            var coresUsed = cpuSeconds / wallSeconds;
            var cpuPercent = coresUsed / Math.Max(1, Environment.ProcessorCount) * 100d;

            // 3) 释放并发工作副本 + 强制 GC 后统计保留的原生/托管内存与峰值工作集。
            if (workers.Length > 1)
            {
                foreach (var worker in workers) worker.Dispose();
                workers = [];
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }
            process.Refresh();
            var workingSetAfter = process.WorkingSet64;
            var managedHeap = GC.GetTotalMemory(forceFullCollection: true);
            var nativeMemory = Math.Max(0, workingSetAfter - workingSetBefore);
            var totalOps = timings.Count;

            return new NodeBenchmarkMeasurement(
                benchCase.Id, benchCase.NodeType, benchCase.Category, benchCase.Resolution, benchCase.PixelFormat,
                benchCase.Scenario, benchCase.Width, benchCase.Height, concurrency,
                AvgMs: timings.Average(),
                P50Ms: Percentile(timings, 0.50),
                P95Ms: Percentile(timings, 0.95),
                P99Ms: Percentile(timings, 0.99),
                FirstRunMs: firstRunMs,
                MaxMs: timings[^1],
                ManagedAllocatedBytesPerRun: managed.Average(),
                ManagedAllocatedBytesMax: managed[^1],
                ImageCopyCountPerRun: copies.Count == 0 ? 0 : copies.Average(value => (double)value),
                ImageCopyCountMax: copies.Count == 0 ? 0 : copies[^1],
                NativeMemoryBytes: nativeMemory,
                ManagedHeapBytes: managedHeap,
                WorkingSetBytes: workingSetAfter,
                PeakWorkingSetBytes: process.PeakWorkingSet64,
                CpuPercent: cpuPercent,
                CpuCoresUsed: coresUsed,
                GpuMemoryBytes: gpu.Bytes,
                GpuMemoryStatus: gpu.Status,
                ThroughputOpsPerSecond: totalOps / wallSeconds,
                Samples: samples,
                Warmup: warmup);
        }
        finally
        {
            if (workers.Length > 1)
            {
                foreach (var worker in workers) worker.Dispose();
            }
        }
    }

    private sealed record RoundResult(double WallMs, List<double> Timings, List<long> ManagedBytes, List<int> ImageCopies);

    private static RoundResult ExecuteRound(NodeBenchCase benchCase, Mat[] workers, CancellationToken cancellationToken)
    {
        if (workers.Length == 1)
        {
            var sample = ExecuteOnce(benchCase, workers[0], cancellationToken);
            return new RoundResult(sample.Ms, [sample.Ms], [sample.ManagedBytes], [sample.ImageCopies]);
        }

        var timings = new double[workers.Length];
        var managed = new long[workers.Length];
        var copies = new int[workers.Length];
        var wall = Stopwatch.StartNew();
        var tasks = new Task[workers.Length];
        for (var index = 0; index < workers.Length; index++)
        {
            var workerIndex = index;
            tasks[index] = Task.Run(() =>
            {
                var sample = ExecuteOnce(benchCase, workers[workerIndex], cancellationToken);
                timings[workerIndex] = sample.Ms;
                managed[workerIndex] = sample.ManagedBytes;
                copies[workerIndex] = sample.ImageCopies;
            }, cancellationToken);
        }
        Task.WaitAll(tasks);
        wall.Stop();
        return new RoundResult(wall.Elapsed.TotalMilliseconds, [.. timings], [.. managed], [.. copies]);
    }

    private static ExecutionSample ExecuteOnce(NodeBenchCase benchCase, Mat image, CancellationToken cancellationToken)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(VisionImage.Borrow(image))
        };
        if (benchCase.Region is not null)
            inputs["region"] = VisionValue.Region(benchCase.Region);
        var context = new NodeExecutionContext(inputs);
        var managedBefore = GC.GetAllocatedBytesForCurrentThread();
        var clonesBefore = VisionImage.CloneOwnedCountForCurrentThread;
        var watch = Stopwatch.StartNew();
        NodeExecutorResult? result = null;
        try
        {
            result = benchCase.Executor.ExecuteAsync(context, benchCase.Node, cancellationToken).GetAwaiter().GetResult();
            watch.Stop();
            benchCase.Verify(result);
            return new ExecutionSample(watch.Elapsed.TotalMilliseconds,
                Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - managedBefore),
                CountImageCopies(result, clonesBefore));
        }
        finally
        {
            if (result is not null) DisposeOutputs(result);
        }
    }

    private static int CountImageCopies(NodeExecutorResult result, long clonesBefore)
    {
        var ownedOutputs = 0;
        foreach (var value in result.Outputs.Values)
            if (value.Value is VisionImage) ownedOutputs++;
        var cloneCalls = (int)Math.Clamp(VisionImage.CloneOwnedCountForCurrentThread - clonesBefore, 0, int.MaxValue);
        return ownedOutputs + cloneCalls;
    }

    public static void DisposeOutputs(NodeExecutorResult result)
    {
        foreach (var value in result.Outputs.Values)
            if (value.Value is VisionImage image) image.Dispose();
    }

    public static double Percentile(IReadOnlyList<double> sortedAscending, double percentile)
    {
        if (sortedAscending.Count == 0) return 0;
        var index = (int)Math.Ceiling(percentile * sortedAscending.Count) - 1;
        return sortedAscending[Math.Clamp(index, 0, sortedAscending.Count - 1)];
    }
}

/// <summary>GPU 显存探针：CPU 后端/无 NVIDIA 驱动时返回 null 与明确状态，绝不伪造 0。</summary>
internal static class GpuMemoryProbe
{
    public static (long? Bytes, string Status) Read()
    {
        try
        {
            var startInfo = new ProcessStartInfo("nvidia-smi", "--query-gpu=memory.used --format=csv,noheader,nounits")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var process = Process.Start(startInfo);
            if (process is null) return (null, "Unavailable: nvidia-smi could not start");
            if (!process.WaitForExit(3000))
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* 进程已退出或无法终止时按超时降级处理。 */ }
                return (null, "Unavailable: nvidia-smi timed out");
            }
            var text = process.StandardOutput.ReadToEnd().Trim();
            var firstLine = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (process.ExitCode == 0 && !string.IsNullOrWhiteSpace(firstLine)
                && long.TryParse(firstLine.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mebibytes)
                && mebibytes >= 0)
            {
                return (mebibytes * 1024L * 1024L, "nvidia-smi");
            }
            return (null, "Unavailable: nvidia-smi returned no numeric GPU memory value");
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException)
        {
            return (null, "Unavailable: no NVIDIA GPU / nvidia-smi on this host (CPU backend)");
        }
    }
}
