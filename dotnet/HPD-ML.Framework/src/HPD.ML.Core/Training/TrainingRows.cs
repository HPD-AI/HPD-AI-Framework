namespace HPD.ML.Core;

using System.Runtime.CompilerServices;
using HPD.ML.Abstractions;

/// <summary>Some rows of features, one after another in memory, with their labels.</summary>
internal readonly struct RowBlock<TLabel>(float[] values, int at, TLabel[] labels, int labelAt, int first, int count, int width)
{
    /// <summary>The place of the first of these rows among all rows.</summary>
    public int First => first;
    public int Count => count;
    public int Width => width;

    public ReadOnlySpan<float> this[int row] => values.AsSpan(checked((at + row) * width), width);
    /// <summary>All of these rows, one after another.</summary>
    public ReadOnlySpan<float> Values => values.AsSpan(checked(at * width), checked(count * width));
    public TLabel Label(int row) => labels[labelAt + row];
}

/// <summary>
/// Rows to visit in an order: the k-th is at <see cref="Slots"/>[k] here, and is row <see cref="Ordinals"/>[k] of all
/// rows. It lasts until the next one.
/// </summary>
internal readonly struct OrderedRows<TLabel>(float[] values, TLabel[] labels, int[] slots, int[] ordinals, int count, int width)
{
    public int Count => count;
    public float[] Values => values;
    public TLabel[] Labels => labels;
    public int[] Slots => slots;
    public int[] Ordinals => ordinals;
    public ReadOnlySpan<float> Row(int slot) => values.AsSpan(checked(slot * width), width);
}

/// <summary>
/// The features and labels that a classical learner learns from, read through <see cref="TrainingPasses"/>. They are
/// held in arrays where they fit the pool's budget, and read again for every pass where they do not. Either way the rows
/// come in the same order and the same blocks, so that what is learned does not depend on the machine.
/// </summary>
internal sealed class TrainingRows<TLabel> : IDisposable where TLabel : unmanaged
{
    private const int RowsAtOnce = 4096;

    private readonly string _features;
    private readonly string? _label;
    private readonly Func<ColumnBatch, TLabel[]>? _labels;
    private readonly MissingNumbers _missing;
    private readonly BatchPool _pool;
    private readonly CancellationToken _ct;
    private readonly MemoryReservation _reservation;
    private TrainingPasses? _passes;
    private Func<TLabel, TLabel>? _map;
    private long[] _starts = [];                        // the rows before each block of the passes

    private TrainingRows(
        string features, string? label, Func<ColumnBatch, TLabel[]>? labels, MissingNumbers missing, BatchPool pool,
        CancellationToken ct)
        => (_features, _label, _labels, _missing, _pool, _ct, _reservation)
            = (features, label, labels, missing, pool, ct, pool.Reserve());

    public int Count { get; private set; }

    /// <summary>The number of values in a row.</summary>
    public int Width { get; private set; }

    /// <summary>All features, where they are held.</summary>
    public FeatureMatrix? Features { get; private set; }

    /// <summary>All labels, where they are held.</summary>
    public TLabel[]? Labels { get; private set; }

    /// <summary>Rows that are already in arrays.</summary>
    public static TrainingRows<TLabel> Held(FeatureMatrix features, TLabel[] labels, CancellationToken ct = default)
        => new("", null, null, MissingNumbers.Refuse, BatchPool.Shared, ct)
        {
            Features = features, Labels = labels, Count = features.Rows, Width = features.Width
        };

    public void Deconstruct(out FeatureMatrix features, out TLabel[] labels, out int width)
        => (features, labels, width) = (Features ?? throw new InvalidOperationException("The rows are not held."), Labels!, Width);

