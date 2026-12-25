namespace HPD.ML.NeuralNetworks;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>A row with what the network says about it. Many rows share the arrays with the answers.</summary>
internal sealed class PredictedRow(ISchema schema, IRow source, Dictionary<string, Array> answers, int index) : IRow
{
    public ISchema Schema => schema;

    public T GetValue<T>(string columnName) where T : allows ref struct
        => !answers.TryGetValue(columnName, out var column) ? source.GetValue<T>(columnName)
            : RowValue.TryRead<T>(column, index, out var value) ? value
            : throw RowValue.Incompatible<T>(columnName, column.GetValue(index));

    public bool TryGetValue<T>(string columnName, out T value) where T : allows ref struct
        => answers.TryGetValue(columnName, out var column)
            ? RowValue.TryRead(column, index, out value)
            : source.TryGetValue(columnName, out value);
}
