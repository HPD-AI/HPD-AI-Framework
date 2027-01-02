namespace HPD.ML.Core;

using System.Runtime.CompilerServices;
using HPD.ML.Abstractions;

/// <summary>
/// A handle as a step of a plan that can be looked at: a source (<see cref="ScanNode"/> or <see cref="StreamNode"/>),
/// or an <see cref="OperatorNode"/> over other plans, with filter, select and compute steps over it. Nothing is read
/// until <see cref="Read"/>.
/// </summary>
public abstract class PlanNode : IDataHandle
{
    private protected PlanNode() { }

    /// <summary>The step before, or null for a source and for an operator.</summary>
    public virtual PlanNode? Input => null;
    /// <summary>What this reads: nothing for a source, one for a step, one or more for an operator.</summary>
    public virtual IReadOnlyList<PlanNode> Inputs => [];
    public abstract DataSchema Schema { get; }
    public abstract long? RowCount { get; }

    public IBatchReader Read(ReadOptions options)
    {
        var source = this;
        while (source.Input is { } before)
            source = before;
        if (source is not OperatorNode operation)
            return new PlanReader(this, options);
        // What can be told now is told now, as for any other plan.
        var schema = options.Filters.Aggregate(this, (plan, condition) => new FilterNode(plan, condition)).Schema;
        foreach (var name in options.Columns ?? [])
            schema.IndexOf(name);
        return new OperatorReader(this, operation, options);
    }

    /// <summary>Stands for where the rows come from, which decides their shuffled order: the source's identity.</summary>
    internal virtual ulong StampIdentity() => Input!.StampIdentity();

    /// <summary>
    /// What a saved position must match too: the source's content (see <see cref="ScanNode.Version"/>) and the steps
    /// over it. Null where the source cannot tell.
    /// </summary>
    internal virtual ulong? StampVersion() => Input!.StampVersion();

    /// <summary>One version of several, 0 where none has anything beside its identity.</summary>
    internal static ulong? Versions(ulong? all, ulong? one)
        => all is { } a && one is { } b ? b == 0 ? a : SeededRandom.Key(a, b) : null;

    /// <summary>A handle as a node; one of another kind is read as a stream.</summary>
    internal static PlanNode Of(IDataHandle handle) => handle as PlanNode ?? new HandleStream(handle);
}

/// <summary>A source whose rows are in blocks that can be read in any order and by several threads at once.</summary>
public abstract class ScanNode : PlanNode
{
    protected ScanNode() { }

    public abstract int BlockCount { get; }

    /// <summary>The number of rows before a block; for <see cref="BlockCount"/>, the number of all rows.</summary>
    public abstract long BlockStart(int block);

    public override long? RowCount => BlockStart(BlockCount);

    /// <summary>Stands for the data: it decides the shuffled order, and positions are only used on equal ones.</summary>
    public abstract ulong Identity { get; }

    /// <summary>
    /// For a source whose <see cref="Identity"/> does not tell every change of its content: something that does, which a
    /// position must match too but which does not decide the order. Null where the source cannot tell, and then no saved
    /// position is taken up. Zero where there is nothing beside the identity. It is asked only when a position is.
    /// </summary>
    public virtual ulong? Version => 0;

    /// <summary>The window of <see cref="Order.Shuffled"/> where none is given; 0 for one block.</summary>
    public virtual int DefaultWindow => 100_000;

    /// <summary>True if blocks are there at once, so that reading them on other threads gains nothing.</summary>
    protected internal virtual bool IsImmediate => false;

    public virtual FilterUse Uses(Expr<bool> condition) => FilterUse.Ignored;

    internal override ulong StampIdentity() => Identity;
    internal override ulong? StampVersion() => Version;

