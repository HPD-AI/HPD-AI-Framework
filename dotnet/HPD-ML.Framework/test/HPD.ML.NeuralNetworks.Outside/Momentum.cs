using HPD.ML.NeuralNetworks;

namespace CustomerNet;

/// <summary>An optimizer that the library does not have. It keeps moving in the direction of earlier updates.</summary>
public partial class Momentum(Rate rate, float keep = 0.9f) : Optimizer(rate)
{
    protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory)
        => weight - (memory["speed"] = memory["speed"] * keep + gradient) * memory.Rate;
}

/// <summary>An optimizer around any other one, which only sees half of the gradient.</summary>
public partial class HalfGradient(Optimizer inner) : Optimizer(1, inner)
{
    protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory)
        => Next(Inside[0], weight, gradient * 0.5f, memory);
}
