using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 缺陷分类（defect.classify，2026-12-18 契约升级）。
///
/// 支持规则分类 / 模型分类 / 混合三路；多标签；未知类别；拒识阈值；缺陷等级；
/// 小样本与类别不平衡提示；分类依据；人工复核回流；模型版本与训练数据版本。
///
/// 硬约束（现场判定底线）：**classConfidence < rejectThreshold 时一律落未知类别（classId=0），
/// 不得把低置信度结果直接判定为具体缺陷类型**。未知不是“随便挑一个最像的”。
/// </summary>
public sealed partial class DefectClassifyNode : IVisionNodeExecutor
{
    public string Type => "defect.classify";

    public const int UnknownClassId = 0;
    public const string UnknownClassName = "unknown";

    private sealed record Rule(
        string Name,
        int ClassId,
        string ClassName,
        string ClassLevel,
        double MinArea, double MaxArea,
        double MinAspect, double MaxAspect,
        double MinCircularity, double MaxCircularity,
        double Weight);

    private sealed record ClassScore(int ClassId, string ClassName, string ClassLevel, double Score);

    private sealed record DetectionVerdict(
        int DetectionIndex,
        int ClassId,
        string ClassName,
        string ClassLevel,
        double ClassConfidence,
        double UnknownScore,
        string Source,          // rules | scores | hybrid | human-review | unknown
        string Rationale,
        bool MultiLabel,
        IReadOnlyList<int> LabelClassIds,
        IReadOnlyList<string> LabelClassNames,
        IReadOnlyList<double> LabelScores);

    private static readonly JsonSerializerOptions JsonText = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var mode = (node.GetString("classificationMode", "rules") ?? "rules").Trim().ToLowerInvariant();
        if (mode is not ("rules" or "scores" or "hybrid"))
            throw new InvalidOperationException("defect.classify classificationMode must be rules, scores or hybrid.");

