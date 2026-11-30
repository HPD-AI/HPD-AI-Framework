using System.Threading.Channels;
using HPD.Events;
using HPD.Events.Core;
using HPD.Graph.Abstractions.Events;
using HPD.Graph.Abstractions.Execution;

namespace HPD.Agent.Workflows;

/// <summary>
/// Publishes a run's graph events on the runtime. The engine emits without waiting, which drops an event whenever a
/// bounded mailbox is full, so each run reads them from one of its own that never fills; publishing them to the
/// runtime then waits for slow readers as agent events do.
/// </summary>
internal sealed class GraphProgress : IAsyncDisposable
{
    private readonly EventCoordinator _events = new();
    private readonly EventInbox<GraphEvent> _inbox;
    private readonly Task _pump;

    public GraphProgress(Func<GraphEvent, ValueTask> publish)
    {
        _inbox = _events.CreateInbox<GraphEvent>(new EventInboxOptions
        {
            Capacity = int.MaxValue,
            FullMode = BoundedChannelFullMode.Wait
        });
        _pump = Task.Run(async () =>
        {
            await foreach (var evt in _inbox.Reader.ReadAllAsync().ConfigureAwait(false))
                await publish(evt).ConfigureAwait(false);
        });
    }

    public IEventCoordinator Coordinator => _events;

    /// <summary>Publishes what is left and stops.</summary>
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
