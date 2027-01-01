namespace HPD.ML.NeuralNetworks;

/// <summary>Stochastic gradient descent: every weight moves against its gradient, with momentum if you give one.</summary>
/// <remarks>
/// <para>
/// With momentum, m = momentum × m + gradient is remembered for every weight, and the step is m, or
/// gradient + momentum × m with Nesterov. Without it the step is the gradient, and nothing is remembered per weight. The
/// weight becomes weight − rate × (step + decay × weight). The rate is not kept in m, as in PyTorch.
/// </para>
/// <para>
/// The decay is apart from the gradient, as in <see cref="Adam"/>, and on the same weights. PyTorch's SGD adds it to the
/// gradient instead and decays every weight, so with decay the two differ.
/// </para>
/// </remarks>
/// <param name="rate">The size of the steps: a number, or a schedule such as <see cref="Rate.Cosine"/>. 0.01 if left out.</param>
/// <param name="momentum">How much of the earlier direction each step keeps, from 0 to below 1.</param>
/// <param name="decay">
/// How much each step also pulls weights towards 0: every step takes away rate × decay of the weight. It works on the
/// weights that the decay of <see cref="Adam"/> works on.
/// </param>
/// <param name="nesterov">Whether the step looks one further ahead along the momentum. It needs momentum above 0.</param>
public sealed partial class Sgd(Rate? rate = null, float momentum = 0, float decay = 0, bool nesterov = false)
    : Optimizer(rate ?? 0.01f)
{
    private readonly float momentum = momentum is >= 0 and < 1
        ? momentum
        : throw new ArgumentOutOfRangeException(nameof(momentum), momentum, "Sgd keeps a part from 0 to below 1. 0.9 is usual.");

    private readonly float decay = decay >= 0 && float.IsFinite(decay)
        ? decay
        : throw new ArgumentOutOfRangeException(nameof(decay), decay, "The weight decay cannot be negative or NaN. 1e-4 is usual.");

    private readonly bool nesterov = !nesterov || momentum > 0
        ? nesterov
        : throw new ArgumentException("Nesterov looks ahead along the momentum, so give a momentum above 0, such as 0.9, or leave out nesterov.", nameof(nesterov));

    protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory)
    {
        var step = gradient;
        if (momentum > 0)
        {
            var direction = memory["momentum"] = memory["momentum"] * momentum + gradient;
            step = nesterov ? gradient + direction * momentum : direction;
        }
        if (decay > 0 && memory.Decays)
            step += weight * decay;
        return weight - step * memory.Rate;
    }
}
