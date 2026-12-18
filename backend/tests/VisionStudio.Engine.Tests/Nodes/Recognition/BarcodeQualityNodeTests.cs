using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 条码质量指标测试。用合成棋盘格构造已知 SC/MOD/AN，验证分级与边界。
/// 注意：这是"指示性等级"的实现，测试验证的是本节点的口径，不是 ISO 认证能力。
/// </summary>
public sealed class BarcodeQualityNodeTests
{
    [Fact]
    public async Task HighContrastCheckerboardGradesA()
    {
        using var image = Checkerboard(cells: 10, cellPx: 8, dark: 20, light: 220);

        var result = await Run(image, Node(("rows", "10"), ("cols", "10")));

        Assert.Equal(200d, result.Outputs["symbolContrast"].Require<double>("symbolContrast"), 0.5);
        Assert.True(result.Outputs["modulation"].Require<double>("modulation") > 0.9);
        Assert.True(result.Outputs["axialNonUniformity"].Require<double>("axialNonUniformity") < 0.02);
        Assert.Equal("A", result.Outputs["grade"].Require<string>("grade"));
        Assert.Equal(4d, result.Outputs["numericGrade"].Require<double>("numericGrade"), 1e-9);
        Assert.True(result.Outputs["pass"].Require<bool>("pass"));
        Assert.Equal("unverified", result.Outputs["decodeStatus"].Require<string>("decodeStatus"));
        Assert.Contains("Legacy grading", result.Outputs["diagnostics"].Require<string>("diagnostics"));
        // 棋盘格深色单元约占一半。
        Assert.Equal(0.5d, result.Outputs["darkFraction"].Require<double>("darkFraction"), 0.02);
    }

    [Theory]
    [InlineData(null, "unverified")]
    [InlineData(true, "decoded")]
    [InlineData(false, "failed")]
    public async Task RequireDecodeDistinguishesAllThreeStates(bool? decodeOk, string status)
    {
        using var image = Checkerboard(cells: 10, cellPx: 8, dark: 20, light: 220);
        var node = Node(("rows", "10"), ("cols", "10"), ("decodePolicy", "requireDecode"));
        var result = decodeOk is { } decoded
            ? await Run(image, node, ("decodeOk", VisionValue.Boolean(decoded)))
            : await Run(image, node);

        Assert.Equal(status, result.Outputs["decodeStatus"].Require<string>("decodeStatus"));
        Assert.Equal(decodeOk == false ? "F" : "A", result.Outputs["grade"].Require<string>("grade"));
        if (decodeOk is { } expected)
            Assert.Equal(expected, result.Outputs["pass"].Require<bool>("pass"));
        else
            Assert.False(result.Outputs.ContainsKey("pass"));
    }

    [Fact]
    public async Task RequireDecodeReportsFlatUndecodableImageAsNg()
    {
        using var image = new Mat(40, 40, MatType.CV_8UC1, Scalar.All(0));
        var result = await Run(image, Node(("decodePolicy", "requireDecode")), ("decodeOk", VisionValue.Boolean(false)));

        Assert.Equal(0d, result.Outputs["symbolContrast"].Require<double>("symbolContrast"));
        Assert.Equal(0d, result.Outputs["modulation"].Require<double>("modulation"));
        Assert.Equal("F", result.Outputs["grade"].Require<string>("grade"));
        Assert.False(result.Outputs["pass"].Require<bool>("pass"));
    }

    [Fact]
    public async Task LowContrastIsCappedByContrastGrade()
    {
        // SC=50 → 对比度 C；调制与轴向都很好，总等级仍取最差项。
        using var image = Checkerboard(cells: 10, cellPx: 8, dark: 100, light: 150);

        var result = await Run(image, Node(("rows", "10"), ("cols", "10")));
        Assert.Equal("C", result.Outputs["grade"].Require<string>("grade"));

        // minGrade=B 时 C 不合格。
        var strict = await Run(image, Node(("rows", "10"), ("cols", "10"), ("minGrade", "B")));
        Assert.False(strict.Outputs["pass"].Require<bool>("pass"));
    }

