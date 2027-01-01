namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Adds to each position of a row learned numbers that say where it is, as transformers need. It takes rows, positions and
/// width, and gives the same shape.
/// </summary>
/// <remarks>
/// While predicting it counts what it has been given, so that a text can be fed bit by bit, as to a
/// <see cref="MultiHeadAttention"/> that remembers. <see cref="Step.ClearCaches"/> starts a new text. Training takes whole
/// texts, which start at the first position.
/// </remarks>
/// <param name="most">The longest text, in positions.</param>
public sealed partial class Positions(int most) : Module
{
    private readonly Weight table = new() { StaysFloat = true };
    private readonly Cache read = new() { PerRow = false };

    /// <summary>The learned numbers: positions by width.</summary>
    public Weight Table => table;

    protected override Tensor Compute(Tensor x)
    {
        if (x.Shape.Count != 3)
            throw new ArgumentException($"Positions takes rows, positions and width, not {x}.");
        int length = x.Shape[1], width = x.Shape[2];

        var at = Tensor.Range(length);
        if (!Recording.Current!.Training)
        {
            Recording.Current.Room = Math.Min(Recording.Current.Room, most);
            var before = read.Of(1);
            read.Set(before + length);
            at += before;
        }

        // A position beyond the longest is NaN, as for any table.
        return x + Tensor.Take(table.Of(most, width), at);
    }
}
