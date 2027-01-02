namespace HPD.ML.NeuralNetworks;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Rows to learn from, read through <see cref="TrainingPasses"/>: checked in a first pass, and then made into the
/// batches of a network. Large values, such as photos, are read when a batch needs them; as many as there is plenty of
/// room for stay in memory.
/// </summary>
internal sealed class NetworkRows : IDisposable
{
    private readonly Signature _signature;
    private readonly string _label, _purpose;
    private readonly bool _checkSize;
    private readonly CancellationToken _ct;
    private readonly TrainingPasses _passes;
    private readonly ConditionalWeakTable<ColumnBatch, Bound> _bound = [];
    private readonly List<Batch> _used = [];   // one of each shape, to fill again

    // Large values that stay, by their row in the data: the block and the row in it.
    private readonly ConcurrentDictionary<(long Block, int Row, int Feature), float[]> _kept = new();
    private long _keptBytes;

    private ColumnBatch[]? _batches;
    private Bound?[] _of = [];

    /// <param name="purpose">Which data this is, for the errors.</param>
    /// <param name="checkSize">Whether features that are too large to learn from are an error.</param>
    /// <param name="fingerprint">Whether <see cref="Values"/> is wanted, for which large values are read.</param>
    public NetworkRows(
        IDataHandle data, string label, Signature signature, string purpose, bool checkSize, bool fingerprint,
        CancellationToken ct)
    {
        (_signature, _label, _purpose, _checkSize, _ct) = (signature, label, purpose, checkSize, ct);
        string[] columns = [.. signature.Features.Select(f => f.Name).Append(label).Distinct()];
        foreach (string column in columns)
            Feature.Find(data.Schema, column);

        var statistics = signature.Answer == Answer.Amount ? new VectorStatistics(label, signature.Outputs) : null;
        _passes = TrainingPasses.Read(
            data, columns, Check, statistics is null ? null : [statistics], fingerprint ? Fingerprint : null, ct: ct);
        try
        {
            Count = checked((int)_passes.Rows);
            if (Count == 0)
                throw NoRows(purpose);
            if (statistics is not null)
                LabelScaling = Scaling.Of(statistics.Result());
        }
        catch
        {
            _passes.Dispose();
            throw;
        }
    }

    /// <summary>How many bytes of large values stay in memory. The tests change it.</summary>
    internal static long MostKept { get; set; } = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 8;

    public int Count { get; }

    /// <summary>For amounts: the average and spread of the labels.</summary>
    public Scaling? LabelScaling { get; }

    /// <summary>A hash of every number that a network learns from here, row by row, if it was asked for.</summary>
    public string? Values => _passes.Values;

    /// <summary>See <see cref="TrainingPasses.Layout"/>.</summary>
    public string Layout => _passes.Layout;

    public static InvalidOperationException NoRows(string purpose)
        => new($"The {purpose} data has no rows. Check where it comes from, and whether a step before this one drops them.");

    /// <summary>A pass in the random order that the seed gives.</summary>
    public PlanReader Shuffled(int seed, int size, ReadPosition? from) => _passes.Shuffled(seed, size, from);

    /// <summary>A pass in the rows' own order.</summary>
    public PlanReader Stored(int size) => _passes.Stored(size);

    public PlanReader.PlacedRows? Next(PlanReader pass) => _passes.Next(pass, _ct);

    /// <param name="rows">Which ones.</param>
    /// <param name="reuse">Whether it may be a batch from before, filled again.</param>
    public Batch Batch(PlanReader.PlacedRows rows, bool reuse)
    {
        int count = rows.Count;
        var at = rows.Rows;
        // Bound once for all batches of a pass that are in memory together, and not for every row.
        if (rows.Batches != _batches)
        {
            _batches = rows.Batches;
            _of = new Bound[_batches.Length];
        }
        var bound = new Bound[count];
        bool late = false;
        for (int i = 0; i < count; i++)
        {
            bound[i] = _of[rows.Of[i]] ??= Of(_batches[rows.Of[i]]);
            late |= bound[i].HasLarge;
        }
        if (late)
            Load(count, i => (rows.Batches[rows.Of[i]], bound[i], at[i], rows.Original[i]));

        var features = _signature.Features;
        var widths = new int[features.Length];
        for (int f = 0; f < features.Length; f++)
        {
            int longest = 0;
            if (features[f].IsWords)
                for (int i = 0; i < count; i++)
                    longest = Math.Max(longest, bound[i].Parts[f].Row(at[i]).Length);
            widths[f] = features[f].Width(longest);
        }

        var batch = reuse ? _used.Find(b => b.Rows == count && features.Index().All(f => b[f.Item.Name].Data.Length == count * widths[f.Index])) : null;
        if (batch is null)
        {
            batch = new(
                features.Select((f, i) => (f.Name, f.Empty(count, widths[i]))).ToDictionary(),
                new(new float[Tensor.Count(_signature.TargetShape(count))], _signature.TargetShape(count)));
            if (reuse)
                _used.Add(batch);
        }

        for (int f = 0; f < features.Length; f++)
        {
            var values = batch[features[f].Name];
            for (int i = 0; i < count; i++)
                Feature.Fill(values, i, bound[i].Parts[f].Row(at[i]));
        }
        int width = _signature.TargetWidth;
        for (int i = 0; i < count; i++)
        {
            var labels = bound[i].Labels ??= Labels(rows.Batches[rows.Of[i]], bound[i]);
            if (width == 1)
                batch.Target.Data[i] = labels[at[i]];
            else
                labels.AsSpan(at[i] * width, width).CopyTo(batch.Target.Data.AsSpan(i * width, width));
        }
        if (late)
            for (int i = 0; i < count; i++)
                Unload(bound[i], at[i]);
        return batch;
    }