    /// <summary>
    /// As <see cref="ReadBlockAsync"/>, and says which rows of the block the batch holds, null for all.
    /// </summary>
    internal virtual async ValueTask<(ColumnBatch Batch, int[]? Kept)> ReadKeptAsync(int block, IReadOnlyList<int> columns,
        IReadOnlyList<Expr<bool>> filters, BatchPool pool, CancellationToken ct)
    {
        var batch = await ReadBlockAsync(block, columns, filters, pool, ct).ConfigureAwait(false);
        int length = checked((int)(BlockStart(block + 1) - BlockStart(block)));
        if (batch.Rows == length)
            return (batch, null);
        if (filters.Count == 0)
        {
            int given = batch.Rows;
            batch.Dispose();
            throw new InvalidOperationException($"The source gave {given} rows for block {block}, which has {length}.");
        }
        var rows = new int[batch.Rows];
        for (int i = 0; i < rows.Length; i++)
            rows[i] = checked((int)(batch.Sources[i].Row - BlockStart(block)));
        return (batch, rows);
    }

    /// <summary>Some columns of one block, which the caller disposes.</summary>
    /// <param name="columns">Positions in <see cref="PlanNode.Schema"/>.</param>
    /// <param name="filters">
    /// The conditions for which <see cref="Uses"/> did not say Ignored. If rows are left out, the batch's
    /// <see cref="ColumnBatch.Sources"/> give the row numbers, in this source, of those that remain.
    /// </param>
    public abstract ValueTask<ColumnBatch> ReadBlockAsync(int block, IReadOnlyList<int> columns,
        IReadOnlyList<Expr<bool>> filters, BatchPool pool, CancellationToken ct);
}

/// <summary>A source that gives its rows one after another, such as one that carries state from row to row. It is not shuffled.</summary>
public abstract class StreamNode : PlanNode
{
    protected StreamNode() { }

    public override long? RowCount => null;

    /// <summary>Positions are only used on equal ones. By default the columns stand for the data.</summary>
    public virtual ulong Identity => SeededRandom.Key([.. Schema.Fields.Select(f => Hash(f.Name)), .. Schema.Fields.Select(f => (ulong)f.Type.Kind)]);

    /// <summary>
    /// What a saved position must match beside <see cref="Identity"/>, as <see cref="ScanNode.Version"/>. A stream of
    /// your own should say what stands for its content: by default a position is taken up on any stream of the same
    /// identity. A training checkpoint does not rely on this, and checks the values itself.
    /// </summary>
    public virtual ulong? Version => 0;

    internal override ulong StampIdentity() => Identity;
    internal override ulong? StampVersion() => Version;

    internal static ulong Hash(string text)
    {
        ulong hash = 14695981039346656037;
        foreach (char c in text)
            hash = (hash ^ c) * 1099511628211;
        return hash;
    }

    /// <summary>All rows, from the first, in batches of any size, which the caller disposes.</summary>
    /// <param name="columns">Positions in <see cref="PlanNode.Schema"/>.</param>
    public abstract IAsyncEnumerable<ColumnBatch> ReadBatchesAsync(IReadOnlyList<int> columns, BatchPool pool, CancellationToken ct);
}

/// <summary>A handle of somebody else's, as a stream.</summary>
internal sealed class HandleStream(IDataHandle handle) : StreamNode
{
    public override DataSchema Schema => handle.Schema;
    public override long? RowCount => handle.RowCount;

    public override async IAsyncEnumerable<ColumnBatch> ReadBatchesAsync(
        IReadOnlyList<int> columns, BatchPool pool, [EnumeratorCancellation] CancellationToken ct)
    {
        var options = new ReadOptions { Columns = [.. columns.Select(c => handle.Schema[c].Name)], Pool = pool };
        await using var reader = handle.Read(options);
        while (await reader.NextAsync(ct).ConfigureAwait(false) is { } batch)
            yield return batch;
    }
}

/// <summary>A step over another node. A reader asks it which columns it needs, and then applies it to batches.</summary>
public abstract class StepNode : PlanNode
{
    private protected StepNode(IDataHandle input) => Input = Of(input);

    public override PlanNode Input { get; }
    public override IReadOnlyList<PlanNode> Inputs => [Input];
    public override long? RowCount => Input.RowCount;

    internal override ulong? StampVersion() => Versions(Input.StampVersion(), StreamNode.Hash(PlanText.Step(this)));

