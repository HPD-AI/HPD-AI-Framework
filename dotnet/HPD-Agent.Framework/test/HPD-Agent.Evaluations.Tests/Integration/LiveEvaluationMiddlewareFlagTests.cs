using HPD.Agent.Serialization;
// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using FluentAssertions;
using System.Reflection;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;
using HPD.Agent;
using HPD.Agent.Evaluations.Integration;
using HPD.Agent.Evaluations.Evaluators;
using HPD.Agent.Evaluations.Evaluators.Deterministic;
using HPD.Agent.Evaluations.Evaluators.LlmJudge;
using HPD.Agent.Evaluations.Storage;
using HPD.Agent.Evaluations.Tests.Infrastructure;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;

namespace HPD.Agent.Evaluations.Tests.Integration;

/// <summary>
/// Tests for LiveEvaluationMiddleware flags and direct API.
///
/// Key behaviors tested:
/// 1. DisableEvaluators = true → evaluator NOT called (agent run, flag fires before context building).
/// 2. IsInternalEvalJudgeCall = true → evaluator NOT called.
/// 3. LiveEvaluationMiddleware.Store property is readable/writable.
/// 4. LiveEvaluationMiddleware.AddEvaluator stores registrations with correct metadata.
///
/// Note: The happy-path "evaluator IS called" flow is implicitly covered by the
/// RetroactiveScorerTests which call evaluators through the full scoring pipeline.
/// The fire-and-forget path (AfterMessageTurnAsync → Task.Run) requires a fully
/// wired production agent with session/thread/context building — not tested here.
/// </summary>
public sealed class LiveEvaluationMiddlewareFlagTests
{
    private static async Task RunAgentAsync(AgentRuntime agent, string input, AgentRunConfig? runConfig = null)
    {
        await agent.RunAsync(input, runConfig: runConfig ?? new AgentRunConfig());
    }

    private static AgentConfig MakeConfig(string name = "FlagTestAgent") => new()
    {
        Name = name,
        SystemInstructions = "You are a test agent.",
        MaxAgenticIterations = 3,
        Clients = new ClientsSettings { Chat = new ChatClientSettings { Provider = TestProviderSelections.Anonymous(), ModelName = "test-model" } },
        AgenticLoop = new AgenticLoopConfig { MaxTurnDuration = TimeSpan.FromSeconds(10) },
    };

    // ── Flag: DisableEvaluators ───────────────────────────────────────────────

    [Fact]
    public async Task DisableEvaluators_EvaluatorNotCalled()
    {
        var client = new StubChatClient();
        client.EnqueueText("Done.");
        var evaluator = new StubDeterministicEvaluator("FlagTest");

        var builder = new AgentRuntimeBuilder().WithProviderRegistry(new StubProviderRegistry(client)).AddAgent("agent", MakeConfig().WithChatClient(client))
            .WithEventComposition(AgentEventComposition.Create([CoreAgentEventModule.Fragment, HPD_Agent_EvaluationsGeneratedAgentEventModule.Fragment]));
        builder.AddEvaluator(evaluator);
        var agent = await builder.BuildAsync(CancellationToken.None);

        await RunAgentAsync(agent, "Hello", new AgentRunConfig
        {
            Evaluations = new EvaluationRunConfig { Enabled = false }
        });

        await Task.Delay(100);
        evaluator.Calls.Should().Be(0, "DisableEvaluators=true must skip all evaluators");
    }

    // ── Flag: IsInternalEvalJudgeCall ─────────────────────────────────────────

    [Fact]
    public async Task IsInternalEvalJudgeCall_EvaluatorNotCalled()
    {
        var client = new StubChatClient();
        client.EnqueueText("Done.");
        var evaluator = new StubDeterministicEvaluator("FlagTest");

        var builder = new AgentRuntimeBuilder().WithProviderRegistry(new StubProviderRegistry(client)).AddAgent("agent", MakeConfig().WithChatClient(client))
            .WithEventComposition(AgentEventComposition.Create([CoreAgentEventModule.Fragment, HPD_Agent_EvaluationsGeneratedAgentEventModule.Fragment]));
        builder.AddEvaluator(evaluator);
        var agent = await builder.BuildAsync(CancellationToken.None);

        var judgeRun = new AgentRunConfig();
        judgeRun.SuppressEvaluation(EvaluationSuppressionReason.JudgeCall);
        await RunAgentAsync(agent, "Hello", judgeRun);

        await Task.Delay(100);
        evaluator.Calls.Should().Be(0, "IsInternalEvalJudgeCall=true must skip all evaluators");
    }

