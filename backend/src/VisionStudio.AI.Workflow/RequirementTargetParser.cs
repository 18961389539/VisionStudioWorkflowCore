using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using VisionStudio.AI.Abstractions;
using VisionStudio.Optimization;

namespace VisionStudio.AI.Workflow;

/// <summary>
/// 混合模式检测目标识别器：
/// 1) 确定性规则引擎解析多缺陷检测目标（缺针、歪针、高度不一致、壳体破损、尺寸、字符等）与工艺约束；
/// 2) 当配置了在线 IAiModelClient 时可选补充语义拆解（仅传递需求文本，不上传客户图像），失败自动回退纯规则结果。
/// </summary>
public sealed partial class RequirementTargetParser(IAiModelClient? modelClient = null)
{
    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*(?:度|deg|°)\s*(?:旋转|偏移|rotation|angle)|(?:旋转|角度|rotation|angle)\s*(?:[为是:：±+-]*)?\s*(\d+(?:\.\d+)?)\s*(?:度|deg|°)?", RegexOptions.IgnoreCase)]
    private static partial Regex RotationRegex();

    [GeneratedRegex(@"(?:小于|不超过|<=|<|less\s*than)\s*(\d+(?:\.\d+)?)\s*(?:ms|毫秒)", RegexOptions.IgnoreCase)]
    private static partial Regex CycleTimeRegex();

    public async Task<RequirementParseResult> ParseAsync(
        string requirement,
        double? overrideRotationDeg = null,
        double? overrideMaxCycleMs = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(requirement))
            throw new ArgumentException("检测需求描述不能为空。", nameof(requirement));

        var trimmed = requirement.Trim();
        var interpretation = ParameterConstraintValidator.ParseRequirement(trimmed);
        var maxCycleMs = overrideMaxCycleMs
            ?? interpretation.Constraints.MaxP99CycleTimeMs
            ?? ParseCycleTime(trimmed);
        var rotationDeg = overrideRotationDeg ?? ParseRotation(trimmed) ?? 10.0;
        var zeroEscape = ContainsAny(trimmed, "零漏检", "不漏检", "严禁漏检", "zero escape", "recall");
        var minAccuracy = zeroEscape ? 0.98 : 0.95;
        var maxFp = zeroEscape ? 0.08 : 0.05;

        var targets = new List<ParsedInspectionTarget>();
        var notes = new List<string>();

        if (ContainsAny(trimmed, "缺针", "少针", "漏装", "缺失", "漏针", "missing", "absent"))
        {
            targets.Add(new ParsedInspectionTarget(
                "target-missing-pin",
                "缺失/缺针检测",
                InspectionTargetCategory.MissingComponent,
                ["缺针", "漏装", "缺失"],
                Requires3D: false,
                RecommendedLocalization: "match.template",
                RecommendedAlgorithms: ["region.blob", "image.threshold"],
                Priority: 1));
        }

        if (ContainsAny(trimmed, "歪针", "倾斜", "歪斜", "偏移", "间距", "bent", "skew", "offset", "pitch"))
        {
            targets.Add(new ParsedInspectionTarget(
                "target-bent-pin",
                "歪针/位置偏移检测",
                InspectionTargetCategory.AlignmentOrAngle,
                ["歪针", "偏移", "倾斜"],
                Requires3D: false,
                RecommendedLocalization: "match.template",
                RecommendedAlgorithms: ["measure.caliperCircle", "measure.circleSpacing"],
                Priority: 2));
        }

        if (ContainsAny(trimmed, "高度", "共面度", "平面度", "翘曲", "3d", "深度", "height", "coplanarity", "depth"))
        {
            targets.Add(new ParsedInspectionTarget(
                "target-pin-height",
                "针脚高度一致性检测",
                InspectionTargetCategory.HeightOr3D,
                ["高度不一致", "共面度异常"],
                Requires3D: true,
                RecommendedLocalization: "match.template",
                RecommendedAlgorithms: ["threed.planeFit", "measure.caliperCircle"],
                Priority: 2));
            notes.Add("检测到高度/共面度需求：若样本仅包含 2D 灰度图而无 3D 深度图，高度分支将自动降级为 2D 轮廓/阴影辅助评估并提示补充 3D 采集。");
        }

