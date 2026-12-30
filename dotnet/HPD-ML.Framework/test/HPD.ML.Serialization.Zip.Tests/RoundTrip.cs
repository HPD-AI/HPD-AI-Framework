namespace HPD.ML.Serialization.Zip.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Saves and loads with separate serializers, and compares results exactly.</summary>
internal static class RoundTrip
{
    public static IModel SaveAndLoad(IModel model)
    {
        using var stream = new MemoryStream();
        new ZipSerializer().Save(model, SaveContent.All, new ZipFormat(), stream);
        stream.Position = 0;
        return new ZipSerializer().Load(new ZipFormat(), stream);
    }

    public static ITransform SaveAndLoad(ITransform transform)
    {
        using var stream = new MemoryStream();
        new ZipSerializer().Save(
            new Model(transform, new TestParameters(), Contract: null), SaveContent.PipelineTopology, new ZipFormat(), stream);
        stream.Position = 0;
        return new ZipSerializer().LoadTransform(new ZipFormat(), stream);
    }

    public static void AssertSame(IModel expected, IModel actual, IDataHandle data)
    {
        AssertSame(expected.Transform, actual.Transform, data);
        Assert.IsType(expected.Parameters.GetType(), actual.Parameters);
    }

    public static void AssertSame(ITransform expected, ITransform actual, IDataHandle data)
    {
        Assert.IsType(expected.GetType(), actual);
        Assert.Equal(expected.Properties, actual.Properties);
        AssertSameSchema(expected.GetOutputSchema(data.Schema), actual.GetOutputSchema(data.Schema));

        var expectedRows = Rows(expected.Apply(data));
        Assert.NotEmpty(expectedRows);
        Assert.Equal(expectedRows, Rows(actual.Apply(data)));
        // Twice, since a stateful transform must start afresh.
        Assert.Equal(expectedRows, Rows(actual.Apply(data)));
    }

    public static void AssertSameSchema(ISchema expected, ISchema actual)
        => Assert.Equal(Describe(expected), Describe(actual));

    private static List<string> Describe(ISchema schema)
        => [$"{schema.Level}", .. schema.Columns.Select(c =>
            $"{c.Name}|{c.Type.ClrType}|{c.Type.IsVector}|{Text(c.Type.Dimensions?.ToArray())}|{c.IsHidden}|" +
            string.Join(";", c.Annotations.Keys.Select(k =>
                c.Annotations.TryGetValue<object>(k, out var v) ? $"{k}={Text(v)}" : k)))];

    /// <summary>Every value of every row, floating point as its bits.</summary>
    public static List<string> Rows(IDataHandle data)
    {
        var names = data.Schema.Columns.Select(c => c.Name).ToArray();
        var rows = new List<string>();
        using var cursor = data.GetCursor(names);
        while (cursor.MoveNext())
            rows.Add(Row(cursor.Current, data.Schema));
        return rows;
    }

    public static string Row(IRow row, ISchema schema)
        => string.Join("|", schema.Columns.Select(c => Text(row.GetValue<object>(c.Name))));

    private static string Text(object? value) => value switch
    {
        null => "null",
        float f => $"f{BitConverter.SingleToInt32Bits(f):X8}",
        double d => $"d{BitConverter.DoubleToInt64Bits(d):X16}",
        string s => $"\"{s}\"",
        Array a => $"{a.GetType().Name}[{string.Join(",", a.Cast<object?>().Select(Text))}]",
        _ => $"{value.GetType().Name}:{value}"
    };
}
