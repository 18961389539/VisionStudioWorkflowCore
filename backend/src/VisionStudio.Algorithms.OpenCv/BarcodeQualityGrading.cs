using System.Text.Json;
using OpenCvSharp;

namespace VisionStudio.Algorithms;

/// <summary>
/// 条码质量分级的可复用测量与分级表（ISO/IEC 15415 近似，2026-12-18 · 改进建议"补全 FPD/网格不均匀性"）。
///
/// **定位不变：指示性等级，不是认证报告。** 认证评级需要标准光源、规定光圈、校准反射率基准与
/// 参考译码算法；这里用普通工业图像估计参数，阈值表与 ISO/IEC 15415 一致，但测量方法是近似：
///
/// | 参数 | 本文件做法 | ISO 阈值 |
/// |---|---|---|
/// | SC | 灰度 5%/95% 分位差（节点侧） | A≥70 B≥55 C≥40 D≥20（灰度级） |
/// | MOD | 单元均值偏离全局中值，取最差（节点侧） | A≥0.50 B≥0.40 C≥0.30 D≥0.20 |
/// | AN | 左右/上下半区均值差比（节点侧） | A≤0.06 B≤0.08 C≤0.10 D≤0.12 |
/// | GN | 扫描线灰度中点穿越 → 模块边界 → 拟合均匀网格 → 中心最大偏移/模块尺寸 | A≤0.38 B≤0.50 C≤0.63 D≤0.75 |
/// | FPD | 定位图形/时钟轨单元极性核对（QR 定位图形、DataMatrix L 边+时钟轨） | 组件错误模块率 0/<9/<13/<17%；总评按均值 4.0/≥3.5/≥3.0/≥2.5 |
///
/// FPD 依赖码制布局：`symbolType` 提示 qr/dataMatrix 时按对应固定图形核算，
/// auto 用固定图形匹配度自动识别，generic（或识别不出）时 FPD 不适用而不是给假分数。
/// </summary>
public static class BarcodeQualityGrading
{
    // ---------------------------------------------------------------- 分级表

    public static string GradeContrast(double sc) => sc >= 70 ? "A" : sc >= 55 ? "B" : sc >= 40 ? "C" : sc >= 20 ? "D" : "F";

    public static string GradeModulation(double mod) => mod >= 0.50 ? "A" : mod >= 0.40 ? "B" : mod >= 0.30 ? "C" : mod >= 0.20 ? "D" : "F";

    public static string GradeAxial(double an) => an <= 0.06 ? "A" : an <= 0.08 ? "B" : an <= 0.10 ? "C" : an <= 0.12 ? "D" : "F";

    /// <summary>GNU：模块中心相对拟合均匀网格的最大偏移，以模块尺寸为单位。</summary>
    public static string GradeGridNonUniformity(double gn) => gn <= 0.38 ? "A" : gn <= 0.50 ? "B" : gn <= 0.63 ? "C" : gn <= 0.75 ? "D" : "F";

    /// <summary>FPD 组件：错误模块百分比（Cognex LLS 表）。</summary>
    public static string GradeFixedPatternComponent(int incorrect, int total)
    {
        if (total <= 0) return "F";
        var percent = 100.0 * incorrect / total;
        return percent <= 0 ? "A" : percent < 9 ? "B" : percent < 13 ? "C" : percent < 17 ? "D" : "F";
    }

    /// <summary>FPD 总评：组件平均分映射（NI 规则：4.0→A，≥3.5→B，≥3.0→C，≥2.5→D，其余 F）。</summary>
    public static string GradeFixedPatternAverage(double average)
        => average >= 3.999 ? "A" : average >= 3.5 ? "B" : average >= 3.0 ? "C" : average >= 2.5 ? "D" : "F";

    public static double NumericGrade(string grade) => grade switch
    {
        "A" => 4,
        "B" => 3,
        "C" => 2,
        "D" => 1,
        _ => 0
    };

    public static string Worst(IEnumerable<string> grades) => grades.OrderByDescending(NumericGrade).Last();

    // ---------------------------------------------------------------- 网格不均匀性 (GN)

