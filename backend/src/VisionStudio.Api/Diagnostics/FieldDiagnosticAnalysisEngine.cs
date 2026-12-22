using System.Globalization;
using System.Text.Json.Nodes;

namespace VisionStudio.Api.Diagnostics;

/// <summary>
/// 现场诊断包的规则分析器。
///
/// 这里刻意不调用大模型：导出发生在客户现场、网络常常不可用，而"漏检是因为光照"这类
/// 结论一旦由模型猜出来，工程师会当成实测证据。规则引擎只把包内已有的数字组织成线索，
/// 每条线索都带证据字段；没有证据就不写结论。GeneratedBy 明确标为 rules-v1。
/// </summary>
public static class FieldDiagnosticAnalysisEngine
{
    public static FieldDiagnosticAnalysis Analyze(JsonObject package, FieldDiagnosticPackageRequest request)
    {
        var findings = new List<FieldDiagnosticFinding>();
        var now = DateTimeOffset.Now;
        var window = request.WindowMinutes > 0 ? now.AddMinutes(-request.WindowMinutes) : (DateTimeOffset?)null;

        AddHealthFindings(package, findings);
        AddTraceFindings(package, window, findings);
        AddAlarmFindings(package, window, findings);
        AddCameraFindings(package, findings);
        AddNodeFindings(package, findings);
        AddAssetFindings(package, findings);

        if (findings.Count == 0)
            findings.Add(new FieldDiagnosticFinding("Info", "Environment", "包内证据未显示异常",
                "健康状态、追溯、报警、相机与节点耗时均未触发规则阈值。",
                "若现场现象仍存在，请勾选包含图片并扩大回溯窗口后重新导出。"));

        var critical = findings.Count(item => item.Severity == "Critical");
        var warning = findings.Count(item => item.Severity == "Warning");
        var summary = critical > 0
            ? $"发现 {critical} 项严重线索、{warning} 项警告，建议先看 Critical 条目。"
            : warning > 0
                ? $"发现 {warning} 项警告，未发现严重线索。"
                : "未发现触发规则的异常；结论仅供排查起点，不等于设备健康证明。";

        return new FieldDiagnosticAnalysis("rules-v1", summary, findings);
    }

    private static void AddHealthFindings(JsonObject package, List<FieldDiagnosticFinding> findings)
    {
        if (!TryObject(package, "SystemInfo", out var system)) return;
        if (!TryObject(system!, "health", out var health)) return;

        var status = Text(health!, "status");
        if (string.Equals(status, "unhealthy", StringComparison.OrdinalIgnoreCase))
            findings.Add(new FieldDiagnosticFinding("Critical", "Environment", "主机健康检查为 unhealthy",
                $"status={status}；degradedReasons={Join(health!, "degradedReasons")}",
                "先按 /api/health 的 degradedReasons 逐项恢复，再复查生产运行。"));
        else if (string.Equals(status, "degraded", StringComparison.OrdinalIgnoreCase))
            findings.Add(new FieldDiagnosticFinding("Warning", "Environment", "主机处于降级状态",
                $"degradedReasons={Join(health!, "degradedReasons")}",
                "对照降级原因检查依赖服务；否则偶发停机时缺少明确的健康信号。"));

        if (TryObject(health!, "logging", out var logging) && Number(logging!, "writeFailures") > 0)
            findings.Add(new FieldDiagnosticFinding("Warning", "Environment", "日志写入出现失败",
                $"writeFailures={Number(logging!, "writeFailures")}, droppedEntries={Number(logging!, "droppedEntries")}",
                "检查数据目录剩余空间与日志目录权限；写失败期间的事件无法通过日志复盘。"));

        if (TryObject(health!, "audit", out var audit) && Number(audit!, "persistFailures") > 0)
            findings.Add(new FieldDiagnosticFinding("Warning", "Environment", "审计落盘出现失败",
                $"persistFailures={Number(audit!, "persistFailures")}, pendingEvents={Number(audit!, "pendingEvents")}",
                "确认审计数据库可写；关键操作在失败期间可能没有留痕。"));
    }

