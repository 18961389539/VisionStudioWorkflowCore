using VisionStudio.Optimization;

namespace VisionStudio.AI.Tests;

/// <summary>
/// P1 AI 自动调参闭环（2026-12-22）：
/// 自然语言目标/约束解析、隔离数据集批量验证、证据/约束评估、Pareto 前沿、
/// 独立验证集复核、前后对比报告与历史持久化。
/// </summary>
public sealed class OptimizationClosedLoopTests
{
    [Fact]
    public void ParseRequirement_ExtractsObjectiveAndEngineeringConstraints()
    {
        var interpretation = ParameterConstraintValidator.ParseRequirement(
            "帮我优化圆拟合节点，优先降低漏检率，单次执行时间不能超过15ms，重复测量标准差小于0.05像素。");

        Assert.Equal(OptimizationObjective.MinimizeFalseNegatives, interpretation.Objective);
        Assert.Equal(15, interpretation.Constraints.MaxP99CycleTimeMs);
        Assert.Equal(0.05, interpretation.Constraints.MaxMeasurementStdDevPx!.Value, 6);
        Assert.NotEmpty(interpretation.RecognizedClauses);
        Assert.Empty(interpretation.Warnings);
    }

    [Fact]
    public void ParseRequirement_SupportsEnglishAndOtherObjectives()
    {
        var falsePositive = ParameterConstraintValidator.ParseRequirement(
            "Optimize fit circle node, prioritize false positive reduction, P99 execution time <= 12 ms, bias less than 0.2 px");
        Assert.Equal(OptimizationObjective.MinimizeFalsePositives, falsePositive.Objective);
        Assert.Equal(12, falsePositive.Constraints.MaxP99CycleTimeMs);
        Assert.Equal(0.2, falsePositive.Constraints.MaxMeasurementBiasPx!.Value, 6);

        var stability = ParameterConstraintValidator.ParseRequirement("优先提高稳定性");
        Assert.Equal(OptimizationObjective.MaximizeStability, stability.Objective);

        var cycle = ParameterConstraintValidator.ParseRequirement("优先缩短节拍，执行时间不超过 15 毫秒");
        Assert.Equal(OptimizationObjective.MinimizeCycleTime, cycle.Objective);
        Assert.Equal(15, cycle.Constraints.MaxP99CycleTimeMs);
    }