    public sealed record GnMeasurement(bool Available, double Value, string? Reason, int MeasuredCenters, int ObservedBoundaries);

    /// <summary>
    /// 估计网格不均匀性：沿行列方向采样灰度剖面，取灰度中点穿越位置作为模块边界，
    /// 对观测到的边界槽位取中位数后最小二乘拟合均匀网格（吸收整体偏移与节距误差），
    /// 再以相邻边界中点作为模块中心，输出相对拟合网格的最大偏移/节距。
    /// 近似：无参考译码、边界只在极性翻转处可观测；少于一对相邻边界时不给值。
    /// </summary>
    public static GnMeasurement MeasureGridNonUniformity(Mat gray, Rect region, int rows, int cols, double mid)
    {
        if (rows < 2 || cols < 2)
            return new GnMeasurement(false, double.NaN, "grid-too-small", 0, 0);

        var deviations = new List<double>();
        var centersMeasured = 0;
        var boundariesObserved = 0;
        for (var axis = 0; axis < 2; axis++)
        {
            var cells = axis == 0 ? cols : rows;
            var bands = axis == 0 ? rows : cols;
            var bandCount = Math.Min(bands, 8);
            var cellSize = (axis == 0 ? region.Width : region.Height) / (double)cells;
            if (cellSize < 2) continue;

            // boundary[k] = 该槽位所有扫描带的穿越位置样本（相对区域起点的像素坐标）。
            var boundarySamples = new List<double>[cells + 1];
            for (var band = 0; band < bandCount; band++)
            {
                var profile = ExtractProfile(gray, region, axis, band, bandCount);
                foreach (var crossing in MidCrossings(profile, mid))
                {
                    var slot = (int)Math.Round(crossing / cellSize);
                    if (slot < 1 || slot >= cells) continue;
                    // 0.48 格容差：贴边抖动（±0.45 格）仍归入该槽位，落在单元中心（±0.5 格）的
                    // 噪声穿越被拒绝，不污染边界估计。
                    if (Math.Abs(crossing - slot * cellSize) > 0.48 * cellSize) continue;
                    (boundarySamples[slot] ??= []).Add(crossing);
                }
            }

            var observed = new List<(int Slot, double Position)>();
            for (var slot = 1; slot < cells; slot++)
            {
                var samples = boundarySamples[slot];
                if (samples is null || samples.Count == 0) continue;
                samples.Sort();
                observed.Add((slot, samples[samples.Count / 2]));
            }
            boundariesObserved += observed.Count;
            if (observed.Count < 2) continue;

            // 直线拟合 t = alpha + k * pitch：整体平移与节距误差不算非均匀。
            double sumK = 0, sumT = 0;
            foreach (var (slot, position) in observed) { sumK += slot; sumT += position; }
            var meanK = sumK / observed.Count;
            var meanT = sumT / observed.Count;
            double kk = 0, kt = 0;
            foreach (var (slot, position) in observed)
            {
                kk += (slot - meanK) * (slot - meanK);
                kt += (slot - meanK) * (position - meanT);
            }
            if (kk <= 1e-9) continue;
            var pitch = kt / kk;
            if (!double.IsFinite(pitch) || pitch <= 1e-6) continue;
            var alpha = meanT - pitch * meanK;

            for (var index = 0; index + 1 < observed.Count; index++)
            {
                var (slotA, positionA) = observed[index];
                var (slotB, positionB) = observed[index + 1];
                if (slotB != slotA + 1) continue; // 只有点位相邻的边界才能定出模块中心
                var center = (positionA + positionB) / 2.0;
                var ideal = alpha + (slotA + 0.5) * pitch;
                deviations.Add(Math.Abs(center - ideal) / pitch);
                centersMeasured++;
            }
        }

        if (deviations.Count == 0)
            return new GnMeasurement(false, double.NaN, "no-module-centers", 0, boundariesObserved);
        return new GnMeasurement(true, deviations.Max(), null, centersMeasured, boundariesObserved);
    }

