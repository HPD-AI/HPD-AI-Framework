namespace HPD.ML.NeuralNetworks;

using HPD.ML.Abstractions;

/// <summary>Rows to learn from, read into memory and checked.</summary>
internal sealed class RowTable
{
    private readonly Signature _signature;
    private readonly List<float[][]> _rows = [];
    private readonly List<float[]> _targets = [];
    private readonly List<Batch> _used = []; // one of each shape, to fill again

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

    /// <param name="rows">Which ones.</param>
    /// <param name="reuse">Whether it may be a batch from before, filled again.</param>
    public Batch Batch(ArraySegment<int> rows, bool reuse)
    {
        int[] widths = [.. _signature.Features.Select((_, i) => Width(i))];
        var batch = reuse ? _used.Find(b => b.Rows == rows.Count && _signature.Features.Index().All(f => b[f.Item.Name].Data.Length == rows.Count * widths[f.Index])) : null;
        if (batch is null)
        {
            batch = new(
                _signature.Features.Select((f, i) => (f.Name, f.Empty(rows.Count, widths[i]))).ToDictionary(),
                new(new float[rows.Count * _signature.Outputs], rows.Count, _signature.Outputs));
            if (reuse)
                _used.Add(batch);
        }

        for (int i = 0; i < rows.Count; i++)
        {
            for (int f = 0; f < _signature.Features.Length; f++)
                Feature.Fill(batch[_signature.Features[f].Name], i, _rows[rows[i]][f]);
            Feature.Fill(batch.Target, i, _targets[rows[i]]);
        }
        return batch;

        int Width(int feature)
        {
            int width = 0;
            foreach (int row in rows)
                width = Math.Max(width, _rows[row][feature].Length);
            return _signature.Features[feature].Width(width);
        }
    }
}
