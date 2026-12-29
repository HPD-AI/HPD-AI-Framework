namespace HPD.ML.Runtime.Tests;

public class ServingTests : ModelFiles
{
    private ModelRuntimeOptions Kept() => new() { ServingStore = new FileServingStore(Path.Combine(Folder, "serving")) };

    private static async Task<float> PriceOfOne(ModelRuntime models)
        => MathF.Round(Scores(await models["price"].PredictAsync(Sizes(1)))[0], 3);

    /// <summary>Loads "a", which charges 2, and promotes "b", which charges 3.</summary>
    private async Task<(string A, string B)> Promoted()
    {
        string a = Priced(2, "a"), b = Priced(3, "b");
        await using var models = new ModelRuntime(Kept());
        await models.LoadAsync("price", a);
        var info = await models.LoadAsync("price", b, new() { Shadow = true });
        await models.PromoteAsync("price", info.Versions.Single(v => v.Path == b).Version);
        return (a, b);
    }

    [Fact]
    public async Task APromotion_HoldsAfterARestart_AndCanBeTakenBack()
    {
        var (a, _) = await Promoted();
        string former;
        await using (var models = new ModelRuntime(Kept()))
        {
            var info = await models.LoadAsync("price", a);
            Assert.Equal(3, await PriceOfOne(models));
            former = info.Versions.Single(v => v.Role == ModelRole.Former).Version;
            await models.PromoteAsync("price", former);
            Assert.Equal(2, await PriceOfOne(models));
        }

        await using var again = new ModelRuntime(Kept());
        await again.LoadAsync("price", a);
        Assert.Equal(2, await PriceOfOne(again));
    }

    [Fact]
    public async Task ADifferentFileAtStart_Wins_AndSoDoesARemoval()
    {
        var (a, b) = await Promoted();
        await using (var models = new ModelRuntime(Kept()))
        {
            await models.LoadAsync("price", Priced(4, "c"));
            Assert.Equal(4, await PriceOfOne(models));
        }

        (a, b) = await Promoted();
        await using (var models = new ModelRuntime(Kept()))
        {
            await models.LoadAsync("price", a);
            models.Remove("price");
        }

        await using var again = new ModelRuntime(Kept());
        await again.LoadAsync("price", a);
        Assert.Equal(2, await PriceOfOne(again));
    }

    [Fact]
    public async Task ALoadWhileRunning_IsKeptToo()
    {
        string a = Priced(2, "a"), c = Priced(4, "c");
        await using (var models = new ModelRuntime(Kept()))
        {
            await models.LoadAsync("price", a);
            await models.LoadAsync("price", c);
        }

        await using var again = new ModelRuntime(Kept());
        await again.LoadAsync("price", a);
        Assert.Equal(4, await PriceOfOne(again));
    }

    [Fact]
    public async Task APromotedFileThatIsGone_IsSaid_AndTheOlderOneDoesNotStandIn()
    {
        var (a, b) = await Promoted();
        File.Delete(b);
        await using var models = new ModelRuntime(Kept());

        var gone = await Assert.ThrowsAsync<InvalidOperationException>(() => models.LoadAsync("price", a));

        Assert.Contains("is gone", gone.Message);
        Assert.Empty(models.Models);
    }
}
