using System.Collections.Concurrent;
using System.Threading.Channels;
using HPD.Events;
using HPD.Events.Core;
using HPD.Graph.Abstractions.Events;
using HPD.Graph.Abstractions.Execution;

namespace HPD.Agent.ToolGraph;

/// <summary>
/// Collects why Graph skipped nodes: the journal says a node was skipped, the event says why (a condition, a dependency that
/// failed or was skipped, and which one).
/// </summary>
internal sealed class ToolGraphSkips : IAsyncDisposable
{
    private readonly EventCoordinator _events = new();
    private readonly EventInbox<GraphEvent> _inbox;
    private readonly Task _pump;
    private readonly ConcurrentDictionary<string, (SkipReason Reason, string? Dependency)> _skips = new(StringComparer.Ordinal);

    public ToolGraphSkips()
    {
        _inbox = _events.CreateInbox<GraphEvent>(new EventInboxOptions { Capacity = int.MaxValue, FullMode = BoundedChannelFullMode.Wait });
        _pump = Task.Run(async () =>
        {
            await foreach (var graphEvent in _inbox.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                // A node skipped for a failed ancestor is reported only as a completed node whose result is the skip.
                if (graphEvent is NodeSkippedEvent skipped)
                    _skips[skipped.NodeId] = (skipped.Code, skipped.Dependency);
                else if (graphEvent is NodeExecutionCompletedEvent { Result: NodeExecutionResult.Skipped skip } completed)
                    _skips[completed.NodeId] = (skip.Reason, skip.Dependency);
            }
        });
    }

    public IEventCoordinator Coordinator => _events;

    public (SkipReason Reason, string? Dependency)? Of(string nodeId) => _skips.TryGetValue(nodeId, out var skip) ? skip : null;

    /// <summary>Reads what is left and stops.</summary>
    public async ValueTask DisposeAsync()
    {
        await _inbox.DisposeAsync().ConfigureAwait(false);
        try
        {
            await _pump.ConfigureAwait(false);
        }
        finally
        {
            _events.Dispose();
        }
    }
}