    /// <param name="labels">Reads and checks the labels of a batch.</param>
    /// <param name="check">Called once with each batch of rows, in order; it throws for rows that cannot be learned from.</param>
    /// <param name="bytesPerRow">What the learner keeps for each row beside its features and label.</param>
    /// <param name="others">Further columns that <paramref name="check"/> is to see.</param>
    /// <param name="hold">Whether to hold the rows if they fit; without it they are always read again.</param>
    public static TrainingRows<TLabel> Read(
        IDataHandle data, string featureColumn, string? labelColumn, Func<ColumnBatch, TLabel[]>? labels,
        Action<RowBlock<TLabel>, ColumnBatch>? check, CancellationToken ct, MissingNumbers missing = MissingNumbers.Refuse,
        int bytesPerRow = 0, BatchPool? pool = null, IReadOnlyList<string>? others = null, bool hold = true)
    {
        pool ??= BatchPool.Shared;
        var rows = new TrainingRows<TLabel>(featureColumn, labelColumn, labels, missing, pool, ct);
        try
        {
            rows.First(data, check, bytesPerRow, others ?? [], hold);
            return rows;
        }
        catch
        {
            rows.Dispose();
            throw;
        }
    }

    private void First(
        IDataHandle data, Action<RowBlock<TLabel>, ColumnBatch>? check, int bytesPerRow, IReadOnlyList<string> others,
        bool hold)
    {
        // Before any row, so that data without rows has the width too.
        var type = data.Schema[_features].Type;
        var held = type.Kind == DataKind.Large ? type.Element! : type;
        int? width = held.Kind == DataKind.Vector ? held.Size : held.IsNumber ? 1 : null;

        var values = new List<float[]>();
        var answers = new List<TLabel[]>();
        // Holding rows only saves reading them again: they are let go when reading needs the room.
        int dropped = 0;
        using var shortage = _pool.WhenShortLast(_ =>
        {
            if (Interlocked.Exchange(ref dropped, 1) != 0)
                return 0;
            long held = _reservation.Bytes;
            _reservation.Dispose();
            return held;
        });
        var starts = new List<long>();
        bool holding = hold;
        long count = 0, bytes = 0, most = AllRows.Most(_pool);
        string[] columns = [.. new[] { _features, _label }.Concat(others).OfType<string>().Distinct()];
        _passes = TrainingPasses.Read(data, columns, batch =>
        {
            _ct.ThrowIfCancellationRequested();
            var labels = _labels?.Invoke(batch) ?? [];
            var matrix = batch.ReadFeatures(_features, _missing, width);
            width ??= matrix.Width;
            while (starts.Count <= batch.Sequence)
                starts.Add(count);
            if (count + batch.Rows > int.MaxValue)
                throw new InvalidOperationException($"There are more than {int.MaxValue:N0} rows. Train on a part of the rows.");
            check?.Invoke(new(matrix.Values, 0, labels, 0, (int)count, batch.Rows, matrix.Width), batch);
            if (holding && Volatile.Read(ref dropped) == 0)
            {
                long more = batch.Rows * (matrix.Width * (long)sizeof(float) + Unsafe.SizeOf<TLabel>() + bytesPerRow);
                bytes += more;
                holding = bytes <= most && (count + batch.Rows) * matrix.Width <= Array.MaxLength && _reservation.TryGrow(more);
                if (holding)
                {
                    values.Add(matrix.Values);
                    answers.Add(labels);
                }
            }
            if (holding && Volatile.Read(ref dropped) != 0)
                holding = false;
            if (!holding)
            {
                values.Clear();
                answers.Clear();
                _reservation.Dispose();
            }
            count += batch.Rows;
        }, pool: _pool, ct: _ct);
        // From here on they stay.
        shortage.Dispose();
        if (holding && Volatile.Read(ref dropped) != 0)
            holding = false;
        if (!holding)
            _reservation.Dispose();

        Count = (int)_passes.Rows;
        Width = width ?? 0;
        _starts = [.. starts];
        if (!holding)
            return;
        Features = new(Join(values), Count, Width);
        Labels = Join(answers);
        // Where all rows are shuffled alike, or not at all, the passes have nothing more to give.
        if (_passes.Window is null)
        {
            _passes.Dispose();
            _passes = null;
        }

        static T[] Join<T>(List<T[]> parts)
        {
            if (parts is [var only])
                return only;
            var all = new T[parts.Sum(p => (long)p.Length)];
            int at = 0;
            foreach (var part in parts)
            {
                part.CopyTo(all, at);
                at += part.Length;
            }
            return all;
        }
    }

