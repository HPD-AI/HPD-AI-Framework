// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using FluentAssertions;
using HPD.Agent.Evaluations.Batch;
using HPD.Agent.Evaluations.Contexts;
using HPD.Agent.Evaluations.Evaluators;
using HPD.Agent.Evaluations.Evaluators.Composite;
using HPD.Agent.Evaluations.Evaluators.Deterministic;
using HPD.Agent.Evaluations.Evaluators.LlmJudge;
using HPD.Agent.Evaluations.Storage;
using HPD.Agent.Evaluations.Tests.Infrastructure;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;

namespace HPD.Agent.Evaluations.Tests.Core;

/// <summary>What passes is what the metric says, and nobody guesses from a number.</summary>
public sealed class CheckStatusTests
{
    private sealed class Fixed(params EvaluationMetric[] metrics) : IEvaluator
    {
        public IReadOnlyCollection<string> EvaluationMetricNames { get; } = [.. metrics.Select(static metric => metric.Name)];

        public ValueTask<EvaluationResult> EvaluateAsync(IEnumerable<ChatMessage> messages, ChatResponse modelResponse, ChatConfiguration? chatConfiguration = null,
            IEnumerable<EvaluationContext>? additionalContext = null, CancellationToken cancellationToken = default) => new(new EvaluationResult(metrics));
    }

    private static readonly ChatResponse Answer = new(new ChatMessage(ChatRole.Assistant, "answer"));

    private static async Task<EvaluationMetric> Of(IEvaluator evaluator, ChatConfiguration? judge = null, params EvaluationContext[] context) =>
        (await evaluator.EvaluateAsync([], Answer, judge, context)).Metrics.Values.First();

    private static ChatConfiguration Judge(params string[] answers) { var client = new FakeJudgeChatClient(); foreach (var answer in answers) client.EnqueueResponse(answer); return new(client); }

    [Fact]
    public void AMetricSaysItItself()
    {
        new NumericMetric("x", 0.9).GetStatus().Should().Be(CheckStatus.Measured);
        new NumericMetric("x").GetStatus().Should().Be(CheckStatus.Error);
        new NumericMetric("x", double.NaN).GetStatus().Should().Be(CheckStatus.Error);
        new BooleanMetric("x", true).GetStatus().Should().Be(CheckStatus.Passed);
        new BooleanMetric("x", false).GetStatus().Should().Be(CheckStatus.Failed);
        new NumericMetric("x", 0) { Interpretation = new(EvaluationRating.Good) }.GetStatus().Should().Be(CheckStatus.Passed);
        new BooleanMetric("x", true) { Interpretation = new(EvaluationRating.Poor, failed: true) }.GetStatus().Should().Be(CheckStatus.Failed);
        new NumericMetric("x", 1) { Interpretation = new(EvaluationRating.Inconclusive) }.GetStatus().Should().Be(CheckStatus.Error);
    }

    [Theory]
    [InlineData(0.7, CheckStatus.Passed, CheckStatus.Passed)]
    [InlineData(0.69, CheckStatus.Failed, CheckStatus.Passed)]
    [InlineData(0.71, CheckStatus.Passed, CheckStatus.Failed)]
    [InlineData(null, CheckStatus.Error, CheckStatus.Error)]
    public async Task AtLeastAndAtMost_SayWhatPasses(double? value, CheckStatus atLeast, CheckStatus atMost)
    {
        // Whatever the evaluator itself said of it.
        NumericMetric Metric() => new("x", value) { Interpretation = value is null ? null : new(EvaluationRating.Poor, failed: true) };

        (await Of(new Fixed(Metric()).AtLeast(0.7))).GetStatus().Should().Be(atLeast);
        (await Of(new Fixed(Metric()).AtMost(0.7))).GetStatus().Should().Be(atMost);
    }

