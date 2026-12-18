using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 结果落库节点（output.database）测试：负载序列化、业务键优先级、体积上限、缺存储时拒绝执行。
/// 真实 SQLite 落库由 Api 侧的 ResultRecordStoreTests 覆盖。
/// </summary>
public sealed class DatabaseWriteNodeTests
{
    [Fact]
    public async Task AppendsRecordWithSerializedPayloadAndRunContext()
    {
        var store = new CapturingStore();
        var node = new DatabaseWriteNode(store);

        var result = await node.ExecuteAsync(
            Ctx(("value", VisionValue.NumberList([1.5, 2.5])), ("key", VisionValue.String("SN-42"))),
            Def(("dataset", "caliper-width")), CancellationToken.None);

        var record = Assert.Single(store.Records);
        Assert.Equal("caliper-width", record.Dataset);
        Assert.Equal("SN-42", record.RecordKey);
        Assert.Equal("node-1", record.NodeId);
        Assert.Equal("run-9", record.RunId);
        Assert.Equal("scope-7", record.WorkflowScope);
        // 负载形态与 output.exportResult 的 JSON 一致：{type,value}。
        Assert.Contains("\"type\":\"NumberList\"", record.PayloadJson);
        Assert.Contains("1.5", record.PayloadJson);
        Assert.Equal(record.Id, result.Outputs["recordId"].Require<string>("recordId"));
        Assert.Equal("caliper-width", result.Outputs["dataset"].Require<string>("dataset"));
        Assert.Equal(record.PayloadBytes, result.Outputs["payloadBytes"].Require<long>("payloadBytes"));
    }

    [Fact]
    public async Task KeyPortOverridesParameterAndBlankKeyBecomesNull()
    {
        var store = new CapturingStore();
        var node = new DatabaseWriteNode(store);

        await node.ExecuteAsync(Ctx(("value", VisionValue.Double(3)), ("key", VisionValue.String("  "))),
            Def(("dataset", "d"), ("key", "from-parameter")), CancellationToken.None);

        // 端口接线优先；只含空白时归一为 null，而不是存一个空字符串。
        Assert.Null(Assert.Single(store.Records).RecordKey);

        store.Records.Clear();
        await node.ExecuteAsync(Ctx(("value", VisionValue.Double(3))), Def(("dataset", "d"), ("key", "param-key")), CancellationToken.None);
        Assert.Equal("param-key", Assert.Single(store.Records).RecordKey);
    }

    [Fact]
    public async Task ImageValueDegradesToSizeInsteadOfRawPixels()
    {
        var store = new CapturingStore();
        using var image = VisionImage.Own(new Mat(6, 8, MatType.CV_8UC1, Scalar.All(1)));

        await new DatabaseWriteNode(store).ExecuteAsync(
            Ctx(("value", VisionValue.Image(image))), Def(("dataset", "d")), CancellationToken.None);

        var payload = Assert.Single(store.Records).PayloadJson;
        Assert.Contains("\"type\":\"Image\"", payload);
        Assert.Contains("\"Width\":8", payload);
        Assert.Contains("\"Height\":6", payload);
    }

