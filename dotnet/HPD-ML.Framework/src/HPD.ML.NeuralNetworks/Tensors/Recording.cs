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
    // A recording inside another one begins outside every call.
    private readonly ScopeExit _around = ScopeExit.Outside();

    public Recording(bool training)
    {
        Training = training;
        _current = this;
    }

    public static Recording? Current => _current;

    public bool Training { get; }

    /// <summary>The network whose training step this is, or null.</summary>
    public Module? Network { get; set; }

    /// <summary>How often each module has been called outside all others.</summary>
    public OrderedDictionary<Module, int> Calls { get; } = [];

    /// <summary>In how many bits matrix products may be computed.</summary>
    public Precision Precision { get; init; }
    public List<(Tensor Numbers, bool Normal)> Randoms { get; } = [];

    /// <summary>The longest text that the layers which count or remember positions can be fed bit by bit.</summary>
    public int Room { get; set; } = int.MaxValue;

    /// <summary>Whether an attention that remembers nothing is run while predicting: it cannot be fed bit by bit.</summary>
    public bool Forgets { get; set; }
    public List<(string Name, Tensor Value)> Prints { get; } = [];

    /// <summary>What each cache holds at this point of the step, in the order of first use. Leaf is what it held before.</summary>
    public Dictionary<Cache, (Tensor Leaf, Tensor Now)> Caches { get; } = [];

    /// <summary>In which call of a module each was first asked for, by which it is named.</summary>
    public Dictionary<Cache, Scope?> CacheScopes { get; } = [];

    /// <summary>What each stored value holds at this point of the step, in the order of first use.</summary>
    public Dictionary<Stored, Tensor> Now { get; } = [];

    /// <summary>
    /// The stored values whose last write changes only some rows: the whole value after it, which <see cref="Now"/> holds
    /// until something else is written, the new numbers of those rows, and which they are.
    /// </summary>
    public Dictionary<Stored, (Tensor All, Tensor Numbers, Tensor Lines)> ByRows { get; } = [];

    /// <summary>The optimizers' rows that wait for their update, as this step reads and adds to them.</summary>
    public List<Waiting> Waiting { get; } = [];

    /// <summary>Every value a stored one has had in this step, oldest first.</summary>
    public List<(Stored Owner, Tensor Value)> History { get; } = [];

    /// <summary>Every call of Update in this step.</summary>
    public List<Updated> Updates { get; } = [];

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
        _around.Dispose();
        // A step that failed, perhaps because of a wrong input, must not decide the shape of the weights.
        if (!_complete)
            _shaped.ForEach(s => s.ForgetShape());
    }
}

/// <summary>
/// The gradient rows of earlier batches of one update, for one weight: the step is given them, and says what to add.
/// </summary>
/// <param name="Room">For how many rows <paramref name="Lines"/> and <paramref name="Numbers"/> have room, 0 if there are none.</param>
/// <param name="Lines">The input for the lines of the rows that wait, or null.</param>
/// <param name="Numbers">The input for their numbers, or null.</param>
/// <param name="NewLines">The lines of this batch, or null if it does not use the weight.</param>
/// <param name="NewNumbers">Their numbers.</param>
/// <param name="Apply">1 when the update is made, and then nothing waits any more.</param>
internal sealed record Waiting(
    Optimizer.Memory Memory, int Room, Tensor? Lines, Tensor? Numbers, Tensor? NewLines, Tensor? NewNumbers, Tensor Apply);

/// <summary>What one call of Update did.</summary>
/// <param name="By">The optimizer.</param>
/// <param name="Late">
/// The same as <paramref name="Written"/> for each weight that this batch does not use, which is changed only if an
/// earlier one did: <c>Due</c> is 1 then.
/// </param>
/// <param name="Written">The weights and what is remembered about them, which only change if the step is applied.</param>
/// <param name="Given">The sum of the squares of its gradients.</param>
/// <param name="Used">The same of those that change the weights: of the added up ones, if they were added up.</param>
/// <param name="Apply">Null to change the weights now, and else 1 when it does and 0 when it only adds up.</param>
/// <param name="Gradients">The gradients it takes of whole weights, added up over the batches if they are.</param>
internal sealed record Updated(
    Optimizer By, List<Stored> Written, List<(List<Stored> Written, Tensor Due)> Late, Tensor Given, Tensor Used, Tensor? Apply, Tensor Loss, Tensor? Rate,
    List<(Weight Weight, Tensor Gradient)> Gradients);
