using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>Dedicated P0 regression coverage for Output node safety contracts.</summary>
public sealed class OutputP0SafetyTests
{
    [Fact]
    public async Task HttpPostTimeoutWithoutIdempotencyKeySendsOnceAndReportsSuppression()
    {
        var handler = new StubHandler(async token =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var node = new HttpRequestNode(new HttpClient(handler));

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(node, "output.httpRequest",
            new Dictionary<string, VisionValue>(), """{"url":"http://plant.local/write","method":"POST","retries":3,"retryWriteRequests":true,"timeoutMs":20}"""));

        Assert.Equal(1, handler.Requests);
        Assert.Contains("attempts=1", error.Message);
        var diagnostics = JsonDocument.Parse(Assert.IsType<string>(error.Data["diagnostics"]));
        Assert.Equal(1, diagnostics.RootElement.GetProperty("attemptCount").GetInt32());
        Assert.True(diagnostics.RootElement.GetProperty("retrySuppressed").GetBoolean());
        Assert.Equal("missing-idempotency-key", diagnostics.RootElement.GetProperty("retrySuppressedReason").GetString());
    }

    [Fact]
    public async Task HttpRequest_DefaultsToBlockingLoopbackAndMetadataAddresses()
    {
        var node = new HttpRequestNode();
        var loopback = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(node, "output.httpRequest",
            new Dictionary<string, VisionValue>(), """{"url":"http://127.0.0.1:8080/"}"""));
        Assert.Contains("egressDenied", loopback.Message);

