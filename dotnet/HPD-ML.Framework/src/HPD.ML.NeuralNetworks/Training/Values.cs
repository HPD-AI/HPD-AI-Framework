namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Real numbers, going into and out of a step. An ordinary <c>if</c> works on them, in contrast to a
/// <see cref="Tensor"/>, which only describes a computation.
/// </summary>
public sealed class Values
{
    /// <param name="data">The numbers. For rows and columns, one row after another.</param>
    /// <param name="shape">How many there are on each axis, at least 1. Leave it out for a single number.</param>
    public Values(float[] data, params int[] shape)
    {
        Tensor.Checked(shape);
        if (data.Length != Tensor.Count(shape))
            throw new ArgumentException(
                $"{data.Length} numbers do not fill {Tensor.Describe(shape)}, which takes {Tensor.Count(shape)}. Give a shape that fits.");
        Data = data;
        Shape = shape;
    }

    /// <summary>All numbers, one row after another.</summary>
    public float[] Data { get; }

    /// <summary>How many there are on each axis: for a table, rows and columns.</summary>
    public int[] Shape { get; }

    /// <summary>
    /// Whether its first axis is the rows of the batch, which several devices share among them. It is, unless you say
    /// otherwise, such as for a table that every row reads: <c>new Values(table, 100, 8) { PerRow = false }</c>. What a
    /// step gives is the same either way; this only decides what is split. A single number has no rows.
    /// </summary>
    public bool PerRow { get; init; } = true;

    /// <summary>A single number.</summary>
    public static implicit operator Values(float value) => new([value]);

    /// <summary>The number, if it is a single one.</summary>
    public static implicit operator float(Values values)
        => values.Data.Length == 1
            ? values.Data[0]
            : throw new InvalidOperationException($"This is {values}: {values.Data.Length} numbers, not one. Use Data.");

    public override string ToString() => Tensor.Describe(Shape);
}
