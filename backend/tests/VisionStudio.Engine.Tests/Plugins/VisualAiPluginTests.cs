using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Plugin.VisualAi;

namespace VisionStudio.Engine.Tests;

public sealed class VisualAiPluginTests
{
    [Fact]
    public void VisualAiPlugin_DeclaresSdk2DescriptorAndTwoExperimentalNodes()
    {
        var plugin = new VisualAiPlugin();
        var v2 = Assert.IsAssignableFrom<IVisionPluginV2>(plugin);

        Assert.Equal("visionstudio.visualai", v2.Descriptor.Id);
        Assert.Equal("Visual AI Inspection", v2.Descriptor.Name);
        Assert.True(v2.Compatibility.Supports(VisionPluginSdk.ApiVersion));

        var nodes = plugin.CreateNodes().ToList();
        Assert.Equal(2, nodes.Count);

        var anomalyNode = Assert.Single(nodes, n => n.Catalog.Type == "ai.anomalyDetection");
        Assert.Equal(VisionExecutorLifetime.PerNode, anomalyNode.Lifetime);
        Assert.Equal(VisionExecutorConcurrency.ThreadSafe, anomalyNode.Concurrency);
        Assert.True(anomalyNode.ToolIdentity?.Experimental);
        Assert.IsAssignableFrom<IVisionTool>(anomalyNode.Factory());

        var vlmNode = Assert.Single(nodes, n => n.Catalog.Type == "ai.vlmSemanticReview");
        Assert.Equal(VisionExecutorLifetime.PerNode, vlmNode.Lifetime);
        Assert.Equal(VisionExecutorConcurrency.ThreadSafe, vlmNode.Concurrency);
        Assert.True(vlmNode.ToolIdentity?.Experimental);
        Assert.IsAssignableFrom<IVisionTool>(vlmNode.Factory());
    }

