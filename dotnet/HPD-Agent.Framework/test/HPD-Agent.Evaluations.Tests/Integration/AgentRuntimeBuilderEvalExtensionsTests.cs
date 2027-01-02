// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using FluentAssertions;
using HPD.Agent;
using HPD.Agent.Evaluations.Batch;
using HPD.Agent.Evaluations.Evaluators.LlmJudge;
using HPD.Agent.Evaluations.Integration;
using HPD.Agent.Evaluations.Storage;
using HPD.Agent.Evaluations.Tests.Infrastructure;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Evaluations.Tests.Integration;

/// <summary>
/// Tests for AgentRuntimeBuilderEvalExtensions — the fluent API that registers
/// LiveEvaluationMiddleware on AgentRuntimeBuilder, shared by every agent of the runtime.
///
/// Key behaviors:
/// 1. AddEvaluator registers LiveEvaluationMiddleware in builder.Middlewares.
/// 2. All AddEvaluator calls share ONE LiveEvaluationMiddleware instance.
/// 3. UseEvaluationStore injects store onto the middleware.
/// 4. Judge configuration is attached to evaluator registrations or the run aggregate.
/// 5. Multiple evaluators → all tracked on single middleware instance.
/// 6. LiveEvaluationMiddleware is also registered as an HPD.Events subscription (verified indirectly).
/// </summary>
public sealed class AgentRuntimeBuilderEvalExtensionsTests
{
    private static AgentRuntimeBuilder MakeBuilder() =>
        new AgentRuntimeBuilder()
            .WithProviderRegistry(new StubProviderRegistry())
            .AddAgent("TestAgent", new AgentConfig
            {
                Name = "TestAgent",
                SystemInstructions = "Test",
                Clients = new ClientsSettings { Chat = new ChatClientSettings { Provider = TestProviderSelections.Anonymous(), ModelName = "test-model" } },
            });

    // ── AddEvaluator ──────────────────────────────────────────────────────────

    [Fact]
    public void AddEvaluator_RegistersLiveEvaluationMiddleware()
    {
        var builder = MakeBuilder();

        builder.AddEvaluator(new StubDeterministicEvaluator("Score"));

        builder.Middlewares.OfType<LiveEvaluationMiddleware>()
            .Should().ContainSingle("AddEvaluator must register exactly one LiveEvaluationMiddleware");
    }

    [Fact]
    public void AddEvaluator_TwiceSameBuilder_SingleMiddlewareInstance()
    {
        var builder = MakeBuilder();

        builder
            .AddEvaluator(new StubDeterministicEvaluator("Score1"))
            .AddEvaluator(new StubDeterministicEvaluator("Score2"));

        builder.Middlewares.OfType<LiveEvaluationMiddleware>()
            .Should().ContainSingle("multiple AddEvaluator calls must share ONE middleware");
    }

    [Fact]
    public void AddEvaluator_ThreeTimes_AllEvaluatorsRegistered()
    {
        var builder = MakeBuilder();
        var ev1 = new StubDeterministicEvaluator("A");
        var ev2 = new StubDeterministicEvaluator("B");
        var ev3 = new StubDeterministicEvaluator("C");

        builder.AddEvaluator(ev1).AddEvaluator(ev2).AddEvaluator(ev3);

        // The middleware holds all three — verify by inspecting its internal state via reflection
        var middleware = builder.Middlewares.OfType<LiveEvaluationMiddleware>().Single();
        var registrations = GetRegistrations(middleware);
        registrations.Should().HaveCount(3, "all three evaluators must be tracked");
    }

    [Fact]
    public void AddEvaluator_ReturnsBuilderForChaining()
    {
        var builder = MakeBuilder();
        var result = builder.AddEvaluator(new StubDeterministicEvaluator("X"));

        result.Should().BeSameAs(builder);
    }

    [Fact]
    public void AddEvaluator_RegistersLiveEvaluationMiddlewareOutermost()
    {
        var builder = MakeBuilder();
        var existing = new NoopMiddleware();
        builder.WithMiddleware(existing);

        builder.AddEvaluator(new StubDeterministicEvaluator("Score"));

        builder.Middlewares[0].Should().BeOfType<LiveEvaluationMiddleware>(
            "evaluation must run first for Before* hooks and last for After* hooks");
        builder.Middlewares[1].Should().BeSameAs(existing);
    }

    [Fact]
    public void UseEvaluationStore_RePinsExistingLiveEvaluationMiddlewareOutermost()
    {
        var builder = MakeBuilder();
        builder.AddEvaluator(new StubDeterministicEvaluator("Score"));
        var insertedLater = new NoopMiddleware();
        builder
            .WithMiddleware(insertedLater)
            .MoveMiddlewareToStart<NoopMiddleware>();

        builder.UseEvaluationStore(new InMemoryEvaluationStore());

        builder.Middlewares[0].Should().BeOfType<LiveEvaluationMiddleware>(
            "subsequent eval configuration should preserve final AfterMessageTurn ordering");
        builder.Middlewares[1].Should().BeSameAs(insertedLater);
    }

    // ── UseEvaluationStore ─────────────────────────────────────────────────────────

