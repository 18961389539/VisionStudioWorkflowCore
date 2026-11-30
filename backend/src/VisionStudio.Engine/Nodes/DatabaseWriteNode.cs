using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using VisionStudio.Abstractions;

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
/// </summary>
public sealed class DatabaseWriteNode(IResultRecordStore? store = null) : IVisionNodeExecutor
{
    public string Type => "output.database";

    public async ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var dataset = node.GetString("dataset", "results").Trim();
        if (dataset.Length == 0) throw new InvalidOperationException("output.database dataset must be non-empty.");
        if (dataset.Length > 96) throw new InvalidOperationException("output.database dataset must be at most 96 characters.");
        var maxBytes = ProtocolFraming.RequireRange(node.GetInt("maxPayloadBytes", 65536), 64, 4 * 1024 * 1024, "output.database maxPayloadBytes");

        var value = context.RequireValue("value");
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
            using var json = new System.Text.Json.Utf8JsonWriter(bounded, new System.Text.Json.JsonWriterOptions { MaxDepth = 64 });
            System.Text.Json.JsonSerializer.Serialize(json, new { type = value.Type.ToString(), value = serializable },
                new System.Text.Json.JsonSerializerOptions { MaxDepth = 64 });
        }
        catch (System.Text.Json.JsonException ex)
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
        try
        {
            if (idempotencyKey.Length == 0)
                await target.AppendAsync(record, cancellationToken).ConfigureAwait(false);
            else if (conflictPolicy == "reuse")
            {
                (recordId, payloadBytes, reused, committedPayloadSha256) = await target.AppendIdempotentAsync(record, idempotencyKey, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                (recordId, payloadBytes, reused, conflict, committedPayloadSha256) = await target.AppendCheckedIdempotentAsync(record, idempotencyKey, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 附带数据集与记录 id：写入失败时现场需要用它去核对是否半条落库。
            // 存储异常文本可能包含连接串/口令，对外只保留脱敏后的原因。
            throw new InvalidOperationException(
                $"output.database failed to append record {record.Id} to dataset '{dataset}': {SecretRedaction.Redact(ex.Message)}", ex);
        }

        var conflictMessage = conflict
            ? $"output.database idempotency conflict in dataset '{dataset}': the business key or payload differs from existing record '{recordId}'."
            : null;
        if (conflictMessage is not null && conflictPolicy == "fail")
            throw new InvalidOperationException(conflictMessage);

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
            ("idempotencyConflict", conflict));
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
            ["diagnostics"] = diagnostics
        };
        if (conflictMessage is not null)
        {
            outputs["warningCount"] = VisionValue.Integer(1);
            summary["warningCount"] = 1;
            summary["idempotencyConflict"] = true;
            summary["idempotencyWarning"] = conflictMessage;
        }
        return new NodeExecutorResult(outputs, summary);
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