    private static void AddTraceFindings(JsonObject package, DateTimeOffset? window, List<FieldDiagnosticFinding> findings)
    {
        var records = Array(package, "ExecutionTrace", "records");
        var visible = records.Where(item => item is JsonObject obj && InWindow(obj, window)).OfType<JsonObject>().ToArray();
        if (visible.Length == 0) return;

        var ng = visible.Count(item => string.Equals(Text(item, "disposition"), "NG", StringComparison.OrdinalIgnoreCase));
        var errors = visible.Count(item => string.Equals(Text(item, "disposition"), "Error", StringComparison.OrdinalIgnoreCase));
        var rate = (double)(ng + errors) / visible.Length;
        if (rate >= 0.2)
            findings.Add(new FieldDiagnosticFinding(rate >= 0.5 ? "Critical" : "Warning", "Production",
                "回溯窗口内不良率偏高",
                $"样本={visible.Length}, NG={ng}, Error={errors}, 不良率={rate:P1}",
                "先对照 FailedImages 与 MeasurementResults 确认是同一缺陷类型，再调参数；不要只凭总量改阈值。"));

        var versions = visible.Select(item => Text(item, "jobVersion")).Where(value => !string.IsNullOrWhiteSpace(value)).Distinct().ToArray();
        if (versions.Length > 1)
            findings.Add(new FieldDiagnosticFinding("Warning", "Workflow", "窗口内出现多个配方版本",
                $"jobVersion={string.Join(", ", versions)}",
                "按版本分别统计；混版本的不良率不能用来评价单次参数变更。"));
    }

    private static void AddAlarmFindings(JsonObject package, DateTimeOffset? window, List<FieldDiagnosticFinding> findings)
    {
        var records = Array(package, "AlarmHistory", "records");
        var active = records.Where(item => item is JsonObject obj && InWindow(obj, window)).OfType<JsonObject>()
            .Where(item => Bool(item, "active")).ToArray();
        if (active.Length == 0) return;
        var critical = active.Where(item => IsCriticalSeverity(item)).ToArray();
        findings.Add(new FieldDiagnosticFinding(critical.Length > 0 ? "Critical" : "Warning", "Production",
            "窗口内存在未恢复报警",
            $"active={active.Length}, critical={critical.Length}, latest={Join(active.First(), "message")}",
            "按 AlarmHistory 的时间戳回放 ExecutionTrace 与 Logs，先确认报警是否由同一个 RunId 触发。"));
    }

    private static void AddCameraFindings(JsonObject package, List<FieldDiagnosticFinding> findings)
    {
        if (!TryObject(package, "Performance", out var performance)) return;
        var failures = Array(performance!, "cameraSdk");
        var total = failures.Sum(item => item is JsonObject obj ? Number(obj, "failures") : 0);
        if (total > 0)
        {
            var worst = failures.OfType<JsonObject>().OrderByDescending(item => Number(item, "failures")).First();
            findings.Add(new FieldDiagnosticFinding("Warning", "Camera", "相机 SDK 存在静默失败计数",
                $"driver={Text(worst, "driver")}, operation={Text(worst, "operation")}, failures={Number(worst, "failures")}, lastError={Text(worst, "lastError")}",
                "核对相机供电/网线/SDK 版本；清理与能力探测失败不会中断采集，但会累积成偶发掉线。"));
        }

        if (!TryObject(package, "CameraStatus", out var cameras)) return;
        var devices = Array(cameras!, "cameras");
        var disconnected = devices.OfType<JsonObject>().Where(item =>
        {
            var state = Text(item, "state");
            return state.Contains("Offline", StringComparison.OrdinalIgnoreCase)
                || state.Contains("Faulted", StringComparison.OrdinalIgnoreCase)
                || state.Contains("Closed", StringComparison.OrdinalIgnoreCase);
        }).ToArray();
        if (disconnected.Length > 0)
            findings.Add(new FieldDiagnosticFinding("Warning", "Camera", "存在未连接的相机配置",
                $"count={disconnected.Length}, ids={string.Join(", ", disconnected.Select(item => Text(item, "id")))}",
                "确认设备是否已上电、IP 是否与当前网段一致；未连接相机的截图不能作为判定依据。"));
    }

