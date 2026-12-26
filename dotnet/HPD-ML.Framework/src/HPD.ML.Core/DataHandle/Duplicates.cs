namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// Finds rows that are exactly the same in some columns. Rows that are only nearly equal, or text that is copied in
/// part, are not found.
/// </summary>
public static class DuplicateExtensions
{
    extension(IDataHandle data)
    {
        /// <summary>
        /// The rows that are also in <paramref name="other"/>, as in <c>test.RowsAlsoIn(train)</c>. No rows means
        /// that nothing is in both.
        /// </summary>
        /// <param name="other">The rows to look in.</param>
        /// <param name="columns">The columns that must be equal. Default: all visible columns of this data.</param>
        /// <exception cref="InvalidOperationException">A column is missing, or has another type in the other data.</exception>
        public IDataHandle RowsAlsoIn(IDataHandle other, params string[] columns)
        {
            var names = Names(data, columns);
            Names(other, names);
            foreach (var name in names)
                if (Materializer.ValueType(Materializer.TypeOf(data.Schema, name)) is var mine
                    && Materializer.ValueType(Materializer.TypeOf(other.Schema, name)) is var theirs && mine != theirs)
                    throw new InvalidOperationException(
                        $"Column '{name}' holds {mine.Name} here but {theirs.Name} in the other data, so no values would be equal. " +
                        "Give it the same type in both.");

            var seen = new HashSet<object?[]>(RowValues.Instance);
            using (var cursor = other.GetCursor(names))
                while (cursor.MoveNext())
                    seen.Add(Values(cursor.Current, names));
            return Keep(data, names, seen.Contains);
        }

        /// <summary>The rows without those that repeat an earlier one. The first of equal rows stays.</summary>
        /// <param name="columns">The columns that must be equal. Default: all visible columns.</param>
        /// <exception cref="InvalidOperationException">A column is missing.</exception>
        public IDataHandle WithoutDuplicates(params string[] columns)
        {
            var names = Names(data, columns);
            var seen = new HashSet<object?[]>(RowValues.Instance);
            return Keep(data, names, seen.Add);
        }
    }

    private static string[] Names(IDataHandle data, string[] columns)
    {
        if (columns.Length == 0)
            return [.. data.Schema.Columns.Where(c => !c.IsHidden).Select(c => c.Name).Distinct()];
        foreach (var name in columns)
            if (data.Schema.FindByName(name) is null)
                throw new InvalidOperationException(
                    $"There is no column '{name}' to compare. The columns are: {string.Join(", ", data.Schema.Columns.Select(c => c.Name))}.");
        return columns;
    }

    private static IDataHandle Keep(IDataHandle data, string[] names, Func<object?[], bool> wanted)
    {
        var rows = data.Materialize();
        var kept = new List<int>();
        using (var cursor = rows.GetCursor(names))
            for (int row = 0; cursor.MoveNext(); row++)
                if (wanted(Values(cursor.Current, names)))
                    kept.Add(row);
        return SplitExtensions.View(rows, [.. kept]);
    }

    private static object?[] Values(IRow row, string[] names)
        => Array.ConvertAll(names, name =>
        {
            var value = row.GetValue<object?>(name);
            // A row may share an array with the next one, so it is kept as a copy.
            return value is Array array ? array.Clone() : value;
        });

    /// <summary>Compares values exactly, and arrays item by item. NaN equals NaN.</summary>
    private sealed class RowValues : IEqualityComparer<object?[]>
    {
        public static readonly RowValues Instance = new();

        public bool Equals(object?[]? x, object?[]? y) => Same(x, y);

        public int GetHashCode(object?[] values)
        {
            var hash = new HashCode();
            Add(ref hash, values);
            return hash.ToHashCode();
        }

        private static bool Same(object? x, object? y)
        {
            if (x is not Array a || y is not Array b)
                return Equals(x, y);
            if (a.Length != b.Length)
                return false;
            for (int i = 0; i < a.Length; i++)
                if (!Same(a.GetValue(i), b.GetValue(i)))
                    return false;
            return true;
        }

        private static void Add(ref HashCode hash, object? value)
        {
            if (value is not Array array)
            {
                hash.Add(value);
                return;
            }
            hash.Add(array.Length);
            for (int i = 0; i < array.Length; i++)
                Add(ref hash, array.GetValue(i));
        }
    }
}
