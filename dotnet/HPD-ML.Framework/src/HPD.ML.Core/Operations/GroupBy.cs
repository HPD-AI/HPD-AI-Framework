namespace HPD.ML.Core;

using System.Runtime.InteropServices;
using HPD.ML.Abstractions;

/// <summary>One column that a group-by computes of the rows of each group. Make them with <see cref="Agg"/>.</summary>
public class Aggregation
{
    internal Aggregation(string? name, Func<DataSchema, BatchPool, IAggregator> make, int output = 0)
        => (Name, Make, Output) = (name, make, output);

    /// <summary>The name of the column, null until one is given.</summary>
    public string? Name { get; }
    internal Func<DataSchema, BatchPool, IAggregator> Make { get; }
    internal int Output { get; }

    /// <summary>The same under this column name.</summary>
    public Aggregation As(string name) => new(name, Make, Output);
}

/// <summary>
/// An aggregation whose column holds <typeparamref name="T"/>, so that C# checks it against the name it gets, as in
/// <c>AvgSpend.Is(Agg.Mean(Order.Amount))</c>.
/// </summary>
public sealed class Agg<T> : Aggregation
{
    internal Agg(Func<DataSchema, BatchPool, IAggregator> make) : base(null, make) { }
}

/// <summary>The aggregations of <c>GroupBy(...).Aggregate(...)</c>.</summary>
/// <remarks>
/// <para>Missing values are left out by all but <see cref="Count()"/>, <see cref="First{T}"/>, <see cref="Last{T}"/> and
/// <see cref="Collect(string)"/>. Of a group with nothing else, a sum, mean, variance, minimum or maximum is missing.</para>
/// <para>NaN is a value and is larger than every number: a sum or mean with it is NaN, a maximum too, and a minimum only
/// where there is nothing else.</para>
/// <para>Rows are taken in their stored order, so the same data gives the same result, bit for bit.</para>
/// </remarks>
public static class Agg
{
    /// <summary>The rows of the group.</summary>
    public static Agg<long> Count() => new((_, _) => new NumberAggregator(null, DataType.Int64, Reduction.Count));

    /// <summary>The rows of the group that have a value in the column.</summary>
    public static Agg<long> Count(string column) => new((s, pool) => new NumberAggregator(column, s[column].Type, Reduction.Count));

    /// <summary>The sum; of whole numbers as a long, and an error if it does not fit.</summary>
    public static Agg<long> Sum(ColumnName<int> column) => new(SumOf(column.Name));
    public static Agg<long> Sum(ColumnName<long> column) => new(SumOf(column.Name));
    public static Agg<double> Sum(ColumnName<float> column) => new(SumOf(column.Name));
    public static Agg<double> Sum(ColumnName<double> column) => new(SumOf(column.Name));
    public static Agg<decimal> Sum(ColumnName<decimal> column) => new(SumOf(column.Name));
    public static Aggregation Sum(string column) => new(null, SumOf(column));

    private static Func<DataSchema, BatchPool, IAggregator> SumOf(string column)
        => (s, pool) => new NumberAggregator(column, s[column].Type, Reduction.Sum);

    public static Agg<double> Mean(string column) => new((s, pool) => new NumberAggregator(column, s[column].Type, Reduction.Mean));

    /// <summary>The variance of the values seen, divided by their number, as <see cref="NumberStatistics"/>.</summary>
    public static Agg<double> Variance(string column) => new((s, pool) => new NumberAggregator(column, s[column].Type, Reduction.Variance));

    /// <summary>The square root of <see cref="Variance"/>.</summary>
    public static Agg<double> StandardDeviation(string column) => new((s, pool) => new NumberAggregator(column, s[column].Type, Reduction.Deviation));

    public static Agg<T> Min<T>(ColumnName<T> column) => new(PickOf(column.Name, Picked.Min));
    public static Aggregation Min(string column) => new(null, PickOf(column, Picked.Min));
    public static Agg<T> Max<T>(ColumnName<T> column) => new(PickOf(column.Name, Picked.Max));
    public static Aggregation Max(string column) => new(null, PickOf(column, Picked.Max));

    /// <summary>The value of the group's first row, which may be missing.</summary>
    public static Agg<T> First<T>(ColumnName<T> column) => new(PickOf(column.Name, Picked.First));
    public static Aggregation First(string column) => new(null, PickOf(column, Picked.First));
    public static Agg<T> Last<T>(ColumnName<T> column) => new(PickOf(column.Name, Picked.Last));
    public static Aggregation Last(string column) => new(null, PickOf(column, Picked.Last));

