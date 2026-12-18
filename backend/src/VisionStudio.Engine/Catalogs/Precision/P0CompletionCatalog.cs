using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

/// <summary>
/// P0 补全批次的目录条目（2026-10-27）：JSON 组包/解析、表格读入、告警通知、跨轮计数。
/// 这四个缺口此前都必须靠 script.csharp 或上位机另写服务绕过。
/// </summary>
internal static class P0CompletionCatalog
{
    private static readonly PortDescriptor Exec = new("exec", VisionDataType.Control);
    private static readonly PortDescriptor Next = new("next", VisionDataType.Control);

    internal static readonly IReadOnlyList<NodeCatalogItem> Items =
    [
        new("value.jsonBuild", "Build JSON", "Value",
            [Exec, new("a", VisionDataType.Any, Required: false), new("b", VisionDataType.Any, Required: false),
             new("c", VisionDataType.Any, Required: false), new("d", VisionDataType.Any, Required: false),
             new("e", VisionDataType.Any, Required: false), new("f", VisionDataType.Any, Required: false)],
            [
                new("json", VisionDataType.String), new("document", VisionDataType.Json, Required: false),
                new("fieldCount", VisionDataType.Integer),
                new("bytes", VisionDataType.Integer), new("diagnostics", VisionDataType.String), Next
            ],
            [
                new("keys", "Field Keys", "text", "sn,result,x,y,z,ts", Group: "Fields",
                    Description: "Comma-separated key names in port order: the first key names a, the second b, and so on. Empty or '-' skips that port. Ignored in array mode."),
                new("mode", "Output Shape", "select", "object", Group: "Fields", Options:
                [
                    new("Object (key: value)", "object"),
                    new("Array (values in port order)", "array")
                ], Description: "Object is what MES/HTTP endpoints expect. Array keeps the order and drops the keys, which is handy for positional protocols."),
                new("pretty", "Pretty Print", "boolean", false, Group: "Fields",
                    Description: "Indent the JSON for logs and reports. Leave off for transport: every space costs bytes on a line running 60 parts per minute."),
                new("emptyPolicy", "Array Empty Policy", "select", "compact", Group: "Fields", VisibleWhen: new("mode", ["array"]), Options: [new("Compact", "compact"), new("Preserve null slots", "preserveNull")], Description: "compact omits unconnected ports; preserveNull emits null placeholders so fieldCount equals the six-slot array length."),
                new("maxBytes", "Maximum Payload", "number", 65536, 64, 4194304, 1024, Group: "Limits",
                    Description: "Hard cap on the produced UTF-8 payload. Exceeding it fails instead of sending a truncated packet that the receiver will reject later."),
            ],
            "Pack up to six scalar values into one JSON document. Wire: a..f -> json/document/fieldCount/bytes. Number, integer, boolean, text, StringList and Json are packed with their own JSON type; images, regions and detection lists are rejected so a payload never silently becomes a wall of internal fields. Duplicate or over-long keys fail. Use it for the classic 'SN + OK/NG + X/Y + timestamp' message that device.writeVisionResult cannot express. json is the UTF-8 text for HTTP/MES; document is the same payload as a typed Json for chaining into value.jsonParse without re-serializing. For nested objects chain value.jsonParse/jsonBuild or script.csharp.",
            "builtin", new VisionToolCapabilities(SupportsRoi: false, EmitsOverlay: false, Deterministic: true),
            Actions: []),

        new("value.jsonParse", "Parse JSON", "Value",
            [Exec, new("document", VisionDataType.Json, Required: false), new("json", VisionDataType.String, Required: false)],
            [
                new("found", VisionDataType.Boolean), new("valid", VisionDataType.Boolean),
                new("value", VisionDataType.Any, Required: false),
                new("document", VisionDataType.Json, Required: false),
                new("texts", VisionDataType.StringList, Required: false),
                new("number", VisionDataType.Double, Required: false),
                new("text", VisionDataType.String, Required: false),
                new("boolean", VisionDataType.Boolean, Required: false),
                new("kind", VisionDataType.String), new("count", VisionDataType.Integer, Required: false),
                new("errorCode", VisionDataType.String), new("diagnostics", VisionDataType.String), Next
            ],
            [
                new("json", "JSON Text", "textarea", "{}", Group: "Source",
                    Description: "Fallback payload when no source port is selected. A connected json port wins over this parameter.")
                    { OverriddenByPorts = ["json"] },
                new("source", "Data Source", "select", "auto", Group: "Source", Options: [new("Auto", "auto"), new("Typed document port", "document"), new("JSON text port", "json"), new("JSON parameter", "parameter")], Description: "auto fails when document and json are both connected; otherwise it prefers document, then json, then the parameter. Diagnostics record the actual source."),
                new("path", "Path", "text", "$", Group: "Source",
                    Description: "Dot path with optional [n] indexes, for example data.items[0].code. $ or empty reads the whole document. Wildcards and filters are not supported on purpose: an industrial response is read, not queried."),
                new("type", "Value Type", "select", "auto", Group: "Result", Options:
                [
                    new("Auto (keep the JSON type)", "auto"),
                    new("Number", "number"),
                    new("Text", "text"),
                    new("Boolean", "boolean")
                ], Description: "Auto returns text/number/boolean as-is and gives objects/arrays back as raw JSON text. Forced number/boolean conversion is invariant and full-string; type mismatch returns found=true, valid=false, errorCode=typeMismatch and no converted value. Null is never converted to zero or false."),
                new("required", "Require The Path", "boolean", true, Group: "Result",
                    Description: "When the path is missing: true fails the run (default, a silent null always explodes three nodes later); false returns found=false for flow.if to branch on."),
                new("maxBytes", "Maximum Payload", "number", 1048576, 64, 16777216, 1024, Group: "Result",
                    Description: "Reject oversized payloads before parsing. A 100 MB HTML error page should not become a JSON parse attempt."),
                new("maxDepth", "Maximum Nesting Depth", "number", 64, 1, 256, 1, Group: "Limits",
                    Description: "Maximum object/array nesting depth. Exceeding it terminates parsing with errorCode=maxDepthExceeded."),
                new("duplicatePropertyPolicy", "Duplicate Property Policy", "select", "fail", Group: "Result",
                    Options: [new("Fail", "fail"), new("Keep First", "first"), new("Keep Last", "last")],
                    Description: "How repeated object property names are handled. fail terminates parsing with errorCode=duplicateKey; first/last select that occurrence."),
            ],
            "Read one field out of a JSON response. Wire: document (typed) or json (text) -> found/value/document/texts/number/text/boolean/kind/count. Path syntax is $.a.b[0].c; objects and arrays come back as raw JSON text plus a typed Json document, arrays of strings also produce a StringList on texts, so a second node can drill further without re-parsing text. Missing paths fail by default, and forcing a type that the value cannot represent also fails instead of returning null. Failures: empty input, invalid JSON, payload above maxBytes, nesting above maxDepth, or duplicate keys under the fail policy.",
            "builtin", new VisionToolCapabilities(SupportsRoi: false, EmitsOverlay: false, Deterministic: true),
            Actions: []),

        new("device.readTable", "Read Table Row", "Device",
            [Exec, new("path", VisionDataType.String, Required: false),
             new("sequence", VisionDataType.Integer, Required: false)],
            [
                new("found", VisionDataType.Boolean), new("index", VisionDataType.Integer),
                new("total", VisionDataType.Integer), new("generation", VisionDataType.Integer), new("exhausted", VisionDataType.Boolean), new("cellCount", VisionDataType.Integer),
                new("header", VisionDataType.String), new("columnsJson", VisionDataType.String),
                new("row", VisionDataType.String), new("rowJson", VisionDataType.String),
                new("rowValues", VisionDataType.StringList, Required: false),
                new("table", VisionDataType.Table, Required: false),
                new("rowObjectJson", VisionDataType.String, Required: false),
                new("diagnostics", VisionDataType.String), Next
            ],
            [
                new("path", "Table File", "text", string.Empty, Group: "Source",
                    Description: "CSV/TSV file to read, relative to an authorized read root. Reads go through the host IReplayInputResolver, so arbitrary paths are rejected.")
                    { OverriddenByPorts = ["path"] },
                new("delimiter", "Delimiter", "select", "auto", Group: "Source", Options:
                [
                    new("Auto (from the header line)", "auto"),
                    new("Comma", "comma"),
                    new("Tab", "tab"),
                    new("Semicolon", "semicolon"),
                    new("Pipe", "pipe")
                ], Description: "Auto counts each candidate in the first line and keeps the widest split. Set it explicitly when a column legitimately contains commas in quotes."),
                new("encoding", "Encoding", "select", "utf8", Group: "Source", Options:
                [
                    new("UTF-8 (with BOM detection)", "utf8"),
                    new("GB18030 (Excel China default)", "gb18030"),
                    new("Latin-1", "latin1")
                ], Description: "Excel on a Chinese Windows saves CSV as GBK; read it as gb18030 or the SN column comes back as mojibake."),
                new("hasHeader", "First Row Is Header", "boolean", true, Group: "Source",
                    Description: "When on, row 0 becomes the column names and is excluded from the data rows; rowObjectJson is only produced when the header width matches the row width."),
                new("index", "Row Index", "number", 0, 0, 1000000, 1, Group: "Selection",
                    Description: "0-based data row to read when no sequence input is connected. Connect sequence to drive one row per part."),
                new("wrap", "Wrap Around (legacy)", "boolean", false, Group: "Selection",
                    Description: "Legacy switch used when wrapMode=auto: off means no wrapping; on means a single-pass automatic cursor, or a true cycle when sequence is connected."),
                new("wrapMode", "Cursor Mode", "select", "auto", Group: "Selection", Options:
                [
                    new("Auto (legacy wrap flag)", "auto"),
                    new("Off (explicit index only)", "off"),
                    new("Single pass (stop when exhausted)", "singlePass"),
                    new("Cycle (wrap and count generations)", "cycle")
                ], Description: "Unifies cursor semantics. singlePass advances an automatic cursor once, then returns table-exhausted-reset-required until reset; cycle wraps continuously and increments generation per pass. Explicit sequence input wraps only in cycle mode and fails in off/singlePass mode."),
                new("maxRows", "Maximum Rows", "number", 100000, 1, 1000000, 1000, Group: "Limits",
                    Description: "Refuse tables above this many rows instead of silently truncating the list the line is indexing into."),
                new("maxMegabytes", "Maximum File Size", "number", 16, 1, 512, 1, Unit: "MB", Group: "Limits",
                    Description: "Refuse files above this size before reading. A production table is kilobytes; a runaway log should not be swallowed as a table."),
            ],
            "Read one data row out of a CSV/TSV table so the flow can be driven by a work order list (one SN per part). Wire: path + optional sequence -> row/rowJson/rowValues/rowObjectJson plus index/total/generation for loop control; the full parsed table is also published as a typed Table on the table port. Parsing follows RFC4180 quoting including newlines inside quoted fields, empty lines are skipped, and the parsed table is cached by (path, mtime, size, encoding, delimiter) so a batch run parses the file once. Reading requires host authorization (IReplayInputResolver). wrapMode=off/singlePass fail an out-of-range index with found=false; cycle wraps and increments generation per pass, while singlePass stops with table-exhausted-reset-required until reset. Deterministic=false: the file may change between runs.",
            "builtin", new VisionToolCapabilities(SupportsRoi: false, EmitsOverlay: false, Deterministic: false),
            Actions: [], Resources: [new("file", "path")]),

        new("output.notify", "Send Notification", "Output",
            [Exec, new("message", VisionDataType.String, Required: false),
             new("value", VisionDataType.Any, Required: false),
             new("url", VisionDataType.String, Required: false),
             new("notificationId", VisionDataType.String, Required: false)],
            [
                new("delivered", VisionDataType.Boolean), new("attempts", VisionDataType.Integer),
                new("truncated", VisionDataType.Boolean), new("statusCode", VisionDataType.Integer, Required: false),
                new("responseBody", VisionDataType.String, Required: false),
                new("notificationId", VisionDataType.String, Required: false),
                new("deduplicated", VisionDataType.Boolean, Required: false),
                new("responseTruncated", VisionDataType.Boolean, Required: false),
                new("diagnostics", VisionDataType.String), Next
            
                ,new("failureKind", VisionDataType.String, Required: false),],
            [
                new("channel", "Channel", "select", "webhook", Group: "Channel", Options:
                [
                    new("Webhook (structured JSON POST)", "webhook"),
                    new("WeCom group robot (text)", "wecom"),
                    new("SMTP mail", "smtp")
                ], Description: "Webhook for MES or your own alarm platform, WeCom for the on-call group chat, SMTP when quality or maintenance needs a written record."),
                new("url", "Webhook URL", "text", string.Empty, Group: "Channel",
                    VisibleWhen: new("channel", ["webhook", "wecom"]),
                    Description: "Absolute http/https endpoint; other protocols are rejected. A connected url port overrides it. Prefer a server-side credentialRef for URLs that contain a token: the recipe then stores only the credential name. URL tokens and user-info are redacted from diagnostics, response bodies and failures."),
                new("credentialRef", "Server Credential", "text", string.Empty, Group: "Channel",
                    Description: "Name of a host-owned notification credential. Webhook/WeCom credentials supply the URL; SMTP credentials supply user and password. The recipe, exports and API reads never contain the secret. Missing credentials fail closed."),
                new("allowInlineUrlCredential", "Allow Inline URL Token", "boolean", false, Group: "Channel",
                    VisibleWhen: new("channel", ["webhook", "wecom"]),
                    Description: "Off by default: a URL with user-info or a token-like query value (key, token, api_key, signature, ...) is rejected unless it comes from credentialRef. Enable only for an audited legacy endpoint."),
                new("subject", "Subject", "text", "VisionStudio alarm", Group: "Message",
                    Description: "First line of the notification and the mail subject. Keep it short: the on-call engineer reads the subject on a lock screen."),
                // 2026-10-29：执行器一直在读这个键（BuildBody 里写进 webhook JSON 的 source 字段），
                // 但目录从未声明——参数面板看不到、也没法配，属于"能用但不可发现"的漂移。
                new("source", "Source Tag", "text", string.Empty, Group: "Message",
                    Description: "Optional tag echoed into the webhook JSON as 'source' so the receiving alarm platform can filter by line, station or product. Webhook channel only; WeCom and SMTP ignore it."),
                new("message", "Message", "textarea", string.Empty, Group: "Message",
                    Description: "Body text. A connected message port overrides it. Empty body plus a value input still sends the serialized value.")
                    { OverriddenByPorts = ["message"] },
                new("failOnError", "Fail When Undelivered", "boolean", true, Group: "Delivery",
                    Description: "Fail the run when the notification cannot be delivered (default). Silent success makes 'the alarm was sent' a false claim that only surfaces during the post-mortem."),
                new("timeoutMs", "Timeout", "number", 5000, 200, 120000, 100, Unit: "ms", Group: "Delivery",
                    Description: "Per-attempt timeout. A notification must never hold the line: keep it well below the takt time."),
                new("retries", "Retries", "number", 1, 0, 5, 1, Group: "Delivery",
                    Description: "Extra attempts for recoverable failures only (timeout, connection error, 5xx). 4xx is a configuration error and never retried."),
                new("retryPolicy", "Retry Policy", "select", "none", Options: [new("None", "none"), new("Once", "once"), new("Backoff", "backoff")], Internal: true,
                    Description: "Fallback retry policy used when retries is not explicitly configured."),
                new("retryDelayMs", "Retry Delay", "number", 500, 0, 10000, 100, Unit: "ms", Group: "Delivery",
                    Description: "Wait between attempts so a briefly unavailable endpoint has time to come back."),
                new("maxPayloadBytes", "Maximum Payload", "number", 32768, 256, 1048576, 1024, Group: "Delivery",
                    Description: "Reject oversized notifications before sending. WeCom text is additionally capped at 2048 bytes and truncated with truncated=true."),
                new("maxResponseBytes", "Maximum Response", "number", 65536, 256, 1048576, 1024, Group: "Delivery",
                    Description: "Read at most this many response bytes; a larger remote response is truncated with responseTruncated=true instead of being buffered without bound."),
                new("notificationId", "Notification ID", "text", string.Empty, Group: "Delivery",
                    Description: "Stable per-alert id sent as X-Notification-Id and in the webhook JSON, so the receiver can deduplicate an alert delivered despite a timed-out response. A wired notificationId takes precedence. When deduplicate is on, an explicit id already delivered by this host process is skipped with deduplicated=true.") { OverriddenByPorts = ["notificationId"] },
                new("deduplicate", "Deduplicate Delivered", "boolean", true, Group: "Delivery",
                    Description: "Skip an explicit notificationId that this host process already delivered successfully (within one hour). Generated ids are always sent but never suppress a send."),
                new("allowPrivateNetwork", "Allow Private Network", "boolean", false, Group: "Delivery",
                    Description: "Off by default: webhook/WeCom/SMTP destinations that resolve to loopback, link-local, private, CGNAT or metadata addresses are rejected. Enable only for an audited isolated plant network."),
                new("smtpHost", "SMTP Host", "text", string.Empty, Group: "SMTP",
                    VisibleWhen: new("channel", ["smtp"]), Description: "Mail server host name or IP."),
                new("smtpPort", "SMTP Port", "number", 587, 1, 65535, 1, Group: "SMTP",
                    VisibleWhen: new("channel", ["smtp"]), Description: "Submission port: 587 with STARTTLS is the common default, 465 for implicit TLS."),
                new("smtpFrom", "From", "text", string.Empty, Group: "SMTP",
                    VisibleWhen: new("channel", ["smtp"]), Description: "Sender address. Many servers reject a From that does not match the authenticated account."),
                new("smtpTo", "To", "text", string.Empty, Group: "SMTP",
                    VisibleWhen: new("channel", ["smtp"]), Description: "Recipients separated by comma or semicolon."),
                new("smtpUser", "SMTP User", "text", string.Empty, Group: "SMTP",
                    VisibleWhen: new("channel", ["smtp"]), Description: "Login name. Leave empty only for an anonymous relay inside the plant network. A non-empty user requires credentialRef; plaintext passwords in the recipe are rejected."),
                new("smtpSsl", "SMTP TLS", "boolean", true, Group: "SMTP",
                    VisibleWhen: new("channel", ["smtp"]), Description: "Enable TLS. Turning it off requires allowInsecureSmtp=true and is rejected otherwise."),
                new("allowInsecureSmtp", "Allow Plaintext SMTP", "boolean", false, Group: "SMTP",
                    VisibleWhen: new("channel", ["smtp"]),
                    Description: "Explicit opt-in for smtpSsl=false. Plaintext SMTP exposes credentials and message content to the network; enable only for an audited local relay."),
            ],
            "Send an alarm out of the flow: Webhook (structured JSON POST), WeCom group robot (text message) or SMTP mail. Wire: optional message/value/url -> delivered/attempts/statusCode. A connected value is serialized into the webhook payload (images degrade to width/height). Only recoverable failures are retried; 4xx fails immediately. Undelivered notifications fail the run unless failOnError is off. Each alert carries a stable notificationId (header and webhook JSON) so retries can be deduplicated by the receiver; an explicit id already delivered by this process is skipped. Response bodies are read within maxResponseBytes and marked responseTruncated. Secrets come from a host-owned credentialRef, never from the recipe; missing credentials fail closed. Webhook/WeCom/SMTP destinations are egress-checked hop by hop (loopback/private/metadata denied unless allowPrivateNetwork), cross-host redirects are rejected, and SMTP TLS cannot be disabled without allowInsecureSmtp. URL credentials/tokens and credential-shaped values are redacted from diagnostics, response bodies and exceptions. This node declares an external side effect, so debug runs require approval. Failures: bad URL, missing credentials or SMTP fields, payload above maxPayloadBytes, or an undelivered message.",
            "builtin", new VisionToolCapabilities(SupportsRoi: false, EmitsOverlay: false, Deterministic: false, SupportsRunNode: false),
            Actions: [new(NodeActionKind.ExternalCall, NodeActionCompletion.Synchronous)]),

        new("value.counter", "Run Counter", "Value",
            [Exec, new("pass", VisionDataType.Boolean, Required: false),
             new("reset", VisionDataType.Boolean, Required: false),
             new("eventId", VisionDataType.String, Required: false) { RequiredWhen = new("durability", ["durable"]) }],
            [
                new("count", VisionDataType.Integer), new("total", VisionDataType.Integer),
                new("passCount", VisionDataType.Integer), new("failCount", VisionDataType.Integer),
                new("rate", VisionDataType.Double), new("reused", VisionDataType.Boolean), new("lastSnapshotCount", VisionDataType.Integer), new("snapshotPersisted", VisionDataType.Boolean),
                new("walPersisted", VisionDataType.Boolean), new("walSequence", VisionDataType.Integer), new("walError", VisionDataType.String), new("diagnostics", VisionDataType.String), Next
            ],
            [
                new("counterId", "Counter Id", "text", "counter", Group: "Counter",
                    Description: "Name of this counter inside its scope. Two nodes sharing the id share state, which is exactly how 'consecutive NG' and 'shift total' are wired on the same branch."),
                new("step", "Step", "number", 1, -1000000, 1000000, 1, Group: "Counter",
                    Description: "Added to count on every execution; use -1 for a remaining-parts countdown."),
                new("durability", "Persistence", "select", "snapshot", Group: "Counter",
                    Options: [new("Periodic Snapshot", "snapshot"), new("Snapshot + Write-Ahead Log", "wal"), new("Durable per Event", "durable")],
                    Description: "snapshot uses host periodic snapshots (up to one flush interval can be lost on power loss). wal appends each change to a write-ahead log and flushes it before updating memory, then snapshots compact the log; walPersisted/walSequence/walError report the result. durable commits each event ID atomically inside a workflow and counter ID; same-ID retries return the original result and a different operation fails with eventConflict. Debug runs preview durable/wal changes."),
                new("scope", "Scope", "select", "workflow", Group: "Counter", Options:
                [
                    new("Workflow (survives across runs)", "workflow"),
                    new("Run (resets every run)", "run")
                ], Description: "Workflow keeps counting across parts for shift yield and consecutive-NG rules. Run restarts with every run and suits per-part sampling."),
                new("resetOnPass", "Reset On Pass", "boolean", false, Group: "Reset",
                    Description: "Clear the counter when the pass input is true, then count this execution as the first one. This is the reset point of a consecutive-NG counter."),
                new("resetOnFail", "Reset On Fail", "boolean", false, Group: "Reset",
                    Description: "Clear the counter when the pass input is false, then count this execution. Use it for a consecutive-OK or no-fault streak."),
                new("resetScope", "Reset Scope", "select", "streak", Group: "Reset", Options: [new("Streak only", "streak"), new("All statistics", "all")], Description: "streak clears only count and preserves total/passCount/failCount; all clears every statistic before counting the current event."),
                new("flushOnRunEnd", "Flush Snapshot", "boolean", false, Group: "Persistence", Description: "snapshot/wal modes flush before reporting success and emit lastSnapshotCount plus snapshotPersisted. A flush failure reports snapshotPersisted=false, keeps lastSnapshotCount at the previous durable value and never claims the new count was persisted; durable debug previews never flush or commit."),
            ],
            "Cross-run counter with yield statistics. Reset runs before incrementing. Snapshot mode uses the host's periodic snapshots. WAL mode appends the absolute counter state to a flushed write-ahead log before updating memory; host snapshots compact the WAL and replay it on restart, narrowing the power-loss window to a single event without requiring stable event IDs. Durable mode commits each new event ID within a workflow and counter ID before reporting success. A retry returns the original result with reused=true. Event identity, counter values and yield statistics are committed atomically; reusing an event ID with a different operation fingerprint fails with eventConflict without changing any counts.",
            "builtin", new VisionToolCapabilities(SupportsRoi: false, EmitsOverlay: false, Deterministic: false),
            Actions: [])
    ];
}
