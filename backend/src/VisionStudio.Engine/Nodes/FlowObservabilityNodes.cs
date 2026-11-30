using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 流程内日志（flow.log，2026-10-26 · 缺口分析 P0-5）。
///
/// 此前流程里唯一能看到的东西是每个节点的 diagnostics 与运行报告，无法表达"这一轮用的是哪个配方""为什么走了 NG 分支"
/// 这类过程信息，排障只能靠事后猜。本节点把自定义日志同时送到两个出口：
/// 1. 宿主日志（Microsoft.Extensions.Logging）—— 落到运行实例的日志文件/控制台，带运行与节点标识；
/// 2. 本次运行报告（节点 Summary）—— 在画布追溯面板里按节点展开可见。
///
/// 刻意不做的事：
/// - 不做消息模板插值。拼字符串用 value.string，本节点只负责"把给定文本按级别记下来"，避免两套模板语法。
/// - 不因为消息为空而失败。日志属于观测手段，不应把产线跑停；空消息照记，便于排查"分支走到了但没内容"。
/// </summary>
public sealed class FlowLogNode(ILogger<FlowLogNode>? logger = null) : IVisionNodeExecutor
{
    public string Type => "flow.log";

    /// <summary>单条日志的字符上限，防止把整幅 OCR 文本或大 JSON 灌进日志。</summary>
    public const int MaxMessageLength = 4096;

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var (level, severity) = ReadLevel(node);
        // 端口优先：允许把上一步算出来的文本直接接到日志，而不是复制成参数。
        var message = context.TryGetValue("message", out var connected)
            ? connected.Require<string>("message")
            : node.GetString("message", string.Empty);
        if (message.Length > MaxMessageLength)
            throw new InvalidOperationException($"flow.log message exceeds {MaxMessageLength} characters; shorten it or pass a summary instead of full payloads.");

        var stationId = ReadContextValue(context, node, "stationId");
        var batchId = ReadContextValue(context, node, "batchId");
        var measurement = ReadContextValue(context, node, "measurement");
        var redactSensitive = node.GetBool("redactSensitive", true);
        if (redactSensitive)
        {
            message = SecretRedaction.Redact(message);
            stationId = SecretRedaction.Redact(stationId);
            batchId = SecretRedaction.Redact(batchId);
            measurement = SecretRedaction.Redact(measurement);
        }

        var sampleEvery = node.GetInt("sampleEvery", 1);
        if (sampleEvery is < 1 or > 1_000_000)
            throw new InvalidOperationException("flow.log sampleEvery must be within 1..1000000.");
        // 循环内按迭代号采样；warning/error 永远保留，避免把异常样本采没。
        var sampledOut = sampleEvery > 1 && context.LoopIteration is { } loopIteration &&
                         loopIteration % sampleEvery != 0 && severity < 2;
        var reportRecorded = !sampledOut;
        var hostLogWritten = false;
        var droppedCount = sampledOut ? 1 : 0;
        string? loggerError = null;
        // 宿主日志：级别映射到 ILogger；logger 失败不得中断检测流程，只降级为宿主写入=false。
        if (!sampledOut && logger is { } host)
        {
            var hostLevel = severity switch
            {
                0 => LogLevel.Debug,
                1 => LogLevel.Information,
                2 => LogLevel.Warning,
                _ => LogLevel.Error
            };
            try
            {
                host.Log(hostLevel, "flow.log [{NodeId}] {Message}", node.Id, message);
                hostLogWritten = true;
            }
            catch (Exception ex)
            {
                loggerError = SecretRedaction.Redact(ex.Message);
            }
        }
        // Legacy `logged` means the entry exists in the run report; hostLogWritten is the separate
        // proof that ILogger actually accepted it.
        var logged = reportRecorded;