    [Fact]
    public async Task AxialNonUniformityCatchesBrightnessGradient()
    {
        // 左右半区亮度差很大：SC 仍高，但 AN 应把等级压到 F。
        using var image = GradientCheckerboard(leftLight: 250, rightLight: 150, dark: 30);

        var result = await Run(image, Node(("rows", "10"), ("cols", "10")));
        Assert.True(result.Outputs["axialNonUniformity"].Require<double>("axialNonUniformity") > 0.12);
        Assert.Equal("F", result.Outputs["grade"].Require<string>("grade"));
    }

    [Fact]
    public async Task UndecodableSymbolGradesFImmediately()
    {
        using var image = Checkerboard(cells: 10, cellPx: 8, dark: 20, light: 220);

        var result = await Run(image, Node(("rows", "10"), ("cols", "10")), ("decodeOk", VisionValue.Boolean(false)));

        // 指标本身是 A，但解码失败按 ISO 直接 F。
        Assert.True(result.Outputs["modulation"].Require<double>("modulation") > 0.9);
        Assert.Equal("F", result.Outputs["grade"].Require<string>("grade"));
        Assert.False(result.Outputs["pass"].Require<bool>("pass"));
    }

    [Fact]
    public async Task WholeRoiModeEmitsContrastOnly()
    {
        using var image = Checkerboard(cells: 10, cellPx: 8, dark: 20, light: 220);

        var result = await Run(image, Node(("gridMode", "whole")));
        Assert.Equal(200d, result.Outputs["symbolContrast"].Require<double>("symbolContrast"), 0.5);
        // 没有网格就没有调制/轴向指标，不输出这两个端口（避免给出无依据的数字）。
        Assert.False(result.Outputs.ContainsKey("modulation"));
        Assert.False(result.Outputs.ContainsKey("axialNonUniformity"));
        Assert.Equal("A", result.Outputs["grade"].Require<string>("grade"));
    }

    [Fact]
    public async Task CellSizeModeDerivesGridFromPitch()
    {
        using var image = Checkerboard(cells: 10, cellPx: 8, dark: 20, light: 220);

        var result = await Run(image, Node(("gridMode", "cellsize"), ("cellSizePx", "8")));
        Assert.Equal("A", result.Outputs["grade"].Require<string>("grade"));
        Assert.True(result.Outputs["modulation"].Require<double>("modulation") > 0.9);
    }

    [Fact]
    public async Task RoiRestrictsTheGridToTheSymbol()
    {
        // 200x200 亮场，只在 (10,10) 放一块 80x80 的 10x10 棋盘格。
        using var mat = new Mat(200, 200, MatType.CV_8UC1, Scalar.All(240));
        using (var pattern = Checkerboard(cells: 10, cellPx: 8, dark: 20, light: 220))
        using (var target = new Mat(mat, new Rect(10, 10, 80, 80)))
            pattern.Mat.CopyTo(target);

        // 不接 ROI：网格摊到整幅图，单元均值被背景拉平，指标与等级都会变差。
        var wholeImage = await Run(mat, Node(("rows", "10"), ("cols", "10")));
        Assert.NotEqual("A", wholeImage.Outputs["grade"].Require<string>("grade"));

        // 接上 ROI：网格精确落在符号上，等级回到 A。
        var roi = new VisionRoi(VisionRoiType.Rectangle, 10, 10, 80, 80);
        var withRoi = await Run(mat, Node(("rows", "10"), ("cols", "10")), ("roi", VisionValue.Roi(roi)));
        Assert.Equal("A", withRoi.Outputs["grade"].Require<string>("grade"));
        Assert.True(withRoi.Outputs["modulation"].Require<double>("modulation") > 0.9);
    }

