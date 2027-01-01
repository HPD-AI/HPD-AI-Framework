// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using HPD.Agent.Channels;
using HPD.Base;
using HPD.Base.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.Stores.HpdBase.Tests;

/// <summary>
/// The rules of <see cref="IChannelStore"/> over HPD Base. These cases are a deliberate copy of
/// <c>HPD-Agent.Tests/Channels/ChannelStoreContractTests.cs</c>, which runs them over the in-memory and file stores:
/// the two test projects cannot reference each other. Keep the two case lists in step.
/// </summary>
public sealed class HpdBaseChannelStoreTests : IAsyncLifetime
{
    private readonly string _database = Path.Combine(
        Path.GetTempPath(), "hpd-agent-base-channel-store-" + Guid.NewGuid().ToString("N") + ".db");
    private readonly List<ServiceProvider> _providers = [];
    private IChannelStore? _store;

    public async Task InitializeAsync() => _store = await OpenStoreAsync();

    public async Task DisposeAsync()
    {
        foreach (var provider in _providers)
            await provider.DisposeAsync();
        SqliteConnection.ClearAllPools();
        foreach (var candidate in new[] { _database, _database + "-wal", _database + "-shm" })
            if (File.Exists(candidate))
                File.Delete(candidate);
    }

    private static readonly ChannelKey Slack = new("slack", "T123/C123/1712.55");
    private static readonly ChannelKey Call = new("call", "lk:support:user-9");
    private static readonly ChannelKey Renamed = new("slack", "T123/C123/1799.01");


    [Fact]
    public async Task Get_UnknownKey_ReturnsNull()
    {
        var store = _store!;

        Assert.Null(await store.GetAsync(Slack));
        Assert.Null(await store.GetCheckpointAsync(Slack));
    }

