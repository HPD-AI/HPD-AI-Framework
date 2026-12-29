namespace HPD.ML.Runtime.Tests;

using System.Diagnostics.Metrics;
using HPD.ML.Core;

[Collection("gate")]
public class ModelRuntimeTests : ModelFiles
{
    [Fact]
    public async Task ALoadedModel_Answers_AndSaysItsVersion()
    {
        string path = Priced(2);
        await using var models = new ModelRuntime();

        var info = await models.LoadAsync("price", path);
        var answer = await models["price"].PredictAsync(Sizes(1, 2, 3));

        Assert.Equal([2, 4, 6], Scores(answer).Select(s => (float)Math.Round(s, 3)));
        Assert.Equal(info.Version, answer.Version);
        Assert.Equal(
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))), info.Version);
        Assert.True(info is { Loaded: true, Bytes: > 0 });
        Assert.Equal(info.Bytes, models.MemoryUsed);
        // Only what the operation gives comes back.
        Assert.Equal(["Score"], answer.Rows.Schema.Columns.Select(c => c.Name));
    }

    [Fact]
    public async Task AWrongCall_IsRefused_WithWhatIsWrong()
    {
        await using var models = new ModelRuntime(new() { MaxRowsPerCall = 2 });
        await models.LoadAsync("price", Priced(2));
        var price = models["price"];

        var unknown = Assert.Throws<KeyNotFoundException>(() => models["rent"]);
        Assert.Contains("There are: price.", unknown.Message);
        var missing = await Assert.ThrowsAsync<ArgumentException>(
            () => price.PredictAsync(InMemoryDataHandle.FromColumns(("Rooms", new[] { 1f }))));
        Assert.Contains("column 'Size' is missing", missing.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => price.InvokeAsync("forecast", Sizes(1)));
        var many = await Assert.ThrowsAsync<ArgumentException>(() => price.PredictAsync(Sizes(1, 2, 3)));
        Assert.Contains("at most 2 rows", many.Message);
        Assert.Equal(2, Scores(await price.PredictAsync(Sizes(1, 2))).Length);
    }

    [Fact]
    public async Task RowsOfAnUnknownCount_StopAtTheLimit()
    {
        await using var models = new ModelRuntime(new() { MaxRowsPerCall = 2 });
        await models.LoadAsync("price", Priced(2));
        string csv = Path.Combine(Folder, "sizes.csv");
        File.WriteAllLines(csv, ["Size", "1", "2", "3", "4"]);
        var rows = CsvSizes(csv);

        var error = await Assert.ThrowsAsync<ArgumentException>(() => models["price"].PredictAsync(rows));

        Assert.Contains("at most 2 rows", error.Message);
    }

    private static HPD.ML.Abstractions.IDataHandle CsvSizes(string path)
        => new Unknown(Sizes([.. File.ReadLines(path).Skip(1).Select(float.Parse)]));

    /// <summary>Rows that do not say how many there are, as a file does not.</summary>
    private sealed class Unknown(HPD.ML.Abstractions.IDataHandle rows) : HPD.ML.Abstractions.IDataHandle
    {
        public HPD.ML.Abstractions.ISchema Schema => rows.Schema;
        public long? RowCount => null;
        public HPD.ML.Abstractions.OrderingPolicy Ordering => rows.Ordering;
        public HPD.ML.Abstractions.MaterializationCapabilities Capabilities => default;
        public HPD.ML.Abstractions.IRowCursor GetCursor(IEnumerable<string> columnsNeeded) => rows.GetCursor(columnsNeeded);
        public HPD.ML.Abstractions.IDataHandle Materialize() => rows.Materialize();
        public IAsyncEnumerable<HPD.ML.Abstractions.IRow> StreamRows(CancellationToken ct = default) => rows.StreamRows(ct);
        public bool TryGetColumnBatch<T>(
            string columnName, int startRow, int rowCount, out System.Numerics.Tensors.ReadOnlyTensorSpan<T> batch)
            where T : unmanaged, System.Numerics.INumber<T>
        {
            batch = default;
            return false;
        }
    }

    [Fact]
    public async Task LoadingANameAgain_ReplacesIt_WhileTheOldOneFinishes()
    {
        var serializer = Gate.Serializer();
        await using var models = new ModelRuntime(new() { Serializer = serializer });
        var old = await models.LoadAsync("price", Priced(2, "old", serializer, new Gate()));
        var price = models["price"];

        Gate.Open.Reset();
        Task<ModelAnswer> running;
        ModelInfo fresh;
        try
        {
            running = price.PredictAsync(Sizes(1));
            Assert.True(await Gate.Entered.WaitAsync(TimeSpan.FromSeconds(30)));
            fresh = await models.LoadAsync("price", Priced(3, "new"));
            // Both are held until the call on the old one ends.
            Assert.Equal(old.Bytes + fresh.Bytes, models.MemoryUsed);
            Assert.Equal(3, Scores(await price.PredictAsync(Sizes(1)))[0], 3);
        }
        finally
        {
            Gate.Open.Set();
        }

        var answer = await running;
        Assert.Equal((2, old.Version), ((float)Math.Round(Scores(answer)[0], 3), answer.Version));
        Assert.Equal(fresh.Bytes, models.MemoryUsed);
    }

    [Fact]
    public async Task ALoadThatFails_LeavesTheOldModel()
    {
        await using var models = new ModelRuntime();
        var old = await models.LoadAsync("price", Priced(2));
        string broken = Path.Combine(Folder, "broken.zip");
        File.WriteAllText(broken, "not a model");

        await Assert.ThrowsAsync<InvalidOperationException>(() => models.LoadAsync("price", broken));

        Assert.Equal(old.Version, (await models["price"].PredictAsync(Sizes(1))).Version);
    }

    [Fact]
    public async Task TooManyCalls_AreRefused_AndAWaitingOneCanBeCancelled()
    {
        var serializer = Gate.Serializer();
        await using var models = new ModelRuntime(new() { Serializer = serializer, MaxConcurrentCalls = 1, MaxWaiting = 1 });
        await models.LoadAsync("price", Priced(2, serializer: serializer, first: new Gate()));
        var price = models["price"];
        using var cancel = new CancellationTokenSource();

        Gate.Open.Reset();
        Task<ModelAnswer> running, waiting;
        try
        {
            running = price.PredictAsync(Sizes(1));
            Assert.True(await Gate.Entered.WaitAsync(TimeSpan.FromSeconds(30)));
            waiting = price.PredictAsync(Sizes(1), ct: cancel.Token);
            await Assert.ThrowsAsync<ModelBusyException>(() => price.PredictAsync(Sizes(1)));
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }
        finally
        {
            Gate.Open.Set();
        }

        await running;
        await price.PredictAsync(Sizes(1)); // the places are free again
    }

    [Fact]
    public async Task WhenAModelDoesNotFit_TheOneUsedLongestAgoIsUnloaded_AndLoadsAgain()
    {
        long one = await SizeOf(Priced(2, "a"));
        await using var models = new ModelRuntime(new() { MemoryLimit = one * 5 / 2 });
        await models.LoadAsync("a", Priced(2, "a"));
        await models.LoadAsync("b", Priced(3, "b"));
        await models["a"].PredictAsync(Sizes(1)); // now b is the older one

        await models.LoadAsync("c", Priced(4, "c"));

        Assert.Equal([("a", true), ("b", false), ("c", true)], models.Models.Select(m => (m.Name, m.Loaded)));
        Assert.Equal(3, Scores(await models["b"].PredictAsync(Sizes(1)))[0], 3);
        Assert.Equal([("a", false), ("b", true), ("c", true)], models.Models.Select(m => (m.Name, m.Loaded)));
        Assert.True(models.MemoryUsed <= one * 5 / 2);
    }

    [Fact]
    public async Task APinnedModel_Stays_AndALoadThatCannotFitSaysWhy()
    {
        long one = await SizeOf(Priced(2, "a"));
        await using var models = new ModelRuntime(new() { MemoryLimit = one * 3 / 2 });
        await models.LoadAsync("a", Priced(2, "a"), new() { Pinned = true });

        var error = await Assert.ThrowsAsync<ModelDoesNotFitException>(() => models.LoadAsync("b", Priced(3, "b")));

        Assert.Contains("does not fit", error.Message);
        Assert.True(Assert.Single(models.Models).Loaded);
        // Replacing it needs no room beside itself.
        await models.LoadAsync("a", Priced(5, "a2"), new() { Pinned = true });
        Assert.Equal(5, Scores(await models["a"].PredictAsync(Sizes(1)))[0], 3);
    }

    [Fact]
    public async Task AnUnloadedModel_WhoseFileChanged_IsNotServedUnasked()
    {
        var clock = new Clock();
        await using var models = new ModelRuntime(new() { IdleUnload = TimeSpan.FromMinutes(1), Time = clock });
        await models.LoadAsync("price", Priced(2));
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.False(models["price"].Info.Loaded);
        Assert.Equal(0, models.MemoryUsed);

        Priced(3);
        var error = await Assert.ThrowsAsync<ModelChangedException>(() => models["price"].PredictAsync(Sizes(1)));

        Assert.Contains("has changed since", error.Message);
    }

    [Fact]
    public async Task AnIdleModel_IsUnloaded_UnlessPinned()
    {
        var clock = new Clock();
        await using var models = new ModelRuntime(new() { IdleUnload = TimeSpan.FromMinutes(1), Time = clock });
        await models.LoadAsync("a", Priced(2, "a"));
        await models.LoadAsync("b", Priced(3, "b"), new() { Pinned = true });

        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.All(models.Models, m => Assert.True(m.Loaded));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal([false, true], models.Models.Select(m => m.Loaded));

        Assert.Equal(2, Scores(await models["a"].PredictAsync(Sizes(1)))[0], 3);
    }

    [Fact]
    public async Task ARemovedModel_IsGone()
    {
        await using var models = new ModelRuntime();
        await models.LoadAsync("price", Priced(2));
        var price = models["price"];

        Assert.True(models.Remove("price"));

        Assert.False(models.Remove("price"));
        Assert.Equal(0, models.MemoryUsed);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => price.PredictAsync(Sizes(1)));
    }

    [Fact]
    public async Task Disposing_WaitsForTheCallsAlreadyMade()
    {
        var serializer = Gate.Serializer();
        var models = new ModelRuntime(new() { Serializer = serializer });
        await models.LoadAsync("price", Priced(2, serializer: serializer, first: new Gate()));
        var price = models["price"];

        Gate.Open.Reset();
        Task<ModelAnswer> running;
        Task disposing;
        try
        {
            running = price.PredictAsync(Sizes(1));
            Assert.True(await Gate.Entered.WaitAsync(TimeSpan.FromSeconds(30)));
            disposing = models.DisposeAsync().AsTask();
            Assert.False(disposing.IsCompleted);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => price.PredictAsync(Sizes(1)));
        }
        finally
        {
            Gate.Open.Set();
        }

        await running;
        await disposing;
    }

    [Fact]
    public async Task CallsAndFailures_AreCounted()
    {
        await using var models = new ModelRuntime();
        var counts = new System.Collections.Concurrent.ConcurrentDictionary<string, long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter == models.Meter)
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>(
            (instrument, value, _, _) => counts.AddOrUpdate(instrument.Name, value, (_, so) => so + value));
        listener.Start();
        await models.LoadAsync("price", Priced(2));

        await models["price"].PredictAsync(Sizes(1, 2, 3));
        await Assert.ThrowsAsync<ArgumentException>(() => models["price"].InvokeAsync("forecast", Sizes(1)));

        Assert.Equal(1, counts["hpd.ml.calls"]);
        Assert.Equal(3, counts["hpd.ml.rows"]);
        Assert.Equal(1, counts["hpd.ml.failures"]);
        Assert.Equal(1, counts["hpd.ml.loads"]);
    }

    private async Task<long> SizeOf(string path)
    {
        await using var models = new ModelRuntime();
        return (await models.LoadAsync("a", path)).Bytes;
    }

    /// <summary>A clock that a test moves; its timers fire when it passes them.</summary>
    internal sealed class Clock : TimeProvider
    {
        private long _now;
        private readonly List<Ticking> _timers = [];

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now;
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(_now);

        public void Advance(TimeSpan by)
        {
            _now += by.Ticks;
            foreach (var timer in _timers.ToList())
                timer.Fire();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Ticking(() => callback(state));
            _timers.Add(timer);
            return timer;
        }

        private sealed class Ticking(Action fire) : ITimer
        {
            private bool _done;
            public void Fire()
            {
                if (!_done)
                    fire();
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() => _done = true;
            public ValueTask DisposeAsync()
            {
                _done = true;
                return ValueTask.CompletedTask;
            }
        }
    }
}
