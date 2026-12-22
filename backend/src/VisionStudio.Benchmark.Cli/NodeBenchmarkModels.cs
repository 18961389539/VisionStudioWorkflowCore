using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Benchmark.Cli;

/// <summary>固定基准机硬件与运行时身份（同一硬件 + 固定数据集才允许比较 P95）。</summary>
internal sealed record NodeBenchmarkHardware(
    string Machine,
    string ProcessorName,
    int LogicalProcessors,
    long TotalPhysicalMemoryBytes,
    string OsVersion,
    string RuntimeVersion);

/// <summary>节点性能基准用例：节点执行器 + 分辨率/像素格式/场景（全图、大 ROI、多 ROI、多工站并发）。</summary>
internal sealed record NodeBenchCase(
    string Id,
    string NodeType,
    string Category,
    string Resolution,
    string PixelFormat,
    string Scenario,
    int Width,
    int Height,
    int Concurrency,
    IVisionNodeExecutor Executor,
    NodeDefinition Node,
    VisionRegion? Region,
    Action<NodeExecutorResult> Verify);

/// <summary>单个节点基准用例的完整指标集合（时间分布、首次执行、内存、图像复制、CPU 与 GPU）。</summary>
internal sealed record NodeBenchmarkMeasurement(
    string Id,
    string NodeType,
    string Category,
    string Resolution,
    string PixelFormat,
    string Scenario,
    int Width,
    int Height,
    int Concurrency,
    double AvgMs,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    double FirstRunMs,
    double MaxMs,
    double ManagedAllocatedBytesPerRun,
    double ManagedAllocatedBytesMax,
    double ImageCopyCountPerRun,
    int ImageCopyCountMax,
    long NativeMemoryBytes,
    long ManagedHeapBytes,
    long WorkingSetBytes,
    long PeakWorkingSetBytes,
    double CpuPercent,
    double CpuCoresUsed,
    long? GpuMemoryBytes,
    string GpuMemoryStatus,
    double ThroughputOpsPerSecond,
    int Samples,
    int Warmup);
