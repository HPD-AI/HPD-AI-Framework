namespace HPD.ML.NeuralNetworks;

/// <summary>
/// A float value that the built-in engine holds. New numbers go beside the old ones, and take their place when a run has
/// succeeded, so two arrays are enough for any number of runs. Numbers that someone keeps are never written over.
/// </summary>
internal sealed class CpuHeld(int length) : IHeldValue
{
    private float[]? _now, _spare, _kept;
    private StoredWeight? _read; // of _now

    public ElementType Type => ElementType.Float32;
    public int Length => length;

    public void Write(StoredWeight numbers)
    {
        var values = numbers.Floats();
        if (values.Length != length)
            throw new ArgumentException($"This holds {length} numbers, not {values.Length}.");
        (_now, _kept) = (values, values);
        _read = null;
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
        _read = null;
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
        _read = null;
    }

    /// <summary>The numbers, in an array that may be changed where it is.</summary>
    public float[] Writable()
    {
        if (Now == _kept)
        {
            var copy = Spare();
            _now!.CopyTo(copy, 0);
            (_now, _spare, _kept) = (copy, null, null);
            _read = null;
        }
        return Now;
    }
}
