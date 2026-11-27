namespace HPD.Agent.Hosting.Lifecycle;

/// <summary>
/// Re-encodes authoritative hosted control state when a hard compaction replaces a journal.
/// </summary>
public sealed class HostedThreadJournalRebaseSeedProvider : IThreadJournalRebaseSeedProvider
{
    private readonly HPDAgentHost _host;

    public HostedThreadJournalRebaseSeedProvider(HPDAgentHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public async ValueTask<IReadOnlyList<AgentEvent>> CreateSeedEventsAsync(
        ThreadKey thread,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var active = await HostedThreadExecutions.FindActiveAsync(
                _host.Store, thread.SessionId, thread.ThreadId, cancellationToken)
            .ConfigureAwait(false);
        if (active is null)
            return [];

        var events = new List<AgentEvent>
        {
            new ThreadExecutionStartedEvent(active.ThreadExecutionId, active.AgentId, active.StartedAt)
            {
                SessionId = thread.SessionId,
                ThreadId = thread.ThreadId
            }
        };

        var journal = await _host.Store.CollectThreadEventsAsync(thread, cancellationToken)
            .ConfigureAwait(false) ?? [];
        events.AddRange(AgentRequestProjector
            .ProjectPending(journal, active.ThreadExecutionId)
            .Select(evt => evt with
            {
                EventId = Guid.NewGuid().ToString("N"),
                ThreadSequenceNumber = 0,
                SessionId = thread.SessionId,
                ThreadId = thread.ThreadId,
                Timestamp = DateTimeOffset.UtcNow
            }));

        return events;
    }
}