    /// <summary>按方向提取平均灰度剖面：axis=0 取横向（每 band 一个行带），axis=1 取纵向。</summary>
    private static double[] ExtractProfile(Mat gray, Rect region, int axis, int band, int bandCount)
    {
        var length = axis == 0 ? region.Width : region.Height;
        var across = axis == 0 ? region.Height : region.Width;
        var center = (int)((band + 0.5) * across / bandCount);
        var start = Math.Max(0, center - 1);
        var end = Math.Min(across - 1, center + 1);
        var profile = new double[length];
        gray.GetArray(out byte[] pixels);
        var stride = gray.Cols;
        for (var t = 0; t < length; t++)
        {
            double sum = 0;
            var count = 0;
            for (var a = start; a <= end; a++)
            {
                var x = axis == 0 ? region.X + t : region.X + a;
                var y = axis == 0 ? region.Y + a : region.Y + t;
                sum += pixels[y * stride + x];
                count++;
            }
            profile[t] = sum / count;
        }
        return profile;
    }

    /// <summary>灰度中点穿越的亚像素位置（线性插值），坐标相对剖面起点。</summary>
    private static List<double> MidCrossings(double[] profile, double mid)
    {
        var crossings = new List<double>();
        for (var i = 1; i < profile.Length; i++)
        {
            var a = profile[i - 1] - mid;
            var b = profile[i] - mid;
            if (a == 0 || (a < 0) == (b < 0)) continue;
            if (b == 0) { crossings.Add(i); continue; }
            crossings.Add(i - 1 + (0 - a) / (b - a));
        }
        return crossings;
    }

    // ---------------------------------------------------------------- 固定图形损伤 (FPD)

    public sealed record FpdComponent(string Name, int Incorrect, int Total, string Grade);

    public sealed record FpdMeasurement(
        bool Applicable, string SymbolType, string Detection, double? DamageRatio, string? Grade,
        double? AverageComponentGrade, IReadOnlyList<FpdComponent> Components);

    private static readonly FpdMeasurement NotApplicable =
        new(false, "generic", "no-fixed-pattern-model", null, null, null, []);

    /// <summary>
    /// 固定图形损伤：按码制核对定位图形/时钟轨的单元极性。
    /// qr → 三个 7×7 定位图形 + 行/列时钟轨；dataMatrix → L 形定位边 + 上/右时钟轨；
    /// generic 或自动识别不出 → 不适用（宁缺毋滥，不给假 FPD 分）。
    /// 单元极性来自单元均值与全局中值比较，掩膜外（NaN）单元不参与统计。
    /// </summary>
    public static FpdMeasurement MeasureFixedPatternDamage(
        IReadOnlyList<double> cellMeans, int rows, int cols, double mid, string symbolTypeHint)
    {
        var hint = (symbolTypeHint ?? "auto").Trim().ToLowerInvariant();
        if (hint is not ("auto" or "qr" or "datamatrix" or "generic"))
            throw new InvalidOperationException("barcodeQuality symbolType must be auto, qr, dataMatrix or generic.");

        bool? IsDark(int r, int c)
        {
            var value = cellMeans[r * cols + c];
            return double.IsFinite(value) ? value < mid : null;
        }

        string resolved;
        string detection;
        if (hint == "qr")
        {
            if (rows < 7 || cols < 7) return NotApplicable with { SymbolType = "qr", Detection = "qr-too-small" };
            resolved = "qr"; detection = "hint=qr";
        }
        else if (hint == "datamatrix")
        {
            if (rows < 8 || cols < 8) return NotApplicable with { SymbolType = "dataMatrix", Detection = "dataMatrix-too-small" };
            resolved = "dataMatrix"; detection = "hint=dataMatrix";
        }
        else if (hint == "generic")
        {
            return NotApplicable;
        }
        else
        {
            var qr = rows >= 7 && cols >= 7 ? ScoreQrFinders(IsDark, rows, cols) : (0, 0);
            var dm = rows >= 10 && cols >= 10 ? ScoreDataMatrixFinder(IsDark, rows, cols) : (0, 0);
            var qrRatio = qr.Item2 == 0 ? 0 : qr.Item1 / (double)qr.Item2;
            var dmRatio = dm.Item2 == 0 ? 0 : dm.Item1 / (double)dm.Item2;
            if (qr.Item2 >= 20 && qrRatio >= 0.8 && qrRatio >= dmRatio)
            {
                resolved = "qr"; detection = $"auto:qr(score={qrRatio:0.00})";
            }
            else if (dm.Item2 >= 20 && dmRatio >= 0.8)
            {
                resolved = "dataMatrix"; detection = $"auto:dataMatrix(score={dmRatio:0.00})";
            }
            else
            {
                return NotApplicable with { Detection = $"auto:none(qr={qrRatio:0.00},dataMatrix={dmRatio:0.00})" };
            }
        }

        var components = resolved == "qr"
            ? BuildQrComponents(IsDark, rows, cols)
            : BuildDataMatrixComponents(IsDark, rows, cols);
        components = components.Where(component => component.Total > 0).ToList();
        if (components.Count == 0)
            return NotApplicable with { SymbolType = resolved, Detection = detection };

        var incorrect = components.Sum(component => (long)component.Incorrect);
        var total = components.Sum(component => (long)component.Total);
        var average = components.Average(component => NumericGrade(component.Grade));
        return new FpdMeasurement(
            true, resolved, detection,
            total == 0 ? null : incorrect / (double)total,
            GradeFixedPatternAverage(average), average, components);
    }

