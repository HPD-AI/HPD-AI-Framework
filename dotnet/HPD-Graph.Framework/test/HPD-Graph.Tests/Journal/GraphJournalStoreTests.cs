using FluentAssertions;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Journal;
using HPD.Base;
using HPD.Graph.Base;
using HPD.Graph.Core.Journal;
using HPD.Graph.Tests.V21;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HPD.Graph.Tests.Journal;

/// <summary>The journal stores keep ordered, append-only journals, and claims that one process holds at a time.</summary>
public sealed class GraphJournalStoreTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hpd-journal-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTime _time = new();
    private ServiceProvider? _base;

    public Task InitializeAsync() => Task.CompletedTask;

    // Disposed asynchronously: blocking on the Base application's disposal can deadlock under xUnit's context.
    public async Task DisposeAsync()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
        if (_base is not null)
            await _base.DisposeAsync();
    }

    private async Task<IGraphJournalStore> StoreAsync(string kind)
    {
        switch (kind)
        {
            case "memory":
                return new InMemoryGraphJournalStore(_time);
            case "json":
                return new JsonGraphJournalStore(_root, inlineValueLimitBytes: 256, time: _time);
            default:
                _base ??= await BaseGraphTestHost.CreateAsync();
                return new BaseGraphJournalStore(_base.GetRequiredService<IBaseSessionFactory>(), _time);
        }
    }

    private static ExecutionStartedEntry Started(string owner = "session-1") => new()
    {
        Sequence = 0,
        GraphId = "g",
        GraphVersion = "1",
        GraphChecksum = "abc",
        OwnerKey = owner,
        Input = new Dictionary<string, GraphJournalValue> { ["input:topic"] = GraphJournalValue.Of("journals") }
    };

    private static NodeStartedEntry Node(long sequence, string path) => new() { Sequence = sequence, NodePath = path };

    [Theory(Timeout = 60_000)]
    [InlineData("memory")]
    [InlineData("json")]
    [InlineData("base")]
    public async Task EntriesAreReadBackInOrder_FromAnySequence(string kind)
    {
        var store = await StoreAsync(kind);
        await store.AppendAsync("run", 0, [Started(), Node(1, "a")]);
        await store.AppendAsync("run", 2, [Node(2, "b")]);

        var all = await store.ReadAsync("run");
        all.Select(entry => entry.Sequence).Should().Equal(0, 1, 2);
        all[0].Should().BeOfType<ExecutionStartedEntry>()
            .Which.Input["input:topic"].ToObject().Should().Be("journals");
        (await store.ReadAsync("run", 2)).Should().ContainSingle().Which.Should().BeOfType<NodeStartedEntry>()
            .Which.NodePath.Should().Be("b");
        (await store.ReadAsync("unknown")).Should().BeEmpty();
    }

    [Theory(Timeout = 60_000)]
    [InlineData("memory")]
    [InlineData("json")]
    [InlineData("base")]
    public async Task AnAppendAtTheWrongSequenceConflicts_AndAppendsNothing(string kind)
    {
        var store = await StoreAsync(kind);
        await store.AppendAsync("run", 0, [Started()]);

        var conflict = await Assert.ThrowsAsync<GraphJournalConflictException>(
            () => store.AppendAsync("run", 0, [Node(0, "a")]));

        conflict.ActualSequence.Should().Be(1);
        (await store.ReadAsync("run")).Should().HaveCount(1);
    }

    [Theory(Timeout = 60_000)]
    [InlineData("memory")]
    [InlineData("json")]
    [InlineData("base")]
    public async Task AJournalStartsOnce_AndNothingFollowsItsEnd(string kind)
    {
        var store = await StoreAsync(kind);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendAsync("run", 0, [Node(0, "a")]));

        await store.AppendAsync("run", 0, [Started(), new ExecutionEndedEntry { Sequence = 1, Status = GraphExecutionStatus.Succeeded }]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendAsync("run", 2, [Node(2, "a")]));
    }

    [Theory(Timeout = 60_000)]
    [InlineData("memory")]
    [InlineData("json")]
    [InlineData("base")]
    public async Task OneOwnerHoldsAClaim_UntilItIsReleasedOrExpires(string kind)
    {
        var store = await StoreAsync(kind);
        var first = await store.ClaimAsync("run", "one", TimeSpan.FromSeconds(30));

        first.Should().NotBeNull();
        (await store.ClaimAsync("run", "two", TimeSpan.FromSeconds(30))).Should().BeNull();
        (await store.ClaimAsync("run", "one", TimeSpan.FromSeconds(30))).Should().NotBeNull("the holder claims again");

        _time.Advance(TimeSpan.FromSeconds(31));
        var taken = await store.ClaimAsync("run", "two", TimeSpan.FromSeconds(30));
        taken.Should().NotBeNull("an expired claim is free");
        (await store.RenewAsync(first!, TimeSpan.FromSeconds(30))).Should().BeNull("the first owner lost it");

        _time.Advance(TimeSpan.FromSeconds(10));
        var renewed = await store.RenewAsync(taken!, TimeSpan.FromSeconds(30));
        renewed!.ExpiresAt.Should().BeAfter(taken!.ExpiresAt);
        await store.ReleaseAsync(renewed);
        (await store.ClaimAsync("run", "three", TimeSpan.FromSeconds(30))).Should().NotBeNull();
    }

    [Theory(Timeout = 60_000)]
    [InlineData("memory")]
    [InlineData("json")]
    [InlineData("base")]
    public async Task UnfinishedExecutionsAreListedByOwner_AndAnOwnersExecutionsAreDeletedTogether(string kind)
    {
        var store = await StoreAsync(kind);
        await store.AppendAsync("a", 0, [Started("s1")]);
        _time.Advance(TimeSpan.FromSeconds(1));
        await store.AppendAsync("b", 0, [Started("s1") with { At = _time.GetUtcNow() }]);
        await store.AppendAsync("c", 0, [Started("s2")]);
        await store.AppendAsync("d", 0, [Started("s1"), new ExecutionEndedEntry { Sequence = 1, Status = GraphExecutionStatus.Failed }]);

        (await store.ListUnfinishedAsync("s1")).Select(execution => execution.ExecutionId).Should().Equal("a", "b");
        (await store.ListUnfinishedAsync()).Should().HaveCount(3);

        await store.DeleteOwnedAsync("s1");

        (await store.ListUnfinishedAsync()).Select(execution => execution.ExecutionId).Should().Equal("c");
        (await store.ReadAsync("d")).Should().BeEmpty();
        await store.DeleteAsync("c");
        (await store.ReadAsync("c")).Should().BeEmpty();
    }

    [Theory(Timeout = 60_000)]
    [InlineData("memory")]
    [InlineData("json")]
    [InlineData("base")]
    public async Task ValuesAndNodeResultsSurviveTheStore(string kind)
    {
        var store = await StoreAsync(kind);
        var big = string.Concat(Enumerable.Repeat("long text ", 100));
        var commit = new GraphNodeCommit
        {
            Writes =
            [
                new GraphChannelWrite
                {
                    Channel = "node_output:a:port:0", Kind = GraphChannelWriteKind.Set,
                    Value = GraphJournalValue.Of(new Dictionary<string, object> { ["text"] = big, ["n"] = 3 })
                },
                new GraphChannelWrite
                {
                    Channel = "node_result:a", Kind = GraphChannelWriteKind.Set,
                    Value = GraphJournalValue.Of(new NodeExecutionResult.Skipped(SkipReason.ConditionNotMet, "no"))
                }
            ],
            Completed = ["a"]
        };
        await store.AppendAsync("run", 0, [
            Started(),
            new NodeSettledEntry { Sequence = 1, NodePath = "a", Outcome = GraphNodeOutcome.Succeeded, Commit = commit }
        ]);

        var settled = (NodeSettledEntry)(await store.ReadAsync("run"))[1];
        settled.Commit.Outputs[("a", 0)].ToObject().Should().BeOfType<Dictionary<string, object>>()
            .Which["text"].Should().Be(big);
        settled.Commit.Writes[1].Value!.ToObject().Should().BeOfType<NodeExecutionResult.Skipped>()
            .Which.Message.Should().Be("no");
        settled.Commit.Completed.Should().Equal("a");
        if (kind == "json")
            Directory.EnumerateFiles(Path.Combine(_root, "run", "content")).Should().ContainSingle("the large output is kept apart");
    }

    [Fact(Timeout = 30_000)]
    public async Task AJsonLineACrashLeftHalfWrittenIsDropped()
    {
        var store = await StoreAsync("json");
        await store.AppendAsync("run", 0, [Started(), Node(1, "a")]);
        await File.AppendAllTextAsync(Path.Combine(_root, "run", "journal.jsonl"), "{\"kind\":\"node_sta");

        (await store.ReadAsync("run")).Should().HaveCount(2);
        await store.AppendAsync("run", 2, [Node(2, "b")]);
        (await store.ReadAsync("run")).Select(entry => entry.Sequence).Should().Equal(0, 1, 2);
    }

    [Fact]
    public async Task AJournalARunIsWriting_CanBeReadAndListed_AndIsNotCut()
    {
        var store = await StoreAsync("json");
        await store.AppendAsync("run", 0, [Started()]);
        var path = Path.Combine(_root, "run", "journal.jsonl");
        // What another reader sees while an append is under way: the file open for writing, its last line not whole yet.
        await using var writing = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        writing.Write("{\"sequence\":1"u8);
        writing.Flush();
        var length = writing.Length;

        (await store.ListUnfinishedAsync()).Should().ContainSingle().Which.Length.Should().Be(1);
        (await store.ReadAsync("run")).Should().ContainSingle();

        new FileInfo(path).Length.Should().Be(length);
    }

    [Theory(Timeout = 60_000)]
    [InlineData("memory")]
    [InlineData("json")]
    [InlineData("base")]
    public async Task AJournalGrowsPastWhatOneWriteMayHold_AndIsRemovedWhole(string kind)
    {
        var store = await StoreAsync(kind);
        var text = new string('x', 200_000);
        for (var round = 0; round < 2; round++)
        {
            await store.AppendAsync("long", 0, [Started()]);
            for (var step = 1; step <= 120; step++)
            {
                await store.AppendAsync("long", step,
                [
                    new NodeSettledEntry
                    {
                        Sequence = step, NodePath = "n" + step, Outcome = GraphNodeOutcome.Succeeded,
                        Commit = new GraphNodeCommit { SharedData = new Dictionary<string, GraphJournalValue> { ["text"] = GraphJournalValue.Of(text) } }
                    }
                ]);
            }

            (await store.ReadAsync("long")).Select(entry => entry.Sequence).Should().Equal(Enumerable.Range(0, 121).Select(step => (long)step));
            (await store.ReadAsync("long", 119)).Select(entry => entry.Sequence).Should().Equal(119, 120);
            await store.DeleteAsync("long");
            (await store.ReadAsync("long")).Should().BeEmpty();
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task ABaseStoreOnSqliteListsMoreExecutionsThanOnePage()
    {
        var database = Path.Combine(Path.GetTempPath(), $"hpd-graph-pages-{Guid.NewGuid():N}.db");
        try
        {
            await using var host = await BaseGraphTestHost.CreateAsync(
                configure: builder => builder.ConfigureRuntime(options => options.Limits.MaxPageSize = 20), sqlite: database);
            var store = new BaseGraphJournalStore(host.GetRequiredService<IBaseSessionFactory>(), _time);
            var ids = Enumerable.Range(0, 45).Select(index => $"run-{index:D3}").ToArray();
            foreach (var id in ids)
                await store.AppendAsync(id, 0, [Started()]);

            (await store.ListUnfinishedAsync()).Select(execution => execution.ExecutionId).Should().BeEquivalentTo(ids);
            await store.DeleteOwnedAsync("session-1");
            (await store.ListUnfinishedAsync()).Should().BeEmpty();
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var file in new[] { database, database + "-wal", database + "-shm" })
                File.Delete(file);
        }
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
