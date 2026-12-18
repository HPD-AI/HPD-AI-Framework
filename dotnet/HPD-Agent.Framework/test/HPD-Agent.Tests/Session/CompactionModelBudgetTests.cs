using FluentAssertions;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using Microsoft.Extensions.AI;
using Xunit;

namespace HPD.Agent.Tests.Session;

/// <summary>038 Model budget: the percentage trigger resolves per iteration against the iteration's model.</summary>
public sealed class CompactionModelBudgetTests
{
    private const string Big = "big";
    private const string Small = "small";

    // ~10,000 estimated tokens (4 bytes per token).
    private static List<ChatMessage> History() =>
        [new ChatMessage(ChatRole.User, new string('x', 40_000)) { MessageId = "m0" }];

    private static ModelDescriptor Describe(string name, long? window, long? input = null, long? output = null) => new()
    {
        Key = new ModelKey("test", "default", name),
        Limits = window is null && input is null && output is null ? null : new ModelLimits(window, input, output)
    };

    private static readonly Dictionary<string, ModelDescriptor?> Catalog = new()
    {
        [Big] = Describe(Big, 100_000, output: 4_096),
        [Small] = Describe(Small, 8_000, output: 1_000),
        ["mystery"] = null
    };

    private static AutomaticCompactionPolicy Percentage(CompactionTrigger? whenUnknown = null) => new()
    {
        Trigger = new ContextPercentageCompactionTrigger(0.7),
        WhenLimitsUnknown = whenUnknown,
        Compaction = CompactionMiddlewareTests.Removal()
    };