        if (ContainsAny(trimmed, "破损", "壳体", "划痕", "裂纹", "崩缺", "毛刺", "脏污", "异物", "damage", "crack", "scratch", "housing"))
        {
            targets.Add(new ParsedInspectionTarget(
                "target-housing-damage",
                "壳体/表面破损检测",
                InspectionTargetCategory.SurfaceDefect,
                ["壳体破损", "裂纹", "崩缺"],
                Requires3D: false,
                RecommendedLocalization: "match.template",
                RecommendedAlgorithms: ["image.difference", "region.blob"],
                Priority: 1));
        }

        if (ContainsAny(trimmed, "孔径", "直径", "圆孔", "尺寸", "diameter", "hole", "dimension"))
        {
            targets.Add(new ParsedInspectionTarget(
                "target-dimension",
                "关键尺寸测量",
                InspectionTargetCategory.Dimension,
                ["尺寸超差"],
                Requires3D: false,
                RecommendedLocalization: "match.template",
                RecommendedAlgorithms: ["measure.caliperCircle", "value.range"],
                Priority: 2));
        }

        if (ContainsAny(trimmed, "字符", "二维码", "条码", "ocr", "barcode", "qr"))
        {
            targets.Add(new ParsedInspectionTarget(
                "target-ocr-code",
                "字符/条码识别",
                InspectionTargetCategory.OcrOrCode,
                ["字符异常", "读码失败"],
                Requires3D: false,
                RecommendedLocalization: "match.template",
                RecommendedAlgorithms: ["ocr.readText"],
                Priority: 3));
        }

        if (targets.Count == 0)
        {
            targets.Add(new ParsedInspectionTarget(
                "target-generic",
                "通用视觉缺陷检测",
                InspectionTargetCategory.Generic,
                ["外观异常"],
                Requires3D: false,
                RecommendedLocalization: "match.template",
                RecommendedAlgorithms: ["region.blob", "image.difference"],
                Priority: 1));
        }

        // 所有多目标检测均前置定位目标，保证旋转/平移下的 ROI 对齐
        targets.Insert(0, new ParsedInspectionTarget(
            "target-localization",
            "工件基准定位",
            InspectionTargetCategory.Localization,
            [],
            Requires3D: false,
            RecommendedLocalization: "match.template",
            RecommendedAlgorithms: ["match.template"],
            Priority: 0));

        var reasoningSource = "LocalRules";
        if (modelClient is not null)
        {
            var llmNotes = await TryEnrichWithModelAsync(trimmed, targets, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(llmNotes))
            {
                notes.Add($"AI 语义补充：{llmNotes}");
                reasoningSource = $"Hybrid({modelClient.Descriptor.Id})";
            }
        }

        return new RequirementParseResult(
            Requirement: trimmed,
            Targets: targets,
            AllowedRotationDeg: rotationDeg,
            MaxCycleTimeMs: maxCycleMs,
            ZeroEscapeRequired: zeroEscape,
            MinAccuracy: minAccuracy,
            MaxFalsePositiveRate: maxFp,
            ReasoningSource: reasoningSource,
            Notes: notes);
    }

    private async Task<string?> TryEnrichWithModelAsync(
        string requirement,
        List<ParsedInspectionTarget> existingTargets,
        CancellationToken ct)
    {
        try
        {
            var health = await modelClient!.CheckHealthAsync(ct).ConfigureAwait(false);
            if (!health.Online) return null;

            var targetList = string.Join(", ", existingTargets.Select(t => $"{t.Name}({t.Category})"));
            var response = await modelClient.CompleteAsync(new AiCompletionRequest(
                Purpose: "RequirementTargetParsing",
                SystemPrompt: "你是工业视觉方案架构师。请用不超过120字的中文总结该检测需求的关键风险点与推荐检测顺序。",
                UserPrompt: $"需求：{requirement}\n已识别目标：{targetList}",
                ContainsCustomerImage: false,
                MaxOutputChars: 300), ct).ConfigureAwait(false);

            return response.Success && !string.IsNullOrWhiteSpace(response.Text)
                ? response.Text.Trim()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool ContainsAny(string text, params string[] keywords)
        => keywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase));

    private static double? ParseRotation(string text)
    {
        var match = RotationRegex().Match(text);
        if (!match.Success) return null;
        var raw = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) ? val : null;
    }

    private static double? ParseCycleTime(string text)
    {
        var match = CycleTimeRegex().Match(text);
        return match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var val)
            ? val
            : null;
    }
}
