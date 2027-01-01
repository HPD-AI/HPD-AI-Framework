namespace HPD.ML.NeuralNetworks;

using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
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

    /// <summary>
    /// A hash of every number that a network learns from here, row by row. Late values are read for it.
    /// </summary>
    public string Hash(Action throwIfCancelled)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var block = new byte[1 << 16];
        int used = 0;
        int features = _signature.Features.Length;
        var chunk = new float[Math.Min(_rows.Count, 256) * features][];
        for (int start = 0; start < _rows.Count; start += 256)
        {
            throwIfCancelled();
            int count = Math.Min(256, _rows.Count - start), first = start;
            void Get(int i)
            {
                for (int f = 0; f < features; f++)
                    chunk[i * features + f] = Numbers(first + i, f);
            }
            if (!_hasLate)
                for (int i = 0; i < count; i++)
                    Get(i);
            else if (Cores.ForEach(count, Get) is { } failed)
                ExceptionDispatchInfo.Throw(failed.Error);

            for (int i = 0; i < count; i++)
            {
                for (int f = 0; f < features; f++)
                    Add(chunk[i * features + f]);
                Add(_targets[first + i]);
            }
        }
        hash.AppendData(block, 0, used);
        return $"{_rows.Count} rows, {Convert.ToHexString(hash.GetHashAndReset())}";

        // With how many there are, so that lists of words of other lengths do not look the same. In blocks, because
        // many small pieces cost much more.
        void Add(float[] numbers)
        {
            int length = numbers.Length;
            Append(MemoryMarshal.AsBytes(new ReadOnlySpan<int>(in length)));
            Append(MemoryMarshal.AsBytes(numbers.AsSpan()));
        }

        void Append(ReadOnlySpan<byte> bytes)
        {
            if (used + bytes.Length > block.Length)
            {
                hash.AppendData(block, 0, used);
                used = 0;
            }
            if (bytes.Length > block.Length)
                hash.AppendData(bytes);
            else
            {
                bytes.CopyTo(block.AsSpan(used));
                used += bytes.Length;
            }
        }
    }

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
                new(new float[Tensor.Count(_signature.TargetShape(rows.Count))], _signature.TargetShape(rows.Count)));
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