        var diagnostics = CoordinateValidation.Diagnostics(
            Type,
            ("level", level),
            ("severity", severity),
            ("charCount", message.Length),
            ("message", Clip(message)),
            ("runId", context.RunId),
            ("nodeId", node.Id),
            ("stationId", stationId),
            ("batchId", batchId),
            ("measurement", measurement),
            ("redactSensitive", redactSensitive),
            ("sampleEvery", sampleEvery),
            ("loopIteration", context.LoopIteration),
            ("sampledOut", sampledOut),
            ("droppedCount", droppedCount),
            ("hostLogger", logger is not null),
            ("hostLogWritten", hostLogWritten),
            ("reportRecorded", reportRecorded),
            ("logged", logged),
            ("loggerError", loggerError));

        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["message"] = VisionValue.String(message),
                ["level"] = VisionValue.String(level),
                ["severity"] = VisionValue.Integer(severity),
                ["logged"] = VisionValue.Boolean(logged),
                ["hostLogWritten"] = VisionValue.Boolean(hostLogWritten),
                ["reportRecorded"] = VisionValue.Boolean(reportRecorded),
                ["droppedCount"] = VisionValue.Integer(droppedCount),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>
            {
                ["level"] = level,
                ["severity"] = severity,
                ["message"] = Clip(message),
                ["charCount"] = message.Length,
                ["runId"] = context.RunId,
                ["nodeId"] = node.Id,
                ["stationId"] = stationId,
                ["batchId"] = batchId,
                ["measurement"] = measurement,
                ["logged"] = logged,
                ["hostLogWritten"] = hostLogWritten,
                ["reportRecorded"] = reportRecorded,
                ["droppedCount"] = droppedCount,
                ["sampleEvery"] = sampleEvery,
                ["loopIteration"] = context.LoopIteration,
                ["loggerError"] = loggerError,
                ["diagnostics"] = diagnostics
            }));
    }

    private static string ReadContextValue(NodeExecutionContext context, NodeDefinition node, string name)
        => context.TryGetValue(name, out var connected)
            ? connected.Require<string>(name)
            : node.GetString(name, string.Empty);

    /// <summary>严格解析级别：接受 debug/info/warning（含 warn 别名）/error，拼错时明确失败而不是默认成 info。</summary>
    private static (string Level, int Severity) ReadLevel(NodeDefinition node)
    {
        var raw = node.GetString("level", "info").Trim().ToLowerInvariant();
        return raw switch
        {
            "debug" => ("debug", 0),
            "info" => ("info", 1),
            "warning" or "warn" => ("warning", 2),
            "error" => ("error", 3),
            _ => throw new InvalidOperationException($"flow.log level '{raw}' is not supported; use debug, info, warning or error.")
        };
    }

    private static string Clip(string text) => text.Length <= 200 ? text : text[..200] + "…";
}

