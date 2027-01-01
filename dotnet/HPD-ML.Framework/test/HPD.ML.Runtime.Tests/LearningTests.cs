namespace HPD.ML.Runtime.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Regression;
using HPD.ML.Serialization.Zip;
using HPD.ML.Transforms;

public class LearningTests : ModelFiles
{
    private static ILearner Pipeline()
        => ITransform.Concatenate("Features", "Size")
            | ILearner.OnlineGradientDescent("Price", options: new() { NumberOfIterations = 20 });

    private static float[] Between0And1(int count, int seed = 0)
    {
        var random = new Random(seed);
        return [.. Enumerable.Range(0, count).Select(_ => (float)random.NextDouble())];
    }

    private static IDataHandle Priced(float[] sizes, float slope)
        => Table.From(("Size", sizes), ("Price", sizes.Select(s => slope * s).ToArray()));

    private static IDataHandle Prices(float[] sizes, float slope)
        => Table.From(("Price", sizes.Select(s => slope * s).ToArray()));

    /// <summary>A model of price = 2 × size.</summary>
    private string Trained(string name = "price")
        => Saved(Pipeline().Fit(Priced(Between0And1(200, 9), 2)), name);

    private static ModelLoadOptions Learns(LearningOptions? options = null)
        => new() { Learning = options ?? new() { Learner = Pipeline(), Label = "Price" } };

    private static async Task<float> PriceOfOne(ModelRuntime models)
        => Scores(await models["price"].PredictAsync(Sizes(1)))[0];

    /// <summary>Asks about some sizes and then says that each costs three times its size.</summary>
    private static async Task AskAndTell(ModelRuntime models, int rows, int seed)
    {
        var sizes = Between0And1(rows, seed);
        var answer = await models["price"].PredictAsync(Sizes(sizes));
        await models["price"].FeedbackAsync(answer.Id!, Prices(sizes, 3));
    }

    [Fact]
    public async Task WhatWasTold_IsLearned_ByANewVersion_ThatServesOnlyOncePromoted()
    {
        await using var models = new ModelRuntime();
        var old = await models.LoadAsync("price", Trained(), Learns());
        await AskAndTell(models, 200, 1);
        await AskAndTell(models, 200, 2);
        Assert.Equal(400, models["price"].Learning!.NewRows);

        var update = await models["price"].UpdateAsync();

        Assert.Equal((320, 80, false), (update.LearnedRows, update.JudgedRows, update.Promoted));
        Assert.Equal(old.Version, update.FromVersion);
        Assert.True(update.NewError < update.ServingError / 3, $"{update.NewError} against {update.ServingError}");
        Assert.Equal(2, await PriceOfOne(models), 1);
        Assert.Equal(ModelRole.Shadow, models["price"].Info.Versions.Single(v => v.Version == update.Version).Role);
        Assert.Equal((0, update), (models["price"].Learning!.NewRows, models["price"].Learning!.Last));

        await models.PromoteAsync("price", update.Version);
        Assert.Equal(3, await PriceOfOne(models), 1);

        // The file says where it came from, and its summary counts the rows it learned from with those before.
        var model = new ZipSerializer().Load(new LoadRequest(
            new ZipFormat(), new System.Buffers.ReadOnlySequence<byte>(File.ReadAllBytes(update.Path))));
        Assert.Equal((old.Version, 320), (model.Contract!.Origin!.FromVersion, model.Contract.Origin.Rows));
        Assert.Equal(520, model.Contract.Reference!.Single(c => c.Column == "Size").Rows);

        // The next one learns from all that is kept again, and counts only the rows that it had not.
        await AskAndTell(models, 100, 3);
        var next = await models["price"].UpdateAsync();
        var second = new ZipSerializer().Load(new LoadRequest(
            new ZipFormat(), new System.Buffers.ReadOnlySequence<byte>(File.ReadAllBytes(next.Path))));
        Assert.Equal(400, second.Contract!.Origin!.Rows);
        Assert.Equal(600, second.Contract.Reference!.Single(c => c.Column == "Size").Rows);
    }

