namespace HPD.ML.EndToEnd.Tests;

using System.Globalization;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.DataSources;
using HPD.ML.Evaluation;
using HPD.ML.Recommendation;
using HPD.ML.Serialization.Zip;
using HPD.ML.Transforms;

/// <summary>Films and products for people, from a file to a list. The examples of the README are here too.</summary>
public sealed class RecommendationJourneyTests : IDisposable
{
    private readonly List<string> _files = [];

    public void Dispose() => _files.ForEach(File.Delete);

    /// <summary>Half of the people like action and the others like romance. Some films are better, and some people kinder.</summary>
    private IDataHandle Ratings(int seed)
    {
        var random = new Random(seed);
        double Noise() => random.NextDouble() - 0.5;
        double[] good = [.. Enumerable.Range(0, 60).Select(_ => 1.5 * Noise())], kind = [.. Enumerable.Range(0, 200).Select(_ => Noise())];
        var lines = new List<string> { "User,Film,Stars,When" };
        for (int row = 0; row < 5000; row++)
        {
            int user = random.Next(200), film = random.Next(60);
            double stars = 3 + good[film] + kind[user] + (user % 2 == film % 2 ? 1.2 : -1.2) + Noise();
            string written = row % 50 == 7 ? "" : stars.ToString("F1", CultureInfo.InvariantCulture);
            lines.Add($"{1000 + user},{(film % 2 == 0 ? "action" : "romance")} {film},{written},{row}");
        }
        string path = Path.GetTempFileName();
        _files.Add(path);
        File.WriteAllLines(path, lines);
        return CsvDataHandle.Create(path);
    }

    /// <summary>Before training, and not a step of the pipeline: the model must also take pairs without stars.</summary>
    private IDataHandle Rated(int seed) => ITransform.DropMissing("Stars").Apply(Ratings(seed));

    private static readonly ILearner Pipeline = new ColumnRenameTransform("Film", "Movie")
        | ILearner.MatrixFactorization("User", "Movie", "Stars", new() { Seed = 1 });

    [Fact]
    public void FilmsFromAFile_AreRecommended_AlsoAfterLoading()
    {
        var model = Pipeline.Fit(Rated(seed: 1));
        using var file = new MemoryStream();
        new ZipSerializer().Save(model, SaveContent.All, new ZipFormat(), file);
        file.Position = 0;
        var loaded = new ZipSerializer().Load(new ZipFormat(), file);

        foreach (int user in new[] { 1000, 1001, 1002, 1003 })
        {
            var best = loaded.Recommend(user, count: 5);
            Assert.All(best, film => Assert.StartsWith(user % 2 == 0 ? "action" : "romance", (string)film.Item));
            Assert.Equal(model.Recommend(user, count: 5), best);
        }
        Assert.All(loaded.Similar("action 10", count: 10), film => Assert.StartsWith("action", (string)film.Item));

        var one = loaded.PredictOne(("User", 1000), ("Film", "action 10"));
        Assert.True(one.GetValue<bool>("Known"));
        Assert.Equal(loaded.Recommend(1000, 60, includeSeen: true).Single(f => f.Item is "action 10").Score, one.GetValue<float>("Score"));
        Assert.False(loaded.PredictOne(("User", 7), ("Film", "action 10")).GetValue<bool>("Known"));
    }

    [Fact]
    public void AMissingRating_SaysWhatToDo()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Pipeline.Fit(Ratings(seed: 1)));
        Assert.StartsWith("Row 7 of 'Stars' is missing. Leave out what was not rated before Fit: ITransform.DropMissing(\"Stars\").Apply(data).", error.Message);
    }

    [Fact]
    public void SplitAndCrossValidation_Measure()
    {
        var ratings = Rated(seed: 2).Materialize();
        var (train, test) = ratings.Split(0.2, seed: 1);
        var model = Pipeline.Fit(train);
        Assert.InRange(model.Apply(test).RegressionMetrics("Stars").RMSE, 0.28, 0.45); // the noise alone is 0.29

        var result = CrossValidator.Evaluate(ratings, Pipeline, ITransform.RegressionMetrics("Stars"), folds: 3, seed: 1);
        Assert.All(result.Folds, fold => Assert.InRange(TestData.Column<double>(fold.Metrics, "RMSE").Single(), 0.28, 0.45));
    }

    [Fact]
    public void AnOldModel_CannotBeContinued_AndThatIsSaid()
    {
        var ratings = Rated(seed: 1);
        ILearner[] learners = [ILearner.MatrixFactorization("User", "Film", "Stars"), ILearner.ImplicitMatrixFactorization("User", "Film")];
        foreach (var learner in learners)
        {
            var old = learner.Fit(ratings);
            var error = Assert.Throws<NotSupportedException>(() => learner.Fit(ratings, from: old));
            Assert.StartsWith($"{learner.GetType().Name} cannot continue training from an existing model", error.Message);
        }
    }

    [Fact]
    public void Readme_Stars()
    {
        var ratings = InMemoryDataHandle.FromColumns(
            ("User", new[] { "Anna", "Anna", "Anna", "Anna", "Ben", "Ben", "Ben", "Ben", "Cleo", "Cleo", "Dan", "Dan" }),
            ("Movie", new[] { "Alien", "Dune", "Matrix", "Titanic", "Alien", "Dune", "Titanic", "Notebook", "Titanic", "Notebook", "Alien", "Dune" }),
            ("Stars", new[] { 5f, 5f, 5f, 1f, 1f, 2f, 5f, 5f, 5f, 4f, 4f, 5f }));

        var model = ILearner.MatrixFactorization("User", "Movie", "Stars").Fit(ratings);

        var best = model.Recommend("Dan", count: 10);          // items with scores, best first
        var alike = model.Similar("Alien", count: 10);         // items like this one
        var one = model.PredictOne(("User", "Dan"), ("Movie", "Titanic"));
        float stars = one.GetValue<float>("Score");            // the stars that Dan would give

        Assert.Equal("Matrix", best[0].Item);
        Assert.Equal(["Notebook", "Titanic"], best.Skip(1).Select(b => (string)b.Item).Order());
        Assert.Equal(["Dune", "Matrix"], alike.Take(2).Select(a => (string)a.Item).Order());
        Assert.All(alike.Skip(2), a => Assert.True(a.Score < 0));
        Assert.True(stars < best[0].Score);
    }

    [Fact]
    public void Readme_HitRate()
    {
        var random = new Random(1);
        var pairs = Enumerable.Range(0, 20000).Select(_ => (User: random.Next(300), Product: random.Next(100)))
            .Where(p => p.User % 4 == p.Product % 4 || random.Next(10) == 0).Distinct().ToArray();
        IDataHandle purchases = InMemoryDataHandle.FromColumns(
            ("User", pairs.Select(p => $"user {p.User}").ToArray()), ("Product", pairs.Select(p => $"product {p.Product}").ToArray()));

        var (train, test) = purchases.Split(0.2, seed: 1);
        var model = ILearner.ImplicitMatrixFactorization("User", "Product").Fit(train);

        int hits = 0, count = 0;
        using var rows = test.GetCursor(["User", "Product"]);
        while (rows.MoveNext())
        {
            var best = model.Recommend(rows.Current.GetValue<string>("User"), count: 10);
            if (best.Any(b => b.Item.Equals(rows.Current.GetValue<string>("Product"))))
                hits++;
            count++;
        }
        Console.WriteLine($"{(double)hits / count:P0} of the purchases that were held out are in the first 10");

        Assert.InRange((double)hits / count, 0.3, 0.9); // 10 of 100 products at random give 0.1
    }
}
