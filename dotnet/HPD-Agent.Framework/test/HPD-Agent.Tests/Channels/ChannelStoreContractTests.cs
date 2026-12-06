using HPD.Agent.Channels;
using Xunit;

namespace HPD.Agent.Tests.Channels;

/// <summary>
/// The rules of <see cref="IChannelStore"/>, run over every implementation in this project. The HPD Base store runs
/// the same cases in <c>HPD-Agent.Stores.HpdBase.Tests/HpdBaseChannelStoreTests.cs</c>, which cannot reference this
/// project; keep the two case lists in step.
/// </summary>
public abstract class ChannelStoreContractTests : IAsyncLifetime
{
    private static readonly ChannelKey Slack = new("slack", "T123/C123/1712.55");
    private static readonly ChannelKey Call = new("call", "lk:support:user-9");
    private static readonly ChannelKey Renamed = new("slack", "T123/C123/1799.01");

    /// <summary>A new, empty store.</summary>
    protected abstract IChannelStore CreateStore();

    public virtual Task InitializeAsync() => Task.CompletedTask;

    public virtual Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Get_UnknownKey_ReturnsNull()
    {
        var store = CreateStore();

        Assert.Null(await store.GetAsync(Slack));
        Assert.Null(await store.GetCheckpointAsync(Slack));
    }

