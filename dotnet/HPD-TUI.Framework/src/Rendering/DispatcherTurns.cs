namespace HPD.TUI.Rendering;

/// <summary>Knows whether the caller is inside a piece of work the event loop is running right now.</summary>
/// <remarks>
/// The current turn flows into async work started during it, so a turn that has ended no longer counts, and a
/// synchronous turn counts only on the thread that runs it.
/// </remarks>
internal sealed class DispatcherTurns
{
    private readonly AsyncLocal<Turn?> _current = new();

    public bool IsInside => _current.Value is { } turn && turn.IsRunningHere;

    /// <summary>Starts a turn that ends without awaiting anything.</summary>
    public Turn Enter() => new(this, Environment.CurrentManagedThreadId);

    /// <summary>Starts a turn the loop awaits, which may go on on other threads.</summary>
    public Turn EnterAsync() => new(this, 0);

    public sealed class Turn : IDisposable
    {
        private readonly DispatcherTurns _owner;
        private readonly Turn? _outer;
        private readonly int _threadId;
        private volatile bool _ended;

        internal Turn(DispatcherTurns owner, int threadId)
        {
            _owner = owner;
            _threadId = threadId;
            _outer = owner._current.Value;
            owner._current.Value = this;
        }

        internal bool IsRunningHere => !_ended && (_threadId == 0 || _threadId == Environment.CurrentManagedThreadId);

        public void Dispose()
        {
            _ended = true;
            _owner._current.Value = _outer;
        }
    }
}
