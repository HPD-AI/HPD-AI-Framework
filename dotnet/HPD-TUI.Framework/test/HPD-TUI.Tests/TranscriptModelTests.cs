using HPD.TUI.Components;
using HPD.TUI.Models;
using HPD.TUI.Transcript;

namespace HPD.TUI.Tests;

public sealed class TranscriptModelTests
{
    [Fact]
    public void Snapshot_RemainsImmutableAcrossAppendAndReplacement()
    {
        var model = new TranscriptModel();
        model.Add(Row("1", null, "first"));
        model.UpsertLive(Row("2", "live:2", "running"), HistoryChangePolicy.Reject);
        var before = model.Snapshot();

        model.Add(Row("3", null, "third"));
        model.UpsertLive(Row("4", "live:2", "updated"), HistoryChangePolicy.Reject);
        var after = model.Snapshot();

        Assert.Equal(["1", "2"], before.Entries.Select(static entry => entry.Id));
        Assert.Equal(["1", "4", "3"], after.Entries.Select(static entry => entry.Id));
    }

    [Fact]
    public void Snapshot_WithoutPredicate_ReusesCurrentSequence()
    {
        var model = new TranscriptModel();
        model.Add(Row("1", null, "first"));

        Assert.Same(model.Snapshot().Entries, model.Snapshot().Entries);
    }

    [Fact]
    public void Mutations_RaiseChangedAndAdvanceVersion()
    {
        var model = new TranscriptModel();
        var changes = new List<ModelChange>();
        model.Changed += changes.Add;
        var version = model.Version;

        model.Add(Row("1", null, "first"));
        model.UpsertLive(Row("2", "live", "live"));

        Assert.Equal([ModelChange.Layout, ModelChange.Layout], changes);
        Assert.Equal(version + 2, model.Version);
        Assert.Equal(model.Version, model.Snapshot().Version);
    }

    [Fact]
    public void Add_ForcesFinalState()
    {
        var model = new TranscriptModel();

        model.Add(Row("1", "key", "x") with { State = TranscriptEntryState.Live, Commit = TranscriptCommitPolicy.WhenFinal });

        var entry = model.GetEntry(0);
        Assert.Equal(TranscriptEntryState.Final, entry.State);
        Assert.Equal(TranscriptCommitPolicy.Immediate, entry.Commit);
    }

    [Fact]
    public void TryFinalizeLive_DoesNotAppendWhenKeyIsMissing()
    {
        var model = new TranscriptModel();

        Assert.False(model.TryFinalizeLive("usage:missing", Row("final", "usage:missing", "priced")));
        Assert.Equal(0, model.Count);
    }

    [Fact]
    public void UpsertLive_ReplacesExistingKeyedLiveEntry()
    {
        var model = new TranscriptModel();
        model.UpsertLive(Row("1", "tool:1", "running"), HistoryChangePolicy.Reject);

        model.UpsertLive(Row("2", "tool:1", "still running"), HistoryChangePolicy.Reject);

        var entry = Assert.Single(model.Snapshot().Entries);
        Assert.Equal("2", entry.Id);
        Assert.Equal(TranscriptEntryState.Live, entry.State);
        Assert.Equal(TranscriptCommitPolicy.WhenFinal, entry.Commit);
        Assert.Equal("still running", Assert.IsType<NoticeCell>(entry.Cell).Title);
        Assert.Throws<ArgumentException>(() => model.UpsertLive(Row("3", null, "no key")));
    }

    [Fact]
    public void FinalizeLive_ReplacesLiveEntryWithFinalEntry()
    {
        var model = new TranscriptModel();
        model.UpsertLive(Row("1", "tool:1", "running"), HistoryChangePolicy.Reject);

        model.FinalizeLive("tool:1", Row("2", null, "completed"), HistoryChangePolicy.Reject);

        var entry = Assert.Single(model.Snapshot().Entries);
        Assert.Equal("2", entry.Id);
        Assert.Equal("tool:1", entry.Key);
        Assert.Equal(TranscriptEntryState.Final, entry.State);
        Assert.Equal(TranscriptCommitPolicy.Immediate, entry.Commit);
    }

    [Fact]
    public void RemoveLive_RemovesOnlyLiveEntries()
    {
        var model = new TranscriptModel();
        model.Add(Row("1", "final", "final"));
        model.UpsertLive(Row("2", "live", "live"));

        Assert.False(model.RemoveLive("final"));
        Assert.True(model.RemoveLive("live"));
        Assert.False(model.RemoveLive("live"));
        Assert.Equal("1", Assert.Single(model.Snapshot().Entries).Id);
    }

    [Fact]
    public void RemoveWhereAndReplaceWhereWith_ApplyToUncommittedEntries()
    {
        var model = new TranscriptModel();
        model.Add(Row("1", null, "a"));
        model.Add(Row("2", null, "b"));
        model.Add(Row("3", null, "c"));

        var removed = model.RemoveWhere(entry => entry.Id == "2");
        var replaced = model.ReplaceWhereWith(entry => entry.Id == "1", Row("summary", null, "summary"));

        Assert.Equal(new TranscriptMutationResult(TranscriptMutationStatus.Applied, 1), removed);
        Assert.Equal(TranscriptMutationStatus.Applied, replaced.Status);
        Assert.Equal(["summary", "3"], model.Snapshot().Entries.Select(static entry => entry.Id));
    }

