using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 表格读入（device.readTable，2026-10-27 · 缺口分析 P0-2）。
///
/// 现场缺口：`output.exportResult` 只会写 CSV，没有任何节点能**读**。于是"按工单里的 SN 逐个检测"
/// 只能在上位机另写一个发号服务，流程本身无法自洽地跑批。
///
/// 设计取舍：
/// - 读盘一律经过宿主的 <see cref="IReplayInputResolver"/>（与 image.load 同一条安全边界），
///   不做任意路径读取；未授权时明确失败并提示配置 `VisionStudio:ReplayInputRoots`。
/// - 按 `sequence` 取行（0 基，表头不计入），`wrap` 打开时循环取模——产线"跑满一遍从头再来"
///   比"跑完停机"更常见。越界且不循环返回 found=false，不抛异常，交给 flow.if 决定。
/// - 解析结果按 (路径, 修改时间, 长度, 编码, 分隔符) 缓存，同一文件跑 N 件只解析一次；
///   缓存条数有上限，避免多配方把内存吃光。
/// - 编码默认 UTF-8；国内 Excel 导出的 CSV 常是 GBK，因此支持 gb18030（需注册 CodePages 提供程序）。
/// - 文件内容可能在两次运行之间被改动，故声明 Deterministic=false，不进入自动重试。
/// </summary>
public sealed class TableReadNode(IReplayInputResolver? replayInput = null) : IVisionNodeExecutor
{
    private const string NodeType = "device.readTable";

    public string Type => NodeType;

    private const int MaxCachedTables = 4;

    /// <summary>中文列名保持明文、引号用 \" 而不是 \u0022（仓库既有落盘 JSON 约定，非 HTML 上下文）。</summary>
    private static readonly JsonSerializerOptions JsonText = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly ConcurrentDictionary<string, CachedTable> Cache = new(StringComparer.Ordinal);

