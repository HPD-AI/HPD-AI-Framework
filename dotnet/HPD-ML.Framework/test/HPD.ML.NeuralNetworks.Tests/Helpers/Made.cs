namespace HPD.ML.NeuralNetworks.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Small made-up tables with something to learn. The same seed gives the same table.</summary>
internal static class Made
{
    public static InMemoryDataHandle Table(params (string Name, FieldType Type, Array Values)[] columns)
        => new(
            new Schema([.. columns.Select(c => new Column(c.Name, c.Type))], default),
            columns.ToDictionary(c => c.Name, c => c.Values));

    /// <summary>Left is true for the old in Paris and for the young elsewhere.</summary>
    public static InMemoryDataHandle Customers(int rows, int seed)
    {
        var random = new Random(seed);
        string[] cities = ["Paris", "London", "Rome"];
        float[] age = [.. Enumerable.Range(0, rows).Select(_ => 18f + random.Next(60))];
        string[] city = [.. age.Select(_ => cities[random.Next(3)])];
        bool[] left = [.. age.Zip(city, (a, c) => a > 45 == (c == "Paris"))];
        return Table(
            ("Age", FieldType.Scalar<float>(), age), ("City", FieldType.Scalar<string>(), city), ("Left", FieldType.Scalar<bool>(), left));
    }

    /// <summary>Amount is a little more than linear in the three features.</summary>
    public static InMemoryDataHandle Amounts(int rows, int seed)
    {
        var random = new Random(seed);
        float[][] features = [.. Enumerable.Range(0, rows).Select(_ => Numbers(random, 3))];
        return Table(
            ("Features", FieldType.Vector<float>(3), features),
            ("Amount", FieldType.Scalar<float>(), features.Select(f => f[0] - 2 * f[1] + f[1] * f[2]).ToArray()));
    }

    /// <summary>Kind is 0 for a lying line, 1 for a standing one and 2 for a cross, somewhere in the photo.</summary>
    public static InMemoryDataHandle Photos(int rows, int seed)
    {
        var random = new Random(seed);
        int[] kinds = [.. Enumerable.Range(0, rows).Select(_ => random.Next(3))];
        return Table(
            ("Photo", FieldType.Vector<float>(1, 12, 12), kinds.Select(k => Photo(random, k)).ToArray()),
            ("Kind", FieldType.Scalar<int>(), kinds));
    }

    /// <summary>
    /// Words: 1 is good, 2 is bad, 3 is not, and 4 to 11 mean nothing. "Not" counts only right before good or bad.
    /// </summary>
    public static InMemoryDataHandle Reviews(int rows, int seed)
    {
        var random = new Random(seed);
        var texts = new int[rows][];
        var happy = new bool[rows];
        for (int i = 0; i < rows; i++)
        {
            var words = Enumerable.Range(0, random.Next(3, 9)).Select(_ => random.Next(4, 12)).ToList();
            bool good = random.Next(2) == 0, turned = random.Next(2) == 0;
            int at = random.Next(words.Count);
            words.Insert(at, good ? 1 : 2);
            words.Insert(turned ? at : random.Next(at + 1, words.Count + 1), 3);
            texts[i] = [.. words];
            happy[i] = good != turned;
        }
        return Table(("Words", new(typeof(int[])), texts), ("Happy", FieldType.Scalar<bool>(), happy));
    }

    /// <summary>Price depends on the photo and on the facts.</summary>
    public static InMemoryDataHandle Houses(int rows, int seed)
    {
        var random = new Random(seed);
        int[] kinds = [.. Enumerable.Range(0, rows).Select(_ => random.Next(2))];
        float[][] facts = [.. kinds.Select(_ => new[] { random.NextSingle(), random.NextSingle() })];
        return Table(
            ("Photo", FieldType.Vector<float>(1, 12, 12), kinds.Select(k => Photo(random, k)).ToArray()),
            ("Facts", FieldType.Vector<float>(2), facts),
            ("Price", FieldType.Scalar<float>(), kinds.Zip(facts, (k, f) => k == 0 ? f[0] : 1 + f[1]).ToArray()));
    }

    /// <summary>End is what 0.8 * value + 0.5 gives, repeated as often as the second feature says.</summary>
    public static InMemoryDataHandle Rounds(int rows, int fewest, int most, int seed)
    {
        var random = new Random(seed);
        var features = new float[rows][];
        var ends = new float[rows];
        for (int i = 0; i < rows; i++)
        {
            float value = random.NextSingle() * 4 - 2;
            int times = random.Next(fewest, most + 1);
            features[i] = [value, times];
            for (int k = 0; k < times; k++)
                value = 0.8f * value + 0.5f;
            ends[i] = value;
        }
        return Table(("Features", FieldType.Vector<float>(2), features), ("End", FieldType.Scalar<float>(), ends));
    }

    /// <summary>From -1 to 1.</summary>
    public static float[] Numbers(Random random, int count)
        => [.. Enumerable.Range(0, count).Select(_ => random.NextSingle() * 2 - 1)];

    public static T[] Read<T>(IDataHandle data, string column)
    {
        var values = new List<T>();
        using var cursor = data.GetCursor([column]);
        while (cursor.MoveNext())
            values.Add(cursor.Current.GetValue<T>(column));
        return [.. values];
    }

    /// <summary>All numbers of Score, one row after another.</summary>
    public static float[] Scores(IDataHandle data)
        => [.. Read<object>(data, "Score").SelectMany(s => s as float[] ?? [(float)s])];

    /// <summary>The scores without any rounding, as text.</summary>
    public static string Bits(IDataHandle data)
        => string.Join(" ", Scores(data).Select(s => BitConverter.SingleToUInt32Bits(s).ToString("X8")));

    private static float[] Photo(Random random, int kind)
    {
        float[] photo = [.. Enumerable.Range(0, 144).Select(_ => random.NextSingle() * 0.4f)];
        int y = random.Next(2, 10), x = random.Next(2, 10);
        for (int d = -2; d <= 2; d++)
        {
            if (kind != 1)
                photo[y * 12 + x + d] = 1;
            if (kind != 0)
                photo[(y + d) * 12 + x] = 1;
        }
        return photo;
    }
}