    [Fact]
    public void ConstraintValidator_RequiresMetricEvidenceAndAcceptsZeroStdDev()
    {
        var constraints = new OptimizationConstraints(MaxP99CycleTimeMs: 15, MaxMeasurementStdDevPx: 0.05);
        var zeroStd = new OptimizationTrial("ok", FalseNegatives: 0, TruePositives: 10, FalsePositives: 0, TrueNegatives: 10,
            MeasurementStdDevPx: 0, P99CycleTimeMs: 12);
        var zeroCheck = ParameterConstraintValidator.ValidateTrial(zeroStd, constraints);
        Assert.True(zeroCheck.Passed);
        Assert.Contains(zeroCheck.Checks, check => check.Contains("重复测量标准差", StringComparison.Ordinal));

        var missingStd = zeroStd with { MeasurementStdDevPx = null };
        var missingCheck = ParameterConstraintValidator.ValidateTrial(missingStd, constraints);
        Assert.False(missingCheck.Passed);
        Assert.Contains(missingCheck.Violations, v => v.Contains("重复测量标准差缺少证据", StringComparison.Ordinal));

        var tooSlow = zeroStd with { P99CycleTimeMs = 20 };
        var slowCheck = ParameterConstraintValidator.ValidateTrial(tooSlow, constraints);
        Assert.False(slowCheck.Passed);
        Assert.Contains(slowCheck.Violations, v => v.Contains("P99执行时间", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DatasetTrialExecutor_AggregatesMetricsAndZeroStdDevCorrectly()
    {
        var runner = new SyntheticSampleRunner();
        var executor = new DatasetTrialExecutor(runner);
        var items = Items().Take(4).ToArray();
        // 所有样本测量值完全一致 => 标准差为合法 0，而不是缺失。
        var flatValues = new SyntheticSampleRunner(forceConstantMeasurement: true);
        var flatExecutor = new DatasetTrialExecutor(flatValues);
        var trial = await flatExecutor.ExecuteAsync("s", "c", "node", new Dictionary<string, double> { ["threshold"] = 0.2 }, items, default);
        Assert.Equal(0.0, trial.MeasurementStdDevPx);
        Assert.Equal(4, trial.PositiveSamples + trial.NegativeSamples);
        Assert.NotNull(trial.P95CycleTimeMs);
        Assert.NotNull(trial.P99CycleTimeMs);
        Assert.Null(trial.ParameterSensitivity); // 由调用方/更高层补充，缺失会显式惩罚

        var detailed = await executor.ExecuteDetailedAsync("s", "c", "node", new Dictionary<string, double> { ["threshold"] = 0.8 }, Items(), default);
        Assert.True(detailed.Trial.FalseNegatives > 0);
        Assert.NotEmpty(detailed.FailedSamples);
        Assert.All(detailed.FailedSamples, failed => Assert.Equal("NG", failed.ExpectedDisposition));
    }

    [Fact]
    public void ParetoFrontSelector_ReturnsNonDominatedCandidatesOnly()
    {
        var points = new[]
        {
            new ParetoPoint("a", 0.01, 0.05, 10, 0.04),
            new ParetoPoint("b", 0.05, 0.01, 10, 0.04), // 与 a 互不支配
            new ParetoPoint("c", 0.02, 0.06, 12, 0.05), // 被 a 支配
            new ParetoPoint("d", 0.01, 0.05, 10, 0.04)  // 与 a 完全相同也不互相支配（去重保留 a 之前先到）
        };
        var front = ParetoFrontSelector.Select(points);
        Assert.Contains("a", front);
        Assert.Contains("b", front);
        Assert.DoesNotContain("c", front);
    }

    [Fact]
    public async Task ClosedLoop_RunsFullPipeline_ProducesReportAndPersistsHistory()
    {
        var root = Path.Combine(Path.GetTempPath(), "visionstudio-opt-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var history = new OptimizationHistoryStore(root);
            var executor = new DatasetTrialExecutor(new SyntheticSampleRunner());
            var runner = new OptimizationRunner(executor, history);
            var request = new OptimizationSessionRequest(
                NodeId: "circle-1",
                DatasetId: "dataset-1",
                RequirementText: "帮我优化圆拟合节点，优先降低漏检率，单次执行时间不能超过15ms，重复测量标准差小于0.05像素。",
                Ranges: [new ParameterRange("threshold", 0.2, 0.9, 0.1, 0.8)],
                MaxCandidates: 8,
                HoldoutFraction: 0.3,
                CurrentParameters: new Dictionary<string, double> { ["threshold"] = 0.8 });

            var session = await runner.RunAsync(request, Items());

            Assert.Equal(OptimizationSessionStatus.AwaitingApproval, session.Status);
            Assert.Null(session.Error);
            Assert.NotNull(session.Report);
            var report = session.Report!;
            Assert.NotNull(report.Recommended);
            Assert.NotNull(report.Baseline);
            Assert.NotNull(report.Holdout);
            Assert.True(report.Holdout!.Performed);
            Assert.True(report.Holdout.Passed);
            Assert.Equal(report.Recommended!.CandidateId, report.Holdout.CandidateId);
            Assert.Equal(EvaluationEvidenceStatus.Valid, report.Recommended.EvidenceStatus);
            Assert.True(report.Recommended.ConstraintsSatisfied);
            Assert.True(report.Recommended.EligibleForRecommendation);
            Assert.True(report.Recommended.HoldoutPassed);
            Assert.True(report.Recommended.Values["threshold"] < 0.5);
            Assert.NotEmpty(report.ParetoFrontCandidateIds);
            Assert.Contains(report.Recommended.CandidateId, report.ParetoFrontCandidateIds);
            Assert.NotEmpty(report.BaselineFailedSamples);
            Assert.Contains("推荐", report.Summary, StringComparison.Ordinal);
            Assert.Contains("独立验证集", report.Summary, StringComparison.Ordinal);
            Assert.NotEmpty(report.RecognizedClauses);
            Assert.Equal(15, report.Constraints.MaxP99CycleTimeMs);
            Assert.Equal(0.05, report.Constraints.MaxMeasurementStdDevPx!.Value);

            // 前后对比报告包含用户要求的指标表。
            var rows = report.BeforeAfter.ToDictionary(row => row.Metric, row => row);
            Assert.Contains("样本数量", rows.Keys);
            Assert.Contains("漏检数量", rows.Keys);
            Assert.Contains("误检数量", rows.Keys);
            Assert.Contains("测量标准差", rows.Keys);
            Assert.Contains("平均执行时间", rows.Keys);
            Assert.Contains("P99执行时间", rows.Keys);
            Assert.True(ParseNumber(rows["漏检数量"].Before) > ParseNumber(rows["漏检数量"].After));
            Assert.True(rows["测量标准差"].Before.Length > 0 && rows["测量标准差"].After.Length > 0);
            Assert.Equal(report.Candidates.Count, report.Plan.Candidates.Count);
            Assert.All(report.Candidates, candidate => Assert.True(candidate.Values.ContainsKey("threshold")));

            // 历史持久化：会话、报告、候选与采用/拒绝状态都可回查。
            var loaded = await new OptimizationHistoryStore(root).GetAsync(session.SessionId);
            Assert.NotNull(loaded);
            Assert.Equal(OptimizationSessionStatus.AwaitingApproval, loaded!.Status);
            Assert.Equal(report.Recommended.CandidateId, loaded.Report!.Recommended!.CandidateId);
            var listed = await history.ListAsync();
            Assert.Contains(listed, item => item.SessionId == session.SessionId);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ClosedLoop_AllCandidatesInvalidOrConstraintViolating_ReportsNoUsablePlan()
    {
        var root = Path.Combine(Path.GetTempPath(), "visionstudio-opt-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var history = new OptimizationHistoryStore(root);
            var runner = new OptimizationRunner(new DatasetTrialExecutor(new SyntheticSampleRunner()), history);
            var request = new OptimizationSessionRequest(
                NodeId: "circle-1",
                DatasetId: "dataset-1",
                RequirementText: "优先降低漏检率，重复测量标准差小于0.0001像素",
                Ranges: [new ParameterRange("threshold", 0.2, 0.9, 0.1, 0.8)],
                MaxCandidates: 6,
                HoldoutFraction: 0.3,
                CurrentParameters: new Dictionary<string, double> { ["threshold"] = 0.8 });

            var session = await runner.RunAsync(request, Items());

            Assert.Equal(OptimizationSessionStatus.NoUsableCandidate, session.Status);
            Assert.NotNull(session.Report);
            Assert.Null(session.Report!.Recommended);
            Assert.Contains("无可用方案", session.Report.Summary, StringComparison.Ordinal);
            Assert.Empty(session.Report.BeforeAfter);
            Assert.Null(session.Report.Holdout);
            Assert.All(session.Report.Candidates, candidate => Assert.False(candidate.EligibleForRecommendation));
            Assert.All(session.Report.Candidates, candidate => Assert.False(candidate.ConstraintsSatisfied));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task HistoryStore_PersistsDecisionsAtomically()
    {
        var root = Path.Combine(Path.GetTempPath(), "visionstudio-opt-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new OptimizationHistoryStore(root);
            var request = new OptimizationSessionRequest("node", "dataset", "优先降低漏检率");
            var session = new OptimizationSession("opt-session-1", OptimizationSessionStatus.AwaitingApproval, request, null, null,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            await store.SaveAsync(session);
            var updated = await store.UpdateAsync("opt-session-1", item => item with
            {
                Status = OptimizationSessionStatus.Adopted,
                DecidedBy = "engineer",
                DecidedAt = DateTimeOffset.UtcNow,
                DecisionNote = "reviewed"
            });
            Assert.Equal(OptimizationSessionStatus.Adopted, updated.Status);
            var reloaded = await new OptimizationHistoryStore(root).GetAsync("opt-session-1");
            Assert.NotNull(reloaded);
            Assert.Equal(OptimizationSessionStatus.Adopted, reloaded!.Status);
            Assert.Equal("engineer", reloaded.DecidedBy);
            Assert.Equal("reviewed", reloaded.DecisionNote);
            await Assert.ThrowsAsync<KeyNotFoundException>(() => store.UpdateAsync("missing", item => item));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DatasetTrialExecutor_RespectsConfigurableReviewPolicies_AndNeverDefaultsUnknownToOk()
    {
        var items = new[]
        {
            new OptimizationDatasetItem("ok-1", "OK"),
            new OptimizationDatasetItem("ng-1", "NG"),
            new OptimizationDatasetItem("rev-on-ok", "OK"),
            new OptimizationDatasetItem("unk-on-ok", "OK")
        };
        var runner = new FixedOutcomeRunner(new Dictionary<string, string?>
        {
            ["ok-1"] = "OK",
            ["ng-1"] = "NG",
            ["rev-on-ok"] = "REVIEW",
            ["unk-on-ok"] = null
        });
        var executor = new DatasetTrialExecutor(runner);
        var parameters = new Dictionary<string, double> { ["threshold"] = 0.5 };

        // 1. TreatAsNg：REVIEW 计入误检（FalsePositives），UNKNOWN 也保守计入误检
        var asNg = await executor.ExecuteAsync("s", "c", "n", parameters, items, default, ReviewDispositionPolicy.TreatAsNg);
        Assert.Equal(1, asNg.ReviewCount);
        Assert.Equal(1, asNg.UnknownCount);
        Assert.Equal(1, asNg.TruePositives);
        Assert.Equal(1, asNg.TrueNegatives);
        Assert.Equal(2, asNg.FalsePositives);

        // 2. TreatAsOk：REVIEW 在预期 OK 上计入 TrueNegatives，但 UNKNOWN 仍不默认 OK
        var asOk = await executor.ExecuteAsync("s", "c", "n", parameters, items, default, ReviewDispositionPolicy.TreatAsOk);
        Assert.Equal(1, asOk.ReviewCount);
        Assert.Equal(1, asOk.UnknownCount);
        Assert.Equal(2, asOk.TrueNegatives);
        Assert.Equal(1, asOk.FalsePositives);

        // 3. ExcludeFromJudged：REVIEW 单独统计，不计入混淆矩阵，但与 ParameterRanker 样本数校验自洽
        var excluded = await executor.ExecuteAsync("s", "c", "n", parameters, items, default, ReviewDispositionPolicy.ExcludeFromJudged);
        Assert.Equal(1, excluded.ReviewCount);
        Assert.Equal(1, excluded.TrueNegatives);
        Assert.Equal(1, excluded.FalsePositives); // 仅 unk-on-ok
        Assert.Equal(4, excluded.ValidationSampleCount);

        var plan = new OptimizationPlan("p", "n", OptimizationObjective.MinimizeFalsePositives,
            [new ParameterRange("threshold", 0.1, 0.9, 0.1, 0.5)],
            [new OptimizationCandidate("c", parameters)], 1, "Grid", "test");
        var ranking = ParameterRanker.Rank(plan, [excluded]);
        Assert.Equal(EvaluationEvidenceStatus.Valid, ranking.Ranking.Single().EvidenceStatus);
    }

    [Fact]
    public async Task OptimizationRunner_IncludesConfiguredReviewPolicyInReportAndSummary()
    {
        var items = Items();
        var runner = new SyntheticSampleRunner();
        var executor = new DatasetTrialExecutor(runner);
        var root = Path.Combine(Path.GetTempPath(), "vs-opt-review-policy-" + Guid.NewGuid().ToString("N"));
        try
        {
            var history = new OptimizationHistoryStore(root);
            var orchestrator = new OptimizationRunner(executor, history);
            var request = new OptimizationSessionRequest(
                NodeId: "fit-circle",
                DatasetId: "ds-1",
                RequirementText: "优先降低漏检率",
                Ranges: [new ParameterRange("threshold", 0.2, 0.8, 0.2, 0.5)],
                MaxCandidates: 8,
                ReviewPolicy: ReviewDispositionPolicy.ExcludeFromJudged);

            var session = await orchestrator.RunAsync(request, items);
            Assert.NotNull(session.Report);
            Assert.Equal(ReviewDispositionPolicy.ExcludeFromJudged, session.Report!.ReviewPolicy);
            Assert.Contains("ExcludeFromJudged", session.Report.ReviewPolicyDescription);
            Assert.Contains("ExcludeFromJudged", session.Report.Summary);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private sealed class FixedOutcomeRunner(IReadOnlyDictionary<string, string?> outcomes) : IOptimizationSampleRunner
    {
        public Task<OptimizationSampleOutcome> RunAsync(OptimizationSampleRunRequest request, CancellationToken ct)
        {
            var actual = outcomes.GetValueOrDefault(request.Item.ItemId);
            return Task.FromResult(new OptimizationSampleOutcome(
                request.Item.ItemId, request.Item.ExpectedDisposition, actual!, true, 5.0));
        }
    }

    [Fact]
    public void SplitThreeWay_PreventsCrossSplitLeakageByProductSerialAndImageHash_AndIsReproducible()
    {
        var items = new List<OptimizationDatasetItem>();
        // 10 个产品，每个产品连续拍摄 10 张（共 100 张），且包含跨产品编号的重复图像哈希
        for (var p = 0; p < 10; p++)
        {
            var expected = p < 5 ? "NG" : "OK";
            var sn = $"SN-{p:D3}";
            for (var shot = 0; shot < 10; shot++)
            {
                // p=0 与 p=1 的第 0 张共享同一图像内容哈希，验证重复图片也不会跨集
                var hash = (p <= 1 && shot == 0) ? "dup-hash-01" : $"hash-{p}-{shot}";
                items.Add(new OptimizationDatasetItem(
                    ItemId: $"item-{p}-{shot}",
                    ExpectedDisposition: expected,
                    ProductSerialNumber: sn,
                    ImageContentHash: hash));
            }
        }

        var split1 = HoldoutValidationService.SplitThreeWay(
            items, 0.6, 0.2, 0.2, DatasetSplitStrategy.ByProductSerialNumber, seed: "seed-v1");
        var split2 = HoldoutValidationService.SplitThreeWay(
            items, 0.6, 0.2, 0.2, DatasetSplitStrategy.ByProductSerialNumber, seed: "seed-v1");

        // 1. 可复现性
        Assert.Equal(split1.Tuning.Select(x => x.ItemId), split2.Tuning.Select(x => x.ItemId));
        Assert.Equal(split1.Validation.Select(x => x.ItemId), split2.Validation.Select(x => x.ItemId));
        Assert.Equal(split1.FinalAcceptance.Select(x => x.ItemId), split2.FinalAcceptance.Select(x => x.ItemId));
        Assert.Equal(100, split1.Tuning.Count + split1.Validation.Count + split1.FinalAcceptance.Count);
        Assert.NotEmpty(split1.Tuning);
        Assert.NotEmpty(split1.Validation);
        Assert.NotEmpty(split1.FinalAcceptance);

        // 2. 同一产品编号绝不跨集合出现
        var tuningSns = split1.Tuning.Select(x => x.ProductSerialNumber!).ToHashSet();
        var valSns = split1.Validation.Select(x => x.ProductSerialNumber!).ToHashSet();
        var finalSns = split1.FinalAcceptance.Select(x => x.ProductSerialNumber!).ToHashSet();
        Assert.Empty(tuningSns.Intersect(valSns));
        Assert.Empty(tuningSns.Intersect(finalSns));
        Assert.Empty(valSns.Intersect(finalSns));

        // 3. 重复图片（相同 ImageContentHash）绝不跨集合出现
        var tuningHashes = split1.Tuning.Select(x => x.ImageContentHash!).ToHashSet();
        var valHashes = split1.Validation.Select(x => x.ImageContentHash!).ToHashSet();
        var finalHashes = split1.FinalAcceptance.Select(x => x.ImageContentHash!).ToHashSet();
        Assert.Empty(tuningHashes.Intersect(valHashes));
        Assert.Empty(tuningHashes.Intersect(finalHashes));
        Assert.Empty(valHashes.Intersect(finalHashes));
    }

    [Fact]
    public async Task OptimizationRunner_FinalAcceptanceSetDoesNotParticipateInCandidateSelection_AndInsufficientGroupsReportInsufficientEvidence()
    {
        var items = Items();
        var split = HoldoutValidationService.SplitThreeWay(items, 0.6, 0.2, 0.2, DatasetSplitStrategy.ByItem, "optimization-holdout-v1");
        var finalIds = split.FinalAcceptance.Select(x => x.ItemId).ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(finalIds);

        var evaluatedByItem = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var trackingRunner = new TrackingRunner(new SyntheticSampleRunner(), evaluatedByItem);
        var executor = new DatasetTrialExecutor(trackingRunner);
        var root = Path.Combine(Path.GetTempPath(), "vs-opt-threeway-" + Guid.NewGuid().ToString("N"));
        try
        {
            var orchestrator = new OptimizationRunner(executor, new OptimizationHistoryStore(root));
            var request = new OptimizationSessionRequest(
                NodeId: "fit-circle",
                DatasetId: "ds-threeway",
                RequirementText: "优先降低漏检率",
                Ranges: [new ParameterRange("threshold", 0.2, 0.8, 0.2, 0.5)],
                MaxCandidates: 8,
                HoldoutFraction: 0.4,
                SplitStrategy: DatasetSplitStrategy.ByItem,
                SplitSeed: "optimization-holdout-v1");

            var session = await orchestrator.RunAsync(request, items);
            Assert.NotNull(session.Report?.Recommended);
            Assert.NotNull(session.Report!.FinalAcceptance);
            Assert.True(session.Report.FinalAcceptance!.Passed);

            // 最终验收集样本仅被最终推荐候选评估过 1 次，绝不参与多候选筛选
            var recommendedId = session.Report.Recommended!.CandidateId;
            foreach (var finalId in finalIds)
            {
                var candidatesForFinalItem = evaluatedByItem[finalId];
                Assert.Single(candidatesForFinalItem);
                Assert.Contains(recommendedId, candidatesForFinalItem);
            }

            // 样本不足（只有 2 个独立产品编号）时明确提示证据不足
            var insufficientItems = Enumerable.Range(0, 10)
                .Select(i => new OptimizationDatasetItem($"dup-{i}", i < 5 ? "NG" : "OK", ["scratch"],
                    "intensity=0.50", ProductSerialNumber: i < 5 ? "SN-NG-ONLY" : "SN-OK-ONLY"))
                .ToArray();
            var insufficientSession = await orchestrator.RunAsync(
                request with { SessionId = "opt-insufficient", SplitStrategy = DatasetSplitStrategy.ByProductSerialNumber },
                insufficientItems);
            Assert.Equal(OptimizationSessionStatus.NoUsableCandidate, insufficientSession.Status);
            Assert.Contains("证据不足", insufficientSession.Report!.Summary);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DatasetTrialExecutor_ComputesPerDefectRecallIndependently_AndCriticalDefectGateBlocksRecommendation()
    {
        // 同一图片包含多个缺陷标注，且包含 Critical 缺陷 crack
        var items = new[]
        {
            new OptimizationDatasetItem("img-1", "NG", DefectAnnotations: [
                new DefectAnnotation("scratch", "Major", "roi-1", Critical: false),
                new DefectAnnotation("crack", "Critical", "roi-2", Critical: true)
            ]),
            new OptimizationDatasetItem("img-2", "NG", DefectAnnotations: [
                new DefectAnnotation("scratch", "Major", "roi-1", Critical: false),
                new DefectAnnotation("stain", "Minor", "roi-3", Critical: false)
            ]),
            new OptimizationDatasetItem("img-3", "OK")
        };

        // 模型只检出了 scratch 和 stain，漏掉了关键缺陷 crack（召回率 0%）
        var runner = new MultiDefectOutcomeRunner(new Dictionary<string, string[]>
        {
            ["img-1"] = ["scratch"],
            ["img-2"] = ["scratch", "stain"],
            ["img-3"] = []
        });
        var executor = new DatasetTrialExecutor(runner);
        var trial = await executor.ExecuteAsync(
            "s-defect", "c-1", "node", new Dictionary<string, double> { ["threshold"] = 0.5 }, items, default);

        Assert.Equal(3, trial.ExpectedDefectTypes);
        Assert.Equal(2, trial.CoveredDefectTypes);
        Assert.NotNull(trial.DefectRecalls);

        var scratch = trial.DefectRecalls!.Single(d => d.DefectType == "scratch");
        var stain = trial.DefectRecalls!.Single(d => d.DefectType == "stain");
        var crack = trial.DefectRecalls!.Single(d => d.DefectType == "crack");
        Assert.Equal(2, scratch.ExpectedCount);
        Assert.Equal(2, scratch.DetectedCount);
        Assert.Equal(1.0, scratch.Recall, 6);
        Assert.Equal(1.0, stain.Recall, 6);
        Assert.True(crack.Critical);
        Assert.Equal(1, crack.ExpectedCount);
        Assert.Equal(0, crack.DetectedCount);
        Assert.Equal(0.0, crack.Recall, 6);

        // 关键缺陷最低召回率门禁：未达到 0.90 时禁止推荐
        var candidate = new OptimizationCandidate("c-1", new Dictionary<string, double> { ["threshold"] = 0.5 });
        var constraints = new OptimizationConstraints(MinCriticalDefectRecall: 0.90);
        var evaluation = CandidateEvaluator.Evaluate(
            OptimizationObjective.MinimizeFalseNegatives, constraints, candidate, trial, "node");
        Assert.False(evaluation.ConstraintsSatisfied);
        Assert.False(evaluation.EligibleForRecommendation);
        Assert.Contains(evaluation.ConstraintViolations, v => v.Contains("crack") && v.Contains("召回率"));

        // 当关键缺陷达到最低召回率要求时允许通过
        var passingTrial = trial with
        {
            CoveredDefectTypes = 3,
            DefectRecalls = trial.DefectRecalls!
                .Select(d => d.DefectType == "crack" ? d with { DetectedCount = 1, Recall = 1.0 } : d)
                .ToArray()
        };
        var passedEval = CandidateEvaluator.Evaluate(
            OptimizationObjective.MinimizeFalseNegatives, constraints, candidate, passingTrial, "node");
        Assert.True(passedEval.ConstraintsSatisfied);
        Assert.True(passedEval.EligibleForRecommendation);
    }

    [Fact]
    public async Task DatasetTrialExecutor_SeparatesRepeatabilityFromSizeDifferences_ComputesMaeRmseSegmentedErrors_AndGuardsUnits()
    {
        // 工件 A (10mm), B (11mm), C (12mm)，每个工件重复采集 3 次，单位 mm，坐标系 world
        var items = new List<OptimizationDatasetItem>();
        var nominals = new[] { ("SN-A", 10.0, "center", "0deg"), ("SN-B", 11.0, "edge", "45deg"), ("SN-C", 12.0, "edge", "90deg") };
        foreach (var (sn, nom, pos, ang) in nominals)
        {
            for (var r = 0; r < 3; r++)
            {
                items.Add(new OptimizationDatasetItem(
                    ItemId: $"{sn}-{r}",
                    ExpectedDisposition: "OK",
                    ProductSerialNumber: sn,
                    ExpectedUnit: "mm",
                    ExpectedCoordinateFrame: "world",
                    SizeBucket: $"{nom:0}mm",
                    PositionBucket: pos,
                    AngleBucket: ang));
            }
        }

        // 算法 A：随工件尺寸准确变化（+0.01, +0.00, +0.02），合并重复性标准差 = 0.01mm，MAE = 0.01mm
        var algoA = new FixedMeasurementRunner(item =>
        {
            var nom = item.ProductSerialNumber switch { "SN-A" => 10.0, "SN-B" => 11.0, _ => 12.0 };
            var rep = int.Parse(item.ItemId.Split('-').Last());
            var delta = rep switch { 0 => 0.01, 1 => 0.00, _ => 0.02 };
            return (nom + delta, nom, "mm", "world");
        });
        var trialA = await new DatasetTrialExecutor(algoA).ExecuteAsync(
            "s-m", "algo-a", "node", new Dictionary<string, double> { ["t"] = 0.5 }, items, default);

        // 毫米结果绝不进入像素指标 MeasurementStdDevPx
        Assert.Null(trialA.MeasurementStdDevPx);
        Assert.Null(trialA.MeasurementBiasPx);
        Assert.NotNull(trialA.Measurement);
        Assert.True(trialA.Measurement!.UnitConsistent);
        Assert.True(trialA.Measurement.CoordinateFrameConsistent);
        Assert.Equal("mm", trialA.Measurement.Unit);
        Assert.Equal(3, trialA.Measurement.RepeatGroupCount);
        Assert.Equal(0.01, trialA.Measurement.RepeatabilityStdDev!.Value, 6);
        Assert.Equal(0.01, trialA.Measurement.MeanBias!.Value, 6);
        Assert.Equal(0.01, trialA.Measurement.Mae!.Value, 6);
        Assert.Equal(Math.Sqrt((0.0001 + 0 + 0.0004) / 3.0), trialA.Measurement.Rmse!.Value, 6);
        Assert.Equal(0.02, trialA.Measurement.MaxAbsoluteError!.Value, 6);
        Assert.Equal(3, trialA.Measurement.SizeBucketErrors.Count);
        Assert.Equal(2, trialA.Measurement.PositionBucketErrors.Count);
        Assert.Equal(3, trialA.Measurement.AngleBucketErrors.Count);

        // 算法 B：恒定输出 11.00mm（重复性标准差为 0，但 MAE/RMSE/MaxAE 暴露严重误差）
        var algoB = new FixedMeasurementRunner(item =>
        {
            var nom = item.ProductSerialNumber switch { "SN-A" => 10.0, "SN-B" => 11.0, _ => 12.0 };
            return (11.0, nom, "mm", "world");
        });
        var trialB = await new DatasetTrialExecutor(algoB).ExecuteAsync(
            "s-m", "algo-b", "node", new Dictionary<string, double> { ["t"] = 0.5 }, items, default);
        Assert.Equal(0.0, trialB.Measurement!.RepeatabilityStdDev!.Value, 6);
        Assert.Equal(2.0 / 3.0, trialB.Measurement.Mae!.Value, 6);
        Assert.Equal(Math.Sqrt(2.0 / 3.0), trialB.Measurement.Rmse!.Value, 6);
        Assert.Equal(1.0, trialB.Measurement.MaxAbsoluteError!.Value, 6);

        // 单位不一致（期望 mm，实际返回 px）必须标记 Invalid 并禁止推荐
        var mismatchRunner = new FixedMeasurementRunner(item => (100.0, 10.0, "px", "world"));
        var mismatchTrial = await new DatasetTrialExecutor(mismatchRunner).ExecuteAsync(
            "s-m", "algo-mismatch", "node", new Dictionary<string, double> { ["t"] = 0.5 }, items, default);
        Assert.False(mismatchTrial.Measurement!.UnitConsistent);
        Assert.Null(mismatchTrial.MeasurementStdDevPx);
        var plan = new OptimizationPlan("p-m", "node", OptimizationObjective.MaximizeStability,
            [new ParameterRange("t", 0.1, 0.9, 0.1, 0.5)],
            [new OptimizationCandidate("algo-mismatch", new Dictionary<string, double> { ["t"] = 0.5 })],
            1, "Grid", "test");
        var ranking = ParameterRanker.Rank(plan, [mismatchTrial]);
        Assert.Equal(EvaluationEvidenceStatus.Invalid, ranking.Ranking.Single().EvidenceStatus);
        Assert.Null(ranking.RecommendedCandidateId);
    }

    [Fact]
    public void RoiOptimizationService_FindsOptimalRoiAvoidingGlareAndDistractors_AndRejectsOutOfBounds()
    {
        var samples = new[]
        {
            new RoiDatasetSample(
                SampleId: "s-1",
                TargetRegion: new RoiBox(100, 100, 120, 80),
                GlareZones: [new RoiBox(230, 100, 40, 80)],
                DistractorEdgeZones: [new RoiBox(60, 100, 30, 80)],
                EdgeContrast: 0.9,
                DominantEdgeAngleDeg: 90,
                ShiftX: 4,
                ShiftY: 3,
                IsCircularTarget: false),
            new RoiDatasetSample(
                SampleId: "s-2",
                TargetRegion: new RoiBox(104, 102, 120, 80),
                GlareZones: [new RoiBox(232, 100, 40, 80)],
                DistractorEdgeZones: [new RoiBox(60, 100, 30, 80)],
                EdgeContrast: 0.88,
                DominantEdgeAngleDeg: 90,
                ShiftX: -3,
                ShiftY: -2,
                IsCircularTarget: false)
        };

        var result = RoiOptimizationService.Optimize(new RoiOptimizationRequest(
            ImageWidth: 640,
            ImageHeight: 480,
            Samples: samples,
            ExplicitCandidates:
            [
                // 越界候选必须被拒绝
                new RoiBox(-10, 90, 200, 120),
                // 包含反光与干扰边缘的过宽候选应落选或得分低
                new RoiBox(50, 90, 240, 120)
            ]));

        Assert.NotNull(result.Recommended);
        var best = result.Recommended!;
        Assert.False(best.OutOfBounds);
        Assert.True(best.EligibleForRecommendation);
        Assert.True(best.TargetCoverage >= 0.85);
        Assert.True(best.BackgroundInterference <= 0.25);
        Assert.Equal(CaliperDirection.Horizontal, best.RecommendedCaliperDirection);
        Assert.True(best.RecommendedSearchWidthPx >= 24);
        Assert.True(best.RecommendedTemplateRegion.Width > 0 && best.RecommendedTemplateRegion.Height > 0);
        Assert.NotEmpty(result.ParetoFrontCandidateIds);

        // 验证越界候选被显式标记 OutOfBounds=true 且 EligibleForRecommendation=false
        var oob = result.Candidates.Single(c => c.Roi.X < 0);
        Assert.True(oob.OutOfBounds);
        Assert.False(oob.EligibleForRecommendation);

        // 验证可桥接到现有优化框架 OptimizationTrial
        var trial = best.ToOptimizationTrial(samples.Length);
        Assert.Equal(samples.Length, trial.ValidationSampleCount);
    }

    private sealed class FixedMeasurementRunner(
        Func<OptimizationDatasetItem, (double Value, double Nominal, string Unit, string Frame)> measure) : IOptimizationSampleRunner
    {
        public Task<OptimizationSampleOutcome> RunAsync(OptimizationSampleRunRequest request, CancellationToken ct)
        {
            var (val, nom, unit, frame) = measure(request.Item);
            return Task.FromResult(new OptimizationSampleOutcome(
                request.Item.ItemId, request.Item.ExpectedDisposition, "OK", true, 5.0,
                MeasurementValue: val, MeasurementNominal: nom, MeasurementUnit: unit, CoordinateFrame: frame));
        }
    }

    private sealed class MultiDefectOutcomeRunner(IReadOnlyDictionary<string, string[]> detectedByItem) : IOptimizationSampleRunner
    {
        public Task<OptimizationSampleOutcome> RunAsync(OptimizationSampleRunRequest request, CancellationToken ct)
        {
            var detected = detectedByItem.GetValueOrDefault(request.Item.ItemId) ?? [];
            return Task.FromResult(new OptimizationSampleOutcome(
                request.Item.ItemId,
                request.Item.ExpectedDisposition,
                request.Item.ExpectedDisposition,
                true,
                5.0,
                DetectedDefectTypes: detected));
        }
    }

    private sealed class TrackingRunner(
        IOptimizationSampleRunner inner,
        Dictionary<string, HashSet<string>> evaluatedByItem) : IOptimizationSampleRunner
    {
        public Task<OptimizationSampleOutcome> RunAsync(OptimizationSampleRunRequest request, CancellationToken ct)
        {
            if (!evaluatedByItem.TryGetValue(request.Item.ItemId, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                evaluatedByItem[request.Item.ItemId] = set;
            }
            set.Add(request.CandidateId);
            return inner.RunAsync(request, ct);
        }
    }

    private static double ParseNumber(string text)
        => double.Parse(new string(text.Where(c => char.IsDigit(c) || c is '.' or '-').ToArray()), System.Globalization.CultureInfo.InvariantCulture);

    private static IReadOnlyList<OptimizationDatasetItem> Items()
    {
        var items = new List<OptimizationDatasetItem>();
        var ng = new[] { 0.35, 0.40, 0.45, 0.50, 0.55, 0.60, 0.65, 0.70, 0.75, 0.80 };
        for (var index = 0; index < ng.Length; index++)
        {
            var type = index % 2 == 0 ? "scratch" : "pit";
            items.Add(new OptimizationDatasetItem($"ng-{index}", "NG", [type], $"intensity={ng[index].ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}"));
        }
        var ok = new[] { 0.03, 0.055, 0.08, 0.105, 0.13, 0.155, 0.18, 0.205, 0.23, 0.255 };
        for (var index = 0; index < ok.Length; index++)
            items.Add(new OptimizationDatasetItem($"ok-{index}", "OK", null, $"intensity={ok[index].ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}"));
        return items;
    }

    /// <summary>
    /// 确定性合成回放：阈值越低越能发现弱缺陷，但测量抖动（标准差）越大；用于验证隔离→评估→约束→Pareto→复核全链路。
    /// </summary>
    private sealed class SyntheticSampleRunner(bool forceConstantMeasurement = false) : IOptimizationSampleRunner
    {
        public Task<OptimizationSampleOutcome> RunAsync(OptimizationSampleRunRequest request, CancellationToken ct)
        {
            var threshold = request.Parameters.TryGetValue("threshold", out var value) ? value : 0.5;
            var intensity = ParseIntensity(request.Item.Note);
            var index = int.TryParse(request.Item.ItemId.Split('-').LastOrDefault(), out var parsed) ? parsed : 0;
            var isNg = intensity >= threshold;
            var actual = isNg ? "NG" : "OK";
            var duration = 8.0 + threshold * 5.0 + (index % 3) * 0.5;
            var noise = forceConstantMeasurement ? 0 : ((index % 3) - 1) * (0.02 + 0.08 * threshold);
            // 测量重复性对象是同一标准件的测量值（围绕 10 的抖动），与缺陷强度无关。
            var measurement = 10.0 + noise;
            const double nominal = 10.0;
            var detected = isNg ? request.Item.DefectTypes ?? ["scratch"] : Array.Empty<string>();
            return Task.FromResult(new OptimizationSampleOutcome(
                request.Item.ItemId,
                request.Item.ExpectedDisposition,
                actual,
                true,
                duration,
                measurement,
                nominal,
                detected,
                null));
        }

        private static double ParseIntensity(string? note)
        {
            if (string.IsNullOrWhiteSpace(note)) return 0;
            var part = note.Split('=', 2).Last();
            return double.TryParse(part, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0;
        }
    }
}