    static TableReadNode()
    {
        // GB18030 不属于 .NET 内置编码集，必须显式注册；重复注册是幂等的。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private sealed record CachedTable(string Key, string ContentHash, string[] Header, List<string[]> Rows, string RawHeader);
    private sealed record TableCursor(string ContentHash, int NextIndex, int Generation, bool Exhausted);
    private static readonly ConcurrentDictionary<string, TableCursor> Cursors = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, object> CursorGates = new(StringComparer.Ordinal);

    public async ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var requested = (context.TryGetValue("path", out var pathInput)
            ? pathInput.Require<string>("path")
            : node.GetString("path", string.Empty)).Trim();
        if (requested.Length == 0)
            throw new InvalidOperationException("device.readTable requires a non-empty path to a CSV/TSV file.");
        if (requested.Length > 1024)
            throw new InvalidOperationException("device.readTable path is longer than 1024 characters.");

        var authorization = replayInput ?? throw new InvalidOperationException(
            "device.readTable requires host file-read authorization (IReplayInputResolver). " +
            "Add the folder to 'VisionStudio:ReplayInputRoots' (or keep it under the data/media root) instead of relying on arbitrary paths.");
        var resolved = authorization.Resolve(requested) ?? throw new InvalidOperationException(
            $"device.readTable path '{requested}' is outside the authorized read roots. Add the folder to 'VisionStudio:ReplayInputRoots' to allow it.");
        if (!File.Exists(resolved))
            throw new FileNotFoundException($"device.readTable file was not found: '{requested}'.", resolved);

        var hasHeader = node.GetBool("hasHeader", true);
        var wrap = node.GetBool("wrap", false);
        var wrapModeParam = node.GetString("wrapMode", "auto").Trim().ToLowerInvariant();
        if (wrapModeParam is not ("auto" or "off" or "singlepass" or "cycle"))
            throw new InvalidOperationException("device.readTable wrapMode must be auto, off, singlePass or cycle.");
        var hasSequenceInput = context.TryGetValue("sequence", out var sequenceInput);
        var explicitSequence = hasSequenceInput ? (int)sequenceInput.Require<long>("sequence") : 0;
        // auto keeps the legacy boolean: wrap=false is off, wrap=true is a single-pass auto cursor
        // for automatic selection and a true cycle when the caller supplies an explicit sequence.
        var wrapMode = wrapModeParam == "auto"
            ? (!wrap ? "off" : hasSequenceInput ? "cycle" : "singlepass")
            : wrapModeParam;
        var maxRows = ProtocolFraming.RequireRange(node.GetInt("maxRows", 100_000), 1, 1_000_000, "device.readTable maxRows");
        var maxMegabytes = ProtocolFraming.RequireRange(node.GetInt("maxMegabytes", 16), 1, 512, "device.readTable maxMegabytes");
        var encodingName = node.GetString("encoding", "utf8").Trim().ToLowerInvariant();
        var encoding = encodingName switch
        {
            "utf8" or "utf8bom" => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
            "gb18030" => Encoding.GetEncoding("GB18030"),
            "latin1" => Encoding.Latin1,
            _ => throw new InvalidOperationException("device.readTable encoding must be utf8, gb18030 or latin1.")
        };
        var delimiterName = node.GetString("delimiter", "auto").Trim().ToLowerInvariant();
        if (delimiterName is not ("auto" or "comma" or "tab" or "semicolon" or "pipe"))
            throw new InvalidOperationException("device.readTable delimiter must be auto, comma, tab, semicolon or pipe.");

        var info = new FileInfo(resolved);
        if (info.Length > maxMegabytes * 1024L * 1024L)
            throw new InvalidOperationException(
                $"device.readTable file is {info.Length} bytes which exceeds maxMegabytes={maxMegabytes}; split the table or raise the limit.");

        var fileBytes = await File.ReadAllBytesAsync(resolved, cancellationToken).ConfigureAwait(false);
        var contentHash = Convert.ToHexString(SHA256.HashData(fileBytes));
        var cacheKey = FormattableString.Invariant(
            $"{resolved}|{info.LastWriteTimeUtc.Ticks}|{info.Length}|{contentHash}|{encodingName}|{delimiterName}|{hasHeader}|{maxRows}");
        var table = Cache.TryGetValue(cacheKey, out var hit) ? hit : Load(resolved, cacheKey, contentHash, fileBytes, encoding, delimiterName,
            hasHeader, maxRows, cancellationToken);
        if (table is null)
        {
            Cache.TryRemove(cacheKey, out _);
            table = Load(resolved, cacheKey, contentHash, fileBytes, encoding, delimiterName, hasHeader, maxRows, cancellationToken)!;
        }

        var total = table.Rows.Count;
        var reset = context.TryGetValue("reset", out var resetInput) && resetInput.Require<bool>("reset");
        var cursorKey = $"{node.Id}|{resolved}";
        if (total == 0)
            return Missing("table-has-no-data-rows", node, hasHeader, 0, 1, false);

        int index;
        int generation;
        bool exhausted;
        // 自动游标是"读—算—写回"，必须在同一临界区内完成；否则并发执行会重复或跳行。
        var cursorGate = CursorGates.GetOrAdd(cursorKey, _ => new object());
        lock (cursorGate)
        {
            if (reset) Cursors.TryRemove(cursorKey, out _);
            var cursor = Cursors.TryGetValue(cursorKey, out var cursorHit) && cursorHit.ContentHash == table.ContentHash
                ? cursorHit : new TableCursor(table.ContentHash, 0, 1, false);
            generation = wrapMode == "cycle" ? cursor.Generation : 1;
            exhausted = false;
            if (wrapMode == "off" || (wrapMode == "singlepass" && hasSequenceInput))
            {
                var indexParam = hasSequenceInput ? explicitSequence : node.GetInt("index", 0);
                index = indexParam;
                if (index < 0 || index >= total)
                    return Missing(
                        $"index {indexParam} is outside 0..{total - 1} (wrapMode={wrapMode})", node, hasHeader, total, generation, exhausted);
            }
            else if (hasSequenceInput)
            {
                var indexParam = explicitSequence;
                index = ((indexParam % total) + total) % total;
                generation = (int)Math.Floor((double)indexParam / total) + 1;
            }
            else
            {
                if (cursor.Exhausted)
                    return Missing("table-exhausted-reset-required", node, hasHeader, total, cursor.Generation, true);
                index = cursor.NextIndex;
                var nextIndex = index + 1;
                if (nextIndex >= total)
                {
                    if (wrapMode == "cycle")
                    {
                        // The emitted last row still belongs to the current cycle; the next read
                        // starts the next generation.
                        generation = cursor.Generation;
                        Cursors[cursorKey] = new TableCursor(table.ContentHash, 0, cursor.Generation + 1, false);
                    }
                    else
                    {
                        generation = 1;
                        exhausted = true;
                        Cursors[cursorKey] = cursor with { NextIndex = 0, Exhausted = true };
                    }
                }
                else
                {
                    generation = wrapMode == "cycle" ? cursor.Generation : 1;
                    Cursors[cursorKey] = cursor with { NextIndex = nextIndex };
                }
            }
        }

        var cells = table.Rows[index];
        var rowJson = JsonSerializer.Serialize(cells, JsonText);
        var columnsJson = JsonSerializer.Serialize(table.Header, JsonText);
        var diagnostics = CoordinateValidation.Diagnostics(
            Type,
            ("file", Path.GetFileName(resolved)), ("hasHeader", hasHeader), ("index", index), ("total", total),
            ("cellCount", cells.Length), ("encoding", encodingName), ("delimiter", delimiterName),
            ("contentSha256", table.ContentHash), ("generation", generation), ("exhausted", exhausted),
            ("wrapMode", wrapMode), ("generationMode", wrapMode == "cycle" ? "perCycle" : "single"),
            ("autoCursor", !hasSequenceInput && wrapMode != "off"));

        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["found"] = VisionValue.Boolean(true),
            ["index"] = VisionValue.Integer(index),
            ["total"] = VisionValue.Integer(total),
            ["generation"] = VisionValue.Integer(generation),
            ["exhausted"] = VisionValue.Boolean(exhausted),
            ["cellCount"] = VisionValue.Integer(cells.Length),
            ["header"] = VisionValue.String(table.RawHeader),
            ["columnsJson"] = VisionValue.String(columnsJson),
            ["row"] = VisionValue.String(string.Join(",", cells)),
            ["rowJson"] = VisionValue.String(rowJson),
            ["rowValues"] = VisionValue.StringList(cells),
            ["table"] = VisionValue.Table(new VisionTable(table.Header, table.Rows)),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };

        // 表头与数据列数一致时才给键值对象：列数对不上说明文件本身有问题，宁可不给也不给错位映射。
        if (hasHeader && table.Header.Length > 0 && table.Header.Length == cells.Length)
        {
            var mapped = new Dictionary<string, string?>(StringComparer.Ordinal);
            for (var column = 0; column < cells.Length; column++) mapped[table.Header[column]] = cells[column];
            outputs["rowObjectJson"] = VisionValue.String(JsonSerializer.Serialize(mapped, JsonText));
        }

        return new NodeExecutorResult(outputs,
            new Dictionary<string, object?>
            {
                ["file"] = Path.GetFileName(resolved), ["index"] = index, ["total"] = total,
                ["generation"] = generation, ["exhausted"] = exhausted, ["contentSha256"] = table.ContentHash,
                ["cellCount"] = cells.Length, ["hasHeader"] = hasHeader, ["encoding"] = encodingName,
                ["delimiter"] = delimiterName, ["wrapMode"] = wrapMode, ["diagnostics"] = diagnostics
            });
    }

    private static NodeExecutorResult Missing(string reason, NodeDefinition node, bool hasHeader, int total,
        int generation = 1, bool exhausted = false)
    {
        var diagnostics = CoordinateValidation.Diagnostics(NodeType, ("found", false), ("reason", reason),
            ("total", total), ("generation", generation), ("exhausted", exhausted));
        var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["found"] = VisionValue.Boolean(false),
            ["total"] = VisionValue.Integer(total),
            ["generation"] = VisionValue.Integer(generation),
            ["exhausted"] = VisionValue.Boolean(exhausted),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        return new NodeExecutorResult(outputs,
            new Dictionary<string, object?> { ["found"] = false, ["reason"] = reason, ["total"] = total, ["generation"] = generation, ["exhausted"] = exhausted, ["diagnostics"] = diagnostics });
    }

    private static CachedTable? Load(string path, string cacheKey, string contentHash, byte[] fileBytes,
        Encoding encoding, string delimiterName, bool hasHeader, int maxRows, CancellationToken cancellationToken)
    {
        string text;
        try
        {
            using var stream = new MemoryStream(fileBytes, writable: false);
            using var reader = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: true);
            text = reader.ReadToEnd();
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidOperationException(
                $"device.readTable.decoding-error: '{Path.GetFileName(path)}' is not valid {encoding.WebName} at byte {ex.Index}; refusing to replace invalid bytes because that would silently rewrite serial numbers.", ex);
        }
        cancellationToken.ThrowIfCancellationRequested();
        var lines = SplitRecords(text, cancellationToken);
        if (lines.Count > maxRows + (hasHeader ? 1 : 0))
            throw new InvalidOperationException(
                $"device.readTable file has more than maxRows={maxRows} rows; raise maxRows or split the table.");

        if (lines.Count == 0) return new CachedTable(cacheKey, contentHash, [], [], string.Empty);

        var delimiter = ResolveDelimiter(delimiterName, lines[0].Text);
        var header = hasHeader ? SplitLine(lines[0].Text, delimiter) : [];
        if (hasHeader)
        {
            var seenHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var column = 0; column < header.Length; column++)
            {
                if (string.IsNullOrWhiteSpace(header[column]))
                    throw new InvalidOperationException(
                        $"device.readTable.emptyHeader: header column {column + 1} on physical line {lines[0].StartLine} is empty; an empty header cannot be referenced safely.");
                if (!seenHeaders.Add(header[column]))
                    throw new InvalidOperationException(
                        $"device.readTable.duplicateHeader: header '{header[column]}' appears more than once on physical line {lines[0].StartLine}; rowObjectJson would overwrite a column.");
            }
        }
        var expectedColumns = hasHeader ? header.Length : SplitLine(lines[0].Text, delimiter).Length;
        var firstData = hasHeader ? 1 : 0;
        var rows = new List<string[]>(Math.Max(0, lines.Count - firstData));
        for (var index = firstData; index < lines.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cells = SplitLine(lines[index].Text, delimiter);
            if (cells.Length != expectedColumns)
                throw new InvalidOperationException(
                    $"device.readTable column count mismatch at physical line {lines[index].StartLine}: expected {expectedColumns}, got {cells.Length}.");
            rows.Add(cells);
        }

        var table = new CachedTable(cacheKey, contentHash, header, rows, hasHeader ? lines[0].Text : string.Empty);
        if (Cache.Count >= MaxCachedTables) Cache.Clear(); // 简单粗暴但可预测：容量满了整体丢弃，不做 LRU 记账
        Cache[cacheKey] = table;
        return table;
    }

    /// <summary>auto 模式：看表头行里哪种分隔符出现次数最多（引号内的不计）。</summary>
    private static char ResolveDelimiter(string name, string sampleLine)
    {
        switch (name)
        {
            case "comma": return ',';
            case "tab": return '\t';
            case "semicolon": return ';';
            case "pipe": return '|';
        }

        char[] candidates = [',', ';', '\t', '|'];
        var best = ',';
        var bestCount = -1;
        foreach (var candidate in candidates)
        {
            var count = SplitLine(sampleLine, candidate).Length;
            if (count <= bestCount) continue;
            bestCount = count;
            best = candidate;
        }
        return best;
    }

    /// <summary>按 RFC4180 切记录：引号内的 CR/LF 属于字段内容，空行不占序号。</summary>
    private static List<TableRecord> SplitRecords(string text, CancellationToken cancellationToken)
    {
        var records = new List<TableRecord>();
        var builder = new StringBuilder();
        var inQuotes = false;
        var physicalLine = 1;
        var recordStartLine = 1;
        var openQuoteLine = 1;
        for (var index = 0; index < text.Length; index++)
        {
            if ((index & 8191) == 0) cancellationToken.ThrowIfCancellationRequested();
            var ch = text[index];
            if (ch == '"')
            {
                // 两个连续引号是转义，翻转两次后仍处于引号内；SplitLine 再还原为单个引号。
                if (!inQuotes) openQuoteLine = physicalLine;
                inQuotes = !inQuotes;
                builder.Append(ch);
                continue;
            }
            if (!inQuotes && (ch == '\r' || ch == '\n'))
            {
                if (ch == '\r' && index + 1 < text.Length && text[index + 1] == '\n') index++;
                var record = builder.ToString();
                builder.Clear();
                if (record.Length > 0) records.Add(new TableRecord(record, recordStartLine));
                physicalLine++;
                recordStartLine = physicalLine;
                continue;
            }
            if (inQuotes && (ch == '\r' || ch == '\n'))
            {
                if (ch == '\r' && index + 1 < text.Length && text[index + 1] == '\n') index++;
                builder.Append('\n');
                physicalLine++;
                continue;
            }
            builder.Append(ch);
        }
        if (inQuotes)
            throw new InvalidOperationException(
                $"device.readTable.unclosedQuote: a quoted field starting on physical line {openQuoteLine} is never closed; fix the CSV before reading it.");
        if (builder.Length > 0) records.Add(new TableRecord(builder.ToString(), recordStartLine));
        return records;
    }

    private sealed record TableRecord(string Text, int StartLine);

    /// <summary>RFC4180 风格拆分：支持双引号包裹、字段内分隔符与换行、"" 转义。</summary>
    private static string[] SplitLine(string line, char delimiter)
    {
        var cells = new List<string>();
        var builder = new StringBuilder(line.Length);
        var inQuotes = false;
        for (var index = 0; index < line.Length; index++)
        {
            var ch = line[index];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (index + 1 < line.Length && line[index + 1] == '"')
                    {
                        builder.Append('"');
                        index++;
                        continue;
                    }
                    inQuotes = false;
                    continue;
                }
                builder.Append(ch);
                continue;
            }

            if (ch == '"' && builder.Length == 0)
            {
                inQuotes = true;
                continue;
            }
            if (ch == delimiter)
            {
                cells.Add(builder.ToString());
                builder.Clear();
                continue;
            }
            builder.Append(ch);
        }
        cells.Add(builder.ToString());
        return [.. cells];
    }
}
