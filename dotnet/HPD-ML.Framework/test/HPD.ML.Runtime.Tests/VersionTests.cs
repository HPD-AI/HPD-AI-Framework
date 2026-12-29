namespace HPD.ML.Runtime.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.TimeSeries;

[Collection("gate")]
public class VersionTests : ModelFiles
{
    private static ModelLoadOptions Sharing(double share) => new() { Share = share };
    private static readonly ModelLoadOptions Shadowing = new() { Shadow = true };

    private static async Task<float> Price(ModelRuntime models, string? key = null)
        => Scores(await models["price"].PredictAsync(Sizes(1), key))[0];

    private static async Task<ShadowComparison> Compared(ModelRuntime models, long calls)
    {
        for (int i = 0; ; i++)
        {
            var counts = models["price"].Info.Versions.Single(v => v.Role == ModelRole.Shadow).Comparison!;
            if (counts.Calls + counts.Failed + counts.Dropped >= calls)
                return counts;
            Assert.True(i < 1000, "The shadow did not answer.");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task AShare_TakesItsShare_AndAKeyStaysWithItsVersion()
    {
        await using var models = new ModelRuntime();
        await models.LoadAsync("price", Priced(2, "old"));
        await models.LoadAsync("price", Priced(3, "new"), Sharing(0.25));

        var byChance = new List<float>();
        for (int i = 0; i < 400; i++)
            byChance.Add(await Price(models));
        var byKey = new List<float>();
        for (int i = 0; i < 400; i++)
            byKey.Add(await Price(models, $"customer-{i}"));

        Assert.InRange(byChance.Count(p => p == 3), 50, 160);
        Assert.InRange(byKey.Count(p => p == 3), 50, 160);
        for (int i = 0; i < 400; i += 7)
            Assert.Equal(byKey[i], await Price(models, $"customer-{i}"));
        Assert.Equal([ModelRole.Serving, ModelRole.Share], models["price"].Info.Versions.Select(v => v.Role));
    }

    [Fact]
    public async Task AShadow_AnswersNoCaller_AndIsCompared()
    {
        await using var models = new ModelRuntime();
        await models.LoadAsync("price", Priced(2, "old"));
        await models.LoadAsync("price", Priced(3, "new"), Shadowing);

        for (int i = 0; i < 5; i++)
            Assert.Equal(2, await Price(models));
        var counts = await Compared(models, 5);

        Assert.Equal(5, counts.Calls + counts.Dropped);
        var score = Assert.Single(counts.Columns, c => c.Column == "Score");
        Assert.Equal(counts.Rows, score.Different);
        Assert.Equal(1, score.MeanDifference!.Value, 4);
    }

    [Fact]
    public async Task AShadowThatIsTheSame_DiffersNowhere_AndOneThatFails_IsOnlyCounted()
    {
        await using var models = new ModelRuntime(new() { Serializer = Gate.Serializer() });
        await models.LoadAsync("price", Priced(2, "old", Gate.Serializer()));
        await models.LoadAsync("price", Priced(2, "same", Gate.Serializer(), new Gate()), Shadowing);

        await Price(models);
        var counts = await Compared(models, 1);
        Assert.Equal(0, Assert.Single(counts.Columns, c => c.Column == "Score").Different);

        Gate.Open.Reset();
        try
        {
            // Held up in the shadow, so that the calls go on being answered, and those it has no slot for are dropped.
            for (int i = 0; i < Environment.ProcessorCount + 3; i++)
                Assert.Equal(2, await Price(models));
        }
        finally
        {
            Gate.Open.Set();
        }

        var after = await Compared(models, Environment.ProcessorCount + 4);
        Assert.True(after.Dropped >= 3, $"{after.Dropped} were dropped.");
    }

    [Fact]
    public async Task APromotedVersion_Serves_AndTheOneBeforeCanComeBack()
    {
        await using var models = new ModelRuntime();
        var old = await models.LoadAsync("price", Priced(2, "old"));
        var both = await models.LoadAsync("price", Priced(3, "new"), Shadowing);
        string next = both.Versions[1].Version;

        var promoted = await models.PromoteAsync("price", next);

        Assert.Equal(next, promoted.Version);
        Assert.Equal(3, await Price(models));
        Assert.Equal([ModelRole.Serving, ModelRole.Former], promoted.Versions.Select(v => v.Role));
        await models.PromoteAsync("price", old.Version);
        Assert.Equal(2, await Price(models));
        Assert.True(models.Remove("price", next));
        Assert.False(models.Remove("price", next));
        Assert.Throws<InvalidOperationException>(() => models.Remove("price", old.Version));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => models.PromoteAsync("price", next));
    }

    [Fact]
    public async Task ASession_StaysOnItsVersion_ThroughAPromotion()
    {
        string Sales(float level, string name)
        {
            var data = InMemoryDataHandle.FromColumns(("Sales", Enumerable.Range(0, 80).Select(i => level + i % 5).ToArray()));
            return Saved(ILearner.SsaForecasting("Sales", new() { WindowSize = 10, Horizon = 3 }).Fit(data), name);
        }

        static IDataHandle Days(int from, int count)
            => InMemoryDataHandle.FromColumns(("Sales", Enumerable.Range(from, count).Select(i => 10f + i % 5).ToArray()));

        await using var models = new ModelRuntime();
        var old = await models.LoadAsync("sales", Sales(10, "old"));
        var session = await models["sales"].OpenAsync("forecast", "store");
        await session.PushAsync(Days(0, 30));
        var both = await models.LoadAsync("sales", Sales(50, "new"), Shadowing);
        await models.PromoteAsync("sales", both.Versions[1].Version);

        var next = await session.PushAsync(Days(30, 1));

        Assert.Equal(old.Version, next.Version);
        var later = await models["sales"].OpenAsync("forecast", "another");
        Assert.Equal(both.Versions[1].Version, (await later.PushAsync(Days(0, 30))).Version);
        models.Remove("sales", old.Version);
        await Assert.ThrowsAsync<SessionVersionException>(() => session.PushAsync(Days(31, 1)));
    }

    [Fact]
    public async Task WhatDoesNotFitTheName_IsRefused_AndNothingChanges()
    {
        await using var models = new ModelRuntime();
        string old = Priced(2, "old"), next = Priced(3, "new");
        await Assert.ThrowsAsync<InvalidOperationException>(() => models.LoadAsync("price", old, Sharing(0.5)));
        await models.LoadAsync("price", old);

        await Assert.ThrowsAsync<ArgumentException>(() => models.LoadAsync("price", old, Shadowing));
        await Assert.ThrowsAsync<ArgumentException>(() => models.LoadAsync("price", next, Sharing(1.5)));
        await Assert.ThrowsAsync<ArgumentException>(
            () => models.LoadAsync("price", next, new() { Share = 0.5, Shadow = true }));
        await models.LoadAsync("price", next, Sharing(0.6));
        await Assert.ThrowsAsync<ArgumentException>(() => models.LoadAsync("price", Priced(4, "third"), Sharing(0.5)));
        // The same version again changes what it is there for.
        await models.LoadAsync("price", next, Sharing(1));
        Assert.Equal(3, await Price(models));

        var sales = InMemoryDataHandle.FromColumns(("Sales", Enumerable.Range(0, 40).Select(i => (float)i).ToArray()));
        string other = Saved(ILearner.SsaForecasting("Sales", new()).Fit(sales), "sales");
        await Assert.ThrowsAsync<ModelContractException>(() => models.LoadAsync("price", other));
        Assert.Equal(2, models["price"].Info.Versions.Count);
        var replaced = await models.LoadAsync("price", other, new() { AllowContractChange = true });
        Assert.Single(replaced.Versions);
    }
}