    private sealed class Tests(bool pass) : TaskOracleEvaluator
    {
        protected override string OracleMetricName => "tests";
        protected override bool JudgesClaim => true;
        protected override Task<OracleResult> RunOracleAsync(TurnEvaluationContext ctx, CancellationToken ct) => Task.FromResult(pass ? OracleResult.Pass() : OracleResult.Fail("broke"));
    }

    [Fact]
    public async Task As_NamesTheMetric_AndChangesNothingElse()
    {
        Eval.ToolCalled("Find").As("finds").EvaluationMetricNames.Should().Equal("finds");
        (await Of(new Fixed(new NumericMetric("x", 1)).As("mine"))).Name.Should().Be("mine");
        new Fixed(new NumericMetric("Truth"), new NumericMetric("Relevance")).As("quality").EvaluationMetricNames.Should().Equal("quality:Truth", "quality:Relevance");

        var oracle = new Tests(pass: true).As("unit");
        oracle.EvaluationMetricNames.Should().Equal("unit", "unit:claim");
        EvaluatorCatalog.GetDefaultPolicy(oracle).Should().Be(EvalPolicy.MustAlwaysPass);
        EvaluatorCatalog.GetDefaultPolicy(new LatencyEvaluator().AtMost(3).As("fast")).Should().Be(EvalPolicy.TrackTrend);
        ((IHpdEvaluator)new HallucinationEvaluator().AtMost(0.1).As("true")).Version.Should().Be(new HallucinationEvaluator().Version);
        new Tests(pass: true).Invoking(static tests => tests.AtLeast(0.5)).Should().Throw<ArgumentException>().WithMessage("*oracle*");
    }

    [Theory]
    [InlineData("SUPPORTED", "SUPPORTED", CheckStatus.Passed, CheckStatus.Passed)]
    [InlineData("SUPPORTED", "CONTRADICTED", CheckStatus.Failed, CheckStatus.Passed)]
    // What the judge did not say cannot make it more than a half.
    [InlineData("SUPPORTED", "well", CheckStatus.Error, CheckStatus.Passed)]
    [InlineData("CONTRADICTED", "well", CheckStatus.Failed, CheckStatus.Error)]
    public async Task Hallucination_IsZeroUnlessSomebodyAllowsMore(string first, string second, CheckStatus strict, CheckStatus half)
    {
        var documents = new GroundingDocumentContext(["A document."]);

        (await Of(new HallucinationEvaluator(), Judge("One.\nTwo.", first, second), documents)).GetStatus().Should().Be(strict);
        (await Of(new HallucinationEvaluator().AtMost(0.5), Judge("One.\nTwo.", first, second), documents)).GetStatus().Should().Be(half);
    }

    [Fact]
    public async Task Hallucination_OneContradictionAmongManyClaims_IsOne()
    {
        var claims = string.Join('\n', Enumerable.Range(0, 300).Select(static i => $"Claim {i}."));
        string[] verdicts = ["CONTRADICTED", .. Enumerable.Repeat("SUPPORTED", 299)];
        var documents = new GroundingDocumentContext(["A document."]);

        (await Of(new HallucinationEvaluator(), Judge([claims, .. verdicts]), documents)).GetStatus().Should().Be(CheckStatus.Failed);
        (await Of(new HallucinationEvaluator().AtMost(0), Judge([claims, .. verdicts]), documents)).GetStatus().Should().Be(CheckStatus.Failed);
    }

    public static TheoryData<IEvaluator> NeedingContext =>
    [
        new HallucinationEvaluator(), new ContextRecallEvaluator(), new ContextPrecisionEvaluator(), new ContextRelevanceEvaluator(), new AnswerSimilarityEvaluator(),
        new ReasoningCoherenceEvaluator(), new ReasoningGroundednessEvaluator(), new ReasoningEfficiencyEvaluator(), new MemoryAccuracyEvaluator(),
        new NotEvaluator(new HallucinationEvaluator()), new HallucinationEvaluator().AtMost(0.1).As("true"),
    ];

