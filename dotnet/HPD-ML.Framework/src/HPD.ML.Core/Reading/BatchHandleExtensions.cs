namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>Plan steps over data, and the ways to read it without await.</summary>
public static class BatchHandleExtensions
{
    extension(IBatchHandle data)
    {
        /// <summary>The rows for which the condition is true.</summary>
        public IBatchHandle Where(Expr<bool> condition) => new FilterNode(data, condition);

        /// <summary>As <see cref="Where(IBatchHandle, Expr{bool})"/> with a delegate, for which nothing is skipped.</summary>
        public IBatchHandle Where(Func<RowView, bool> predicate) => new FilterNode(data, predicate);

        public IBatchHandle Select(params string[] columns) => new SelectNode(data, columns);

        public IBatchHandle Select(params ReadOnlySpan<Expr> columns) => new SelectNode(data, Names(columns));

        public IBatchHandle Compute(string name, Expr expression) => new ComputeNode(data, name, expression);

        public IBatchHandle Compute(string name, DataType type, Func<ColumnBatch, ColumnData> compute)
            => new ComputeNode(data, name, type, compute);

        /// <summary>
        /// The batches, which the caller disposes. This is where code that is not async waits for a reader.
        /// </summary>
        public IEnumerable<ColumnBatch> Batches(ReadOptions? options = null)
        {
            var reader = data.Read(options ?? new());
            try
            {
                while (true)
                {
                    var next = reader.NextAsync();
                    var batch = next.IsCompleted ? next.Result : next.AsTask().GetAwaiter().GetResult();
                    if (batch is null)
                        yield break;
                    yield return batch;
                }
            }
            finally
            {
                reader.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }

        /// <summary>The rows, one by one, of these columns, or of all.</summary>
        public RowSequence Rows(params ReadOnlySpan<Expr> columns)
            => new(data, new() { Columns = columns.IsEmpty ? null : Names(columns) });

        /// <summary>The data in memory. Dispose it.</summary>
        public Table ToTable(ReadOptions? options = null)
        {
            options = (options ?? new()) with { BatchBytes = long.MaxValue };
            var schema = options.Columns is null ? data.Schema : new(options.Columns.Select(name => data.Schema[name]));
            return Table.From(schema, data.Batches(options), options.BatchRows, options.Pool);
        }

        /// <summary>Passes over the data once and gives the answer over all rows.</summary>
        public TResult Aggregate<TResult>(IAggregator<TResult> aggregator)
        {
            foreach (var batch in data.Batches(new() { Columns = aggregator.Columns }))
                using (batch)
                    aggregator.Update(batch);
            return aggregator.Finish()[0];
        }
    }

    private static string[] Names(ReadOnlySpan<Expr> columns)
    {
        var names = new List<string>(columns.Length);
        foreach (var column in columns)
            names.AddRange(column.ColumnNames);
        return [.. names];
    }
}
