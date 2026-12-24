namespace HPD.ML.Core;

using System.Runtime.ExceptionServices;
using HPD.ML.Abstractions;

/// <summary>Columns that a step computes from others of the same row. See <see cref="ColumnsDataHandle"/>.</summary>
internal abstract class ComputedColumns(params string[] reads)
{
    /// <summary>The columns of the input that they are computed from.</summary>
    public string[] Reads => reads;

    public abstract IReadOnlyCollection<string> Names { get; }

    /// <summary>
    /// The same columns for one pass over the rows, in which <see cref="Fill"/> may be called for one part of them after
    /// another. Null if they can only be computed for all rows, or by the cursor.
    /// </summary>
    public virtual ComputedColumns? InParts() => null;

    /// <summary>Computes some of them for one row after another.</summary>
    /// <param name="kept">The other columns, with their names in the input.</param>
    public abstract IRowCursor Cursor(IRowCursor input, ISchema schema, Dictionary<string, string> kept, string[] names);

    /// <summary>Computes some of them for all rows.</summary>
    public abstract Dictionary<string, Array> Fill(
        InMemoryDataHandle input, ISchema schema, string[] names, Action? beforeEachRow);

    /// <summary>One column. Several threads call <paramref name="compute"/> at once, and it must not keep the row.</summary>
    public static ComputedColumns One<T>(string name, string read, Func<IRow, T> compute)
        => new ComputedColumns<T>([read], () => compute).Give(name, value => value);
}

/// <summary>Columns that all come from one value, such as a score and the class that it means.</summary>
/// <param name="reads">The columns of the input that the value is computed from.</param>
/// <param name="start">
/// Gives the function for one pass over the rows. The first row is done alone, and after it several threads call the
/// function at once. So it may only remember something of the first row. It must not keep a row.
/// </param>
internal sealed class ComputedColumns<TValue>(string[] reads, Func<Func<IRow, TValue>> start) : ComputedColumns(reads)
{
    private const int RowsInBlock = 512;
    private Dictionary<string, Output> _outputs = [];

    public override IReadOnlyCollection<string> Names => _outputs.Keys;

    /// <summary>Adds a column. If <typeparamref name="T"/> is object, the schema tells how it is stored.</summary>
    public ComputedColumns<TValue> Give<T>(string name, Func<TValue, T> from)
    {
        _outputs.Add(name, new Output<T>(from));
        return this;
    }

    public override ComputedColumns InParts()
    {
        var compute = start();
        return new ComputedColumns<TValue>(Reads, () => compute) { _outputs = _outputs };
    }

    public override IRowCursor Cursor(IRowCursor input, ISchema schema, Dictionary<string, string> kept, string[] names)
    {
        var compute = start();
        var outputs = Array.ConvertAll(names, name => _outputs[name]);
        return new MappedCursor(input, row =>
        {
            var value = compute(row);
            return new ColumnsRow(row, schema, kept, names, Array.ConvertAll(outputs, output => output.Of(value)));
        });
    }

    public override Dictionary<string, Array> Fill(
        InMemoryDataHandle input, ISchema schema, string[] names, Action? beforeEachRow)
    {
        int rows = checked((int)input.RowCount!.Value);
        var compute = start();
        var stores = Array.ConvertAll(names, name => _outputs[name].Start(rows));

        void Do(int from, int to)
        {
            var row = input.Row(from);
            for (int i = from; i < to; i++)
            {
                beforeEachRow?.Invoke();
                row.MoveTo(i);
                var value = compute(row);
                foreach (var store in stores)
                    store.Set(i, value);
            }
        }

        Do(0, Math.Min(1, rows));
        int blocks = (rows - 1 + RowsInBlock - 1) / RowsInBlock;
        if (blocks <= 1)
            Do(1, rows);
        else
            InBlocks(blocks, block => Do(1 + block * RowsInBlock, Math.Min(rows, 1 + (block + 1) * RowsInBlock)));

        var columns = new Dictionary<string, Array>();
        for (int i = 0; i < names.Length; i++)
            columns[names[i]] = stores[i].Column(Materializer.TypeOf(schema, names[i]));
        return columns;
    }

    /// <summary>Runs all blocks. If some fail, the error is the one that a single thread would have met first.</summary>
    private static void InBlocks(int blocks, Action<int> run)
    {
        var gate = new Lock();
        (int Block, Exception Error)? first = null;
        Parallel.For(0, blocks, (block, state) =>
        {
            try
            {
                run(block);
            }
            catch (Exception error)
            {
                lock (gate)
                    if (first is null || block < first.Value.Block)
                        first = (block, error);
                state.Break(); // which still runs all blocks before this one
            }
        });
        if (first is { } failed)
            ExceptionDispatchInfo.Throw(failed.Error);
    }

    private abstract class Output
    {
        public abstract object? Of(TValue value);
        public abstract Store Start(int rows);
    }

    private abstract class Store
    {
        public abstract void Set(int row, TValue value);
        public abstract Array Column(IFieldType type);
    }

    private sealed class Output<T>(Func<TValue, T> from) : Output
    {
        public override object? Of(TValue value) => from(value);
        public override Store Start(int rows) => new Values(from, new T[rows]);

        private sealed class Values(Func<TValue, T> from, T[] values) : Store
        {
            public override void Set(int row, TValue value) => values[row] = from(value);
            public override Array Column(IFieldType type)
                => typeof(T) == typeof(object) ? Materializer.ToArray(type, (object?[])(object)values) : values;
        }
    }
}