    [Fact]
    public async Task AdditionalEvaluators_RunForSingleAgentRun()
    {
        var client = new StubChatClient();
        client.EnqueueText("Done.");
        var registered = new StubDeterministicEvaluator("Registered");
        var additional = new StubDeterministicEvaluator("Additional");

        var builder = new AgentRuntimeBuilder().WithProviderRegistry(new StubProviderRegistry(client)).AddAgent("agent", MakeConfig().WithChatClient(client))
            .WithEventComposition(AgentEventComposition.Create([CoreAgentEventModule.Fragment, HPD_Agent_EvaluationsGeneratedAgentEventModule.Fragment]));
        builder.AddEvaluator(registered, samplingRate: 0.0);
        var agent = await builder.BuildAsync(CancellationToken.None);

        var runConfig = new AgentRunConfig
        {
            Evaluations = new EvaluationRunConfig { AdditionalEvaluators = [additional] }
        };

        await RunAgentAsync(agent, "Hello", runConfig);

        await Task.Delay(200);
        registered.Calls.Should().Be(0);
        additional.Calls.Should().Be(1);
    }

    [Fact]
    public async Task AdditionalEvaluators_RunAlongsideRegisteredEvaluators()
    {
        var client = new StubChatClient();
        client.EnqueueText("Done.");
        var registered = new StubDeterministicEvaluator("Registered");
        var additional = new StubDeterministicEvaluator("Additional");

        var builder = new AgentRuntimeBuilder().WithProviderRegistry(new StubProviderRegistry(client)).AddAgent("agent", MakeConfig().WithChatClient(client))
            .WithEventComposition(AgentEventComposition.Create([CoreAgentEventModule.Fragment, HPD_Agent_EvaluationsGeneratedAgentEventModule.Fragment]));
        builder.AddEvaluator(registered, samplingRate: 1.0);
        var agent = await builder.BuildAsync(CancellationToken.None);

        var runConfig = new AgentRunConfig
        {
            Evaluations = new EvaluationRunConfig { AdditionalEvaluators = [additional] }
        };

        await RunAgentAsync(agent, "Hello", runConfig);

        await Task.Delay(200);
        registered.Calls.Should().Be(1);
        additional.Calls.Should().Be(1);
    }

    [Fact]
    public async Task EvaluatorSamplingOverride_ForcesRegisteredEvaluatorToRun()
    {
        var client = new StubChatClient();
        client.EnqueueText("Done.");
        var evaluator = new StubDeterministicEvaluator("SamplingOverride");

        var builder = new AgentRuntimeBuilder().WithProviderRegistry(new StubProviderRegistry(client)).AddAgent("agent", MakeConfig().WithChatClient(client))
            .WithEventComposition(AgentEventComposition.Create([CoreAgentEventModule.Fragment, HPD_Agent_EvaluationsGeneratedAgentEventModule.Fragment]));
        builder.AddEvaluator(evaluator, samplingRate: 0.0);
        var agent = await builder.BuildAsync(CancellationToken.None);

        var runConfig = new AgentRunConfig
        {
            Evaluations = new EvaluationRunConfig { SamplingRate = 1.0 }
        };

        await RunAgentAsync(agent, "Hello", runConfig);

        await Task.Delay(200);
        evaluator.Calls.Should().Be(1);
    }

