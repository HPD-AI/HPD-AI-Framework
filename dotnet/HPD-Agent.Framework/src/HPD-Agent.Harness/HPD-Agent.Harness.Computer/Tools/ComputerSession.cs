using HPD.Agent.ToolHarness.Computer.Remote;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// What outlives a helper: the refs the model holds (with the trees they came from) and the results of calls that already
/// ran. One per sandbox session. A new helper continues with it: an earlier ref is looked up again by its element's
/// identity, as every ref is before use, and a call delivered again after the restart does not run twice.
/// </summary>
internal sealed class DesktopMemory(RefNumbers? numbers = null)
{
    public ObserveState Observed { get; } = new() { Refs = new RefTable(numbers) };

    public ReplayStore Replay { get; } = new();
}

/// <summary>
/// What the computer tools keep for one helper of a sandbox session: the helper's connection, the refs handed to the model, and the
/// gate that keeps one call's input from interleaving with another's. Held by
/// <see cref="ComputerDesktops"/> for as long as the helper runs; the refs and replays are the sandbox session's
/// (<see cref="DesktopMemory"/>) and pass to its next helper.
/// </summary>
public sealed class ComputerSession
{
    internal ComputerSession(RemoteDesktop desktop, DesktopMemory memory)
    {
        Observed = memory.Observed;
        Desktop = desktop;
        Act = new ActState(desktop.Accessibility is IAccessibilityEvents events
            ? async ct => (await events.SubscribeAsync(null, new HashSet<EventKind>(EventInfo.All), Deadline.After(TimeSpan.FromSeconds(10)), ct).ConfigureAwait(false)).Feed
            : null, memory.Replay)
        { Opened = Opened };
    }

    /// <summary>The desktop's accessibility, input and capture, through the helper.</summary>
    public RemoteDesktop Desktop { get; }

    /// <summary>The short refs (<c>w1</c>, <c>e12</c>) the model sees, and the last tree delivered for each view.</summary>
    internal ObserveState Observed { get; }

    internal RefTable Refs => Observed.Refs;

    /// <summary>Act's input lock, replay store, last input time and change feed.</summary>
    internal ActState Act { get; }

    /// <summary>Held for the whole of one call that sends input: a batch of steps runs without another call's input in between.</summary>
    internal SemaphoreSlim Input => Act.Input;

    private readonly List<IProcessInvocationHandle> _opened = [];

    /// <summary>Apps the agent opened (Act's open): they stop with the session.</summary>
    internal void Opened(IProcessInvocationHandle process)
    {
        lock (_opened) _opened.Add(process);
    }

    internal async ValueTask StopOpenedAsync()
    {
        IProcessInvocationHandle[] all;
        lock (_opened) { all = [.. _opened]; _opened.Clear(); }
        foreach (var p in all)
        {
            try { await p.DisposeAsync().ConfigureAwait(false); }
            catch (Exception) { /* the unit already stopped it */ }
        }
    }
}
