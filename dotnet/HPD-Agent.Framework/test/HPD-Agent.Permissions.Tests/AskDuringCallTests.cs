using System.Collections.Immutable;
using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Permissions;
using HPD.Agent.Serialization;
using HPD.Events;
using HPD.Events.Core;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests;

/// <summary>A function that runs asks for what it only now knows, and it is decided as every other permission.</summary>
public sealed class AskDuringCallTests
{
    private const string Buying = "shop/buying";

    [Fact]
    public async Task The_policy_decides_and_a_person_where_it_asks()
    {
        await using var call = await Call.Create();
        Assert.Equal(new PermissionReply(true, PermissionGrantSource.PolicyDecision), await call.AskAsync(5));
        Assert.Equal(new PermissionReply(false, PermissionGrantSource.PolicyDecision, "Too much."), await call.AskAsync(5000));
        Assert.Empty(call.Questions);

        call.Answer = static request => request.Answer(true);
        Assert.Equal(new PermissionReply(true, PermissionGrantSource.UserDecision), await call.AskAsync(50));
        var asked = Assert.Single(call.Questions);
        Assert.Equal((PermissionDomains.DuringCall, Buying, "buy", "call", "Pay 50 at books?"), (asked.PermissionDomain, asked.Authority, asked.FunctionName, asked.CallId, asked.Reason));
        Assert.Equal(50, asked.Arguments!.Value.GetProperty("amount").GetInt32());

        call.Answer = static request => request.Answer(false, "Not today");
        Assert.Equal(new PermissionReply(false, PermissionGrantSource.UserDecision, "Not today"), await call.AskAsync(50));
        Assert.False(call.Context.Analyze(static state => state.IsTerminated), "the function goes on and says what it did not do");

        var journal = await call.JournalAsync();
        Assert.Equal(4, journal.OfType<PermissionResolvedEvent>().Count());
        Assert.Equal(2, journal.OfType<PermissionRequestEvent>().Count());
        Assert.All(journal.OfType<PermissionResolvedEvent>(), static e => Assert.Equal(PermissionDomains.DuringCall, e.Domain));
    }

    [Fact]
    public async Task What_is_allowed_for_good_counts_at_once_and_only_for_that()
    {
        await using var call = await Call.Create();
        call.Answer = static request => new(request.RequestId, request.SourceName, "allow_always");
        Assert.True((await call.AskAsync(50)).Allowed);
        Assert.Equal(PermissionGrantSource.StoredDecision, (await call.AskAsync(70)).Source);
        Assert.Equal(PermissionGrantSource.UserDecision, (await call.AskAsync(70, "flowers")).Source);
        Assert.Equal(2, call.Questions.Count);
        // No body that is about to start has to wait for it to be saved.
        Assert.False(PermissionStateCheckpoint.IsPending(call.Agent));
        // The next call of the agent knows it.
        Assert.Equal(PermissionGrantSource.StoredDecision, (await call.Next().AskPermissionAsync(Buying, Call.Matter(60, "books"))).Source);
    }

    [Fact]
    public async Task An_agent_without_a_lasting_identity_is_not_offered_always()
    {
        await using var call = await Call.Create(agentId: null);
        call.Answer = static request => request.Answer(true);
        await call.AskAsync(50);
        await call.AskAsync(50);
        Assert.All(call.Questions, static q =>
        {
            Assert.DoesNotContain(q.Choices, static c => c.Id == "allow_always");
            Assert.Equal(PersistenceUnavailableReason.NoStableAgentId, q.PersistenceUnavailableReason);
        });
        Assert.Equal(2, call.Questions.Count);
    }

    [Fact]
    public async Task The_definition_switches_it_off_or_has_another_policy_decide()
    {
        var off = new AgentConfig { Security = new AgentSecuritySettings().WithPermission(new(Authority: Buying), false) };
        await using (var call = await Call.Create(off))
            Assert.True((await call.AskAsync(5000)).Allowed);

        var own = new AgentConfig().UsePermissionPolicy<NothingPolicy>(Buying);
        await using (var call = await Call.Create(own))
        {
            Assert.Equal("Nothing is bought.", (await call.AskAsync(5)).Reason);
            // It decides before a call as well, where the authority is the function's.
            var write = HPDAIFunctionFactory.Create((_, _, _) => Task.FromResult<object?>("ok"), new() { Name = "write", FunctionPermission = AIFunctionPermissionDeclaration.Required("write") });
            Assert.Equal("test.nothing", PermissionBindingResolver.Resolve(write, null, new(), new AgentConfig().UsePermissionPolicy<NothingPolicy>("function/write").Security).Permission!.PolicyDescriptorId);
        }
    }