    [Fact]
    public async Task AnomalyDetectionTool_MissingOrUnconfiguredModel_ReturnsStructuredErrorWithoutFabricatingPass()
    {
        using var tool = new AnomalyDetectionTool();
        using var mat = new Mat(64, 64, MatType.CV_8UC3, Scalar.Gray);
        using var image = VisionImage.Own(mat.Clone());
        var context = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(image)
        });

        // 1. Unconfigured modelPath
        var unconfiguredNode = CreateNode("anomaly-1", "ai.anomalyDetection", new Dictionary<string, object?>
        {
            ["modelPath"] = "",
            ["anomalyThreshold"] = 0.5,
            ["heatmapOutput"] = true
        });
        var unconfiguredResult = await tool.ExecuteAsync(context, unconfiguredNode, CancellationToken.None);
        Assert.False(unconfiguredResult.Outputs["success"].Require<bool>("success"));
        Assert.Equal(AnomalyDetectionTool.ErrorModelNotFound, unconfiguredResult.Outputs["errorCode"].Require<string>("errorCode"));
        Assert.False(unconfiguredResult.Outputs["isAnomaly"].Require<bool>("isAnomaly"));

        // 2. Non-existent modelPath
        var missingPath = Path.Combine(Path.GetTempPath(), $"missing-anomaly-{Guid.NewGuid():N}.onnx");
        var missingNode = CreateNode("anomaly-2", "ai.anomalyDetection", new Dictionary<string, object?>
        {
            ["modelPath"] = missingPath,
            ["anomalyThreshold"] = 0.5,
            ["heatmapOutput"] = true
        });
        var missingResult = await tool.ExecuteAsync(context, missingNode, CancellationToken.None);
        Assert.False(missingResult.Outputs["success"].Require<bool>("success"));
        Assert.Equal(AnomalyDetectionTool.ErrorModelNotFound, missingResult.Outputs["errorCode"].Require<string>("errorCode"));
        Assert.False(missingResult.Outputs["isAnomaly"].Require<bool>("isAnomaly"));

        var diag = JsonDocument.Parse(missingResult.Outputs["diagnostics"].Require<string>("diagnostics")).RootElement;
        Assert.False(diag.GetProperty("success").GetBoolean());
        Assert.Equal(AnomalyDetectionTool.ErrorModelNotFound, diag.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task VlmSemanticReviewTool_BlocksRemoteUploadByDefault_WithoutInvokingNetwork()
    {
        var handlerCalled = false;
        using var handler = new SpyHttpMessageHandler(_ =>
        {
            handlerCalled = true;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var tool = new VlmSemanticReviewTool(handler);
        using var mat = new Mat(64, 64, MatType.CV_8UC3, Scalar.Blue);
        using var image = VisionImage.Own(mat.Clone());
        var context = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(image)
        });

        var node = CreateNode("vlm-remote", "ai.vlmSemanticReview", new Dictionary<string, object?>
        {
            ["endpointUrl"] = "https://vlm.example.com/v1/review",
            ["allowRemoteUpload"] = false,
            ["timeoutMs"] = 2000
        });

        var result = await tool.ExecuteAsync(context, node, CancellationToken.None);

        Assert.False(handlerCalled);
        Assert.Equal("Skipped", result.Outputs["reviewStatus"].Require<string>("reviewStatus"));
        Assert.False(result.Outputs["passed"].Require<bool>("passed"));
        Assert.Contains("AllowRemoteUpload", result.Outputs["reason"].Require<string>("reason"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task VlmSemanticReviewTool_UnconfiguredAndOfflineEndpoints_DegradeSafelyToSkipped()
    {
        using var mat = new Mat(64, 64, MatType.CV_8UC3, Scalar.Green);
        using var image = VisionImage.Own(mat.Clone());
        var context = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(image)
        });

        using var defaultTool = new VlmSemanticReviewTool();

        // 1. Unconfigured endpoint
        var unconfigured = CreateNode("vlm-empty", "ai.vlmSemanticReview", new Dictionary<string, object?>
        {
            ["endpointUrl"] = ""
        });
        var emptyResult = await defaultTool.ExecuteAsync(context, unconfigured, CancellationToken.None);
        Assert.Equal("Skipped", emptyResult.Outputs["reviewStatus"].Require<string>("reviewStatus"));
        Assert.False(emptyResult.Outputs["passed"].Require<bool>("passed"));

        // 2. Offline / unreachable loopback endpoint
        using var offlineHandler = new SpyHttpMessageHandler(_ => throw new HttpRequestException("Connection refused"));
        using var offlineTool = new VlmSemanticReviewTool(offlineHandler);
        var offlineNode = CreateNode("vlm-offline", "ai.vlmSemanticReview", new Dictionary<string, object?>
        {
            ["endpointUrl"] = "http://127.0.0.1:59999/v1/review",
            ["timeoutMs"] = 500
        });
        var offlineResult = await offlineTool.ExecuteAsync(context, offlineNode, CancellationToken.None);
        Assert.Equal("Skipped", offlineResult.Outputs["reviewStatus"].Require<string>("reviewStatus"));
        Assert.False(offlineResult.Outputs["passed"].Require<bool>("passed"));
        Assert.Contains("offline", offlineResult.Outputs["reason"].Require<string>("reason"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task VlmSemanticReviewTool_MockLocalLoopbackEndpoint_ReturnsSemanticReviewResult()
    {
        var port = GetFreeLoopbackPort();
        using var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();

        string? capturedBody = null;
        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var buffer = new byte[65536];
            var totalRead = 0;
            using var ms = new MemoryStream();
            // Read headers + body
            while (true)
            {
                var read = await stream.ReadAsync(buffer);
                if (read == 0) break;
                ms.Write(buffer, 0, read);
                totalRead += read;
                var text = Encoding.UTF8.GetString(ms.ToArray());
                var headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (headerEnd >= 0)
                {
                    var headers = text[..headerEnd];
                    var contentLengthLine = headers.Split("\r\n")
                        .FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                    if (contentLengthLine is not null
                        && int.TryParse(contentLengthLine.Split(':')[1].Trim(), out var contentLength))
                    {
                        var bodyBytesSoFar = ms.Length - (headerEnd + 4);
                        if (bodyBytesSoFar >= contentLength)
                        {
                            capturedBody = Encoding.UTF8.GetString(ms.ToArray(), headerEnd + 4, contentLength);
                            break;
                        }
                    }
                    else
                    {
                        break;
                    }
                }
            }

            const string jsonResponse = """{"reviewStatus":"Pass","passed":true,"reason":"No surface scratch detected."}""";
            var responseBytes = Encoding.UTF8.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(jsonResponse)}\r\nConnection: close\r\n\r\n{jsonResponse}");
            await stream.WriteAsync(responseBytes);
            await stream.FlushAsync();
        });

        using var tool = new VlmSemanticReviewTool();
        using var mat = new Mat(32, 32, MatType.CV_8UC3, Scalar.White);
        using var image = VisionImage.Own(mat.Clone());
        var context = new NodeExecutionContext(new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(image)
        });

        var node = CreateNode("vlm-local", "ai.vlmSemanticReview", new Dictionary<string, object?>
        {
            ["endpointUrl"] = $"http://127.0.0.1:{port}/v1/review",
            ["prompt"] = "Check for scratches",
            ["timeoutMs"] = 5000,
            ["allowRemoteUpload"] = false
        });

        var result = await tool.ExecuteAsync(context, node, CancellationToken.None);
        await serverTask;

        Assert.Equal("Pass", result.Outputs["reviewStatus"].Require<string>("reviewStatus"));
        Assert.True(result.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal("No surface scratch detected.", result.Outputs["reason"].Require<string>("reason"));
        Assert.NotNull(capturedBody);
        Assert.Contains("Check for scratches", capturedBody, StringComparison.Ordinal);
        Assert.Contains("imageBase64", capturedBody, StringComparison.Ordinal);
    }

    private static NodeDefinition CreateNode(string id, string type, Dictionary<string, object?> parameters)
    {
        var json = JsonSerializer.Serialize(parameters);
        var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
        return new NodeDefinition(id, type, id, null, dict);
    }

    private static int GetFreeLoopbackPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }

    private sealed class SpyHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }
}
