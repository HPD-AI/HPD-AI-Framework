namespace HPD.ML.NeuralNetworks;

/// <summary>Each number of the result comes from the numbers at the same place.</summary>
internal abstract class NumberByNumber(Op op) : Operation(op)
{
    public override bool InPlace => true;

    /// <summary>Whether, of inputs that are parts of a sum, the result is a part of one too.</summary>
    protected virtual bool KeepsParts(Tensor t, ReadOnlySpan<Entry> inputs) => false;

    public override Way Plan(Tensor t, ReadOnlySpan<Entry> inputs)
    {
        var each = new Use[inputs.Length];
        if (KeepsParts(t, inputs))
        {
            Array.Fill(each, Use.Partial);
            return new(Use.Partial, each);
        }

        foreach (var entry in inputs)
            if (entry.Holds == Holds.Split)
            {
                Array.Fill(each, Use.Split(entry.Axis));
                return new(Use.Split(entry.Axis), each);
            }
        return Way.Whole(t);
    }
}

internal sealed class Addition(Op op) : NumberByNumber(op)
{
    // Parts of a sum stay parts when parts are added.
    protected override bool KeepsParts(Tensor t, ReadOnlySpan<Entry> inputs)
    {
        foreach (var entry in inputs)
            if (entry.Holds != Holds.Partial)
                return false;
        return true;
    }

    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        add(t.Inputs[0], () => g);
        add(t.Inputs[1], () => Op == Op.Add ? g : -g);
    }
}

internal sealed class Multiplication() : NumberByNumber(Op.Multiply)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        Tensor a = t.Inputs[0], b = t.Inputs[1];
        add(a, () => g * b);
        add(b, () => g * a);
    }
}

internal sealed class Division() : NumberByNumber(Op.Divide)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        Tensor a = t.Inputs[0], b = t.Inputs[1];
        add(a, () => g / b);
        add(b, () => -(g * t / b));
    }
}

internal sealed class ScalarProduct() : NumberByNumber(Op.Scale)
{
    // And when a single part is scaled, such as a loss.
    protected override bool KeepsParts(Tensor t, ReadOnlySpan<Entry> inputs) => t.Length == 1 && inputs[0].Holds == Holds.Partial;

    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
        => add(t.Inputs[0], () => g * t.Value);
}

internal sealed class Exponential() : NumberByNumber(Op.Exp)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
        => add(t.Inputs[0], () => g * t);
}

internal sealed class Logarithm() : NumberByNumber(Op.Log)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
        => add(t.Inputs[0], () => g / t.Inputs[0]);
}

internal sealed class SquareRoot() : NumberByNumber(Op.Sqrt)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
        => add(t.Inputs[0], () => g / t * 0.5f);
}

internal sealed class SigmoidCurve() : NumberByNumber(Op.Sigmoid)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
        => add(t.Inputs[0], () => g * (t - t * t));
}

internal sealed class HyperbolicTangent() : NumberByNumber(Op.Tanh)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
        => add(t.Inputs[0], () => g * (1f - t * t));
}

internal sealed class Rectifier() : NumberByNumber(Op.Relu)
{
    // t is above 0 where its input is, and then nobody needs the input any more.
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
        => add(t.Inputs[0], () => Tensor.Where(t, g, 0f));
}

internal sealed class Cosine() : NumberByNumber(Op.Cos)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
        => add(t.Inputs[0], () => -(g * Tensor.Sin(t.Inputs[0])));
}

internal sealed class Sine() : NumberByNumber(Op.Sin)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
        => add(t.Inputs[0], () => g * Tensor.Cos(t.Inputs[0]));
}

internal sealed class Raising() : NumberByNumber(Op.Power)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        // 0 where it has no meaning: any number to the power of 0 stays 1, and a number that is not above 0 has no logarithm.
        Tensor a = t.Inputs[0], b = t.Inputs[1];
        add(a, () => Tensor.Where(Tensor.Equal(b, 0f), 0f, g * b * Tensor.Pow(a, b - 1f)));
        add(b, () => Tensor.Where(a > 0f, g * t * Tensor.Log(a), 0f));
    }
}

internal sealed class Selection() : NumberByNumber(Op.Select)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        var which = t.Inputs[0];
        add(t.Inputs[1], () => Tensor.Where(which, g, 0f));
        add(t.Inputs[2], () => Tensor.Where(which, 0f, g));
    }
}

/// <summary>The floats that stored numbers stand for. It cannot write over them: they are smaller.</summary>
internal sealed class Widening() : NumberByNumber(Op.Widen)
{
    public override bool InPlace => false;

    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
        => add(t.Inputs[0], () => g);
}

/// <summary>Whole numbers out of numbers: a small change of an input changes nothing.</summary>
internal sealed class Comparison(Op op) : NumberByNumber(op)
{
    public override bool HasGradient => false;
}