    [Fact]
    public void A_run_cannot_name_a_policy_of_its_own()
    {
        var definition = new AgentConfig().UsePermissionPolicy<NothingPolicy>(Buying).Security;
        var kept = RunSections.Security.Resolve(definition, new AgentRunConfig { Security = definition.WithPermission(new("write"), true) });
        Assert.Equal("test.nothing", PermissionOverrideRegistry.ResolvePolicy(kept.PermissionOverrides, new("buy", null, Buying)));
        foreach (var looser in new PermissionOverride[] { new(new(Authority: Buying), true, "test.buying"), new(new("buy", null, Buying), true, "test.buying"), new(new("write"), true, "test.buying") })
            Assert.ThrowsAny<Exception>(() => RunSections.Security.Resolve(definition, new AgentRunConfig { Security = new() { PermissionOverrides = [.. definition.PermissionOverrides, looser] } }));
        // One that only requires permission again leaves the definition's policy in charge.
        var again = RunSections.Security.Resolve(definition, new AgentRunConfig { Security = new() { PermissionOverrides = [.. definition.PermissionOverrides, new(new("buy", null, Buying), true)] } });
        Assert.Equal("test.nothing", PermissionOverrideRegistry.ResolvePolicy(again.PermissionOverrides, new("buy", null, Buying)));
    }

    [Fact]
    public async Task The_hosts_settings_count()
    {
        await using (var call = await Call.Create(new AgentConfig { Security = new() { Approval = AgentApprovalPolicy.AutoApprove } }))
        {
            Assert.Equal(PermissionGrantSource.HostAutoApprove, (await call.AskAsync(50)).Source);
            Assert.False((await call.AskAsync(5000)).Allowed, "the policy's no is no question");
        }
        await using (var call = await Call.Create(mode: AuthorizationMode.Bypass))
            Assert.Equal(new PermissionReply(true, PermissionGrantSource.HostBypass), await call.AskAsync(5000));
    }

    [Fact]
    public async Task A_question_that_nothing_is_left_of_is_taken_back()
    {
        await using var call = await Call.Create();
        using var gone = new CancellationTokenSource();
        call.Answer = _ => { gone.Cancel(); return null; };
        var reply = await call.Context.AskPermissionAsync(Buying, Call.Matter(50, "books"), gone.Token);
        Assert.Equal((false, PermissionGrantSource.Cancelled), (reply.Allowed, reply.Source));
        Assert.Equal(PermissionGrantSource.Cancelled, Assert.Single((await call.JournalAsync()).OfType<PermissionResolvedEvent>()).DecisionSource);
    }

    [Fact]
    public async Task It_has_to_be_declared_and_to_have_a_gate()
    {
        await using var call = await Call.Create();
        Assert.Contains("PermissionNotDeclared", (await Assert.ThrowsAsync<InvalidOperationException>(async () => await call.Context.AskPermissionAsync("shop/selling", Call.Matter(1, "x")))).Message);
        Assert.Contains("PermissionMiddlewareMissing", (await Assert.ThrowsAsync<InvalidOperationException>(async () => await call.Next(gate: false).AskPermissionAsync(Buying, Call.Matter(1, "x")))).Message);
    }

    [PermissionPolicyDefinition("test.buying", SemanticVersion = "1")]
    private sealed class BuyingPolicy : IPermissionPolicy, IValidatedPermissionRulePolicy
    {
        public ValueTask<PermissionPolicyResult> EvaluateAsync(PreparedPermissionInput input, PermissionEvaluationContext context, CancellationToken cancellationToken)
        {
            var (amount, shop) = (input.GetRequiredValue("amount").GetInt32(), input.GetRequiredString("shop"));
            return ValueTask.FromResult<PermissionPolicyResult>(amount < 10 ? new() { Outcome = new PermissionAllow() } : amount > 1000 ? new() { Outcome = new PermissionDeny("Too much.") } : new()
            {
                Outcome = new PermissionAsk($"Pay {amount} at {shop}?", PermissionRisk.High, null,
                    [new("allow_once", "Allow once", PermissionDecisionKind.Allow), new("allow_always", $"Always at {shop}", PermissionDecisionKind.Allow), new("deny_once", "Deny", PermissionDecisionKind.Deny)]),
                PersistenceByChoice = new Dictionary<string, PermissionPersistenceProposal>
                    { ["allow_always"] = new() { Kind = PermissionPersistenceKind.ValidatedRule, RuleTypeId = "test.shop", CanonicalRule = JsonSerializer.SerializeToElement(shop) } },
            });
        }

        public bool MatchesStoredDecision(PreparedPermissionInput input, PermissionEvaluationContext context, PermissionDecisionRecord record) => record.CanonicalRule?.GetString() == input.GetRequiredString("shop");
    }

