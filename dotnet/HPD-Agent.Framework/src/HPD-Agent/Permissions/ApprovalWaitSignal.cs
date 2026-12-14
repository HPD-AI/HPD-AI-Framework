using System.Collections.Immutable;

namespace HPD.Agent.Permissions;

/// <summary>
/// Tells the owner of a plan (ToolGraph) that one of the plan's calls is waiting for an approval, and when it stops waiting.
/// One per <see cref="AgentContext"/> (a turn's, or the operation-owned fork of a background call), keyed by plan id.
/// <see cref="PermissionMiddleware"/> brackets the request it raises with <see cref="EnterAsync"/>; nothing else raises it, and a
/// call of no plan, or of a plan nobody watches, costs one dictionary lookup.
/// </summary>
internal sealed class ApprovalWaitSignal
{
    private readonly object _gate = new();
    private ImmutableDictionary<string, ImmutableList<Func<bool, ValueTask>>> _watchers =
        ImmutableDictionary<string, ImmutableList<Func<bool, ValueTask>>>.Empty.WithComparers(StringComparer.Ordinal);

    /// <summary>Starts telling <paramref name="changed"/> (<c>true</c>: a wait started, <c>false</c>: one ended) about the calls of plan <paramref name="planId"/>.</summary>
    public IDisposable Watch(string planId, Func<bool, ValueTask> changed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(planId);
        ArgumentNullException.ThrowIfNull(changed);
        lock (_gate)
            _watchers = _watchers.SetItem(planId, _watchers.GetValueOrDefault(planId, []).Add(changed));
        return new Watcher(this, planId, changed);
    }

    /// <summary>Marks the start of a wait of a call of <paramref name="planId"/>; disposing the result marks its end (approved, denied, cancelled or failed).</summary>
    public async ValueTask<IAsyncDisposable?> EnterAsync(string? planId)
    {
        if (planId is null || !_watchers.TryGetValue(planId, out var watching))
            return null;
        foreach (var changed in watching)
            await changed(true).ConfigureAwait(false);
        return new Wait(watching);
    }

    private sealed class Wait(ImmutableList<Func<bool, ValueTask>> watching) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            foreach (var changed in watching)
                await changed(false).ConfigureAwait(false);
        }
    }

    private sealed class Watcher(ApprovalWaitSignal owner, string planId, Func<bool, ValueTask> changed) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate)
            {
                if (!owner._watchers.TryGetValue(planId, out var list)) return;
                list = list.Remove(changed);
                owner._watchers = list.IsEmpty ? owner._watchers.Remove(planId) : owner._watchers.SetItem(planId, list);
            }
        }
    }
}
