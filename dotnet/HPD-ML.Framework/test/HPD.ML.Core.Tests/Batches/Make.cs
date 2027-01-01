using HPD.ML.Abstractions;

namespace HPD.ML.Core.Tests.Batches;

internal static class Make
{
    public static BatchPool Pool(long budget = 1 << 24) => new(budget, fillReturned: true);

    public static ColumnData Numbers<T>(BatchPool pool, params T?[] values) where T : unmanaged
    {
        using var writer = new ColumnWriter<T>(pool: pool);
        foreach (var value in values)
            if (value is { } there)
                writer.Append(there);
            else
                writer.AppendMissing();
        return writer.Finish();
    }

    public static ColumnData Text(BatchPool pool, params string?[] values)
    {
        using var builder = new TextBuilder(pool: pool);
        foreach (var value in values)
            builder.Append(value);
        return builder.Finish();
    }

    public static ColumnData Lists(BatchPool pool, params int[]?[] rows)
    {
        using var lists = new ListBuilder(pool);
        using var values = new ColumnWriter<int>(pool: pool);
        foreach (var row in rows)
            if (row is null)
                lists.AppendMissing();
            else
            {
                values.Append(row);
                lists.Append(row.Length);
            }
        return lists.Finish(values.Finish());
    }

    public static ColumnBatch Batch(params (string Name, ColumnData Column)[] columns)
        => new(new DataSchema(columns.Select(c => new DataField(c.Name, c.Column.Type))), columns.Select(c => c.Column).ToArray());

    public static string?[] Strings(TextColumn column)
    {
        var strings = new string?[column.Length];
        for (int i = 0; i < strings.Length; i++)
            strings[i] = column.GetString(i);
        return strings;
    }

    public static bool[] Present(Validity validity)
    {
        var present = new bool[validity.Length];
        for (int i = 0; i < present.Length; i++)
            present[i] = validity[i];
        return present;
    }
}