    [Fact]
    public async Task Set_ThenGet_ReturnsTheScope()
    {
        var store = _store!;

        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));

        Assert.Equal(new ChannelScope.Session("session-1"), await store.GetAsync(Slack));
    }

    [Fact]
    public async Task Set_SameScopeAgain_DoesNothing()
    {
        var store = _store!;
        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));

        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));

        Assert.Equal(new ChannelScope.Session("session-1"), await store.GetAsync(Slack));
    }

    [Fact]
    public async Task Set_DifferentScopeForTheSameKey_IsRefused()
    {
        var store = _store!;
        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.SetAsync(Slack, new ChannelScope.Session("session-2")));
        Assert.Equal(new ChannelScope.Session("session-1"), await store.GetAsync(Slack));
    }

    [Fact]
    public async Task Set_SessionsWithDifferentIds_AreDifferentScopes()
    {
        var store = _store!;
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
        var store = _store!;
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
        var store = _store!;
        var scope = new ChannelScope.Thread(new ThreadKey("session-1", "support"));
        await store.SetAsync(Slack, scope);

        var refused = await Assert.ThrowsAsync<ChannelScopeInUseException>(async () =>
            await store.SetAsync(Call, new ChannelScope.Thread(new ThreadKey("session-1", "support"))));

        Assert.Equal(Slack, refused.Holder);
        await store.SetAsync(Call, new ChannelScope.Thread(new ThreadKey("session-1", "billing")));
    }

    [Fact]
    public async Task Set_ThreadOfASessionHeldBySessionKey_ThrowsScopeInUse()
    {
        var store = _store!;
        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));
        var thread = new ChannelScope.Thread(new ThreadKey("session-1", "support"));

        var refused = await Assert.ThrowsAsync<ChannelScopeInUseException>(async () =>
            await store.SetAsync(Call, thread));

        Assert.Equal(Call, refused.Key);
        Assert.Equal(thread, refused.Scope);
        Assert.Equal(Slack, refused.Holder);
        Assert.Equal(new ChannelScope.Session("session-1"), refused.HolderScope);
        Assert.Equal("channel_session_in_use", refused.Code);
        Assert.Contains("own thread", refused.Message);
        Assert.Null(await store.GetAsync(Call));
    }

    [Fact]
    public async Task Set_SessionWithThreadKeys_ThrowsScopeInUse_AndThreadsOfItStayAllowed()
    {
        var store = _store!;
        var web = new ChannelKey("web", "tab-1");
        var support = new ChannelScope.Thread(new ThreadKey("session-1", "support"));
        var billing = new ChannelScope.Thread(new ThreadKey("session-1", "billing"));
        await store.SetAsync(Slack, support);
        await store.SetAsync(Call, billing);

        var refused = await Assert.ThrowsAsync<ChannelScopeInUseException>(async () =>
            await store.SetAsync(web, new ChannelScope.Session("session-1")));

        Assert.Equal(new ChannelScope.Session("session-1"), refused.Scope);
        Assert.True(
            (refused.Holder, refused.HolderScope) == (Slack, support) || (refused.Holder, refused.HolderScope) == (Call, billing),
            $"Holder was '{refused.Holder}' with {refused.HolderScope}.");
        Assert.Equal("channel_session_in_use", refused.Code);
        Assert.Null(await store.GetAsync(web));
        Assert.Equal(support, await store.GetAsync(Slack));
        Assert.Equal(billing, await store.GetAsync(Call));
    }

    [Fact]
    public async Task Remove_FreesTheSessionForTheOtherKind()
    {
        var store = _store!;
        var web = new ChannelKey("web", "tab-1");
        var support = new ChannelScope.Thread(new ThreadKey("session-1", "support"));
        await store.SetAsync(Slack, support);
        await store.SetAsync(Call, new ChannelScope.Thread(new ThreadKey("session-1", "billing")));

        await store.RemoveAsync(Slack);
        await Assert.ThrowsAsync<ChannelScopeInUseException>(async () =>
            await store.SetAsync(web, new ChannelScope.Session("session-1")));
        await store.RemoveAsync(Call);
        await store.SetAsync(web, new ChannelScope.Session("session-1"));

        Assert.Equal(new ChannelScope.Session("session-1"), await store.GetAsync(web));
        await Assert.ThrowsAsync<ChannelScopeInUseException>(async () => await store.SetAsync(Slack, support));
        await store.RemoveAsync(web);
        await store.SetAsync(Slack, support);
        Assert.Equal(support, await store.GetAsync(Slack));
    }

    [Fact]
    public async Task SessionAndThreadKeys_InDifferentSessions_DoNotMeet()
    {
        var store = _store!;
        var web = new ChannelKey("web", "tab-1");

        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));
        await store.SetAsync(Call, new ChannelScope.Thread(new ThreadKey("session-2", "support")));
        await store.SetAsync(web, new ChannelScope.Session("session-3"));

        Assert.Equal(new ChannelScope.Session("session-1"), await store.GetAsync(Slack));
        Assert.Equal(new ChannelScope.Thread(new ThreadKey("session-2", "support")), await store.GetAsync(Call));
        Assert.Equal(new ChannelScope.Session("session-3"), await store.GetAsync(web));
    }

    [Fact]
    public async Task SessionAndThreadScopes_RoundTrip()
    {
        var store = _store!;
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
        var store = _store!;
        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));

        await store.AddAliasAsync(Renamed, Slack);
        await store.SetCheckpointAsync(Renamed, new ChannelCheckpoint(Cursor(3), "via-alias"));

        Assert.Equal(new ChannelScope.Session("session-1"), await store.GetAsync(Renamed));
        Assert.Equal(new ChannelCheckpoint(Cursor(3), "via-alias"), await store.GetCheckpointAsync(Slack));
        Assert.Equal(new ChannelCheckpoint(Cursor(3), "via-alias"), await store.GetCheckpointAsync(Renamed));
    }

    [Fact]
    public async Task GetKey_FindsTheKeyOfAKeyOrAnAlias_AndNullForNeither()
    {
        var store = _store!;
        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));
        await store.AddAliasAsync(Renamed, Slack);

        Assert.Equal(Slack, await store.GetKeyAsync(Slack));
        Assert.Equal(Slack, await store.GetKeyAsync(Renamed));
        Assert.Null(await store.GetKeyAsync(Call));
        await store.RemoveAsync(Slack);
        Assert.Null(await store.GetKeyAsync(Renamed));
    }

    [Fact]
    public async Task Alias_OfAnAlias_FindsTheKey()
    {
        var store = _store!;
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
        var store = _store!;
        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));
        await store.AddAliasAsync(Renamed, Slack);

        await store.AddAliasAsync(Renamed, Slack);

        Assert.Equal(new ChannelScope.Session("session-1"), await store.GetAsync(Renamed));
    }

    [Fact]
    public async Task Alias_OfAnotherKey_IsRefused()
    {
        var store = _store!;
        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));
        await store.SetAsync(Call, new ChannelScope.Session("session-2"));
        await store.AddAliasAsync(Renamed, Slack);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.AddAliasAsync(Renamed, Call));
        Assert.Equal(new ChannelScope.Session("session-1"), await store.GetAsync(Renamed));
    }

    [Fact]
    public async Task Alias_OfAnUnknownKey_IsRefused()
    {
        var store = _store!;

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.AddAliasAsync(Renamed, Slack));
        Assert.Null(await store.GetAsync(Renamed));
    }

    [Fact]
    public async Task Key_CannotBecomeAnAlias()
    {
        var store = _store!;
        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));
        await store.SetAsync(Call, new ChannelScope.Session("session-2"));

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.AddAliasAsync(Call, Slack));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.AddAliasAsync(Slack, Slack));
        Assert.Equal(new ChannelScope.Session("session-2"), await store.GetAsync(Call));
    }

    [Fact]
    public async Task Alias_CannotBeSetAsAKey()
    {
        var store = _store!;
        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));
        await store.AddAliasAsync(Renamed, Slack);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.SetAsync(Renamed, new ChannelScope.Session("session-2")));
        Assert.IsNotType<ChannelScopeInUseException>(refused);
    }

    [Fact]
    public async Task Remove_Key_RemovesAliasesAndCheckpointAndFreesItsScope()
    {
        var store = _store!;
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
        var store = _store!;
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
        var store = _store!;

        await store.RemoveAsync(Slack);

        Assert.Null(await store.GetAsync(Slack));
    }

    [Fact]
    public async Task Checkpoint_OnAnUnknownKey_IsRefused()
    {
        var store = _store!;

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.SetCheckpointAsync(Slack, new ChannelCheckpoint(Cursor(1))));
        Assert.Null(await store.GetCheckpointAsync(Slack));
    }

    [Fact]
    public async Task Checkpoint_RoundTripsEveryThreadPositionAndAdapterState()
    {
        var store = _store!;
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
        var store = _store!;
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
    public async Task ListCheckpoints_ReturnsMoreKeysThanOnePage()
    {
        var store = _store!;
        var keys = Enumerable.Range(0, 45).Select(index => new ChannelKey("web", $"visitor-{index}")).ToArray();
        foreach (var key in keys)
        {
            await store.SetAsync(key, new ChannelScope.Session("session-" + key.Value));
            await store.SetCheckpointAsync(key, new ChannelCheckpoint(Cursor(1)));
        }

        Assert.Equal(keys.ToHashSet(), (await ListAsync(store)).Keys.ToHashSet());
    }

    [Fact]
    public async Task Remove_Key_RemovesMoreAliasesThanOnePage()
    {
        var store = _store!;
        await store.SetAsync(Slack, new ChannelScope.Session("session-1"));
        var aliases = Enumerable.Range(0, 45).Select(index => new ChannelKey("slack", $"alias-{index}")).ToArray();
        foreach (var alias in aliases)
            await store.AddAliasAsync(alias, Slack);

        await store.RemoveAsync(Slack);

        // An alias left behind would find the key again as soon as somebody sets it.
        await store.SetAsync(Slack, new ChannelScope.Session("session-2"));
        foreach (var alias in aliases)
            Assert.Null(await store.GetAsync(alias));
    }

    [Fact]
    public async Task Keys_WithAnyCharacters_AreKeptApart()
    {
        var store = _store!;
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
        var store = _store!;
        var scope = new ChannelScope.Session("contended");
        var keys = Enumerable.Range(0, 24).Select(index => new ChannelKey("race", $"key-{index}")).ToArray();

        var winner = await RaceAsync(keys.Select(key => (store, key, (ChannelScope)scope)).ToArray());

        Assert.Equal(scope, await store.GetAsync(winner));
    }

    [Fact]
    public async Task Set_SessionAndAThreadOfItRacing_ExactlyOneWins()
    {
        var store = _store!;
        var contenders = MixedContenders([store]);

        var winner = await RaceAsync(contenders);

        Assert.Equal(contenders.Single(contender => contender.Key == winner).Scope, await store.GetAsync(winner));
    }

    /// <summary>Sets every contender's scope at once; asserts one wins and returns it.</summary>
    private static async Task<ChannelKey> RaceAsync((IChannelStore Store, ChannelKey Key, ChannelScope Scope)[] contenders)
    {
        using var start = new ManualResetEventSlim();
        var attempts = contenders.Select(contender => Task.Run(async () =>
        {
            start.Wait();
            try
            {
                await contender.Store.SetAsync(contender.Key, contender.Scope);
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
        foreach (var (store, key, _) in contenders.Where(contender => contender.Key != winner))
            Assert.Null(await store.GetAsync(key));
        return winner;
    }

    /// <summary>24 keys over the stores in turn, half for a session and half for one thread of it.</summary>
    private static (IChannelStore Store, ChannelKey Key, ChannelScope Scope)[] MixedContenders(IChannelStore[] stores) =>
        Enumerable.Range(0, 24)
            .Select(index => (
                stores[index % stores.Length],
                new ChannelKey("race", $"key-{index}"),
                index % 2 == 0
                    ? (ChannelScope)new ChannelScope.Session("contended")
                    : new ChannelScope.Thread(new ThreadKey("contended", "main"))))
            .ToArray();

    private static ThreadSetCursor Cursor(long sequence) =>
        ThreadSetCursor.Start.With(new ThreadKey("session-1", "main"), new ThreadJournalCursor(sequence));

    private static async Task<Dictionary<ChannelKey, ChannelCheckpoint>> ListAsync(IChannelStore store)
    {
        var listed = new Dictionary<ChannelKey, ChannelCheckpoint>();
        await foreach (var (key, checkpoint) in store.ListCheckpointsAsync())
            Assert.True(listed.TryAdd(key, checkpoint), $"'{key}' was listed twice.");
        return listed;
    }

    [Fact]
    public async Task NewStoreOverTheSameDatabase_SeesEverything()
    {
        var thread = new ThreadKey("session-2", "support");
        await _store!.SetAsync(Slack, new ChannelScope.Session("session-1"));
        await _store.SetAsync(Call, new ChannelScope.Thread(thread));
        await _store.AddAliasAsync(Renamed, Slack);
        await _store.SetCheckpointAsync(Slack, new ChannelCheckpoint(Cursor(7), "state"));

        var restarted = await OpenStoreAsync();

        Assert.Equal(new ChannelScope.Session("session-1"), await restarted.GetAsync(Renamed));
        Assert.Equal(new ChannelScope.Thread(thread), await restarted.GetAsync(Call));
        Assert.Equal(new ChannelCheckpoint(Cursor(7), "state"), await restarted.GetCheckpointAsync(Renamed));
        Assert.Equal([Slack], (await ListAsync(restarted)).Keys);
        var refused = await Assert.ThrowsAsync<ChannelScopeInUseException>(async () =>
            await restarted.SetAsync(new ChannelKey("web", "other"), new ChannelScope.Session("session-1")));
        Assert.Equal(Slack, refused.Holder);

        await restarted.RemoveAsync(Slack);
        Assert.Null(await _store.GetAsync(Renamed));
        await _store.SetAsync(new ChannelKey("web", "other"), new ChannelScope.Session("session-1"));
    }

    [Fact]
    public async Task TwoStoresOverTheSameDatabase_RacingForOneScope_ExactlyOneWins()
    {
        IChannelStore[] stores = [_store!, await OpenStoreAsync()];
        var scope = new ChannelScope.Thread(new ThreadKey("contended", "main"));
        var contenders = Enumerable.Range(0, 24)
            .Select(index => (stores[index % 2], new ChannelKey("race", $"key-{index}"), (ChannelScope)scope))
            .ToArray();

        var winner = await RaceAsync(contenders);

        Assert.Equal(scope, await stores[0].GetAsync(winner));
        Assert.Equal(scope, await stores[1].GetAsync(winner));
    }

    [Fact]
    public async Task TwoStoresOverTheSameDatabase_RacingASessionAndAThreadOfIt_ExactlyOneWins()
    {
        IChannelStore[] stores = [_store!, await OpenStoreAsync()];
        var contenders = MixedContenders(stores);

        var winner = await RaceAsync(contenders);

        var scope = contenders.Single(contender => contender.Key == winner).Scope;
        Assert.Equal(scope, await stores[0].GetAsync(winner));
        Assert.Equal(scope, await stores[1].GetAsync(winner));
    }

    [Fact]
    public async Task TwoStoresOverTheSameDatabase_RacingASessionAndManyThreadsOfIt_NeverMixThem()
    {
        IChannelStore[] stores = [_store!, await OpenStoreAsync()];
        var session = new ChannelKey("race", "session");
        var threads = Enumerable.Range(0, 12).Select(index => new ChannelKey("race", $"thread-{index}")).ToArray();
        using var start = new ManualResetEventSlim();
        var attempts = threads
            .Select((key, index) => (Store: stores[index % 2], Key: key, Scope: (ChannelScope)new ChannelScope.Thread(new ThreadKey("contended", $"t{index}"))))
            .Prepend((Store: stores[1], Key: session, Scope: new ChannelScope.Session("contended")))
            .Select(contender => Task.Run(async () =>
            {
                start.Wait();
                try
                {
                    await contender.Store.SetAsync(contender.Key, contender.Scope);
                    return true;
                }
                catch (ChannelScopeInUseException)
                {
                    return false;
                }
            }))
            .ToArray();
        start.Set();
        var won = await Task.WhenAll(attempts);

        // Either the session key alone, or every thread key.
        Assert.True(won[0] ? won.Skip(1).All(set => !set) : won.Skip(1).All(set => set), string.Join(",", won));
    }

    [Fact]
    public async Task Registration_ResolvesTheHpdBaseStore()
    {
        var provider = _providers[0];

        Assert.IsType<HpdBaseChannelStore>(provider.GetRequiredService<IChannelStore>());
    }

    private async Task<IChannelStore> OpenStoreAsync()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddHPDBase(builder => builder
            .AddHpdAgentStores()
            .ConfigureSchema(options =>
                options.PlanProtectionKey = Enumerable.Repeat((byte)0x73, 32).ToArray())
            .AddPolicyAuthority(
                new BasePolicyAuthorityDefinition
                {
                    Id = "hpd.agent.channel.stores.tests.policy",
                    Version = 1,
                    OwningModuleId = "hpd.agent.stores",
                    EvaluatorContractId = "hpd.agent.channel.stores.tests.policy-evaluator",
                    EvaluatorContractVersion = 1,
                    CompositionOrder = 0,
                },
                new AllowPolicyEvaluator())
            // The build machine's disk can stall for longer than the default five seconds: a commit then takes that long to
            // finish, and the other writers wait that long for their turn.
            .ConfigureRuntime(options =>
            {
                // Small, so that a test needs few records for more than one page.
                options.Limits.MaxPageSize = 20;
                options.Mutations.CommitCompletionTimeout = TimeSpan.FromSeconds(60);
                options.Mutations.StoreAcquisitionTimeout = TimeSpan.FromSeconds(30);
            })
            .UseStore(SqliteStore.Configure(options =>
            {
                options.StoreId = "sqlite";
                options.DataSource = _database;
                options.BusyTimeout = TimeSpan.FromSeconds(30);
            })));
        services.AddHpdBaseChannelStore();

        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        var schemas = provider.GetRequiredService<IBaseSchemaManager>();
        var planned = await schemas.PlanAsync(new BaseSchemaPlanRequest { StoreId = "sqlite" });
        Assert.True(planned.IsSuccess(), planned.Error?.Code + ":" + planned.Error?.Message);
        var applied = await schemas.ApplyAsync(
            new BaseSchemaApplyRequest { ProtectedArtifact = planned.Value!.ProtectedArtifact });
        Assert.True(applied.IsSuccess(), applied.Error?.Code + ":" + applied.Error?.Message);
        var initialized = await provider.GetRequiredService<IHPDBaseApplication>().InitializeAsync();
        Assert.True(initialized.IsSuccess(), initialized.Error?.Code + ":" + initialized.Error?.Message);
        return provider.GetRequiredService<IChannelStore>();
    }

    private sealed class AllowPolicyEvaluator : IPolicyEvaluator
    {
        public ValueTask<PolicyDecision> EvaluateAsync(
            PolicyEvaluationRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new PolicyDecision
            {
                Effect = PolicyEffect.Allow,
                Outcome = PolicyOutcome.Allowed,
            });
        }
    }
}