    private static void AddNodeFindings(JsonObject package, List<FieldDiagnosticFinding> findings)
    {
        if (!TryObject(package, "Performance", out var performance) || !TryObject(performance!, "nodeSpans", out var spans)) return;
        var recent = Array(spans!, "recent");
        var failed = recent.OfType<JsonObject>().Where(item =>
            Text(item, "status").Contains("Error", StringComparison.OrdinalIgnoreCase)
            || Bool(item, "timedOut")).ToArray();
        if (failed.Length > 0)
        {
            var node = failed.GroupBy(item => Text(item, "nodeType")).OrderByDescending(group => group.Count()).First();
            findings.Add(new FieldDiagnosticFinding("Warning", "Algorithm", "节点执行出现失败",
                $"failed={failed.Length}, mostFrequent={node.Key}({node.Count()})",
                "用 node-spans 里的最新一次执行参数复现；失败节点的输出不应参与放行判定。"));
        }

        var durations = Array(performance!, "nodeDurations");
        var slow = durations.OfType<JsonObject>()
            .Where(item => Number(item, "p95Ms") > 100)
            .OrderByDescending(item => Number(item, "p95Ms")).FirstOrDefault();
        if (slow is not null)
            findings.Add(new FieldDiagnosticFinding("Info", "Algorithm", "存在 P95 超过 100ms 的节点",
                $"nodeType={Text(slow, "nodeType")}, p95Ms={Number(slow, "p95Ms")}, samples={Number(slow, "samples")}",
                "结合节拍要求判断是否需要优化；单次慢执行不等于节拍不达标。"));
    }

    private static void AddAssetFindings(JsonObject package, List<FieldDiagnosticFinding> findings)
    {
        var assets = Array(package, "SystemInfo", "assets");
        var unhealthy = assets.OfType<JsonObject>()
            .Where(item => Text(item, "state").Contains("unhealthy", StringComparison.OrdinalIgnoreCase)
                        || Text(item, "state").Contains("degraded", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (unhealthy.Length == 0) return;
        findings.Add(new FieldDiagnosticFinding("Warning", "Environment", "存在不健康资产",
            string.Join("；", unhealthy.Select(item => $"{Text(item, "kind")}/{Text(item, "id")}={Text(item, "state")}")),
            "打开诊断中心的资产明细查看最近一次事件，再决定是否停机检修。"));
    }

    private static bool InWindow(JsonObject item, DateTimeOffset? window)
    {
        if (window is null) return true;
        foreach (var key in new[] { "startedAt", "raisedAt", "timestamp", "at", "createdAt", "modifiedAt", "lastFailureAt" })
        {
            if (item[key]?.ToString() is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var value))
                return value >= window.Value;
        }
        // 没有时间戳的证据不能证明属于窗口，宁可不计入统计，也不在报告里冒充窗口内样本。
        return false;
    }

    private static bool IsCriticalSeverity(JsonObject item)
    {
        var severity = Text(item, "severity");
        return severity.Contains("critical", StringComparison.OrdinalIgnoreCase)
            || severity.Contains("fatal", StringComparison.OrdinalIgnoreCase)
            || severity.Contains("严重", StringComparison.Ordinal);
    }

    private static bool TryObject(JsonObject root, string name, out JsonObject? value)
    {
        value = root[name] as JsonObject;
        return value is not null;
    }

    private static JsonArray Array(JsonObject root, string name)
        => root[name] as JsonArray ?? [];

    private static JsonArray Array(JsonObject root, string section, string name)
        => root[section] is JsonObject obj && obj[name] is JsonArray array ? array : [];

    private static string Text(JsonObject obj, string name)
        => obj.TryGetPropertyValue(name, out var node) && node is not null ? node.ToString() : string.Empty;

    private static double Number(JsonObject obj, string name)
        => obj.TryGetPropertyValue(name, out var node) && node is not null
           && double.TryParse(node.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var value)
            ? value : 0;

    private static bool Bool(JsonObject obj, string name)
        => obj.TryGetPropertyValue(name, out var node) && node is not null
           && bool.TryParse(node.ToString(), out var value) && value;

    private static string Join(JsonObject obj, string name)
        => obj[name] is JsonArray array ? string.Join(", ", array.Select(item => item?.ToString() ?? string.Empty)) : string.Empty;
}