    private static (int Correct, int Total) ScoreQrFinders(Func<int, int, bool?> isDark, int rows, int cols)
    {
        var correct = 0;
        var total = 0;
        foreach (var (rowOffset, colOffset) in new[] { (0, 0), (0, cols - 7), (rows - 7, 0) })
        {
            for (var r = 0; r < 7; r++)
            for (var c = 0; c < 7; c++)
            {
                var polarity = isDark(rowOffset + r, colOffset + c);
                if (polarity is null) continue;
                total++;
                if (polarity == QrFinderDark(r, c)) correct++;
            }
        }
        return (correct, total);
    }

    private static bool QrFinderDark(int r, int c)
        => r is 0 or 6 || c is 0 or 6 || (r is >= 2 and <= 4 && c is >= 2 and <= 4);

    private static List<FpdComponent> BuildQrComponents(Func<int, int, bool?> isDark, int rows, int cols)
    {
        var components = new List<FpdComponent>();
        foreach (var (name, rowOffset, colOffset) in new[]
        {
            ("finderTL", 0, 0), ("finderTR", 0, cols - 7), ("finderBL", rows - 7, 0)
        })
        {
            var incorrect = 0;
            var total = 0;
            for (var r = 0; r < 7; r++)
            for (var c = 0; c < 7; c++)
            {
                var polarity = isDark(rowOffset + r, colOffset + c);
                if (polarity is null) continue;
                total++;
                if (polarity != QrFinderDark(r, c)) incorrect++;
            }
            components.Add(new FpdComponent(name, incorrect, total, GradeFixedPatternComponent(incorrect, total)));
        }

        // 时钟轨：定位图形之间第 6 行/列，暗模块在偶数下标（与定位图形间隔的分隔符相邻处以暗模块收尾）。
        AddAlternating(components, "timingRow", isDark, row: 6, fromCol: 8, toCol: cols - 9, darkWhenEven: true);
        AddAlternating(components, "timingCol", isDark, col: 6, fromRow: 8, toRow: rows - 9, darkWhenEven: true);
        return components;
    }

    private static (int Correct, int Total) ScoreDataMatrixFinder(Func<int, int, bool?> isDark, int rows, int cols)
    {
        var correct = 0;
        var total = 0;
        void Check(int r, int c, bool expected)
        {
            var polarity = isDark(r, c);
            if (polarity is null) return;
            total++;
            if (polarity == expected) correct++;
        }
        for (var r = 0; r < rows; r++) Check(r, 0, true);                 // 左 L 边
        for (var c = 0; c < cols; c++) Check(rows - 1, c, true);          // 底 L 边
        for (var c = 1; c < cols - 1; c++) Check(0, c, c % 2 == 0);       // 上时钟轨
        for (var r = 0; r < rows - 1; r++) Check(r, cols - 1, (rows - 1 - r) % 2 == 0); // 右时钟轨
        return (correct, total);
    }