    [Fact]
    public async Task Set_ThenGet_ReturnsTheScope()
    {
        var store = CreateStore();

        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));

        Assert.Equal(new ChannelScope.Session("session-1"), await store.GetAsync(Slack));
    }

    [Fact]
    public async Task Set_SameScopeAgain_DoesNothing()
    {
        var store = CreateStore();
        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));

        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));

        Assert.Equal(new ChannelScope.Session("session-1"), await store.GetAsync(Slack));
    }

    [Fact]
    public async Task Set_DifferentScopeForTheSameKey_IsRefused()
    {
        var store = CreateStore();
        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.SetAsync(Slack, new ChannelScope.Session("session-2")));
        Assert.Equal(new ChannelScope.Session("session-1"), await store.GetAsync(Slack));
    }

    [Fact]
    public async Task Set_SessionsWithDifferentIds_AreDifferentScopes()
    {
        var store = CreateStore();
        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));

        await store.SetAsync(Call, new ChannelScope.Session("session-2"));

        Assert.NotEqual(new ChannelScope.Session("session-1"), new ChannelScope.Session("session-2"));
        Assert.Equal("session-1", Assert.IsType<ChannelScope.Session>(await store.GetAsync(Slack)).SessionId);
        Assert.Equal("session-2", Assert.IsType<ChannelScope.Session>(await store.GetAsync(Call)).SessionId);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.SetAsync(Slack, new ChannelScope.Session("session-2")));
    }

    [Fact]
    public async Task Set_SessionHeldByAnotherKey_ThrowsScopeInUse()
    {
        var store = CreateStore();
        var scope = new ChannelScope.Session("session-1");
        await store.SetAsync(Slack, scope);

        var refused = await Assert.ThrowsAsync<ChannelScopeInUseException>(async () =>
            await store.SetAsync(Call, scope));

        Assert.Equal(Call, refused.Key);
        Assert.Equal(scope, refused.Scope);
        Assert.Equal(Slack, refused.Holder);
        Assert.Equal("channel_session_in_use", refused.Code);
        Assert.Null(await store.GetAsync(Call));
    }

    [Fact]
    public async Task Set_ThreadHeldByAnotherKey_ThrowsScopeInUse()
    {
        var store = CreateStore();
        var scope = new ChannelScope.Thread(new ThreadKey("session-1", "support"));
        await store.SetAsync(Slack, scope);

        var refused = await Assert.ThrowsAsync<ChannelScopeInUseException>(async () =>
            await store.SetAsync(Call, new ChannelScope.Thread(new ThreadKey("session-1", "support"))));

        Assert.Equal(Slack, refused.Holder);
        await store.SetAsync(Call, new ChannelScope.Thread(new ThreadKey("session-1", "billing")));
    }

    [Fact]
    public async Task SessionAndThreadScopes_RoundTrip()
    {
        var store = CreateStore();
        var thread = new ThreadKey("session-2", "agents/support");

        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));
        await store.SetAsync(Call, new ChannelScope.Thread(thread));

        Assert.Equal(new ChannelScope.Session("session-1"), Assert.IsType<ChannelScope.Session>(await store.GetAsync(Slack)));
        var attached = Assert.IsType<ChannelScope.Thread>(await store.GetAsync(Call));
        Assert.Equal(thread, attached.Key);
        Assert.Equal("session-2", attached.SessionId);
    }

    [Fact]
    public async Task Alias_ResolvesForGetAndCheckpoints()
    {
        var store = CreateStore();
        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));

        await store.AddAliasAsync(Renamed, Slack);
        await store.SetCheckpointAsync(Renamed, new ChannelCheckpoint(Cursor(3), "via-alias"));

        Assert.Equal(new ChannelScope.Session("session-1"), await store.GetAsync(Renamed));
        Assert.Equal(new ChannelCheckpoint(Cursor(3), "via-alias"), await store.GetCheckpointAsync(Slack));
        Assert.Equal(new ChannelCheckpoint(Cursor(3), "via-alias"), await store.GetCheckpointAsync(Renamed));
    }

    [Fact]
    public async Task Alias_OfAnAlias_FindsTheKey()
    {
        var store = CreateStore();
        var second = new ChannelKey("slack", "T123/C123/1800.00");
        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));
        await store.AddAliasAsync(Renamed, Slack);

        await store.AddAliasAsync(second, Renamed);
        await store.RemoveAsync(Slack);

        Assert.Null(await store.GetAsync(second));
        Assert.Null(await store.GetAsync(Renamed));
    }

    [Fact]
    public async Task Alias_AddedAgainForTheSameKey_DoesNothing()
    {
        var store = CreateStore();
        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));
        await store.AddAliasAsync(Renamed, Slack);

        await store.AddAliasAsync(Renamed, Slack);

        Assert.Equal(new ChannelScope.Session("session-1"), await store.GetAsync(Renamed));
    }

    [Fact]
    public async Task Alias_OfAnotherKey_IsRefused()
    {
        var store = CreateStore();
        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));
        await store.SetAsync(Call, new ChannelScope.Session("session-2"));
        await store.AddAliasAsync(Renamed, Slack);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.AddAliasAsync(Renamed, Call));
        Assert.Equal(new ChannelScope.Session("session-1"), await store.GetAsync(Renamed));
    }

    [Fact]
    public async Task Alias_OfAnUnknownKey_IsRefused()
    {
        var store = CreateStore();

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.AddAliasAsync(Renamed, Slack));
        Assert.Null(await store.GetAsync(Renamed));
    }

    [Fact]
    public async Task Key_CannotBecomeAnAlias()
    {
        var store = CreateStore();
        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));
        await store.SetAsync(Call, new ChannelScope.Session("session-2"));

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.AddAliasAsync(Call, Slack));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.AddAliasAsync(Slack, Slack));
        Assert.Equal(new ChannelScope.Session("session-2"), await store.GetAsync(Call));
    }

    [Fact]
    public async Task Alias_CannotBeSetAsAKey()
    {
        var store = CreateStore();
        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));
        await store.AddAliasAsync(Renamed, Slack);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.SetAsync(Renamed, new ChannelScope.Session("session-2")));
        Assert.IsNotType<ChannelScopeInUseException>(refused);
    }

    [Fact]
    public async Task Remove_Key_RemovesAliasesAndCheckpointAndFreesItsScope()
    {
        var store = CreateStore();
        var scope = new ChannelScope.Session("session-1");
        await store.SetAsync(Slack, scope);
        await store.AddAliasAsync(Renamed, Slack);
        await store.SetCheckpointAsync(Slack, new ChannelCheckpoint(Cursor(4)));

        await store.RemoveAsync(Slack);

        Assert.Null(await store.GetAsync(Slack));
        Assert.Null(await store.GetAsync(Renamed));
        Assert.Null(await store.GetCheckpointAsync(Slack));
        Assert.Empty(await ListAsync(store));
        await store.SetAsync(Call, scope);
        Assert.Equal(scope, await store.GetAsync(Call));
        // The removed alias is free to become a key, and the removed key starts with no checkpoint.
        await store.SetAsync(Renamed, new ChannelScope.Session("session-3"));
        await store.SetAsync(Slack, new ChannelScope.Session("session-4"));
        Assert.Null(await store.GetCheckpointAsync(Slack));
    }

    [Fact]
    public async Task Remove_Alias_RemovesOnlyTheAlias()
    {
        var store = CreateStore();
        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));
        await store.AddAliasAsync(Renamed, Slack);
        await store.SetCheckpointAsync(Slack, new ChannelCheckpoint(Cursor(2)));

        await store.RemoveAsync(Renamed);

        Assert.Null(await store.GetAsync(Renamed));
        Assert.Equal(new ChannelScope.Session("session-1"), await store.GetAsync(Slack));
        Assert.Equal(new ChannelCheckpoint(Cursor(2)), await store.GetCheckpointAsync(Slack));
    }

    [Fact]
    public async Task Remove_UnknownKey_DoesNothing()
    {
        var store = CreateStore();

        await store.RemoveAsync(Slack);

        Assert.Null(await store.GetAsync(Slack));
    }

    [Fact]
    public async Task Checkpoint_OnAnUnknownKey_IsRefused()
    {
        var store = CreateStore();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.SetCheckpointAsync(Slack, new ChannelCheckpoint(Cursor(1))));
        Assert.Null(await store.GetCheckpointAsync(Slack));
    }

    [Fact]
    public async Task Checkpoint_RoundTripsEveryThreadPositionAndAdapterState()
    {
        var store = CreateStore();
        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));
        var cursor = ThreadSetCursor.Start
            .With(new ThreadKey("session-1", "main"), new ThreadJournalCursor(12))
            .With(new ThreadKey("session-1", "main/sub-agent"), new ThreadJournalCursor(3))
            .With(new ThreadKey("session-1", "review"), new ThreadJournalCursor(40));

        await store.SetCheckpointAsync(Slack, new ChannelCheckpoint(cursor, "{\"ts\":\"1712.55\"}"));
        var stored = await store.GetCheckpointAsync(Slack);

        Assert.NotNull(stored);
        Assert.Equal(cursor, stored.Cursor);
        Assert.Equal(cursor.Positions.Count, stored.Cursor.Positions.Count);
        Assert.Equal(new ThreadJournalCursor(3), stored.Cursor[new ThreadKey("session-1", "main/sub-agent")]);
        Assert.Equal("{\"ts\":\"1712.55\"}", stored.AdapterState);

        await store.SetCheckpointAsync(Slack, new ChannelCheckpoint(ThreadSetCursor.Start));
        Assert.Equal(new ChannelCheckpoint(ThreadSetCursor.Start), await store.GetCheckpointAsync(Slack));
    }

    [Fact]
    public async Task ListCheckpoints_ReturnsEveryKeyWithACheckpoint()
    {
        var store = CreateStore();
        var quiet = new ChannelKey("web", "no-checkpoint");
        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));
        await store.SetAsync(Call, new ChannelScope.Session("session-2"));
        await store.SetAsync(quiet, new ChannelScope.Session("session-3"));
        await store.AddAliasAsync(Renamed, Slack);
        await store.SetCheckpointAsync(Renamed, new ChannelCheckpoint(Cursor(1), "slack"));
        await store.SetCheckpointAsync(Call, new ChannelCheckpoint(Cursor(2)));

        var listed = await ListAsync(store);

        Assert.Equal(2, listed.Count);
        Assert.Equal(new ChannelCheckpoint(Cursor(1), "slack"), listed[Slack]);
        Assert.Equal(new ChannelCheckpoint(Cursor(2)), listed[Call]);
    }

    [Fact]
    public async Task Keys_WithAnyCharacters_AreKeptApart()
    {
        var store = CreateStore();
        ChannelKey[] keys =
        [
            new("slack", "T123/C123/1712.55"),
            new("call", "lk:support:user-9"),
            new("web", "a b  c "),
            new("tg", "日本語/チャット 🙂"),
            new("x", ".."),
            new("x", "../../outside"),
            new("x", "C:\\Windows\\con"),
            new("ab", "c"),
            new("a", "bc"),
            new("kind:with/odd chars", "value"),
            new("long", new string('v', 600)),
        ];

        for (var index = 0; index < keys.Length; index++)
        {
            await store.SetAsync(keys[index], new ChannelScope.Session($"session-{index}"));
            await store.SetCheckpointAsync(keys[index], new ChannelCheckpoint(Cursor(index + 1), keys[index].Value));
        }

        for (var index = 0; index < keys.Length; index++)
        {
            Assert.Equal(new ChannelScope.Session($"session-{index}"), await store.GetAsync(keys[index]));
            Assert.Equal(new ChannelCheckpoint(Cursor(index + 1), keys[index].Value), await store.GetCheckpointAsync(keys[index]));
        }
        var listed = await ListAsync(store);
        Assert.Equal(keys.Length, listed.Count);
        Assert.All(keys, key => Assert.True(listed.ContainsKey(key)));

        var alias = new ChannelKey("tg", "renamed/チャット:1");
        await store.AddAliasAsync(alias, keys[3]);
        Assert.Equal(new ChannelScope.Session("session-3"), await store.GetAsync(alias));
    }

    [Fact]
    public async Task Set_ManyKeysRacingForOneScope_ExactlyOneWins()
    {
        var store = CreateStore();
        var scope = new ChannelScope.Session("contended");
        var keys = Enumerable.Range(0, 24).Select(index => new ChannelKey("race", $"key-{index}")).ToArray();

        var winner = await RaceAsync(keys.Select(key => (store, key)).ToArray(), scope);

        Assert.Equal(scope, await store.GetAsync(winner));
    }

    /// <summary>Sets <paramref name="scope"/> for every key at once; asserts one wins and returns it.</summary>
    protected static async Task<ChannelKey> RaceAsync((IChannelStore Store, ChannelKey Key)[] contenders, ChannelScope scope)
    {
        using var start = new ManualResetEventSlim();
        var attempts = contenders.Select(contender => Task.Run(async () =>
        {
            start.Wait();
            try
            {
                await contender.Store.SetAsync(contender.Key, scope);
                return (contender.Key, Refused: (ChannelScopeInUseException?)null);
            }
            catch (ChannelScopeInUseException refused)
            {
                return (contender.Key, Refused: refused);
            }
        })).ToArray();
        start.Set();
        var results = await Task.WhenAll(attempts);

        var winners = results.Where(result => result.Refused is null).Select(result => result.Key).ToArray();
        var winner = Assert.Single(winners);
        Assert.All(results.Where(result => result.Refused is not null), result => Assert.Equal(winner, result.Refused!.Holder));
        foreach (var (store, key) in contenders.Where(contender => contender.Key != winner))
            Assert.Null(await store.GetAsync(key));
        return winner;
    }

    protected static ThreadSetCursor Cursor(long sequence) =>
        ThreadSetCursor.Start.With(new ThreadKey("session-1", "main"), new ThreadJournalCursor(sequence));

    protected static async Task<Dictionary<ChannelKey, ChannelCheckpoint>> ListAsync(IChannelStore store)
    {
        var listed = new Dictionary<ChannelKey, ChannelCheckpoint>();
        await foreach (var (key, checkpoint) in store.ListCheckpointsAsync())
            Assert.True(listed.TryAdd(key, checkpoint), $"'{key}' was listed twice.");
        return listed;
    }
}

