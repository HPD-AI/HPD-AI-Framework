using HPD.ML.NeuralNetworks;
using static HPD.ML.NeuralNetworks.Tensor;

namespace CustomerNet;

/// <summary>A layer that the library does not have: it learns how much each column matters.</summary>
public partial class Importance : Module
{
    readonly Weight amount = new(Start.Ones);

    protected override Tensor Compute(Tensor x) => x * amount.Of(x.Shape[^1]);
}

/// <summary>A network with a setting, and with a layer of its own.</summary>
public partial class ChurnNet(int size) : Module
{
    readonly Importance importance = new();
    readonly Dense hidden = new(size), output = new(1);

    protected override Tensor Compute(Tensor x) => x | importance | hidden | Relu | output;
}

/// <summary>The same network inside another one, with its own loss and its own training step.</summary>
public partial class CarefulNet : Module
{
    readonly ChurnNet inner = new(16);

    protected override Tensor Compute(Tensor x) => x | inner;

    protected override Tensor Loss(Tensor predicted, Tensor target)
    {
        var miss = Sigmoid(predicted) - target;
        return Mean(miss * miss);
    }

    protected override Tensor TrainStep(Columns x, Tensor target, Trainer trainer)
    {
        var loss = trainer.LossOf(this, Forward(x), target);
        trainer.Update(Gradients.Of(loss).Clip(0.05f));
        return loss;
    }
}
