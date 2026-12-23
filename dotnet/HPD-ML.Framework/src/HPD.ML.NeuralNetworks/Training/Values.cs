namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Real numbers, going into and out of a step. An ordinary <c>if</c> works on them, in contrast to a
/// <see cref="Tensor"/>, which only describes a computation.
/// </summary>
public sealed class Values
{
    /// <param name="data">The numbers. For rows and columns, one row after another.</param>
    /// <param name="shape">How many there are on each axis. Leave it out for a single number.</param>
    public Values(float[] data, params int[] shape)
    {
        if (data.Length != Tensor.Count(shape))
            throw new ArgumentException(
                $"{data.Length} numbers do not fill {Tensor.Describe(shape)}, which takes {Tensor.Count(shape)}. Give a shape that fits.");
        Data = data;
        Shape = shape;
    }

    public float[] Data { get; }
    public int[] Shape { get; }

    public static implicit operator Values(float value) => new([value]);

    public static implicit operator float(Values values)
        => values.Data.Length == 1
            ? values.Data[0]
            : throw new InvalidOperationException($"This is {values}: {values.Data.Length} numbers, not one. Use Data.");

    public override string ToString() => Tensor.Describe(Shape);
}
