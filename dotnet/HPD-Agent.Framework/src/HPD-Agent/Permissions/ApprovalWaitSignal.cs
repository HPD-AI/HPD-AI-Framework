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
    private ImmutableDictionary<string, ImmutableList<Watching>> _watchers =
        ImmutableDictionary<string, ImmutableList<Watching>>.Empty.WithComparers(StringComparer.Ordinal);

    internal sealed record Watching(Func<bool, ValueTask> Changed, CancellationToken Ended, Func<string, ValueTask>? BodyStarting = null, Action<string, bool>? CallWaiting = null);

    /// <summary>
    /// Starts telling <paramref name="changed"/> (<c>true</c>: a wait started, <c>false</c>: one ended) about the calls of plan
    /// <paramref name="planId"/>. <paramref name="ended"/> is cancelled when the plan stops waiting (it ended): the request a call
    /// of the plan still has pending is cancelled with it (<see cref="Wait.Token"/>). <paramref name="callWaiting"/> (call id, <c>true</c>:
    /// the call waits) names the call that waits; a wait the plan's end cancelled is not reported as over, so the plan can say that the call
    /// was cut while it waited.
    /// </summary>
    public IDisposable Watch(string planId, Func<bool, ValueTask> changed, CancellationToken ended = default, Func<string, ValueTask>? bodyStarting = null, Action<string, bool>? callWaiting = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(planId);
        ArgumentNullException.ThrowIfNull(changed);
        var watching = new Watching(changed, ended, bodyStarting, callWaiting);
        lock (_gate)
            _watchers = _watchers.SetItem(planId, _watchers.GetValueOrDefault(planId, []).Add(watching));
        return new Watcher(this, planId, watching);
    }

    /// <summary>Marks the start of a wait of a call of <paramref name="planId"/>; disposing the result marks its end (approved, denied, cancelled or failed).</summary>
    public async ValueTask<Wait?> EnterAsync(string? planId, string? callId = null)
    {
        if (planId is null || !_watchers.TryGetValue(planId, out var watching))
            return null;
        foreach (var watch in watching)
        {
            if (callId is not null) watch.CallWaiting?.Invoke(callId, true);
            await watch.Changed(true).ConfigureAwait(false);
        }
        return new Wait(watching, callId);
    }

    /// <summary>
    /// Tells the plan that the body of one of its calls is about to run: from here on its effect may have happened. Awaited before the body,
    /// so a plan that records it durably has it on disk before the effect can exist. Called by the execution core for a call that carries a
    /// plan link; a call of no plan, or of a plan nobody watches, costs one dictionary lookup.
    /// </summary>
    public async ValueTask BodyStartingAsync(string? planId, string callId)
    {
        if (planId is null || !_watchers.TryGetValue(planId, out var watching))
            return;
        foreach (var watch in watching)
        {
            if (watch.BodyStarting is { } starting)
                await starting(callId).ConfigureAwait(false);
        }
    }

    /// <summary>One open wait; <see cref="Token"/> is cancelled when a plan that watches it ended.</summary>
    public sealed class Wait : IAsyncDisposable
    {
        private readonly ImmutableList<Watching> _watching;
        private readonly CancellationTokenSource? _linked;
        private readonly string? _callId;

        internal Wait(ImmutableList<Watching> watching, string? callId)
        {
            _watching = watching;
            _callId = callId;
            var tokens = watching.Select(static watching => watching.Ended).Where(static token => token.CanBeCanceled).ToArray();
            if (tokens.Length > 1)
                _linked = CancellationTokenSource.CreateLinkedTokenSource(tokens);
            Token = _linked?.Token ?? (tokens.Length == 1 ? tokens[0] : CancellationToken.None);
        }

        public CancellationToken Token { get; }

        public async ValueTask DisposeAsync()
        {
            var endedWithPlan = Token.IsCancellationRequested;
            _linked?.Dispose();
            foreach (var watch in _watching)
            {
                if (_callId is not null && !endedWithPlan) watch.CallWaiting?.Invoke(_callId, false);
                await watch.Changed(false).ConfigureAwait(false);
            }
        }
    }

    private sealed class Watcher(ApprovalWaitSignal owner, string planId, Watching changed) : IDisposable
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