    [Fact]
    public void ClearAll_IncrementsHistoryEpoch()
    {
        var model = new TranscriptModel();
        model.Add(Row("1", null, "first"));
        var before = model.HistoryEpoch;

        model.ClearAll(HistoryChangePolicy.Reject);

        Assert.Empty(model.Snapshot().Entries);
        Assert.Equal(before + 1, model.HistoryEpoch);
    }

    [Fact]
    public void ReplaceHistoryWith_AtomicallyReplacesArbitraryFinalAndLiveEntries()
    {
        var model = new TranscriptModel();
        model.Add(Row("1", null, "message"));
        model.UpsertLive(Row("2", "custom:live", "custom extension"), HistoryChangePolicy.Reject);
        var beforeEpoch = model.HistoryEpoch;
        var beforeVersion = model.Version;

        model.ReplaceHistoryWith(Row("checkpoint", "compaction:1", "compacted"), HistoryChangePolicy.Reject);

        var replacement = Assert.Single(model.Snapshot().Entries);
        Assert.Equal("checkpoint", replacement.Id);
        Assert.Equal("compaction:1", replacement.Key);
        Assert.Equal(TranscriptEntryState.Final, replacement.State);
        Assert.Equal(beforeEpoch + 1, model.HistoryEpoch);
        Assert.Equal(beforeVersion + 1, model.Version);
    }

    [Fact]
    public void BeginUpdate_PublishesOneChangeForManyMutations()
    {
        var model = new TranscriptModel();
        var changes = 0;
        model.Changed += _ => changes++;
        var version = model.Version;

        using (model.BeginUpdate())
        {
            model.Add(Row("1", null, "first"));
            model.Add(Row("2", null, "second"));
            model.UpsertLive(Row("3", "live:3", "third"), HistoryChangePolicy.Reject);

            Assert.Equal(version, model.Version);
            Assert.Equal(0, changes);
        }

        Assert.Equal(3, model.Count);
        Assert.Equal(version + 1, model.Version);
        Assert.Equal(1, changes);
    }

    [Fact]
    public void CommitPrefix_AdvancesWatermarkAndProtectsCommittedEntries()
    {
        var model = new TranscriptModel();
        model.Add(Row("1", "row:1", "first"));
        model.UpsertLive(Row("2", "row:2", "live"), HistoryChangePolicy.Reject);

        model.CommitPrefix(0, 1);

        Assert.Equal(1, model.CommittedCount);
        Assert.Equal(1, model.Snapshot().CommittedCount);
        Assert.Equal(TranscriptMutationStatus.CannotRetract,
            model.UpsertLive(Row("replacement", "row:1", "changed"), HistoryChangePolicy.Reject).Status);
        Assert.Equal(TranscriptMutationStatus.CannotRetract, model.RemoveWhere(_ => true, HistoryChangePolicy.Reject).Status);
        Assert.Equal(2, model.Count);

        var reset = model.RemoveWhere(entry => entry.Id == "1", HistoryChangePolicy.VisibleEpochBoundary);

        Assert.Equal(new TranscriptMutationResult(TranscriptMutationStatus.RequiresPresentationReset, 1,
            HistoryChangePolicy.VisibleEpochBoundary), reset);
        Assert.Equal(0, model.CommittedCount);
        Assert.Equal(HistoryChangePolicy.VisibleEpochBoundary, model.HistoryResetPolicy);
    }

    [Fact]
    public void CommitPrefix_RejectsNoncontiguousOrLiveEntries()
    {
        var model = new TranscriptModel();
        model.Add(Row("1", null, "first"));
        model.UpsertLive(Row("2", "row:2", "live"), HistoryChangePolicy.Reject);

        Assert.Throws<InvalidOperationException>(() => model.CommitPrefix(1, 1));
        Assert.Throws<InvalidOperationException>(() => model.CommitPrefix(0, 2));
        Assert.Equal(0, model.CommittedCount);
    }

    [Fact]
    public void TranscriptEntry_AsLiveAndAsFinal_KeepNeverCommitPolicy()
    {
        var entry = Row("1", "k", "x") with { Commit = TranscriptCommitPolicy.Never };

        Assert.Equal(TranscriptCommitPolicy.Never, entry.AsLive().Commit);
        Assert.Equal(TranscriptCommitPolicy.Never, entry.AsFinal().Commit);
        Assert.Equal(TranscriptCommitPolicy.WhenFinal, (entry with { Commit = TranscriptCommitPolicy.Immediate }).AsLive().Commit);
        Assert.Equal(TranscriptCommitPolicy.Immediate, entry.AsFinal(TranscriptCommitPolicy.Immediate).Commit);
    }

    private static TranscriptEntry Row(string id, string? key, string label)
        => new(id, new NoticeCell(label, new Text(label)), key);
}
