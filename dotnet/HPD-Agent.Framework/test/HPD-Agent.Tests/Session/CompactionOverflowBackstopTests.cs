using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using FluentAssertions;
using HPD.Agent.ErrorHandling;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using HPD.Events.Core;
using Microsoft.Extensions.AI;
using Xunit;

namespace HPD.Agent.Tests.Session;

/// <summary>
/// 059 'Overflow backstop': a context-window rejection compacts once against the corrected budget with origin
/// Overflow and retries the call once; otherwise the provider's error surfaces unchanged.
/// </summary>
public sealed class CompactionOverflowBackstopTests
{
    private const string Small = "small";
    private const string Big = "big";
    private static readonly ModelKey BigKey = new("test", "default", Big);

    // 6 turns of ~1,000 tokens; the last user message is the in-progress turn.
    private static List<ChatMessage> Conversation(int turns = 6)
    {
        var messages = new List<ChatMessage>();
        for (var i = 0; i < turns; i++)
        {
            messages.Add(Message(ChatRole.User, $"u{i}", $"turn-{i}"));
            if (i < turns - 1)
                messages.Add(Message(ChatRole.Assistant, $"a{i}", $"turn-{i}"));
        }
        return messages;
    }

    private static ChatMessage Message(ChatRole role, string id, string turn) =>
        new(role, new string('x', 500 * ChatRequestTokenEstimator.BytesPerToken))
        {
            MessageId = id,
            AdditionalProperties = new() { ["hpd.messageTurnId"] = turn }
        };

    private static ModelDescriptor Describe(string name, long window, long output) => new ModelDescriptor
    {
        Key = new ModelKey("test", "default", name),
        Limits = new ModelLimits(window, null, output)
    }.Attribute("test-catalog", ModelFieldConfidence.Cataloged);

    private static readonly Dictionary<string, ModelDescriptor?> Catalog = new()
    {
        [Big] = Describe(Big, 100_000, 4_096),
        [Small] = Describe(Small, 8_000, 1_000)
    };

    private static AutomaticCompactionPolicy Policy(
        CompactionPreservation? preservation = null,
        CompactionFailurePolicy onFailure = CompactionFailurePolicy.Continue,
        CompactionContinuation continuation = CompactionContinuation.Continue) => new()
    {
        // Never fires on its own: only the backstop can compact in these tests.
        Trigger = new TurnCountCompactionTrigger(10_000),
        OnFailure = onFailure,
        Continuation = continuation,
        Compaction = new CompactionSpecification
        {
            Point = new CompactAtCurrentHead(),
            Preservation = preservation ?? new PreservePreviousTurns(5),
            Strategy = new RemovalCompaction()
        }
    };

    private sealed class Harness
    {
        public required CompactionMiddleware Middleware { get; init; }
        public required BeforeIterationContext Context { get; init; }
        public required Thread Thread { get; init; }
        public required InMemorySessionStore Store { get; init; }
        public required RuntimeModels Models { get; init; }
        public IReadOnlyList<ChatMessage>? Replaced { get; set; }

        public async Task<List<CompactionEvent>> CompactionEventsAsync()
        {
            var replay = new List<AgentEvent>();
            await foreach (var batch in Store.ReadThreadEventsAsync(
                new ThreadKey(Thread.SessionId, Thread.Id), new ThreadEventReadRequest(ThreadJournalCursor.Start)))
                replay.AddRange(batch.Events);
            return replay.OfType<CompactionEvent>().ToList();
        }
    }

    private static async Task<Harness> CreateAsync(
        AutomaticCompactionPolicy? policy,
        string model,
        IThreadCompactionEngine? engine = null,
        int turns = 6,
        AgentRunConfig? runConfig = null,
        bool overflow = true)
    {
        var messages = Conversation(turns);
        var thread = new Thread("s", "t");
        thread.Messages.AddRange(messages);
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);
        var key = new ThreadKey(thread.SessionId, thread.Id);
        await store.AppendThreadEventsAsync(key, ThreadJournalEncoder.Encode(thread, thread.Messages));

