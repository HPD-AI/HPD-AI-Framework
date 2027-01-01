namespace HPD.ML.NeuralNetworks;

/// <summary>Some rows that go through the network together: a value for each column, and the target.</summary>
public sealed class Batch
{
    private readonly Dictionary<string, Values> _columns;

    internal Batch(Dictionary<string, Values> columns, Values target)
    {
        _columns = columns;
        Target = target;
    }

    /// <summary>
    /// What the network should give: 1 or 0 for yes/no, as [rows, 1]; the number of the right class, as [rows], which is
    /// what <see cref="Losses.Classes"/> takes; or the amounts, as [rows, amounts].
    /// </summary>
    public Values Target { get; }

    /// <summary>How many rows are in it.</summary>
    public int Rows => Target.Shape[0];

    /// <summary>The numbers of a column in 'features'.</summary>
    public Values this[string column]
        => _columns.TryGetValue(column, out var values)
            ? values
            : throw new ArgumentException(
                $"There is no column '{column}' here, only: {string.Join(", ", _columns.Keys)}. Add it to 'features'.");
}