        var rulesJson = node.GetString("rulesJson", DefaultRules) ?? DefaultRules;
        var rules = ParseRules(rulesJson);
        var rulesHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rulesJson))).ToLowerInvariant();

        // 拒识阈值：低于它的结果只能落未知，不得指定具体缺陷类型。
        var rejectThreshold = node.GetDouble("rejectThreshold", 0.5);
        if (!double.IsFinite(rejectThreshold) || rejectThreshold is < 0 or > 1)
            throw new InvalidOperationException("defect.classify rejectThreshold must be within 0..1.");
        var multiLabelThreshold = node.GetDouble("multiLabelThreshold", 0.5);
        if (!double.IsFinite(multiLabelThreshold) || multiLabelThreshold is < 0 or > 1)
            throw new InvalidOperationException("defect.classify multiLabelThreshold must be within 0..1.");
        var multiLabel = node.GetBool("multiLabel", false);
        var rejectUnclassified = node.GetBool("rejectUnclassified", true);
        var preferHumanReview = node.GetBool("preferHumanReview", true);

        var modelVersion = node.GetString("modelVersion", "rules-1") ?? "rules-1";
        var trainingDataVersion = node.GetString("trainingDataVersion", "") ?? "";
        var classWeightsJson = node.GetString("classWeightsJson", "") ?? "";
        var classWeights = ParseClassWeights(classWeightsJson);
        var minClassSamples = node.GetInt("minClassSamples", 5);
        if (minClassSamples is < 0 or > 1_000_000)
            throw new InvalidOperationException("defect.classify minClassSamples must be within 0..1000000.");

        var input = context.Require<IReadOnlyList<VisionDetection>>("detections");
        var maxDetections = node.GetInt("maxDetections", 5000);
        if (maxDetections is < 1 or > 50000)
            throw new InvalidOperationException("defect.classify maxDetections must be within 1..50000.");
        if (input.Count > maxDetections)
            throw new InvalidOperationException($"defect.classify received {input.Count} detections above maxDetections={maxDetections}; cluster upstream or raise the limit.");

        var diagnosticLimit = node.GetInt("maxDiagnosticEntries", 200);
        if (diagnosticLimit is < 1 or > 5000)
            throw new InvalidOperationException("defect.classify maxDiagnosticEntries must be within 1..5000.");

        // 模型分数：输入端口优先，其次参数 JSON。缺失时 scores/hybrid 退化为 rules 并在诊断里写明。
        var scoresByDetection = ReadClassScores(context, node, input.Count, rules);
        var scoresAvailable = scoresByDetection.Count > 0;
        if (mode == "scores" && !scoresAvailable)
            throw new InvalidOperationException(
                "defect.classify classificationMode=scores requires classScoresJson input or parameter; connect model scores or switch to rules/hybrid.");

        // 人工复核回流：覆盖模型/规则结果。
        var reviews = ReadHumanReviews(context, node);

        var classified = new List<VisionDetection>(input.Count);
        var verdicts = new List<DetectionVerdict>(input.Count);
        var counts = new Dictionary<int, (string Name, int Count)>();
        var scoreSums = new Dictionary<int, double>();
        var unknownCount = 0;
        var multiLabelCount = 0;
        var reviewApplied = 0;
        var rejectedByThreshold = 0;
        var detectionDiagnostics = new List<object>();

        for (var index = 0; index < input.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var detection = input[index];

            Rule? ruleMatch = null;
            string ruleRationale = "rules-disabled";
            var ruleConfidence = 0d;
            var failedBoundaries = new List<object>();
            var shadowedRules = new List<int>();
            if (mode is "rules" or "hybrid")
                ruleMatch = MatchRule(rules, detection, out ruleRationale, out ruleConfidence, out failedBoundaries, out shadowedRules);

            IReadOnlyList<ClassScore> modelScores = scoresByDetection.TryGetValue(index, out var scores) ? scores : [];
            var (modelClass, modelConfidence, modelRationale) = ScoreBest(modelScores, classWeights);

            DetectionVerdict verdict;
            var forcedUnknownByThreshold = false;
            if (mode == "rules")
            {
                if (ruleMatch is not null && ruleConfidence < rejectThreshold)
                {
                    verdict = UnknownVerdict(index, $"rule-confidence-below-reject-threshold:{ruleConfidence:0.####}<{rejectThreshold:0.####}");
                    forcedUnknownByThreshold = true;
                }
                else
                {
                    verdict = ruleMatch is not null
                        ? BuildRuleVerdict(index, ruleMatch, ruleConfidence, ruleRationale, rejectThreshold)
                        : UnknownVerdict(index, "no-rule-match");
                }
            }
            else if (mode == "scores")
            {
                if (modelClass is not null && modelConfidence < rejectThreshold)
                {
                    verdict = UnknownVerdict(index, $"score-confidence-below-reject-threshold:{modelConfidence:0.####}<{rejectThreshold:0.####}");
                    forcedUnknownByThreshold = true;
                }
                else
                {
                    verdict = modelClass is not null
                        ? BuildScoreVerdict(index, modelClass, modelConfidence, modelRationale, rejectThreshold, multiLabel, multiLabelThreshold, modelScores)
                        : UnknownVerdict(index, "no-class-scores");
                }
            }
            else // hybrid
            {
                if (modelClass is not null && modelConfidence < rejectThreshold && ruleMatch is null)
                {
                    verdict = UnknownVerdict(index, $"hybrid-score-below-reject-threshold:{modelConfidence:0.####}<{rejectThreshold:0.####}");
                    forcedUnknownByThreshold = true;
                }
                else if (modelClass is not null && modelConfidence >= rejectThreshold)
                {
                    verdict = BuildScoreVerdict(index, modelClass, modelConfidence, "hybrid:" + modelRationale, rejectThreshold, multiLabel, multiLabelThreshold, modelScores);
                }
                else if (ruleMatch is not null && ruleConfidence >= rejectThreshold)
                {
                    verdict = BuildRuleVerdict(index, ruleMatch, ruleConfidence, "hybrid-fallback:" + ruleRationale, rejectThreshold);
                }
                else if (ruleMatch is not null)
                {
                    verdict = UnknownVerdict(index, $"hybrid-rule-confidence-below-reject-threshold:{ruleConfidence:0.####}<{rejectThreshold:0.####}");
                    forcedUnknownByThreshold = true;
                }
                else
                {
                    verdict = UnknownVerdict(index, "hybrid-no-rule-and-no-accepted-score");
                }
            }

            // 低置信度硬约束：无论规则还是模型，低于 rejectThreshold 一律未知。
            if (verdict.ClassId != UnknownClassId && verdict.ClassConfidence < rejectThreshold)
            {
                verdict = UnknownVerdict(index, $"class-confidence-below-reject-threshold:{verdict.ClassConfidence:0.####}<{rejectThreshold:0.####}");
                forcedUnknownByThreshold = true;
            }
            if (forcedUnknownByThreshold) rejectedByThreshold++;

            // 人工复核回流覆盖（默认优先）。
            if (preferHumanReview && reviews.TryGetValue(index, out var review))
            {
                verdict = verdict with
                {
                    ClassId = review.ClassId,
                    ClassName = review.ClassName,
                    ClassLevel = review.ClassLevel,
                    ClassConfidence = 1.0,
                    UnknownScore = review.ClassId == UnknownClassId ? 1.0 : 0.0,
                    Source = "human-review",
                    Rationale = $"human-review:{review.Reviewer}:{review.Note}"
                };
                reviewApplied++;
            }

            verdicts.Add(verdict);
            if (verdict.ClassId == UnknownClassId) unknownCount++;
            if (verdict.MultiLabel) multiLabelCount++;

            classified.Add(detection with
            {
                Index = index,
                ClassId = verdict.ClassId == UnknownClassId ? 0 : verdict.ClassId,
                Confidence = Math.Clamp(verdict.ClassConfidence, 0, 1)
            });

            if (verdict.ClassId != UnknownClassId)
            {
                var previous = counts.TryGetValue(verdict.ClassId, out var entry) ? entry.Count : 0;
                counts[verdict.ClassId] = (verdict.ClassName, previous + 1);
                scoreSums[verdict.ClassId] = scoreSums.TryGetValue(verdict.ClassId, out var sum) ? sum + verdict.ClassConfidence : verdict.ClassConfidence;
            }

            if (detectionDiagnostics.Count < diagnosticLimit)
            {
                detectionDiagnostics.Add(new
                {
                    detectionIndex = index,
                    classId = verdict.ClassId,
                    className = verdict.ClassName,
                    classLevel = verdict.ClassLevel,
                    classConfidence = Math.Round(verdict.ClassConfidence, 6),
                    unknownScore = Math.Round(verdict.UnknownScore, 6),
                    source = verdict.Source,
                    multiLabel = verdict.MultiLabel,
                    labelClassIds = verdict.LabelClassIds,
                    labelClassNames = verdict.LabelClassNames,
                    rationale = verdict.Rationale,
                    ruleMatched = ruleMatch is not null,
                    ruleConfidence = Math.Round(ruleConfidence, 6),
                    modelConfidence = Math.Round(modelConfidence, 6),
                    failedBoundaries,
                    shadowedRules
                });
            }
        }

        // 主导类别：按数量再按平均置信度；全未知时 classId=0。
        KeyValuePair<int, (string Name, int Count)>? dominant = counts.Count == 0
            ? null
            : counts.OrderByDescending(p => p.Value.Count)
                .ThenByDescending(p => scoreSums.GetValueOrDefault(p.Key) / Math.Max(1, p.Value.Count))
                .First();
        var dominantClassId = dominant?.Key ?? UnknownClassId;
        var dominantClassName = dominant?.Value.Name ?? UnknownClassName;
        var dominantConfidence = dominant is null
            ? 0d
            : scoreSums.GetValueOrDefault(dominant.Value.Key) / Math.Max(1, dominant.Value.Value.Count);
        var dominantUnknownScore = 1d - Math.Clamp(dominantConfidence, 0, 1);

        // 小样本 / 类别不平衡报告。
        var classBalance = counts.OrderBy(p => p.Key).Select(p => new
        {
            classId = p.Key,
            className = p.Value.Name,
            count = p.Value.Count,
            meanConfidence = Math.Round(scoreSums.GetValueOrDefault(p.Key) / Math.Max(1, p.Value.Count), 6),
            weight = classWeights.GetValueOrDefault(p.Key, 1.0),
            fewShot = p.Value.Count < minClassSamples
        }).ToList();
        var fewShotCount = classBalance.Count(c => c.fewShot);
        var imbalanceRatio = classBalance.Count == 0
            ? 1.0
            : (double)classBalance.Max(c => c.count) / Math.Max(1, classBalance.Min(c => c.count));

        var classCountsJson = JsonSerializer.Serialize(
            classBalance
                .Select(p => new { classId = p.classId, name = p.className, count = p.count, meanConfidence = p.meanConfidence })
                .Append(new { classId = 0, name = UnknownClassName, count = unknownCount, meanConfidence = 0.0 }),
            JsonText);
        var classConfidencesJson = JsonSerializer.Serialize(
            verdicts.Select(v => new
            {
                detectionIndex = v.DetectionIndex,
                classId = v.ClassId,
                className = v.ClassName,
                classConfidence = Math.Round(v.ClassConfidence, 6),
                unknownScore = Math.Round(v.UnknownScore, 6),
                multiLabel = v.MultiLabel,
                labelClassIds = v.LabelClassIds,
                labelScores = v.LabelScores
            }), JsonText);
        var rationaleJson = JsonSerializer.Serialize(
            verdicts.Select(v => new
            {
                detectionIndex = v.DetectionIndex,
                classId = v.ClassId,
                className = v.ClassName,
                source = v.Source,
                rationale = v.Rationale
            }), JsonText);
        var classBalanceJson = JsonSerializer.Serialize(new
        {
            minClassSamples,
            fewShotCount,
            imbalanceRatio = Math.Round(imbalanceRatio, 6),
            classes = classBalance
        }, JsonText);

        var ngCount = counts.Values.Sum(entry => entry.Count) + (rejectUnclassified ? unknownCount : 0);
        var detectionDiagnosticsJson = JsonSerializer.Serialize(detectionDiagnostics, JsonText);
        var detectionDiagnosticsTruncated = input.Count > detectionDiagnostics.Count;

        var diagnostics = CoordinateValidation.Diagnostics(
            Type,
            ("count", input.Count),
            ("classificationMode", mode),
            ("classCount", counts.Count),
            ("unknownCount", unknownCount),
            ("unclassified", unknownCount), // 兼容旧键
            ("multiLabelCount", multiLabelCount),
            ("rejectedByThreshold", rejectedByThreshold),
            ("reviewAppliedCount", reviewApplied),
            ("ngCount", ngCount),
            ("rejectUnclassified", rejectUnclassified),
            ("rejectThreshold", rejectThreshold),
            ("multiLabelThreshold", multiLabelThreshold),
            ("unclassifiedClassId", UnknownClassId),
            ("unknownClassName", UnknownClassName),
            ("modelVersion", modelVersion),
            ("trainingDataVersion", trainingDataVersion),
            ("rulesHash", rulesHash),
            ("scoresAvailable", scoresAvailable),
            ("fewShotCount", fewShotCount),
            ("imbalanceRatio", imbalanceRatio),
            ("lowConfidencePolicy", "force-unknown-below-rejectThreshold"),
            ("diagnosticLimit", diagnosticLimit),
            ("diagnosticEntryCount", detectionDiagnostics.Count),
            ("diagnosticsTruncated", detectionDiagnosticsTruncated),
            ("detections", detectionDiagnosticsJson));

        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["detections"] = VisionValue.Detections(classified),
                ["count"] = VisionValue.Integer(input.Count),
                ["classId"] = VisionValue.Integer(dominantClassId),
                ["className"] = VisionValue.String(dominantClassName),
                ["classConfidence"] = VisionValue.Double(Math.Clamp(dominantConfidence, 0, 1)),
                ["unknownScore"] = VisionValue.Double(Math.Clamp(dominantUnknownScore, 0, 1)),
                ["modelVersion"] = VisionValue.String(modelVersion),
                ["trainingDataVersion"] = VisionValue.String(trainingDataVersion),
                ["unknownCount"] = VisionValue.Integer(unknownCount),
                ["unclassifiedCount"] = VisionValue.Integer(unknownCount),
                ["multiLabelCount"] = VisionValue.Integer(multiLabelCount),
                ["reviewAppliedCount"] = VisionValue.Integer(reviewApplied),
                ["rejectedByThreshold"] = VisionValue.Integer(rejectedByThreshold),
                ["ngCount"] = VisionValue.Integer(ngCount),
                ["ok"] = VisionValue.Boolean(ngCount == 0),
                ["classCountsJson"] = VisionValue.String(classCountsJson),
                ["classConfidencesJson"] = VisionValue.String(classConfidencesJson),
                ["rationaleJson"] = VisionValue.String(rationaleJson),
                ["classBalanceJson"] = VisionValue.String(classBalanceJson),
                ["detectionDiagnosticsJson"] = VisionValue.String(detectionDiagnosticsJson),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>
            {
                ["count"] = input.Count,
                ["classId"] = dominantClassId,
                ["className"] = dominantClassName,
                ["classConfidence"] = Math.Clamp(dominantConfidence, 0, 1),
                ["unknownScore"] = Math.Clamp(dominantUnknownScore, 0, 1),
                ["modelVersion"] = modelVersion,
                ["trainingDataVersion"] = trainingDataVersion,
                ["classificationMode"] = mode,
                ["classCount"] = counts.Count,
                ["unknownCount"] = unknownCount,
                ["unclassified"] = unknownCount,
                ["multiLabelCount"] = multiLabelCount,
                ["reviewAppliedCount"] = reviewApplied,
                ["rejectedByThreshold"] = rejectedByThreshold,
                ["ngCount"] = ngCount,
                ["rejectUnclassified"] = rejectUnclassified,
                ["rejectThreshold"] = rejectThreshold,
                ["rulesHash"] = rulesHash,
                ["scoresAvailable"] = scoresAvailable,
                ["fewShotCount"] = fewShotCount,
                ["imbalanceRatio"] = imbalanceRatio,
                ["classCountsJson"] = classCountsJson,
                ["classConfidencesJson"] = classConfidencesJson,
                ["rationaleJson"] = rationaleJson,
                ["classBalanceJson"] = classBalanceJson,
                ["detectionDiagnosticsJson"] = detectionDiagnosticsJson,
                ["diagnosticEntryCount"] = detectionDiagnostics.Count,
                ["diagnosticsTruncated"] = detectionDiagnosticsTruncated,
                ["diagnostics"] = diagnostics
            }));
    }

    private const string DefaultRules =
        """[{"name":"scratch","classId":1,"className":"scratch","classLevel":"major","minAspect":3,"minArea":50},{"name":"pit","classId":2,"className":"pit","classLevel":"minor","maxArea":500,"minCircularity":0.6},{"name":"stain","classId":3,"className":"stain","classLevel":"minor","minArea":500}]""";

    private sealed record HumanReview(int DetectionIndex, int ClassId, string ClassName, string ClassLevel, string Reviewer, string Note);

    private static Rule? MatchRule(
        List<Rule> rules,
        VisionDetection detection,
        out string rationale,
        out double confidence,
        out List<object> failedBoundaries,
        out List<int> shadowedRules)
    {
        var aspect = detection.Width > 0 && detection.Height > 0
            ? Math.Max(detection.Width, detection.Height) / Math.Min(detection.Width, detection.Height)
            : double.PositiveInfinity;

        Rule? match = null;
        failedBoundaries = [];
        shadowedRules = [];
        var matchedRuleIndex = -1;
        var marginScores = new List<double>();

        for (var ruleIndex = 0; ruleIndex < rules.Count; ruleIndex++)
        {
            var rule = rules[ruleIndex];
            var failures = new List<string>();
            var margins = new List<double>();
            void Boundary(string name, double actual, double bound, bool lower)
            {
                if (lower && actual < bound || !lower && actual > bound)
                {
                    failures.Add($"{name}{(lower ? ">=" : "<=")}{bound:0.####} (actual={actual:0.####})");
                    return;
                }
                // 贴边程度：0=刚好压线，1=远离边界。用于构造规则置信度，避免“压线命中=满分”。
                if (bound > 0)
                {
                    var distance = lower ? actual - bound : bound - actual;
                    var span = Math.Max(bound, 1e-9);
                    margins.Add(Math.Clamp(distance / span, 0, 1));
                }
            }
            if (rule.MinArea > 0) Boundary("minArea", detection.Area, rule.MinArea, true);
            if (rule.MaxArea > 0) Boundary("maxArea", detection.Area, rule.MaxArea, false);
            if (rule.MinAspect > 0) Boundary("minAspect", aspect, rule.MinAspect, true);
            if (rule.MaxAspect > 0) Boundary("maxAspect", aspect, rule.MaxAspect, false);
            if (rule.MinCircularity > 0) Boundary("minCircularity", detection.Circularity, rule.MinCircularity, true);
            if (rule.MaxCircularity > 0) Boundary("maxCircularity", detection.Circularity, rule.MaxCircularity, false);
            if (failures.Count > 0) { failedBoundaries.Add(new { ruleIndex, classId = rule.ClassId, failures }); continue; }
            if (match is null)
            {
                match = rule;
                matchedRuleIndex = ruleIndex;
                marginScores = margins;
            }
            else shadowedRules.Add(ruleIndex);
        }

        if (match is null)
        {
            rationale = "no-rule-match";
            confidence = 0;
            return null;
        }

        // 规则置信度 = 边界余量均值 × 规则权重；压线命中会明显低于满分，配合 rejectThreshold 落未知。
        var marginMean = marginScores.Count == 0 ? 0.75 : marginScores.Average();
        confidence = Math.Clamp(marginMean * match.Weight, 0, 1);
        rationale = $"rule[{matchedRuleIndex}]={match.Name};marginMean={marginMean:0.####};weight={match.Weight:0.####}";
        return match;
    }

    private static DetectionVerdict BuildRuleVerdict(
        int index, Rule rule, double confidence, string rationale, double rejectThreshold)
    {
        if (confidence < rejectThreshold)
            return UnknownVerdict(index, $"rule-confidence-below-reject-threshold:{confidence:0.####}<{rejectThreshold:0.####}");
        return new DetectionVerdict(
            index, rule.ClassId, rule.ClassName, rule.ClassLevel,
            confidence, 1 - confidence, "rules", rationale,
            MultiLabel: false, [rule.ClassId], [rule.ClassName], [confidence]);
    }

    private static DetectionVerdict BuildScoreVerdict(
        int index,
        ClassScore best,
        double confidence,
        string rationale,
        double rejectThreshold,
        bool multiLabel,
        double multiLabelThreshold,
        IReadOnlyList<ClassScore> scores)
    {
        if (confidence < rejectThreshold)
            return UnknownVerdict(index, $"score-confidence-below-reject-threshold:{confidence:0.####}<{rejectThreshold:0.####}");

        if (!multiLabel)
        {
            return new DetectionVerdict(
                index, best.ClassId, best.ClassName, best.ClassLevel,
                confidence, 1 - confidence, "scores", rationale,
                MultiLabel: false, [best.ClassId], [best.ClassName], [confidence]);
        }

        var labels = scores.Where(s => s.Score >= multiLabelThreshold && s.ClassId != UnknownClassId)
            .OrderByDescending(s => s.Score)
            .ToList();
        if (labels.Count == 0) labels = [best];
        return new DetectionVerdict(
            index, best.ClassId, best.ClassName, best.ClassLevel,
            confidence, 1 - confidence, "scores", rationale,
            MultiLabel: labels.Count > 1,
            labels.Select(l => l.ClassId).ToArray(),
            labels.Select(l => l.ClassName).ToArray(),
            labels.Select(l => l.Score).ToArray());
    }

    private static DetectionVerdict UnknownVerdict(int index, string rationale) =>
        new(index, UnknownClassId, UnknownClassName, "unknown",
            0, 1, "unknown", rationale,
            MultiLabel: false, [], [], []);

    private static (ClassScore? Best, double Confidence, string Rationale) ScoreBest(
        IReadOnlyList<ClassScore> scores, Dictionary<int, double> classWeights)
    {
        if (scores.Count == 0) return (null, 0, "no-class-scores");
        // 类别不平衡：权重放大少数类分数，避免大类吞掉小类。
        var weighted = scores
            .Select(s => (Score: s, Weighted: Math.Clamp(s.Score * classWeights.GetValueOrDefault(s.ClassId, 1.0), 0, 1)))
            .OrderByDescending(x => x.Weighted)
            .ToList();
        var best = weighted[0];
        var second = weighted.Count > 1 ? weighted[1].Weighted : 0d;
        var rationale = $"top={best.Score.ClassName}:{best.Score.Score:0.####};weighted={best.Weighted:0.####};runnerUp={second:0.####}";
        return (best.Score with { Score = best.Weighted }, best.Weighted, rationale);
    }

    private static Dictionary<int, double> ParseClassWeights(string json)
    {
        var result = new Dictionary<int, double>();
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("defect.classify classWeightsJson must be a JSON object of classId -> weight.");
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (!int.TryParse(property.Name, out var classId) || classId is < 1 or > 10000)
                    throw new InvalidOperationException($"defect.classify classWeightsJson key '{property.Name}' must be a classId within 1..10000.");
                if (property.Value.ValueKind != JsonValueKind.Number)
                    throw new InvalidOperationException($"defect.classify classWeightsJson[{property.Name}] must be a number.");
                var weight = property.Value.GetDouble();
                if (!double.IsFinite(weight) || weight <= 0 || weight > 100)
                    throw new InvalidOperationException($"defect.classify classWeightsJson[{property.Name}] must be within (0,100].");
                result[classId] = weight;
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"defect.classify classWeightsJson is invalid: {ex.Message}", ex);
        }
        return result;
    }

    /// <summary>
    /// 模型分类分数：输入端口 classScoresJson 优先，其次参数。
    /// 格式：`[{"detectionIndex":0,"scores":{"scratch":0.9,"pit":0.05},"classLevels":{"scratch":"major"}}]`
    /// 或 `[{"detectionIndex":0,"scores":[0.1,0.9],"classIds":[1,2],"classNames":["scratch","pit"]}]`。
    /// </summary>
    private static Dictionary<int, IReadOnlyList<ClassScore>> ReadClassScores(
        NodeExecutionContext context, NodeDefinition node, int detectionCount, List<Rule> rules)
    {
        string? raw = null;
        if (context.TryGetValue("classScoresJson", out var port) && port.Value is string portText && !string.IsNullOrWhiteSpace(portText))
            raw = portText;
        else
        {
            var param = node.GetString("classScoresJson", "") ?? "";
            if (!string.IsNullOrWhiteSpace(param)) raw = param;
        }
        if (string.IsNullOrWhiteSpace(raw)) return [];

        // 规则表提供 classId → name/level 兜底。
        var ruleLookup = rules.ToDictionary(r => r.ClassId, r => (r.ClassName, r.ClassLevel));

        var result = new Dictionary<int, IReadOnlyList<ClassScore>>();
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("defect.classify classScoresJson must be a JSON array.");
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException("defect.classify classScoresJson entries must be objects.");
                if (!item.TryGetProperty("detectionIndex", out var indexValue) || !indexValue.TryGetInt32(out var detectionIndex))
                    throw new InvalidOperationException("defect.classify classScoresJson entries need integer detectionIndex.");
                if (detectionIndex < 0 || detectionIndex >= detectionCount)
                    throw new InvalidOperationException($"defect.classify classScoresJson detectionIndex {detectionIndex} is out of range 0..{detectionCount - 1}.");

                var scores = new List<ClassScore>();
                if (item.TryGetProperty("scores", out var scoresValue) && scoresValue.ValueKind == JsonValueKind.Object)
                {
                    foreach (var scoreProperty in scoresValue.EnumerateObject())
                    {
                        if (scoreProperty.Value.ValueKind != JsonValueKind.Number)
                            throw new InvalidOperationException($"defect.classify classScoresJson[{detectionIndex}].scores['{scoreProperty.Name}'] must be a number.");
                        var score = scoreProperty.Value.GetDouble();
                        if (!double.IsFinite(score) || score is < 0 or > 1)
                            throw new InvalidOperationException($"defect.classify classScoresJson[{detectionIndex}].scores['{scoreProperty.Name}'] must be within 0..1.");
                        var className = scoreProperty.Name;
                        var classId = ruleLookup.FirstOrDefault(r => r.Value.ClassName.Equals(className, StringComparison.OrdinalIgnoreCase)).Key;
                        if (classId == 0 && !int.TryParse(className, out classId))
                            classId = scores.Count + 1;
                        var level = item.TryGetProperty("classLevels", out var levels)
                            && levels.ValueKind == JsonValueKind.Object
                            && levels.TryGetProperty(className, out var levelValue)
                                ? levelValue.GetString() ?? "minor" : "minor";
                        scores.Add(new ClassScore(classId, className, level, score));
                    }
                }
                else if (item.TryGetProperty("scores", out var scoreArray) && scoreArray.ValueKind == JsonValueKind.Array)
                {
                    var classIds = ReadOptionalIntArray(item, "classIds");
                    var classNames = ReadOptionalStringArray(item, "classNames");
                    var index = 0;
                    foreach (var scoreValue in scoreArray.EnumerateArray())
                    {
                        if (scoreValue.ValueKind != JsonValueKind.Number)
                            throw new InvalidOperationException($"defect.classify classScoresJson[{detectionIndex}].scores[{index}] must be a number.");
                        var score = scoreValue.GetDouble();
                        if (!double.IsFinite(score) || score is < 0 or > 1)
                            throw new InvalidOperationException($"defect.classify classScoresJson[{detectionIndex}].scores[{index}] must be within 0..1.");
                        var classId = classIds is not null && index < classIds.Length ? classIds[index] : index + 1;
                        var className = classNames is not null && index < classNames.Length ? classNames[index] : $"class{classId}";
                        var level = ruleLookup.TryGetValue(classId, out var known) ? known.ClassLevel : "minor";
                        scores.Add(new ClassScore(classId, className, level, score));
                        index++;
                    }
                }
                else
                {
                    throw new InvalidOperationException($"defect.classify classScoresJson[{detectionIndex}] needs a scores object or array.");
                }
                result[detectionIndex] = scores;
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"defect.classify classScoresJson is invalid: {ex.Message}", ex);
        }
        return result;
    }

    private static int[]? ReadOptionalIntArray(JsonElement item, string property)
    {
        if (!item.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array) return null;
        return value.EnumerateArray().Select(e => e.GetInt32()).ToArray();
    }

    private static string[]? ReadOptionalStringArray(JsonElement item, string property)
    {
        if (!item.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array) return null;
        return value.EnumerateArray().Select(e => e.GetString() ?? "").ToArray();
    }

    /// <summary>
    /// 人工复核回流：`[{"detectionIndex":0,"classId":2,"className":"pit","classLevel":"minor","reviewer":"zhang","note":"确认凹坑"}]`。
    /// 输入端口 humanReviewJson 优先，其次参数。默认覆盖模型/规则结果。
    /// </summary>
    private static Dictionary<int, HumanReview> ReadHumanReviews(NodeExecutionContext context, NodeDefinition node)
    {
        string? raw = null;
        if (context.TryGetValue("humanReviewJson", out var port) && port.Value is string portText && !string.IsNullOrWhiteSpace(portText))
            raw = portText;
        else
        {
            var param = node.GetString("humanReviewJson", "") ?? "";
            if (!string.IsNullOrWhiteSpace(param)) raw = param;
        }
        if (string.IsNullOrWhiteSpace(raw)) return [];

        var result = new Dictionary<int, HumanReview>();
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("defect.classify humanReviewJson must be a JSON array.");
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException("defect.classify humanReviewJson entries must be objects.");
                if (!item.TryGetProperty("detectionIndex", out var indexValue) || !indexValue.TryGetInt32(out var detectionIndex) || detectionIndex < 0)
                    throw new InvalidOperationException("defect.classify humanReviewJson entries need a non-negative detectionIndex.");
                if (!item.TryGetProperty("classId", out var classIdValue) || !classIdValue.TryGetInt32(out var classId) || classId is < 0 or > 10000)
                    throw new InvalidOperationException("defect.classify humanReviewJson entries need classId within 0..10000.");
                var className = item.TryGetProperty("className", out var nameValue) ? nameValue.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(className))
                    className = classId == UnknownClassId ? UnknownClassName : $"class{classId}";
                var classLevel = item.TryGetProperty("classLevel", out var levelValue) ? levelValue.GetString() ?? "minor" : "minor";
                var reviewer = item.TryGetProperty("reviewer", out var reviewerValue) ? reviewerValue.GetString() ?? "unknown" : "unknown";
                var note = item.TryGetProperty("note", out var noteValue) ? noteValue.GetString() ?? "" : "";
                result[detectionIndex] = new HumanReview(detectionIndex, classId, className, classLevel, reviewer, note);
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"defect.classify humanReviewJson is invalid: {ex.Message}", ex);
        }
        return result;
    }
}
