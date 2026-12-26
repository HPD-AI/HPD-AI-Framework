namespace HPD.ML.NeuralNetworks;

/// <summary>The ordinary optimizer: every number gets steps of its own size, about rate or smaller.</summary>
/// <param name="rate">The size of the steps, 0 or more.</param>
/// <param name="slow">How much of the earlier direction each step keeps, from 0 to below 1.</param>
public sealed class Adam(float rate = 0.01f, float slow = 0.9f) : Optimizer
{
    private const float SlowSize = 0.999f;

    private readonly float rate = rate >= 0 && float.IsFinite(rate)
        ? rate
        : throw new ArgumentOutOfRangeException(nameof(rate), rate, "The size of the steps cannot be negative or NaN. 0.01 is usual.");

    private readonly float slow = slow is >= 0 and < 1
        ? slow
        : throw new ArgumentOutOfRangeException(nameof(slow), slow, "Adam keeps a part from 0 to below 1. 0.9 is usual.");

    internal override string Description => FormattableString.Invariant($"Adam with rate {rate:R} and slow {slow:R}");

    protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory)
    {
        var mean = memory["mean"] = memory["mean"] * slow + gradient * (1 - slow);
        var size = memory["size"] = memory["size"] * SlowSize + gradient * gradient * (1 - SlowSize);

        // Both start at 0, so the first ones are too small by a known factor.
        Tensor Fair(Tensor x, float kept) => kept == 0 ? x : x / (1f - Tensor.Exp(memory.Count * MathF.Log(kept)));

        return weight - Fair(mean, slow) / (Tensor.Sqrt(Fair(size, SlowSize)) + 1e-8f) * rate;
    }
}
