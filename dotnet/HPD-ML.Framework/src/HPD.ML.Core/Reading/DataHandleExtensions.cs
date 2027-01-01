namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>Plan steps over data, and the ways to read it without await.</summary>
public static class DataHandleExtensions
{
    extension(IDataHandle data)
    {
        /// <summary>The rows for which the condition is true.</summary>
        public IDataHandle Where(Expr<bool> condition) => new FilterNode(data, condition);

        /// <summary>As <see cref="Where(IDataHandle, Expr{bool})"/> with a delegate, for which nothing is skipped.</summary>
        public IDataHandle Where(Func<RowView, bool> predicate) => new FilterNode(data, predicate);

        public IDataHandle Select(params string[] columns) => new SelectNode(data, columns);

        [System.Runtime.CompilerServices.OverloadResolutionPriority(1)]     // a typed name is also a string
        public IDataHandle Select(params ReadOnlySpan<Expr> columns) => new SelectNode(data, Names(columns));

        public IDataHandle Compute(string name, Expr expression) => new ComputeNode(data, name, expression);

        public IDataHandle Compute(string name, DataType type, Func<ColumnBatch, ColumnData> compute)
            => new ComputeNode(data, name, type, compute);

        /// <summary>
        /// Several columns made together from each batch, each added at the end or put in the place of the one with its
        /// name. The delegate's batch has the columns it says it reads; several threads may call it at once.
        /// </summary>
        public IDataHandle Compute(
            IReadOnlyList<DataField> columns, IReadOnlyList<string> reads, Func<ColumnBatch, ColumnData[]> compute)
            => new ComputeNode(data, columns, reads, compute);

        /// <summary>These rows and then the other's, which has the same columns.</summary>
        public IDataHandle Concat(IDataHandle other) => new ConcatNode(data, other);

        /// <summary>The answers of a step that carries state from row to row. See <see cref="StatefulNode"/>.</summary>
        public IDataHandle Scan(IScanning step) => new StatefulNode(data, step);

        /// <summary>
        /// The batches, which the caller disposes. This is where code that is not async waits for a reader.
        /// </summary>
        public IEnumerable<ColumnBatch> Batches(ReadOptions? options = null, CancellationToken ct = default)
        {
            var reader = data.Read(options ?? new());
            try
            {
                while (true)
                {
                    var next = reader.NextAsync(ct);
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
        public Table ToTable(ReadOptions? options = null, CancellationToken ct = default)
        {
            options = (options ?? new()) with { BatchBytes = long.MaxValue };
            var schema = options.Columns is null ? data.Schema : new(options.Columns.Select(name => data.Schema[name]));
            return Table.From(schema, data.Batches(options, ct), options.BatchRows, options.Pool);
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

    extension(ColumnBatch batch)
    {
        /// <summary>
        /// This batch's columns with these, each added at the end or put in the place of the one with its name, as
        /// <see cref="DataSchema.With"/> does. It takes the new columns; this batch stays the caller's.
        /// </summary>
        public ColumnBatch With(params ReadOnlySpan<(DataField Field, ColumnData Values)> columns)
        {
            var fields = new DataField[columns.Length];
            for (int i = 0; i < columns.Length; i++)
                fields[i] = columns[i].Field;
            var schema = batch.Schema.With(fields);
            var data = new ColumnData[schema.Count];
            foreach (var (field, values) in columns)
                data[schema.IndexOf(field.Name)] = values;
            for (int i = 0; i < data.Length; i++)
                data[i] ??= batch[i].Retain();
            return new(schema, data, batch.Rows, batch.Sequence, batch.Sources);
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