public sealed class InMemoryChannelStoreContractTests : ChannelStoreContractTests
{
    protected override IChannelStore CreateStore() => new InMemoryChannelStore();
}

public sealed class FileChannelStoreContractTests : ChannelStoreContractTests
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "hpd-channel-store-" + Guid.NewGuid().ToString("N"));

    protected override IChannelStore CreateStore() => new FileChannelStore(_directory);

    public override Task DisposeAsync()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task NewStoreOverTheSameDirectory_SeesEverything()
    {
        var first = new FileChannelStore(_directory);
        var slack = new ChannelKey("slack", "T123/C123/1712.55");
        var call = new ChannelKey("call", "lk:support:user-9");
        var renamed = new ChannelKey("slack", "T123/C123/1799.01");
        var thread = new ThreadKey("session-2", "support");
        await first.SetAsync(slack, new ChannelScope.Session("session-1"));
        await first.SetAsync(call, new ChannelScope.Thread(thread));
        await first.AddAliasAsync(renamed, slack);
        await first.SetCheckpointAsync(slack, new ChannelCheckpoint(Cursor(7), "state"));

        var restarted = new FileChannelStore(_directory);

        Assert.Equal(new ChannelScope.Session("session-1"), await restarted.GetAsync(renamed));
        Assert.Equal(new ChannelScope.Thread(thread), await restarted.GetAsync(call));
        Assert.Equal(new ChannelCheckpoint(Cursor(7), "state"), await restarted.GetCheckpointAsync(renamed));
        Assert.Equal([slack], (await ListAsync(restarted)).Keys);
        var refused = await Assert.ThrowsAsync<ChannelScopeInUseException>(async () =>
            await restarted.SetAsync(new ChannelKey("web", "other"), new ChannelScope.Session("session-1")));
        Assert.Equal(slack, refused.Holder);

        await restarted.RemoveAsync(slack);
        Assert.Null(await new FileChannelStore(_directory).GetAsync(renamed));
        await new FileChannelStore(_directory).SetAsync(new ChannelKey("web", "other"), new ChannelScope.Session("session-1"));
    }

    [Fact]
    public async Task TwoStoresOverTheSameDirectory_RacingForOneScope_ExactlyOneWins()
    {
        IChannelStore[] stores = [new FileChannelStore(_directory), new FileChannelStore(_directory)];
        var scope = new ChannelScope.Thread(new ThreadKey("contended", "main"));
        var contenders = Enumerable.Range(0, 24)
            .Select(index => (stores[index % 2], new ChannelKey("race", $"key-{index}")))
            .ToArray();

        var winner = await RaceAsync(contenders, scope);

        Assert.Equal(scope, await stores[0].GetAsync(winner));
        Assert.Equal(scope, await stores[1].GetAsync(winner));
    }

    [Fact]
    public async Task InterruptedWrites_LeaveEveryKeyReadable()
    {
        var store = new FileChannelStore(_directory);
        var slack = new ChannelKey("slack", "T123/C123/1712.55");
        var call = new ChannelKey("call", "lk:support:user-9");
        await store.SetAsync(slack, new ChannelScope.Session("session-1"));
        await store.SetCheckpointAsync(slack, new ChannelCheckpoint(Cursor(5)));
        // A write that never reached its move, and a key whose write never followed its scope's.
        var keyFile = Assert.Single(Directory.GetFiles(Path.Combine(_directory, "keys"), "*.json"));
        await File.WriteAllTextAsync(keyFile + ".0123456789abcdef.tmp", "{\"kind\":\"sla");
        await store.SetAsync(call, new ChannelScope.Session("session-2"));
        File.Delete(Assert.Single(Directory.GetFiles(Path.Combine(_directory, "keys"), "*.json"), path => path != keyFile));

        var restarted = new FileChannelStore(_directory);

        Assert.Equal(new ChannelCheckpoint(Cursor(5)), await restarted.GetCheckpointAsync(slack));
        Assert.Equal([slack], (await ListAsync(restarted)).Keys);
        Assert.Null(await restarted.GetAsync(call));
        var other = new ChannelKey("web", "other");
        await restarted.SetAsync(other, new ChannelScope.Session("session-2"));
        Assert.Equal(new ChannelScope.Session("session-2"), await restarted.GetAsync(other));
    }

    [Fact]
    public async Task CorruptKeyFile_IsReportedWithItsPath()
    {
        var store = new FileChannelStore(_directory);
        var slack = new ChannelKey("slack", "T123/C123/1712.55");
        await store.SetAsync(slack, new ChannelScope.Session("session-1"));
        var keyFile = Assert.Single(Directory.GetFiles(Path.Combine(_directory, "keys"), "*.json"));
        await File.WriteAllTextAsync(keyFile, "{ not json");

        var error = await Assert.ThrowsAsync<InvalidDataException>(async () => await store.GetAsync(slack));

        Assert.Contains(keyFile, error.Message);
    }
}
