using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Device;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 结果落库（output.database，2026-10-26 · 缺口分析 P1-12）。
///
/// 分层取舍：节点不认识任何数据库。它把结果序列化成一条 <see cref="ResultRecord"/>，交给宿主注册的
/// <see cref="IResultRecordStore"/>。好处是换存储不用改配方，引擎也不用背数据库驱动依赖。
///
/// 失败语义：**没有注册存储时直接失败**，不静默丢弃。静默丢弃会让"已入库"的假设在事后对账时才暴露，
/// 那是产线最难查的一类问题。
///
/// 负载形态与 output.exportResult 的 JSON 保持一致（<c>{type,value}</c>，图像降级成尺寸对象），
/// 避免同一份数据在文件与库里两套结构。
///
/// 批量写入（batch 输入，Json 数组，元素为 <c>{"value":...,"key":...}</c>）：在节点侧完成全部
/// 校验与序列化后，一次性调用 <see cref="IResultRecordStore.AppendBatchAsync"/>。Sqlite 实现在
/// 单个 IMMEDIATE 事务里提交整批，任一条失败整批回滚，避免高节拍产线逐条事务的开销与半批可见。
/// </summary>
public sealed class DatabaseWriteNode(IResultRecordStore? store = null) : IVisionNodeExecutor, IVisionNodeDefinitionValidator
{
    public string Type => "output.database";

