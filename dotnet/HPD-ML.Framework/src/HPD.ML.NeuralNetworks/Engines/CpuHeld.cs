namespace HPD.ML.NeuralNetworks;

/// <summary>
/// A float value that the built-in engine holds. New numbers go beside the old ones, and take their place when a run has
/// succeeded, so two arrays are enough for any number of runs. Numbers that someone keeps are never written over.
/// </summary>
internal sealed class CpuHeld(int length) : IHeldValue
{
    private float[]? _now, _spare, _kept;
    private StoredWeight? _read; // of _now
    private long _version, _seen = -1, _laidAt = -1; // of the numbers, when they were last asked for, and when laid out
    private ReadOnlyMemory<byte> _laid;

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
        _laid = default; // it may be large, so it goes at once
    }

    /// <summary>
    /// What a kernel makes of these numbers, kept while they stay as they are: empty the first time they are asked for,
    /// because they may change every time, and laid out from the second time on.
    /// </summary>
    public ReadOnlyMemory<byte> Laid(IKernelPlan plan)
    {
        lock (this)
        {
            if (_laidAt == _version && _laid.Length == plan.Sizes.Prepared)
                return _laid;
            if (_seen != _version)
            {
                _seen = _version;
                return default;
            }
            var memory = Weights.Aligned(checked((int)plan.Sizes.Prepared));
            plan.Prepare(StoredWeight.Of(Now), memory.Span);
            (_laid, _laidAt) = (memory, _version);
            return _laid;
        }
    }
}
