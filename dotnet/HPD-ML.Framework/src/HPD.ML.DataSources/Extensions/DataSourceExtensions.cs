namespace HPD.ML.DataSources;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// C# 14 extension members for data source discovery.
/// Enables: IDataHandle.LoadCsv("data.csv")
/// </summary>
public static class DataSourceExtensions
{
    extension(IDataHandle)
    {
        /// <summary>Load a CSV file with schema inference.</summary>
        public static IDataHandle LoadCsv(string path, CsvOptions? options = null)
            => CsvSource.Open(path, options);

        /// <summary>Load a CSV file with explicit schema.</summary>
        public static IDataHandle LoadCsv(string path, DataSchema schema, CsvOptions? options = null)
            => CsvSource.Open(path, schema, options);

        /// <summary>Load a JSON or JSONL file with schema inference.</summary>
        public static IDataHandle LoadJson(string path, JsonOptions? options = null)
            => JsonSource.Open(path, options);

        /// <summary>Load an Apache Parquet file.</summary>
        public static IDataHandle LoadParquet(string path, ParquetOptions? options = null)
            => ParquetDataHandle.Create(path, options);

        /// <summary>A table of one row for each item, with an explicit schema and extractor.</summary>
        public static Table FromEnumerable<T>(
            IEnumerable<T> items,
            DataSchema schema,
            Func<T, Dictionary<string, object>> extractor)
            => Rows([.. items.Select(extractor)], schema);

        /// <summary>
        /// A table of dictionaries, whose columns and types are those that any row has; numbers widen.
        /// </summary>
        public static Table FromDictionaries(IEnumerable<IReadOnlyDictionary<string, object>> rows)
        {
            var given = rows.ToList();
            if (given.Count == 0)
                throw new ArgumentException("At least one row required for schema inference.", nameof(rows));

            var names = given.SelectMany(row => row.Keys).Distinct().ToList();
            return Table.From((ReadOnlySpan<(string, ColumnData)>)[.. names.Select(name => (name,
                ColumnData.FromArray(given.Select(row => row.GetValueOrDefault(name)).ToArray())))]);
        }

        /// <summary>A table of explicit rows (testing, small datasets). A column a row does not have is missing.</summary>
        public static Table FromRows(DataSchema schema, params ReadOnlySpan<Dictionary<string, object>> rows)
            => Rows(rows.ToArray(), schema);
    }

    extension(IDataHandle data)
    {
        /// <summary>Writes the data as an Apache Parquet file. See <see cref="ParquetWriter"/>.</summary>
        public void SaveParquet(string path, ParquetWriteOptions? options = null, CancellationToken ct = default)
            => ParquetWriter.Write(data, path, options, ct);

        /// <summary>
        /// The data, cached in a Parquet file. If the file at <paramref name="path"/> was made of the same things, it is
        /// read and the data is not computed; otherwise the data is computed and written there now.
        /// </summary>
        /// <remarks>
        /// <para>What it was made of covers the source files (a Parquet file's footer, length and write time; a CSV or
        /// JSON file's content, and how it is read), the expressions of filters and computed columns, the columns
        /// selected, the columns' types, and <paramref name="key"/>. A delegate step (every transform's), a step with
        /// state and data that is not from files cannot be looked at: they need a key.</para>
        /// <para>Not detected: a change in what a delegate does or holds, such as another fitted model, or in files that
        /// it reads itself; a change in data in memory or in a source of your own; a Parquet file rewritten with the
        /// same length, footer and write time; and a change in the library's own arithmetic. The key is all that
        /// stands for these, so change it with them.</para>
        /// <para>The rows and their stored order are those of the data. A shuffled order is not: it is made from the
        /// cache's row groups. A row's position is its place in the cache.</para>
        /// </remarks>
        /// <exception cref="InvalidOperationException">A key is needed and none was given.</exception>
        /// <exception cref="IOException">There is a file at the path that CacheTo did not make.</exception>
        public IDataHandle CacheTo(string path, string? key = null, ParquetWriteOptions? options = null, CancellationToken ct = default)
            => CachedFile.Open(data, path, key, options, ct);
    }

    private static Table Rows(IReadOnlyList<IReadOnlyDictionary<string, object>> rows, DataSchema schema)
    {
        var columns = new ColumnData[schema.Count];
        try
        {
            for (int c = 0; c < columns.Length; c++)
                columns[c] = ColumnData.FromArray(
                    rows.Select(row => row.GetValueOrDefault(schema[c].Name)).ToArray(), schema[c].Type);
        }
        catch
        {
            foreach (var column in columns)
                column?.Dispose();
            throw;
        }
        return Table.From(schema, [new ColumnBatch(schema, columns, rows.Count)]);
    }
}
