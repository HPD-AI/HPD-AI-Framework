// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Net;
using FluentAssertions;
using HPD.Agent.Evaluations.Batch;
using HPD.Agent.Evaluations.Contexts;
using HPD.Agent.Evaluations.Evaluators;
using HPD.Agent.Evaluations.Evaluators.Composite;
using HPD.Agent.Evaluations.Evaluators.LlmJudge;
using HPD.Agent.Evaluations.Integration;
using HPD.Agent.Evaluations.Tests.Infrastructure;
using HPD.Agent.Evaluations.Tests.Integration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;

namespace HPD.Agent.Evaluations.Tests.Evaluators;

/// <summary>How a judge is called, and what it is told, wherever it is used.</summary>
public sealed class JudgeCallTests
{
    private sealed class Judge(Func<int, CancellationToken, Task<string>> answer) : IChatClient
    {
        public List<string> Prompts { get; } = [];

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Prompts.Add(string.Join("\n", messages.Select(static message => message.Text)));
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, await answer(Prompts.Count, cancellationToken)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private const string Good = "<S0>x</S0><S1>fine</S1><S2>0.9</S2>";

    private static ModelRetryConfig Retry(int times) => new() { MaxRetries = times, RetryDelay = TimeSpan.Zero, MaxRetryDelay = TimeSpan.Zero };

    private static FakeSessionStore TwoTurns()
    {
        var store = new FakeSessionStore();
        store.AddThread("s", new ThreadBuilder("s", "t")
            .AddUserMessage("My name is Ada.").AddAssistantMessage("Hello Ada.")
            .AddUserMessage("Who am I?").AddAssistantMessage("You are Ada.").Build());
        return store;
    }

    private static Task<EvaluationReport> Rescore(Judge judge, EvaluationJudgeRunConfig? config = null) => RetroactiveScorer.ScoreThreadAsync(
        TwoTurns(), "s", "t", [new ConversationCoherenceEvaluator()], new ChatConfiguration(judge), config ?? new() { Retry = Retry(0) });

    [Fact]
    public async Task Rescoring_TellsAConversationJudgeWhatWasSaidBefore_AndSkipsTheFirstTurn()
    {
        var judge = new Judge((_, _) => Task.FromResult(Good));

        var report = await Rescore(judge);

        judge.Prompts.Should().ContainSingle().Which.Should().Contain("Hello Ada.").And.Contain("You are Ada.");
        report.Runs.Should().HaveCount(2);
        report.PassRate("conversation-coherence").Should().Be(1);
    }

    public static TheoryData<IEvaluator> ConversationEvaluators =>
    [
        new ConversationCoherenceEvaluator(), new GoalProgressionEvaluator(), new RepetitionDetectionEvaluator(), new MemoryAccuracyEvaluator(),
    ];

    [Theory]
    [MemberData(nameof(ConversationEvaluators))]
    public async Task WithoutEarlierTurns_AConversationJudgeIsNotAsked_AndGivesNoScore(IEvaluator evaluator)
    {
        var judge = new Judge((_, _) => Task.FromResult(Good));

        var result = await evaluator.EvaluateAsync([], new ChatResponse(new ChatMessage(ChatRole.Assistant, "Hi.")), new ChatConfiguration(judge));

        judge.Prompts.Should().BeEmpty();
        var metric = result.Metrics.Values.Should().ContainSingle().Which.Should().BeOfType<NumericMetric>().Subject;
        metric.Value.Should().BeNull();
        metric.Interpretation!.Rating.Should().Be(EvaluationRating.Inconclusive);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, 2)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 2)]
    [InlineData(HttpStatusCode.InternalServerError, 2)]
    [InlineData(null, 2)]
    [InlineData(HttpStatusCode.Unauthorized, 1)]
    [InlineData(HttpStatusCode.BadRequest, 1)]
    public async Task AJudgeThatCouldNotAnswer_IsAskedAgain_ButNotWhenThatWouldNotHelp(HttpStatusCode? status, int calls)
    {
        var judge = new Judge((call, _) => call == 1 ? throw new HttpRequestException("no", null, status) : Task.FromResult(Good));

        var report = await Rescore(judge, new() { Retry = Retry(2) });

        judge.Prompts.Should().HaveCount(calls);
        report.PassRate("conversation-coherence").Should().Be(calls == 2 ? 1 : 0);
    }

    [Fact]
    public async Task AJudgeThatIsAlwaysOverloaded_IsGivenUp()
    {
        var judge = new Judge((_, _) => throw new HttpRequestException("no", null, HttpStatusCode.TooManyRequests));

        await Rescore(judge, new() { Retry = Retry(2) });

        judge.Prompts.Should().HaveCount(3);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AJudgeThatHangs_EndsAfterItsTime_AndIsNotAskedAgain(bool listens)
    {
        var judge = new Judge(async (_, token) => { await Task.Delay(Timeout.Infinite, listens ? token : CancellationToken.None); return Good; });

        var report = await Rescore(judge, new() { Timeout = TimeSpan.FromMilliseconds(503), Retry = Retry(2) }).WaitAsync(TimeSpan.FromSeconds(20));

        judge.Prompts.Should().ContainSingle();
        report.Runs[1].Checks.Single(check => check.CheckId == "conversation-coherence").Metric!.Diagnostics!.Single().Message.Should().Contain("did not answer within 0.503 seconds");
    }

    [Fact]
    public async Task ACancelledCall_IsACancellation()
    {
        using var stop = new CancellationTokenSource(50);
        var client = new TracingEvalChatClient(new Judge(async (_, token) => { await Task.Delay(Timeout.Infinite, token); return Good; }));

        await client.Invoking(c => c.GetResponseAsync([new(ChatRole.User, "x")], null, stop.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class Fixed(EvaluationMetric metric) : IEvaluator
    {
        public IReadOnlyCollection<string> EvaluationMetricNames => [metric.Name];

        public ValueTask<EvaluationResult> EvaluateAsync(IEnumerable<ChatMessage> messages, ChatResponse modelResponse, ChatConfiguration? chatConfiguration = null,
            IEnumerable<EvaluationContext>? additionalContext = null, CancellationToken cancellationToken = default) => new(new EvaluationResult(metric));
    }

    [Theory]
    [InlineData(0.3, true)]
    [InlineData(0.5, false)]
    [InlineData(null, null)]
    public async Task Not_PassesWhereTheOtherDoesNot_AndHasNoAnswerWithoutOne(double? score, bool? passes)
    {
        var result = await new NotEvaluator(new Fixed(new NumericMetric("Score", score)).AtLeast(0.5))
            .EvaluateAsync([], new ChatResponse(new ChatMessage(ChatRole.Assistant, "x")));

        result.Metrics.Values.Single().Should().BeOfType<BooleanMetric>().Which.Value.Should().Be(passes);
    }
}