    private static List<FpdComponent> BuildDataMatrixComponents(Func<int, int, bool?> isDark, int rows, int cols)
    {
        var components = new List<FpdComponent>();
        void Add(string name, Func<(int Incorrect, int Total)> score)
        {
            var (incorrect, total) = score();
            components.Add(new FpdComponent(name, incorrect, total, GradeFixedPatternComponent(incorrect, total)));
        }
        Add("leftL", () =>
        {
            var incorrect = 0; var total = 0;
            for (var r = 0; r < rows; r++)
            {
                var polarity = isDark(r, 0);
                if (polarity is null) continue;
                total++;
                if (polarity != true) incorrect++;
            }
            return (incorrect, total);
        });
        Add("bottomL", () =>
        {
            var incorrect = 0; var total = 0;
            for (var c = 0; c < cols; c++)
            {
                var polarity = isDark(rows - 1, c);
                if (polarity is null) continue;
                total++;
                if (polarity != true) incorrect++;
            }
            return (incorrect, total);
        });
        Add("topClock", () =>
        {
            var incorrect = 0; var total = 0;
            for (var c = 1; c < cols - 1; c++)
            {
                var polarity = isDark(0, c);
                if (polarity is null) continue;
                total++;
                if (polarity != (c % 2 == 0)) incorrect++;
            }
            return (incorrect, total);
        });
        Add("rightClock", () =>
        {
            var incorrect = 0; var total = 0;
            for (var r = 0; r < rows - 1; r++)
            {
                var polarity = isDark(r, cols - 1);
                if (polarity is null) continue;
                total++;
                if (polarity != ((rows - 1 - r) % 2 == 0)) incorrect++;
            }
            return (incorrect, total);
        });
        return components;
    }

    private static void AddAlternating(
        List<FpdComponent> components, string name, Func<int, int, bool?> isDark,
        int row = -1, int col = -1, int fromCol = -1, int toCol = -1, int fromRow = -1, int toRow = -1, bool darkWhenEven = true)
    {
        var incorrect = 0;
        var total = 0;
        if (row >= 0)
        {
            for (var c = fromCol; c <= toCol; c++)
            {
                var polarity = isDark(row, c);
                if (polarity is null) continue;
                total++;
                var expected = darkWhenEven ? c % 2 == 0 : c % 2 == 1;
                if (polarity != expected) incorrect++;
            }
        }
        else
        {
            for (var r = fromRow; r <= toRow; r++)
            {
                var polarity = isDark(r, col);
                if (polarity is null) continue;
                total++;
                var expected = darkWhenEven ? r % 2 == 0 : r % 2 == 1;
                if (polarity != expected) incorrect++;
            }
        }
        components.Add(new FpdComponent(name, incorrect, total, GradeFixedPatternComponent(incorrect, total)));
    }

    // ---------------------------------------------------------------- 完整分级报告

    public sealed record GradeParameter(
        string Name, double? Value, string? Unit, string? Grade, string Thresholds, string Method, bool Approximate);

    /// <summary>
    /// 结构化分级报告（gradeReportJson）：逐参数值/等级/阈值/测量方法/近似声明 + 总评与覆盖清单。
    /// 任何不可用的参数 Value 为 null，等级为 null，不参与总评；disclaimer 明确这不是认证报告。
    /// </summary>
    public static string BuildGradeReportJson(
        IReadOnlyList<GradeParameter> parameters, string? overallGrade, double? overallNumeric,
        string minGrade, bool? pass, string symbolType, string coveredParameters, string missingParameters)
    {
        var payload = new
        {
            standard = "ISO/IEC 15415 (indicative)",
            certified = false,
            disclaimer = "Indicator grades estimated from a general-purpose camera image with approximate methods. " +
                         "This is not a certified verification report: certification requires calibrated reflectance, " +
                         "standard optical geometry and the reference decode algorithm (ISO/IEC 15426-2).",
            symbolType,
            coveredParameters,
            missingParameters,
            parameters,
            overall = new { grade = overallGrade, numericGrade = overallNumeric, minGrade, pass },
        };
        return JsonSerializer.Serialize(payload);
    }
}