    [PermissionPolicyDefinition("test.nothing", SemanticVersion = "1")]
    private sealed class NothingPolicy : IPermissionPolicy
    {
        public ValueTask<PermissionPolicyResult> EvaluateAsync(PreparedPermissionInput input, PermissionEvaluationContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new PermissionPolicyResult { Outcome = new PermissionDeny("Nothing is bought.") });
    }

    private sealed class Call : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private Task _answers = Task.CompletedTask;
        public required ISessionStore Store { get; init; }
        public required HPD.Agent.Session Session { get; init; }
        public required EventCoordinator Events { get; init; }
        public required PermissionDecider Decider { get; init; }
        public required AIFunction Function { get; init; }
        public required AgentContext Agent { get; init; }
        public FunctionExecutionContext Context { get; private set; } = null!;
        public List<PermissionRequestEvent> Questions { get; } = [];
        public Func<PermissionRequestEvent, PermissionResponseEvent?>? Answer { get; set; }

        public static JsonElement Matter(int amount, string shop) => JsonDocument.Parse($$"""{"amount":{{amount}},"shop":"{{shop}}"}""").RootElement.Clone();

        public ValueTask<PermissionReply> AskAsync(int amount, string shop = "books") => Context.AskPermissionAsync(Buying, Matter(amount, shop), _stop.Token);

        public FunctionExecutionContext Next(bool gate = true)
        {
            var before = Agent.AsBeforeFunction(Function, "call", new Dictionary<string, object?>(), new());
            before.Decider = gate ? Decider : null;
            return FunctionExecutionContext.CreateChild(before, new()
            {
                Function = Function, CallId = "call", Arguments = new Dictionary<string, object?>(), State = before.Analyze(static state => state), EventCoordinator = Events,
            }, new("invocation", "run", null, "call", "group", 0));
        }

        public static async Task<Call> Create(AgentConfig? config = null, string? agentId = "buyer", AuthorizationMode mode = AuthorizationMode.Enforce)
        {
            Assert.True(AgentEventCompositionHost.TryComposeRegisteredModules(out var composition));
            var store = new InMemorySessionStore(composition.Codec);
            var session = new HPD.Agent.Session(Guid.NewGuid().ToString()) { Store = store };
            var thread = session.CreateThread("main");
            await store.SaveSessionAsync(session);
            await store.SaveInitialThreadAsync(session.Id, thread);
            var events = new EventCoordinator();
            var call = new Call
            {
                Store = store, Session = session, Events = events,
                Agent = new("buyer", AgentLoopState.Initial([], "run", "buyer"), events, session, thread, CancellationToken.None, new AgentEventPublisher(store, events), services: new NoServices(),
                    agentId: agentId, config: config),
                Decider = new(new PermissionDescriptorCatalog(
                [
                    new() { DescriptorId = "test.buying", SemanticVersion = "1", PolicyFactory = static _ => new BuyingPolicy() },
                    new() { DescriptorId = "test.nothing", SemanticVersion = "1", PolicyFactory = static _ => new NothingPolicy() },
                ]), mode),
                Function = HPDAIFunctionFactory.Create((_, _, _) => Task.FromResult<object?>("ok"), new()
                {
                    Name = "buy", SchemaProvider = () => JsonDocument.Parse("""{"type":"object","properties":{},"additionalProperties":false}""").RootElement.Clone(),
                    AskedPermissions = [new() { RequiresPermission = true, Authority = Buying, PolicyDescriptorId = "test.buying", Source = PermissionDeclarationSource.FunctionAttribute }],
                }),
            };
            call.Context = call.Next();
            var inbox = events.CreateInbox<PermissionRequestEvent>();
            call._answers = Task.Run(async () =>
            {
                await using var _ = inbox;
                await foreach (var request in inbox.Reader.ReadAllAsync(call._stop.Token))
                {
                    call.Questions.Add(request);
                    if (call.Answer?.Invoke(request) is { } answer) events.Respond(answer);
                }
            });
            return call;
        }

        public async Task<List<AgentEvent>> JournalAsync()
        {
            var key = new ThreadKey(Session.Id, "main");
            var head = (await Store.GetThreadEventHeadAsync(key))!;
            List<AgentEvent> all = [];
            await foreach (var batch in Store.ReadThreadEventsAsync(key, new ThreadEventReadRequest(ThreadJournalCursor.Start, head.ThreadSequenceNumber))) all.AddRange(batch.Events);
            return all;
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try { await _answers; } catch (OperationCanceledException) { }
            Events.Dispose();
        }
    }

    private sealed class NoServices : IServiceProvider { public object? GetService(Type type) => null; }
}