    /// <summary>The input's columns that are needed to give these of its own.</summary>
    internal abstract IEnumerable<int> Needs(IReadOnlyList<int> columns);

    /// <summary>
    /// The columns <paramref name="to"/> from a batch of the input's columns <paramref name="from"/>. Where rows are left
    /// out, <c>Kept</c> says which remain. The batch given is the caller's.
    /// </summary>
    internal abstract (ColumnBatch Batch, int[]? Kept) Apply(ColumnBatch batch, int[] from, int[] to, DataSchema schema, BatchPool pool);

    private protected static ColumnBatch Make(ColumnBatch batch, DataSchema schema, ColumnData[] columns)
        => new(schema, columns, batch.Rows, batch.Sequence, batch.Sources);
}

/// <summary>The rows for which a condition is true.</summary>
public sealed class FilterNode : StepNode
{
    public FilterNode(IDataHandle input, Expr<bool> condition) : base(input)
    {
        condition.Bind(Input.Schema);
        Condition = condition;
    }

    /// <summary>A delegate is opaque: all columns are read for it and nothing is skipped. Several threads may call it at once.</summary>
    public FilterNode(IDataHandle input, Func<RowView, bool> predicate) : base(input) => Predicate = predicate;

    public Expr<bool>? Condition { get; }
    public Func<RowView, bool>? Predicate { get; }
    public override DataSchema Schema => Input.Schema;
    public override long? RowCount => null;

    internal override IEnumerable<int> Needs(IReadOnlyList<int> columns)
        => Condition is null ? Enumerable.Range(0, Schema.Count) : columns.Union(Condition.ColumnNames.Select(Schema.IndexOf));

    internal override (ColumnBatch, int[]?) Apply(ColumnBatch batch, int[] from, int[] to, DataSchema schema, BatchPool pool)
    {
        var kept = new int[batch.Rows];
        int count = 0;
        if (Condition is not null)
        {
            using var result = Condition.Evaluate(batch, pool);
            var values = result.Column<bool>().Values;
            var valid = result.Validity;
            for (int row = 0; row < values.Length; row++)
                if (values[row] && valid[row])
                    kept[count++] = row;
        }
        else
        {
            for (int row = 0; row < batch.Rows; row++)
                if (Predicate!(new(batch, row)))
                    kept[count++] = row;
        }
        var chosen = Make(batch, schema, Array.ConvertAll(to, c => batch[Array.IndexOf(from, c)].Retain()));
        if (count == batch.Rows)
            return (chosen, null);
        using (chosen)
            return (chosen.Gather(kept.AsSpan(0, count), pool), kept[..count]);
    }
}

/// <summary>Some of the columns, in the order named, perhaps under other names. Their memory is shared.</summary>
public sealed class SelectNode : StepNode
{
    private readonly int[] _from;

    public SelectNode(IDataHandle input, params IReadOnlyList<string> columns)
        : this(input, [.. columns.Select(name => (name, name))]) { }

    /// <summary>Each column of the input under the name given. One may be named twice, to copy it.</summary>
    public SelectNode(IDataHandle input, params IReadOnlyList<(string Column, string As)> columns) : base(input)
    {
        _from = [.. columns.Select(c => Input.Schema.IndexOf(c.Column))];
        // A column that keeps its name stays the same object, by which a model's contract knows that it was not made.
        Schema = new(columns.Select((c, i) => Input.Schema[_from[i]] is var field && field.Name == c.As ? field : field with { Name = c.As }))
        {
            Level = Input.Schema.Level
        };
    }

    /// <summary>By places, which also finds hidden and shadowed columns. The schema names the input's columns at them.</summary>
    internal SelectNode(IDataHandle input, DataSchema schema, int[] from) : base(input) => (Schema, _from) = (schema, from);

    public override DataSchema Schema { get; }

    /// <summary>For each column, its place in the input.</summary>
    internal IReadOnlyList<int> From => _from;

    /// <summary>Whether every column keeps its name, so that a condition means the same before and after.</summary>
    internal bool KeepsNames => _from.Select((from, i) => Input.Schema[from].Name == Schema[i].Name).All(same => same);

