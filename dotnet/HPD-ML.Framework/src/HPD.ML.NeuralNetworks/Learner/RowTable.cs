namespace HPD.ML.NeuralNetworks;

using HPD.ML.Abstractions;

/// <summary>Rows to learn from, read into memory and checked.</summary>
internal sealed class RowTable
{
    private readonly Signature _signature;
    private readonly List<float[][]> _rows = [];
    private readonly List<float[]> _targets = [];

    /// <param name="purpose">Which data this is, for the errors.</param>
    /// <param name="checkSize">Whether features that are too large to learn from are an error.</param>
    public RowTable(IDataHandle data, string label, Signature signature, string purpose, bool checkSize, Action throwIfCancelled)
    {
        _signature = signature;
        string[] columns = [.. signature.Features.Select(f => f.Name), label];
        foreach (string column in columns)
            Feature.Find(data.Schema, column);

        using var cursor = data.GetCursor(columns);
        while (cursor.MoveNext())
        {
            throwIfCancelled();
            var place = new RowPlace(_rows.Count + 1, purpose);
            var row = signature.Read(cursor.Current, place);
            if (checkSize)
                signature.CheckSize(row, place);
            _rows.Add(row);
            _targets.Add(signature.ReadTarget(cursor.Current, label, place));
        }
        if (_rows.Count == 0)
            throw NoRows(purpose);
    }

    public int Count => _rows.Count;

    /// <summary>The label of every row, in its own units.</summary>
    public IReadOnlyList<float[]> Targets => _targets;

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