    [Fact]
    public async Task EvaluatorSamplingOverride_ZeroSuppressesRegisteredEvaluator()
    {
        var client = new StubChatClient();
        client.EnqueueText("Done.");
        var evaluator = new StubDeterministicEvaluator("SamplingOverride");

        var builder = new AgentRuntimeBuilder().WithProviderRegistry(new StubProviderRegistry(client)).AddAgent("agent", MakeConfig().WithChatClient(client))
            .WithEventComposition(AgentEventComposition.Create([CoreAgentEventModule.Fragment, HPD_Agent_EvaluationsGeneratedAgentEventModule.Fragment]));
        builder.AddEvaluator(evaluator, samplingRate: 1.0);
        var agent = await builder.BuildAsync(CancellationToken.None);

        var runConfig = new AgentRunConfig
        {
            Evaluations = new EvaluationRunConfig { SamplingRate = 0.0 }
        };

        await RunAgentAsync(agent, "Hello", runConfig);

        await Task.Delay(200);
        evaluator.Calls.Should().Be(0);
    }

    [Fact]
    public async Task DisableEvaluators_SuppressesRegisteredAndAdditionalEvaluators()
    {
        var client = new StubChatClient();
        client.EnqueueText("Done.");
        var registered = new StubDeterministicEvaluator("Registered");
        var additional = new StubDeterministicEvaluator("Additional");

        var builder = new AgentRuntimeBuilder().WithProviderRegistry(new StubProviderRegistry(client)).AddAgent("agent", MakeConfig().WithChatClient(client))
            .WithEventComposition(AgentEventComposition.Create([CoreAgentEventModule.Fragment, HPD_Agent_EvaluationsGeneratedAgentEventModule.Fragment]));
        builder.AddEvaluator(registered, samplingRate: 1.0);
        var agent = await builder.BuildAsync(CancellationToken.None);

        var runConfig = new AgentRunConfig
        {
            Evaluations = new EvaluationRunConfig
            {
                Enabled = false,
                AdditionalEvaluators = [additional]
            }
        };

        await RunAgentAsync(agent, "Hello", runConfig);

        await Task.Delay(200);
        registered.Calls.Should().Be(0);
        additional.Calls.Should().Be(0);
    }

