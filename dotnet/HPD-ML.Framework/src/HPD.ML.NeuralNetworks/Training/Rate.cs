namespace HPD.ML.NeuralNetworks;

/// <summary>
/// The size of the steps of an optimizer, which may change from step to step: it may first grow (warmup), and then stay,
/// or fall to 0 along half a cosine or a straight line. A plain number is a rate that stays the same.
/// </summary>
/// <remarks>
/// <para>Steps are counted from 1. During warmup, step t of w has the rate peak × t / w. After it, with p the part of the
/// way from step w to the last step n, (t − w) / (n − w), a cosine gives peak × (1 + cos(π p)) / 2 and a line gives
/// peak × (1 − p). The last step, and every step after it, has the rate 0.</para>
/// <para>Inside an <see cref="Optimizer"/>, the step of a weight is the number of updates that it has had. So a step that was not
/// applied does not move the schedule, and a checkpoint holds where it is.</para>
/// </remarks>
public sealed record Rate
{
    private enum Fall { None, Cosine, Line }

    private readonly Fall _fall;

    private Rate(float peak, int warmupSteps, long? steps, Fall fall)
    {
        if (!(peak >= 0 && float.IsFinite(peak)))
            throw new ArgumentOutOfRangeException(nameof(peak), peak, "The size of the steps cannot be negative or NaN. 0.01 is usual.");
        ArgumentOutOfRangeException.ThrowIfNegative(warmupSteps);
        if (steps is < 1)
            throw new ArgumentOutOfRangeException(nameof(steps), steps, "A run has at least one step.");
        if (fall != Fall.None && steps <= warmupSteps)
            throw new ArgumentException(
                $"The warmup of {warmupSteps} steps leaves nothing to fall in a run of {steps} steps. Make warmupSteps smaller.");
        (Peak, WarmupSteps, Steps, _fall) = (peak, warmupSteps, steps, fall);
    }

    /// <summary>The largest rate, which it has when warmup is over.</summary>
    public float Peak { get; }

    public int WarmupSteps { get; }

    /// <summary>How many steps the whole run has, if the rate falls and that was given.</summary>
    public long? Steps { get; }

    /// <summary>Warmup, and then the same rate.</summary>
    public static Rate Constant(float peak, int warmupSteps = 0) => new(peak, warmupSteps, null, Fall.None);

    /// <summary>Warmup, and then down to 0 along half a cosine.</summary>
    /// <param name="steps">
    /// How many steps the run has in all. Leave it out in <see cref="NetworkOptions"/>: the ordinary loop knows it. Your
    /// own loop must give it.
    /// </param>
    public static Rate Cosine(float peak, int warmupSteps = 0, long? steps = null) => new(peak, warmupSteps, steps, Fall.Cosine);

    /// <summary>Warmup, and then down to 0 along a straight line.</summary>
    /// <param name="steps">As for <see cref="Cosine"/>.</param>
    public static Rate Linear(float peak, int warmupSteps = 0, long? steps = null) => new(peak, warmupSteps, steps, Fall.Line);

    public static implicit operator Rate(float rate) => Constant(rate);

    /// <summary>The rate of a step, counted from 1.</summary>
    public float At(long step)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(step, 1);
        if (step < WarmupSteps)
            return Peak * step / WarmupSteps;
        if (_fall == Fall.None)
            return Peak;
        float part = Math.Min(1f, (float)(step - WarmupSteps) / (NeedSteps() - WarmupSteps));
        return _fall == Fall.Cosine ? Peak * 0.5f * (1 + MathF.Cos(MathF.PI * part)) : Peak * (1 - part);
    }

    /// <summary>The same inside a step, where the number of the step is only known when it runs.</summary>
    public Tensor At(Tensor step)
    {
        Tensor after = Peak;
        if (_fall != Fall.None)
        {
            var part = (step - WarmupSteps) * (1f / (NeedSteps() - WarmupSteps));
            part = Tensor.Where(part > 1f, 1f, part);
            after = _fall == Fall.Cosine ? (1f + Tensor.Cos(part * MathF.PI)) * (Peak * 0.5f) : (1f - part) * Peak;
        }
        return WarmupSteps == 0 ? after : Tensor.Where((float)WarmupSteps > step, step * (Peak / WarmupSteps), after);
    }

    /// <summary>Whether it is the same at every step.</summary>
    internal bool IsOneNumber => _fall == Fall.None && WarmupSteps == 0;

    /// <summary>This rate in a run of so many steps, unless it has its number or does not need one.</summary>
    internal Rate Over(long steps) => _fall == Fall.None || Steps is not null ? this : new(Peak, WarmupSteps, steps, _fall);

    public override string ToString()
    {
        string number = FormattableString.Invariant($"{Peak:R}");
        if (IsOneNumber)
            return number;
        string fall = _fall switch { Fall.Cosine => " cosine", Fall.Line => " linear", _ => " constant" };
        return $"{number}{fall}, warmup {WarmupSteps}{(Steps is { } steps ? $", steps {steps}" : "")}";
    }

    private long NeedSteps() => Steps ?? throw new InvalidOperationException(
        "This rate falls over the whole run, so it needs the number of steps of the run, such as Rate.Cosine(0.01f, steps: 1000). " +
        "The ordinary loop knows it; in your own loop you give it.");
}