    public void ValidateDefinition(NodeDefinition node, NodeCatalogItem catalog, IReadOnlySet<string> connectedInputs)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(connectedInputs);
        var hasValue = connectedInputs.Contains("value");
        var hasBatch = connectedInputs.Contains("batch");
        if (hasValue && hasBatch)
            throw new InvalidOperationException("output.database accepts either the value input or the batch input, not both.");
        if (!hasValue && !hasBatch)
            throw new InvalidOperationException("output.database requires either the value input or the batch input.");
    }

    public async ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var dataset = node.GetString("dataset", "results").Trim();
        if (dataset.Length == 0) throw new InvalidOperationException("output.database dataset must be non-empty.");
        if (dataset.Length > 96) throw new InvalidOperationException("output.database dataset must be at most 96 characters.");
        var maxBytes = ProtocolFraming.RequireRange(node.GetInt("maxPayloadBytes", 65536), 64, 4 * 1024 * 1024, "output.database maxPayloadBytes");
        var maxBatchRecords = ProtocolFraming.RequireRange(node.GetInt("maxBatchRecords", 1000), 1, 10000, "output.database maxBatchRecords");
        var timeoutMs = ProtocolFraming.RequireRange(node.GetInt("timeoutMs", 5000), 50, 120_000, "output.database timeoutMs");
        var retryPolicy = NodeCompletionGuards.RetryPolicy(node);
        var requestedAttempts = NodeCompletionGuards.RetryAttempts(retryPolicy);

        var recordKey = context.TryGetValue("key", out var connectedKey)
            ? connectedKey.Require<string>("key")
            : node.GetString("key", string.Empty);
        recordKey = string.IsNullOrWhiteSpace(recordKey) ? null : recordKey.Trim();
        if (recordKey is { Length: > 256 })
            throw new InvalidOperationException("output.database key must be at most 256 characters.");
        var idempotencyKey = context.TryGetValue("idempotencyKey", out var connectedIdempotencyKey)
            ? connectedIdempotencyKey.Require<string>("idempotencyKey")
            : node.GetString("idempotencyKey", string.Empty);
        idempotencyKey = idempotencyKey.Trim();
        if (idempotencyKey.Length > 256)
            throw new InvalidOperationException("output.database idempotencyKey must be at most 256 characters.");
        var conflictPolicy = ResultFileWriter.Choice(node, "idempotencyConflictPolicy", "reuse", "reuse", "warn", "fail");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeoutMs);

        if (context.TryGetValue("batch", out var batchInput))
        {
            if (context.TryGetValue("value", out _))
                throw new InvalidOperationException("output.database accepts either the value input or the batch input, not both.");
            if (recordKey is not null)
                throw new InvalidOperationException("output.database batch mode does not support the node-level key; put key on each batch item instead.");
            if (idempotencyKey.Length > 0)
                throw new InvalidOperationException("output.database batch mode does not support idempotencyKey; use single-record mode or unique record keys.");
            return await ExecuteBatchAsync(context, node, batchInput, dataset, maxBytes, maxBatchRecords, timeoutMs, retryPolicy, requestedAttempts > 1, timeoutCts.Token, cancellationToken).ConfigureAwait(false);
        }

        var value = context.RequireValue("value");

        var serializable = value.Value switch
        {
            IVisionImage image => (object)new { image.Width, image.Height },
            IVisionFrameSet frames => new { frames.GroupId, frames.TimestampBasis, frames.TriggerSkewUs, frames.WithinTolerance, cameras = frames.Frames.Keys.Order().ToArray() },
            _ => value.Value
        };
        // Bound the serializer itself: the size gate must reject an oversized payload while it is
        // being written instead of allocating the complete intermediate JSON first.
        var bounded = new BoundedBufferWriter(maxBytes);
        try
        {
            using var json = new Utf8JsonWriter(bounded, new JsonWriterOptions { MaxDepth = 64 });
            JsonSerializer.Serialize(json, new { type = value.Type.ToString(), value = serializable },
                new JsonSerializerOptions { MaxDepth = 64 });
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"output.database payload cannot be serialized within MaxDepth=64 (maxPayloadBytes={maxBytes}): {SecretRedaction.Redact(ex.Message)}", ex);
        }
        var payloadBytesArray = bounded.WrittenSpan.ToArray();
        var payload = Encoding.UTF8.GetString(payloadBytesArray);
        var payloadBytes = payloadBytesArray.Length;
        var payloadSha256 = Convert.ToHexString(SHA256.HashData(payloadBytesArray)).ToLowerInvariant();
        var recordKeyNormalizationVersion = "v1-trim";
        var imageSummaryOnly = value.Value is IVisionImage or IVisionFrameSet;
        if (payloadBytes > maxBytes)
            throw new InvalidOperationException($"output.database payload is {payloadBytes} bytes which exceeds maxPayloadBytes={maxBytes}; store a summary instead of the full object.");

        // 未注册存储时明确失败：静默丢弃会让"已入库"变成假象。
        var target = store ?? throw new InvalidOperationException(
            "output.database requires a host result store (IResultRecordStore). This host does not persist run results; " +
            "use output.exportResult for file output, or enable the host storage.");

        var record = new ResultRecord(
            Id: Guid.NewGuid().ToString("N"),
            Dataset: dataset,
            RecordKey: recordKey,
            PayloadJson: payload,
            RunId: context.RunId ?? string.Empty,
            WorkflowScope: context.WorkflowScope,
            NodeId: node.Id,
            CreatedAt: DateTimeOffset.UtcNow,
            PayloadSha256: payloadSha256,
            RecordKeyNormalizationVersion: recordKeyNormalizationVersion);

        var recordId = record.Id;
        var reused = false;
        var conflict = false;
        var committedPayloadSha256 = payloadSha256;
        var maxAttempts = idempotencyKey.Length > 0 ? requestedAttempts : 1;
        var retrySuppressed = requestedAttempts > 1 && idempotencyKey.Length == 0;
        var retrySuppressedReason = retrySuppressed ? "missing-idempotency-key" : null;
        var attempts = 0;
        for (var attempt = 1; ; attempt++)
        {
            attempts = attempt;
            timeoutCts.Token.ThrowIfCancellationRequested();
            try
            {
                if (idempotencyKey.Length == 0)
                    await target.AppendAsync(record, timeoutCts.Token).ConfigureAwait(false);
                else if (conflictPolicy == "reuse")
                {
                    (recordId, payloadBytes, reused, committedPayloadSha256) = await target.AppendIdempotentAsync(record, idempotencyKey, timeoutCts.Token).ConfigureAwait(false);
                }
                else
                {
                    (recordId, payloadBytes, reused, conflict, committedPayloadSha256) = await target.AppendCheckedIdempotentAsync(record, idempotencyKey, timeoutCts.Token).ConfigureAwait(false);
                }
                break;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
            {
                throw new TimeoutException($"output.database timed out after {timeoutMs} ms while writing record {record.Id} to dataset '{dataset}' (attempts={attempts}).");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (NotSupportedException ex)
            {
                throw new InvalidOperationException(
                    $"output.database failed to append record {record.Id} to dataset '{dataset}': {SecretRedaction.Redact(ex.Message)}", ex);
            }
            catch (Exception ex)
            {
                if (attempt >= maxAttempts)
                {
                    // 附带数据集与记录 id：写入失败时现场需要用它去核对是否半条落库。
                    // 存储异常文本可能包含连接串/口令，对外只保留脱敏后的原因。
                    throw new InvalidOperationException(
                        $"output.database failed to append record {record.Id} to dataset '{dataset}': {SecretRedaction.Redact(ex.Message)}", ex);
                }
                try { await Task.Delay(100 * attempt, timeoutCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
                {
                    throw new TimeoutException($"output.database timed out after {timeoutMs} ms while writing record {record.Id} to dataset '{dataset}' (attempts={attempts}).");
                }
            }
        }

        var conflictMessage = conflict
            ? $"output.database idempotency conflict in dataset '{dataset}': the business key or payload differs from existing record '{recordId}'."
            : null;
        if (conflictMessage is not null && conflictPolicy == "fail")
            throw new InvalidOperationException(conflictMessage);

        var warningCount = (conflictMessage is not null ? 1 : 0) + (retrySuppressed ? 1 : 0);
        var diagnostics = CoordinateValidation.Diagnostics(
            Type,
            ("dataset", dataset),
            ("recordId", recordId),
            ("reused", reused),
            (reused ? "requestedRecordKey" : "recordKey", recordKey),
            ("payloadBytes", payloadBytes),
            ("requestedPayloadSha256", payloadSha256),
            ("committedPayloadSha256", committedPayloadSha256),
            ("recordKeyNormalizationVersion", recordKeyNormalizationVersion),
            ("imageSummaryOnly", imageSummaryOnly),
            (reused ? "requestedValueType" : "valueType", value.Type.ToString()),
            ("idempotencyConflictPolicy", conflictPolicy),
            ("idempotencyConflict", conflict),
            ("timeoutMs", timeoutMs),
            ("retryPolicy", retryPolicy),
            ("attemptCount", attempts),
            ("retrySuppressed", retrySuppressed),
            ("retrySuppressedReason", retrySuppressedReason),
            ("warningCount", warningCount));
        var outputs = new Dictionary<string, VisionValue>
        {
            ["recordId"] = VisionValue.String(recordId),
            ["reused"] = VisionValue.Boolean(reused),
            ["dataset"] = VisionValue.String(dataset),
            ["payloadBytes"] = VisionValue.Integer(payloadBytes),
            ["payloadSha256"] = VisionValue.String(committedPayloadSha256),
            ["requestedPayloadSha256"] = VisionValue.String(payloadSha256),
            ["committedPayloadSha256"] = VisionValue.String(committedPayloadSha256),
            ["recordKeyNormalizationVersion"] = VisionValue.String(recordKeyNormalizationVersion),
            ["imageSummaryOnly"] = VisionValue.Boolean(imageSummaryOnly),
            ["idempotencyConflict"] = VisionValue.Boolean(conflict),
            ["attemptCount"] = VisionValue.Integer(attempts),
            ["diagnostics"] = VisionValue.String(diagnostics)
        };
        var summary = new Dictionary<string, object?>
        {
            ["dataset"] = dataset,
            ["recordId"] = recordId,
            ["reused"] = reused,
            [reused ? "requestedRecordKey" : "recordKey"] = recordKey,
            ["payloadBytes"] = payloadBytes,
            ["requestedPayloadSha256"] = payloadSha256,
            ["committedPayloadSha256"] = committedPayloadSha256,
            ["recordKeyNormalizationVersion"] = recordKeyNormalizationVersion,
            ["imageSummaryOnly"] = imageSummaryOnly,
            ["attemptCount"] = attempts,
            ["timeoutMs"] = timeoutMs,
            ["retryPolicy"] = retryPolicy,
            ["diagnostics"] = diagnostics
        };
        if (warningCount > 0)
        {
            outputs["warningCount"] = VisionValue.Integer(warningCount);
            summary["warningCount"] = warningCount;
            if (conflictMessage is not null)
            {
                summary["idempotencyConflict"] = true;
                summary["idempotencyWarning"] = conflictMessage;
            }
            if (retrySuppressed)
            {
                summary["retrySuppressed"] = true;
                summary["retrySuppressedReason"] = retrySuppressedReason;
            }
        }
        return new NodeExecutorResult(outputs, summary);
    }

    private async Task<NodeExecutorResult> ExecuteBatchAsync(
        NodeExecutionContext context, NodeDefinition node, VisionValue batchInput,
        string dataset, int maxBytes, int maxBatchRecords, int timeoutMs, string retryPolicy,
        bool retrySuppressed, CancellationToken timeoutToken, CancellationToken callerToken)
    {
        var json = batchInput.Require<VisionJson>("batch").Text;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"output.database batch input is not valid JSON: {SecretRedaction.Redact(ex.Message)}", ex);
        }
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("output.database batch input must be a JSON array of {value,key} objects.");
            var count = document.RootElement.GetArrayLength();
            if (count == 0) throw new InvalidOperationException("output.database batch input must contain at least one record.");
            if (count > maxBatchRecords)
                throw new InvalidOperationException($"output.database batch has {count} records which exceeds maxBatchRecords={maxBatchRecords}.");

            var target = store ?? throw new InvalidOperationException(
                "output.database requires a host result store (IResultRecordStore). This host does not persist run results; " +
                "use output.exportResult for file output, or enable the host storage.");

            var createdAt = DateTimeOffset.UtcNow;
            var records = new List<ResultRecord>(count);
            var totalPayloadBytes = 0;
            var digestInput = new StringBuilder();
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException("output.database batch item must be a JSON object with a value property.");
                string? key = null;
                if (!element.TryGetProperty("value", out var valueElement))
                    throw new InvalidOperationException("output.database batch item is missing the 'value' property.");
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Name == "value") continue;
                    if (property.Name == "key")
                    {
                        if (property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                            throw new InvalidOperationException("output.database batch item 'key' must be a string or null.");
                        var raw = property.Value.ValueKind == JsonValueKind.Null ? string.Empty : property.Value.GetString() ?? string.Empty;
                        key = string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
                        if (key is { Length: > 256 })
                            throw new InvalidOperationException("output.database batch item key must be at most 256 characters.");
                        continue;
                    }
                    throw new InvalidOperationException($"output.database batch item has unsupported property '{property.Name}'; only value and key are accepted.");
                }

                var payload = SerializeBatchPayload(valueElement, maxBytes);
                var payloadBytes = Encoding.UTF8.GetByteCount(payload);
                totalPayloadBytes += payloadBytes;
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
                if (digestInput.Length > 0) digestInput.Append('\n');
                digestInput.Append(hash);
                records.Add(new ResultRecord(
                    Id: Guid.NewGuid().ToString("N"),
                    Dataset: dataset,
                    RecordKey: key,
                    PayloadJson: payload,
                    RunId: context.RunId ?? string.Empty,
                    WorkflowScope: context.WorkflowScope,
                    NodeId: node.Id,
                    CreatedAt: createdAt,
                    PayloadSha256: hash,
                    RecordKeyNormalizationVersion: "v1-trim"));
            }

            try
            {
                await target.AppendBatchAsync(records, timeoutToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!callerToken.IsCancellationRequested && timeoutToken.IsCancellationRequested)
            {
                throw new TimeoutException($"output.database timed out after {timeoutMs} ms while writing batch of {records.Count} record(s) to dataset '{dataset}'.");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"output.database failed to append batch of {records.Count} record(s) to dataset '{dataset}': {SecretRedaction.Redact(ex.Message)}", ex);
            }

            var batchDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(digestInput.ToString()))).ToLowerInvariant();
            var recordIdsJson = JsonSerializer.Serialize(records.Select(record => record.Id).ToArray());
            var batchWarnings = retrySuppressed ? 1 : 0;
            var diagnostics = CoordinateValidation.Diagnostics(
                Type,
                ("dataset", dataset),
                ("batch", true),
                ("batchCount", records.Count),
                ("payloadBytes", totalPayloadBytes),
                ("payloadSha256", batchDigest),
                ("recordIds", recordIdsJson),
                ("recordKeyNormalizationVersion", "v1-trim"),
                ("timeoutMs", timeoutMs),
                ("retryPolicy", retryPolicy),
                ("attemptCount", 1),
                ("retrySuppressed", retrySuppressed),
                ("retrySuppressedReason", retrySuppressed ? "batch-retry-unsupported" : null),
                ("warningCount", batchWarnings));
            var outputs = new Dictionary<string, VisionValue>
            {
                ["recordId"] = VisionValue.String(records[0].Id),
                ["recordIds"] = VisionValue.String(recordIdsJson),
                ["batchCount"] = VisionValue.Integer(records.Count),
                ["reused"] = VisionValue.Boolean(false),
                ["dataset"] = VisionValue.String(dataset),
                ["payloadBytes"] = VisionValue.Integer(totalPayloadBytes),
                ["payloadSha256"] = VisionValue.String(batchDigest),
                ["requestedPayloadSha256"] = VisionValue.String(batchDigest),
                ["committedPayloadSha256"] = VisionValue.String(batchDigest),
                ["recordKeyNormalizationVersion"] = VisionValue.String("v1-trim"),
                ["imageSummaryOnly"] = VisionValue.Boolean(false),
                ["idempotencyConflict"] = VisionValue.Boolean(false),
                ["attemptCount"] = VisionValue.Integer(1),
                ["diagnostics"] = VisionValue.String(diagnostics)
            };
            var summary = new Dictionary<string, object?>
            {
                ["dataset"] = dataset,
                ["batch"] = true,
                ["batchCount"] = records.Count,
                ["recordId"] = records[0].Id,
                ["recordIds"] = recordIdsJson,
                ["reused"] = false,
                ["payloadBytes"] = totalPayloadBytes,
                ["requestedPayloadSha256"] = batchDigest,
                ["committedPayloadSha256"] = batchDigest,
                ["recordKeyNormalizationVersion"] = "v1-trim",
                ["imageSummaryOnly"] = false,
                ["attemptCount"] = 1,
                ["timeoutMs"] = timeoutMs,
                ["retryPolicy"] = retryPolicy,
                ["diagnostics"] = diagnostics
            };
            if (batchWarnings > 0)
            {
                outputs["warningCount"] = VisionValue.Integer(batchWarnings);
                summary["warningCount"] = batchWarnings;
                summary["retrySuppressed"] = true;
                summary["retrySuppressedReason"] = "batch-retry-unsupported";
            }
            return new NodeExecutorResult(outputs, summary);
        }
    }

    private static string SerializeBatchPayload(JsonElement valueElement, int maxBytes)
    {
        var bounded = new BoundedBufferWriter(maxBytes);
        var type = valueElement.ValueKind switch
        {
            JsonValueKind.Number => "Double",
            JsonValueKind.String => "String",
            JsonValueKind.True or JsonValueKind.False => "Boolean",
            _ => "Json"
        };
        try
        {
            using var writer = new Utf8JsonWriter(bounded, new JsonWriterOptions { MaxDepth = 64 });
            writer.WriteStartObject();
            writer.WriteString("type", type);
            writer.WritePropertyName("value");
            valueElement.WriteTo(writer);
            writer.WriteEndObject();
            writer.Flush();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"output.database batch item cannot be serialized within MaxDepth=64 (maxPayloadBytes={maxBytes}): {SecretRedaction.Redact(ex.Message)}", ex);
        }
        var bytes = bounded.WrittenSpan.ToArray();
        if (bytes.Length > maxBytes)
            throw new InvalidOperationException($"output.database batch item payload is {bytes.Length} bytes which exceeds maxPayloadBytes={maxBytes}; store a summary instead of the full object.");
        return Encoding.UTF8.GetString(bytes);
    }

    /// <summary>
    /// IBufferWriter that refuses to grow past a byte budget, so a huge value fails while the
    /// serializer is writing instead of producing a complete oversized intermediate payload.
    /// </summary>
    private sealed class BoundedBufferWriter(int limit) : IBufferWriter<byte>
    {
        private byte[] _buffer = new byte[Math.Min(limit, 4096)];
        private int _written;

        public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);

        public void Advance(int count)
        {
            if (count < 0 || _written + count > _buffer.Length || _written + count > limit)
                throw BudgetExceeded();
            _written += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer.AsMemory(_written);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer.AsSpan(_written);
        }

        private void EnsureCapacity(int sizeHint)
        {
            var hint = sizeHint <= 0 ? 256 : sizeHint;
            if (_written + hint > limit)
                throw BudgetExceeded();
            if (_buffer.Length - _written >= hint) return;
            var target = Math.Min(limit, Math.Max(_written + hint, _buffer.Length * 2));
            Array.Resize(ref _buffer, target);
        }

        private static InvalidOperationException BudgetExceeded()
            => new("output.database payload exceeds maxPayloadBytes during serialization; store a summary instead of the full object.");
    }
}
