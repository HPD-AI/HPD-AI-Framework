namespace HPD.ML.NeuralNetworks;

using HPD.ML.Abstractions;

/// <summary>Rows to learn from, read into memory and checked.</summary>
internal sealed class RowTable
{
    private readonly Signature _signature;
    private readonly List<float[][]> _rows = [];
    private readonly List<float[]> _targets = [];

    /// <param name="purpose">Which data this is, for the errors.</param>
    public RowTable(IDataHandle data, string label, Signature signature, string purpose, Action throwIfCancelled)
    {
        _signature = signature;
        string[] columns = [.. signature.Features.Select(f => f.Name), label];
        foreach (string column in columns)
            Feature.Find(data.Schema, column);

        using var cursor = data.GetCursor(columns);
        while (cursor.MoveNext())
        {
            throwIfCancelled();
            int number = _rows.Count + 1;
            _rows.Add(signature.Read(cursor.Current, number));
            _targets.Add(signature.ReadTarget(cursor.Current, label, number));
        }
        if (_rows.Count == 0)
            throw NoRows(purpose);
    }

    public int Count => _rows.Count;

    public static InvalidOperationException NoRows(string purpose)
        => new($"The {purpose} data has no rows. Check where it comes from, and whether a step before this one drops them.");

    public Batch Batch(IReadOnlyList<int> rows)
    {
        var inputs = _signature.Batch([.. rows.Select(r => _rows[r])]);
        var target = new float[rows.Count * _signature.Outputs];
        for (int i = 0; i < rows.Count; i++)
            _targets[rows[i]].CopyTo(target, i * _signature.Outputs);
        return new(
            _signature.Features.Select((f, i) => (f.Name, inputs[i])).ToDictionary(),
            new(target, rows.Count, _signature.Outputs));
    }
}
