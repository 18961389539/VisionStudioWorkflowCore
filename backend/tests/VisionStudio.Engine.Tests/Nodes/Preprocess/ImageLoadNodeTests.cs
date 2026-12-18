using System.Buffers.Binary;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 离线读图（image.load）测试。
/// 覆盖：文件/目录两种模式、自然排序、sequence 端口、越界策略、灰度/位深、体积上限、路径授权。
/// </summary>
public sealed class ImageLoadNodeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vs-load-" + Guid.NewGuid().ToString("N"));

    public ImageLoadNodeTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* 清理失败不影响结论 */ }
    }

    [Fact]
    public async Task FileMode_ReadsSingleImageAndReportsMetadata()
    {
        var path = WriteImage("img10.png", 10, 6);

        var result = await Run(Node(), S(("path", path)));

        using var image = Image(result);
        Assert.Equal(10, image.Width);
        Assert.Equal(6, image.Height);
        Assert.Equal(1L, result.Outputs["frameCount"].Require<long>("frameCount"));
        Assert.Equal(0L, result.Outputs["sequence"].Require<long>("sequence"));
        Assert.Equal("img10.png", result.Outputs["fileName"].Require<string>("fileName"));
        Assert.Equal(8L, result.Outputs["bitDepth"].Require<long>("bitDepth"));
    }

    [Fact]
    public async Task FolderMode_UsesNaturalOrderSoBatchesAreReproducible()
    {
        WriteImage("img1.png", 1, 1);
        WriteImage("img2.png", 2, 2);
        WriteImage("img10.png", 10, 10);

        // 自然排序 = img1, img2, img10；字典序会得到 img1, img10, img2，跑批不可复现。
        var widths = new List<int>();
        foreach (var index in new[] { 0, 1, 2 })
        {
            var result = await Run(Node(("index", index.ToString())), S(("path", _root)));
            using var image = Image(result);
            widths.Add(image.Width);
            Assert.Equal(3L, result.Outputs["frameCount"].Require<long>("frameCount"));
        }
        Assert.Equal([1, 2, 10], widths);
    }

    [Fact]
    public async Task SequencePortOverridesIndexAndSupportsWrap()
    {
        WriteImage("img1.png", 1, 1);
        WriteImage("img2.png", 2, 2);

        // 参数 index=0，端口 sequence=3，wrap 后取 3 % 2 = 1 → 第二张。
        var result = await Run(Node(("index", "0"), ("indexPolicy", "wrap")),
            [("path", VisionValue.String(_root)), ("sequence", VisionValue.Integer(3))]);

        using var image = Image(result);
        Assert.Equal(2, image.Width);
        Assert.Equal(1L, result.Outputs["sequence"].Require<long>("sequence"));
    }

    [Fact]
    public async Task OutOfRangeIndexFailsWithFrameCount()
    {
        WriteImage("a.png", 4, 4);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(Node(("index", "3")), S(("path", _root))));
        Assert.Contains("has 1 frames", error.Message);
    }

    [Fact]
    public async Task ColorModeGrayscaleProducesSingleChannel()
    {
        var path = WriteImage("color.png", 8, 8, channels: 3);

        var result = await Run(Node(("colorMode", "gray")), S(("path", path)));
        using var image = Image(result);
        Assert.Equal(1L, result.Outputs["channels"].Require<long>("channels"));
    }

    [Fact]
    public async Task SixteenBitImagesKeepTheirDepth()
    {
        var path = Path.Combine(_root, "deep16.png");
        using (var mat = new Mat(4, 4, MatType.CV_16UC1, Scalar.All(4000)))
            Cv2.ImWrite(path, mat);

        var result = await Run(Node(), S(("path", path)));
        using var image = Image(result);
        Assert.Equal(16L, result.Outputs["bitDepth"].Require<long>("bitDepth"));
    }

    [Fact]
    public async Task OversizeFileIsRejectedBeforeDecoding()
    {
        var path = Path.Combine(_root, "huge.png");
        File.WriteAllBytes(path, new byte[2 * 1024 * 1024]);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(Node(("maxMegabytes", "1")), S(("path", path))));
        Assert.Contains("maxMegabytes=1", error.Message);
    }

    [Fact]
    public async Task StoredDimensionsAbovePixelBudgetAreRejectedBeforeDecoding()
    {
        var path = WriteImage("bomb.png", 1, 1);
        var bytes = await File.ReadAllBytesAsync(path);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16, 4), 50_000);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20, 4), 50_000);
        await File.WriteAllBytesAsync(path, bytes);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(Node(("maxPixels", "1000")), S(("path", path))));

        Assert.Contains("pixelBudgetExceeded", error.Message);
        Assert.Contains("50000x50000", error.Message);
    }

    [Fact]
    public async Task ValidImageStaysBelowThePixelBudget()
    {
        var path = WriteImage("normal.png", 20, 10);

        var result = await Run(Node(("maxPixels", "1000")), S(("path", path)));

        using var image = Image(result);
        Assert.Equal((20, 10), (image.Width, image.Height));
        Assert.Contains("\"maxPixels\":1000", result.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task UnauthorizedPathIsRejectedWithActionableMessage()
    {
        var outside = Path.Combine(Path.GetTempPath(), "vs-not-authorized-" + Guid.NewGuid().ToString("N") + ".png");
        File.WriteAllBytes(outside, [0x89, 0x50]);
        try
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(Node(), S(("path", outside))));
            Assert.Contains("ReplayInputRoots", error.Message);
        }
        finally { File.Delete(outside); }
    }

    [Fact]
    public async Task MissingHostResolverRejectsReadsInsteadOfFallingBackToArbitraryPaths()
    {
        var path = WriteImage("img1.png", 1, 1);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ImageLoadNode().ExecuteAsync(new NodeExecutionContext(new Dictionary<string, VisionValue> { ["path"] = VisionValue.String(path) }),
                Node(), CancellationToken.None).AsTask());
        Assert.Contains("host file-read authorization", error.Message);
    }

    [Fact]
    public async Task NonImageExtensionAndUndecodableFileFail()
    {
        var text = Path.Combine(_root, "notes.txt");
        File.WriteAllText(text, "not an image");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(Node(), S(("path", text))));

        var broken = Path.Combine(_root, "broken.png");
        File.WriteAllBytes(broken, [0x89, 0x50, 0x4E, 0x47, 0x00]);
        await Assert.ThrowsAsync<InvalidDataException>(() => Run(Node(), S(("path", broken))));
    }

    [Fact]
    public async Task CapturedManifestKeepsFileOrderAndReportsContentChangesAndMissingImages()
    {
        WriteImage("img2.png", 2, 4);
        var later = WriteImage("img10.png", 10, 4);
        var captured = await Run(Node(("captureManifest", "true")), S(("path", _root)));
        using var preview = Image(captured);
        var manifest = captured.Outputs["manifestJson"].Require<string>("manifestJson");

        WriteImage("img1.png", 1, 4);
        var saved = Node(("pathMode", "manifest"), ("manifestJson", manifest));
        var replay = await Run(saved, S(("path", _root)));
        using var replayImage = Image(replay);
        Assert.Equal(2, replayImage.Width);
        Assert.Equal(2L, replay.Outputs["frameCount"].Require<long>("frameCount"));

        WriteImage("img2.png", 7, 4);
        var changed = await Assert.ThrowsAsync<InvalidDataException>(() => Run(saved, S(("path", _root))));
        Assert.Contains("content changed: 'img2.png'", changed.Message);

        File.Delete(later);
        var missing = await Assert.ThrowsAsync<FileNotFoundException>(() =>
            Run(Node(("pathMode", "manifest"), ("manifestJson", manifest), ("index", "1")), S(("path", _root))));
        Assert.Contains("missing: 'img10.png'", missing.Message);
    }

    [Fact]
    public async Task ManifestRejectsTraversalEntries()
    {
        var manifest = JsonSerializer.Serialize(new { version = 1, files = new[] { new { path = "../outside.png", sha256 = new string('0', 64) } } });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(Node(("pathMode", "manifest"), ("manifestJson", manifest)), S(("path", _root))));
        Assert.Contains("relative image paths", error.Message);
    }

    [Fact]
    public async Task TiffPageIsIndependentOfFrameIndexAndWorksWithManifest()
    {
        var path = Path.Combine(_root, "img2.tiff");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "replay-two-page.tiff"), path);
        WriteImage("img1.png", 3, 4);

        var captured = await Run(Node(("captureManifest", "true")), S(("path", _root)));
        using var preview = Image(captured);
        var manifest = captured.Outputs["manifestJson"].Require<string>("manifestJson");
        var result = await Run(Node(("pathMode", "manifest"), ("manifestJson", manifest), ("index", "1"), ("pageIndex", "1")), S(("path", _root)));
        using var page = Image(result);
        Assert.Equal((11, 12), (page.Width, page.Height));
        Assert.Equal((byte)210, page.Mat.At<byte>(0, 0));
        Assert.Equal(1L, result.Outputs["pageIndex"].Require<long>("pageIndex"));
        Assert.Equal(1L, result.Outputs["sequence"].Require<long>("sequence"));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Run(Node(("pageIndex", "2")), S(("path", path))));
        Assert.Contains("has 2 pages", error.Message);
    }

    [Fact]
    public async Task FileMode_RejectsSymlinkInsideAuthorizedRoot()
    {
        var target = WriteImage("real.png", 8, 8);
        var link = Path.Combine(_root, "link.png");
        try { File.CreateSymbolicLink(link, target); }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return; // 无符号链接权限的环境跳过，安全逻辑仍由目录枚举用例覆盖。
        }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(Node(), S(("path", link))));
        Assert.Contains("reparsePointDenied", error.Message);
    }

    [Fact]
    public async Task FolderMode_ExtensionWhitelistIgnoresSidecarsAndRestrictsSelection()
    {
        WriteImage("img1.png", 1, 1);
        WriteImage("img2.jpg", 2, 2, channels: 3);
        File.WriteAllText(Path.Combine(_root, "img1.png.json"), "{}");
        File.WriteAllText(Path.Combine(_root, "notes.txt"), "sidecar text");
        File.WriteAllText(Path.Combine(_root, "img1.xmp"), "<xmp/>");

        var defaults = await Run(Node(("index", "0")), S(("path", _root)));
        using var defaultImage = Image(defaults);
        Assert.Equal(2L, defaults.Outputs["frameCount"].Require<long>("frameCount"));
        Assert.Equal("img1.png", defaults.Outputs["fileName"].Require<string>("fileName"));

        var pngOnly = await Run(Node(("allowedExtensions", "png")), S(("path", _root)));
        using var pngImage = Image(pngOnly);
        Assert.Equal(1L, pngOnly.Outputs["frameCount"].Require<long>("frameCount"));
        Assert.Equal("img1.png", pngOnly.Outputs["fileName"].Require<string>("fileName"));
        Assert.Contains("\"allowedExtensions\":\".png\"", pngOnly.Outputs["diagnostics"].Require<string>("diagnostics"));

        var unsupported = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(Node(("allowedExtensions", ".png,.txt")), S(("path", _root))));
        Assert.Contains("unsupported extension", unsupported.Message);
    }

    [Fact]
    public async Task FolderMode_PreviewsNaturallySortedEndpointsAndEffectiveSequenceAfterWrap()
    {
        WriteImage("img10.png", 10, 10);
        WriteImage("img2.png", 2, 2);
        WriteImage("img1.png", 1, 1);

        var result = await Run(Node(("index", "4"), ("indexPolicy", "wrap")), S(("path", _root)));
        using var image = Image(result);

        Assert.Equal(1L, result.Outputs["sequence"].Require<long>("sequence"));
        Assert.Equal(3L, result.Outputs["frameCount"].Require<long>("frameCount"));
        Assert.Equal("img1.png", result.Outputs["firstFile"].Require<string>("firstFile"));
        Assert.Equal("img10.png", result.Outputs["lastFile"].Require<string>("lastFile"));
        Assert.Equal("img2.png", result.Outputs["fileName"].Require<string>("fileName"));
        Assert.Equal(2, image.Width);
        Assert.Equal("img1.png", result.Summary["firstFile"]);
        Assert.Equal("img10.png", result.Summary["lastFile"]);
        Assert.Equal(4L, Convert.ToInt64(result.Summary["requestedIndex"]));
        var diagnostics = result.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.Contains("\"firstFile\":\"img1.png\"", diagnostics);
        Assert.Contains("\"lastFile\":\"img10.png\"", diagnostics);
        Assert.Contains("\"sequence\":1", diagnostics);
    }

    [Fact]
    public async Task ManifestMode_OptionalHashVerificationDetectsReplacementOnlyWhenEnabled()
    {
        WriteImage("img1.png", 2, 4);
        var captured = await Run(Node(("captureManifest", "true")), S(("path", _root)));
        using var preview = Image(captured);
        var manifest = captured.Outputs["manifestJson"].Require<string>("manifestJson");
        WriteImage("img1.png", 7, 4);

        var enforced = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Run(Node(("pathMode", "manifest"), ("manifestJson", manifest)), S(("path", _root))));
        Assert.Contains("content changed: 'img1.png'", enforced.Message);
        Assert.Contains("SHA-256 mismatch", enforced.Message);

        var skipped = await Run(Node(("pathMode", "manifest"), ("manifestJson", manifest), ("verifyManifestHashes", "false")), S(("path", _root)));
        using var replaced = Image(skipped);
        Assert.Equal(7, replaced.Width);
        var diagnostics = skipped.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.Contains("\"verifyManifestHashes\":false", diagnostics);
        Assert.Contains("\"manifestHashesVerified\":false", diagnostics);
        Assert.Equal(false, skipped.Summary["manifestHashesVerified"]);

        File.Delete(Path.Combine(_root, "img1.png"));
        var missing = await Assert.ThrowsAsync<FileNotFoundException>(() =>
            Run(Node(("pathMode", "manifest"), ("manifestJson", manifest), ("verifyManifestHashes", "false")), S(("path", _root))));
        Assert.Contains("missing: 'img1.png'", missing.Message);
    }

    [Fact]
    public void ExifOrientationTransformsMatchStandardExifOrientations()
    {
        using var source = new Mat(2, 3, MatType.CV_8UC1);
        for (var y = 0; y < 2; y++)
            for (var x = 0; x < 3; x++)
                source.Set(y, x, (byte)(y * 3 + x));
        var expected = new Dictionary<int, byte[][]>
        {
            [2] = [[2, 1, 0], [5, 4, 3]],
            [3] = [[5, 4, 3], [2, 1, 0]],
            [4] = [[3, 4, 5], [0, 1, 2]],
            [5] = [[0, 3], [1, 4], [2, 5]],
            [6] = [[3, 0], [4, 1], [5, 2]],
            [7] = [[5, 2], [4, 1], [3, 0]],
            [8] = [[2, 5], [1, 4], [0, 3]]
        };
        foreach (var (orientation, rows) in expected)
        {
            using var transformed = ImageExifOrientation.ApplyOrientation(source.Clone(), orientation);
            Assert.Equal(rows.Length, transformed.Rows);
            Assert.Equal(rows[0].Length, transformed.Cols);
            for (var y = 0; y < rows.Length; y++)
                for (var x = 0; x < rows[0].Length; x++)
                    Assert.Equal(rows[y][x], transformed.At<byte>(y, x));
        }
    }

    [Fact]
    public async Task ExifOrientation_ExplicitOptionsControlColorImageRotation()
    {
        var path = WriteJpegWithExifOrientation("rot6.jpg", 6);
        Assert.Equal(6, ImageExifOrientation.Read(File.ReadAllBytes(path), ".jpg"));
        Assert.Null(ImageExifOrientation.Read([1, 2, 3], ".jpg"));

        var autoColor = await Run(Node(("colorMode", "color")), S(("path", path)));
        using (var image = Image(autoColor)) Assert.Equal((2, 4), (image.Width, image.Height));
        var autoPreserve = await Run(Node(("colorMode", "preserve")), S(("path", path)));
        using (var image = Image(autoPreserve)) Assert.Equal((4, 2), (image.Width, image.Height));
        var applyPreserve = await Run(Node(("colorMode", "preserve"), ("exifOrientation", "apply")), S(("path", path)));
        using (var image = Image(applyPreserve)) Assert.Equal((2, 4), (image.Width, image.Height));
        var applyColor = await Run(Node(("colorMode", "color"), ("exifOrientation", "apply")), S(("path", path)));
        using (var image = Image(applyColor)) Assert.Equal((2, 4), (image.Width, image.Height));
        var ignoreColor = await Run(Node(("colorMode", "color"), ("exifOrientation", "ignore")), S(("path", path)));
        using (var image = Image(ignoreColor)) Assert.Equal((4, 2), (image.Width, image.Height));
        var ignoreGray = await Run(Node(("colorMode", "gray"), ("exifOrientation", "ignore")), S(("path", path)));
        using (var image = Image(ignoreGray))
        {
            Assert.Equal((4, 2), (image.Width, image.Height));
            Assert.Equal(1L, ignoreGray.Outputs["channels"].Require<long>("channels"));
        }
        Assert.Equal(6L, Convert.ToInt64(applyColor.Summary["exifOrientationTag"]));
        var diagnostics = applyColor.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.Contains("\"exifOrientation\":\"apply\"", diagnostics);
        Assert.Contains("\"exifOrientationTag\":6", diagnostics);
    }

    [Fact]
    public async Task ManifestMode_ExifOrientationApplyWorksForVerifiedBytesPath()
    {
        WriteJpegWithExifOrientation("rot6.jpg", 6);
        var captured = await Run(Node(("captureManifest", "true")), S(("path", _root)));
        using var preview = Image(captured);
        Assert.Equal((4, 2), (preview.Width, preview.Height));
        var manifest = captured.Outputs["manifestJson"].Require<string>("manifestJson");

        var replay = await Run(Node(("pathMode", "manifest"), ("manifestJson", manifest), ("exifOrientation", "apply")), S(("path", _root)));
        using var image = Image(replay);
        Assert.Equal((2, 4), (image.Width, image.Height));
        Assert.Equal(6L, Convert.ToInt64(replay.Summary["exifOrientationTag"]));
    }

    [Fact]
    public void Catalog_DeclaresWhitelistHashToggleExifOptionAndEndpointOutputs()
    {
        var item = BuiltInNodeCatalog.Require("image.load");
        Assert.Equal(".png,.bmp,.jpg,.jpeg,.tif,.tiff,.dng", Assert.Single(item.Parameters, parameter => parameter.Name == "allowedExtensions").DefaultValue);
        Assert.Equal(true, Assert.Single(item.Parameters, parameter => parameter.Name == "verifyManifestHashes").DefaultValue);
        var exif = Assert.Single(item.Parameters, parameter => parameter.Name == "exifOrientation");
        Assert.Equal("auto", exif.DefaultValue);
        Assert.NotNull(exif.Options);
        Assert.Contains(exif.Options!, option => option.Value == "apply");
        Assert.Contains(exif.Options!, option => option.Value == "ignore");
        Assert.Contains(item.Outputs, port => port.Name == "firstFile" && port.DataType == VisionDataType.String);
        Assert.Contains(item.Outputs, port => port.Name == "lastFile" && port.DataType == VisionDataType.String);
    }

    [Fact]
    public async Task DngFile_DecodesBilinearDemosaic()
    {
        // 4x4 RGGB 马赛克：R=100 G=200 B=40（16 位存储，1/257 口径应回到 8 位原值）。
        var mosaic = new ushort[16];
        for (var y = 0; y < 4; y++)
        for (var x = 0; x < 4; x++)
            mosaic[y * 4 + x] = (ushort)((x % 2 == 0, y % 2 == 0) switch
            {
                (true, true) => 257 * 100,   // R
                (false, true) => 257 * 200,  // G
                (true, false) => 257 * 200,  // G
                _ => 257 * 40                // B
            });
        var path = WriteDng("sample.dng", 4, 4, 16, mosaic);

        var result = await Run(Node(), S(("path", path)));

        using var image = Image(result);
        Assert.Equal(4, image.Width);
        Assert.Equal(4, image.Height);
        Assert.Equal(3, image.Mat.Channels());
        var centre = image.Mat.At<Vec3b>(1, 1);
        Assert.Equal(40, centre.Item0);   // B
        Assert.Equal(200, centre.Item1);  // G
        Assert.Equal(100, centre.Item2);  // R
        Assert.Contains("dng-demosaic", result.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task DngFile_RejectsUnsupportedCompressionWithReasonCode()
    {
        var path = WriteDng("lzw.dng", 4, 4, 8, new ushort[16], compression: 5);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(Node(), S(("path", path))));
        Assert.Contains("unsupported: compression=5", error.Message);
    }

    [Fact]
    public async Task VideoFile_LoadsIndexedFrames()
    {
        var path = Path.Combine(_root, "clip.avi");
        var writer = new VideoWriter(path, VideoWriter.FourCC('M', 'J', 'P', 'G'), 10, new Size(16, 12), true);
        Assert.True(writer.IsOpened(), "VideoWriter (MJPG/AVI) unavailable in this environment");
        for (var frame = 0; frame < 8; frame++)
        {
            using var mat = new Mat(12, 16, MatType.CV_8UC3, new Scalar(frame * 30, 100, 200));
            writer.Write(mat);
        }
        writer.Release();

        var result = await Run(Node(("index", "3")), S(("path", path)));
        using var image = Image(result);
        Assert.Equal(8L, result.Outputs["frameCount"].Require<long>("frameCount"));
        Assert.Equal(3L, result.Outputs["sequence"].Require<long>("sequence"));
        // MJPG 有损，只断言通道趋势：第 3 帧 B≈90 明显亮于第 0 帧的 0。
        Assert.True(image.Mat.At<Vec3b>(6, 8).Item0 > 20);

        var first = await Run(Node(), S(("path", path)));
        using var firstImage = Image(first);
        Assert.Equal(0L, first.Outputs["sequence"].Require<long>("sequence"));
        Assert.True(firstImage.Mat.At<Vec3b>(6, 8).Item0 < 25);

        var outOfRange = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(Node(("index", "99")), S(("path", path))));
        Assert.Contains("out of range", outOfRange.Message);
    }

    // ===== 夹具 =====

    private string WriteJpegWithExifOrientation(string name, int orientation, int width = 4, int height = 2)
    {
        var path = Path.Combine(_root, name);
        using var mat = new Mat(height, width, MatType.CV_8UC3, new Scalar(40, 120, 200));
        Assert.True(Cv2.ImEncode(".jpg", mat, out var jpeg, [new ImageEncodingParam(ImwriteFlags.JpegQuality, 100)]));
        var tiff = new byte[26];
        tiff[0] = 0x49; tiff[1] = 0x49; tiff[2] = 0x2A; tiff[3] = 0x00;
        tiff[4] = 8;
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(8, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(10, 2), 0x0112);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(12, 2), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(14, 4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(18, 2), (ushort)orientation);
        var length = 2 + 6 + tiff.Length;
        using var output = new MemoryStream();
        output.Write(jpeg, 0, 2);
        output.WriteByte(0xFF);
        output.WriteByte(0xE1);
        output.WriteByte((byte)(length >> 8));
        output.WriteByte((byte)(length & 0xFF));
        output.Write("Exif\0\0"u8);
        output.Write(tiff);
        output.Write(jpeg, 2, jpeg.Length - 2);
        File.WriteAllBytes(path, output.ToArray());
        return path;
    }

    private string WriteImage(string name, int width, int height, int channels = 1)
    {
        var path = Path.Combine(_root, name);
        var type = channels == 3 ? MatType.CV_8UC3 : MatType.CV_8UC1;
        using var mat = new Mat(height, width, type, Scalar.All(200));
        Cv2.ImWrite(path, mat);
        return path;
    }

    /// <summary>手写最小 TIFF-CFA（未压缩条带，8/16 位，单采样，CFAPattern=RGGB）作为 DNG 夹具。</summary>
    private string WriteDng(string name, int width, int height, byte bits, ushort[] mosaic, ushort compression = 1)
    {
        var bytesPerSample = bits == 8 ? 1 : 2;
        var strip = new byte[width * height * bytesPerSample];
        for (var i = 0; i < mosaic.Length; i++)
        {
            if (bits == 8) strip[i] = (byte)mosaic[i];
            else BinaryPrimitives.WriteUInt16LittleEndian(strip.AsSpan(i * 2), mosaic[i]);
        }

        const int ifdOffset = 8;
        const int entryCount = 11;
        var dataOffset = ifdOffset + 2 + entryCount * 12 + 4;
        var file = new byte[dataOffset + strip.Length];
        file[0] = (byte)'I';
        file[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), ifdOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(ifdOffset), entryCount);
        var entry = ifdOffset + 2;
        void Entry(ushort tag, ushort type, uint count, uint value)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(entry), tag);
            BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(entry + 2), type);
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(entry + 4), count);
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(entry + 8), value);
            entry += 12;
        }
        Entry(254, 4, 1, 0);                          // NewSubfileType 主图
        Entry(256, 4, 1, (uint)width);
        Entry(257, 4, 1, (uint)height);
        Entry(258, 3, 1, bits);
        Entry(259, 3, 1, compression);
        Entry(262, 3, 1, 32803);                      // PhotometricInterpretation = CFA
        Entry(273, 4, 1, (uint)dataOffset);           // StripOffsets
        Entry(277, 3, 1, 1);                          // SamplesPerPixel
        Entry(278, 4, 1, (uint)height);               // RowsPerStrip
        Entry(279, 4, 1, (uint)strip.Length);         // StripByteCounts
        Entry(33423, 1, 4, BitConverter.ToUInt32([0, 1, 1, 2], 0)); // CFAPattern RGGB
        Array.Copy(strip, 0, file, dataOffset, strip.Length);

        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, file);
        return path;
    }

    private Task<NodeExecutorResult> Run(NodeDefinition node, (string Port, VisionValue Value)[] inputs)
        => new ImageLoadNode(new AllowRootResolver(_root))
            .ExecuteAsync(new NodeExecutionContext(inputs.ToDictionary(x => x.Port, x => x.Value, StringComparer.OrdinalIgnoreCase)), node, CancellationToken.None)
            .AsTask();

    private static (string Port, VisionValue Value)[] S(params (string Port, string Value)[] inputs)
        => inputs.Select(item => (item.Port, VisionValue.String(item.Value))).ToArray();

    private static VisionImage Image(NodeExecutorResult result) => result.Outputs["image"].Require<VisionImage>("image");

    private static NodeDefinition Node(params (string Key, string Value)[] parameters)
    {
        if (parameters.Length == 0) return new NodeDefinition("n1", "image.load", null, null, null);
        var payload = parameters.ToDictionary(item => item.Key, item => (object)item.Value);
        return new NodeDefinition("n1", "image.load", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(payload)));
    }

    /// <summary>只放行指定根目录的授权器；根目录外一律返回 null（拒绝）。</summary>
    private sealed class AllowRootResolver(string root) : IReplayInputResolver
    {
        public string? Resolve(string requestedPath)
        {
            if (string.IsNullOrWhiteSpace(requestedPath)) return null;
            var full = Path.GetFullPath(requestedPath);
            var normalizedRoot = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
            return (Path.TrimEndingDirectorySeparator(full) + Path.DirectorySeparatorChar).StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase)
                ? full
                : null;
        }
    }
}
