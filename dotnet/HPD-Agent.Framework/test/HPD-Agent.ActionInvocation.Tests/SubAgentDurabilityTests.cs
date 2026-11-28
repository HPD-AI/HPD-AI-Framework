using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using HPD.Agent;
using HPD.Agent.Serialization;

namespace HPD.Agent.ActionInvocation.Tests;

public sealed class SubAgentDurabilityTests
{

    [Fact]
    public void GeneratedRoleBinderCreatesTypedProjectionAndRejectsUnknownProperties()
    {
        using var valid = JsonDocument.Parse("""{"input":"inspect","context":"fresh"}""");
        var result = SubAgentGeneratedBranchBinder.Bind(valid.RootElement, allowContext: true);
        var bound = Assert.IsType<BoundSubAgentStartAction>(result.Value);
        Assert.Equal("inspect", bound.Input);
        Assert.Equal("fresh", bound.Context);

        using var invalid = JsonDocument.Parse("""{"input":"inspect","extra":true}""");
        Assert.ThrowsAny<Exception>(() => SubAgentGeneratedBranchBinder.Bind(invalid.RootElement, allowContext: false));
    }

    [Fact]
    public void AotContextsContainNewSubAgentAndForkResults()
    {
        Assert.NotNull(HPDJsonContext.Default.GetTypeInfo(typeof(SubAgentOperationResult)));
        Assert.NotNull(HPDJsonContext.Default.GetTypeInfo(typeof(ThreadForkResult)));
        Assert.NotNull(AgentEventJsonContext.Default.GetTypeInfo(typeof(ThreadForkOperationRecord)));
    }

    [Fact]
    public async Task PreparedSessionCreationIsConditionalAndIdempotent()
    {
        var store = new InMemorySessionStore(CoreAgentEventComposition.Instance.Codec);
        var source = new ThreadKey("source-session", "source-thread");
        var preparation = new SessionPreparationDescriptor("operation", source, "fingerprint");
        var session = new Session("isolated") { Preparation = preparation };

        Assert.Equal(SessionPreparationResult.Created, await store.TryPrepareSessionAsync(session));
        Assert.Equal(SessionPreparationResult.ExistingOwned,
            await store.TryPrepareSessionAsync(new Session("isolated") { Preparation = preparation }));
        Assert.Equal(SessionPreparationResult.Conflict,
            await store.TryPrepareSessionAsync(new Session("isolated")
            {
                Preparation = preparation with { OperationId = "other" }
            }));
        Assert.Null(await store.LoadSessionAsync("isolated"));
    }

    [Fact]
    public async Task ForkOperationRoundTripsItsAuthoritativeFingerprint()
    {
        var store = new InMemorySessionStore(CoreAgentEventComposition.Instance.Codec);
        var source = new ThreadKey("session", "source");
        await CreateThreadAsync(store, source);
        var operationStore = new JournalThreadForkOperationStore(store, source);
        var operation = new ThreadForkOperationRecord
        {
            OperationId = "fork-1",
            Source = source,
            Target = new ThreadKey("session", "target"),
            SourceBoundary = new ThreadJournalCursor(1),
            RequestFingerprint = "ABC",
            Status = ThreadForkOperationStatus.Prepared,
            Revision = 1
        };
        await operationStore.WriteThreadForkOperationAsync(operation, new ThreadForkOperationWriteCondition(0));

        var replay = await operationStore.GetThreadForkOperationAsync("fork-1");
        Assert.Equal("ABC", replay!.RequestFingerprint);
        Assert.Equal(operation.Target, replay.Target);
    }

