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

    // Every call the deletion makes can be the last one before the process stops.
    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeletionStoppedAtAnyCall_LeavesAWholeJournalOrNone_AndIsFinishedByTheNext(bool sqlite)
    {
        await WithBaseAsync(sqlite, async (host, stopping, store) =>
        {
            const int steps = 220;
            for (var stop = 0; ; stop++)
            {
                await AppendStepsAsync(store, "run", steps);
                var claim = await store.ClaimAsync("run", "one", TimeSpan.FromMinutes(1));
                stopping.StopAfterWrites(stop);
                var stopped = await Record.ExceptionAsync(() => store.DeleteAsync("run")) is not null;
                stopping.StopAfterWrites(null);

                var left = await store.ReadAsync("run");
                left.Count.Should().Match(count => count == 0 || count == steps + 1);
                if (left.Count == 0)
                {
                    (await store.ListUnfinishedAsync()).Should().BeEmpty();
                    (await store.RenewAsync(claim!, TimeSpan.FromMinutes(1))).Should().BeNull();
                    await Assert.ThrowsAsync<GraphJournalConflictException>(() => store.AppendAsync("run", steps + 1, [Node(steps + 1, "late")]));
                }

                await store.DeleteAsync("run");
                (await CountRecordsAsync(host)).Should().Be(0);
                if (!stopped)
                {
                    stop.Should().BeGreaterThan(3, "the deletion takes several writes");
                    break;
                }
            }
        });
    }

    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AJournalWhoseDeletionStopped_CanBeStartedOrClaimedAnew(bool claim)
    {
        await using var host = await BaseGraphTestHost.CreateAsync(decorate: StoppingRuntime.Install);
        var stopping = StoppingRuntime.Of(host);
        var store = new BaseGraphJournalStore(host.GetRequiredService<IBaseSessionFactory>(), _time);
        await AppendStepsAsync(store, "run", 220);
        stopping.StopAfterWrites(2);
        await Assert.ThrowsAnyAsync<Exception>(() => store.DeleteAsync("run"));
        stopping.StopAfterWrites(null);

        if (claim)
            (await store.ClaimAsync("run", "two", TimeSpan.FromMinutes(1))).Should().NotBeNull();
        await store.AppendAsync("run", 0, [Started("session-2")]);
        await store.AppendAsync("run", 1, [Node(1, "a")]);

        (await store.ReadAsync("run")).Should().HaveCount(2);
        (await CountRecordsAsync(host)).Should().Be(3);
    }

    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletionsAndAppendsAtTheSameTime_LeaveNoPartOfAJournal(bool sqlite)
    {
        var database = sqlite ? Path.Combine(Path.GetTempPath(), $"hpd-graph-delete-{Guid.NewGuid():N}.db") : null;
        try
        {
            await using var host = await BaseGraphTestHost.CreateAsync(sqlite: database);
            var store = new BaseGraphJournalStore(host.GetRequiredService<IBaseSessionFactory>(), _time);
            const int steps = 210;
            for (var round = 0; round < 4; round++)
            {
                await AppendStepsAsync(store, "run", steps);
                var appending = Task.Run(async () =>
                {
                    try
                    {
                        for (var step = steps + 1; step < steps + 40; step++)
                            await store.AppendAsync("run", step, [Node(step, "n")]);
                    }
                    catch (GraphJournalConflictException) { }
                });
                await Task.WhenAll([appending, .. Enumerable.Range(0, 3).Select(_ => Task.Run(() => store.DeleteAsync("run")))]);

                (await store.ReadAsync("run")).Should().BeEmpty();
                (await CountRecordsAsync(host)).Should().Be(0);
            }
        }
        finally
        {
            if (database is not null)
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                foreach (var file in new[] { database, database + "-wal", database + "-shm" })
                    File.Delete(file);
            }
        }
    }

    // Between the read that finds the marked journal and the next one, another worker finishes the deletion and starts anew.
    [Theory(Timeout = 120_000)]
    [InlineData(false, "late")]
    [InlineData(true, "late")]
    [InlineData(false, "start")]
    [InlineData(true, "start")]
    [InlineData(false, "claim")]
    [InlineData(true, "claim")]
    public async Task FinishingAnOldDeletion_LeavesTheJournalThatWasStartedSince(bool sqlite, string caller)
    {
        await WithBaseAsync(sqlite, async (host, stopping, store) =>
        {
            await AppendStepsAsync(store, "run", 150);
            stopping.StopAfterWrites(2);
            await Assert.ThrowsAnyAsync<Exception>(() => store.DeleteAsync("run"));
            stopping.StopAfterWrites(null);

            GraphJournalClaim? claim = null;
            stopping.BeforeRead(2, async () =>
            {
                claim = await store.ClaimAsync("run", "one", TimeSpan.FromMinutes(5));
                await AppendStepsAsync(store, "run", 3);
            });
            if (caller == "claim")
                (await store.ClaimAsync("run", "two", TimeSpan.FromMinutes(5))).Should().BeNull();
            else
                await Assert.ThrowsAsync<GraphJournalConflictException>(() => caller == "late"
                    ? store.AppendAsync("run", 151, [Node(151, "late")])
                    : store.AppendAsync("run", 0, [Started("session-2")]));

            claim.Should().NotBeNull();
            (await store.ReadAsync("run")).Should().HaveCount(4);
            (await store.RenewAsync(claim!, TimeSpan.FromMinutes(5))).Should().NotBeNull();
            (await CountRecordsAsync(host)).Should().Be(5);
        });
    }

    // Between a caller's read and its write, another worker deletes the journal and starts one of the same length.
    [Theory(Timeout = 120_000)]
    [InlineData(false, "late")]
    [InlineData(true, "late")]
    [InlineData(false, "renew")]
    [InlineData(true, "renew")]
    [InlineData(false, "delete")]
    [InlineData(true, "delete")]
    public async Task AWriteAgainstADeletedJournal_LeavesTheOneStartedSince(bool sqlite, string caller)
    {
        await WithBaseAsync(sqlite, async (_, stopping, store) =>
        {
            var claim = caller == "late" ? null : await store.ClaimAsync("run", "one", TimeSpan.FromMinutes(5));
            if (caller != "delete")
                await AppendStepsAsync(store, "run", 4);
            stopping.BeforeWrite(async () =>
            {
                await store.DeleteAsync("run");
                await AppendStepsAsync(store, "run", caller switch { "late" => 4, "renew" => 5, _ => 0 });
            });

            if (caller == "late")
                await store.AppendAsync("run", 5, [Node(5, "late")]); // Also the next entry of the new journal.
            else if (caller == "renew")
                (await store.RenewAsync(claim!, TimeSpan.FromMinutes(5))).Should().BeNull();
            else
                await store.DeleteAsync("run");

            (await store.ReadAsync("run")).Should().HaveCount(caller == "delete" ? 1 : 6);
        });
    }

    // Between the listing and the read of a listed journal, it is deleted and another owner starts one under its ID.
    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletingAnOwnersJournals_LeavesOneThatAnotherOwnerHasStartedSince(bool sqlite)
    {
        await WithBaseAsync(sqlite, async (_, stopping, store) =>
        {
            await AppendStepsAsync(store, "run", 2);
            stopping.BeforeRead(1, async () =>
            {
                await store.DeleteAsync("run");
                await store.AppendAsync("run", 0, [Started("session-2")]);
            });

            await store.DeleteOwnedAsync("session-1");

            (await store.ReadAsync("run")).Should().ContainSingle().Which.Should().BeOfType<ExecutionStartedEntry>()
                .Which.OwnerKey.Should().Be("session-2");
        });
    }

    [Theory(Timeout = 120_000)]
    [InlineData(false, 5)]
    [InlineData(true, 5)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    public async Task AReaderSeesOneJournal_WhenItIsDeletedAndStartedAnewMeanwhile(bool sqlite, int steps)
    {
        await WithBaseAsync(sqlite, async (_, stopping, store) =>
        {
            await AppendStepsAsync(store, "run", 3);
            stopping.BeforeRead(3, async () =>
            {
                await store.DeleteAsync("run");
                await store.AppendAsync("run", 0, [Started("session-2")]);
                for (var step = 1; step <= steps; step++)
                    await store.AppendAsync("run", step, [Node(step, "new")]);
            });

            var read = await store.ReadAsync("run");

            read.Should().HaveCount(steps + 1);
            read[0].Should().BeOfType<ExecutionStartedEntry>().Which.OwnerKey.Should().Be("session-2");
            read.OfType<NodeStartedEntry>().Should().OnlyContain(entry => entry.NodePath == "new");
        });
    }

    [Theory(Timeout = 120_000)]
    [InlineData(2)]
    [InlineData(50)]
    public async Task AHostThatAllowsFewerOperationsStillDeletesLongJournals(int operations)
    {
        await using var host = await BaseGraphTestHost.CreateAsync(
            configure: builder => builder.ConfigureRuntime(options => options.Mutations.MaxOperations = operations));
        var store = new BaseGraphJournalStore(host.GetRequiredService<IBaseSessionFactory>(), _time);
        await AppendStepsAsync(store, "run", 120);

        await store.DeleteAsync("run");

        (await CountRecordsAsync(host)).Should().Be(0);
    }

    private async Task WithBaseAsync(bool sqlite, Func<ServiceProvider, StoppingRuntime, BaseGraphJournalStore, Task> test)
    {
        var database = sqlite ? Path.Combine(Path.GetTempPath(), $"hpd-graph-journal-{Guid.NewGuid():N}.db") : null;
        try
        {
            await using var host = await BaseGraphTestHost.CreateAsync(sqlite: database, decorate: StoppingRuntime.Install);
            await test(host, StoppingRuntime.Of(host), new BaseGraphJournalStore(host.GetRequiredService<IBaseSessionFactory>(), _time));
        }
        finally
        {
            if (database is not null)
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                foreach (var file in new[] { database, database + "-wal", database + "-shm" })
                    File.Delete(file);
            }
        }
    }

    private static async Task AppendStepsAsync(IGraphJournalStore store, string run, int steps)
    {
        await store.AppendAsync(run, 0, [Started()]);
        for (var step = 1; step <= steps; step++)
            await store.AppendAsync(run, step, [Node(step, "n")]);
    }

    private static async Task<int> CountRecordsAsync(ServiceProvider host)
    {
        var session = host.GetRequiredService<IBaseSessionFactory>().For(BaseGraphTestHost.System);
        var count = 0;
        await foreach (var _ in session.Collection(BaseGraphJournalRecord.Collection).Query().StreamAsync(int.MaxValue))
            count++;
        await foreach (var _ in session.Collection(BaseGraphJournalBlockRecord.Collection).Query().StreamAsync(int.MaxValue))
            count++;
        return count;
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

    /// <summary>The Base runtime, which stops writing after as many writes as a test allows.</summary>
    public class StoppingRuntime : System.Reflection.DispatchProxy
    {
        private IBaseRecordRuntime _inner = null!;
        private int? _writes;
        private int _reads;
        private Func<Task>? _action;
        private Func<Task>? _beforeWrite;

        internal static void Install(IServiceCollection services)
        {
            var runtime = services.Single(service => service.ServiceType == typeof(IBaseRecordRuntime));
            services.Remove(runtime);
            services.AddSingleton(provider =>
            {
                var proxy = Create<IBaseRecordRuntime, StoppingRuntime>();
                ((StoppingRuntime)(object)proxy)._inner =
                    (IBaseRecordRuntime)ActivatorUtilities.CreateInstance(provider, runtime.ImplementationType!);
                return proxy;
            });
        }

        internal static StoppingRuntime Of(IServiceProvider services) =>
            (StoppingRuntime)(object)services.GetRequiredService<IBaseRecordRuntime>();

        internal void StopAfterWrites(int? count) => _writes = count;

        /// <summary>Runs something another process does, whole, just before the given one of the next reads.</summary>
        internal void BeforeRead(int read, Func<Task> action) => (_reads, _action) = (read, action);

        /// <summary>Runs something another process does, whole, just before the next write.</summary>
        internal void BeforeWrite(Func<Task> action) => _beforeWrite = action;

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IBaseRecordRuntime.GetAsync) && _action is { } action && --_reads == 0)
            {
                _action = null;
                Task.Run(action).GetAwaiter().GetResult();
            }

            var writes = method.Name is not (nameof(IBaseRecordRuntime.GetAsync) or nameof(IBaseRecordRuntime.ListAsync));
            if (writes && _beforeWrite is { } before)
            {
                _beforeWrite = null;
                Task.Run(before).GetAwaiter().GetResult();
            }

            if (_writes is not null && writes && _writes-- <= 0)
                throw new IOException("The process stopped.");
            return method.Invoke(_inner, args);
        }
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
