using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;

namespace HPD.Agent.TUI.Threads;

/// <summary>What <see cref="ThreadSnapshotLoader.LoadAsync"/> reads.</summary>
public sealed record ThreadSnapshotOptions
{
    /// <summary>Which threads' events to read with the thread's own. Defaults to the thread alone.</summary>
    public AgentEventHierarchy Hierarchy { get; init; } = AgentEventHierarchy.ExactThread;

    /// <summary>Whether the thread's past executions are read too. Defaults to false.</summary>
    public bool IncludeExecutions { get; init; }
}

/// <summary>Reads a thread's snapshot for <see cref="ThreadProjection.Rehydrate"/>, without observing it live.</summary>
public static class ThreadSnapshotLoader
{
    /// <summary>
    /// Reads the thread, its state, and its events up to the head the state was read at.
    /// </summary>
    /// <param name="services">The hosting services.</param>
    /// <param name="thread">The thread.</param>
    /// <param name="options">What to read; null for the defaults.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The snapshot; the failure of the first read that failed.</returns>
    public static async Task<AgentServiceResult<ThreadSnapshot>> LoadAsync(
        HPDAgentHostingServices services,
        ThreadKey thread,
        ThreadSnapshotOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        options ??= new ThreadSnapshotOptions();

        var info = await services.Threads.GetThreadAsync(thread.SessionId, thread.ThreadId, cancellationToken).ConfigureAwait(false);
        if (info.Status != AgentServiceStatus.Success || info.Value is null)
            return AgentResults.Fail<ThreadDto, ThreadSnapshot>(info);

        var state = await services.Streaming.GetThreadStateAsync(thread, options.Hierarchy, cancellationToken).ConfigureAwait(false);
        if (state.Status != AgentServiceStatus.Success || state.Value is not { } runtime)
            return AgentResults.Fail<ThreadRuntimeStateDto, ThreadSnapshot>(state);

        IReadOnlyList<ThreadExecutionDto> executions = [];
        if (options.IncludeExecutions)
        {
            var listed = await services.ThreadExecutions
                .ListExecutionsAsync(thread.SessionId, thread.ThreadId, cancellationToken)
                .ConfigureAwait(false);
            if (listed.Status != AgentServiceStatus.Success || listed.Value is null)
                return AgentResults.Fail<IReadOnlyList<ThreadExecutionDto>, ThreadSnapshot>(listed);
            executions = listed.Value;
        }

        var events = new List<ThreadSnapshotEvent>();
        var head = runtime.ObservedCursor.SequenceNumber;
        if (head > 0)
        {
            var opened = await services.Streaming.ObserveThreadEventsAsync(thread, options.Hierarchy, cancellationToken).ConfigureAwait(false);
            if (opened.Status != AgentServiceStatus.Success || opened.Value is not { } observation)
                return AgentResults.Fail<IThreadSetObservation, ThreadSnapshot>(opened);
            await using (observation.ConfigureAwait(false))
            {
                await foreach (var delivery in observation.ReadAsync(ThreadSetReadStart.Beginning, cancellationToken).ConfigureAwait(false))
                {
                    // The history ends where the state was read; a live event means it was all read.
                    if (delivery.IsLive)
                        break;
                    var context = AgentThread.CreateContext(delivery, thread);
                    var evt = delivery.Delivery.Event;
                    events.Add(new ThreadSnapshotEvent(evt, context.Thread, context.Depth));
                    if (delivery.Delivery.Route.Origin == thread && evt.ThreadSequenceNumber >= head)
                        break;
                }
            }
        }

        return AgentServiceResult<ThreadSnapshot>.Success(new ThreadSnapshot
        {
            Thread = info.Value,
            Events = events,
            ObservedCursor = runtime.ObservedCursor,
            ActiveExecution = runtime.ActiveExecution,
            Executions = executions,
            PendingRequests = runtime.PendingRequests
        });
    }
}
