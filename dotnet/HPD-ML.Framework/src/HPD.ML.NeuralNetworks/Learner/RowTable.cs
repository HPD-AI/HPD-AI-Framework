namespace HPD.ML.NeuralNetworks;

using System.Runtime.ExceptionServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Rows to learn from, checked and in memory, except for what comes as a <see cref="LateValue"/>, such as photos.
/// Those are read when a batch needs them, and stay in memory only if there is plenty of room for all of them.
/// </summary>
internal sealed class RowTable
{
    private readonly Signature _signature;
    private readonly string _purpose;
    private readonly bool _checkSize;
    private readonly List<object[]> _rows = []; // for each feature a float[], or a LateValue
    private readonly List<float[]> _targets = [];
    private readonly List<Batch> _used = []; // one of each shape, to fill again
    private readonly bool _hasLate, _keepLate;

    /// <param name="purpose">Which data this is, for the errors.</param>
    /// <param name="checkSize">Whether features that are too large to learn from are an error.</param>
    public RowTable(IDataHandle data, string label, Signature signature, string purpose, bool checkSize, Action throwIfCancelled)
    {
        (_signature, _purpose, _checkSize) = (signature, purpose, checkSize);
        string[] columns = [.. signature.Features.Select(f => f.Name), label];
        foreach (string column in columns)
            Feature.Find(data.Schema, column);

        long lateBytes = 0;
        using var cursor = data.GetCursor(columns);
        while (cursor.MoveNext())
        {
            throwIfCancelled();
            var place = Place(_rows.Count);
            var row = signature.Keep(cursor.Current, place, check: true);
            for (int f = 0; f < row.Length; f++)
            {
                if (row[f] is not float[] numbers)
                    lateBytes += Tensor.Count(signature.Features[f].Shape) * (long)sizeof(float);
                else if (checkSize)
                    signature.CheckSize(numbers, f, place);
            }
            _rows.Add(row);
            _targets.Add(signature.ReadTarget(cursor.Current, label, place));
        }
        if (_rows.Count == 0)
            throw NoRows(purpose);
        _hasLate = lateBytes > 0;
        _keepLate = lateBytes <= MostKept;
    }

    /// <summary>How many bytes of late values stay in memory. The tests change it.</summary>
    internal static long MostKept { get; set; } = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 8;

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

        if (!_hasLate)
            for (int i = 0; i < rows.Count; i++)
                Fill(batch, i, rows[i]);
        else if (Cores.ForEach(rows.Count, i => Fill(batch, i, rows[i])) is { } failed)
            ExceptionDispatchInfo.Throw(failed.Error);
        return batch;

        int Width(int feature)
        {
            int width = 0;
            if (_signature.Features[feature].IsWords)
                foreach (int row in rows)
                    width = Math.Max(width, ((float[])_rows[row][feature]).Length);
            return _signature.Features[feature].Width(width);
        }
    }

    private void Fill(Batch batch, int place, int row)
    {
        for (int f = 0; f < _signature.Features.Length; f++)
            Feature.Fill(batch[_signature.Features[f].Name], place, Numbers(row, f));
        Feature.Fill(batch.Target, place, _targets[row]);
    }

    private float[] Numbers(int row, int feature)
    {
        if (_rows[row][feature] is float[] ready)
            return ready;

        var numbers = _signature.Read(_rows[row][feature], feature, Place(row));
        if (_checkSize)
            _signature.CheckSize(numbers, feature, Place(row));
        if (_keepLate)
            _rows[row][feature] = numbers;
        return numbers;
    }

    private RowPlace Place(int row) => new(row + 1, _purpose);
}
