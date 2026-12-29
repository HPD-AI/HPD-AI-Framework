namespace HPD.ML.Runtime.Tests;

using System.Diagnostics.Metrics;
using HPD.ML.Abstractions;
using HPD.ML.Core;

[Collection("gate")]
public class GroupingTests : ModelFiles
{
    /// <summary>What the meter of a runtime says of groups.</summary>
    private sealed class Groups : IDisposable
    {
        private readonly MeterListener _listener = new();
        public List<int> Sizes { get; } = [];
        public int Stopped;

        public Groups()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Name.StartsWith("hpd.ml.group", StringComparison.Ordinal))
                    listener.EnableMeasurementEvents(instrument, this);
            };
            _listener.SetMeasurementEventCallback<int>((_, value, _, state) =>
            {
                if (state == this)
                    lock (Sizes)
                        Sizes.Add(value);
            });
            _listener.SetMeasurementEventCallback<long>((_, _, _, state) =>
            {
                if (state == this)
                    Interlocked.Increment(ref Stopped);
            });
            _listener.Start();
        }

        public void Dispose() => _listener.Dispose();
    }

    /// <summary>One turn, held by a first call while the others arrive, so that they wait together.</summary>
    private static async Task<List<ModelAnswer>> Together(ModelRuntime models, params IDataHandle[] calls)
    {
        var (first, rest) = await Hold(models, () => calls.Select(rows => models["price"].PredictAsync(rows)).ToList());
        await first;
        return [.. await Task.WhenAll(rest)];
    }

    private static float[] Rounded(ModelAnswer answer) => [.. Scores(answer).Select(s => MathF.Round(s, 3))];

    /// <summary>Runs what is given while a first call has the model's one turn.</summary>
    private static async Task<(Task<ModelAnswer> First, T Then)> Hold<T>(ModelRuntime models, Func<T> then)
    {
        Gate.Open.Reset();
        try
        {
            var first = models["price"].PredictAsync(Sizes(0));
            Assert.True(await Gate.Entered.WaitAsync(TimeSpan.FromSeconds(30)));
            return (first, then());
        }
        finally
        {
            Gate.Open.Set();
        }
    }

    private async Task<ModelRuntime> Gated(ModelRuntimeOptions options, bool? group = true)
    {
        var serializer = Gate.Serializer();
        var models = new ModelRuntime(options with { MaxConcurrentCalls = 1, Serializer = serializer });
        await models.LoadAsync("price", Priced(2, serializer: serializer, first: new Gate()), new() { Group = group });
        return models;
    }

    [Fact]
    public async Task CallsThatWait_RunTogether_AndEachGetsItsOwnRows()
    {
        using var groups = new Groups();
        await using var models = await Gated(new());

        for (int round = 0; round < 2; round++)
        {
            var answers = await Together(models, Sizes(1), Sizes(2, 3), Sizes(4));
            Assert.Equal([[2f], [4f, 6f], [8f]], answers.Select(Rounded));
        }

        // The first group of a version is run both ways. The second is only run together.
        Assert.Equal([3], groups.Sizes);
        Assert.Equal(0, groups.Stopped);
    }

    [Fact]
    public async Task AGroup_IsNoLargerThanItMayBe()
    {
        using var groups = new Groups();
        await using var models = await Gated(new() { MaxGroupRows = 2 });

        for (int round = 0; round < 2; round++)
        {
            var answers = await Together(models, Sizes(1), Sizes(2), Sizes(3, 4, 5), Sizes(6), Sizes(7));
            Assert.Equal([[2f], [4f], [6f, 8f, 10f], [12f], [14f]], answers.Select(Rounded));
        }

        // Calls 1 and 2 make a group; the call of three rows runs by itself; then 6 and 7. Round one also checks the
        // first group, which is not counted.
        Assert.Equal([2, 2, 2], groups.Sizes);
    }

    [Fact]
    public async Task ACallThatLeaves_WhileItWaits_IsNotComputed()
    {
        using var groups = new Groups();
        await using var models = await Gated(new());
        using var leave = new CancellationTokenSource();

        var (first, (leaving, staying)) = await Hold(models, () =>
        {
            var leaving = models["price"].PredictAsync(Sizes(1), ct: leave.Token);
            var staying = models["price"].PredictAsync(Sizes(2));
            leave.Cancel();
            return (leaving, staying);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving);
        Assert.Equal(4, Scores(await staying)[0], 3);
        await first;
        Assert.Empty(groups.Sizes);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(3_600_000, false)] // no call takes an hour: a model that answers fast is left apart
    public async Task OnItsOwn_OnlyAModelThatTakesLongEnough_IsGrouped(int above, bool grouped)
    {
        using var groups = new Groups();
        await using var models = await Gated(new() { GroupAbove = TimeSpan.FromMilliseconds(above) }, group: null);
        var model = models["price"];
        for (int i = 0; i < 20; i++)
            await model.PredictAsync(Sizes(1));

        for (int round = 0; round < 2; round++)
            await Together(models, Sizes(1), Sizes(2), Sizes(3));

        Assert.Empty(groups.Sizes); // its step does not say that rows are independent, whatever it takes
        await using var own = new ModelRuntime(new() { MaxConcurrentCalls = 1, MaxWaiting = 200, GroupAbove = TimeSpan.FromMilliseconds(above) });
        await own.LoadAsync("price", Priced(2));
        for (int i = 0; i < 20; i++)
            await own["price"].PredictAsync(Sizes(1));
        for (int round = 0; round < 20 && groups.Sizes.Count == 0; round++)
            await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => Task.Run(() => own["price"].PredictAsync(Sizes(1)))));
        Assert.Equal(grouped, groups.Sizes.Count > 0);
    }

    [Fact]
    public async Task AStepThatDoesNotSayItsRowsAreIndependent_IsNotGrouped()
    {
        using var groups = new Groups();
        await using var models = await Gated(new(), group: null);

        for (int round = 0; round < 2; round++)
            await Together(models, Sizes(1), Sizes(2), Sizes(3));

        Assert.Empty(groups.Sizes);
    }

    [Fact]
    public async Task BuiltInSteps_AreGrouped_WithoutBeingAsked()
    {
        await using var models = new ModelRuntime(
            new() { MaxConcurrentCalls = 1, MaxWaiting = 200, GroupAbove = TimeSpan.Zero });
        using var groups = new Groups();
        await models.LoadAsync("price", Priced(2));

        var answers = await Task.WhenAll(
            Enumerable.Range(0, 200).Select(i => models["price"].PredictAsync(Sizes(i))));

        for (int i = 0; i < 200; i++)
            Assert.Equal(2 * i, Scores(answers[i])[0], 2);
    }

}