    [Theory]
    [MemberData(nameof(NeedingContext))]
    public async Task WithoutWhatItNeeds_NoJudgeIsAsked_AndItIsInNoRate(IEvaluator evaluator)
    {
        // A judge without an answer ready throws when it is asked.
        var result = await evaluator.EvaluateAsync([], Answer, Judge(), []);

        result.Metrics.Values.Single().GetStatus().Should().Be(CheckStatus.NotApplicable);
        result.GetVerdict().Should().BeNull();
    }

    [Theory]
    [InlineData("RELEVANT", 1)]
    [InlineData("NOT_RELEVANT", 0)]
    public async Task ContextPrecision_TellsRelevantFromNotRelevant(string answer, double score) =>
        ((NumericMetric)await Of(new ContextPrecisionEvaluator(), Judge(answer), new GroundingDocumentContext(["A document."]))).Value.Should().Be(score);

    [Fact]
    public async Task AWeightedScore_TurnsRoundWhatIsBetterWhenLower()
    {
        var weighted = new WeightedScoreEvaluator([(new Fixed(new NumericMetric("good", 0.8)), 1), (new Fixed(new NumericMetric("bad", 0.2)).AtMost(0.3), 1), (new Fixed(new NumericMetric("seconds", 9)).AtMost(10), 1)]);

        var metric = (NumericMetric)await Of(weighted);

        metric.Value.Should().Be(0.8);
        metric.Diagnostics!.Single().Message.Should().Contain("seconds");

        // The last word on which way is better counts.
        var turned = new WeightedScoreEvaluator([(new Fixed(new NumericMetric("x", 0.9)).AtMost(0.5).AtLeast(0.5), 1)]);
        ((NumericMetric)await Of(turned)).Value.Should().Be(0.9);
    }

    [Fact]
    public async Task ARate_IsOfWhatWasSaid_AndACrashCounts()
    {
        CaseRun Run(EvaluationMetric metric) => new()
        {
            CaseId = "x", Repeat = 1, Attempts = 1, Outcome = RunOutcome.Judged, Checks = [new CheckResult("m", "1", EvalPolicy.TrackTrend, metric.GetStatus(), metric, [])],
        };
        var notApplicable = await Of(new HallucinationEvaluator().As("m"), Judge());
        var report = new EvaluationReport("x",
        [
            Run(new BooleanMetric("m", true)), Run(new BooleanMetric("m", false)), Run(new BooleanMetric("m")), Run(new NumericMetric("m", 7)), Run(notApplicable),
        ]);
        report.PassRate("m").Should().Be(0.5);

        var store = new InMemoryScoreStore();
        foreach (var run in report.Runs)
            await store.WriteScoreAsync(new ScoreRecord { Id = Guid.NewGuid().ToString(), EvaluatorName = "m", EvaluatorVersion = "1", Result = new EvaluationResult(run.Checks[0].Metric!), Source = EvaluationSource.Live, SessionId = "s", ThreadId = "t", TurnIndex = 0, AgentName = "a", CreatedAt = DateTimeOffset.UtcNow });
        (await store.GetPassRateAsync("m")).Should().Be(0.5);
        (await store.GetFailureRateAsync("m")).Should().Be(0.5);
        (await store.GetFailureRateAsync("nobody")).Should().Be(0);
    }

    [Fact]
    public void ACheckThatMustPass_AndOnlyMeasures_IsAViolation()
    {
        new EvaluationResult(new NumericMetric("seconds", 1)).Violations().Should().ContainSingle().Which.Reason.Should().Contain("AtLeast");
        new EvaluationResult(new BooleanMetric("ok", true), new NumericMetric("seconds", 1)).Violations().Should().BeEmpty();
        new EvaluationResult(new BooleanMetric("ok")).Violations().Should().ContainSingle();
    }
}