    internal override IEnumerable<int> Needs(IReadOnlyList<int> columns) => columns.Select(c => _from[c]);

    internal override (ColumnBatch, int[]?) Apply(ColumnBatch batch, int[] from, int[] to, DataSchema schema, BatchPool pool)
        => (Make(batch, schema, Array.ConvertAll(to, c => batch[Array.IndexOf(from, _from[c])].Retain())), null);
}

/// <summary>Columns computed from others, each added at the end or put in the place of the one with its name.</summary>
public sealed class ComputeNode : StepNode
{
    private readonly int[] _at;                         // where each computed column is
    private readonly int[]? _reads;                     // null for all
    private readonly Func<ColumnBatch, ColumnData[]>? _compute;

    public ComputeNode(IDataHandle input, string name, Expr expression) : base(input)
    {
        Expression = expression;
        _reads = [.. expression.ColumnNames.Select(Input.Schema.IndexOf)];
        (Schema, _at) = Add([new(name, expression.Bind(Input.Schema))]);
    }

    /// <summary>
    /// A delegate is opaque: all columns are read for it. It gets a batch, which stays the caller's, and gives a new
    /// column for it; several threads may call it at once.
    /// </summary>
    public ComputeNode(IDataHandle input, string name, DataType type, Func<ColumnBatch, ColumnData> compute) : base(input)
    {
        _compute = batch => [compute(batch)];
        (Schema, _at) = Add([new(name, type)]);
    }

    /// <summary>
    /// Several columns made together, such as a model's score and label. As a delegate of one column, but it names the
    /// columns it reads: its batch has those, and any that are passed on, and no others are read for it.
    /// </summary>
    public ComputeNode(IDataHandle input, IReadOnlyList<DataField> columns, IReadOnlyList<string> reads,
        Func<ColumnBatch, ColumnData[]> compute) : base(input)
    {
        _reads = [.. reads.Select(Input.Schema.IndexOf)];
        _compute = compute;
        (Schema, _at) = Add(columns);
    }

    /// <summary>For a column computed from an expression.</summary>
    public Expr? Expression { get; }
    public override DataSchema Schema { get; }
    /// <summary>The names of the computed columns.</summary>
    public IEnumerable<string> Names => _at.Select(at => Schema[at].Name);

    private (DataSchema, int[]) Add(IReadOnlyList<DataField> columns)
    {
        var schema = Input.Schema.Merge(new DataSchema(columns) { Level = Input.Schema.Level }, ConflictPolicy.LastWriterWins);
        var at = columns.Select(c => Enumerable.Range(0, schema.Count).Last(i => schema[i].Name == c.Name)).ToArray();
        return (schema, at);
    }

    internal override IEnumerable<int> Needs(IReadOnlyList<int> columns)
        => !columns.Any(_at.Contains) ? columns
            : columns.Where(c => !_at.Contains(c)).Union(_reads ?? Enumerable.Range(0, Input.Schema.Count));

    internal override (ColumnBatch, int[]?) Apply(ColumnBatch batch, int[] from, int[] to, DataSchema schema, BatchPool pool)
    {
        var columns = new ColumnData?[to.Length];
        ColumnData[] made = [];
        try
        {
            if (to.Any(_at.Contains))
                made = Expression is not null ? [Expression.Evaluate(batch, pool)] : _compute!(batch);
            if (made.Length != 0 && made.Length != _at.Length)
                throw new InvalidOperationException($"The step computes {_at.Length} columns ({string.Join(", ", Names)}), but gave {made.Length}.");
            for (int i = 0; i < to.Length; i++)
                columns[i] = Array.IndexOf(_at, to[i]) is >= 0 and var k ? made[k].Retain() : batch[Array.IndexOf(from, to[i])].Retain();
        }
        catch
        {
            foreach (var column in columns)
                column?.Dispose();
            throw;
        }
        finally
        {
            foreach (var column in made)
                column.Dispose();
        }
        return (Make(batch, schema, columns!), null);
    }
}
