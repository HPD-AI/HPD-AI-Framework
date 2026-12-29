namespace HPD.ML.Runtime.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.TimeSeries;

public class SessionTests : ModelFiles
{
    private string Sales(float level = 10, string name = "sales")
    {
        var data = History(level, 0, 80);
        return Saved(ILearner.SsaForecasting("Sales", new() { WindowSize = 10, Horizon = 3 }).Fit(data), name);
    }

    private static IDataHandle History(float level, int from, int count)
        => InMemoryDataHandle.FromColumns(
            ("Sales", Enumerable.Range(from, count).Select(i => level + i % 5).ToArray()));

    private static float[] Forecast(ModelAnswer answer) => Column<float[]>(answer.Rows, "Forecast").Single();

    [Fact]
    public async Task ASession_CarriesOn_AndSessionsDoNotShare()
    {
        await using var models = new ModelRuntime();
        await models.LoadAsync("sales", Sales());
        var sales = models["sales"];
        var one = await sales.OpenAsync("forecast", "store-1");
        var two = await sales.OpenAsync("forecast", "store-2");

        await one.PushAsync(History(10, 0, 30));
        await two.PushAsync(History(100, 0, 30));
        var next = await one.PushAsync(History(10, 30, 5));

        var whole = await sales.InvokeAsync("forecast", History(10, 0, 35));
        Assert.Equal(Forecast(whole), Forecast(next));
        Assert.Equal(2, models.Sessions);
        // Opening a key that is there takes it up.
        var again = await (await sales.OpenAsync("forecast", "store-1")).PushAsync(History(10, 35, 1));
        Assert.Equal(Forecast(await sales.InvokeAsync("forecast", History(10, 0, 36))), Forecast(again));
    }

    [Fact]
    public async Task PushesMadeAtOnce_AreTakenInTheOrderMade()
    {
        await using var models = new ModelRuntime(new() { MaxConcurrentCalls = 8, MaxWaiting = 1000 });
        await models.LoadAsync("sales", Sales());
        var session = await models["sales"].OpenAsync("forecast", "s");
        await session.PushAsync(History(10, 0, 20));

        var pushes = Enumerable.Range(20, 40).Select(i => session.PushAsync(History(10, i, 1))).ToArray();
        var answers = await Task.WhenAll(pushes);

        for (int i = 0; i < answers.Length; i++)
            Assert.Equal(
                Forecast(await models["sales"].InvokeAsync("forecast", History(10, 0, 21 + i))), Forecast(answers[i]));
    }

    [Fact]
    public async Task WithAStore_ASessionOutlivesTheRuntime()
    {
        var store = new FileStateStore(Path.Combine(Folder, "sessions"));
        string path = Sales();
        await using (var first = new ModelRuntime(new() { StateStore = store }))
        {
            await first.LoadAsync("sales", path);
            await (await first["sales"].OpenAsync("forecast", "s")).PushAsync(History(10, 0, 30));
        }

        await using var second = new ModelRuntime(new() { StateStore = store });
        await second.LoadAsync("sales", path);
        var session = await second["sales"].SessionAsync("forecast", "s");
        var next = await session.PushAsync(History(10, 30, 2));

        Assert.Equal(Forecast(await second["sales"].InvokeAsync("forecast", History(10, 0, 32))), Forecast(next));
        Assert.True(await session.DeleteAsync());
        Assert.False(await session.DeleteAsync());
        await Assert.ThrowsAsync<SessionNotFoundException>(() => second["sales"].SessionAsync("forecast", "s"));
        await Assert.ThrowsAsync<SessionNotFoundException>(() => session.PushAsync(History(10, 32, 1)));
        Assert.Empty(Directory.GetFiles(Path.Combine(Folder, "sessions")));
    }

    [Fact]
    public async Task ASessionOfAReplacedModel_IsRefused_UntilItIsBegunAgain()
    {
        await using var models = new ModelRuntime();
        await models.LoadAsync("sales", Sales());
        var session = await models["sales"].OpenAsync("forecast", "s");
        await session.PushAsync(History(10, 0, 30));

        await models.LoadAsync("sales", Sales(50, "newer"));

        await Assert.ThrowsAsync<SessionVersionException>(() => session.PushAsync(History(10, 30, 1)));
        await session.DeleteAsync();
        await (await models["sales"].OpenAsync("forecast", "s")).PushAsync(History(10, 0, 30));
    }

    [Fact]
    public async Task Sessions_AreLimited_AndCounted_AndDroppedWhenIdle()
    {
        var clock = new ModelRuntimeTests.Clock();
        await using var models = new ModelRuntime(new() { MaxSessions = 1, SessionIdle = TimeSpan.FromMinutes(5), Time = clock });
        var info = await models.LoadAsync("sales", Sales());
        var session = await models["sales"].OpenAsync("forecast", "a");
        await session.PushAsync(History(10, 0, 30));
        Assert.True(models.MemoryUsed > info.Bytes);

        await Assert.ThrowsAsync<ModelBusyException>(() => models["sales"].OpenAsync("forecast", "b"));
        clock.Advance(TimeSpan.FromMinutes(6));

        Assert.Equal(0, models.Sessions);
        Assert.Equal(info.Bytes, models.MemoryUsed);
        await Assert.ThrowsAsync<SessionNotFoundException>(() => session.PushAsync(History(10, 30, 1)));
    }

    [Fact]
    public async Task WithAStore_TheSessionUsedLongestAgoMakesWay_AndComesBack()
    {
        var store = new FileStateStore(Path.Combine(Folder, "sessions"));
        await using var models = new ModelRuntime(new() { MaxSessions = 1, StateStore = store });
        await models.LoadAsync("sales", Sales());
        var a = await models["sales"].OpenAsync("forecast", "a");
        await a.PushAsync(History(10, 0, 30));

        await (await models["sales"].OpenAsync("forecast", "b")).PushAsync(History(100, 0, 30));
        var next = await a.PushAsync(History(10, 30, 1));

        Assert.Equal(1, models.Sessions);
        Assert.Equal(Forecast(await models["sales"].InvokeAsync("forecast", History(10, 0, 31))), Forecast(next));
    }

    [Fact]
    public async Task WhatKeepsNothing_HasNoSession()
    {
        await using var models = new ModelRuntime();
        await models.LoadAsync("price", Priced(2));

        var error = await Assert.ThrowsAsync<ArgumentException>(() => models["price"].OpenAsync());

        Assert.Contains("needs no session", error.Message);
        Assert.Equal(0, models.Sessions);
    }
}