    [Fact]
    public async Task WithARule_ABetterVersionServesByItself_AndUpdatesStartByThemselves()
    {
        await using var models = new ModelRuntime();
        var old = await models.LoadAsync("price", Trained(), Learns(new()
        {
            Learner = Pipeline(), Label = "Price", UpdateAfter = 300, Promote = new(BetterBy: 0.5, MinRows: 50)
        }));
        await AskAndTell(models, 200, 1);
        Assert.Null(models["price"].Learning!.Last);
        await AskAndTell(models, 200, 2);

        for (int i = 0; models["price"].Learning!.Last is null; i++)
        {
            Assert.True(i < 1000, models["price"].Learning!.LastError ?? "No update ran.");
            await Task.Delay(10);
        }

        Assert.True(models["price"].Learning!.Last!.Promoted);
        Assert.Equal(3, await PriceOfOne(models), 1);
        Assert.Equal(old.Version, models["price"].Info.Versions.Single(v => v.Role == ModelRole.Former).Version);
    }

    [Fact]
    public async Task Examples_SingleRows_AndAnotherUpdate()
    {
        await using var models = new ModelRuntime();
        await models.LoadAsync("price", Trained(), Learns());
        var sizes = Between0And1(30, 4);
        var answer = await models["price"].PredictAsync(Sizes(sizes));

        await models["price"].FeedbackAsync(answer.Id!, Prices(sizes[5..15], 3), [.. Enumerable.Range(5, 10)]);
        await models["price"].FeedbackAsync(answer.Id!, Prices(sizes[10..25], 3), [.. Enumerable.Range(10, 15)]);
        Assert.Equal(20, models["price"].Learning!.NewRows);
        await models["price"].AddExamplesAsync(Priced(Between0And1(100, 5), 3));
        var first = await models["price"].UpdateAsync();
        Assert.Equal(96, first.LearnedRows); // 120 rows, a fifth held back

        await models["price"].AddExamplesAsync(Priced(Between0And1(100, 6), 3));
        var second = await models["price"].UpdateAsync();

        Assert.Equal([ModelRole.Serving, ModelRole.Shadow], models["price"].Info.Versions.Select(v => v.Role));
        Assert.Equal(second.Version, models["price"].Info.Versions[1].Version);
    }