/// <summary>
/// Shared secret masking for everything that reaches logs, run reports or observers.
/// Masking only values keeps key names visible for troubleshooting.
/// </summary>
internal static class SecretRedaction
{
    private static readonly Regex SensitivePair = new(
        @"(?i)\b(password|passwd|pwd|token|secret|authorization|api[_-]?key|access[_-]?key)\b(\s*[:=]\s*)([^\s,;&]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex BearerToken = new(
        @"(?i)\b(bearer)\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex BasicToken = new(
        @"(?i)\b(basic)\s+[A-Za-z0-9+/]+=*", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex UrlUserInfo = new(
        @"(?i)(https?://)[^/\s@]+@", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SensitiveQuery = new(
        @"(?i)([?&](?:token|access_token|api[_-]?key|key|secret|signature|sig|password)=)[^&\s]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SmtpPassword = new(
        @"(?i)\b(smtp[_-]?(?:password|passwd|pwd))\b(\s*[:=]\s*)([^\s,;&]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string Redact(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        text = UrlUserInfo.Replace(text, "$1***:***@");
        text = BearerToken.Replace(text, "$1 ***");
        text = BasicToken.Replace(text, "$1 ***");
        text = SensitiveQuery.Replace(text, "$1***");
        text = SmtpPassword.Replace(text, match => match.Groups[1].Value + match.Groups[2].Value + "***");
        return SensitivePair.Replace(text, match => match.Groups[1].Value + match.Groups[2].Value + "***");
    }
}

/// <summary>
/// 主动失败（flow.fail，2026-10-26 · 缺口分析 P0-5）。
///
/// 语义：**终止整次运行**并把消息作为失败原因抛出，不是"判 NG"。判 NG 用 flow.result（不中断，可继续执行后续留证/上传）。
///
/// 为什么是抛异常而不是置标志位：
/// - 运行器已经把节点异常统一收敛成"失败报告 + 运行结果 Error"，抛异常即可得到正确的用户可见消息与追溯；
/// - 不需要给运行结果新增字段，也不改变既有失败路径。
///
/// 已知边界：flow.try 的执行体只接受可流水线化的确定性内置节点（ValidateTryBody），
/// 因此 flow.fail 不能放进 try 体里去走错误分支——需要"可恢复的错误"时，应当在 try 体里用会失败的测量/判定节点，
/// 或直接用 flow.result 表达 NG。
/// </summary>
public sealed class FlowFailNode : IVisionNodeExecutor
{
    public string Type => "flow.fail";

    public const int MaxMessageLength = IntentionalWorkflowFailureException.MaxMessageLength;
    public const int MaxCodeLength = IntentionalWorkflowFailureException.MaxCodeLength;
    public const int MaxDetailsBytes = IntentionalWorkflowFailureException.MaxDetailsBytes;

    /// <summary>失败码只允许稳定字符集：换行/空格/控制字符会让监控无法按码分组。</summary>
    private static readonly Regex CodePattern = new("^[A-Za-z][A-Za-z0-9_.:-]*$", RegexOptions.CultureInvariant);

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var code = node.GetString("code", "NODE_FAILURE").Trim();
        if (code.Length == 0) throw new InvalidOperationException("flow.fail code must not be empty.");
        if (code.Length > MaxCodeLength)
            throw new InvalidOperationException($"flow.fail code must be at most {MaxCodeLength} characters.");
        if (!CodePattern.IsMatch(code))
            throw new InvalidOperationException("flow.fail code must start with a letter and contain only letters, digits, '_', '.', ':' or '-'.");

        var message = context.TryGetValue("message", out var connected)
            ? connected.Require<string>("message")
            : node.GetString("message", "Workflow stopped by flow.fail.");
        if (message.Length > MaxMessageLength)
            throw new InvalidOperationException($"flow.fail message must be at most {MaxMessageLength} characters.");
        message = Sanitize(message);
        if (message.Length == 0) message = "Workflow stopped by flow.fail.";
        // Failure text reaches reports/observers verbatim; mask credentials without changing the failure code.
        message = SecretRedaction.Redact(message);

        var details = ReadDetails(context, node);
        if (details is not null) details = SecretRedaction.Redact(details);

        // 抛出前不写任何输出：运行器把它记成失败节点，并把 intentional/failureCode 写进运行报表。
        throw new IntentionalWorkflowFailureException(code, $"[{code}] {message}", details);
    }

    /// <summary>保留换行与制表符，其余 C0/DEL 控制字符替换为空格，避免把终端转义序列写进日志与报表。</summary>
    private static string Sanitize(string message)
    {
        var builder = new StringBuilder(message.Length);
        foreach (var ch in message)
        {
            if (ch is '\n' or '\t') builder.Append(ch);
            else if (char.IsControl(ch)) builder.Append(' ');
            else builder.Append(ch);
        }
        return builder.ToString().Trim();
    }

    /// <summary>可选上下文：端口优先，其次参数；必须是 JSON 对象且不超过 8 KiB，防止错误日志被无限放大。</summary>
    private static string? ReadDetails(NodeExecutionContext context, NodeDefinition node)
    {
        var json = context.TryGetValue("details", out var value)
            ? value.Require<string>("details")
            : node.GetString("detailsJson", string.Empty);
        if (string.IsNullOrWhiteSpace(json)) return null;
        if (Encoding.UTF8.GetByteCount(json) > MaxDetailsBytes)
            throw new InvalidOperationException($"flow.fail details must be at most {MaxDetailsBytes} UTF-8 bytes.");
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("flow.fail details must be a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"flow.fail details is not valid JSON: {ex.Message}", ex);
        }
        return json;
    }
}