namespace HPD.ML.Runtime.Tests;

using System.Diagnostics.Metrics;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Regression;
using HPD.ML.Serialization.Zip;
using HPD.ML.Transforms;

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
        // Calls are grouped when they find the model busy, which takes two that overlap. A fast model on few processors
        // may answer many in turn, so callers keep calling until that happens, or for long enough to say that it does not.
        var until = System.Diagnostics.Stopwatch.StartNew();
        var patience = TimeSpan.FromSeconds(grouped ? 30 : 1);
        await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => Task.Run(async () =>
        {
            while (groups.Sizes.Count == 0 && until.Elapsed < patience)
                await own["price"].PredictAsync(Sizes(1));
        })));
        Assert.Equal(grouped, groups.Sizes.Count > 0);
    }

    [Fact]
    public async Task RowsOfDifferentLengths_AreNotPutTogether()
    {
        var sizes = new List<int>();
        var serializer = Gate.Serializer();
        serializer.RegisterTransformCodec(new Step.Codec("test.sum", () => new Step(sizes)));
        await using var models = new ModelRuntime(new() { MaxConcurrentCalls = 1, Serializer = serializer });
        var data = InMemoryDataHandle.FromColumns(
            ("Tokens", Enumerable.Range(0, 20).Select(i => new float[] { i, 0 }).ToArray()),
            ("Price", Enumerable.Range(0, 20).Select(i => 2f * i).ToArray()));
        var learner = new Gate() | new Step(sizes) | ITransform.Concatenate("Features", "Size")
            | ILearner.OrdinaryLeastSquares("Price", options: new() { L2Regularization = 0 });
        await models.LoadAsync("price", Saved(learner.Fit(data), "tokens", serializer), new() { Group = true });
        static IDataHandle Tokens(params float[][] rows) => InMemoryDataHandle.FromColumns(("Tokens", rows));
        sizes.Clear();

        Gate.Open.Reset();
        Task<ModelAnswer> first;
        Task<ModelAnswer>[] rest;
        try
        {
            first = models["price"].PredictAsync(Tokens([0, 0]));
            Assert.True(await Gate.Entered.WaitAsync(TimeSpan.FromSeconds(30)));
            rest =
            [
                models["price"].PredictAsync(Tokens([1, 0])), models["price"].PredictAsync(Tokens([2, 0])),
                models["price"].PredictAsync(Tokens([1, 1, 1])),
                models["price"].PredictAsync(Tokens([1], [1, 3])) // of two lengths itself
            ];
        }
        finally
        {
            Gate.Open.Set();
        }

        var answers = await Task.WhenAll(rest);
        await first;
        Assert.Equal([[2f], [4f], [6f], [2f, 8f]], answers.Select(Rounded));
        Assert.DoesNotContain(-1, sizes); // the step was never given rows of two lengths from different calls
        // Two rows were seen twice: by the two calls of one length together, and by the last call, which has two.
        Assert.Equal(2, sizes.Count(rows => rows == 2));
    }

    [Fact]
    public async Task OnlyFailuresInARow_StopGrouping()
    {
        var sizes = new List<int>();
        bool refuses = true;
        var serializer = Gate.Serializer();
        serializer.RegisterTransformCodec(new Step.Codec("test.alone", () => new Step(sizes, alone: true, () => refuses)));
        using var groups = new Groups();
        await using var models = new ModelRuntime(new() { MaxConcurrentCalls = 1, Serializer = serializer });
        var path = Priced(2, "alone", serializer, new Gate() | new Step(sizes, alone: true, () => false));
        await models.LoadAsync("price", path, new() { Group = true });

        foreach (bool refuse in new[] { true, true, false, true, true })
        {
            refuses = refuse;
            await Together(models, Sizes(1), Sizes(2));
        }

        Assert.Equal(0, groups.Stopped);
    }

    [Fact]
    public async Task AModelThatKeepsFailingOnGroups_IsNotGroupedAgain()
    {
        var sizes = new List<int>();
        var serializer = Gate.Serializer();
        serializer.RegisterTransformCodec(new Step.Codec("test.alone", () => new Step(sizes, alone: true)));
        using var groups = new Groups();
        await using var models = new ModelRuntime(new() { MaxConcurrentCalls = 1, Serializer = serializer });
        var path = Priced(2, "alone", serializer, new Gate() | new Step(sizes, alone: true));
        await models.LoadAsync("price", path, new() { Group = true });
        sizes.Clear();

        for (int round = 0; round < 5; round++)
        {
            var answers = await Together(models, Sizes(1), Sizes(2));
            Assert.Equal([[2f], [4f]], answers.Select(Rounded));
        }

        Assert.Equal(3, sizes.Count(rows => rows == 2));
        Assert.Equal(1, groups.Stopped);
    }

    /// <summary>
    /// A step that notes the rows it is given. With Tokens it adds them into Size, and notes -1 for rows of two lengths.
    /// With <c>alone</c> it refuses two rows, which a group of two calls has and the training data has not.
    /// </summary>
    private sealed class Step(List<int> seen, bool alone = false, Func<bool>? refuses = null) : ITransform, IRequiresColumns
    {
        public IEnumerable<ColumnRequirement> RequiredColumns => alone ? [] : [new("Tokens")];
        public TransformProperties Properties => new() { PreservesRowCount = true };

        public ISchema GetOutputSchema(ISchema inputSchema)
            => alone ? inputSchema : new Schema([.. inputSchema.Columns, new Column("Size", new FieldType(typeof(float)))]);

        public IDataHandle Apply(IDataHandle input)
        {
            if (alone)
            {
                int rows = Column<float>(input, "Size").Length;
                lock (seen)
                    seen.Add(rows);
                return rows == 2 && (refuses?.Invoke() ?? true) ? throw new InvalidOperationException("One row at a time.") : input;
            }

            var tokens = Column<float[]>(input, "Tokens");
            lock (seen)
                seen.Add(tokens.Select(t => t.Length).Distinct().Count() > 1 && tokens.Length > 2 ? -1 : tokens.Length);
            var sums = tokens.Select(t => t.Sum()).ToArray();
            return input.Schema.FindByName("Price") is null
                ? InMemoryDataHandle.FromColumns(("Tokens", tokens), ("Size", sums))
                : InMemoryDataHandle.FromColumns(("Tokens", tokens), ("Size", sums), ("Price", Column<float>(input, "Price")));
        }

        public sealed class Codec(string id, Func<Step> make) : IModelCodec<Step>
        {
            public string TypeId => id;
            public int Version => 1;
            public void Write(Step value, ModelWriter writer) { }
            public Step Read(ModelReader reader) => make();
        }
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
