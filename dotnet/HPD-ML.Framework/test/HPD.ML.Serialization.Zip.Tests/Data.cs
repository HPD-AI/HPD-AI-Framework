namespace HPD.ML.Serialization.Zip.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>One seeded table with a column for every kind of learner.</summary>
internal static class Data
{
    public static IDataHandle Table(int rows, int seed)
    {
        string[] words = ["The", "quick", "brown", "fox", "jumps", "over", "a", "lazy", "dog", "Again"];
        string[] colours = ["red", "green", "blue", "Red"];
        var random = new Random(seed);
        var inputs = new float[rows][];
        var isPositive = new bool[rows];
        var target = new float[rows];
        var count = new float[rows];
        var x = new float[rows];
        var gaps = new float[rows];
        var colour = new string[rows];
        var text = new string[rows];
        var key = new int[rows];
        for (int i = 0; i < rows; i++)
        {
            float a = random.NextSingle(), b = random.NextSingle(), c = random.NextSingle();
            inputs[i] = [a, b, c];
            isPositive[i] = a + b + 0.2 * (random.NextDouble() - 0.5) > 1;
            target[i] = 3 * a - 2 * b + 0.5f + 0.1f * c;
            count[i] = MathF.Floor(MathF.Exp(a + b));
            x[i] = MathF.Sin(i * 0.7f) * 10 + random.NextSingle() + (i % 37 == 36 ? 40 : 0);
            gaps[i] = i % 5 == 2 ? float.NaN : a * 100;
            colour[i] = colours[random.Next(colours.Length)];
            text[i] = string.Join(" ", Enumerable.Range(0, 6).Select(_ => words[random.Next(words.Length)])) + ".";
            key[i] = random.Next(-1, 4);
        }
        return InMemoryDataHandle.FromColumns(
            ("Inputs", inputs), ("IsPositive", isPositive), ("Target", target), ("Count", count),
            ("X", x), ("Gaps", gaps), ("Colour", colour), ("Text", text), ("Key", key));
    }
}