    [Fact]
    public async Task ForkOperationRejectsTerminalAndOutOfOrderTransitions()
    {
        var store = new InMemorySessionStore(CoreAgentEventComposition.Instance.Codec);
        var source = new ThreadKey("session", "source");
        await CreateThreadAsync(store, source);
        var operationStore = new JournalThreadForkOperationStore(store, source);
        var prepared = CreateForkOperation(source, "fork-transitions");
        await operationStore.WriteThreadForkOperationAsync(prepared, new ThreadForkOperationWriteCondition(0));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await operationStore.WriteThreadForkOperationAsync(
                prepared with { Status = ThreadForkOperationStatus.Committed, Revision = 2 },
                new ThreadForkOperationWriteCondition(1)));
        var aborted = prepared with { Status = ThreadForkOperationStatus.Aborted, Revision = 2 };
        await operationStore.WriteThreadForkOperationAsync(aborted, new ThreadForkOperationWriteCondition(1));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await operationStore.WriteThreadForkOperationAsync(
                aborted with { Status = ThreadForkOperationStatus.Committed, Revision = 3 },
                new ThreadForkOperationWriteCondition(2)));
    }

    [Fact]
    public async Task CreationOrdinalContinuesFromDurableRegistryAfterReceiptRetention()
    {
        var store = new InMemorySessionStore(CoreAgentEventComposition.Instance.Codec);
        var parent = new ThreadKey("session", "parent");
        await CreateThreadAsync(store, parent);
        await new SubAgentChildRegistry(store).RegisterAsync(parent, new SubAgentChildReference
        {
            LocalId = new SubAgentLocalId("reviewer-129"),
            RoleName = "reviewer",
            CapabilityId = CapabilityId.Create("test:old-role"),
            ChildAgentId = "reviewer-agent",
            ChildThread = new ThreadKey("session", "old-child"),
            CreationContext = SubAgentCreationContext.Fresh,
            CreationInvocationId = "old-invocation",
            ParentToolCallId = "old-call",
            CreatedAt = DateTimeOffset.UtcNow
        });

        var reservation = await new JournalSubAgentCreationStore(store).TryReserveSubAgentCreationAsync(
            new SubAgentCreationKey(parent, "new-call", CapabilityId.Create("test:new-role")),
            new SubAgentCreationRequest
            {
                RoleName = "reviewer",
                ChildAgentId = "reviewer-agent",
                Context = SubAgentCreationContext.Fresh,
                InputFingerprint = "ABC"
            });

        Assert.Equal("reviewer-130", reservation.Record.LocalId.Value);
    }

    [Fact]
    public async Task ForkCopiesTheChildrenItsHistoryNamesAsData()
    {
        var store = new InMemorySessionStore(CoreAgentEventComposition.Instance.Codec);
        var parent = new ThreadKey("session", "parent");
        await CreateThreadAsync(store, parent);
        var child = new SubAgentChildReference
        {
            LocalId = new SubAgentLocalId("reviewer-1"),
            RoleName = "reviewer",
            CapabilityId = CapabilityId.Create("test:reviewer"),
            ChildAgentId = "reviewer-agent",
            ChildThread = new ThreadKey("session", "child"),
            CreationContext = SubAgentCreationContext.Fresh,
            CreationInvocationId = "invocation",
            ParentToolCallId = "call",
            CreatedAt = DateTimeOffset.UtcNow
        };
        await new SubAgentChildRegistry(store).RegisterAsync(parent, child);

        // The registry is ordinary history: any thread that holds the event names the same child.
        var copy = new ThreadKey("session", "copy");
        var registered = (await store.CollectThreadEventsAsync(parent))!.OfType<SubAgentChildRegisteredEvent>().Single();
        await store.AppendThreadEventsAsync(copy,
        [
            new ThreadCreatedEvent(null, null, null, null, DateTime.UtcNow) { SessionId = copy.SessionId, ThreadId = copy.ThreadId },
            registered with { SessionId = copy.SessionId, ThreadId = copy.ThreadId }
        ], new ThreadAppendCondition(ThreadJournalCursor.Start));

        var projection = await new SubAgentChildRegistry(store).ProjectAsync(copy);
        Assert.Equal(child.ChildThread, Assert.Single(projection.Children).Value.ChildThread);
    }

    private static async Task CreateThreadAsync(ISessionStore store, ThreadKey key) =>
        _ = await store.AppendThreadEventsAsync(
            key,
            [new ThreadCreatedEvent(null, null, null, null, DateTime.UtcNow)
            {
                SessionId = key.SessionId,
                ThreadId = key.ThreadId
            }],
            new ThreadAppendCondition(ThreadJournalCursor.Start));

    private static ThreadForkOperationRecord CreateForkOperation(ThreadKey source, string operationId) => new()
    {
        OperationId = operationId,
        Source = source,
        Target = new ThreadKey(source.SessionId, $"{source.ThreadId}-target"),
        SourceBoundary = new ThreadJournalCursor(1),
        RequestFingerprint = "ABC",
        Status = ThreadForkOperationStatus.Prepared,
        Revision = 1
    };
}
