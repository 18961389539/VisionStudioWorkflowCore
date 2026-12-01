using System.Diagnostics;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Scripting;
using VisionStudio.Scripting;

namespace VisionStudio.Engine.Tests;

/// <summary>Built-in C# script node: outputs, image flow, budget and forbidden-API contracts.</summary>
[Collection("Script assembly lifetime")]
public sealed class CSharpScriptNodeTests
{
    [Fact]
    public async Task Script_ComputesNumberFromTypedInput()
    {
        var result = await Run("""
            Output.Number = Input.Number("a") * 2;
            Log("computed");
            """, new() { ["a"] = VisionValue.Double(3) });
        Assert.Equal(6d, result.Outputs["number"].Require<double>("number"));
        Assert.Contains("computed", result.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task Script_TopLevelReturnBecomesResult()
    {
        var result = await Run("""
            return Input.Number("a") + 1;
            """, new() { ["a"] = VisionValue.Double(3) });
        Assert.Equal(4d, result.Outputs["result"].Require<double>("result"));
    }

    [Fact]
    public async Task Script_ProcessesImageAndPublishesMatPlusScalar()
    {
        using var source = new Mat(8, 12, MatType.CV_8UC3, new Scalar(10, 20, 30));
        var inputs = new Dictionary<string, VisionValue> { ["image"] = Image(source) };
        var result = await Run("""
            if (Image is null) Fail("E_IMAGE", "image input is required");
            var gray = new Mat();
            Cv2.CvtColor(Image, gray, ColorConversionCodes.BGR2GRAY);
            Output.Image = gray;
            Output.Number = Cv2.Mean(gray).Val0;
            Output.Text = "gray";
            gray.Dispose();
            """, inputs, extra: """{"maxImagePixels":1000,"timeoutMs":2000}""");
        using var outputImage = result.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(1, outputImage.Mat.Channels());
        Assert.Equal(source.Width, outputImage.Width);
        Assert.Equal(source.Height, outputImage.Height);
        Assert.Equal("gray", result.Outputs["text"].Require<string>("text"));
        Assert.True(result.Outputs["number"].Require<double>("number") > 0);
    }

    [Fact]
    public async Task Script_RequiresServerSideApprovalAndIgnoresWorkflowSelfApproval()
    {
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run("Output.Number = 1;", approvals: new TestApprovalStore()));
        Assert.Contains("serverApprovalRequired", missing.Message);

        var revokedHash = Hash("Output.Number = 2;");
        var revoked = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run("Output.Number = 2;", approvals: new TestApprovalStore(revokedHash, revoked: true)));
        Assert.Contains("serverApprovalRevoked", revoked.Message);

        // The workflow can claim scriptApproved=true and any hash; server approval is still what decides.
        var selfSigned = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run("Output.Number = 3;", approvals: new TestApprovalStore(),
                extra: """{"scriptApproved":true,"approvedSourceSha256":"0000000000000000000000000000000000000000000000000000000000000000"}"""));
        Assert.Contains("serverApprovalRequired", selfSigned.Message);

