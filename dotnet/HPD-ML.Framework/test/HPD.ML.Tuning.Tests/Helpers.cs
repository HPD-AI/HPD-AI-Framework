// One after another: many of these tests use all cores, and one measures time.
[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]

// Not HPD.ML.Tuning.Tests: there, the name Tuning would mean the namespace.
namespace TuningTests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>A learner whose score is made up: from the settings and the number of the fold, 1 for the first.</summary>
internal sealed class Fake(Func<int, double> scoreOfFold, Action<LearnerInput, CancellationToken>? onFit = null) : ILearner
{
    public List<IDataHandle> Seen { get; } = [];
    public IObservable<ProgressEvent> Progress { get; } = new ProgressSubject();
    public ISchema GetOutputSchema(ISchema inputSchema) => inputSchema;

    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        Seen.Add(input.TrainData);
        onFit?.Invoke(input, ct);
        return new Model(new Scored(scoreOfFold(Seen.Count)), new Nothing(), Contract: null);
    }

    public static Fake Always(double score) => new(_ => score);

    private sealed class Nothing : ILearnedParameters;
}

internal sealed class Scored(double score) : ITransform
{
    public TransformProperties Properties => new();
    public ISchema GetOutputSchema(ISchema inputSchema) => inputSchema;
    public IDataHandle Apply(IDataHandle input) => InMemoryDataHandle.FromColumns(("RMSE", new[] { score }), ("Accuracy", new[] { score }), ("Mine", new[] { score }));
}

/// <summary>Takes the made-up score as it is.</summary>
internal sealed class Metrics : ITransform
{
    public TransformProperties Properties => new();
    public ISchema GetOutputSchema(ISchema inputSchema) => new Scored(0).Apply(null!).Schema;
    public IDataHandle Apply(IDataHandle input) => input;
}

internal static class Data
{
    public static readonly IDataHandle Hundred = InMemoryDataHandle.FromColumns(("X", Enumerable.Range(0, 100).Select(i => (float)i).ToArray()));

    /// <summary>A price that is curved in the first two of the features.</summary>
    public static IDataHandle Prices(int rows, int seed, bool random = false)
    {
        var r = new Random(seed);
        var features = Enumerable.Range(0, rows).Select(_ => Enumerable.Range(0, 6).Select(_ => (float)r.NextDouble()).ToArray()).ToArray();
        return InMemoryDataHandle.FromColumns(("Features", features),
            ("Price", features.Select(f => (float)(random ? r.NextDouble() : 10 * Math.Sin(3 * f[0] * f[1]) + 2 * f[2] + r.NextDouble())).ToArray()));
    }

    public static float[] Xs(IDataHandle data)
    {
        var values = new List<float>();
        using var cursor = data.GetCursor(["X"]);
        while (cursor.MoveNext())
            values.Add(cursor.Current.GetValue<float>("X"));
        return [.. values];
    }
}