    [Fact]
    public async Task WhatCannotBeTaken_IsSaid()
    {
        await using var models = new ModelRuntime();
        string path = Trained();
        var ordinary = ITransform.Concatenate("Features", "Size") | ILearner.OrdinaryLeastSquares("Price");
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => models.LoadAsync("price", path, Learns(new() { Learner = ordinary, Label = "Price" })));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => models.LoadAsync("price", path, Learns(new() { Learner = Pipeline(), Label = "Size" })));

        await models.LoadAsync("plain", path);
        Assert.Null((await models["plain"].PredictAsync(Sizes(1))).Id);
        Assert.Null(models["plain"].Learning);
        await Assert.ThrowsAsync<InvalidOperationException>(() => models["plain"].UpdateAsync());

        await models.LoadAsync("price", path, Learns());
        var price = models["price"];
        var answer = await price.PredictAsync(Sizes(1, 2));
        await Assert.ThrowsAsync<FeedbackNotFoundException>(() => price.FeedbackAsync("none", Prices([1], 3)));
        await Assert.ThrowsAsync<ArgumentException>(() => price.FeedbackAsync(answer.Id!, Prices([1], 3)));
        await Assert.ThrowsAsync<ArgumentException>(() => price.FeedbackAsync(answer.Id!, Prices([1], 3), [2]));
        await Assert.ThrowsAsync<ArgumentException>(() => price.FeedbackAsync(answer.Id!, Sizes(1, 2)));
        await Assert.ThrowsAsync<ArgumentException>(() => price.FeedbackAsync(answer.Id!, Prices([float.NaN, 1], 3)));
        await price.FeedbackAsync(answer.Id!, Prices([1, 2], 3));
        var few = await Assert.ThrowsAsync<InvalidOperationException>(() => price.UpdateAsync());
        Assert.Contains("2 labelled rows", few.Message);
        Assert.Equal(few.Message, price.Learning!.LastError);

        Assert.True(await price.ForgetAsync(answer.Id!));
        Assert.False(await price.ForgetAsync(answer.Id!));
        await Assert.ThrowsAsync<FeedbackNotFoundException>(() => price.FeedbackAsync(answer.Id!, Prices([1, 2], 3)));
    }

    [Fact]
    public async Task KeptRows_AreTheirOwn_AndOtherTypesAreRefused()
    {
        var store = new MemoryFeedbackStore();
        await using var models = new ModelRuntime();
        await models.LoadAsync("price", Trained(), Learns(new() { Learner = Pipeline(), Label = "Price", Store = store }));
        var sizes = new float[] { 1, 2 };

        // Borrowed memory is not copied into a table: what is kept must be.
        var answer = await models["price"].PredictAsync(Table.From(("Size", ColumnData.Borrow<float>(sizes))));
        sizes[0] = 99; // the caller fills the array again

        var kept = await store.FindAsync("price", FeedbackKind.Asked, answer.Id!);
        Assert.Equal([1f, 2f], Column<float>(kept!.Rows, "Size"));
        await Assert.ThrowsAsync<ArgumentException>(() => models["price"].AddExamplesAsync(
            Table.From(("Size", new[] { 1.0 }), ("Price", new[] { 3f }))));
        await models["price"].AddExamplesAsync(Priced([1], 3));
        await models["price"].AddExamplesAsync(
            Table.From(("Size", new[] { 1f }), ("Price", new[] { 3.0 })));
        var mixed = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            for (int i = 0; i < 20; i++)
                await models["price"].AddExamplesAsync(Priced([1], 3));
            await models["price"].UpdateAsync();
        });
        Assert.Contains("'Price' is Float32", mixed.Message);
    }

    [Fact]
    public async Task RowsLeave_WithAge_AndWhenThereAreTooMany()
    {
        var clock = new ModelRuntimeTests.Clock();
        await using var models = new ModelRuntime(new() { Time = clock });
        await models.LoadAsync("price", Trained(), Learns(new()
        {
            Learner = Pipeline(), Label = "Price", Keep = TimeSpan.FromDays(1), MaxRows = 25
        }));
        var price = models["price"];
        Task Tell(ModelAnswer answer) => price.FeedbackAsync(answer.Id!, Prices(new float[10], 3));

        var first = await price.PredictAsync(Sizes(new float[10]));
        var second = await price.PredictAsync(Sizes(new float[10]));
        await price.PredictAsync(Sizes(new float[10]));
        await Assert.ThrowsAsync<FeedbackNotFoundException>(() => Tell(first));
        await Tell(second);

        clock.Advance(TimeSpan.FromDays(2));
        await price.PredictAsync(Sizes(new float[10]));
        await Assert.ThrowsAsync<FeedbackNotFoundException>(() => Tell(second));
    }

    [Fact]
    public async Task WithFiles_AnswersToldAfterARestart_AreStillLearned()
    {
        string path = Trained(), rows = Path.Combine(Folder, "rows");
        LearningOptions Options() => new() { Learner = Pipeline(), Label = "Price", Store = new FileFeedbackStore(rows) };
        var sizes = Between0And1(100, 3);
        string id;
        await using (var first = new ModelRuntime())
        {
            await first.LoadAsync("price", path, Learns(Options()));
            id = (await first["price"].PredictAsync(Sizes(sizes))).Id!;
        }

        await using var second = new ModelRuntime();
        await second.LoadAsync("price", path, Learns(Options()));
        await second["price"].FeedbackAsync(id, Prices(sizes, 3));
        var update = await second["price"].UpdateAsync();

        Assert.Equal(80, update.LearnedRows);
        Assert.True(await second["price"].ForgetAsync(id));
        Assert.Empty(Directory.GetFiles(rows, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task RowsOfEveryKind_ComeBackFromAFile()
    {
        var store = new FileFeedbackStore(Path.Combine(Folder, "kinds"));
        var data = Table.From(
            ("F", new[] { 1.5f, float.NaN }), ("D", new[] { 2.5, 3 }), ("I", new[] { -1, 2 }),
            ("L", new[] { 5L, long.MaxValue }), ("B", new[] { true, false }), ("S", new[] { "naïve", "" }),
            ("V", new float[][] { [1, 2], [] }), ("Bytes", new byte[][] { [7], [] }),
            ("Pair", new float?[]?[] { [1, null], null }), ("Gap", new int?[] { null, 3 }), ("Text", new string?[] { null, "a" }),
            ("Day", new[] { new DateOnly(2030, 1, 2), DateOnly.MinValue }), ("Money", new[] { 1.25m, -3m }),
            ("When", new[] { new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc), DateTime.MinValue }));
        var at = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

        await store.SaveAsync("m", FeedbackKind.Labelled, new("id/../x", at, data, [4, 7]));
        var back = await new FileFeedbackStore(Path.Combine(Folder, "kinds")).FindAsync("m", FeedbackKind.Labelled, "id/../x");

        Assert.Equal(("id/../x", at), (back!.Id, back.At));
        Assert.Equal([4, 7], back.Places);
        foreach (var column in data.Schema.Fields)
        {
            Assert.Equal(column.Type, back.Rows.Schema[column.Name].Type);
            Assert.Equal(Column<object>(data, column.Name), Column<object>(back.Rows, column.Name));
        }
    }
}
