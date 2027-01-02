namespace HPD.ML.EndToEnd.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Recommendation;

/// <summary>
/// Where the rows of matrix factorization do not fit the memory budget, they are sorted on disk and read in every round.
/// What it learns must be the same to the last bit.
/// </summary>
public sealed class RecommendationStreamingTests : IDisposable
{
    private const int Rows = 30_000;

    public void Dispose() => PassLimits.Current = new();

    // Pairs that are there several times, amounts of 0, and users with few and with many rows.
    private static Table Data(int seed)
    {
        var random = new Random(seed);
        var users = new string[Rows];
        var items = new long[Rows];
        var stars = new double[Rows];
        var amounts = new double[Rows];
        for (int i = 0; i < Rows; i++)
        {
            users[i] = "u" + (int)(400 * Math.Pow(random.NextDouble(), 3));
            items[i] = random.Next(150);
            stars[i] = random.Next(1, 11) / 2.0;
            amounts[i] = random.Next(6) == 0 ? 0 : random.Next(1, 20) / 3.0;
        }
        return Table.From(("User", users), ("Item", items), ("Stars", stars), ("Amount", amounts));
    }

    private static List<object> Learn(ILearner learner, IDataHandle? validation, long? held)
    {
        PassLimits.Current = new() { HeldBytes = held };
        var seen = new List<object>();
        using var losses = learner.Progress.Subscribe(new Losses(seen));
        var model = learner.Fit(new LearnerInput(Data(1), validation));
        var scored = model.Transform.Apply(Data(3));
        foreach (var batch in scored.Batches())
            using (batch)
                for (int row = 0; row < batch.Rows; row++)
                    seen.Add(batch["Score"].GetValue(row)!);
        var parameters = (RecommendationParameters)model.Parameters;
        foreach (var user in parameters.Users)
            seen.AddRange(parameters.Recommend(user, 5).Select(r => (object)(r.Item, r.Score)));
        return seen;
    }

    private sealed class Losses(List<object> into) : IObserver<ProgressEvent>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(ProgressEvent value) => into.Add((value.MetricName, value.MetricValue));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Ratings_FromDisk_LearnTheSame(bool validated)
    {
        ILearner Make() => new MatrixFactorizationLearner("User", "Item", "Stars", new() { Seed = 5, Iterations = 4, Factors = 6 });
        var validation = validated ? Data(2) : null;

        var held = Learn(Make(), validation, null);

        Assert.Equal(held, Learn(Make(), validation, 0));
        // Some rows fit and some do not.
        Assert.Equal(held, Learn(Make(), validation, 200_000));
    }

    [Theory]
    [InlineData("Amount")]
    [InlineData(null)]
    public void Choices_FromDisk_LearnTheSame(string? amount)
    {
        ILearner Make() => new ImplicitMatrixFactorizationLearner("User", "Item", amount, new() { Seed = 5, Iterations = 4, Factors = 6 });

        var held = Learn(Make(), null, null);

        Assert.Equal(held, Learn(Make(), null, 0));
        Assert.Equal(held, Learn(Make(), null, 200_000));
    }
}
