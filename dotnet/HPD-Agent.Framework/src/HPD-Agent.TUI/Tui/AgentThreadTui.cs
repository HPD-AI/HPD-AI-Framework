using HPD.Agent.TUI.Threads;
using HPD.TUI.Core;
using HPD.TUI.Flows;
using HPD.TUI.Models;
using HPD.TUI.Transcript;

namespace HPD.Agent.TUI;

/// <summary>Connects an <see cref="AgentThread"/> to HPD.TUI: dispatcher, transcript, request dialogs and model.</summary>
public static class AgentThreadTui
{
    /// <summary>Adapts a TUI dispatcher to the dispatcher an <see cref="AgentThread"/> runs on.</summary>
    /// <param name="dispatcher">The app's dispatcher.</param>
    public static IThreadDispatcher AsThreadDispatcher(this ITuiDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        return new TuiThreadDispatcher(dispatcher);
    }

    /// <summary>
    /// Shows the thread in <paramref name="transcript"/> and keeps it current until the mapping is disposed. Call on the
    /// dispatcher.
    /// </summary>
    /// <param name="thread">The thread.</param>
    /// <param name="transcript">The transcript to write to.</param>
    /// <param name="options">What to show; null for the defaults.</param>
    public static AgentTranscriptMapping MapTranscript(
        this AgentThread thread,
        TranscriptModel transcript,
        AgentTranscriptOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(thread);
        ArgumentNullException.ThrowIfNull(transcript);
        return new AgentTranscriptMapping(thread, transcript, options ?? new AgentTranscriptOptions());
    }

    /// <summary>Shows the thread's pending requests as dialogs and sends the answers, until disposed.</summary>
    /// <param name="thread">The thread.</param>
    /// <param name="dialogs">The dialog service to ask with.</param>
    /// <param name="options">How requests are shown; null for the defaults.</param>
    public static AgentRequests ShowRequestsWith(
        this AgentThread thread,
        DialogService dialogs,
        AgentRequestOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(thread);
        ArgumentNullException.ThrowIfNull(dialogs);
        return new AgentRequests(thread, dialogs, options ?? new AgentRequestOptions());
    }

    /// <summary>
    /// A model that changes whenever the thread's projection does, so views bound to it redraw. Dispose it to detach.
    /// </summary>
    /// <param name="thread">The thread.</param>
    public static AgentThreadModel AsTuiModel(this AgentThread thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        return new AgentThreadModel(thread);
    }

    private sealed class TuiThreadDispatcher(ITuiDispatcher dispatcher) : IThreadDispatcher
    {
        public bool CheckAccess() => dispatcher.CheckAccess();

        public void Post(Action action) => dispatcher.Post(action);
    }
}

/// <summary>
/// An <see cref="AgentThread"/> as a <see cref="TuiModel"/>: it raises <see cref="TuiModel.Changed"/> after each batch
/// of projection changes. Read the thread's state through <see cref="Thread"/>.
/// </summary>
public sealed class AgentThreadModel : TuiModel, IDisposable
{
    private int _disposed;

    internal AgentThreadModel(AgentThread thread)
    {
        Thread = thread;
        thread.Changed += OnThreadChanged;
    }

    /// <summary>The thread.</summary>
    public AgentThread Thread { get; }

    /// <summary>The thread's projection.</summary>
    public ThreadProjection Projection => Thread.Projection;

    /// <summary>The thread's activity.</summary>
    public ThreadActivityState Activity => Thread.Projection.Activity;

    /// <summary>Stops following the thread.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            Thread.Changed -= OnThreadChanged;
    }

    private void OnThreadChanged(ThreadChangeSet changes)
    {
        var layout = changes.IsReset || changes.Changes.Any(static change => change.Kind != ThreadChangeKind.TextAppended);
        OnChanged(layout ? ModelChange.Layout : ModelChange.Paint);
    }
}
