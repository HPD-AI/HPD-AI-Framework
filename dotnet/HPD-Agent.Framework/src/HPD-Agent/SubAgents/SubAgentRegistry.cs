using System.Text.Json.Serialization;

namespace HPD.Agent;

/// <summary>Identifies one child using vocabulary local to its controlling parent thread.</summary>
public readonly record struct SubAgentLocalId
{
    /// <summary>Creates a validated parent-local child identifier.</summary>
    [JsonConstructor]
    public SubAgentLocalId(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        Value = value;
    }

    /// <summary>Gets the opaque model-facing value.</summary>
    public string Value { get; }

    /// <inheritdoc />
    public override string ToString() => Value;
}

/// <summary>Describes the concrete topology selected when a child was created.</summary>
public enum SubAgentCreationContext
{
    /// <summary>The child starts from a durable textual handoff of parent context.</summary>
    Handoff,
    /// <summary>The child is empty and shares its parent's session.</summary>
    Fresh,
    /// <summary>The child is empty in a dedicated session.</summary>
    Isolated
}

/// <summary>One canonical entry in a parent thread's durable child registry.</summary>
public sealed record SubAgentChildReference
{
    /// <summary>Gets the stable parent-local identifier.</summary>
    public required SubAgentLocalId LocalId { get; init; }
    /// <summary>Gets the declared role discriminator.</summary>
    public required string RoleName { get; init; }
    /// <summary>Gets the capability that created the child.</summary>
    public required CapabilityId CapabilityId { get; init; }
    /// <summary>Gets the child's durable agent definition identifier.</summary>
    public required string ChildAgentId { get; init; }
    /// <summary>Gets the exact executable child route.</summary>
    public required ThreadKey ChildThread { get; init; }
    /// <summary>Gets the resolved creation topology.</summary>
    public required SubAgentCreationContext CreationContext { get; init; }
    /// <summary>Gets the semantic invocation that created the child.</summary>
    public required string CreationInvocationId { get; init; }
    /// <summary>Gets the parent tool-call idempotency key.</summary>
    public required string ParentToolCallId { get; init; }
    /// <summary>Gets the durable creation time.</summary>
    public required DateTimeOffset CreatedAt { get; init; }
}

/// <summary>Immutable projection of a parent thread's child registry at one journal cursor.</summary>
/// <param name="Parent">The parent thread whose history names the children.</param>
/// <param name="Cursor">The journal position the projection was read at.</param>
/// <param name="Children">The children by the parent's local id.</param>
internal sealed record SubAgentChildRegistryProjection(
    ThreadKey Parent,
    ThreadJournalCursor Cursor,
    IReadOnlyDictionary<SubAgentLocalId, SubAgentChildReference> Children);

/// <summary>Durably registers one child route under its parent-local identifier.</summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("SUBAGENT_CHILD_REGISTERED")]
public sealed record SubAgentChildRegisteredEvent(SubAgentChildReference Child) : AgentEvent;

/// <summary>Projects and conditionally mutates a parent-local registry using its canonical thread journal.</summary>
internal sealed class SubAgentChildRegistry
{
    private readonly ISessionStore _store;

    internal ISessionStore Store => _store;

    /// <summary>Creates a registry over the supplied durable session store.</summary>
    public SubAgentChildRegistry(ISessionStore store) =>
        _store = store ?? throw new ArgumentNullException(nameof(store));

    /// <summary>Projects registry state through the exact requested cursor.</summary>
    public async ValueTask<SubAgentChildRegistryProjection> ProjectAsync(
        ThreadKey parent,
        ThreadJournalCursor? through = null,
        CancellationToken cancellationToken = default)
    {
        var head = await _store.GetThreadEventHeadAsync(parent, cancellationToken).ConfigureAwait(false);
        if (head is null)
            throw new InvalidOperationException($"Parent thread '{parent.ThreadId}' does not exist.");
        var limit = through ?? head.Cursor;
        if (limit.SequenceNumber > head.ThreadSequenceNumber)
            throw new ThreadCursorConflictException(parent, limit, head.Cursor);

        // A parent's history names its children; a fork's copy names the children created before the fork point.
        var children = new Dictionary<SubAgentLocalId, SubAgentChildReference>();
        await foreach (var batch in _store.ReadThreadEventsAsync(
            parent,
            new ThreadEventReadRequest(ThreadJournalCursor.Start, limit.SequenceNumber),
            cancellationToken).ConfigureAwait(false))
        {
            foreach (var registered in batch.Events.OfType<SubAgentChildRegisteredEvent>())
                children[registered.Child.LocalId] = registered.Child;
        }
        return new(parent, limit, children);
    }

    /// <summary>Registers one child idempotently by parent tool call and capability.</summary>
    public async ValueTask<SubAgentChildReference> RegisterAsync(
        ThreadKey parent,
        SubAgentChildReference child,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(child);
        // The parent journal is also advanced by the active agent turn. Yield between
        // optimistic retries so registration can acquire a gap instead of repeatedly
        // racing the same publisher continuation.
        for (var attempt = 0; attempt < 32; attempt++)
        {
            var projection = await ProjectAsync(parent, cancellationToken: cancellationToken).ConfigureAwait(false);
            var replay = projection.Children.Values.FirstOrDefault(existing =>
                string.Equals(existing.ParentToolCallId, child.ParentToolCallId, StringComparison.Ordinal) &&
                existing.CapabilityId == child.CapabilityId);
            if (replay is not null) return replay;
            if (projection.Children.ContainsKey(child.LocalId))
                throw new InvalidOperationException("subagent_creation_conflict");

            var scoped = new SubAgentChildRegisteredEvent(child)
            {
                SessionId = parent.SessionId,
                ThreadId = parent.ThreadId
            };
            try
            {
                await _store.AppendThreadEventsAsync(
                    parent,
                    [scoped],
                    new ThreadAppendCondition(projection.Cursor),
                    cancellationToken).ConfigureAwait(false);
                return child;
            }
            catch (ThreadAppendConflictException)
            {
                if (attempt == 31) break;
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(1 << Math.Min(attempt, 5), 32)), cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        throw new InvalidOperationException("subagent_creation_conflict");
    }
}
