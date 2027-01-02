namespace HPD.Agent.ToolHarness.Browser.Page;

/// <summary>Where a tab has gone, counted as the browser tells it. Written on the thread that reads, and read by whoever waits.</summary>
internal sealed class PageMoves
{
    private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>How often it set out for another document, and how often it got one.</summary>
    public int Started { get; private set; }
    public int Documents { get; private set; }

    /// <summary>How often the same document got another address.</summary>
    public int Places { get; private set; }

    /// <summary>How often it set out and got nowhere.</summary>
    public int Ended { get; private set; }

    /// <summary>Whether the document that is there can be read, and whether all of it has come.</summary>
    public bool Readable { get; private set; } = true;
    public bool Loaded { get; private set; } = true;

    /// <summary>Ends with the next thing that happens.</summary>
    public Task Next => Volatile.Read(ref _next).Task;

    public void Sets() { Started++; Tell(); }
    public void Arrives() { Documents++; Readable = Loaded = false; Tell(); }
    public void Turns() { Places++; Tell(); }
    public void Fails() { Ended++; Tell(); }
    public void CanBeRead() { Readable = true; Tell(); }
    public void HasLoaded() { Readable = Loaded = true; Tell(); }

    private void Tell() => Interlocked.Exchange(ref _next, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
}