    [Fact]
    public async Task EvalJudgeConfigOverride_OverridesGlobalJudgeForRun()
    {
        var client = new StubChatClient();
        client.EnqueueText("Done.");
        var globalJudge = new FakeJudgeChatClient();
        var runJudge = new FakeJudgeChatClient();
        runJudge.EnqueueResponse("<S0>ok</S0><S1>run override</S1><S2>true</S2>");

        var builder = new AgentRuntimeBuilder().WithProviderRegistry(new StubProviderRegistry(client)).AddAgent("agent", MakeConfig().WithChatClient(client))
            .WithEventComposition(AgentEventComposition.Create([CoreAgentEventModule.Fragment, HPD_Agent_EvaluationsGeneratedAgentEventModule.Fragment]));
        builder
            .AddEvaluator(
                new AspectCriticEvaluator("passes"),
                policy: EvalPolicy.TrackTrend,
                judgeConfig: new EvaluationJudgeRunConfig { Chat = new ChatClientSettings { Override = ClientOverride<IChatClient>.Borrow(globalJudge) } });
        var agent = await builder.BuildAsync(CancellationToken.None);

        var runConfig = new AgentRunConfig
        {
            Evaluations = new EvaluationRunConfig
            {
                Judge = new EvaluationJudgeRunConfig { Chat = new ChatClientSettings { Override = ClientOverride<IChatClient>.Borrow(runJudge) } }
            }
        };

        await RunAgentAsync(agent, "Hello", runConfig);

        await Task.Delay(200);
        runJudge.CallCount.Should().Be(1);
        globalJudge.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task RunJudgeConfig_WinsOverPerEvaluatorJudgeConfig()
    {
        var client = new StubChatClient();
        client.EnqueueText("Done.");
        var perEvaluatorJudge = new FakeJudgeChatClient();
        var runJudge = new FakeJudgeChatClient();
        var globalJudge = new FakeJudgeChatClient();
        perEvaluatorJudge.EnqueueResponse("<S0>ok</S0><S1>per evaluator</S1><S2>true</S2>");

        var builder = new AgentRuntimeBuilder().WithProviderRegistry(new StubProviderRegistry(client)).AddAgent("agent", MakeConfig().WithChatClient(client))
            .WithEventComposition(AgentEventComposition.Create([CoreAgentEventModule.Fragment, HPD_Agent_EvaluationsGeneratedAgentEventModule.Fragment]));
        builder
            .AddEvaluator(
                new AspectCriticEvaluator("passes"),
                policy: EvalPolicy.TrackTrend,
                judgeConfig: new EvaluationJudgeRunConfig { Chat = new ChatClientSettings { Override = ClientOverride<IChatClient>.Borrow(perEvaluatorJudge) } });
        var agent = await builder.BuildAsync(CancellationToken.None);

        var runConfig = new AgentRunConfig
        {
            Evaluations = new EvaluationRunConfig
            {
                Judge = new EvaluationJudgeRunConfig { Chat = new ChatClientSettings { Override = ClientOverride<IChatClient>.Borrow(runJudge) } }
            }
        };

        await RunAgentAsync(agent, "Hello", runConfig);

        await Task.Delay(200);
        perEvaluatorJudge.CallCount.Should().Be(0);
        runJudge.CallCount.Should().Be(1);
        globalJudge.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task OnlineScoring_PersistsJudgeCallsOnTheCheck()
    {
        var client = new StubChatClient();
        client.EnqueueText("Done.");
        var store = new InMemoryEvaluationStore();
        var judge = new FakeJudgeChatClient();
        judge.EnqueueResponse("<S0>ok</S0><S1>online captured</S1><S2>true</S2>");

        var builder = new AgentRuntimeBuilder().WithProviderRegistry(new StubProviderRegistry(client)).AddAgent("agent", MakeConfig().WithChatClient(client))
            .WithEventComposition(AgentEventComposition.Create([CoreAgentEventModule.Fragment, HPD_Agent_EvaluationsGeneratedAgentEventModule.Fragment]));
        builder
            .UseEvaluationStore(store)
            .AddEvaluator(
                new AspectCriticEvaluator("passes"),
                policy: EvalPolicy.TrackTrend,
                judgeConfig: new EvaluationJudgeRunConfig { Chat = new ChatClientSettings { Override = ClientOverride<IChatClient>.Borrow(judge) } });
        var agent = await builder.BuildAsync(CancellationToken.None);

        await RunAgentAsync(agent, "Hello");

        var scores = await WaitForChecksAsync(store, "aspect-critic");
        var score = scores.Should().ContainSingle().Which;
        var call = score.Check.JudgeCalls.Should().ContainSingle().Which;
        call.EvaluatorName.Should().Be(nameof(AspectCriticEvaluator));
        (score.AgentId, score.Source, string.IsNullOrEmpty(score.MessageTurnId)).Should().Be(("agent", EvaluationSource.Live, false));
        call.Phase.Should().Be("judge");
        call.Succeeded.Should().BeTrue();
        call.Response!.Text.Should().Contain("<S2>true</S2>");
    }

    [Fact]
    public async Task OnlineScoring_StoreFailure_EmitsPersistenceFailureEvent()
    {
        var client = new StubChatClient();
        client.EnqueueText("Done.");
        var store = FailingStore.Create();
        var persistenceFailure = new TaskCompletionSource<EvalPersistenceFailedEvent>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var builder = new AgentRuntimeBuilder().WithProviderRegistry(new StubProviderRegistry(client)).AddAgent("agent", MakeConfig().WithChatClient(client))
            .WithEventComposition(AgentEventComposition.Create([CoreAgentEventModule.Fragment, HPD_Agent_EvaluationsGeneratedAgentEventModule.Fragment]));
        builder
            .UseEvaluationStore(store)
            .AddEvaluator(new StubDeterministicEvaluator("Persisted"));
        var agent = await builder.BuildAsync(CancellationToken.None);

        using var subscription = agent.Subscribe<AgentEvent>(evt =>
        {
            if (evt is EvalPersistenceFailedEvent failure)
                persistenceFailure.TrySetResult(failure);
            return ValueTask.CompletedTask;
        });

        await RunAgentAsync(agent, "Hello");

        var failure = await persistenceFailure.Task.WaitAsync(TimeSpan.FromSeconds(3));
        failure.EvaluatorName.Should().Be(nameof(StubDeterministicEvaluator));
        failure.Source.Should().Be(EvaluationSource.Live);
        failure.ErrorMessage.Should().Be("score store unavailable");
    }

    private sealed class BrokenEvaluator : HpdDeterministicEvaluatorBase
    {
        public override IReadOnlyCollection<string> EvaluationMetricNames => ["broken"];

        protected override ValueTask<EvaluationResult> EvaluateDeterministicAsync(
            IEnumerable<ChatMessage> messages, ChatResponse modelResponse, IEnumerable<EvaluationContext>? additionalContext, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("broken check");
    }

    [Fact]
    public async Task OnlineScoring_ACheckThatBreaks_IsStoredAsAnError()
    {
        var client = new StubChatClient();
        client.EnqueueText("Done.");
        var store = new InMemoryEvaluationStore();
        var agent = await new AgentRuntimeBuilder().WithProviderRegistry(new StubProviderRegistry(client)).AddAgent("agent", MakeConfig().WithChatClient(client))
            .WithEventComposition(AgentEventComposition.Create([CoreAgentEventModule.Fragment, HPD_Agent_EvaluationsGeneratedAgentEventModule.Fragment]))
            .UseEvaluationStore(store)
            .AddEvaluator(new BrokenEvaluator())
            .BuildAsync(CancellationToken.None);

        await RunAgentAsync(agent, "Hello");

        var check = (await WaitForChecksAsync(store, "broken")).Should().ContainSingle().Subject.Check;
        (check.Status, check.Reason).Should().Be((CheckStatus.Error, "broken check"));
    }

    // ── LiveEvaluationMiddleware direct API ───────────────────────────────────────

    [Fact]
    public void LiveEvaluationMiddleware_Store_PropertySetAndReadable()
    {
        var store = new InMemoryEvaluationStore();
        var middleware = new LiveEvaluationMiddleware();

        middleware.Store = store;

        middleware.Store.Should().BeSameAs(store);
    }

    [Fact]
    public void LiveEvaluationMiddleware_GlobalJudgeConfig_PropertySetAndReadable()
    {
        var config = new EvaluationJudgeRunConfig { Timeout = TimeSpan.FromSeconds(45) };
        var middleware = new LiveEvaluationMiddleware();

        middleware.GlobalJudgeConfig = config;

        middleware.GlobalJudgeConfig.Should().BeSameAs(config);
        middleware.GlobalJudgeConfig!.Timeout.TotalSeconds.Should().Be(45);
    }

    [Fact]
    public void LiveEvaluationMiddleware_AddEvaluator_RegistrationsStoredCorrectly()
    {
        var middleware = new LiveEvaluationMiddleware();
        middleware.AddEvaluator(new StubDeterministicEvaluator("A"), 1.0, EvalPolicy.MustAlwaysPass, null);
        middleware.AddEvaluator(new StubDeterministicEvaluator("B"), 0.5, EvalPolicy.TrackTrend, null);

        var regs = GetRegistrations(middleware);

        regs.Should().HaveCount(2);
        regs[0].Policy.Should().Be(EvalPolicy.MustAlwaysPass);
        regs[0].SamplingRate.Should().Be(1.0);
        regs[1].SamplingRate.Should().Be(0.5);
        regs[1].Policy.Should().Be(EvalPolicy.TrackTrend);
    }

    [Fact]
    public void LiveEvaluationMiddleware_IsIAgentMiddleware_AndSubscriptionHandler()
    {
        var middleware = new LiveEvaluationMiddleware();

        middleware.Should().BeAssignableTo<IAgentMiddleware>();
        middleware.HandleAsync(new TextDeltaEvent("x", "message-1")).IsCompletedSuccessfully.Should().BeTrue();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    // ── The MustAlwaysPass gate means the same as in a batch ─────────────────

    /// <summary>Gives the score, and after it a metric that always fails, so that a test knows when the score was dealt with.</summary>
    private sealed class FixedScoreEvaluator(double score) : HpdDeterministicEvaluatorBase
    {
        public override IReadOnlyCollection<string> EvaluationMetricNames => ["Fixed Score", "End"];

        protected override ValueTask<EvaluationResult> EvaluateDeterministicAsync(
            IEnumerable<ChatMessage> messages, ChatResponse modelResponse, IEnumerable<EvaluationContext>? additionalContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new EvaluationResult(new NumericMetric("Fixed Score", score), new BooleanMetric("End", false)));
    }

    [Theory]
    [InlineData(0.3, true)]
    [InlineData(0.5, false)]
    public async Task OnlineScoring_ANumberPassesAsItsMarkSays(double score, bool violates)
    {
        var violated = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await JudgeAsync(new FixedScoreEvaluator(score).AtLeast(0.5), violation =>
        {
            violated.Enqueue(violation.MetricName);
            if (violation.MetricName == "End") ended.TrySetResult();
        }, () => ended.Task);

        violated.Should().Equal(violates ? ["Fixed Score", "End"] : ["End"]);
    }

    [Fact]
    public async Task OnlineScoring_AnEvaluatorOfTheRunThatOnlyMeasures_IsNoGate() =>
        (await JudgeAsync(new LatencyEvaluator(), _ => { }, () => Task.CompletedTask)).Should().Be(EvalPolicy.TrackTrend);

    /// <summary>The policy of an evaluator that was added for one run.</summary>
    private static async Task<EvalPolicy> JudgeAsync(IEvaluator evaluator, Action<EvalPolicyViolationEvent> onViolation, Func<Task> judged)
    {
        var client = new StubChatClient();
        client.EnqueueText("Done.");
        var store = new InMemoryEvaluationStore();
        var builder = new AgentRuntimeBuilder().WithProviderRegistry(new StubProviderRegistry(client)).AddAgent("agent", MakeConfig().WithChatClient(client))
            .WithEventComposition(AgentEventComposition.Create([CoreAgentEventModule.Fragment, HPD_Agent_EvaluationsGeneratedAgentEventModule.Fragment]))
            .UseEvaluationStore(store);
        var agent = await builder.BuildAsync(CancellationToken.None);
        using var subscription = agent.Subscribe(onViolation);

        await RunAgentAsync(agent, "Hello", new AgentRunConfig { Evaluations = new EvaluationRunConfig { AdditionalEvaluators = [evaluator] } });

        await judged().WaitAsync(TimeSpan.FromSeconds(10));
        return (await WaitForChecksAsync(store, evaluator.EvaluationMetricNames.First())).Should().ContainSingle().Subject.Check.Policy;
    }

    private static IReadOnlyList<EvaluatorRegistration> GetRegistrations(LiveEvaluationMiddleware middleware)
    {
        var field = typeof(LiveEvaluationMiddleware)
            .GetField("_evaluators", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var list = (field!.GetValue(middleware) as System.Collections.IEnumerable)!;
        return list.Cast<EvaluatorRegistration>().ToList();
    }

    private static async Task<List<EvaluationCheckRecord>> WaitForChecksAsync(
        IEvaluationStore store,
        string checkId,
        int maxAttempts = 20)
    {
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var scores = new List<EvaluationCheckRecord>();
            await foreach (var score in store.GetChecksAsync(new() { CheckId = checkId }))
                scores.Add(score);

            if (scores.Count > 0)
                return scores;

            await Task.Delay(50);
        }

        return [];
    }

    private class FailingStore : DispatchProxy
    {
        public static IEvaluationStore Create() =>
            DispatchProxy.Create<IEvaluationStore, FailingStore>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IEvaluationStore.WriteChecksAsync))
                return ValueTask.FromException(new InvalidOperationException("score store unavailable"));

            throw new NotSupportedException(targetMethod?.Name);
        }
    }
}