    [Fact]
    public async Task MissingStoreFailsInsteadOfSilentlyDroppingResults()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new DatabaseWriteNode().ExecuteAsync(Ctx(("value", VisionValue.Double(1))), Def(), CancellationToken.None).AsTask());
        Assert.Contains("requires a host result store", error.Message);
        Assert.Contains("output.exportResult", error.Message);
    }

    [Fact]
    public async Task RejectsEmptyDatasetOversizedPayloadAndLongKey()
    {
        var store = new CapturingStore();
        var node = new DatabaseWriteNode(store);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            node.ExecuteAsync(Ctx(("value", VisionValue.Double(1))), Def(("dataset", "   ")), CancellationToken.None).AsTask());

        var big = new string('x', 4096);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            node.ExecuteAsync(Ctx(("value", VisionValue.String(big))), Def(("dataset", "d"), ("maxPayloadBytes", "64")), CancellationToken.None).AsTask());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            node.ExecuteAsync(Ctx(("value", VisionValue.Double(1)), ("key", VisionValue.String(new string('k', 257)))), Def(("dataset", "d")), CancellationToken.None).AsTask());

        Assert.Empty(store.Records);
    }

    [Fact]
    public async Task StoreFailureIsWrappedWithRecordIdForReconciliation()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new DatabaseWriteNode(new FailingStore()).ExecuteAsync(Ctx(("value", VisionValue.Double(1))), Def(("dataset", "d")), CancellationToken.None).AsTask());
        Assert.Contains("failed to append record", error.Message);
        Assert.Contains("dataset 'd'", error.Message);
    }

    [Fact]
    public async Task DefaultPolicyUsesLegacyStoreContract()
    {
        var store = new LegacyIdempotentStore();
        var result = await new DatabaseWriteNode(store).ExecuteAsync(
            Ctx(("value", VisionValue.Double(1)), ("idempotencyKey", VisionValue.String(" inspection-1 "))),
            Def(), CancellationToken.None);

        Assert.Equal("inspection-1", Assert.Single(store.Keys));
        Assert.Equal("original", result.Outputs["recordId"].Require<string>("recordId"));
        Assert.True(result.Outputs["reused"].Require<bool>("reused"));
        Assert.False(result.Outputs["idempotencyConflict"].Require<bool>("idempotencyConflict"));
        Assert.Equal("committed-hash", result.Outputs["committedPayloadSha256"].Require<string>("committedPayloadSha256"));
        Assert.Equal("committed-hash", result.Outputs["payloadSha256"].Require<string>("payloadSha256"));
        Assert.NotEqual("committed-hash", result.Outputs["requestedPayloadSha256"].Require<string>("requestedPayloadSha256"));
        Assert.False(result.Outputs.ContainsKey("warningCount"));
    }

    [Theory]
    [InlineData("warn")]
    [InlineData("fail")]
    public async Task CheckedPoliciesRejectUnsupportedStoreWithoutFallingBackToWrite(string policy)
    {
        var store = new LegacyIdempotentStore();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new DatabaseWriteNode(store).ExecuteAsync(
            Ctx(("value", VisionValue.Double(1))), Def(("idempotencyKey", "inspection-1"), ("idempotencyConflictPolicy", policy)),
            CancellationToken.None).AsTask());

        Assert.IsType<NotSupportedException>(error.InnerException);
        Assert.Empty(store.Keys);
    }

    [Theory]
    [InlineData("warn")]
    [InlineData("fail")]
    public async Task BlankIdempotencyPortAppendsRegardlessOfConflictPolicy(string policy)
    {
        var store = new CapturingStore();
        var result = await new DatabaseWriteNode(store).ExecuteAsync(
            Ctx(("value", VisionValue.Double(1)), ("idempotencyKey", VisionValue.String(" "))),
            Def(("idempotencyKey", "inspection-1"), ("idempotencyConflictPolicy", policy)), CancellationToken.None);

        Assert.Single(store.Records);
        Assert.False(result.Outputs["reused"].Require<bool>("reused"));
        Assert.False(result.Outputs["idempotencyConflict"].Require<bool>("idempotencyConflict"));
    }

    [Fact]
    public async Task StoreFailureRedactsCredentialShapedText()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new DatabaseWriteNode(new CredentialLeakingStore()).ExecuteAsync(
                Ctx(("value", VisionValue.Double(1))), Def(("dataset", "d")), CancellationToken.None).AsTask());

        Assert.DoesNotContain("hunter2", error.Message, StringComparison.Ordinal);
        Assert.Contains("password=***", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BatchModeAppendsAllRecordsInOneTransactionalCall()
    {
        var store = new BatchCapturingStore();
        var node = new DatabaseWriteNode(store);
        var json = VisionValue.Json(new VisionJson("""
            [{"value":1.5,"key":" SN-1 "},{"value":"OK","key":"SN-2"},{"value":true},{"value":null,"key":"  "}]
            """));

        var result = await node.ExecuteAsync(Ctx(("batch", json)), Def(("dataset", "batch-d")), CancellationToken.None);

        Assert.Equal(1, store.BatchCalls);
        Assert.Equal(0, store.SingleCalls);
        var records = Assert.Single(store.Batches);
        Assert.Equal(4, records.Count);
        Assert.Equal(4L, result.Outputs["batchCount"].Require<long>("batchCount"));
        var recordIds = JsonSerializer.Deserialize<string[]>(result.Outputs["recordIds"].Require<string>("recordIds"))!;
        Assert.Equal(records.Select(record => record.Id).ToArray(), recordIds);
        Assert.Equal(recordIds[0], result.Outputs["recordId"].Require<string>("recordId"));
        Assert.Equal("SN-1", records[0].RecordKey);
        Assert.Equal("SN-2", records[1].RecordKey);
        Assert.Null(records[2].RecordKey);
        Assert.Null(records[3].RecordKey);
        Assert.Equal("""{"type":"Double","value":1.5}""", records[0].PayloadJson);
        Assert.Equal("""{"type":"String","value":"OK"}""", records[1].PayloadJson);
        Assert.Equal("""{"type":"Boolean","value":true}""", records[2].PayloadJson);
        Assert.Equal("""{"type":"Json","value":null}""", records[3].PayloadJson);
        Assert.All(records, record =>
        {
            Assert.Equal("batch-d", record.Dataset);
            Assert.Equal("node-1", record.NodeId);
            Assert.Equal("run-9", record.RunId);
            Assert.Equal("scope-7", record.WorkflowScope);
            Assert.Equal(64, record.PayloadSha256!.Length);
        });
    }

    [Fact]
    public async Task BatchModeValidatesEverythingBeforeCallingTheStore()
    {
        var store = new BatchCapturingStore();
        var node = new DatabaseWriteNode(store);

        async Task Expect(Action<Dictionary<string, VisionValue>> configure, (string Key, string Value)[]? parameters = null, string? contains = null)
        {
            var inputs = new Dictionary<string, VisionValue>
            {
                ["batch"] = VisionValue.Json(new VisionJson("""[{"value":1}]"""))
            };
            configure(inputs);
            var pairs = parameters ?? [("dataset", "d")];
            var def = Def(pairs);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => node.ExecuteAsync(Ctx(inputs), def, CancellationToken.None).AsTask());
            if (contains is not null) Assert.Contains(contains, error.Message);
        }

        await Expect(inputs =>
        {
            inputs["batch"] = VisionValue.Json(new VisionJson("""[{"key":"SN"}]"""));
        }, contains: "missing the 'value' property");
        await Expect(inputs =>
        {
            inputs["batch"] = VisionValue.Json(new VisionJson("""[{"value":1,"idempotencyKey":"x"}]"""));
        }, contains: "unsupported property");
        await Expect(inputs =>
        {
            inputs["batch"] = VisionValue.Json(new VisionJson("[]"));
        }, contains: "at least one record");
        await Expect(inputs =>
        {
            inputs["batch"] = VisionValue.Json(new VisionJson("""{"value":1}"""));
        }, contains: "JSON array");
        await Expect(inputs =>
        {
            inputs["value"] = VisionValue.Double(1);
        }, contains: "either the value input or the batch input");
        await Expect(inputs =>
        {
            inputs["key"] = VisionValue.String("SN-1");
        }, contains: "node-level key");
        await Expect(inputs =>
        {
            inputs["batch"] = VisionValue.Json(new VisionJson("""[{"value":1},{"value":2}]"""));
        }, parameters: [("dataset", "d"), ("maxBatchRecords", "1")], contains: "exceeds maxBatchRecords");
        Assert.Equal(0, store.BatchCalls);
    }

    [Fact]
    public async Task BatchModeFailsExplicitlyOnLegacyStoreWithoutAtomicSupport()
    {
        var store = new LegacyBatchlessStore();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new DatabaseWriteNode(store).ExecuteAsync(
            Ctx(("batch", VisionValue.Json(new VisionJson("""[{"value":1}]""")))), Def(("dataset", "d")), CancellationToken.None).AsTask());
        Assert.Contains("failed to append batch of 1 record(s)", error.Message);
        Assert.IsType<NotSupportedException>(error.InnerException);
    }

    [Fact]
    public async Task BatchModeRedactsCredentialShapedStoreErrors()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new DatabaseWriteNode(new BatchCredentialLeakingStore()).ExecuteAsync(
            Ctx(("batch", VisionValue.Json(new VisionJson("""[{"value":1}]""")))), Def(("dataset", "d")), CancellationToken.None).AsTask());
        Assert.DoesNotContain("hunter2", error.Message, StringComparison.Ordinal);
        Assert.Contains("password=***", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateDefinition_RequiresExactlyOneValueOrBatchInput()
    {
        var node = new DatabaseWriteNode();
        var catalog = BuiltInNodeCatalog.Require("output.database");
        var def = Def();

        Assert.Throws<InvalidOperationException>(() => node.ValidateDefinition(def, catalog, new HashSet<string>()));
        Assert.Throws<InvalidOperationException>(() => node.ValidateDefinition(def, catalog, new HashSet<string> { "value", "batch" }));
        node.ValidateDefinition(def, catalog, new HashSet<string> { "value" });
        node.ValidateDefinition(def, catalog, new HashSet<string> { "batch" });
    }

    // ===== 夹具 =====

    private sealed class CapturingStore : IResultRecordStore
    {
        public List<ResultRecord> Records { get; } = [];
        public Task AppendAsync(ResultRecord record, CancellationToken cancellationToken = default)
        {
            Records.Add(record);
            return Task.CompletedTask;
        }
    }

    private sealed class FailingStore : IResultRecordStore
    {
        public Task AppendAsync(ResultRecord record, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("disk I/O error");
    }

    private sealed class CredentialLeakingStore : IResultRecordStore
    {
        public Task AppendAsync(ResultRecord record, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("connection failed: password=hunter2 host=db");
    }

    private sealed class BatchCapturingStore : IResultRecordStore
    {
        public int SingleCalls { get; private set; }
        public int BatchCalls { get; private set; }
        public List<IReadOnlyList<ResultRecord>> Batches { get; } = [];

        public Task AppendAsync(ResultRecord record, CancellationToken cancellationToken = default)
        {
            SingleCalls++;
            return Task.CompletedTask;
        }

        public Task AppendBatchAsync(IReadOnlyList<ResultRecord> records, CancellationToken cancellationToken = default)
        {
            BatchCalls++;
            Batches.Add(records.ToArray());
            return Task.CompletedTask;
        }
    }

    private sealed class LegacyBatchlessStore : IResultRecordStore
    {
        public Task AppendAsync(ResultRecord record, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class BatchCredentialLeakingStore : IResultRecordStore
    {
        public Task AppendAsync(ResultRecord record, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task AppendBatchAsync(IReadOnlyList<ResultRecord> records, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("batch failed: password=hunter2 host=db");
    }

    private sealed class LegacyIdempotentStore : IResultRecordStore
    {
        public List<string> Keys { get; } = [];

        public Task AppendAsync(ResultRecord record, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Expected an idempotent store call.");

        public Task<(string RecordId, int PayloadBytes, bool Reused, string CommittedPayloadSha256)> AppendIdempotentAsync(
            ResultRecord record, string idempotencyKey, CancellationToken cancellationToken = default)
        {
            Keys.Add(idempotencyKey);
            return Task.FromResult(("original", 10, true, "committed-hash"));
        }
    }

    private static NodeExecutionContext Ctx(params (string Port, VisionValue Value)[] inputs)
        => new(inputs.ToDictionary(x => x.Port, x => x.Value, StringComparer.OrdinalIgnoreCase), workflowScope: "scope-7", runId: "run-9");

    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs)
        => new(inputs, workflowScope: "scope-7", runId: "run-9");

    [Fact]
    public async Task RetryPolicy_RetriesIdempotentWriteAndSuppressesNonIdempotentWrite()
    {
        var flakyStore = new FlakyIdempotentStore(failuresBeforeSuccess: 1);
        var ok = await new DatabaseWriteNode(flakyStore).ExecuteAsync(
            Ctx(("value", VisionValue.Double(1)), ("idempotencyKey", VisionValue.String("idem-1"))),
            Def(("dataset", "d"), ("retryPolicy", "once"), ("timeoutMs", "5000")),
            CancellationToken.None);
        Assert.Equal(2L, ok.Outputs["attemptCount"].Require<long>("attemptCount"));
        Assert.False(ok.Outputs.ContainsKey("warningCount"));

        var noIdem = await new DatabaseWriteNode(new CapturingStore()).ExecuteAsync(
            Ctx(("value", VisionValue.Double(1))),
            Def(("dataset", "d"), ("retryPolicy", "once")),
            CancellationToken.None);
        Assert.Equal(1L, noIdem.Outputs["attemptCount"].Require<long>("attemptCount"));
        Assert.Equal(1L, noIdem.Outputs["warningCount"].Require<long>("warningCount"));
        Assert.Contains("\"retrySuppressed\":true", noIdem.Outputs["diagnostics"].Require<string>("diagnostics"));

        await Assert.ThrowsAsync<TimeoutException>(() => new DatabaseWriteNode(new SlowStore()).ExecuteAsync(
            Ctx(("value", VisionValue.Double(1))),
            Def(("dataset", "d"), ("timeoutMs", "50")),
            CancellationToken.None).AsTask());
    }

    private sealed class FlakyIdempotentStore(int failuresBeforeSuccess) : IResultRecordStore
    {
        private int _calls;
        public Task AppendAsync(ResultRecord record, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<(string RecordId, int PayloadBytes, bool Reused, string CommittedPayloadSha256)> AppendIdempotentAsync(
            ResultRecord record, string idempotencyKey, CancellationToken cancellationToken = default)
        {
            if (++_calls <= failuresBeforeSuccess) throw new IOException("transient db lock");
            return Task.FromResult((record.Id, record.PayloadBytes, false, record.PayloadSha256 ?? string.Empty));
        }
    }

    private sealed class SlowStore : IResultRecordStore
    {
        public async Task AppendAsync(ResultRecord record, CancellationToken cancellationToken = default)
            => await Task.Delay(500, cancellationToken);
    }

    private static NodeDefinition Def(params (string Key, string Value)[] parameters)
    {
        var payload = parameters.ToDictionary(x => x.Key, x => (object)x.Value);
        return new NodeDefinition("node-1", "output.database", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(payload)));
    }
}
