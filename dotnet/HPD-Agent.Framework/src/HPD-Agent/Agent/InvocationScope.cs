namespace HPD.Agent;

/// <summary>
/// Thrown when an admission or completion hook synchronously awaits a child invocation that needs the
/// serialized lane the hook is itself running in. The child could never start, so the call is rejected
/// instead of deadlocking.
/// </summary>
public sealed class InvocationLaneReentryException : InvalidOperationException
{
    /// <summary>Stable diagnostic code of this rejection.</summary>
    public const string ReentryCode = "invocation_lane_reentry";

    internal InvocationLaneReentryException()
        : base($"{ReentryCode}: an admission or completion hook awaited a child invocation that needs the " +
               "invocation lane the hook is running in. Submit child work from a function body, " +
               "not from inside an admission or completion hook.")
    {
    }

    /// <summary>Stable diagnostic code, <see cref="ReentryCode"/>.</summary>
    public string Code => ReentryCode;
}

/// <summary>
/// The invocation scope of one <see cref="Middleware.AgentContext"/>. It owns
/// (1) the serialized lane that every admission and completion phase sharing the context runs through, across
/// groups, outer calls and sibling plans, and (2) the one body-execution budget for the scope.
/// </summary>
/// <remarks>
/// The lane is released before bodies run, so bodies stay concurrent and a slow body never holds it. Hold
/// ownership flows on an <see cref="AsyncLocal{T}"/>: a phase that starts a child invocation on the same
/// logical flow while the lane is held is rejected with <see cref="InvocationLaneReentryException"/>.
/// A body that submits nested work lends its permit for the duration, so orchestration never holds a
/// permit its children need and progress at concurrency one is guaranteed.
/// </remarks>
internal sealed class InvocationScope
{
    private readonly SemaphoreSlim _lane = new(1, 1);
    private readonly SemaphoreSlim _budget;
    private readonly AsyncLocal<LaneHold?> _laneHold = new();
    private readonly AsyncLocal<BodyPermit?> _bodyPermit = new();
    private readonly Dictionary<InvocationCatalog, int> _activeCatalogs = new();

    public InvocationScope(int maxConcurrentBodies)
    {
        MaxConcurrentBodies = Math.Max(1, maxConcurrentBodies);
        _budget = new SemaphoreSlim(MaxConcurrentBodies, MaxConcurrentBodies);
    }

    /// <summary>Size of the body-execution budget.</summary>
    public int MaxConcurrentBodies { get; }

    /// <summary>Body permits not currently held.</summary>
    internal int AvailableBodyPermits => _budget.CurrentCount;

    /// <summary>True while some phase holds the lane.</summary>
    internal bool IsLaneHeld => _lane.CurrentCount == 0;

    /// <summary>
    /// Runs one admission or completion phase serialized with every other phase of this scope.
    /// </summary>
    /// <exception cref="InvocationLaneReentryException">The caller is itself inside a phase of this scope.</exception>
    public async ValueTask<T> RunInLaneAsync<T>(Func<Task<T>> phase, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(phase);
        if (_laneHold.Value is { Active: true })
            throw new InvocationLaneReentryException();

        await _lane.WaitAsync(cancellationToken).ConfigureAwait(false);
        var hold = new LaneHold();
        _laneHold.Value = hold;
        try
        {
            return await phase().ConfigureAwait(false);
        }
        finally
        {
            hold.Active = false;
            _laneHold.Value = null;
            _lane.Release();
        }
    }

    /// <summary>Runs one body under the scope's budget. The lane is never held here.</summary>
    public async Task<T> RunBodyAsync<T>(Func<Task<T>> body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        await _budget.WaitAsync(cancellationToken).ConfigureAwait(false);
        var permit = new BodyPermit(_budget);
        var prior = _bodyPermit.Value;
        _bodyPermit.Value = permit;
        try
        {
            return await body().ConfigureAwait(false);
        }
        finally
        {
            _bodyPermit.Value = prior;
            permit.ReleaseIfHeld();
        }
    }

    /// <summary>
    /// When the caller is a body of this scope, gives its permit back until the returned loan is disposed,
    /// so nested work submitted by the body can run. Returns null for any other caller.
    /// </summary>
    public async ValueTask<PermitLoan?> LendBodyPermitAsync()
    {
        var permit = _bodyPermit.Value;
        if (permit is null) return null;
        await permit.LendAsync().ConfigureAwait(false);
        return new PermitLoan(permit);
    }

    /// <summary>Tracks a captured catalog as live for the duration of a group submission.</summary>
    internal IDisposable TrackCatalog(InvocationCatalog catalog)
    {
        lock (_activeCatalogs)
            _activeCatalogs[catalog] = _activeCatalogs.GetValueOrDefault(catalog) + 1;
        return new CatalogTracking(this, catalog);
    }

    /// <summary>
    /// Revocation hook: names whose functions left the catalog. Every catalog captured by a submission that is still
    /// running is revoked for them, so a prepared call for such a name fails with <c>catalog_revoked</c> instead of running.
    /// </summary>
    internal void RevokeCatalogEntries(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var list = names.ToArray();
        InvocationCatalog[] live;
        lock (_activeCatalogs) live = [.. _activeCatalogs.Keys];
        foreach (var catalog in live)
            catalog.Revoke(list);
    }

    private sealed class CatalogTracking(InvocationScope scope, InvocationCatalog catalog) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (scope._activeCatalogs)
            {
                var count = scope._activeCatalogs.GetValueOrDefault(catalog) - 1;
                if (count <= 0) scope._activeCatalogs.Remove(catalog);
                else scope._activeCatalogs[catalog] = count;
            }
        }
    }

    private sealed class LaneHold
    {
        public volatile bool Active = true;
    }

    internal sealed class PermitLoan : IAsyncDisposable
    {
        private readonly BodyPermit _permit;
        private int _returned;

        internal PermitLoan(BodyPermit permit) => _permit = permit;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _returned, 1) == 0)
                await _permit.ReturnAsync().ConfigureAwait(false);
        }
    }

    internal sealed class BodyPermit
    {
        private readonly SemaphoreSlim _budget;
        private readonly SemaphoreSlim _transition = new(1, 1);
        private bool _held = true;
        private int _lent;

        public BodyPermit(SemaphoreSlim budget) => _budget = budget;

        public async ValueTask LendAsync()
        {
            await _transition.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_lent++ == 0 && _held)
                {
                    _held = false;
                    _budget.Release();
                }
            }
            finally { _transition.Release(); }
        }

        public async ValueTask ReturnAsync()
        {
            await _transition.WaitAsync().ConfigureAwait(false);
            try
            {
                if (--_lent == 0 && !_held)
                {
                    // Waits for a free permit; nothing is held while waiting, so the wait cannot block progress.
                    await _budget.WaitAsync().ConfigureAwait(false);
                    _held = true;
                }
            }
            finally { _transition.Release(); }
        }

        public void ReleaseIfHeld()
        {
            if (_held)
            {
                _held = false;
                _budget.Release();
            }
        }
    }
}
