using System.Reflection;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.AcceptanceDatasets;

namespace VisionStudio.Benchmark.Cli;

internal static class DatasetAcceptanceRunner
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        try
        {
            return RunAsync(args, stdout, stderr).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            stderr.WriteLine($"DATASET ACCEPTANCE ERROR: {ex.Message}");
            return 12;
        }
    }

    private static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var root = FindRepositoryRoot();
        var datasetsRoot = ReadOption(args, "--datasets-root") ?? Path.Combine(root, "datasets");
        var categoryFilter = ReadOption(args, "--category");
        var versionFilter = ReadOption(args, "--version");
        var outputPath = ReadOption(args, "--output") ?? Path.Combine(root, "artifacts", "dataset-acceptance-report.json");

        var datasets = AcceptanceDatasetLoader.LoadAll(datasetsRoot)
            .Where(d => string.IsNullOrWhiteSpace(categoryFilter) || string.Equals(d.Metadata.Category, categoryFilter, StringComparison.OrdinalIgnoreCase))
            .Where(d => string.IsNullOrWhiteSpace(versionFilter) || string.Equals(d.Metadata.Version, versionFilter, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (datasets.Length == 0)
        {
            stderr.WriteLine("No acceptance datasets matched the filter.");
            return 12;
        }

        var ppocr = TryLoadPpOcrExecutor(root);
        try
        {
            Func<string, IVisionNodeExecutor?> resolver = nodeType =>
                nodeType.Equals("recognition.ppocr", StringComparison.OrdinalIgnoreCase) ? ppocr : null;

            var reports = new List<AcceptanceDatasetReport>(datasets.Length);
            stdout.WriteLine($"VisionStudio Algorithm Dataset Acceptance ({datasets.Length} dataset(s))");
            stdout.WriteLine($"  Root: {Path.GetFullPath(datasetsRoot)}");
            stdout.WriteLine();

            foreach (var dataset in datasets)
            {
                var report = await AcceptanceDatasetEvaluator.EvaluateAsync(dataset, resolver);
                reports.Add(report);
                var status = report.Passed ? "PASS" : "FAIL";
                stdout.WriteLine($"[{status}] {report.DatasetId} ({report.Category}/{report.Version}) samples={report.PassedCount}/{report.SampleCount} p50={report.P50DurationMs:0.##}ms p95={report.P95DurationMs:0.##}ms memDelta={report.PeakMemoryDeltaMb:0.##}MB");
                if (!report.Passed)
                {
                    foreach (var reason in report.FailureReasons)
                        stderr.WriteLine($"  - {reason}");
                }
            }

            var fullOutput = Path.GetFullPath(outputPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);
            var passedAll = reports.All(r => r.Passed);
            await File.WriteAllTextAsync(fullOutput, JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                generatedAt = DateTimeOffset.UtcNow,
                platform = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : Environment.OSVersion.Platform.ToString(),
                passed = passedAll,
                datasetCount = reports.Count,
                reports
            }, Json));
            stdout.WriteLine();
            stdout.WriteLine($"Report written to {fullOutput}");

            return passedAll ? 0 : 10;
        }
        finally
        {
            (ppocr as IDisposable)?.Dispose();
        }
    }

    private static IVisionNodeExecutor? TryLoadPpOcrExecutor(string root)
    {
        foreach (var cfg in new[] { "Release", "Debug" })
        {
            var dll = Path.Combine(root, "backend", "src", "VisionStudio.Plugin.PpOcr", "bin", cfg, "net10.0", "VisionStudio.Plugin.PpOcr.dll");
            if (!File.Exists(dll)) continue;
            var asm = Assembly.LoadFrom(dll);
            var toolType = asm.GetType("VisionStudio.Plugin.PpOcr.PpOcrTool");
            if (toolType is not null && Activator.CreateInstance(toolType) is IVisionNodeExecutor executor)
                return executor;
        }
        return null;
    }

    private static string? ReadOption(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "backend", "VisionStudio.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return Directory.GetCurrentDirectory();
    }
}
