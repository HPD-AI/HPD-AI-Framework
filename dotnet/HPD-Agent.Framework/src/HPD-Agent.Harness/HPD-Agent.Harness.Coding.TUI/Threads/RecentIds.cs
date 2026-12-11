namespace HPD.Agent.Harness.Coding.TUI.Threads;

/// <summary>
/// The ids seen most recently, at most a fixed number: enough to recognize an event read again after a reconnect
/// without growing for the life of the thread.
/// </summary>
internal sealed class RecentIds(int capacity, Action<string>? evicted = null)
{
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    public int Count => _ids.Count;

    public bool Contains(string id) => _ids.Contains(id);

    /// <summary>Adds <paramref name="id"/>; false when it was already there.</summary>
    public bool Add(string id)
    {
        if (!_ids.Add(id))
            return false;
        _order.Enqueue(id);
        while (_order.Count > capacity)
        {
            var oldest = _order.Dequeue();
            _ids.Remove(oldest);
            evicted?.Invoke(oldest);
        }
        return true;
    }
}
