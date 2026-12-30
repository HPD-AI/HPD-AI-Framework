using HPD.Agent.ToolHarness.Computer.Remote;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// What outlives a helper: the refs, what each conversation was told of the desktop, and the results of calls that already
/// ran. One per sandbox session. A new helper continues with it: an earlier ref is looked up again by its element's
/// identity, as every ref is before use, and a call delivered again after the restart does not run twice.
/// </summary>
internal sealed class DesktopMemory(RefNumbers? numbers = null)
{
    private const int Conversations = 64;
    private readonly OrderedDictionary<string, ObserveState> _conversations = new(StringComparer.Ordinal);

    public RefTable Refs { get; } = new(numbers);

    public DesktopPicture Picture { get; } = new();

    /// <summary>What one conversation keeps; past the capacity the one used longest ago is forgotten, and starts afresh.</summary>
    public ObserveState Conversation(string? thread)
    {
        lock (_conversations)
        {
            var key = thread ?? "";
            if (!_conversations.Remove(key, out var state)) state = new ObserveState { Refs = Refs, Picture = Picture };
            _conversations.Add(key, state);
            while (_conversations.Count > Conversations) _conversations.RemoveAt(0);
            return state;
        }
    }

    public ReplayStore Replay { get; } = new();
}

/// <summary>
/// What the computer tools keep for one helper of a sandbox session: the helper's connection, the refs handed to the model, and the
/// gate that keeps one call's input from interleaving with another's. Held by
/// <see cref="ComputerDesktops"/> for as long as the helper runs; the refs and replays are the sandbox session's
/// (<see cref="DesktopMemory"/>) and pass to its next helper.
/// </summary>
internal sealed class ComputerSession
{
    internal ComputerSession(RemoteDesktop desktop, DesktopMemory memory)
    {
        _memory = memory;
        Desktop = desktop;
        memory.Picture.ListenTo(desktop.Accessibility);
        Act = new ActState(memory.Replay) { Opened = Opened };
    }

    /// <summary>The desktop's accessibility, input and capture, through the helper.</summary>
    public RemoteDesktop Desktop { get; }

    /// <summary>The short refs (<c>w1</c>, <c>e12</c>) the model sees.</summary>
    internal RefTable Refs => _memory.Refs;

    private readonly DesktopMemory _memory;

    /// <summary>What the tools keep for the conversation of this thread.</summary>
    internal ObserveState Conversation(string? thread) => _memory.Conversation(thread);

    /// <summary>Act's input lock, replay store and last input time.</summary>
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
