namespace HPD.ML.NeuralNetworks.Tests;

using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>Moves every weight by its gradient times rate, so that results can be worked out by hand.</summary>
internal sealed class Plain(float rate = 1) : Optimizer
{
    protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory) => weight - gradient * rate;
}

/// <summary>One weight per feature, starting at 0, and nothing else.</summary>
internal sealed partial class Linear : Module
{
    private readonly Weight weights = new(Start.Zeros);

    public override Tensor Forward(Tensor x) => MatMul(x, weights.Of(x.Shape[^1], 1));
}

/// <summary>Learns the size of the error, not its square.</summary>
internal sealed partial class SizeOfError : Module
{
    private readonly Linear linear = new();

    public override Tensor Forward(Tensor x) => x | linear;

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

    public override Tensor Forward(Tensor x) => Tanh(Mean(x | meaning, 1)) | Flatten | output;
}

/// <summary>Several amounts at once.</summary>
internal sealed partial class Amounts(int count) : Module
{
    private readonly Dense hidden = new(8), output = new(count);

    public override Tensor Forward(Tensor x) => x | hidden | Tanh | output;
}

/// <summary>What people write by mistake.</summary>
internal sealed partial class Mistaken(string mistake) : Module
{
    private readonly State state = new();
    private readonly Dense output = new(1);
    private readonly Func<Tensor, Tensor> hiding = Hide();

    public override Tensor Forward(Tensor x)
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
