namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// Finds rows that are exactly the same in some columns, as <see cref="Keys"/> compares them: NaN equals NaN, and a
/// missing value equals a missing one. Rows that are only nearly equal, or text that is copied in part, are not found.
/// </summary>
public static class DuplicateExtensions
{
    extension(IDataHandle data)
    {
        /// <summary>
        /// The rows that are also in <paramref name="other"/>, as in <c>test.RowsAlsoIn(train)</c>. No rows means
        /// that nothing is in both. Dispose the result.
        /// </summary>
        /// <param name="other">The rows to look in.</param>
        /// <param name="columns">The columns that must be equal. Default: all visible columns of this data.</param>
        /// <exception cref="InvalidOperationException">A column is missing, or has another type in the other data.</exception>
        public TableView RowsAlsoIn(IDataHandle other, params string[] columns)
        {
            var names = Names(data, columns);
            Names(other, names);
            foreach (var name in names)
                if (data.Schema[name].Type is var mine && other.Schema[name].Type is var theirs && !mine.Equals(theirs))
                    throw new InvalidOperationException(
                        $"Column '{name}' holds {mine} here but {theirs} in the other data, so no values would be equal. " +
                        "Give it the same type in both.");

            using var rows = data.ToTable();
            using var looked = other.ToTable(new() { Columns = names });
            var seen = new KeySet(names);
            seen.Add(looked);
            return new(rows, seen.Find(rows, wanted: true, remember: false));
        }

        /// <summary>The rows without those that repeat an earlier one. The first of equal rows stays. Dispose the result.</summary>
        /// <param name="columns">The columns that must be equal. Default: all visible columns.</param>
        /// <exception cref="InvalidOperationException">A column is missing.</exception>
        public TableView WithoutDuplicates(params string[] columns)
        {
            var names = Names(data, columns);
            using var rows = data.ToTable();
            return new(rows, new KeySet(names).Find(rows, wanted: false, remember: true));
        }
    }

    private static string[] Names(IDataHandle data, string[] columns)
    {
        if (columns.Length == 0)
            return [.. data.Schema.Fields.Where(c => !c.IsHidden).Select(c => c.Name).Distinct()];
        foreach (var name in columns)
            if (data.Schema.Find(name) is null)
                throw new InvalidOperationException(
                    $"There is no column '{name}' to compare. The columns are: {string.Join(", ", data.Schema.Fields.Select(c => c.Name))}.");
        return columns;
    }

    /// <summary>The rows seen so far, by the hash of their values. The batches they are in stay the caller's.</summary>
    private sealed class KeySet(string[] names)
    {
        private readonly Dictionary<ulong, List<(ColumnData[] Columns, int Row)>> _seen = [];

        public void Add(Table table)
        {
            foreach (var batch in table.Batches)
            {
                var columns = Array.ConvertAll(names, name => batch[name]);
                for (int row = 0; row < batch.Rows; row++)
                    if (!Holds(columns, row, out var same))
                        same.Add((columns, row));
            }
        }

        /// <summary>The places of the rows that have, or do not have, an equal one among those seen.</summary>
        public List<long> Find(Table table, bool wanted, bool remember)
        {
            var found = new List<long>();
            long at = 0;
            foreach (var batch in table.Batches)
            {
                var columns = Array.ConvertAll(names, name => batch[name]);
                for (int row = 0; row < batch.Rows; row++, at++)
                {
                    bool held = Holds(columns, row, out var same);
                    if (held == wanted)
                        found.Add(at);
                    if (remember && !held)
                        same.Add((columns, row));
                }
            }
            return found;
        }

        private bool Holds(ColumnData[] columns, int row, out List<(ColumnData[] Columns, int Row)> same)
        {
            ulong hash = 0;
            foreach (var column in columns)
                hash = SeededRandom.Key(hash, Keys.Hash(column, row));
            if (!_seen.TryGetValue(hash, out same!))
                _seen[hash] = same = [];
            foreach (var (other, at) in same)
            {
                int c = 0;
                while (c < columns.Length && Keys.Equal(columns[c], row, other[c], at, missingMatches: true))
                    c++;
                if (c == columns.Length)
                    return true;
            }
            return false;
        }
    }
}
