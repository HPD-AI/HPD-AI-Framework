using HPD.ML.NeuralNetworks;
using static HPD.ML.NeuralNetworks.Tensor;

namespace CustomerNet;

/// <summary>The custom layer: learns how much each column matters.</summary>
public partial class Importance : Module
{
    readonly Weight amount = new(Start.Ones);
    public override Tensor Forward(Tensor x) => x * amount.Of(x.Shape[^1]);
}

public partial class ChurnNet(int size) : Module
{
    readonly Importance importance = new();
    readonly Dense hidden = new(size), output = new(1);
    public override Tensor Forward(Tensor x) => output.Forward(Relu(hidden.Forward(importance.Forward(x))));
}

/// <summary>The same network with its own loss and its own training step.</summary>
public partial class CarefulNet : Module
{
    readonly ChurnNet inner = new(16);
    public override Tensor Forward(Tensor x) => inner.Forward(x);
    protected override Tensor Loss(Tensor predicted, Tensor target) => Mean((Sigmoid(predicted) - target) * (Sigmoid(predicted) - target));
    protected override Tensor TrainStep(Columns x, Tensor target, Trainer trainer)
    {
        var loss = trainer.LossOf(this, Forward(x), target);
        trainer.Update(Gradients.Of(loss).Clip(0.05f));
        return loss;
    }
}
