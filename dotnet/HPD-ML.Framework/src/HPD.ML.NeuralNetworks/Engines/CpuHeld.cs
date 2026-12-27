namespace HPD.ML.NeuralNetworks;

/// <summary>
/// A float value that the built-in engine holds. New numbers go beside the old ones, and take their place when a run has
/// succeeded, so two arrays are enough for any number of runs. Numbers that someone keeps are never written over.
/// </summary>
internal sealed class CpuHeld(int length) : IHeldValue
{
    private float[]? _now, _spare, _kept;
    private StoredWeight? _read; // of _now
    private long _version, _seen = -1; // of the numbers, and when a layout of them was last asked for
    private readonly List<(object Layout, ReadOnlyMemory<byte> Bytes)> _laid = []; // of the numbers as they are

    public ElementType Type => ElementType.Float32;
    public int Length => length;

    public void Write(StoredWeight numbers)
    {
        var values = numbers.Floats();
        if (values.Length != length)
            throw new ArgumentException($"This holds {length} numbers, not {values.Length}.");
        (_now, _kept) = (values, values);
        Changed();
    }

    public StoredWeight Read(bool keep)
    {
        if (keep)
            _kept = Now;
        return _read ??= StoredWeight.Of(Now);
    }

    public void Clear()
    {
        // Where they are, unless someone keeps them or there are none yet.
        if (_now is null || _now == _kept)
            (_now, _spare, _kept) = (Spare(), null, null);
        Array.Clear(_now);
        Changed();
    }

    public float[] Now => _now ?? throw new InvalidOperationException("Nothing was written into this held value yet.");

    /// <summary>An array for new numbers. They only count after <see cref="TakeSpare"/>.</summary>
    public float[] Spare() => _spare ??= new float[length];

    public void TakeSpare()
    {
        var old = _now;
        _now = _spare;
        _spare = old == _kept ? null : old;
        _kept = null;
        Changed();
    }

    /// <summary>The numbers, in an array that may be changed where it is.</summary>
    public float[] Writable()
    {
        if (Now == _kept)
        {
            var copy = Spare();
            _now!.CopyTo(copy, 0);
            (_now, _spare, _kept) = (copy, null, null);
        }
        Changed();
        return Now;
    }

    private void Changed()
    {
        _read = null;
        _version++;
        lock (this)
            _laid.Clear(); // they may be large, so they go at once
    }

    /// <summary>
    /// What a kernel makes of these numbers, kept while they stay as they are. Unless it is wanted at once, it is empty
    /// the first time, because they may change every time, and laid out from the second time on.
    /// </summary>
    public ReadOnlyMemory<byte> Laid(IKernelPlan plan, bool atOnce)
    {
        var layout = plan.Layout!;
        lock (this)
        {
            foreach (var (known, bytes) in _laid)
                if (known.Equals(layout))
                    return bytes;
            if (!atOnce && _seen != _version)
            {
                _seen = _version;
                return default;
            }
            var memory = Weights.Aligned(checked((int)plan.Sizes.Prepared));
            plan.Prepare(StoredWeight.Of(Now), memory.Span);
            _laid.Add((layout, memory));
            return memory;
        }
    }
}