    [Fact]
    public async Task IsolatedHotspotDoesNotInflateSymbolContrast()
    {
        // 99.6% 的像素是均匀深色底，只有一个 6x6 的镜面反光点。极值口径会得到 SC=215 并放行，
        // 5%/95% 分位口径下反光点落在尾部 0.4%，SC≈0，必须按"没有可读符号"拒绝。
        using var mat = new Mat(100, 100, MatType.CV_8UC1, Scalar.All(40));
        Cv2.Rectangle(mat, new Rect(47, 47, 6, 6), Scalar.All(255), -1);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(mat, Node()));
        Assert.Contains("no readable symbol", error.Message);
    }

    [Fact]
    public async Task FlatImageFailsWithExplicitMessage()
    {
        using var mat = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(128));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(mat, Node()));
        Assert.Contains("no readable symbol", error.Message);
    }

    [Fact]
    public async Task RejectsInvalidGridConfiguration()
    {
        using var image = Checkerboard(cells: 10, cellPx: 8, dark: 20, light: 220);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(image, Node(("gridMode", "rows"))));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(image, Node(("gridMode", "modules"), ("rows", "0"), ("cols", "10"))));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(image, Node(("minGrade", "E"))));
    }

    [Fact]
    public async Task NonRectangularRoiUsesRealMaskInsteadOfBoundingBox()
    {
        // 200x200 亮背景 + 中心 80x80 棋盘格；L 形多边形只覆盖符号与少量背景，
        // 包围盒右上象限的 1600 个亮背景像素必须被真实掩膜排除，而不是抬高 95% 分位。
        using var mat = new Mat(200, 200, MatType.CV_8UC1, Scalar.All(255));
        using (var pattern = Checkerboard(cells: 10, cellPx: 8, dark: 20, light: 220))
        using (var target = new Mat(mat, new Rect(60, 60, 80, 80)))
            pattern.Mat.CopyTo(target);

        var polygon = new VisionRoi(VisionRoiType.Polygon, Points:
        [
            new VisionRoiPoint(60, 60), new VisionRoiPoint(140, 60),
            new VisionRoiPoint(140, 100), new VisionRoiPoint(100, 100),
            new VisionRoiPoint(100, 140), new VisionRoiPoint(60, 140)
        ]);
        var result = await Run(mat, Node(("rows", "10"), ("cols", "10")), ("roi", VisionValue.Roi(polygon)));

        Assert.True(result.Outputs["roiMaskApplied"].Require<bool>("roiMaskApplied"));
        Assert.False(result.Outputs["bboxOnly"].Require<bool>("bboxOnly"));
        Assert.Equal(200d, result.Outputs["symbolContrast"].Require<double>("symbolContrast"), 1);
        Assert.Equal("A", result.Outputs["grade"].Require<string>("grade"));
        Assert.Contains("\"roiMaskApplied\":true", result.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task SingleRowOrColumnMarksAxialMetricsNotApplicable()
    {
        using var image = Checkerboard(cells: 10, cellPx: 8, dark: 20, light: 220);

        var result = await Run(image, Node(("rows", "1"), ("cols", "10")));

        // 1xN 没有上下半区，AN 不能给出“无依据的数字”。
        Assert.False(result.Outputs["axialApplicable"].Require<bool>("axialApplicable"));
        Assert.False(result.Outputs.ContainsKey("axialNonUniformity"));
    }

    [Fact]
    public async Task GridNonUniformityIsSmallOnPerfectGridAndLargeOnJitteredGrid()
    {
        using var perfect = Checkerboard(cells: 12, cellPx: 8, dark: 20, light: 220);
        var clean = await Run(perfect, Node(("rows", "12"), ("cols", "12")));
        Assert.True(clean.Outputs["gnApplicable"].Require<bool>("gnApplicable"));
        Assert.True(clean.Outputs["gridNonUniformity"].Require<double>("gridNonUniformity") < 0.15);

        // 前半列边界整体 +0.45 模块、后半列 −0.45 模块：模块中心相对拟合网格显著偏移。
        using var jittered = JitteredGrid(cells: 12, cellPx: 16, jitterPx: 0.45 * 16);
        var dirty = await Run(jittered, Node(("rows", "12"), ("cols", "12")));
        Assert.True(dirty.Outputs["gnApplicable"].Require<bool>("gnApplicable"));
        var jitteredGn = dirty.Outputs["gridNonUniformity"].Require<double>("gridNonUniformity");
        Assert.True(jitteredGn > 0.25);
        Assert.True(jitteredGn > clean.Outputs["gridNonUniformity"].Require<double>("gridNonUniformity") + 0.15);
    }

    [Theory]
    [InlineData(0.1, "A")]
    [InlineData(0.38, "A")]
    [InlineData(0.45, "B")]
    [InlineData(0.55, "C")]
    [InlineData(0.7, "D")]
    [InlineData(0.9, "F")]
    public void GridNonUniformityGradeTableMatchesIsoThresholds(double gn, string grade)
        => Assert.Equal(grade, VisionStudio.Algorithms.BarcodeQualityGrading.GradeGridNonUniformity(gn));

    [Theory]
    [InlineData(0, 100, "A")]
    [InlineData(8, 100, "B")]
    [InlineData(12, 100, "C")]
    [InlineData(16, 100, "D")]
    [InlineData(20, 100, "F")]
    public void FixedPatternComponentGradeTableMatchesIncorrectModulePercentages(int incorrect, int total, string grade)
        => Assert.Equal(grade, VisionStudio.Algorithms.BarcodeQualityGrading.GradeFixedPatternComponent(incorrect, total));

    [Fact]
    public async Task FixedPatternDamageRecognisesQrFindersAndScoresDamage()
    {
        using var clean = QrSkeleton(cellPx: 6, dark: 20, light: 220);
        var result = await Run(clean, Node(("rows", "21"), ("cols", "21"), ("decodePolicy", "requireDecode")),
            ("decodeOk", VisionValue.Boolean(true)));

        Assert.True(result.Outputs["fpdApplicable"].Require<bool>("fpdApplicable"));
        Assert.Equal("qr", result.Outputs["symbolType"].Require<string>("symbolType"));
        Assert.Equal(0d, result.Outputs["fixedPatternDamage"].Require<double>("fixedPatternDamage"), 1e-9);
        Assert.Equal("A", result.Outputs["fpdGrade"].Require<string>("fpdGrade"));
        Assert.Equal("A", Get(result, "decodeGrade"));

        // 打坏左上定位图形中心 3x3：9/49 错误模块，FPD 必须掉级。
        using var damaged = QrSkeleton(cellPx: 6, dark: 20, light: 220, damageFinderCenter: true);
        var degraded = await Run(damaged, Node(("rows", "21"), ("cols", "21")));
        Assert.True(degraded.Outputs["fpdApplicable"].Require<bool>("fpdApplicable"));
        Assert.True(degraded.Outputs["fixedPatternDamage"].Require<double>("fixedPatternDamage") > 0.02);
        Assert.NotEqual("A", degraded.Outputs["fpdGrade"].Require<string>("fpdGrade"));
    }

    [Fact]
    public async Task FixedPatternDamageRecognisesDataMatrixFinder()
    {
        using var clean = DataMatrixSkeleton(size: 14, cellPx: 8, dark: 20, light: 220);
        var result = await Run(clean, Node(("rows", "14"), ("cols", "14")));

        Assert.True(result.Outputs["fpdApplicable"].Require<bool>("fpdApplicable"));
        Assert.Equal("dataMatrix", result.Outputs["symbolType"].Require<string>("symbolType"));
        Assert.Equal(0d, result.Outputs["fixedPatternDamage"].Require<double>("fixedPatternDamage"), 1e-9);
        Assert.Equal("A", result.Outputs["fpdGrade"].Require<string>("fpdGrade"));
    }

    [Fact]
    public async Task GenericSymbolsSkipFixedPatternDamageInsteadOfGuessing()
    {
        using var image = Checkerboard(cells: 10, cellPx: 8, dark: 20, light: 220);

        var result = await Run(image, Node(("rows", "10"), ("cols", "10")));

        Assert.False(result.Outputs["fpdApplicable"].Require<bool>("fpdApplicable"));
        Assert.False(result.Outputs.ContainsKey("fpdGrade"));
        Assert.False(result.Outputs.ContainsKey("fixedPatternDamage"));
        Assert.Equal("generic", result.Outputs["symbolType"].Require<string>("symbolType"));
    }

    [Fact]
    public async Task GradeReportJsonListsEveryParameterWithThresholdsAndDisclaimer()
    {
        using var image = Checkerboard(cells: 10, cellPx: 8, dark: 20, light: 220);

        var result = await Run(image, Node(("rows", "10"), ("cols", "10"), ("minGrade", "B")));
        var report = JsonDocument.Parse(result.Outputs["gradeReportJson"].Require<string>("gradeReportJson"));

        Assert.False(report.RootElement.GetProperty("certified").GetBoolean());
        var names = report.RootElement.GetProperty("parameters").EnumerateArray()
            .Select(parameter => parameter.GetProperty("Name").GetString()).ToArray();
        Assert.Contains("SC", names);
        Assert.Contains("MOD", names);
        Assert.Contains("AN", names);
        Assert.Contains("GN", names);
        Assert.Contains("FPD", names);
        var overall = report.RootElement.GetProperty("overall");
        Assert.Equal("A", overall.GetProperty("grade").GetString());
        Assert.Equal("B", overall.GetProperty("minGrade").GetString());
        Assert.True(overall.GetProperty("pass").GetBoolean());
        Assert.Contains("UEC", report.RootElement.GetProperty("missingParameters").GetString());
    }

    // ===== 夹具 =====

    private static string Get(NodeExecutorResult result, string port)
        => result.Outputs.ContainsKey(port) ? result.Outputs[port].Require<string>(port) : "(none)";

    private static VisionImage Checkerboard(int cells, int cellPx, byte dark, byte light)
    {
        var size = cells * cellPx;
        var mat = new Mat(size, size, MatType.CV_8UC1, Scalar.All(light));
        for (var row = 0; row < cells; row++)
            for (var col = 0; col < cells; col++)
                if ((row + col) % 2 == 0)
                    Cv2.Rectangle(mat, new Rect(col * cellPx, row * cellPx, cellPx, cellPx), Scalar.All(dark), -1);
        return VisionImage.Own(mat);
    }

    /// <summary>列边界前半 +jitter、后半 −jitter 的网格：模块中心相对拟合均匀网格稳定偏移。</summary>
    private static VisionImage JitteredGrid(int cells, int cellPx, double jitterPx)
    {
        var size = cells * cellPx;
        var mat = new Mat(size, size, MatType.CV_8UC1, Scalar.All(220));
        double Edge(int k)
        {
            var jitter = k <= cells / 2 ? jitterPx : -jitterPx;
            return Math.Clamp(k * cellPx + jitter, 0, size);
        }
        for (var row = 0; row < cells; row++)
        for (var col = 0; col < cells; col++)
        {
            if ((row + col) % 2 != 0) continue;
            var x0 = (int)Math.Round(Edge(col));
            var x1 = (int)Math.Round(Edge(col + 1));
            if (x1 <= x0) continue;
            Cv2.Rectangle(mat, new Rect(x0, row * cellPx, x1 - x0, cellPx), Scalar.All(20), -1);
        }
        return VisionImage.Own(mat);
    }

    private static bool QrFinderModuleDark(int r, int c)
        => r is 0 or 6 || c is 0 or 6 || (r is >= 2 and <= 4 && c is >= 2 and <= 4);

    /// <summary>21×21 QR 骨架：三个定位图形 + 行/列时钟轨，数据区全亮。</summary>
    private static VisionImage QrSkeleton(int cellPx, byte dark, byte light, bool damageFinderCenter = false)
    {
        const int Cells = 21;
        var mat = new Mat(Cells * cellPx, Cells * cellPx, MatType.CV_8UC1, Scalar.All(light));
        void Fill(int row, int col, bool isDark)
        {
            if (!isDark) return;
            Cv2.Rectangle(mat, new Rect(col * cellPx, row * cellPx, cellPx, cellPx), Scalar.All(dark), -1);
        }
        foreach (var (rowOffset, colOffset) in new[] { (0, 0), (0, Cells - 7), (Cells - 7, 0) })
        for (var r = 0; r < 7; r++)
        for (var c = 0; c < 7; c++)
        {
            if (damageFinderCenter && rowOffset == 0 && colOffset == 0 && r is >= 2 and <= 4 && c is >= 2 and <= 4)
                continue; // 左上定位图形中心 3x3 损坏（应为暗却留亮）
            Fill(rowOffset + r, colOffset + c, QrFinderModuleDark(r, c));
        }
        for (var c = 8; c <= Cells - 9; c++) Fill(6, c, c % 2 == 0);
        for (var r = 8; r <= Cells - 9; r++) Fill(r, 6, r % 2 == 0);
        return VisionImage.Own(mat);
    }

    /// <summary>N×N DataMatrix 骨架：左/底 L 边 + 上/右时钟轨，数据区全亮。</summary>
    private static VisionImage DataMatrixSkeleton(int size, int cellPx, byte dark, byte light)
    {
        var mat = new Mat(size * cellPx, size * cellPx, MatType.CV_8UC1, Scalar.All(light));
        void Fill(int row, int col, bool isDark)
        {
            if (!isDark) return;
            Cv2.Rectangle(mat, new Rect(col * cellPx, row * cellPx, cellPx, cellPx), Scalar.All(dark), -1);
        }
        for (var r = 0; r < size; r++) Fill(r, 0, true);
        for (var c = 0; c < size; c++) Fill(size - 1, c, true);
        for (var c = 1; c < size - 1; c++) Fill(0, c, c % 2 == 0);
        for (var r = 0; r < size - 1; r++) Fill(r, size - 1, (size - 1 - r) % 2 == 0);
        return VisionImage.Own(mat);
    }

    private static VisionImage GradientCheckerboard(byte leftLight, byte rightLight, byte dark)
    {
        const int cells = 10, cellPx = 8;
        var size = cells * cellPx;
        var mat = new Mat(size, size, MatType.CV_8UC1, Scalar.All(leftLight));
        for (var row = 0; row < cells; row++)
            for (var col = 0; col < cells; col++)
            {
                var light = col < cells / 2 ? leftLight : rightLight;
                var value = (row + col) % 2 == 0 ? dark : light;
                Cv2.Rectangle(mat, new Rect(col * cellPx, row * cellPx, cellPx, cellPx), Scalar.All(value), -1);
            }
        return VisionImage.Own(mat);
    }

    private static async Task<NodeExecutorResult> Run(Mat source, NodeDefinition node, params (string Port, VisionValue Value)[] extra)
    {
        using var owned = VisionImage.Own(source.Clone());
        var inputs = new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(owned) };
        foreach (var (port, value) in extra) inputs[port] = value;
        return await new BarcodeQualityNode().ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
    }

    private static async Task<NodeExecutorResult> Run(VisionImage image, NodeDefinition node, params (string Port, VisionValue Value)[] extra)
    {
        var inputs = new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(image) };
        foreach (var (port, value) in extra) inputs[port] = value;
        return await new BarcodeQualityNode().ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
    }

    private static NodeDefinition Node(params (string Key, string Value)[] parameters)
    {
        var payload = parameters.ToDictionary(x => x.Key, x => (object)x.Value);
        return new NodeDefinition("n1", "recognition.barcodeQuality", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(payload)));
    }
}
