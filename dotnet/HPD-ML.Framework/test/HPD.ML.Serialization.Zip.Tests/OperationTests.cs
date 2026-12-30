namespace HPD.ML.Serialization.Zip.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Recommendation;
using HPD.ML.TimeSeries;

/// <summary>The questions a model answers beside predicting, asked by name.</summary>
public class OperationTests
{
    private static IDataHandle Stars()
    {
        var rows = new List<(string User, string Film, float Stars)>();
        string[] films = ["a", "b", "c", "d", "e"];
        for (int user = 0; user < 6; user++)
            for (int film = 0; film < 5; film++)
                if ((user + film) % 3 != 0)
                    rows.Add(($"u{user}", films[film], 1 + (user + film) % 5));
        return InMemoryDataHandle.FromColumns(
            ("User", rows.Select(r => r.User).ToArray()),
            ("Film", rows.Select(r => r.Film).ToArray()),
            ("Stars", rows.Select(r => r.Stars).ToArray()));
    }

    private static IModel Recommender()
        => ILearner.MatrixFactorization("User", "Film", "Stars").Fit(Stars());

    private static IDataHandle Users(params string[] users) => InMemoryDataHandle.FromColumns(("User", users));

    private static string[] Names(ISchema schema) => [.. schema.Columns.Select(c => c.Name)];

    private static T[] Read<T>(IDataHandle data, string column)
    {
        var values = new List<T>();
        using var cursor = data.GetCursor([column]);
        while (cursor.MoveNext())
            values.Add(cursor.Current.GetValue<T>(column));
        return [.. values];
    }

    [Fact]
    public void ARecommender_SaysWhatItAnswers()
    {
        var contract = Recommender().Contract!;

        Assert.Equal(["predict", "recommend", "similar"], contract.Operations.Select(o => o.Name));
        Assert.Equal(["User"], Names(contract.Find("recommend")!.Inputs));
        Assert.Equal(["Film"], Names(contract.Find("similar")!.Inputs));
        Assert.Equal(["count", "includeSeen"], contract.Find("recommend")!.Settings.Select(s => s.Name));
        Assert.Equal(typeof(string[]), contract.Find("recommend")!.Outputs.FindByName("Items")!.Type.ClrType);
    }

    [Fact]
    public void Recommend_GivesWhatTheTypedCallGives_AlsoAfterSaving()
    {
        var model = Recommender();
        var expected = model.Recommend("u1", count: 2);

        foreach (var asked in new[] { model, RoundTrip.SaveAndLoad(model) })
        {
            var answer = asked.Invoke("recommend", Users("u1", "nobody"), new() { ["count"] = 2 });

            var items = Read<string[]>(answer, "Items");
            Assert.Equal(expected.Select(r => (string)r.Item), items[0]);
            Assert.Equal(expected.Select(r => r.Score), Read<float[]>(answer, "Scores")[0]);
            Assert.Equal(2, items[1].Length); // a new user gets what most people like
            Assert.Equal([true, false], Read<bool>(answer, "Known"));
        }
    }

    [Fact]
    public void Similar_GivesNothing_ForAnUnknownItem()
    {
        var answer = Recommender().Invoke("similar", InMemoryDataHandle.FromColumns(("Film", new[] { "a", "zzz" })));

        var items = Read<string[]>(answer, "Items");
        Assert.NotEmpty(items[0]);
        Assert.Empty(items[1]);
    }

    [Fact]
    public void AStepBeforeTheOneThatAnswers_MakesItsColumn()
    {
        var model = (new ColumnCopyTransform("User", "Who")
            | ILearner.MatrixFactorization("Who", "Film", "Stars")).Fit(Stars());

        Assert.Equal(["User"], Names(model.Contract!.Find("recommend")!.Inputs));
        var answer = model.Invoke("recommend", Users("u1"), new() { ["count"] = 1 });
        Assert.Single(Read<string[]>(answer, "Items")[0]);
    }

    [Fact]
    public void EveryProblemOfACall_IsNamedAtOnce()
    {
        var model = Recommender();

        var error = Assert.Throws<ArgumentException>(() => model.Invoke(
            "recommend", InMemoryDataHandle.FromColumns(("Film", new[] { "a" })),
            new() { ["count"] = 0, ["includeSeen"] = "yes", ["colour"] = 1 }));

        Assert.All(
            ["column 'User' is missing", "'count' must be from 1 to 1000", "'includeSeen' must be", "no setting 'colour'"],
            part => Assert.Contains(part, error.Message));
        Assert.Contains(
            "predict, recommend, similar",
            Assert.Throws<ArgumentException>(() => model.Invoke("rank", Users("u1"))).Message);
    }

    private static IDataHandle History(int days) => InMemoryDataHandle.FromColumns(
        ("Sales", Enumerable.Range(0, days).Select(i => 10 + 3 * MathF.Sin(i / 3f)).ToArray()));

    [Fact]
    public void Forecast_GivesOneRow_AsFarAheadAsAsked_AlsoAfterSaving()
    {
        var model = ILearner.SsaForecasting("Sales", options: new() { WindowSize = 8, Horizon = 3 }).Fit(History(60));

        Assert.Equal(["predict", "forecast"], model.Contract!.Operations.Select(o => o.Name));
        Assert.True(model.Contract.Find("predict")!.Stateful);

        foreach (var asked in new[] { model, RoundTrip.SaveAndLoad(model) })
        {
            Assert.Equal(3, Assert.Single(Read<float[]>(asked.Invoke("forecast", History(40)), "Forecast")).Length);
            var far = asked.Invoke("forecast", History(40), new() { ["horizon"] = 7 });
            Assert.Equal(7, Read<float[]>(far, "Forecast")[0].Length);
            Assert.Equal(7, Read<float[]>(far, "UpperBound")[0].Length);
        }

        Assert.Contains("at least 8 rows",
            Assert.Throws<ArgumentException>(() => model.Invoke("forecast", History(5))).Message);
    }
}
