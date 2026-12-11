using HPD.Graph.Abstractions.Journal;

namespace HPD.Graph.Core.Journal;

/// <summary>
/// The journal of one running execution: what it recorded before (when resumed) and what it appends now. Appends are
/// serialized; a failed append fails the execution. Holds the execution's claim and renews it while the run lasts.
/// </summary>
internal sealed class GraphJournalWriter : IAsyncDisposable
{
    private readonly IGraphJournalStore _store;
    private readonly SemaphoreSlim _appending = new(1, 1);
    private readonly List<GraphJournalEntry> _entries = [];
    private readonly Dictionary<string, List<GraphJournalEntry>> _byPath = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lost = new();
    private readonly TimeSpan _lease;
    private GraphJournalClaim? _claim;
    private Task? _renewing;
    private CancellationTokenSource? _stopRenewing;

    private GraphJournalWriter(IGraphJournalStore store, string executionId, TimeSpan lease)
    {
        _store = store;
        ExecutionId = executionId;
        _lease = lease;
    }

    internal string ExecutionId { get; }

    /// <summary>How many entries were in the journal when this run opened it: entries before are replayed.</summary>
    internal long RecordedLength { get; private set; }

    internal long Length
    {
        get
        {
            lock (_entries)
                return _entries.Count;
        }
    }

    /// <summary>True until this run appends its first entry of its own work.</summary>
    internal bool Replaying { get; private set; }

    /// <summary>Cancelled when the claim is lost.</summary>
    internal CancellationToken ClaimLost => _lost.Token;

    internal bool IsClaimLost => _lost.IsCancellationRequested;

    internal ExecutionStartedEntry? Started { get; private set; }

    /// <summary>Claims the execution and reads what its journal holds.</summary>
    internal static async Task<GraphJournalWriter> OpenAsync(
        IGraphJournalStore store,
        string executionId,
        string owner,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        var writer = new GraphJournalWriter(store, executionId, lease);
        writer._claim = await store.ClaimAsync(executionId, owner, lease, cancellationToken).ConfigureAwait(false)
            ?? throw new GraphExecutionClaimedException(executionId);
        try
        {
            var recorded = await store.ReadAsync(executionId, 0, cancellationToken).ConfigureAwait(false);
            foreach (var entry in recorded)
                writer.Index(entry);
            writer.RecordedLength = recorded.Count;
            writer.Replaying = recorded.Count > 0;
            writer.Started = recorded.Count > 0 ? recorded[0] as ExecutionStartedEntry : null;
            writer.StartRenewing();
            return writer;
        }
        catch
        {
            await writer.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal IReadOnlyList<GraphJournalEntry> Entries
    {
        get
        {
            lock (_entries)
                return _entries.ToList();
        }
    }

    /// <summary>Entries recorded for a node path after <paramref name="after"/>, oldest first.</summary>
    internal IReadOnlyList<GraphJournalEntry> ForPath(string path, long after)
    {
        lock (_entries)
        {
            return _byPath.TryGetValue(path, out var entries)
                ? entries.Where(entry => entry.Sequence > after).ToList()
                : [];
        }
    }

    /// <summary>The latest entry of type <typeparamref name="T"/> for a node path in an iteration.</summary>
    internal T? Latest<T>(string path, int iteration, long after) where T : GraphJournalEntry =>
        ForPath(path, after).OfType<T>().LastOrDefault(entry => IterationOf(entry) == iteration);

    /// <summary>Appends entries; a failure fails the execution.</summary>
    internal async Task<long> AppendAsync(GraphJournalEntry entry, CancellationToken cancellationToken)
    {
        if (_lost.IsCancellationRequested)
            throw new GraphExecutionClaimLostException(ExecutionId);
        await _appending.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var sequence = Length;
            var stamped = entry with { Sequence = sequence, At = entry.At == default ? DateTimeOffset.UtcNow : entry.At };
            try
            {
                await _store.AppendAsync(ExecutionId, sequence, [stamped], CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                throw new GraphJournalAppendException(ExecutionId, exception);
            }

            Index(stamped);
            if (stamped is ExecutionStartedEntry started)
                Started = started;
            Replaying = false;
            return sequence;
        }
        finally
        {
            _appending.Release();
        }
    }

    private void Index(GraphJournalEntry entry)
    {
        lock (_entries)
        {
            _entries.Add(entry);
            if (PathOf(entry) is { } path)
            {
                if (!_byPath.TryGetValue(path, out var list))
                    _byPath[path] = list = [];
                list.Add(entry);
            }
        }
    }

    internal static string? PathOf(GraphJournalEntry entry) => entry switch
    {
        NodeStartedEntry started => started.NodePath,
        NodeSettledEntry settled => settled.NodePath,
        NodeSuspendedEntry suspended => suspended.NodePath,
        SuspensionAnsweredEntry answered => answered.NodePath,
        PollAttemptedEntry poll => poll.NodePath,
        EdgeTraversedEntry edge => EdgeKey(edge.GraphPath, edge.From, edge.To),
        _ => null
    };

    internal static string EdgeKey(string graphPath, string from, string to) => $"{graphPath}\u0001{from}\u0002{to}";

    private static int? IterationOf(GraphJournalEntry entry) => entry switch
    {
        NodeStartedEntry started => started.Iteration,
        NodeSettledEntry settled => settled.Iteration,
        NodeSuspendedEntry suspended => suspended.Iteration,
        PollAttemptedEntry poll => poll.Iteration,
        EdgeTraversedEntry edge => edge.Iteration,
        _ => null
    };

    private void StartRenewing()
    {
        _stopRenewing = new CancellationTokenSource();
        var stop = _stopRenewing.Token;
        var interval = TimeSpan.FromTicks(Math.Max(_lease.Ticks / 3, TimeSpan.FromMilliseconds(10).Ticks));
        _renewing = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(interval, stop).ConfigureAwait(false);
                    var renewed = await _store.RenewAsync(_claim!, _lease, stop).ConfigureAwait(false);
                    if (renewed is null)
                    {
                        _lost.Cancel();
                        return;
                    }

                    _claim = renewed;
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
                }
                catch
                {
                    // A store that cannot be reached for a moment is retried until the lease runs out.
                    if (_claim is { } claim && claim.ExpiresAt <= DateTimeOffset.UtcNow)
                    {
                        _lost.Cancel();
                        return;
                    }
                }
            }
        }, CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        if (_stopRenewing is { } stop)
        {
            stop.Cancel();
            if (_renewing is { } renewing)
            {
                try
                {
                    await renewing.ConfigureAwait(false);
                }
                catch
                {
                    // Renewal ends with the run.
                }
            }

            stop.Dispose();
        }

        if (_claim is { } claim && !_lost.IsCancellationRequested)
        {
            try
            {
                await _store.ReleaseAsync(claim, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // An unreleased claim expires with its lease.
            }
        }

        _lost.Dispose();
        _appending.Dispose();
    }
}