        var approved = await Run("Output.Number = 4;", extra: """{"scriptApproved":false}""");
        Assert.Equal(4d, approved.Outputs["number"].Require<double>("number"));
    }

    [Fact]
    public async Task Script_RejectsFileReflectionAndDirectives()
    {
        var file = await Assert.ThrowsAsync<ScriptCompilationException>(() =>
            Run("""var text = System.IO.File.ReadAllText("secret.txt");"""));
        Assert.Contains("System.IO", file.Message);

        var reflection = await Assert.ThrowsAsync<ScriptCompilationException>(() =>
            Run("""var type = typeof(object);"""));
        Assert.Contains("typeof", reflection.Message);

        var directive = await Assert.ThrowsAsync<ScriptCompilationException>(() =>
            Run("""#r "System.IO.FileSystem.dll"\nOutput.Text = "x";"""));
        Assert.Contains("#r", directive.Message);

        var catchAll = await Assert.ThrowsAsync<ScriptCompilationException>(() =>
            Run("""try { while (true) { } } catch { }"""));
        Assert.Contains("Catch-all", catchAll.Message);

        var task = await Assert.ThrowsAsync<ScriptCompilationException>(() =>
            Run("""var task = Task.Run(() => 1);"""));
        Assert.Contains("Task", task.Message);

        var gc = await Assert.ThrowsAsync<ScriptCompilationException>(() =>
            Run("""GC.Collect();"""));
        Assert.Contains("GC", gc.Message);
    }

    [Fact]
    public async Task Script_StopsInfiniteLoopWithBudget()
    {
        var stopwatch = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<ScriptTimeoutException>(() =>
            Run("""
                while (true) { }
                """, extra: """{"timeoutMs":50,"maxTicks":100}"""));
        stopwatch.Stop();
        Assert.Contains("tick budget", error.Message);
        Assert.True(stopwatch.ElapsedMilliseconds < 5000, $"timeout guard took {stopwatch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Script_RejectsUnsupportedInputAndMissingOutputs()
    {
        using var source = new Mat(8, 8, MatType.CV_8UC1, Scalar.All(1));
        var unsupported = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run("Output.Number = 1;", new() { ["a"] = Image(source) }));
        Assert.Contains("supported script input types", unsupported.Message);

        var missing = await Assert.ThrowsAsync<ScriptUserException>(() =>
            Run("var a = Input.Number(\"a\");", new() { ["a"] = VisionValue.Double(1) }));
        Assert.Contains("did not set any output", missing.Message);
    }

    [Fact]
    public async Task Script_EnforcesInputImageAndListBudgetsBeforeCopying()
    {
        using var source = new Mat(20, 20, MatType.CV_8UC3, Scalar.All(1));
        var imageError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run("Output.Number = 1;", new() { ["image"] = Image(source) }, extra: """{"maxImagePixels":100}"""));
        Assert.Contains("imageTooLarge", imageError.Message);

        var listError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run("Output.Number = 1;", new() { ["a"] = VisionValue.NumberList([1, 2, 3]) }, extra: """{"maxInputItems":2}"""));
        Assert.Contains("maxInputItems", listError.Message);
    }

    [Fact]
    public async Task Script_LimitsResultStringsNumbersAndTracksCreatedMats()
    {
        var stringError = await Assert.ThrowsAsync<ScriptUserException>(() =>
            Run("""Output.Result = "abcdefghijk";""", extra: """{"maxOutputBytes":4}"""));
        Assert.Contains("Output.Result exceeds", stringError.Message);

        var nanError = await Assert.ThrowsAsync<ScriptUserException>(() =>
            Run("Output.Result = double.NaN;"));
        Assert.Contains("must be finite", nanError.Message);

        // CreateMat registers the buffer with the execution; it is disposed on every exit path.
        var created = await Run("""
            var buffer = CreateMat(2, 2, MatType.CV_8UC1);
            buffer.SetTo(7);
            Output.Number = buffer.At<byte>(0, 0);
            """);
        Assert.Equal(7d, created.Outputs["number"].Require<double>("number"));

        var tooLarge = await Assert.ThrowsAsync<ScriptUserException>(() =>
            Run("var buffer = CreateMat(64, 64, MatType.CV_8UC1); Output.Number = 1;", extra: """{"maxImagePixels":100}"""));
        Assert.Contains("exceeds the image pixel limit", tooLarge.Message);
    }

    [Fact]
    public async Task Script_RuntimeErrorReportsOriginalScriptLine()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run("""
            var values = new int[1];
            Output.Number = values[2];
            """));
        Assert.Contains("line 2", error.Message);

        var loopError = await Assert.ThrowsAsync<InvalidOperationException>(() => Run("""
            var values = new int[1];
            for (var i = 0; i < 1; i++)
            {
                Output.Number = values[i + 1];
            }
            """));
        Assert.Contains("line 4", loopError.Message);

        var functionError = await Assert.ThrowsAsync<InvalidOperationException>(() => Run("""
            void Boom()
            {
                var values = new int[1];
                Output.Number = values[2];
            }
            Boom();
            """));
        Assert.Contains("line 4", functionError.Message);
    }

    [Fact]
    public async Task Script_UserFailureReportsOriginalScriptLine()
    {
        var failure = await Assert.ThrowsAsync<ScriptUserException>(() => Run("""
            var value = 1;
            Fail("E_TEST", "boom");
            """));
        Assert.Contains("line 2", failure.Message);
        Assert.Equal(2, failure.Line);

        var typeError = await Assert.ThrowsAsync<ScriptUserException>(() => Run("""
            Output.Number = Input.Text("a").Length;
            """, new() { ["a"] = VisionValue.Double(1) }));
        Assert.Contains("line 1", typeError.Message);
        Assert.Equal(1, typeError.Line);
    }

    [Fact]
    public async Task Script_RejectsMalformedJsonAndOversizedOutputImage()
    {
        var json = await Assert.ThrowsAsync<ScriptUserException>(() =>
            Run("""Output.Json = "not-json";"""));
        Assert.Contains("not valid JSON", json.Message);

        var image = await Assert.ThrowsAsync<ScriptUserException>(() =>
            Run("""
                Output.Image = new Mat(100, 100, MatType.CV_8UC1, Scalar.All(0));
                """, extra: """{"maxImagePixels":1000}"""));
        Assert.Contains("pixels", image.Message);
    }

    [Fact]
    public async Task Script_ConcurrentSameSourceAndLruEvictionWorkReliably()
    {
        var loaded = new ConcurrentQueue<(WeakReference Assembly, WeakReference Context, bool Collectible)>();
        AssemblyLoadEventHandler handler = (_, args) =>
        {
            if (args.LoadedAssembly.GetName().Name!.StartsWith("\u211B", StringComparison.Ordinal))
                loaded.Enqueue((new WeakReference(args.LoadedAssembly),
                    new WeakReference(AssemblyLoadContext.GetLoadContext(args.LoadedAssembly)), args.LoadedAssembly.IsCollectible));
        };
        AppDomain.CurrentDomain.AssemblyLoad += handler;
        try { await ExerciseScriptCacheAsync(); }
        finally { AppDomain.CurrentDomain.AssemblyLoad -= handler; }
        Assert.True(loaded.Count >= 66, $"Expected more loaded submissions than the 64-entry cache, observed {loaded.Count}.");
        Assert.All(loaded, entry => Assert.True(entry.Collectible, "Script assembly loaded into a non-collectible context."));
        for (var attempt = 0; attempt < 10 && loaded.Any(entry => entry.Assembly.IsAlive || entry.Context.IsAlive); attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Assert.All(loaded, entry => Assert.False(entry.Assembly.IsAlive, "Completed script assembly is still rooted."));
        Assert.All(loaded, entry => Assert.False(entry.Context.IsAlive, "Completed script load context is still rooted."));
    }

    [Fact]
    public async Task Script_CachedCompilationDoesNotShareStaticSubmissionState()
    {
        const string source = "class Counter { public static int Value; } Output.Number = ++Counter.Value;";
        for (var i = 0; i < 3; i++)
        {
            var result = await Run(source);
            Assert.Equal(1d, result.Outputs["number"].Require<double>("number"));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ExerciseScriptCacheAsync()
    {
        var sharedSource = "Output.Number = 42;";
        var concurrentRuns = Enumerable.Range(0, 6).Select(_ => Run(sharedSource));
        var results = await Task.WhenAll(concurrentRuns);
        Assert.All(results, res => Assert.Equal(42d, res.Outputs["number"].Require<double>("number")));

        // Compiling more than MaxCachedScripts (64) distinct scripts keeps recently used scripts valid.
        for (var i = 0; i < 66; i++)
        {
            var res = await Run($"Output.Number = {i + 100};");
            Assert.Equal((double)(i + 100), res.Outputs["number"].Require<double>("number"));
        }

        // Faulted compilation is never poisoned in the cache across retries.
        await Assert.ThrowsAnyAsync<Exception>(() => Run("Output.Number = undefinedSymbol;"));
        await Assert.ThrowsAnyAsync<Exception>(() => Run("Output.Number = undefinedSymbol;"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("var a = new int[1]; Output.Number = a[2];"));
        await Assert.ThrowsAsync<ScriptUserException>(() => Run("Fail(\"E_TEST\", \"unload after failure\");"));
        await Assert.ThrowsAsync<ScriptTimeoutException>(() => Run("while (true) { }", extra: """{"maxTicks":100}"""));
    }

    private static async Task<NodeExecutorResult> Run(
        string source,
        Dictionary<string, VisionValue>? inputs = null,
        string? extra = null,
        IScriptApprovalStore? approvals = null)
    {
        inputs ??= [];
        var parameters = new Dictionary<string, JsonElement>
        {
            ["source"] = JsonSerializer.SerializeToElement(source),
            ["scriptApproved"] = JsonSerializer.SerializeToElement(true),
            ["approvedSourceSha256"] = JsonSerializer.SerializeToElement(Hash(source))
        };
        if (extra is not null)
        {
            foreach (var pair in JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(extra)!)
                parameters[pair.Key] = pair.Value;
        }
        // 门禁并行跑测试时，250ms 默认预算会让与超时无关的用例偶发 ScriptTimeoutException；
        // 这里统一放宽到 5s，专门验证超时守卫的用例仍显式传自己的短预算。
        parameters.TryAdd("timeoutMs", JsonSerializer.SerializeToElement(5000));
        var node = new NodeDefinition("n1", "script.csharp", null, null, parameters);
        try
        {
            var approvalStore = approvals ?? new TestApprovalStore(Hash(source));
            return await new CSharpScriptNode(new InProcessScriptExecutionBackend(), approvalStore)
                .ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
        }
        finally
        {
            foreach (var value in inputs.Values) (value.Value as IDisposable)?.Dispose();
        }
    }

    private static VisionValue Image(Mat mat) => VisionValue.Image(VisionImage.Own(mat.Clone()));

    private static string Hash(string source) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));

    private sealed class TestApprovalStore(string? approvedHash = null, bool revoked = false) : IScriptApprovalStore
    {
        public Task<ScriptApprovalRecord?> FindAsync(string sourceSha256, CancellationToken cancellationToken = default)
            => Task.FromResult<ScriptApprovalRecord?>(
                approvedHash is not null && string.Equals(approvedHash, sourceSha256, StringComparison.OrdinalIgnoreCase)
                    ? new ScriptApprovalRecord(sourceSha256, "approver@test", "Administrator", DateTimeOffset.UtcNow,
                        revoked, revoked ? "revoker@test" : null, revoked ? DateTimeOffset.UtcNow : null)
                    : null);
    }
}
