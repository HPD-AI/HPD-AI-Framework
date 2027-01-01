using HPD.ML.Abstractions;
using HPD.ML.Core;

namespace HPD.ML.Tests.Shared;

/// <summary>
/// What tests read data with. Build data with <c>Table.From(("Name", new[] { ... }), ...)</c>: arrays, null for missing,
/// float[][] for vectors.
/// </summary>
internal static class TestData
{
    extension(IDataHandle data)
    {
        /// <summary>A column's values, null for missing ones.</summary>
        public List<T> Values<T>(string column) => [.. data.ReadValues(column).Select(value => (T)value!)];

        /// <summary>All columns of each row.</summary>
        public List<object?[]> AllRows()
        {
            var rows = new List<object?[]>();
            foreach (var batch in data.Batches())
                using (batch)
                    for (int row = 0; row < batch.Rows; row++)
                        rows.Add([.. Enumerable.Range(0, batch.Schema.Count).Select(c => batch[c].GetValue(row))]);
            return rows;
        }
    }
}