    private Bound Of(ColumnBatch batch)
        => _bound.GetValue(batch, b => new(_signature.Bind(b), _signature.Target(b, _label)));

    // Read for a whole batch at once: in order, which is much faster than a row here and a row there.
    private float[] Labels(ColumnBatch batch, Bound bound)
    {
        int width = _signature.TargetWidth;
        var labels = new float[batch.Rows * width];
        for (int row = 0; row < batch.Rows; row++)
            bound.Target.Read(row, Place(batch, row), labels.AsSpan(row * width, width));
        return labels;
    }

    private RowPlace Place(ColumnBatch batch, int row) => new(batch.Sources[row].Row + 1, _purpose);

    private void Check(ColumnBatch batch)
    {
        var bound = Of(batch);
        Span<float> target = new float[_signature.TargetWidth];
        for (int row = 0; row < batch.Rows; row++)
        {
            _ct.ThrowIfCancellationRequested();
            var place = Place(batch, row);
            foreach (var column in bound.Parts)
                column.Check(row, place, _checkSize, checkLarge: true);
            bound.Target.Read(row, place, target);
        }
    }

    // Each row's numbers with how many there are, so that lists of words of other lengths do not look the same. In
    // blocks, because many small pieces cost much more. Large values are read a few rows at a time.
    private void Fingerprint(ColumnBatch batch, IncrementalHash hash)
    {
        var bound = Of(batch);
        var block = new byte[1 << 16];
        int used = 0;
        var target = new float[_signature.TargetWidth];
        for (int start = 0; start < batch.Rows; start += 256)
        {
            _ct.ThrowIfCancellationRequested();
            int count = Math.Min(256, batch.Rows - start);
            if (bound.HasLarge)
                Load(count, i => (batch, bound, start + i, start + i));
            for (int row = start; row < start + count; row++)
            {
                foreach (var column in bound.Parts)
                    Add(column.Row(row));
                bound.Target.Read(row, Place(batch, row), target);
                Add(target);
                Unload(bound, row);
            }
        }
        hash.AppendData(block, 0, used);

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

    // Large values are read on several cores, unless they are still here, and are checked as they come.
    // Row is the place in the batch, and Of the row of its block, which is what a value stays by.
    private void Load(int count, Func<int, (ColumnBatch Batch, Bound Bound, int Row, int Of)> at)
    {
        var failed = Cores.ForEach(count, i =>
        {
            var (batch, bound, row, of) = at(i);
            for (int f = 0; f < bound.Parts.Length; f++)
            {
                var column = bound.Parts[f];
                if (!column.IsLarge)
                    continue;
                var key = (batch.Sequence, of, f);
                if (_kept.TryGetValue(key, out var kept))
                {
                    column.Put(row, kept);
                    continue;
                }
                column.Load(row, Place(batch, row), _checkSize);
                var numbers = column.Row(row).ToArray();
                long bytes = numbers.Length * (long)sizeof(float);
                if (Interlocked.Add(ref _keptBytes, bytes) > MostKept || !_kept.TryAdd(key, numbers))
                    Interlocked.Add(ref _keptBytes, -bytes);
            }
        });
        if (failed is { } error)
            ExceptionDispatchInfo.Throw(error.Error);
    }

    private static void Unload(Bound bound, int row)
    {
        foreach (var column in bound.Parts)
            column.Unload(row);
    }

    public void Dispose() => _passes.Dispose();

    /// <summary>The columns of one batch of the data in memory.</summary>
    private sealed class Bound(FeatureColumn[] parts, TargetColumn target)
    {
        public FeatureColumn[] Parts => parts;
        public TargetColumn Target => target;
        public float[]? Labels { get; set; }
        public bool HasLarge { get; } = parts.Any(p => p.IsLarge);
    }
}