    private static Func<DataSchema, BatchPool, IAggregator> PickOf(string column, Picked pick)
        => (s, pool) => new PickAggregator(column, s[column].Type, pick, pool);

    /// <summary>
    /// The values of each group as a list, in their order, missing ones too. C# has no typed name for a column of lists:
    /// name it with <c>As</c>, or with an untyped <see cref="ColumnName"/>.
    /// </summary>
    public static Aggregation Collect(string column) => new(null, (s, pool) => new CollectAggregator(column, s[column].Type, pool));

    /// <summary>One column of an aggregator of your own, such as <see cref="NumberStatistics"/>.</summary>
    public static Aggregation Of(Func<IAggregator> aggregator, string output)
    {
        var outputs = aggregator().Outputs;
        int at = Enumerable.Range(0, outputs.Count).FirstOrDefault(i => outputs[i].Name == output, -1);
        if (at < 0)
            throw new ArgumentException(
                $"The aggregator has no output '{output}'; it has {string.Join(", ", outputs.Select(o => o.Name))}.", nameof(output));
        return new(output, (_, _) => aggregator(), at);
    }
}

/// <summary>Rows that are grouped by some columns and wait to be aggregated.</summary>
public sealed class GroupedData
{
    private readonly IDataHandle _data;
    private readonly string[] _by;

    internal GroupedData(IDataHandle data, string[] by) => (_data, _by) = (data, by);

    /// <summary>
    /// One row for each group, with the grouping columns and then these, in the order in which the groups first appear.
    /// A missing value is a group of its own, and so is NaN. The groups are held in memory, within the pool's budget;
    /// the rows that go into them need not fit.
    /// </summary>
    public IDataHandle Aggregate(params Aggregation[] aggregations) => new GroupByNode(_data, _by, aggregations);
}

public static class GroupByExtensions
{
    extension(IDataHandle data)
    {
        public GroupedData GroupBy(params string[] columns) => new(data, columns);

        [System.Runtime.CompilerServices.OverloadResolutionPriority(1)]     // a typed name is also a string
        public GroupedData GroupBy(params ReadOnlySpan<Expr> columns) => new(data, Names(columns));

        /// <summary>
        /// The different rows of these columns, or of all, each once, in the order in which they first appear. Only
        /// these columns are in the result; <c>WithoutDuplicates</c> keeps the others too.
        /// </summary>
        public IDataHandle Distinct(params string[] columns) => new GroupByNode(data, columns.Length > 0 ? columns
            : [.. data.Schema.Fields.Where(f => !f.IsHidden).Select(f => f.Name).Distinct()], []);

        [System.Runtime.CompilerServices.OverloadResolutionPriority(1)]
        public IDataHandle Distinct(params ReadOnlySpan<Expr> columns) => data.Distinct(Names(columns));

        /// <summary>The different rows of these columns with, in a column Count, how often each is there.</summary>
        public IDataHandle ValueCounts(params string[] columns) => new GroupByNode(data, columns, [Agg.Count().As("Count")]);

        [System.Runtime.CompilerServices.OverloadResolutionPriority(1)]
        public IDataHandle ValueCounts(params ReadOnlySpan<Expr> columns) => data.ValueCounts(Names(columns));
    }

    extension<T>(ColumnName<T> name)
    {
        /// <summary>The aggregation under this name.</summary>
        public Aggregation Is(Agg<T> aggregation) => aggregation.As(name.Name);
    }

    extension(ColumnName name)
    {
        /// <summary>The aggregation under this name.</summary>
        public Aggregation Is(Aggregation aggregation) => aggregation.As(name.Name);
    }

    private static string[] Names(ReadOnlySpan<Expr> columns)
    {
        var names = new List<string>();
        foreach (var column in columns)
            names.Add(column is IColumnName named ? named.Name
                : throw new ArgumentException($"Rows are grouped by columns, not by '{column}'. Compute it as a column first."));
        return [.. names];
    }
}

internal sealed class GroupByNode : OperatorNode
{
    private const int BlockRows = 4096;

    private readonly string[] _by;
    private readonly Aggregation[] _aggregations;
    private readonly DataSchema _schema;

