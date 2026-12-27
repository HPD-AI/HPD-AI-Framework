namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Hands out places in one block of memory, before anything runs. A place that is free again goes to the next value
/// that fits, so the block is about as large as what is needed at the same time.
/// </summary>
internal sealed class MemoryPlan
{
    private readonly List<(long Start, long Length)> _free = []; // in order, and never two side by side
    private long _end;

    /// <summary>How large the block must be.</summary>
    public int Size => _end <= Array.MaxLength
        ? (int)_end
        : throw new ArgumentException($"One step needs {_end} numbers at the same time, and the built-in engine takes at most {Array.MaxLength}. Make a layer or the batch smaller.");

    public long Take(long length)
    {
        // The smallest one that is large enough, to keep the large ones for large values.
        int best = -1;
        for (int i = 0; i < _free.Count; i++)
            if (_free[i].Length >= length && (best < 0 || _free[i].Length < _free[best].Length))
                best = i;
        if (best >= 0)
        {
            var (start, room) = _free[best];
            if (room == length)
                _free.RemoveAt(best);
            else
                _free[best] = (start + length, room - length);
            return start;
        }

        // The block grows, from the free place at its end if there is one.
        long at = _end;
        if (_free.Count > 0 && _free[^1].Start + _free[^1].Length == _end)
        {
            at = _free[^1].Start;
            _free.RemoveAt(_free.Count - 1);
        }
        _end = at + length;
        return at;
    }

    public void Free(long start, long length)
    {
        int next = _free.FindIndex(f => f.Start > start);
        if (next < 0)
            next = _free.Count;
        if (next < _free.Count && _free[next].Start == start + length)
        {
            length += _free[next].Length;
            _free.RemoveAt(next);
        }
        if (next > 0 && _free[next - 1].Start + _free[next - 1].Length == start)
            _free[next - 1] = (_free[next - 1].Start, _free[next - 1].Length + length);
        else
            _free.Insert(next, (start, length));
    }
}