        var metadata = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(node, "output.httpRequest",
            new Dictionary<string, VisionValue>(), """{"url":"http://169.254.169.254/latest/meta-data/"}"""));
        Assert.Contains("egressDenied", metadata.Message);
    }

    [Fact]
    public async Task HttpPatchIsSupportedButDoesNotRetryWithoutIdempotencyKey()
    {
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var node = new HttpRequestNode(new HttpClient(handler));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => Run(node, "output.httpRequest",
            new Dictionary<string, VisionValue>(), """{"url":"http://plant.local/write","method":"PATCH","idempotencyKey":"operation-1","retries":3,"retryDelayMs":0}"""));

        Assert.Equal(1, handler.Requests);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.Equal(1, Assert.IsType<int>(error.Data["attempts"]));
        var diagnostics = JsonDocument.Parse(Assert.IsType<string>(error.Data["diagnostics"]));
        Assert.Equal("write-retry-disabled", diagnostics.RootElement.GetProperty("retrySuppressedReason").GetString());
    }

    [Fact]
    public async Task NotifyRedactsUrlTokenAndCredentialShapedResponseValues()
    {
        const string response = """{"token":"value-secret","password":"smtp-secret","authorization":"Bearer bearer-secret","echo":"http://user:pass@plant.local/x"}""";
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(response)
        }));
        var credentials = new FixedCredentialStore(new NotificationCredential(
            "alarm", "webhook", "http://plant.local/alarm?key=url-secret", null, null, DateTimeOffset.UtcNow));
        var result = await Run(new NotifyNode(new HttpClient(handler), credentials), "output.notify",
            new Dictionary<string, VisionValue>
            {
                ["message"] = VisionValue.String("alarm"),
                ["value"] = VisionValue.String("""{"password":"value-secret"}""")
            }, """{"channel":"webhook","credentialRef":"alarm"}""");

        var observable = result.Outputs["responseBody"].Require<string>("responseBody")
            + result.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.DoesNotContain("url-secret", observable, StringComparison.Ordinal);
        Assert.DoesNotContain("smtp-secret", observable, StringComparison.Ordinal);
        Assert.DoesNotContain("value-secret", observable, StringComparison.Ordinal);
        Assert.DoesNotContain("bearer-secret", observable, StringComparison.Ordinal);
        Assert.DoesNotContain("user:pass", observable, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", observable, StringComparison.Ordinal);
        Assert.Contains("\"credentialSource\":\"server\"", observable, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NotifyFailureDoesNotEchoCredentialBearingResponseOrUrl()
    {
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"token":"url-secret","password":"smtp-secret"}""")
        }));
        var credentials = new FixedCredentialStore(new NotificationCredential(
            "alarm", "webhook", "http://plant.local/alarm?key=url-secret", null, "smtp-secret", DateTimeOffset.UtcNow));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new NotifyNode(new HttpClient(handler), credentials), "output.notify",
            new Dictionary<string, VisionValue> { ["message"] = VisionValue.String("alarm") },
            """{"channel":"webhook","credentialRef":"alarm","retries":3,"retryDelayMs":0}"""));

        Assert.Equal(1, handler.Requests);
        Assert.DoesNotContain("url-secret", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("smtp-secret", error.Message, StringComparison.Ordinal);
        Assert.Contains("400", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NotifyFailsClosedWhenServerCredentialIsMissingOrWrongKind()
    {
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(
            new NotifyNode(new HttpClient(handler)), "output.notify",
            new Dictionary<string, VisionValue> { ["message"] = VisionValue.String("alarm") },
            """{"channel":"webhook","credentialRef":"unknown"}"""));
        Assert.Contains("credentialMissing", missing.Message, StringComparison.Ordinal);

        var credentials = new FixedCredentialStore(new NotificationCredential(
            "mail", "smtp", null, "vision", "secret", DateTimeOffset.UtcNow));
        var mismatch = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(
            new NotifyNode(new HttpClient(handler), credentials), "output.notify",
            new Dictionary<string, VisionValue> { ["message"] = VisionValue.String("alarm") },
            """{"channel":"webhook","credentialRef":"mail"}"""));
        Assert.Contains("credentialKindMismatch", mismatch.Message, StringComparison.Ordinal);
        Assert.Equal(0, handler.Requests);
    }

    [Fact]
    public async Task NotifyRejectsCrossHostRedirectWithoutReplayingPayload()
    {
        var handler = new RedirectHandler("http://plant.local/alarm", "http://evil.example/collect");
        var credentials = new FixedCredentialStore(new NotificationCredential(
            "alarm", "webhook", "http://plant.local/alarm", null, null, DateTimeOffset.UtcNow));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(
            new NotifyNode(new HttpClient(handler), credentials), "output.notify",
            new Dictionary<string, VisionValue> { ["message"] = VisionValue.String("alarm") },
            """{"channel":"webhook","credentialRef":"alarm"}"""));

        Assert.Contains("redirectCrossHost", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task NotifyBoundsResponseAndDeduplicatesExplicitNotificationId()
    {
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(new string('x', 300_000))
        }));
        var notificationId = "alert-" + Guid.NewGuid().ToString("N");
        var parameters = JsonSerializer.Serialize(new
        {
            channel = "webhook",
            url = "http://plant.local/alarm",
            notificationId,
            maxResponseBytes = 256
        });
        var node = new NotifyNode(new HttpClient(handler));
        var inputs = new Dictionary<string, VisionValue> { ["message"] = VisionValue.String("alarm") };

        var first = await Run(node, "output.notify", inputs, parameters);
        Assert.True(first.Outputs["delivered"].Require<bool>("delivered"));
        Assert.True(first.Outputs["responseTruncated"].Require<bool>("responseTruncated"));
        Assert.Equal(notificationId, first.Outputs["notificationId"].Require<string>("notificationId"));
        Assert.True(first.Outputs["responseBody"].Require<string>("responseBody").Length <= 512);

        var second = await Run(node, "output.notify", inputs, parameters);
        Assert.True(second.Outputs["deduplicated"].Require<bool>("deduplicated"));
        Assert.True(second.Outputs["delivered"].Require<bool>("delivered"));
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task NotifyRejectsInlineUrlTokenUnlessExplicitlyAllowed()
    {
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(
            new NotifyNode(new HttpClient(handler)), "output.notify",
            new Dictionary<string, VisionValue> { ["message"] = VisionValue.String("alarm") },
            """{"channel":"webhook","url":"http://plant.local/alarm?key=url-secret"}"""));
        Assert.Contains("inlineUrlCredentialDenied", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, handler.Requests);

        var allowed = await Run(new NotifyNode(new HttpClient(handler)), "output.notify",
            new Dictionary<string, VisionValue> { ["message"] = VisionValue.String("alarm") },
            """{"channel":"webhook","url":"http://plant.local/alarm?key=url-secret","allowInlineUrlCredential":true}""");
        Assert.True(allowed.Outputs["delivered"].Require<bool>("delivered"));
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task NotifyDefaultHttpClientBlocksLoopbackAndMetadataDestinations()
    {
        var loopback = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(
            new NotifyNode(), "output.notify",
            new Dictionary<string, VisionValue> { ["message"] = VisionValue.String("alarm") },
            """{"channel":"webhook","url":"http://127.0.0.1:8080/alarm"}"""));
        Assert.Contains("egressDenied", loopback.Message, StringComparison.Ordinal);

        var metadata = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(
            new NotifyNode(), "output.notify",
            new Dictionary<string, VisionValue> { ["message"] = VisionValue.String("alarm") },
            """{"channel":"webhook","url":"http://169.254.169.254/latest/meta-data/"}"""));
        Assert.Contains("egressDenied", metadata.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NotifySmtpRequiresServerCredentialAndRejectsSilentPlaintext()
    {
        var smtp = new NodeDefinition("node-1", "output.notify", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                """{"channel":"smtp","smtpHost":"127.0.0.1","smtpFrom":"vision@plant.local","smtpTo":"oncall@plant.local","smtpUser":"vision","smtpPassword":"plaintext","allowPrivateNetwork":true}"""));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new NotifyNode().ExecuteAsync(new NodeExecutionContext(new Dictionary<string, VisionValue>
            {
                ["message"] = VisionValue.String("alarm")
            }), smtp, CancellationToken.None).AsTask());
        Assert.Contains("credentialRequired", error.Message, StringComparison.Ordinal);

        var insecure = new NodeDefinition("node-1", "output.notify", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                """{"channel":"smtp","smtpHost":"127.0.0.1","smtpFrom":"vision@plant.local","smtpTo":"oncall@plant.local","smtpSsl":false,"allowPrivateNetwork":true}"""));
        var insecureError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new NotifyNode().ExecuteAsync(new NodeExecutionContext(new Dictionary<string, VisionValue>
            {
                ["message"] = VisionValue.String("alarm")
            }), insecure, CancellationToken.None).AsTask());
        Assert.Contains("insecureSmtpDenied", insecureError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NotifyRejectsNonHttpProtocolBeforeSending()
    {
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new NotifyNode(new HttpClient(handler)), "output.notify",
            new Dictionary<string, VisionValue> { ["message"] = VisionValue.String("alarm") },
            """{"channel":"webhook","url":"ftp://plant.local/alarm"}"""));

        Assert.Contains("absolute http or https", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, handler.Requests);
    }

    [Theory]
    [InlineData("../escape.png")]
    [InlineData("..\\escape.png")]
    [InlineData("nested/../../escape.png")]
    public async Task SaveImageRejectsWiredParentTraversalBeforeCreatingDirectories(string wiredPath)
    {
        var root = NewTempDirectory();
        try
        {
            var node = new SaveImageNode();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RunImage(node, root, wiredPath));
            Assert.Contains("..", error.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SaveImageRejectsWiredAbsolutePathBeforeWriting()
    {
        var root = NewTempDirectory();
        try
        {
            var outside = Path.Combine(root, "outside.png");
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RunImage(new SaveImageNode(), root, outside));
            Assert.Contains("相对路径", error.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(outside));
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SaveImageResolvesSafeWiredPathBeneathConfiguredArchiveRoot()
    {
        var root = NewTempDirectory();
        try
        {
            var result = await RunImage(new SaveImageNode(), root, "nested/actual.png");
            var expected = Path.Combine(root, "archive", "nested", "actual.png");
            Assert.Equal(expected, result.Outputs["path"].Require<string>("path"));
            Assert.True(File.Exists(expected));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SaveImageRejectsPartIdTraversalUsedByTemplate()
    {
        var root = NewTempDirectory();
        try
        {
            using var image = NewImage();
            var definition = Definition("output.saveImage", JsonSerializer.Serialize(new
            {
                path = Path.Combine(root, "archive", "base.png"),
                namingMode = "template",
                filenameTemplate = "{partId}"
            }));
            var context = ImageContext(image, new Dictionary<string, VisionValue>
            {
                ["partId"] = VisionValue.String("../escape")
            });

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new SaveImageNode().ExecuteAsync(context, definition, CancellationToken.None).AsTask());
            Assert.Contains("..", error.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SaveImageConflictFailureLeavesExistingBytesUntouched()
    {
        var root = NewTempDirectory();
        try
        {
            var configured = Path.Combine(root, "archive", "base.png");
            Directory.CreateDirectory(Path.GetDirectoryName(configured)!);
            await File.WriteAllBytesAsync(configured, [1, 2, 3, 4]);
            using var image = NewImage();
            var definition = Definition("output.saveImage", JsonSerializer.Serialize(new { path = configured, conflictPolicy = "fail" }));

            await Assert.ThrowsAsync<IOException>(() =>
                new SaveImageNode().ExecuteAsync(ImageContext(image), definition, CancellationToken.None).AsTask());
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, await File.ReadAllBytesAsync(configured));
        }
        finally { Directory.Delete(root, true); }
    }

    // ── output.httpRequest：连接级 IP 固定（DNS rebinding TOCTOU）────────────

    [Fact]
    public async Task HttpEgressPin_ConnectsToTheValidatedIpWithoutASecondDnsResolution()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var validated = IPAddress.Loopback;
        // "rebind.test" 无法被 DNS 解析：连接仍然成功，只能因为建连直接使用校验解析出的 IP。
        using var pin = HttpConnectionPinning.Begin("rebind.test", new[] { validated });
        using var handler = HttpConnectionPinning.CreateHandler();
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        var accept = Task.Run(async () =>
        {
            using var accepted = await listener.AcceptTcpClientAsync();
            var remote = ((IPEndPoint)accepted.Client.RemoteEndPoint!).Address;
            using var stream = accepted.GetStream();
            var buffer = new byte[4096];
            _ = await stream.ReadAsync(buffer);
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"));
            return remote;
        });

        using var response = await client.GetAsync($"http://rebind.test:{port}/");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ok", await response.Content.ReadAsStringAsync());
        // 连接目标 IP 与校验 IP 一致。
        Assert.Equal(validated, await accept);
    }

    [Fact]
    public async Task HttpEgressPin_RejectsConnectionsOutsideTheValidatedAddresses()
    {
        var withoutPin = await Assert.ThrowsAsync<HttpRequestException>(() =>
            HttpConnectionPinning.ConnectAsync("rebind.test", 80, CancellationToken.None).AsTask());
        Assert.Contains("connectWithoutEgressValidation", withoutPin.Message, StringComparison.Ordinal);

        using var pin = HttpConnectionPinning.Begin("validated.test", new[] { IPAddress.Loopback });
        var wrongHost = await Assert.ThrowsAsync<HttpRequestException>(() =>
            HttpConnectionPinning.ConnectAsync("evil.test", 80, CancellationToken.None).AsTask());
        Assert.Contains("connectOutsideValidatedAddresses", wrongHost.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HttpRequest_DnsRebindingAfterValidation_ConnectsToTheValidatedAddress()
    {
        var resolutions = 0;
        IPAddress? connected = null;
        // 第一次解析通过 egress 校验；如果建连前再解析一次，攻击者 DNS 会翻转成内网地址。
        using var resolution = NetworkEgressPolicy.OverrideResolution((_, _) =>
        {
            resolutions++;
            return Task.FromResult<IPAddress[]>([resolutions == 1 ? IPAddress.Parse("203.0.113.7") : IPAddress.Parse("10.0.0.1")]);
        });
        using var connect = HttpConnectionPinning.OverrideConnect((_, _, address, _) =>
        {
            connected = address;
            return ValueTask.FromResult<Stream>(new CannedResponseStream(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok")));
        });

        var result = await Run(new HttpRequestNode(), "output.httpRequest",
            new Dictionary<string, VisionValue>(), """{"url":"http://rebind.test/poll","retries":0}""");

        Assert.True(result.Outputs["success"].Require<bool>("success"));
        Assert.Equal("ok", result.Outputs["body"].Require<string>("body"));
        Assert.Equal(IPAddress.Parse("203.0.113.7"), connected);
        Assert.Equal(1, resolutions);
    }

    // ── output.saveImage：junction/symlink 逃逸与发布前二次校验 ─────────────

    [Fact]
    public async Task SaveImageRejectsJunctionSwappedIntoTheDerivedPublishDirectory()
    {
        var root = NewTempDirectory();
        try
        {
            var archive = Path.Combine(root, "archive");
            Directory.CreateDirectory(archive);
            var outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(outside);
            // resultMode=byResult 的 OK/NG 派生发布目录在入参校验之外；发布前必须再校验。
            if (!TryCreateDirectoryJunction(Path.Combine(archive, "OK"), outside)) return;
            using var image = NewImage();
            var definition = Definition("output.saveImage", JsonSerializer.Serialize(new
            {
                path = Path.Combine(archive, "base.png"),
                resultMode = "byResult"
            }));
            var context = ImageContext(image, new Dictionary<string, VisionValue> { ["pass"] = VisionValue.Boolean(true) });

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new SaveImageNode().ExecuteAsync(context, definition, CancellationToken.None).AsTask());
            Assert.Contains("reparsePointDenied", error.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(outside));
        }
        finally { DeleteTree(root, Path.Combine(root, "archive", "OK")); }
    }

    [Fact]
    public async Task SaveImageRejectsDynamicPathThroughJunctionPointingOutsideTheArchiveRoot()
    {
        var root = NewTempDirectory();
        try
        {
            var archive = Path.Combine(root, "archive");
            Directory.CreateDirectory(archive);
            var outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(outside);
            if (!TryCreateDirectoryJunction(Path.Combine(archive, "link"), outside)) return;

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RunImage(new SaveImageNode(), root, "link/escape.png"));
            Assert.Contains("escapes the configured root", error.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(outside));
        }
        finally { DeleteTree(root, Path.Combine(root, "archive", "link")); }
    }

    [Fact]
    public async Task SaveImageRejectsDynamicPathThroughDirectorySymlinkPointingOutsideTheArchiveRoot()
    {
        var root = NewTempDirectory();
        try
        {
            var archive = Path.Combine(root, "archive");
            Directory.CreateDirectory(archive);
            var outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(outside);
            var link = Path.Combine(archive, "link");
            try { Directory.CreateSymbolicLink(link, outside); }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                return; // 无符号链接权限的环境跳过，junction 逃逸用例仍覆盖同一拒绝路径。
            }

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RunImage(new SaveImageNode(), root, "link/escape.png"));
            Assert.Contains("escapes the configured root", error.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(outside));
        }
        finally { DeleteTree(root, Path.Combine(root, "archive", "link")); }
    }

    private static async Task<NodeExecutorResult> RunImage(SaveImageNode node, string root, string wiredPath)
    {
        using var image = NewImage();
        var definition = Definition("output.saveImage", JsonSerializer.Serialize(new { path = Path.Combine(root, "archive", "base.png") }));
        var context = ImageContext(image, new Dictionary<string, VisionValue> { ["path"] = VisionValue.String(wiredPath) });
        return await node.ExecuteAsync(context, definition, CancellationToken.None);
    }

    private static Mat NewImage() => new(8, 8, MatType.CV_8UC1, Scalar.All(42));

    private static NodeExecutionContext ImageContext(Mat image, Dictionary<string, VisionValue>? inputs = null)
    {
        inputs ??= new Dictionary<string, VisionValue>();
        inputs["image"] = VisionValue.Image(VisionImage.Own(image.Clone()));
        return new NodeExecutionContext(inputs);
    }

    private static string NewTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "vision-output-p0-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>junction/符号链接不能递归删除，先摘链接本体再删整棵目录树。</summary>
    private static void DeleteTree(string root, params string[] links)
    {
        foreach (var link in links)
        {
            try { if (Directory.Exists(link) || File.Exists(link)) Directory.Delete(link); }
            catch { /* 清理失败不影响断言结果 */ }
        }
        try { Directory.Delete(root, true); }
        catch { /* 清理失败不影响断言结果 */ }
    }

    /// <summary>junction 不需要管理员权限（mklink /J）；失败的环境由调用方跳过。</summary>
    private static bool TryCreateDirectoryJunction(string link, string target)
    {
        try
        {
            var startInfo = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var process = Process.Start(startInfo);
            if (process is null) return false;
            if (!process.WaitForExit(10000)) { process.Kill(entireProcessTree: true); return false; }
            return process.ExitCode == 0 && Directory.Exists(link);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>连接钩子返回的双向假流：请求写入被丢弃，读取返回预置的 HTTP 报文。</summary>
    private sealed class CannedResponseStream(byte[] response) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var available = Math.Min(count, response.Length - _position);
            Array.Copy(response, _position, buffer, offset, available);
            _position += available;
            return available;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            var available = Math.Min(buffer.Length, response.Length - _position);
            response.AsMemory(_position, available).CopyTo(buffer);
            _position += available;
            return ValueTask.FromResult(available);
        }
        public override void Write(byte[] buffer, int offset, int count) { }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static Task<NodeExecutorResult> Run(IVisionNodeExecutor node, string type, Dictionary<string, VisionValue> inputs, string json)
        => node.ExecuteAsync(new NodeExecutionContext(inputs), Definition(type, json), CancellationToken.None).AsTask();

    private static NodeDefinition Definition(string type, string json)
        => new("node-1", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));

    private sealed class FixedCredentialStore(params NotificationCredential[] credentials) : INotificationCredentialStore
    {
        public Task<NotificationCredential?> FindAsync(string name, CancellationToken cancellationToken = default)
            => Task.FromResult(credentials.FirstOrDefault(credential =>
                string.Equals(credential.Name, name, StringComparison.OrdinalIgnoreCase)));
    }

    private sealed class RedirectHandler(string expectedHostUri, string redirectTo) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (!string.Equals(request.RequestUri!.ToString(), expectedHostUri, StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            var redirect = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            redirect.Headers.Location = new Uri(redirectTo);
            return Task.FromResult(redirect);
        }
    }

    private sealed class StubHandler(Func<CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return respond(cancellationToken);
        }
    }
}
