namespace HPD.ML.NeuralNetworks;

/// <summary>The ordinary optimizer: every number gets steps of its own size, about rate or smaller.</summary>
/// <param name="rate">The size of the steps: a number, or a schedule such as <see cref="Rate.Cosine"/>. 0.01 if left out.</param>
/// <param name="slow">How much of the earlier direction each step keeps, from 0 to below 1.</param>
/// <param name="decay">
/// How much each step also pulls weights towards 0, apart from the gradient (as in AdamW): every step takes away
/// rate × decay of the weight. It works on weights with two or more dimensions that started with random numbers, so not
/// on biases and normalizations, which start at 0 or 1.
/// </param>
public sealed class Adam(Rate? rate = null, float slow = 0.9f, float decay = 0) : Optimizer
{
    private const float SlowSize = 0.999f;

    private readonly Rate rate = rate ?? 0.01f;

    private readonly float slow = slow is >= 0 and < 1
        ? slow
        : throw new ArgumentOutOfRangeException(nameof(slow), slow, "Adam keeps a part from 0 to below 1. 0.9 is usual.");

    private readonly float decay = decay >= 0 && float.IsFinite(decay)
        ? decay
        : throw new ArgumentOutOfRangeException(nameof(decay), decay, "The weight decay cannot be negative or NaN. 0.1 is usual.");

    private long _steps; // of the run, from the ordinary loop

    private Rate Now => _steps == 0 ? rate : rate.Over(_steps);

    private protected override string Named
        => FormattableString.Invariant($"Adam with rate {Now} and slow {slow:R}") +
           (decay == 0 ? "" : FormattableString.Invariant($" and decay {decay:R}"));

    internal override void Plan(long steps)
    {
        _steps = steps;
        _ = Now; // so that a schedule that does not fit the run is refused before it starts
    }

    internal override Tensor RateAt(Tensor count) => Now.IsOneNumber ? Now.Peak : Now.At(count);

    /// <summary>For an optimizer that hands some weights on to Adam.</summary>
    internal Tensor NewWeight(Tensor weight, Tensor gradient, Memory memory) => Next(weight, gradient, memory);

    protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory)
    {
        var mean = memory["mean"] = memory["mean"] * slow + gradient * (1 - slow);
        var size = memory["size"] = memory["size"] * SlowSize + gradient * gradient * (1 - SlowSize);

        // Both start at 0, so the first ones are too small by a known factor.
        Tensor Fair(Tensor x, float kept) => kept == 0 ? x : x / (1f - Tensor.Exp(memory.Count * MathF.Log(kept)));

        var step = Fair(mean, slow) / (Tensor.Sqrt(Fair(size, SlowSize)) + 1e-8f);
        if (decay > 0 && memory.Decays)
            step += weight * decay;
        var now = Now;
        return weight - (now.IsOneNumber ? step * now.Peak : step * now.At(memory.Count));
    }
}