    public GroupByNode(IDataHandle data, string[] by, Aggregation[] aggregations) : base(data)
    {
        if (by.Length == 0)
            throw new ArgumentException("Rows are grouped by at least one column.", nameof(by));
        (_by, _aggregations) = (by, aggregations);
        var input = Inputs[0].Schema;
        var fields = new List<DataField>();
        foreach (var name in by)
        {
            var field = input.Find(name) ?? throw new InvalidOperationException(
                $"There is no column '{name}' to group by. The columns are: {string.Join(", ", input.Fields.Select(f => f.Name))}.");
            if (field.Type.Kind is DataKind.Sparse or DataKind.Large)
                throw new InvalidOperationException($"Column '{name}' holds {field.Type}, which cannot be grouped by.");
            fields.Add(field);
        }
        foreach (var aggregation in aggregations)
        {
            if (aggregation.Name is not { } name)
                throw new ArgumentException("Name each aggregation, as in Total.Is(Agg.Sum(Amount)) or Agg.Sum(Amount).As(\"Total\").");
            var aggregator = aggregation.Make(input, BatchPool.Shared);
            foreach (var column in aggregator.Columns)
                input.IndexOf(column);
            fields.Add(new(name, aggregator.Outputs[aggregation.Output].Type));
        }
        if (fields.GroupBy(f => f.Name).FirstOrDefault(g => g.Count() > 1) is { } twice)
            throw new InvalidOperationException($"The result would have two columns '{twice.Key}'. Give each its own name.");
        _schema = new(fields) { Level = input.Level };
    }

    public override DataSchema Schema => _schema;

    // A delegate's own aggregator cannot be told apart, but for its name.
    internal override string Settings => string.Join('|', _by) + ";" +
        string.Join('|', _aggregations.Select(a => $"{a.Name}:{a.Make(Inputs[0].Schema, BatchPool.Shared).GetType().Name}:{a.Output}" +
            (a.Make(Inputs[0].Schema, BatchPool.Shared) is IDescribed described ? described.Description : "")));

    protected override async ValueTask<ScanNode> PrepareAsync(BatchPool pool, CancellationToken ct)
    {
        var input = Inputs[0].Schema;
        var aggregators = _aggregations.Select(a => a.Make(input, pool)).ToArray();
        var result = new SpillTable(Schema, pool: pool);
        using var table = new KeyTable([.. _by.Select(name => input[name].Type)], missingMatches: true, pool);
        using var memory = pool.Reserve();
        try
        {
            string[] read = [.. _by.Concat(aggregators.SelectMany(a => a.Columns)).Distinct()];
            await using var reader = Inputs[0].Read(new() { Columns = read, Pool = pool });
            while (await reader.NextAsync(ct).ConfigureAwait(false) is { } batch)
                using (batch)
                {
                    ct.ThrowIfCancellationRequested();
                    var groups = table.Add(Array.ConvertAll(_by, name => batch[name]));
                    foreach (var aggregator in aggregators)
                        aggregator.Update(batch, groups);
                    long bytes = table.Bytes + aggregators.Sum(a => a.Bytes);
                    if (bytes > memory.Bytes)
                        memory.Grow(bytes - memory.Bytes);
                }
            Write(table, aggregators, result, pool, ct);
            return result;
        }
        catch (MemoryBudgetException error)
        {
            result.Dispose();
            throw new MemoryBudgetException(
                $"The groups do not fit in memory ({table.Count:N0} so far): a group-by that spills to disk is not built " +
                "yet (stage C of the table operations). Group by fewer columns, collect fewer values, or raise the " +
                "pool's Budget. " + error.Message);
        }
        catch
        {
            result.Dispose();
            throw;
        }
        finally
        {
            foreach (var aggregator in aggregators)
                (aggregator as IDisposable)?.Dispose();
        }
    }

    private void Write(KeyTable table, IAggregator[] aggregators, SpillTable result, BatchPool pool, CancellationToken ct)
    {
        int groups = table.Count;
        if (groups == 0)
            return;
        var answers = new List<ColumnData[]>();
        try
        {
            foreach (var aggregator in aggregators)
                answers.Add(aggregator.Finish(groups, pool));
            for (int first = 0; first < groups; first += BlockRows)
            {
                ct.ThrowIfCancellationRequested();
                int count = Math.Min(BlockRows, groups - first);
                var columns = new List<ColumnData>(Schema.Count);
                try
                {
                    for (int k = 0; k < _by.Length; k++)
                        columns.Add(table.Column(k, first, count, pool));
                    for (int a = 0; a < aggregators.Length; a++)
                        columns.Add(answers[a][_aggregations[a].Output].Slice(first, count));
                }
                catch
                {
                    foreach (var column in columns)
                        column.Dispose();
                    throw;
                }
                result.Add(new(Schema, columns.ToArray(), count, sources: RowPositions.Range(0, first, count)));
            }
        }
        finally
        {
            foreach (var column in answers.SelectMany(a => a))
                column.Dispose();
        }
    }
}
