namespace HPD.ML.NeuralNetworks;

/// <summary>The columns a network reads, by name.</summary>
public sealed class Columns
{
    private readonly IReadOnlyDictionary<string, Tensor> _columns;

    internal Columns(IReadOnlyDictionary<string, Tensor> columns) => _columns = columns;

    public Tensor this[string name]
        => _columns.TryGetValue(name, out var column)
            ? column
            : throw new ArgumentException(
                $"The network reads column '{name}', but was given: {string.Join(", ", _columns.Keys)}. Add it to 'features'.");

    /// <summary>To call a network of several columns in your own step.</summary>
    public static implicit operator Columns(Dictionary<string, Tensor> columns) => new(columns);

    internal Tensor Only
        => _columns.Count == 1
            ? _columns.Values.First()
            : throw new InvalidOperationException(
                $"The network takes one column, but was given {_columns.Count}: {string.Join(", ", _columns.Keys)}. " +
                "Give Forward one parameter for each, or override Forward(Columns columns).");
}
