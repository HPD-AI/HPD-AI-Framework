namespace HPD.ML.LightGBM.Tests;

using HPD.ML.Core;

/// <summary>A small seeded problem for every objective, with missing values, zeros and a category code.</summary>
internal static class TrainingData
{
    public const int Classes = 3;

    /// <summary>Features: [a number, a number that is often NaN, a number that is often zero, a category from 0 to 39].</summary>
    public static float[][] Features(int rows, int seed)
    {
        var random = new Random(seed);
        return [.. Enumerable.Range(0, rows).Select(_ => new[]
        {
            random.NextSingle() * 4 - 2,
            random.Next(4) == 0 ? float.NaN : random.NextSingle() * 10,
            random.Next(3) == 0 ? 0f : random.NextSingle() * 2 - 1,
            random.Next(40),
        })];
    }

    public static float Signal(float[] x)
        => x[0] + (float.IsNaN(x[1]) ? 1.5f : 0.1f * x[1]) + (x[2] == 0 ? -1f : x[2]) + ((int)x[3] % 3 - 1);

    public static float Label(LightGbmObjective objective, float[] x) => objective switch
    {
        LightGbmObjective.Binary => Signal(x) > 0.5f ? 1 : 0,
        LightGbmObjective.Multiclass => Signal(x) switch { < -0.5f => 0, < 1 => 1, _ => 2 },
        LightGbmObjective.Poisson or LightGbmObjective.Tweedie => MathF.Round(MathF.Exp(Signal(x))),
        LightGbmObjective.Ranking => Math.Clamp(MathF.Round(Signal(x) + 1), 0, 4),
        _ => Signal(x) + 10,
    };

    public static InMemoryDataHandle Create(LightGbmObjective objective, int rows = 300, int seed = 1)
        => Create(Features(rows, seed), x => Label(objective, x));

    public static InMemoryDataHandle Create(float[][] features, Func<float[], float> label)
        => InMemoryDataHandle.FromColumns(
            ("Features", features),
            ("Label", features.Select(label).ToArray()),
            ("GroupId", Enumerable.Range(0, features.Length).Select(i => i / 10).ToArray()),
            ("Weight", Enumerable.Range(0, features.Length).Select(i => 0.25f + i % 4).ToArray()));

    /// <summary>One thread, so that two trainings give the same model.</summary>
    public static LightGbmOptions Options(LightGbmObjective objective, int iterations = 10) => new()
    {
        Objective = objective,
        NumberOfClasses = objective == LightGbmObjective.Multiclass ? Classes : null,
        NumberOfIterations = iterations,
        NumberOfLeaves = 15,
        MinDataInLeaf = 5,
        NumberOfThreads = 1,
        Seed = 7,
    };

    /// <summary>
    /// Rows that the training data does not have: every special value in every feature, and the thresholds
    /// of the trees with the floats on both sides of them.
    /// </summary>
    public static float[][] Probes(TreeEnsemble ensemble)
    {
        float[] special =
        [
            float.NaN, 0f, -0f, 1e-36f, -1e-36f, 1e-35f, -1e-35f, 1e-34f, -1e-34f, 0.5f, -0.5f, -1f, -1.5f, 1f, 1.9f, 31f, 32f, 39f, 40f, 64f, 1000f,
            1e10f, -1e10f, 3e9f, float.MaxValue, float.MinValue, float.PositiveInfinity, float.NegativeInfinity
        ];
        var random = new Random(5);
        var rows = new List<float[]>(Features(200, seed: 99));
        void Add(int feature, float value)
        {
            // Twice: beside ordinary values, and beside missing ones.
            var row = (float[])rows[random.Next(200)].Clone();
            row[feature] = value;
            rows.Add(row);
            row = [float.NaN, float.NaN, float.NaN, float.NaN];
            row[feature] = value;
            rows.Add(row);
        }

        for (int feature = 0; feature < 4; feature++)
            foreach (float value in special)
                Add(feature, value);
        foreach (var tree in ensemble.Trees)
            for (int node = 0; node < tree.SplitFeatures.Length; node++)
            {
                float threshold = (float)tree.Thresholds[node];
                foreach (float value in new[] { threshold, MathF.BitIncrement(threshold), MathF.BitDecrement(threshold) })
                    Add(tree.SplitFeatures[node], value);
            }
        return [.. rows];
    }
}
