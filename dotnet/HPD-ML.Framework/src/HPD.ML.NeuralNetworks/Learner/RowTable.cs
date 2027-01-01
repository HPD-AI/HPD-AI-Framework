namespace HPD.ML.NeuralNetworks;

using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Rows to learn from, checked and in memory, except for large values, such as photos. Those are read when a batch needs
/// them, and stay in memory only if there is plenty of room for all of them.
/// </summary>
internal sealed class RowTable : IDisposable
{
    private readonly Signature _signature;
    private readonly string _purpose;
    private readonly bool _checkSize;
    private readonly Table _data;
    private readonly FeatureColumn[][] _parts; // for each batch of the data
    private readonly int _size;                // the rows of each batch but the last
    private readonly float[] _targets;
    private readonly List<Batch> _used = [];   // one of each shape, to fill again
    private readonly bool _hasLate, _keepLate;

    /// <param name="purpose">Which data this is, for the errors.</param>
    /// <param name="checkSize">Whether features that are too large to learn from are an error.</param>
    public RowTable(IDataHandle data, string label, Signature signature, string purpose, bool checkSize, CancellationToken ct)
    {
        (_signature, _purpose, _checkSize) = (signature, purpose, checkSize);
        string[] columns = [.. signature.Features.Select(f => f.Name).Append(label).Distinct()];
        foreach (string column in columns)
            Feature.Find(data.Schema, column);

        _data = data.ToTable(new() { Columns = columns }, ct);
        try
        {
            Count = checked((int)_data.RowCount!.Value);
            if (Count == 0)
                throw NoRows(purpose);
            _size = _data.Batches[0].Rows;
            _parts = new FeatureColumn[_data.Batches.Count][];
            _targets = new float[checked(Count * signature.TargetWidth)];

            long lateBytes = 0;
            int row = 0;
            for (int b = 0; b < _parts.Length; b++)
            {
                var batch = _data.Batches[b];
                _parts[b] = signature.Bind(batch);
                var target = signature.Target(batch, label);
                for (int i = 0; i < batch.Rows; i++, row++)
                {
                    ct.ThrowIfCancellationRequested();
                    var place = new RowPlace(batch.Sources[i].Row + 1, purpose);
                    foreach (var column in _parts[b])
                    {
                        column.Check(i, place, checkSize, checkLarge: true);
                        if (column.IsLarge)
                            lateBytes += Math.Max(1, Tensor.Count(column.Feature.Shape)) * (long)sizeof(float);
                    }
                    target.Read(i, place, _targets.AsSpan(row * signature.TargetWidth, signature.TargetWidth));
                }
            }
            _hasLate = lateBytes > 0;
            _keepLate = lateBytes <= MostKept;
        }
        catch
        {
            _data.Dispose();
            throw;
        }
    }

    /// <summary>How many bytes of large values stay in memory. The tests change it.</summary>
    internal static long MostKept { get; set; } = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 8;

    public int Count { get; }

    /// <summary>The labels of all rows, in their own units, one row after another.</summary>
    public ReadOnlySpan<float> Targets => _targets;

    public void Dispose() => _data.Dispose();

    /// <summary>
    /// A hash of every number that a network learns from here, row by row. Large values are read for it.
    /// </summary>
    public string Hash(Action throwIfCancelled)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var block = new byte[1 << 16];
        int used = 0;
        var rows = new int[Math.Min(Count, 256)];
        for (int start = 0; start < Count; start += 256)
        {
            throwIfCancelled();
            var chunk = rows.AsSpan(0, Math.Min(256, Count - start));
            for (int i = 0; i < chunk.Length; i++)
                chunk[i] = start + i;
            Load(rows, chunk.Length);
            foreach (int row in chunk)
            {
                foreach (var column in _parts[row / _size])
                    Add(column.Row(row % _size));
                Add(Target(row));
            }
            Release(chunk);
        }
        hash.AppendData(block, 0, used);
        return $"{Count} rows, {Convert.ToHexString(hash.GetHashAndReset())}";

        // With how many there are, so that lists of words of other lengths do not look the same. In blocks, because
        // many small pieces cost much more.
        void Add(ReadOnlySpan<float> numbers)
        {
            int length = numbers.Length;
            Append(MemoryMarshal.AsBytes(new ReadOnlySpan<int>(in length)));
            Append(MemoryMarshal.AsBytes(numbers));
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
        if (_hasLate)
            Load(rows.Array!, rows.Count, rows.Offset);
        var features = _signature.Features;
        var widths = new int[features.Length];
        for (int f = 0; f < features.Length; f++)
        {
            int longest = 0;
            if (features[f].IsWords)
                foreach (int row in rows)
                    longest = Math.Max(longest, _parts[row / _size][f].Row(row % _size).Length);
            widths[f] = features[f].Width(longest);
        }

        var batch = reuse ? _used.Find(b => b.Rows == rows.Count && features.Index().All(f => b[f.Item.Name].Data.Length == rows.Count * widths[f.Index])) : null;
        if (batch is null)
        {
            batch = new(
                features.Select((f, i) => (f.Name, f.Empty(rows.Count, widths[i]))).ToDictionary(),
                new(new float[Tensor.Count(_signature.TargetShape(rows.Count))], _signature.TargetShape(rows.Count)));
            if (reuse)
                _used.Add(batch);
        }

        for (int f = 0; f < features.Length; f++)
        {
            var values = batch[features[f].Name];
            for (int i = 0; i < rows.Count; i++)
                Feature.Fill(values, i, _parts[rows[i] / _size][f].Row(rows[i] % _size));
        }
        for (int i = 0; i < rows.Count; i++)
            Feature.Fill(batch.Target, i, Target(rows[i]));
        Release(rows);
        return batch;
    }

    private ReadOnlySpan<float> Target(int row) => _targets.AsSpan(row * _signature.TargetWidth, _signature.TargetWidth);

    // Large values are read on several cores, and are checked as they come.
    private void Load(int[] rows, int count, int offset = 0)
    {
        if (!_hasLate)
            return;
        var failed = Cores.ForEach(count, i =>
        {
            int row = rows[offset + i];
            int b = row / _size, at = row % _size;
            foreach (var column in _parts[b])
                column.Load(at, new(_data.Batches[b].Sources[at].Row + 1, _purpose), _checkSize);
        });
        if (failed is { } error)
            ExceptionDispatchInfo.Throw(error.Error);
    }

    private void Release(ReadOnlySpan<int> rows)
    {
        if (!_hasLate || _keepLate)
            return;
        foreach (int row in rows)
            foreach (var column in _parts[row / _size])
                column.Unload(row % _size);
    }
}
