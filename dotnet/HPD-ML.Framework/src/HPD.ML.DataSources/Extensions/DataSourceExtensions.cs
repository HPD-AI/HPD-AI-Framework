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

        /// <summary>A table of one row for each item, with an explicit schema and extractor. Dispose it.</summary>
        public static Table FromEnumerable<T>(
            IEnumerable<T> items,
            DataSchema schema,
            Func<T, Dictionary<string, object>> extractor)
            => Rows([.. items.Select(extractor)], schema);

        /// <summary>
        /// A table of dictionaries, whose columns and types are those that any row has; numbers widen. Dispose it.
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

        /// <summary>A table of explicit rows (testing, small datasets). A column a row does not have is missing. Dispose it.</summary>
        public static Table FromRows(DataSchema schema, params ReadOnlySpan<Dictionary<string, object>> rows)
            => Rows(rows.ToArray(), schema);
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