    [Fact]
    public async Task KnownLimits_BelowThreshold_DoesNotFire()
    {
        var run = await RunAsync(Percentage(), Big);

        run.Engine.ExecuteCalls.Should().Be(0);
        run.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task KnownLimits_AtOrAboveThreshold_Fires()
    {
        var run = await RunAsync(Percentage(), Small);

        run.Engine.ExecuteCalls.Should().Be(1);
    }

    [Fact]
    public async Task SwitchingModels_ChangesTheBudgetBetweenIterations()
    {
        var (middleware, context, engine, _, options) = Create(Percentage(), Big);
        await middleware.BeforeIterationAsync(context, default);
        engine.ExecuteCalls.Should().Be(0);

        options.ModelId = Small;
        await middleware.BeforeIterationAsync(context, default);
        engine.ExecuteCalls.Should().Be(1);

        options.ModelId = Big;
        await middleware.BeforeIterationAsync(context, default);
        engine.ExecuteCalls.Should().Be(1);
    }

    [Fact]
    public async Task RequestedMaxOutputTokens_ShrinksTheBudget()
    {
        var (middleware, context, engine, _, options) = Create(Percentage(), Big);
        options.MaxOutputTokens = 90_000; // usable budget 9,500: 70% is below the ~10k request

        await middleware.BeforeIterationAsync(context, default);

        engine.ExecuteCalls.Should().Be(1);
    }

    // 038 'Selection and target': a percentage target is a fraction of the iteration model's usable budget.
    [Theory]
    [InlineData(Small, 6_650L, 3_325L)]
    [InlineData(Big, 94_880L, 47_440L)]
    public async Task PercentageTarget_ResolvesAgainstTheIterationModelsBudget(string model, long usable, long target)
    {
        var (middleware, context, engine, _, _) = Create(new AutomaticCompactionPolicy
        {
            Trigger = new InputTokenCompactionTrigger(1_000),
            WhenLimitsUnknown = null,
            Target = new ContextPercentageCompactionTarget(0.5),
            Compaction = CompactionMiddlewareTests.Removal()
        }, model);

        await middleware.BeforeIterationAsync(context, default);

        var plan = engine.LastContext!.Automatic!;
        plan.UsableBudgetTokens.Should().Be(usable);
        plan.TargetTokens.Should().Be(target);
        plan.Model.Should().Be(model);
    }

    [Fact]
    public async Task PercentageTarget_WithUnknownLimits_LeavesNoTarget()
    {
        var (middleware, context, engine, _, _) = Create(new AutomaticCompactionPolicy
        {
            Trigger = new InputTokenCompactionTrigger(1_000),
            Target = new ContextPercentageCompactionTarget(0.5),
            Compaction = CompactionMiddlewareTests.Removal()
        }, "mystery");

        await middleware.BeforeIterationAsync(context, default);

        engine.LastContext!.Automatic!.TargetTokens.Should().BeNull();
    }

    [Fact]
    public async Task UnknownLimits_WithTurnCountFallback_AppliesTheFallback()
    {
        var run = await RunAsync(Percentage(new TurnCountCompactionTrigger(1)), "mystery");

        run.Engine.ExecuteCalls.Should().Be(1);
        run.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task UnknownLimits_WithAbsoluteTokenFallback_DoesNotFireBelowIt()
    {
        var run = await RunAsync(Percentage(new InputTokenCompactionTrigger(1_000_000)), "mystery");

        run.Engine.ExecuteCalls.Should().Be(0);
        run.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task UnknownLimits_WithoutFallback_SkipsAndAnnouncesOnce()
    {
        var (middleware, context, engine, published, _) = Create(Percentage(), "mystery");

        await middleware.BeforeIterationAsync(context, default);
        await middleware.BeforeIterationAsync(context, default);
        await middleware.BeforeIterationAsync(context, default);

        engine.ExecuteCalls.Should().Be(0);
        var skipped = published.Should().ContainSingle().Which.Should().BeOfType<CompactionEvent>().Subject;
        skipped.Status.Should().Be(CompactionStatus.Skipped);
        skipped.Origin.Should().Be(CompactionOrigin.Automatic);
        skipped.Reason.Should().Contain("mystery").And.Contain("WhenLimitsUnknown");
    }

    [Fact]
    public async Task UnknownLimits_AnnouncesAgainAfterAKnownModelIntervenes()
    {
        var (middleware, context, _, published, options) = Create(Percentage(), "mystery");
        await middleware.BeforeIterationAsync(context, default);
        options.ModelId = Big;
        await middleware.BeforeIterationAsync(context, default);
        options.ModelId = "mystery";
        await middleware.BeforeIterationAsync(context, default);

        published.Should().HaveCount(2);
    }

    [Fact]
    public async Task ACatalogThatThrows_NeverFailsTheRun_AndReadsAsUnknown()
    {
        var run = await RunAsync(Percentage(new TurnCountCompactionTrigger(1)), Big, throwingCatalog: true);

        run.Engine.ExecuteCalls.Should().Be(1); // fallback applied
    }

    [Fact]
    public async Task ACatalogThatThrows_WithoutFallback_SkipsWithoutThrowing()
    {
        var run = await RunAsync(Percentage(), Big, throwingCatalog: true);

        run.Engine.ExecuteCalls.Should().Be(0);
        run.Published.Should().ContainSingle();
    }

    [Fact]
    public async Task AbsoluteTriggers_NeverConsultTheCatalog()
    {
        var run = await RunAsync(new AutomaticCompactionPolicy
        {
            Trigger = new InputTokenCompactionTrigger(5_000),
            Compaction = CompactionMiddlewareTests.Removal()
        }, "mystery", throwingCatalog: true);

        run.Engine.ExecuteCalls.Should().Be(1);
        run.Published.Should().BeEmpty();
    }

    [Theory]
    [InlineData(100_000L, null, 4_096L, null, 94_880L)] // window - output reservation, less 1,024 headroom
    [InlineData(8_000L, null, 1_000L, null, 6_650L)] // headroom bounded to 5% on a small model
    [InlineData(200_000L, 100_000L, 8_000L, null, 98_976L)] // the input limit is the smaller ceiling
    [InlineData(200_000L, 190_000L, 8_000L, null, 188_976L)] // the input limit is below window - output
    [InlineData(200_000L, 199_000L, 8_000L, null, 190_976L)] // window - output (192,000) is below the input limit
    [InlineData(100_000L, null, 4_096L, 90_000L, 9_500L)] // the request's reservation wins over the model's
    [InlineData(null, 50_000L, null, null, 48_976L)] // only an input limit: nothing to subtract
    [InlineData(100_000L, null, null, null, 94_880L)] // fallback reservation of 4,096
    public void UsableInputTokens_FollowsTheModelBudgetFormula(
        long? window, long? input, long? modelOutput, long? requestedOutput, long expected)
    {
        CompactionBudget.UsableInputTokens(new ModelLimits(window, input, modelOutput), requestedOutput)
            .Should().Be(expected);
    }

    [Fact]
    public void UsableInputTokens_IsNullWhenNoInputLimitIsKnown()
    {
        CompactionBudget.UsableInputTokens(null, null).Should().BeNull();
        CompactionBudget.UsableInputTokens(new ModelLimits(null, null, 4_096), null).Should().BeNull();
    }

    private static async Task<(CompactionMiddlewareTests.ScriptedEngine Engine, List<AgentEvent> Published)> RunAsync(
        AutomaticCompactionPolicy policy, string model, bool throwingCatalog = false)
    {
        var (middleware, context, engine, published, _) = Create(policy, model, throwingCatalog);
        await middleware.BeforeIterationAsync(context, default);
        return (engine, published);
    }

    private static (CompactionMiddleware Middleware, BeforeIterationContext Context,
        CompactionMiddlewareTests.ScriptedEngine Engine, List<AgentEvent> Published, ChatOptions Options) Create(
        AutomaticCompactionPolicy policy, string model, bool throwingCatalog = false)
    {
        var messages = History();
        var thread = new HPD.Agent.Thread("s", "t");
        thread.Messages.AddRange(messages);
        var identity = ProviderClientExecutionIdentity.CreateSafe(
            "test", "default", ProviderClientFamily.Chat, "base", "adapter", "usage");
        var clients = AgentClientSet.ForChat(new StubChatClient(), null, identity);
        clients.SetSource(new CatalogSource(new FakeCatalog(Catalog, throwingCatalog)));
        var published = new List<AgentEvent>();
        var agentContext = new AgentContext("agent",
            AgentLoopState.InitialSafe(messages, "run", "agent"),
            new HPD.Events.Core.EventCoordinator(), null, thread, default,
            threadEvents: new RecordingPublisher(published), clientSet: clients);
        var engine = new CompactionMiddlewareTests.ScriptedEngine();
        var options = new ChatOptions { ModelId = model };
        var middleware = new CompactionMiddleware { Config = new CompactionSettings { Automatic = policy }, Engine = engine };
        return (middleware, agentContext.AsBeforeIteration(0, messages, options, new AgentRunConfig()), engine, published, options);
    }

    internal sealed class FakeCatalog(IReadOnlyDictionary<string, ModelDescriptor?> models, bool throws) : IModelCatalogClient
    {
        public ValueTask<ModelDescriptor?> GetModelAsync(ModelKey model, CancellationToken cancellationToken = default)
        {
            if (throws)
                throw new HttpRequestException("catalog unreachable");
            return ValueTask.FromResult(models.GetValueOrDefault(model.ModelName) is { } found ? found with { Key = model } : null);
        }

        public async IAsyncEnumerable<ModelDescriptor> ListModelsAsync(
            ModelQuery query,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    internal sealed class CatalogSource(IModelCatalogClient catalog) : AgentClientSetSource
    {
        internal override ValueTask<object?> ResolveAsync<TClient>(ProviderClientFamily family, CancellationToken cancellationToken) =>
            ValueTask.FromResult<object?>(null);

        internal override ValueTask<IModelCatalogClient?> ResolveNativeModelCatalogAsync(
            ProviderClientFamily family, ProviderClientExecutionIdentity identity, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IModelCatalogClient?>(catalog);
    }

    internal sealed class StubChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    internal sealed class RecordingPublisher(List<AgentEvent> published) : IAgentEventPublisher
    {
        public AgentEventCodec EventCodec => throw new NotSupportedException();
        public ValueTask<ThreadEventHead?> GetHeadAsync(ThreadKey thread, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<AgentEvent> PublishAsync(ThreadKey thread, AgentEvent value, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<AgentEvent> PublishLiveAsync(AgentEvent value, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<AgentEvent> CommitAndPublishAsync(ThreadKey thread, AgentEvent value, CancellationToken cancellationToken = default)
        {
            published.Add(value);
            return ValueTask.FromResult(value);
        }

        public ValueTask<ThreadEventAppendResult> CommitAndPublishAsync(ThreadKey thread, IReadOnlyList<AgentEvent> proposedEvents, ThreadAppendCondition condition = default, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<AgentEvent> StageAndPublishDeltaAsync(ThreadKey thread, AgentEvent delta, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<ThreadEventAppendResult> FinalizeAndPublishDeltasAsync(ThreadKey thread, AgentEvent messageEnd, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
