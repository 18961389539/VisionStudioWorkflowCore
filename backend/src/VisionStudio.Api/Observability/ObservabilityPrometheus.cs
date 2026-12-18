using System.Globalization;
using System.Text;
using VisionStudio.Engine.Diagnostics;

namespace VisionStudio.Api;

/// <summary>把统一观测快照追加到现有 Prometheus 文本，现场不部署 OTLP 采集器也能抓到同一批指标。</summary>
internal static class ObservabilityPrometheus
{
    public static void Append(StringBuilder builder, ObservabilitySample sample, ObservabilitySignalSnapshot signals)
    {
        Gauge(builder, "visionstudio_process_memory_bytes", "Process working set in bytes.", sample.MemoryBytes);
        Gauge(builder, "visionstudio_process_managed_heap_bytes", "Managed heap size in bytes.", sample.ManagedHeapBytes);
        Gauge(builder, "visionstudio_sqlite_wal_bytes", "SQLite write-ahead log size in bytes.", sample.SqliteWalBytes);
        Gauge(builder, "visionstudio_disk_free_bytes", "Free bytes on the volume that holds the data root.", sample.DiskFreeBytes);

        AppendGauge(builder, "visionstudio_device_connected", "1 when the device is connected.", sample.Devices,
            device => $"{device.Connected}", device => $"device=\"{Escape(device.Id)}\",protocol=\"{Escape(device.Protocol)}\"");
        AppendGauge(builder, "visionstudio_device_reconnects", "Device reconnects observed by the driver.", sample.Devices,
            device => device.ReconnectCount.ToString(CultureInfo.InvariantCulture), device => $"device=\"{Escape(device.Id)}\"");
        AppendGauge(builder, "visionstudio_plc_last_roundtrip_milliseconds", "Last PLC or protocol round-trip in milliseconds.", sample.Devices,
            device => Number(device.LastRoundTripMs), device => $"device=\"{Escape(device.Id)}\",protocol=\"{Escape(device.Protocol)}\"");
        AppendGauge(builder, "visionstudio_camera_fps", "Measured camera frame rate.", sample.Cameras,
            camera => Number(camera.FramesPerSecond), camera => $"camera=\"{Escape(camera.Id)}\"");
        AppendGauge(builder, "visionstudio_camera_dropped_frames", "Dropped or lost camera frames since acquisition start.", sample.Cameras,
            camera => camera.DroppedFrames.ToString(CultureInfo.InvariantCulture), camera => $"camera=\"{Escape(camera.Id)}\"");
        AppendGauge(builder, "visionstudio_plugin_worker_up", "1 when the worker pool is running.", sample.Workers,
            worker => worker.State.Equals("Running", StringComparison.OrdinalIgnoreCase) ? "1" : "0",
            worker => $"plugin=\"{Escape(worker.Id)}\",kind=\"{Escape(worker.Kind)}\"");
        AppendGauge(builder, "visionstudio_plugin_worker_busy", "Workers currently executing.", sample.Workers,
            worker => worker.Busy.ToString(CultureInfo.InvariantCulture),
            worker => $"plugin=\"{Escape(worker.Id)}\",kind=\"{Escape(worker.Kind)}\"");
        AppendGauge(builder, "visionstudio_plugin_worker_restarts", "Worker process restarts.", sample.Workers,
            worker => worker.RestartCount.ToString(CultureInfo.InvariantCulture),
            worker => $"plugin=\"{Escape(worker.Id)}\",kind=\"{Escape(worker.Kind)}\"");
        AppendGauge(builder, "visionstudio_plugin_worker_circuit_open", "1 when the worker circuit breaker is open.", sample.Workers,
            worker => worker.CircuitOpen ? "1" : "0",
            worker => $"plugin=\"{Escape(worker.Id)}\",kind=\"{Escape(worker.Kind)}\"");

        AppendLabeledCounter(builder, "visionstudio_workflow_executions_total",
            "Workflow executions persisted since process start.", signals.Workflows, static key =>
            {
                var parts = key.Split('|');
                return $"disposition=\"{Escape(Part(parts, 0))}\",status=\"{Escape(Part(parts, 1))}\",source=\"{Escape(Part(parts, 2))}\"";
            });
        AppendLabeledCounter(builder, "visionstudio_node_executions_total",
            "Node executions since process start.", signals.NodeExecutions, static key => $"node_type=\"{Escape(key)}\"");
        AppendLabeledCounter(builder, "visionstudio_node_failures_total",
            "Node executions that failed or timed out.", signals.NodeFailures, static key => $"node_type=\"{Escape(key)}\"");
        AppendLabeledGauge(builder, "visionstudio_node_last_duration_milliseconds",
            "Most recent node duration in milliseconds.", signals.NodeLastDurationMs, static key => $"node_type=\"{Escape(key)}\"");
        AppendLabeledCounter(builder, "visionstudio_algorithm_backend_executions_total",
            "Node executions grouped by algorithm backend.", signals.AlgorithmBackends, static key => $"backend=\"{Escape(key)}\"");
        AppendLabeledCounter(builder, "visionstudio_recipe_publishes_total",
            "Recipe publication and rollback actions since process start.", signals.RecipePublishes, static key => $"action=\"{Escape(key)}\"");
        AppendLabeledCounter(builder, "visionstudio_plc_transactions_total",
            "PLC and industrial protocol transactions since process start.", signals.PlcTransactions, static key =>
            {
                var parts = key.Split('|');
                return $"device=\"{Escape(Part(parts, 0))}\",protocol=\"{Escape(Part(parts, 1))}\",result=\"{Escape(Part(parts, 2))}\"";
            });

        Counter(builder, "visionstudio_quality_false_positives_total",
            "Operator overturns of an NG disposition to OK since process start.", signals.FalsePositives);
        Counter(builder, "visionstudio_quality_manual_reviews_total",
            "Runs that entered or were moved to manual review since process start.", signals.ManualReviews);
    }