    [Fact]
    public void UseEvaluationStore_SetsStoreOnMiddleware()
    {
        var builder = MakeBuilder();
        var store = new InMemoryEvaluationStore();

        builder.AddEvaluator(new StubDeterministicEvaluator("Score")).UseEvaluationStore(store);

        var middleware = builder.Middlewares.OfType<LiveEvaluationMiddleware>().Single();
        middleware.Store.Should().BeSameAs(store);
    }

    [Fact]
    public void UseEvaluationStore_WithoutPriorAddEvaluator_CreatesMiddleware()
    {
        // UseEvaluationStore alone should still create the shared middleware instance
        var builder = MakeBuilder();
        var store = new InMemoryEvaluationStore();

        builder.UseEvaluationStore(store);

        var middleware = builder.Middlewares.OfType<LiveEvaluationMiddleware>().Single();
        middleware.Store.Should().BeSameAs(store);
    }

    [Fact]
    public void UseEvaluationStore_ReturnsBuilderForChaining()
    {
        var builder = MakeBuilder();
        var result = builder.UseEvaluationStore(new InMemoryEvaluationStore());
        result.Should().BeSameAs(builder);
    }

    // ── Sampling / policy stored correctly ────────────────────────────────────

    [Fact]
    public void AddEvaluator_SamplingRate_StoredOnRegistration()
    {
        var builder = MakeBuilder();
        builder.AddEvaluator(new StubDeterministicEvaluator("Score"), samplingRate: 0.5);

        var middleware = builder.Middlewares.OfType<LiveEvaluationMiddleware>().Single();
        var regs = GetRegistrations(middleware);
        regs.Single().SamplingRate.Should().Be(0.5);
    }

    [Fact]
    public void AddEvaluator_Policy_StoredOnRegistration()
    {
        var builder = MakeBuilder();
        builder.AddEvaluator(new StubDeterministicEvaluator("Score"), policy: EvalPolicy.TrackTrend);

        var middleware = builder.Middlewares.OfType<LiveEvaluationMiddleware>().Single();
        var regs = GetRegistrations(middleware);
        regs.Single().Policy.Should().Be(EvalPolicy.TrackTrend);
    }

    [Fact]
    public void AddEvaluator_DefaultsDeterministicEvaluatorToMustAlwaysPass()
    {
        var builder = MakeBuilder();
        builder.AddEvaluator(new StubDeterministicEvaluator("Score"));

        var middleware = builder.Middlewares.OfType<LiveEvaluationMiddleware>().Single();
        GetRegistrations(middleware).Single().Policy.Should().Be(EvalPolicy.MustAlwaysPass);
    }

    [Fact]
    public void AddEvaluator_DefaultsJudgeEvaluatorToTrackTrend()
    {
        var builder = MakeBuilder();
        builder.AddEvaluator(new CustomJudgeEvaluator("Be concise."));

        var middleware = builder.Middlewares.OfType<LiveEvaluationMiddleware>().Single();
        GetRegistrations(middleware).Single().Policy.Should().Be(EvalPolicy.TrackTrend);
    }

    [Fact]
    public void UseEvaluationJudgeConfig_SetsFallbackOnSharedMiddleware()
    {
        var builder = MakeBuilder();
        var config = new EvaluationJudgeRunConfig { Timeout = TimeSpan.FromSeconds(45) };

        builder
            .AddEvaluator(new CustomJudgeEvaluator("Be concise."))
            .UseEvaluationJudgeConfig(config);

        var middleware = builder.Middlewares.OfType<LiveEvaluationMiddleware>().Single();
        middleware.GlobalJudgeConfig.Should().BeSameAs(config);
    }

    [Fact]
    public void AddEvaluator_InvalidSamplingRate_FailsImmediately()
    {
        var builder = MakeBuilder();

        var act = () => builder.AddEvaluator(
            new StubDeterministicEvaluator("Score"),
            samplingRate: 1.5);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void WithStateAssembly_LoadsInternalGeneratedEvaluationStateRegistry()
    {
        var builder = MakeBuilder();

        builder.WithStateAssembly<ConversationEvalStateData>();

        var field = typeof(AgentRuntimeBuilder).GetField(
            "_stateFactories",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        field.Should().NotBeNull();
        var states = field!.GetValue(builder)
            .Should().BeAssignableTo<System.Collections.IDictionary>().Subject;
        states.Contains(typeof(ConversationEvalStateData).FullName).Should().BeTrue();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Reads LiveEvaluationMiddleware._evaluators via reflection (it's internal/private).
    /// </summary>
    private static IReadOnlyList<EvaluatorRegistration> GetRegistrations(LiveEvaluationMiddleware middleware)
    {
        var field = typeof(LiveEvaluationMiddleware)
            .GetField("_evaluators", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        field.Should().NotBeNull("_evaluators field must exist on LiveEvaluationMiddleware");

        var list = field!.GetValue(middleware) as System.Collections.IEnumerable;
        return list!.Cast<EvaluatorRegistration>().ToList();
    }


    private sealed class NoopMiddleware : IAgentMiddleware;
}
