namespace HPD.ML.NeuralNetworks.Tests;

using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>Moves every weight by its gradient times rate, so that results can be worked out by hand.</summary>
internal sealed partial class Plain(float rate = 1) : Optimizer(1)
{
    protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory) => weight - gradient * rate;
}

/// <summary>One weight per feature, starting at 0, and nothing else.</summary>
internal sealed partial class Linear : Module
{
    private readonly Weight weights = new(Start.Zeros);

    protected override Tensor Compute(Tensor x) => MatMul(x, weights.Of(x.Shape[^1], 1));
}

/// <summary>Learns the size of the error, not its square.</summary>
internal sealed partial class SizeOfError : Module
{
    private readonly Linear linear = new();

    protected override Tensor Compute(Tensor x) => x | linear;

    protected override Tensor Loss(Tensor predicted, Tensor target)
    {
        var error = predicted - target;
        return Mean(Where(error, error, -error));
    }
}

/// <summary>Does nothing about the zeros that fill up a text, so its answer depends on how many there are.</summary>
internal sealed partial class Unmasked : Module
{
    private readonly Embedding meaning = new(12, 4);
    private readonly Dense output = new(1);

    protected override Tensor Compute(Tensor x) => Tanh(Mean(x | meaning, 1)) | Flatten | output;
}

/// <summary>Several amounts at once.</summary>
internal sealed partial class Amounts(int count) : Module
{
    private readonly Dense hidden = new(8), output = new(count);

    protected override Tensor Compute(Tensor x) => x | hidden | Tanh | output;
}

/// <summary>What people write by mistake.</summary>
internal sealed partial class Mistaken(string mistake) : Module
{
    private readonly State state = new();
    private readonly Dense output = new(1);
    private readonly Func<Tensor, Tensor> hiding = Hide();

    protected override Tensor Compute(Tensor x)
    {
        switch (mistake)
        {
#pragma warning disable HPDNN009 // the build finds this one too
            case "a layer created in Forward":
                return x | new Dense(1);
#pragma warning restore HPDNN009
            case "a layer in a local variable":
                return hiding(x);
            case "random numbers in a loop":
                return While([x], _ => 1f, s => [s[0] + Tensor.Random(x.Shape)], max: 2)[0] | output;
            case "a state in a loop":
                return While([x], _ => 1f, s => { state.Set(Sum(s[0])); return s; }, max: 2)[0] | output;
            default:
                throw new ArgumentException(mistake);
        }
    }

    private static Func<Tensor, Tensor> Hide()
    {
        var hidden = new Dense(1);
        return hidden.Forward;
    }
}

/// <summary>The ordinary loss for amounts, but written as a loss of its own.</summary>
internal sealed partial class SquaredByHand : Module
{
    private readonly Dense hidden = new(16), output = new(1);

    protected override Tensor Compute(Tensor x) => x | hidden | Relu | output;

    protected override Tensor Loss(Tensor predicted, Tensor target) => Losses.Amount(predicted, target);
}

/// <summary>No batch may change much.</summary>
internal sealed partial class Clipped : Module
{
    private readonly Dense hidden = new(16), output = new(1);

    protected override Tensor Compute(Tensor x) => x | hidden | Relu | output;

    protected override Tensor TrainStep(Columns x, Tensor target, Trainer trainer)
    {
        var loss = trainer.LossOf(this, Forward(x), target);
        trainer.Update(Gradients.Of(loss).Clip(0.05f));
        return loss;
    }
}

/// <summary>Ends in the function of this name.</summary>
internal sealed partial class Ending(int size, string function) : Module
{
    private readonly Dense output = new(size);

    protected override Tensor Compute(Tensor x)
    {
        x |= output;
        return function switch
        {
            "Sigmoid" => Sigmoid(x) | Flatten,
            "Softmax" => Softmax(x),
            "LogSoftmax" => LogSoftmax(x),
            "Relu" => Relu(x) | Flatten,
            "Softplus" => Softplus(x),
            "Exp" => Exp(x),
            "Tanh" => Tanh(x),
            _ => x
        };
    }
}

/// <summary>Its loss expects how likely it is, not the score.</summary>
internal sealed partial class OwnSigmoid : Module
{
    private readonly Dense output = new(1);

    protected override Tensor Compute(Tensor x) => x * 0.01f | output | Sigmoid;

    protected override Tensor Loss(Tensor predicted, Tensor target) => Losses.Amount(predicted, target);
}

internal sealed partial class ManyWords : Module
{
    private readonly Embedding meaning = new(5000, 2);
    private readonly Dense output = new(1);

    protected override Tensor Compute(Tensor x) => Mean(x | meaning, 1) | Flatten | output;
}

/// <summary>Forgets the update.</summary>
internal sealed partial class NeverUpdates : Module
{
    private readonly Dense output = new(1);

    protected override Tensor Compute(Tensor x) => x | output;

    protected override Tensor TrainStep(Columns x, Tensor target, Trainer trainer) => trainer.LossOf(this, Forward(x), target);
}

/// <summary>Compares the prediction with the target itself.</summary>
public partial class ComparesItself : Module
{
    readonly Dense hidden = new(16), output = new(1);

    protected override Tensor Compute(Tensor x) => x | Hidden | Tanh | Output;

    protected override Tensor TrainStep(Columns x, Tensor target, Trainer trainer)
    {
        var loss = Losses.Amount(Forward(x), target);
        trainer.Update(Gradients.Of(loss));
        return loss;
    }
}

/// <summary>Its loss is the part of the labels that is exactly 0.</summary>
public partial class CountsZeros : Module
{
    readonly Dense output = new(1);

    protected override Tensor Compute(Tensor x) => x | Output;

    protected override Tensor? Loss(Tensor predicted, Tensor target) => Mean(1f - Where(target * target, 1f, 0f)) + Sum(predicted) * 0f;
}

/// <summary>One layer under two names.</summary>
internal sealed partial class Tied : Module
{
    private readonly Dense first, again, output = new(1);

    public Tied() => first = again = new(3);

    protected override Tensor Compute(Tensor x) => x | first | Tanh | again | output;
}

/// <summary>How the code of <see cref="Changing"/> reads now. A test sets it, as if somebody edited the class.</summary>
internal static class CodeOfChanging
{
    [ThreadStatic]
    internal static bool HasExtra, UsesExtra;
}

/// <summary>A class that is changed between saving and loading.</summary>
internal sealed partial class Changing : Module
{
    private readonly Dense output = new(1);
    private readonly Dense? extra = CodeOfChanging.HasExtra ? new(1) : null;

    protected override Tensor Compute(Tensor x) => CodeOfChanging.UsesExtra ? (x | output) + (x | extra!) : x | output;
}