        var models = new RuntimeModels();
        var identity = ProviderClientExecutionIdentity.CreateSafe(
            "test", "default", ProviderClientFamily.Chat, "base", "adapter", "usage");
        var clients = AgentClientSet.ForChat(new CompactionModelBudgetTests.StubChatClient(), null, identity);
        clients.SetSource(new ModelsSource(new CompactionModelBudgetTests.FakeCatalog(Catalog, false), models));
        var agentContext = new AgentContext("agent",
            AgentLoopState.InitialSafe(messages, "run", "agent"),
            new EventCoordinator(), null, thread, default,
            threadEvents: new AgentEventPublisher(store, new EventCoordinator()), clientSet: clients);

        Harness? created = null;
        var context = agentContext.AsBeforeIteration(
            0, messages, new ChatOptions { ModelId = model }, runConfig ?? new AgentRunConfig(),
            replacement => created!.Replaced = replacement);
        if (overflow)
            context.Overflow = new ContextOverflowRecovery(new HttpRequestException("Status: 400 context length exceeded"));
        created = new Harness
        {
            Middleware = new CompactionMiddleware
            {
                Config = new CompactionConfig { Automatic = policy },
                Engine = engine ?? new ThreadCompactionEngine()
            },
            Context = context,
            Thread = thread,
            Store = store,
            Models = models
        };
        return created;
    }

    [Fact]
    public async Task Overflow_CompactsOnce_WithOriginOverflow_WithoutEvaluatingTheTrigger()
    {
        var run = await CreateAsync(Policy(), Small);

        await run.Middleware.BeforeIterationAsync(run.Context, default);

        run.Context.Overflow!.Recovered.Should().BeTrue();
        var events = await run.CompactionEventsAsync();
        events.Select(static e => (e.Status, e.Origin)).Should().Equal(
            (CompactionStatus.Started, CompactionOrigin.Overflow),
            (CompactionStatus.Completed, CompactionOrigin.Overflow));
        run.Replaced.Should().NotBeNull();
        run.Replaced!.Count.Should().BeLessThan(11);
        run.Context.Messages.Should().Equal(run.Replaced);
        events[^1].MessagesRemoved.Should().BeGreaterThan(0);
        events[^1].Continuation.Should().Be(CompactionContinuation.Continue);
    }

    [Fact]
    public async Task Overflow_IgnoresAStopAfterCompactionPolicy_SoTheCallCanBeRetried()
    {
        var run = await CreateAsync(Policy(continuation: CompactionContinuation.StopAfterCompaction), Small);

        await run.Middleware.BeforeIterationAsync(run.Context, default);

        run.Context.Overflow!.Recovered.Should().BeTrue();
        run.Context.Base.State.IsTerminated.Should().BeFalse();
        (await run.CompactionEventsAsync())[^1].Continuation.Should().Be(CompactionContinuation.Continue);
    }

    [Fact]
    public async Task Overflow_ReducesTheProtectedTail_ToTheCurrentTurn()
    {
        // Unknown model: no target, so everything outside the protected tail is compacted. The policy keeps five turns;
        // the backstop keeps only the in-progress one.
        var run = await CreateAsync(Policy(new PreservePreviousTurns(5)), "mystery");

        await run.Middleware.BeforeIterationAsync(run.Context, default);

        run.Context.Overflow!.Recovered.Should().BeTrue();
        run.Replaced!.Select(static m => m.MessageId).Should().Equal("u5");
    }

    [Fact]
    public async Task Overflow_WithNothingToCompact_IsNotRecovered_AndSkippedEventsAreNotSuppressed()
    {
        var run = await CreateAsync(Policy(new PreservePreviousTurns(1)), "mystery", turns: 1);

        await run.Middleware.BeforeIterationAsync(run.Context, default);
        await run.Middleware.BeforeIterationAsync(run.Context, default);

        run.Context.Overflow!.Recovered.Should().BeFalse();
        run.Replaced.Should().BeNull();
        run.Context.Messages.Should().HaveCount(1);
        var events = await run.CompactionEventsAsync();
        events.Should().HaveCount(2).And.OnlyContain(static e =>
            e.Status == CompactionStatus.Skipped && e.Origin == CompactionOrigin.Overflow);
    }

    [Fact]
    public async Task Overflow_FailureUnderContinue_IsNotRecovered_AndDoesNotThrow()
    {
        var engine = new CompactionMiddlewareTests.ScriptedEngine { Throw = new InvalidOperationException("summarizer down") };
        var run = await CreateAsync(Policy(), Small, engine);

        await run.Middleware.BeforeIterationAsync(run.Context, default);

        engine.ExecuteCalls.Should().Be(1);
        run.Context.Overflow!.Recovered.Should().BeFalse();
        run.Replaced.Should().BeNull();
    }

    [Fact]
    public async Task Overflow_FailureUnderFail_Propagates()
    {
        var engine = new CompactionMiddlewareTests.ScriptedEngine { Throw = new InvalidOperationException("summarizer down") };
        var run = await CreateAsync(Policy(onFailure: CompactionFailurePolicy.Fail), Small, engine);

        var act = () => run.Middleware.BeforeIterationAsync(run.Context, default);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("summarizer down");
        run.Context.Overflow!.Recovered.Should().BeFalse();
    }

    [Fact]
    public async Task Overflow_ReachesTheEngineWithOriginOverflow_AndTheReducedTail()
    {
        var engine = new CompactionMiddlewareTests.ScriptedEngine();
        var run = await CreateAsync(Policy(new PreservePreviousTurns(5)), Small, engine);

        await run.Middleware.BeforeIterationAsync(run.Context, default);

        engine.ExecuteCalls.Should().Be(1);
        engine.LastOrigin.Should().Be(CompactionOrigin.Overflow);
        engine.LastSpecification!.Preservation.Should().Be(new PreservePreviousTurns(1));
        engine.LastContinuation.Should().Be(CompactionContinuation.Continue);
        run.Context.Overflow!.Recovered.Should().BeFalse("the scripted engine compacted nothing");
    }

    [Fact]
    public async Task WithoutAnAutomaticPolicy_NothingHappens()
    {
        var engine = new CompactionMiddlewareTests.ScriptedEngine();
        var run = await CreateAsync(null, Small, engine);

        await run.Middleware.BeforeIterationAsync(run.Context, default);

        engine.ExecuteCalls.Should().Be(0);
        run.Context.Overflow!.Recovered.Should().BeFalse();
        (await run.CompactionEventsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ARunThatDisablesAutomaticCompaction_DisablesTheBackstop()
    {
        var engine = new CompactionMiddlewareTests.ScriptedEngine();
        var run = await CreateAsync(Policy(), Small, engine,
            runConfig: new AgentRunConfig { Compaction = new CompactionConfigOverrides { Automatic = null } });

        await run.Middleware.BeforeIterationAsync(run.Context, default);

        engine.ExecuteCalls.Should().Be(0);
        run.Context.Overflow!.Recovered.Should().BeFalse();
    }

    [Fact]
    public async Task AnObservedLimit_LowersTheBudgetTheBackstopCompactsAgainst()
    {
        // The catalog says 100,000 tokens: the ~6,000-token history is far inside the budget and the target.
        var overstated = await CreateAsync(Policy(), Big);
        await overstated.Middleware.BeforeIterationAsync(overstated.Context, default);
        overstated.Context.Overflow!.Recovered.Should().BeFalse("the budget believes the history fits");
        (await overstated.CompactionEventsAsync()).Should().ContainSingle().Which.UsableBudgetTokens.Should().Be(94_880);

        // The provider stated 5,000: the same history is now over budget and is compacted against the corrected limit.
        var corrected = await CreateAsync(Policy(), Big);
        corrected.Models.Observed.RecordStatedLimit(BigKey, 5_000, "test");
        await corrected.Middleware.BeforeIterationAsync(corrected.Context, default);

        corrected.Context.Overflow!.Recovered.Should().BeTrue();
        var completed = (await corrected.CompactionEventsAsync()).Last();
        completed.Status.Should().Be(CompactionStatus.Completed);
        completed.Origin.Should().Be(CompactionOrigin.Overflow);
        completed.UsableBudgetTokens.Should().Be(4_750);
        completed.Model.Should().Be(Big);
        completed.MeasurementAfter!.Tokens.Should().BeLessThan(completed.MeasurementBefore!.Tokens);
    }

    [Fact]
    public void TheOverflowOrigin_IsADistinctEventValue()
    {
        Enum.GetNames<CompactionOrigin>().Should().Contain("Overflow");
        new CompactionEvent("a", 0, CompactionStatus.Completed, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            Origin: CompactionOrigin.Overflow).Origin.Should().NotBe(CompactionOrigin.Automatic);
    }

    // ---- The agent loop: record the stated limit, compact once, retry once ----

    private const string StatedLimitMessage =
        "Status: 400 This model's maximum context length is 5000 tokens. However, your messages resulted in 9000 tokens";

    [Fact]
    public async Task Run_Overflow_RecordsTheLimit_CompactsOnce_AndRetriesOnce()
    {
        var client = new OverflowClient(messages => messages.Count > 6 ? new HttpRequestException(StatedLimitMessage) : null);
        await using var rig = await BuildRuntimeAsync(client, Policy(new PreservePreviousTurns(1)));
        var runtime = rig.Runtime;
        var key = await WarmUpAsync(runtime, turns: 3);
        var callsBefore = client.Requests.Count;

        var result = await runtime.RunAsync(Large("fourth"), key.SessionId, key.ThreadId);

        result.Should().NotBeNull();
        var requests = client.Requests.Skip(callsBefore).ToList();
        requests.Should().HaveCount(2, "one rejected call and exactly one retry");
        requests[0].Length.Should().Be(7);
        requests[1].Length.Should().BeLessThan(requests[0].Length);
        requests[1].Last().Text.Should().StartWith("fourth");

        runtime.Models.Observed.Get(new ModelKey("native-test", "local", "m1"))!.InputTokens.Should().Be(5_000);
        var events = await ReadAsync(rig.Store, key);
        var compactions = events.OfType<CompactionEvent>().ToList();
        compactions.Select(static e => (e.Status, e.Origin)).Should().Equal(
            (CompactionStatus.Started, CompactionOrigin.Overflow),
            (CompactionStatus.Completed, CompactionOrigin.Overflow));
        var attempts = events.OfType<AgentTurnFinishedEvent>().Skip(3).ToList();
        attempts.Select(static a => (a.Outcome, a.AttemptKind)).Should().Equal(
            (ProviderOperationOutcome.Failed, ProviderAttemptKind.Initial),
            (ProviderOperationOutcome.Succeeded, ProviderAttemptKind.Retry));
    }

    [Fact]
    public async Task Run_SecondOverflow_SurfacesTheError_WithNoFurtherCompactionOrRetry()
    {
        var client = new OverflowClient(messages => messages.Count > 0 && messages.Last().Text!.StartsWith("fourth", StringComparison.Ordinal)
            ? new HttpRequestException(StatedLimitMessage)
            : null);
        await using var rig = await BuildRuntimeAsync(client, Policy(new PreservePreviousTurns(1)));
        var runtime = rig.Runtime;
        var key = await WarmUpAsync(runtime, turns: 3);
        var callsBefore = client.Requests.Count;

        var act = () => runtime.RunAsync(Large("fourth"), key.SessionId, key.ThreadId);

        (await act.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("maximum context length");
        client.Requests.Count.Should().Be(callsBefore + 2, "the call, then the single retry");
        var compactions = (await ReadAsync(rig.Store, key)).OfType<CompactionEvent>().ToList();
        compactions.Count(static e => e.Status == CompactionStatus.Completed).Should().Be(1);
    }

    [Fact]
    public async Task Run_Overflow_WithNothingToCompact_SurfacesTheOriginalError_WithoutRetrying()
    {
        var client = new OverflowClient(_ => new HttpRequestException(StatedLimitMessage));
        await using var rig = await BuildRuntimeAsync(client, Policy(new PreservePreviousTurns(1)));
        var runtime = rig.Runtime;
        var key = (await runtime.CreateSessionAsync("overflow-empty")).Key;

        var act = () => runtime.RunAsync("only message", key.SessionId, key.ThreadId);

        (await act.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("maximum context length");
        client.Requests.Should().HaveCount(1, "nothing was compacted, so nothing is retried");
        runtime.Models.Observed.Get(new ModelKey("native-test", "local", "m1"))!.InputTokens.Should().Be(5_000);
        (await ReadAsync(rig.Store, key)).OfType<CompactionEvent>().Should().OnlyContain(static e =>
            e.Status == CompactionStatus.Skipped && e.Origin == CompactionOrigin.Overflow);
    }

    [Fact]
    public async Task Run_Overflow_WithoutAnAutomaticPolicy_BehavesAsBefore()
    {
        var client = new OverflowClient(messages => messages.Count > 6 ? new HttpRequestException(StatedLimitMessage) : null);
        await using var rig = await BuildRuntimeAsync(client, null);
        var runtime = rig.Runtime;
        var key = await WarmUpAsync(runtime, turns: 3);
        var callsBefore = client.Requests.Count;

        var act = () => runtime.RunAsync(Large("fourth"), key.SessionId, key.ThreadId);

        (await act.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("maximum context length");
        client.Requests.Count.Should().Be(callsBefore + 1, "no compaction and no retry");
        (await ReadAsync(rig.Store, key)).OfType<CompactionEvent>().Should().BeEmpty();
        runtime.Models.Observed.Get(new ModelKey("native-test", "local", "m1"))!.InputTokens.Should().Be(5_000);
    }

    [Fact]
    public async Task Run_NonOverflowFailures_AreNotRetried()
    {
        var client = new OverflowClient(messages => messages.Count > 6 ? new HttpRequestException("Status: 500 server error") : null);
        await using var rig = await BuildRuntimeAsync(client, Policy(new PreservePreviousTurns(1)));
        var runtime = rig.Runtime;
        var key = await WarmUpAsync(runtime, turns: 3);

        var act = () => runtime.RunAsync(Large("fourth"), key.SessionId, key.ThreadId);

        await act.Should().ThrowAsync<Exception>();
        (await ReadAsync(rig.Store, key)).OfType<CompactionEvent>().Should().BeEmpty();
    }

    private static async Task<Rig> BuildRuntimeAsync(OverflowClient client, AutomaticCompactionPolicy? policy)
    {
        var provider = new OverflowProvider(client);
        var config = new AgentConfig
        {
            Name = "overflow",
            Compaction = policy is null ? null : new CompactionConfig { Automatic = policy },
            Clients = new AgentClientsConfig
            {
                Chat = new ChatClientConfig
                {
                    Provider = new ProviderReference { Key = "native-test" },
                    ModelName = "m1"
                }
            }
        };
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);
        var runtime = await new AgentRuntimeBuilder(provider.Composition())
            .WithSessionStore(store)
            .WithEventComposition(HPD.Agent.Tests.TestEventApplication.Composition)
            .AddAgent("overflow", config)
            .BuildAsync();
        return new Rig(runtime, store);
    }

    private sealed record Rig(AgentRuntime Runtime, InMemorySessionStore Store) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Runtime.DisposeAsync();
    }

    // ~1,500 tokens: three of them already exceed the 5,000-token limit the provider states.
    private static string Large(string label) => label + " " + new string('x', 6_000);

    private static async Task<ThreadKey> WarmUpAsync(AgentRuntime runtime, int turns)
    {
        var key = (await runtime.CreateSessionAsync("overflow-session")).Key;
        for (var i = 0; i < turns; i++)
            await runtime.RunAsync(Large($"turn {i}"), key.SessionId, key.ThreadId);
        return key;
    }

    private static async Task<List<AgentEvent>> ReadAsync(InMemorySessionStore store, ThreadKey key)
    {
        var replay = new List<AgentEvent>();
        await foreach (var batch in store.ReadThreadEventsAsync(
            key, new ThreadEventReadRequest(ThreadJournalCursor.Start)))
            replay.AddRange(batch.Events);
        return replay;
    }

    private sealed class OverflowClient(Func<IList<ChatMessage>, Exception?> failure) : IChatClient
    {
        public List<ChatMessage[]> Requests { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var list = messages.Where(static m => m.Role != ChatRole.System).ToArray();
            lock (Requests)
                Requests.Add(list);
            if (failure(list) is { } error)
                throw error;
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok") { FinishReason = ChatFinishReason.Stop };
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>Classifies "context" messages as ContextWindow and states the limit like a real handler.</summary>
    private sealed class MessageErrorHandler : IProviderErrorHandler
    {
        public ProviderErrorDetails? ParseError(Exception exception)
        {
            var context = exception.Message.Contains("context", StringComparison.OrdinalIgnoreCase);
            return new ProviderErrorDetails
            {
                Category = context ? ErrorCategory.ContextWindow : ErrorCategory.ServerError,
                Message = exception.Message,
                StatedInputLimit = context ? StatedLimitParser.TryParseInputLimit(exception.Message) : null
            };
        }

        public TimeSpan? GetRetryDelay(ProviderErrorDetails details, int attempt,
            TimeSpan initialDelay, double multiplier, TimeSpan maxDelay) => null;

        public bool RequiresSpecialHandling(ProviderErrorDetails details) => false;
    }

    private sealed class ModelsSource(IModelCatalogClient catalog, RuntimeModels models) : AgentClientSetSource
    {
        internal override RuntimeModels? Models => models;

        internal override ValueTask<object?> ResolveAsync<TClient>(ProviderClientFamily family, CancellationToken cancellationToken) =>
            ValueTask.FromResult<object?>(null);

        internal override ValueTask<IModelCatalogClient?> ResolveNativeModelCatalogAsync(
            ProviderClientFamily family, ProviderClientExecutionIdentity identity, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IModelCatalogClient?>(catalog);
    }

    private sealed class OverflowProvider(IChatClient client) : IProvider, IProviderClientFactory<IChatClient>
    {
        public ProviderComposition Composition() =>
            ProviderComposition.Create([
                new ProviderManifestFragment(
                    [new Descriptor()],
                    [new ProviderRuntimeFactoryRegistration("native-test", ["local"], [ProviderClientFamily.Chat], () => this)],
                    [],
                    [])
            ]);

        public string ProviderKey => "native-test";
        public string DisplayName => "Native test";

        public ProviderClientCredentialBinding ResolveCredentialBinding(ProviderClientBindingDescriptor descriptor) =>
            ProviderClientCredentialBinding.ConstructionTime;

        ValueTask<ProviderClientConstruction<IChatClient>> IProviderClientFactory<IChatClient>.CreateAsync(
            ProviderClientConstructionContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new ProviderClientConstruction<IChatClient>
            {
                Client = client,
                Owner = ProviderClientConstructionUtilities.Own()
            });

        public ProviderMetadata GetMetadata() => new()
        {
            ProviderKey = ProviderKey,
            DisplayName = DisplayName,
            Families = Descriptor.Describe()
        };

        public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config) =>
            ProviderValidationResult.Success();

        public IProviderErrorHandler CreateErrorHandler() => new MessageErrorHandler();

        private sealed class Descriptor : IProviderDescriptor
        {
            internal static IReadOnlyDictionary<ProviderClientFamily, ProviderFamilyDescriptor> Describe() =>
                new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor>
                {
                    [ProviderClientFamily.Chat] = new()
                    {
                        Family = ProviderClientFamily.Chat,
                        Lifetime = ProviderFamilyLifetime.ReusableClient,
                        BindsModelToClient = true
                    }
                };

            public string ProviderKey => "native-test";
            public string DisplayName => "Native test";
            public Uri? DocumentationUri => null;
            public IReadOnlyDictionary<ProviderClientFamily, ProviderFamilyDescriptor> Families => Describe();
            public IReadOnlyDictionary<string, ProviderBackendDescriptor> Backends =>
                new Dictionary<string, ProviderBackendDescriptor>
                {
                    ["local"] = new()
                    {
                        BackendKey = "local",
                        IsDefault = true,
                        Families = Describe(),
                        Authentication =
                        [
                            new ProviderAuthenticationDescriptor
                            {
                                Kind = ProviderAuthenticationKind.Anonymous,
                                IsDefault = true,
                                SupportedFamilies = new HashSet<ProviderClientFamily> { ProviderClientFamily.Chat }
                            }
                        ]
                    }
                };
            public IReadOnlyList<string> Aliases => [];
        }
    }
}
