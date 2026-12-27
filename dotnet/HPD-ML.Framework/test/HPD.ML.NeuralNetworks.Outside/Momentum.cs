using HPD.ML.NeuralNetworks;

namespace CustomerNet;

/// <summary>An optimizer that the library does not have. It keeps moving in the direction of earlier updates.</summary>
public class Momentum(float rate) : Optimizer
{
    protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory)
        => weight - (memory["speed"] = memory["speed"] * 0.9f + gradient) * rate;
}
