namespace HPD.ML.NeuralNetworks;

/// <summary>The ordinary optimizer: every number gets steps of its own size, about rate or smaller.</summary>
/// <param name="rate">The size of the steps: a number, or a schedule such as <see cref="Rate.Cosine"/>. 0.01 if left out.</param>
/// <param name="slow">How much of the earlier direction each step keeps, from 0 to below 1.</param>
/// <param name="decay">
/// How much each step also pulls weights towards 0, apart from the gradient (as in AdamW): every step takes away
/// rate × decay of the weight. It works on weights with two or more dimensions that started with random numbers, so not
/// on biases and normalizations, which start at 0 or 1. What counts is where the layer says they start: a matrix whose
/// <see cref="Stored.Start"/> you set to zeros still decays.
/// </param>
/// <param name="slowSize">How much of the earlier squares of the gradients each step keeps, from 0 to below 1.</param>
/// <param name="epsilon">
/// Added to the root of the kept squares before dividing by it, so that a weight whose gradients are near 0 takes no large
/// steps. Above 0.
/// </param>
public sealed class Adam(
    Rate? rate = null, float slow = 0.9f, float decay = 0, float slowSize = 0.999f, float epsilon = 1e-8f) : Optimizer
{
    private readonly Rate rate = rate ?? 0.01f;

    private readonly float slow = slow is >= 0 and < 1
        ? slow
        : throw new ArgumentOutOfRangeException(nameof(slow), slow, "Adam keeps a part from 0 to below 1. 0.9 is usual.");

    private readonly float decay = decay >= 0 && float.IsFinite(decay)
        ? decay
        : throw new ArgumentOutOfRangeException(nameof(decay), decay, "The weight decay cannot be negative or NaN. 0.1 is usual.");

    private readonly float slowSize = slowSize is >= 0 and < 1
        ? slowSize
        : throw new ArgumentOutOfRangeException(nameof(slowSize), slowSize, "Adam keeps a part from 0 to below 1. 0.999 is usual.");

    private readonly float epsilon = epsilon > 0 && float.IsFinite(epsilon)
        ? epsilon
        : throw new ArgumentOutOfRangeException(nameof(epsilon), epsilon, "Epsilon must be above 0. 1e-8 is usual.");

    private long _steps; // of the run, from the ordinary loop

    private Rate Now => _steps == 0 ? rate : rate.Over(_steps);

    private protected override string Named
        => FormattableString.Invariant($"Adam with rate {Now} and slow {slow:R}") +
           (decay == 0 ? "" : FormattableString.Invariant($" and decay {decay:R}")) +
           (slowSize == 0.999f ? "" : FormattableString.Invariant($" and slow size {slowSize:R}")) +
           (epsilon == 1e-8f ? "" : FormattableString.Invariant($" and epsilon {epsilon:R}"));

    internal override void Plan(long steps)
    {
        _steps = steps;
        _ = Now; // so that a schedule that does not fit the run is refused before it starts
    }

    internal override Tensor RateAt(Tensor count) => Now.IsOneNumber ? Now.Peak : Now.At(count);

    protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory)
    {
        var mean = memory["mean"] = memory["mean"] * slow + gradient * (1 - slow);
        var size = memory["size"] = memory["size"] * slowSize + gradient * gradient * (1 - slowSize);

        // Both start at 0, so the first ones are too small by a known factor.
        Tensor Fair(Tensor x, float kept) => kept == 0 ? x : x / (1f - Tensor.Exp(memory.Count * MathF.Log(kept)));

        var step = Fair(mean, slow) / (Tensor.Sqrt(Fair(size, slowSize)) + epsilon);
        if (decay > 0 && memory.Decays)
            step += weight * decay;
        var now = Now;
        return weight - (now.IsOneNumber ? step * now.Peak : step * now.At(memory.Count));
    }
}
