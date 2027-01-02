namespace HPD.ML.Core;

using System.Security.Cryptography;
using System.Text;
using HPD.ML.Abstractions;

/// <summary>
/// Data in memory as batches of one size, except the last. It is ordinary .NET memory: keep it as long as you like, and
/// there is nothing to dispose.
/// </summary>
public sealed class Table : ScanNode
{
    private const int DefaultBatchRows = 4096;

    private readonly ColumnBatch[] _batches;
    private readonly int _size;
    private readonly long _rows;
    private Lazy<ulong?>? _version;

    private Table(DataSchema schema, ColumnBatch[] batches)
    {
        Schema = schema;
        _batches = batches;
        _size = Math.Max(batches.Length > 0 ? batches[0].Rows : 0, 1);
        _rows = batches.Sum(b => (long)b.Rows);
    }

    public override DataSchema Schema { get; }
    public IReadOnlyList<ColumnBatch> Batches => _batches;
    public override int BlockCount => _batches.Length;
    public override long BlockStart(int block) => block == _batches.Length ? _rows : (long)block * _size;
    public override int DefaultWindow => 0;
    protected internal override bool IsImmediate => true;

    /// <summary>The shape only: tables of the same columns and rows are shuffled alike, whatever their values.</summary>
    /// <remarks>Their values are told apart by <see cref="Version"/>.</remarks>
    public override ulong Identity => SeededRandom.Key(
        [(ulong)_rows, (ulong)_size, .. Schema.Fields.Select(f => StreamNode.Hash(f.Name)), .. Schema.Fields.Select(f => (ulong)f.Type.Kind)]);

    /// <summary>
    /// A hash of all values, made when a saved position first asks for it. Null with large values, which are not read for it.
    /// </summary>
    public override ulong? Version => (_version ??= new(ContentHash)).Value;

    private ulong? ContentHash()
    {
        if (Schema.Fields.Any(f => PlanText.HoldsLarge(f.Type)))
            return null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var field in Schema.Fields)
            if (field.Type.Categories is { } map)
                for (int i = 0; i < map.Count; i++)
                    hash.AppendData(Encoding.UTF8.GetBytes($"{map[i].Length}:{map[i]}"));
        var serializer = new BatchSerializer();
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        foreach (var batch in _batches)
            for (int c = 0; c < batch.Schema.Count; c++)
            {
                bytes.SetLength(0);
                serializer.Write(batch[c], writer);
                writer.Flush();
                hash.AppendData(bytes.GetBuffer(), 0, (int)bytes.Length);
            }
        return BitConverter.ToUInt64(hash.GetHashAndReset());
    }

    /// <summary>A table of these columns, which it takes: do not use them afterwards.</summary>
    public static Table From(params ReadOnlySpan<(string Name, ColumnData Values)> columns)
    {
        var fields = new DataField[columns.Length];
        var data = new ColumnData[columns.Length];
        for (int i = 0; i < columns.Length; i++)
            (fields[i], data[i]) = (new(columns[i].Name, columns[i].Values.Type), columns[i].Values);
        var schema = new DataSchema(fields);
        var moved = new Dictionary<Block, Block>();
        using var given = new ColumnBatch(schema, data);
        var all = given.Keep(moved);
        var batches = new ColumnBatch[(all.Rows + DefaultBatchRows - 1L) / DefaultBatchRows];
        for (int b = 0; b < batches.Length; b++)
        {
            int start = b * DefaultBatchRows;
            using var slice = all.Slice(start, Math.Min(DefaultBatchRows, all.Rows - start));
            batches[b] = slice.Keep(moved);
        }
        return new(schema, batches);
    }

    /// <summary>
    /// A table of copies of these arrays, one value for each row; null is missing. See
    /// <see cref="ColumnData.FromArray"/> for the types.
    /// </summary>
    public static Table From(params ReadOnlySpan<(string Name, Array Values)> columns)
    {
        var data = new (string, ColumnData)[columns.Length];
        for (int i = 0; i < columns.Length; i++)
            data[i] = (columns[i].Name, ColumnData.FromArray(columns[i].Values));
        return From((ReadOnlySpan<(string, ColumnData)>)data);
    }

    /// <summary>
    /// A table of the rows of these batches, which it takes: do not use them afterwards. Batches of one size are kept;
    /// others are copied into batches of <paramref name="batchRows"/> rows.
    /// </summary>
    public static Table From(DataSchema schema, IEnumerable<ColumnBatch> batches, int batchRows = DefaultBatchRows, BatchPool? pool = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchRows);
        var moved = new Dictionary<Block, Block>();
        var given = new List<ColumnBatch>();
        foreach (var batch in batches)
            using (batch)
            {
                schema.CheckSameColumns(batch.Schema);
                given.Add(batch.Keep(moved));
            }
        bool even = given.Count == 0 || given.Take(given.Count - 1).All(b => b.Rows == given[0].Rows && b.Rows > 0)
            && given[^1].Rows > 0 && given[^1].Rows <= given[0].Rows;
        if (even)
            return new(schema, [.. given]);

        long rows = given.Sum(b => (long)b.Rows);
        var result = new List<ColumnBatch>();
        for (long start = 0; start < rows; start += batchRows)
        {
            var indices = new long[Math.Min(batchRows, rows - start)];
            for (int i = 0; i < indices.Length; i++)
                indices[i] = start + i;
            using var gathered = ColumnBatch.Gather(given, indices, pool: pool);
            result.Add(gathered.Keep(moved));
        }
        return new(schema, [.. result]);
    }

    /// <summary>Any rows as one batch, in the order given; -1 gives a row of missing values.</summary>
    public ColumnBatch Gather(ReadOnlySpan<long> indices, BatchPool? pool = null)
        => ColumnBatch.Gather(_batches, indices, pool: pool);

    public override ValueTask<ColumnBatch> ReadBlockAsync(
        int block, IReadOnlyList<int> columns, IReadOnlyList<Expr<bool>> filters, BatchPool pool, CancellationToken ct)
    {
        var source = _batches[block];
        var data = new ColumnData[columns.Count];
        for (int i = 0; i < data.Length; i++)
            data[i] = source[columns[i]].Retain();
        var schema = new DataSchema(columns.Select(c => Schema[c]));
        return new(new ColumnBatch(schema, data, source.Rows, block, source.Sources));
    }
}
