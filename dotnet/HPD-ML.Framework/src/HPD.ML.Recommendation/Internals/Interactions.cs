namespace HPD.ML.Recommendation;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Some rows of user, item and number, as places in the lists of ids.</summary>
internal readonly record struct InteractionBlock(int[] Users, int[] Items, double[] Values, int Count);

/// <summary>
/// The training or validation rows in their order, as places and numbers: in arrays where they and what is made of them
/// fit the memory budget, and otherwise in a table that is written to disk when the pool is short of memory.
/// </summary>
internal sealed class Interactions : IDisposable
{
    /// <summary>What training makes of a row that is held: its places and number, and their sorted copies.</summary>
    private const int BytesPerRow = 60;

    public static readonly DataSchema Schema = new(
        [new DataField("User", DataType.Int32), new DataField("Item", DataType.Int32), new DataField("Value", DataType.Float64)]);

    private readonly MemoryReservation _memory = BatchPool.Shared.Reserve();
    private List<InteractionBlock>? _blocks = [];
    private SpillTable? _spill;

    public long Count { get; private set; }

    /// <summary>Whether the rows are in arrays, which <see cref="Blocks"/> then gives as one.</summary>
    public bool IsHeld => _spill is null;

    public IDataHandle Table => _spill ?? throw new InvalidOperationException("The rows are held.");

    /// <summary>Takes the next rows; the arrays may be longer than their number.</summary>
    public void Add(InteractionBlock block)
    {
        if (block.Count == 0)
            return;
        Count += block.Count;
        if (Count > int.MaxValue)
            throw new InvalidOperationException($"There are more than {int.MaxValue:N0} rows. Train on a part of the rows.");
        if (_blocks is not null)
        {
            long bytes = block.Count * (long)BytesPerRow;
            if (_memory.Bytes + bytes <= AllRows.Most(BatchPool.Shared) && _memory.TryGrow(bytes))
            {
                _blocks.Add(block);
                return;
            }
            _spill = new SpillTable(Schema);
            foreach (var held in _blocks)
                Write(held);
            _blocks = null;
            _memory.Dispose();
        }
        Write(block);
    }

    private void Write(InteractionBlock block)
    {
        int count = block.Count;
        _spill!.Add(new(Schema,
        [
            ColumnData.From<int>(block.Users.AsSpan(0, count), pool: BatchPool.Shared),
            ColumnData.From<int>(block.Items.AsSpan(0, count), pool: BatchPool.Shared),
            ColumnData.From<double>(block.Values.AsSpan(0, count), pool: BatchPool.Shared)
        ], count));
    }

    /// <summary>All rows in their order. Where they are held, all in one block.</summary>
    public IEnumerable<InteractionBlock> Blocks(CancellationToken ct)
    {
        if (_blocks is not null)
        {
            yield return Join();
            yield break;
        }
        foreach (var batch in _spill!.Batches(ct: ct))
            using (batch)
                yield return new(
                    batch.Column<int>("User").Values.ToArray(), batch.Column<int>("Item").Values.ToArray(),
                    batch.Column<double>("Value").Values.ToArray(), batch.Rows);
    }

    private InteractionBlock Join()
    {
        if (_blocks is [var only] && only.Count == only.Users.Length && only.Count == only.Items.Length
            && only.Count == only.Values.Length)
            return only;
        var all = new InteractionBlock(new int[Count], new int[Count], new double[Count], (int)Count);
        int at = 0;
        foreach (var block in _blocks!)
        {
            block.Users.AsSpan(0, block.Count).CopyTo(all.Users.AsSpan(at));
            block.Items.AsSpan(0, block.Count).CopyTo(all.Items.AsSpan(at));
            block.Values.AsSpan(0, block.Count).CopyTo(all.Values.AsSpan(at));
            at += block.Count;
        }
        _blocks.Clear();
        _blocks.Add(all);
        return all;
    }

    public void Dispose()
    {
        _spill?.Dispose();
        _memory.Dispose();
    }
}
