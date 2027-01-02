// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using FluentAssertions;
using HPD.Agent.Evaluations.Batch;
using HPD.Agent.Evaluations.Contexts;
using HPD.Agent.Evaluations.Evaluators.LlmJudge;
using HPD.Agent.Evaluations.Tests.Infrastructure;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;

namespace HPD.Agent.Evaluations.Tests.Evaluators;

public sealed class HallucinationEvaluatorTests
{
    [Theory]
    [InlineData("SUPPORTED", "SUPPORTED", 0, true)]
    [InlineData("SUPPORTED", "UNSUPPORTED", 0, true)]
    [InlineData("SUPPORTED", "CONTRADICTED", 0.5, false)]
    [InlineData("CONTRADICTED", "CONTRADICTED", 1, false)]
    public async Task PassesOnlyWhenNoClaimIsContradicted(string first, string second, double score, bool passes)
    {
        var result = await EvaluateAsync(["The sky is blue."], "The sky is blue.\nGrass is green.", first, second);

        ((NumericMetric)result.Metrics[HallucinationEvaluator.MetricName]).Value.Should().Be(score);
        PassRate(result).Should().Be(passes ? 1 : 0);
    }

    [Fact]
    public async Task AnAnswerWithoutClaims_Passes() =>
        PassRate(await EvaluateAsync(["The sky is blue."], "")).Should().Be(1);

    [Theory]
    [InlineData("The sky is blue.")]
    [InlineData("")]
    public async Task WithoutAContext_DoesNotPass(string claims)
    {
        var result = await EvaluateAsync([], claims);

        PassRate(result).Should().Be(0);
        result.Metrics[HallucinationEvaluator.MetricName].Interpretation!.Rating.Should().Be(EvaluationRating.Inconclusive);
    }

    [Theory]
    [InlineData("I cannot tell.", false)]
    [InlineData("", false)]
    [InlineData("CONTRADICTED.", false)]
    [InlineData("**Unsupported**", true)]
    public async Task AnAnswerOfTheJudgeThatIsNoVerdict_DoesNotPass(string verdict, bool passes)
    {
        var result = await EvaluateAsync(["The sky is blue."], "Grass is green.", verdict);

        PassRate(result).Should().Be(passes ? 1 : 0);
    }

    private static async Task<EvaluationResult> EvaluateAsync(string[] context, params string[] judgeAnswers)
    {
        var judge = new FakeJudgeChatClient();
        foreach (var answer in judgeAnswers) judge.EnqueueResponse(answer);
        return await new HallucinationEvaluator().EvaluateAsync(
            [new ChatMessage(ChatRole.User, "What do you see?")],
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "The sky is blue. Grass is green.")),
            new ChatConfiguration(judge),
            [new GroundingDocumentContext(context)]);
    }

    private static double PassRate(EvaluationResult result) =>
        new EvaluationReport("hallucination", [new CaseRun
        {
            CaseId = "x", Repeat = 1, Attempts = 1, Outcome = RunOutcome.Judged,
            Checks = [.. result.Metrics.Select(static pair => new CheckResult(pair.Key, "1", EvalPolicy.TrackTrend, pair.Value.GetStatus(), pair.Value, []))],
        }])
            .PassRate(HallucinationEvaluator.MetricName);
}