    private static void Gauge(StringBuilder builder, string name, string help, long value)
    {
        builder.Append("# HELP ").Append(name).Append(' ').AppendLine(help);
        builder.Append("# TYPE ").Append(name).AppendLine(" gauge");
        builder.Append(name).Append(' ').AppendLine(value.ToString(CultureInfo.InvariantCulture));
    }

    private static void Counter(StringBuilder builder, string name, string help, long value)
    {
        builder.Append("# HELP ").Append(name).Append(' ').AppendLine(help);
        builder.Append("# TYPE ").Append(name).AppendLine(" counter");
        builder.Append(name).Append(' ').AppendLine(value.ToString(CultureInfo.InvariantCulture));
    }

    private static void AppendGauge<T>(StringBuilder builder, string name, string help, IReadOnlyList<T> rows, Func<T, string> value, Func<T, string> labels)
    {
        builder.Append("# HELP ").Append(name).Append(' ').AppendLine(help);
        builder.Append("# TYPE ").Append(name).AppendLine(" gauge");
        foreach (var row in rows)
            builder.Append(name).Append('{').Append(labels(row)).Append("} ").AppendLine(value(row));
    }

    private static void AppendLabeledCounter(StringBuilder builder, string name, string help, IReadOnlyDictionary<string, long> rows, Func<string, string> labels)
    {
        builder.Append("# HELP ").Append(name).Append(' ').AppendLine(help);
        builder.Append("# TYPE ").Append(name).AppendLine(" counter");
        foreach (var row in rows.OrderBy(x => x.Key, StringComparer.Ordinal))
            builder.Append(name).Append('{').Append(labels(row.Key)).Append("} ")
                .AppendLine(row.Value.ToString(CultureInfo.InvariantCulture));
    }

    private static void AppendLabeledGauge(StringBuilder builder, string name, string help, IReadOnlyDictionary<string, double> rows, Func<string, string> labels)
    {
        builder.Append("# HELP ").Append(name).Append(' ').AppendLine(help);
        builder.Append("# TYPE ").Append(name).AppendLine(" gauge");
        foreach (var row in rows.OrderBy(x => x.Key, StringComparer.Ordinal))
            builder.Append(name).Append('{').Append(labels(row.Key)).Append("} ").AppendLine(Number(row.Value));
    }

    private static string Part(string[] parts, int index) => index < parts.Length ? parts[index] : "";

    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static string Escape(string value)
        => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);
}