    /// <summary>All features, for a learner that needs every row at once.</summary>
    /// <exception cref="MemoryBudgetException">They do not fit the memory budget.</exception>
    public FeatureMatrix All(string learner)
        => Features ?? throw new MemoryBudgetException(
            $"{learner} needs all {Count:N0} rows of {Width} values in memory at once, and they do not fit the memory budget " +
            $"of {_pool.Budget:N0} bytes. Train on a part of the rows, or raise BatchPool.Shared.Budget.");

    /// <summary>Puts other labels in the place of those read, such as numbers of classes without gaps.</summary>
    public void MapLabels(Func<TLabel, TLabel> map)
    {
        if (Labels is { } labels)
            for (int i = 0; i < labels.Length; i++)
                labels[i] = map(labels[i]);
        else
            _map = map;
    }

    private (float[] Values, TLabel[] Labels) Convert(ColumnBatch batch)
    {
        var values = batch.ReadFeatures(_features, _missing, Width).Values;
        var labels = _labels?.Invoke(batch) ?? [];
        if (_map is not null)
            for (int i = 0; i < labels.Length; i++)
                labels[i] = _map(labels[i]);
        return (values, labels);
    }

    /// <summary>
    /// A pass in the rows' own order, in blocks of <paramref name="size"/> rows, the last may be smaller. With
    /// <paramref name="parallel"/>, several blocks are worked on at once, in any order.
    /// </summary>
    /// <param name="work">Gets a block's number and its rows.</param>
    public void Blocks(int size, bool parallel, Action<int, RowBlock<TLabel>> work)
    {
        int blocks = (int)((Count + (long)size - 1) / size);
        if (Features is { } features)
        {
            var labels = Labels!;
            if (blocks == 1 || !parallel)
                for (int b = 0; b < blocks; b++)
                    work(b, Held(b));
            else
                Parallelism.InBlocks(blocks, b => work(b, Held(b)));
            return;

            RowBlock<TLabel> Held(int b)
            {
                int first = b * size, count = Math.Min(size, Count - first);
                return new(features.Values, first, labels, first, first, count, Width);
            }
        }

        // As many blocks at once as there are cores to work on them and there is room for.
        using var room = _pool.Reserve();
        long blockBytes = Math.Min(size, Count) * (Width * (long)sizeof(float) + Unsafe.SizeOf<TLabel>());
        int atOnce = 1;
        while (parallel && atOnce < Environment.ProcessorCount && room.TryGrow(blockBytes))
            atOnce++;
        var reader = _passes!.Stored(size);
        try
        {
            var read = new List<(float[] Values, TLabel[] Labels, int First, int Count)>(atOnce);
            int number = 0, first = 0;
            while (true)
            {
                _ct.ThrowIfCancellationRequested();
                using (var batch = reader.NextAsync(_ct).AsTask().GetAwaiter().GetResult())
                    if (batch is not null)
                    {
                        var (values, labels) = Convert(batch);
                        read.Add((values, labels, first, batch.Rows));
                        first += batch.Rows;
                        if (read.Count < atOnce)
                            continue;
                    }
                if (read.Count == 0)
                    break;
                if (read.Count == 1)
                    Work(0);
                else
                    Parallelism.InBlocks(read.Count, Work);
                number += read.Count;
                read.Clear();
            }

            void Work(int i)
                => work(number + i, new(read[i].Values, 0, read[i].Labels, 0, read[i].First, read[i].Count, Width));
        }
        finally
        {
            reader.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>
    /// The rows one after another in their own order: all at once where they are held, and otherwise some thousands at a
    /// time. Each lasts until the next one.
    /// </summary>
    public IEnumerable<RowBlock<TLabel>> InOrder()
    {
        if (Features is { } features)
        {
            yield return new(features.Values, 0, Labels!, 0, 0, Count, Width);
            yield break;
        }

        var reader = _passes!.Stored(RowsAtOnce);
        try
        {
            for (int first = 0; ;)
            {
                _ct.ThrowIfCancellationRequested();
                RowBlock<TLabel> block;
                using (var batch = reader.NextAsync(_ct).AsTask().GetAwaiter().GetResult())
                {
                    if (batch is null)
                        break;
                    var (values, labels) = Convert(batch);
                    block = new(values, 0, labels, 0, first, batch.Rows, Width);
                    first += batch.Rows;
                }
                yield return block;
            }
        }
        finally
        {
            reader.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>
    /// A pass in a random order. Data that is shuffled fully is shuffled by <paramref name="random"/>; larger data is
    /// shuffled as <see cref="TrainingPasses.Shuffled"/> does, with a seed that <paramref name="random"/> gives.
    /// </summary>
    /// <exception cref="MemoryBudgetException">The rows that are shuffled together do not fit.</exception>
    public IEnumerable<OrderedRows<TLabel>> Shuffled(Random random)
    {
        if (_passes?.Window is null)
        {
            if (Features is null)
                throw new MemoryBudgetException(
                    $"The training data of {Count:N0} rows is shuffled fully, which does not fit the memory budget of " +
                    $"{_pool.Budget:N0} bytes. Raise BatchPool.Shared.Budget.");
            var all = Enumerable.Range(0, Count).ToArray();
            random.Shuffle(all);
            yield return new(Features.Values, Labels!, all, all, Count, Width);
            yield break;
        }

        // Rows that are held are not read again: a pass then only says which rows come, by the narrowest column.
        var reader = _passes.Shuffled(random.Next(), RowsAtOnce, columns: Features is null ? null : [_label ?? _features]);
        try
        {
            int[] slots = [.. Enumerable.Range(0, RowsAtOnce)], ordinals = new int[RowsAtOnce];
            float[] values = Features?.Values ?? new float[checked(RowsAtOnce * Width)];
            var labels = Labels ?? new TLabel[RowsAtOnce];
            ColumnBatch[]? batches = null;
            var converted = Array.Empty<(float[] Values, TLabel[] Labels)?>();
            while (_passes.Next(reader, _ct) is { } placed)
            {
                if (placed.Batches != batches)
                {
                    batches = placed.Batches;
                    converted = new (float[], TLabel[])?[batches.Length];
                }
                for (int i = 0; i < placed.Count; i++)
                {
                    var batch = placed.Batches[placed.Of[i]];
                    int row = placed.Rows[i];
                    ordinals[i] = checked((int)(_starts[batch.Sequence] + placed.Original[i]));
                    if (Features is not null)
                        continue;
                    var (from, answers) = converted[placed.Of[i]] ??= Convert(batch);
                    from.AsSpan(row * Width, Width).CopyTo(values.AsSpan(i * Width));
                    if (_labels is not null)
                        labels[i] = answers[row];
                }
                yield return new(values, labels, Features is null ? slots : ordinals, ordinals, placed.Count, Width);
            }
        }
        finally
        {
            reader.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>The rows at these places among all rows, one after another in the order asked for.</summary>
    public float[] Gather(ReadOnlySpan<int> places)
    {
        var gathered = new float[checked(places.Length * Width)];
        if (Features is { } features)
        {
            for (int i = 0; i < places.Length; i++)
                features[places[i]].CopyTo(gathered.AsSpan(i * Width));
            return gathered;
        }

        var wanted = places.ToArray();
        int[] order = [.. Enumerable.Range(0, wanted.Length)];
        Array.Sort((int[])wanted.Clone(), order);
        int next = 0;
        foreach (var block in InOrder())
        {
            for (; next < order.Length && wanted[order[next]] < block.First + block.Count; next++)
                block[wanted[order[next]] - block.First].CopyTo(gathered.AsSpan(order[next] * Width));
            if (next == order.Length)
                break;
        }
        return gathered;
    }

    public void Dispose()
    {
        _passes?.Dispose();
        _reservation.Dispose();
    }
}
