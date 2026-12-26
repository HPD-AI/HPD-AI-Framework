namespace HPD.ML.NeuralNetworks;

/// <summary>
/// What is going on while a step is recorded. The library starts it, so nobody can forget to switch to predicting.
/// </summary>
internal sealed class Recording : IDisposable
{
    [ThreadStatic]
    private static Recording? _current;

    private readonly Recording? _outer = _current;
    private readonly List<Stored> _shaped = [];
    private int _loops;
    private bool _complete;

    public Recording(bool training)
    {
        Training = training;
        _current = this;
    }

    public static Recording? Current => _current;

    public bool Training { get; }
    public List<(Tensor Numbers, bool Normal)> Randoms { get; } = [];
    public List<(string Name, Tensor Value)> Prints { get; } = [];

    /// <summary>What each cache holds at this point of the step, in the order of first use. Leaf is what it held before.</summary>
    public Dictionary<Cache, (Tensor Leaf, Tensor Now)> Caches { get; } = [];

    /// <summary>What each stored value holds at this point of the step, in the order of first use.</summary>
    public Dictionary<Stored, Tensor> Now { get; } = [];

    /// <summary>Every value a stored one has had in this step, oldest first.</summary>
    public List<(Stored Owner, Tensor Value)> History { get; } = [];

    /// <summary>Whether the step changes any weight.</summary>
    public bool ChangesWeights => Now.Any(n => n.Key is Weight && n.Value != n.Key.Leaf);

    public static Recording Need(string what)
        => _current ?? throw new InvalidOperationException(
            $"{what} only works inside a network or a Step. Call it there, not in the code around it.");

    public static Recording NeedOutsideLoop(string what)
        => Need(what) is { _loops: 0 } recording
            ? recording
            : throw new InvalidOperationException(
                $"{what} cannot be used inside While, because a loop is recorded only once. Do it before or after the loop.");

    /// <summary>Records the parts of a loop.</summary>
    public static T InLoop<T>(Func<T> record)
    {
        var recording = _current;
        if (recording is null)
            return record();

        recording._loops++;
        try
        {
            return record();
        }
        finally
        {
            recording._loops--;
        }
    }

    public Tensor Read(Stored stored)
    {
        if (!Now.TryGetValue(stored, out var value))
        {
            Now[stored] = value = stored.Leaf!;
            History.Add((stored, value));
        }
        return value;
    }

    public void Write(Stored stored, Tensor value)
    {
        if (!value.Sizes.SequenceEqual(stored.Leaf!.Sizes))
            throw new ArgumentException($"This holds {stored.Leaf}, and cannot be set to {value}. Keep the shape the same.");
        Read(stored);
        Now[stored] = value;
        History.Add((stored, value));
    }

    /// <summary>Notes that this recording has settled the shape of a stored value.</summary>
    public void Shaped(Stored stored) => _shaped.Add(stored);

    /// <summary>Says that everything was recorded. Without it, the shapes settled here are taken back.</summary>
    public void Complete() => _complete = true;

    public void Dispose()
    {
        _current = _outer;
        // A step that failed, perhaps because of a wrong input, must not decide the shape of the weights.
        if (!_complete)
            _shaped.ForEach(s => s.ForgetShape());
    }
}
