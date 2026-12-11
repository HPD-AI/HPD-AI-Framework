using HPD.TUI.Models;

namespace HPD.TUI.Transcript;

/// <summary>What to do when a change would alter entries already written into terminal scrollback.</summary>
public enum HistoryChangePolicy
{
    /// <summary>Leave the transcript unchanged and report <see cref="TranscriptMutationStatus.CannotRetract"/>.</summary>
    Reject,
    /// <summary>
    /// Apply the change and start a new visible history epoch below the old scrollback. The default: it works on every
    /// terminal.
    /// </summary>
    VisibleEpochBoundary,
    /// <summary>
    /// Apply the change, clear terminal scrollback and write the history again. Needs a terminal that can clear its
    /// scrollback.
    /// </summary>
    ClearAndReplay,
    /// <summary>Apply the change and switch to the alternate screen.</summary>
    SwitchToAlternateScreen
}

/// <summary>The outcome of a transcript change.</summary>
public enum TranscriptMutationStatus
{
    /// <summary>The change was applied and touched only entries not yet in scrollback.</summary>
    Applied,
    /// <summary>The change was rejected because it would alter entries already in scrollback.</summary>
    CannotRetract,
    /// <summary>The change was applied and the terminal history must be rebuilt with <see cref="TranscriptMutationResult.RecoveryPolicy"/>.</summary>
    RequiresPresentationReset
}

/// <summary>Reports a transcript change, including whether terminal history must be rebuilt.</summary>
/// <param name="Status">The outcome.</param>
/// <param name="AffectedCount">The number of entries added, removed, replaced or finalized.</param>
/// <param name="RecoveryPolicy">The policy used when <paramref name="Status"/> is <see cref="TranscriptMutationStatus.RequiresPresentationReset"/>.</param>
public readonly record struct TranscriptMutationResult(
    TranscriptMutationStatus Status,
    int AffectedCount,
    HistoryChangePolicy RecoveryPolicy = HistoryChangePolicy.Reject);

/// <summary>One immutable revision of a transcript.</summary>
/// <param name="Entries">The entries, oldest first.</param>
/// <param name="Version">The model <see cref="TuiModel.Version"/> when the snapshot was taken.</param>
/// <param name="HistoryEpoch">The history epoch; it advances when history is replaced.</param>
/// <param name="CommittedCount">The number of leading entries already written into terminal scrollback.</param>
public sealed record TranscriptSnapshot(
    IReadOnlyList<TranscriptEntry> Entries,
    ulong Version,
    int HistoryEpoch,
    int CommittedCount);

/// <summary>
/// An append-mostly list of transcript entries: final entries, and live entries updated by key. Show it with a
/// <see cref="TranscriptView"/>, which can write finished entries into terminal scrollback.
/// </summary>
/// <remarks>
/// Change the transcript on the application's dispatcher. Entries already written into scrollback cannot be changed
/// silently: changes that touch them follow a <see cref="HistoryChangePolicy"/> and report it in
/// <see cref="TranscriptMutationResult"/>.
/// </remarks>
public sealed class TranscriptModel : TuiModel
{
    private TranscriptSequence _entries = TranscriptSequence.Empty;
    private readonly Dictionary<string, int> _entryKeys = new(StringComparer.Ordinal);
    private int _historyEpoch;
    private HistoryChangePolicy _historyResetPolicy = HistoryChangePolicy.VisibleEpochBoundary;
    private int _committedCount;
    private string? _publishedPartialSource;
    private bool _publishedPartialFinal;
    private int _updateDepth;
    private bool _updatePending;

    private int PublishedEntryCount => _committedCount + (_publishedPartialSource is null && !_publishedPartialFinal ? 0 : 1);

    /// <summary>The policy of the latest change that replaced history.</summary>
    public HistoryChangePolicy HistoryResetPolicy => _historyResetPolicy;

    /// <summary>The number of entries.</summary>
    public int Count => _entries.Count;

    /// <summary>The history epoch; it advances when history is cleared or replaced.</summary>
    public int HistoryEpoch => _historyEpoch;

    /// <summary>The number of leading entries already written into terminal scrollback.</summary>
    public int CommittedCount => _committedCount;

    /// <summary>Gets the entry at <paramref name="index"/>.</summary>
    public TranscriptEntry GetEntry(int index) => _entries[index];

    /// <summary>Groups several changes so views see one <see cref="TuiModel.Changed"/>. Dispose the scope to end it.</summary>
    public IDisposable BeginUpdate()
    {
        _updateDepth++;
        return new UpdateScope(this);
    }

    /// <summary>Appends a final entry.</summary>
    public void Add(TranscriptEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        AddEntry(entry.AsFinal());
        MarkChanged();
    }

    /// <summary>Adds a live entry, or replaces the entry with the same <see cref="TranscriptEntry.Key"/>.</summary>
    /// <param name="entry">The entry; it must have a key.</param>
    /// <param name="policy">What to do if the entry is already in scrollback.</param>
    public TranscriptMutationResult UpsertLive(TranscriptEntry entry, HistoryChangePolicy policy = HistoryChangePolicy.VisibleEpochBoundary)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Key is null) throw new ArgumentException("Live transcript entries require a key.", nameof(entry));

        if (_entryKeys.TryGetValue(entry.Key, out var index))
        {
            var changesPublished = index < _committedCount || !CanUpdatePartial(index, entry);
            if (changesPublished && policy == HistoryChangePolicy.Reject) return CannotRetract();
            _entries = _entries.Replace(index, entry.AsLive());
            var reset = ResetCommittedHistoryIfNeeded(changesPublished, policy);
            MarkChanged();
            return reset;
        }

        AddEntry(entry.AsLive());
        MarkChanged();
        return Applied();
    }

    /// <summary>Replaces the entry with key <paramref name="key"/> by a final entry, or appends it when the key is absent.</summary>
    /// <param name="key">The live entry's key.</param>
    /// <param name="finalEntry">The final entry; its key is set to <paramref name="key"/>.</param>
    /// <param name="policy">What to do if the entry is already in scrollback.</param>
    public TranscriptMutationResult FinalizeLive(string key, TranscriptEntry finalEntry,
        HistoryChangePolicy policy = HistoryChangePolicy.VisibleEpochBoundary)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(finalEntry);

        var committed = finalEntry with { Key = key };
        if (_entryKeys.TryGetValue(key, out var index))
        {
            var changesPublished = index < _committedCount || !CanUpdatePartial(index, committed);
            if (changesPublished && policy == HistoryChangePolicy.Reject) return CannotRetract();
            _entries = _entries.Replace(index, committed.AsFinal());
            var reset = ResetCommittedHistoryIfNeeded(changesPublished, policy);
            MarkChanged();
            return reset;
        }

        AddEntry(committed.AsFinal());
        MarkChanged();
        return Applied();
    }

    /// <summary>Finalizes an existing live entry; does nothing when the key is absent, final or already in scrollback.</summary>
    /// <returns><see langword="true"/> when the entry was finalized.</returns>
    public bool TryFinalizeLive(string key, TranscriptEntry finalEntry)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(finalEntry);

        if (!_entryKeys.TryGetValue(key, out var index) || _entries[index].State != TranscriptEntryState.Live)
            return false;
        var replacement = finalEntry with { Key = key };
        if (index < _committedCount || !CanUpdatePartial(index, replacement)) return false;

        _entries = _entries.Replace(index, replacement.AsFinal());
        MarkChanged();
        return true;
    }

    /// <summary>Removes a live entry by key. Throws if the entry is already in scrollback.</summary>
    /// <returns><see langword="true"/> when a live entry was removed.</returns>
    public bool RemoveLive(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        if (!_entryKeys.TryGetValue(key, out var index) || _entries[index].State != TranscriptEntryState.Live)
            return false;
        if (index < PublishedEntryCount)
            throw new InvalidOperationException("Committed terminal scrollback entries are immutable.");

        _entries = TranscriptSequence.Create(_entries.Where((_, candidate) => candidate != index));
        RebuildEntryKeyIndex();
        MarkChanged();
        return true;
    }

    /// <summary>Removes every entry matching <paramref name="predicate"/>.</summary>
    /// <param name="predicate">Selects entries to remove.</param>
    /// <param name="policy">What to do if a matching entry is already in scrollback.</param>
    public TranscriptMutationResult RemoveWhere(Func<TranscriptEntry, bool> predicate,
        HistoryChangePolicy policy = HistoryChangePolicy.VisibleEpochBoundary)
    {
        ArgumentNullException.ThrowIfNull(predicate);

        var touchesCommitted = false;
        for (var index = 0; index < PublishedEntryCount; index++)
        {
            if (!predicate(_entries[index])) continue;
            touchesCommitted = true;
            if (policy == HistoryChangePolicy.Reject) return CannotRetract();
        }
        var retained = _entries.Where(entry => !predicate(entry)).ToArray();
        var removed = _entries.Count - retained.Length;
        if (removed == 0) return Applied(0);

        _entries = TranscriptSequence.Create(retained);
        RebuildEntryKeyIndex();
        var reset = ResetCommittedHistoryIfNeeded(touchesCommitted, policy, removed);
        MarkChanged();
        return reset;
    }

    /// <summary>
    /// Replaces every entry matching <paramref name="predicate"/> with one final entry at the first match's position,
    /// or appends it when nothing matches.
    /// </summary>
    /// <param name="predicate">Selects entries to replace.</param>
    /// <param name="replacement">The final entry to put in their place.</param>
    /// <param name="policy">What to do if a matching entry is already in scrollback.</param>
    public TranscriptMutationResult ReplaceWhereWith(Func<TranscriptEntry, bool> predicate, TranscriptEntry replacement,
        HistoryChangePolicy policy = HistoryChangePolicy.VisibleEpochBoundary)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(replacement);

        var current = _entries.ToArray();
        var first = Array.FindIndex(current, entry => predicate(entry));
        var touchesCommitted = first >= 0 && first < PublishedEntryCount;
        if (touchesCommitted && policy == HistoryChangePolicy.Reject) return CannotRetract();
        var retained = current.Where(entry => !predicate(entry)).ToList();
        var removed = current.Length - retained.Count;
        retained.Insert(first < 0 ? retained.Count : Math.Min(first, retained.Count), replacement.AsFinal());
        _entries = TranscriptSequence.Create(retained);
        RebuildEntryKeyIndex();
        var reset = ResetCommittedHistoryIfNeeded(touchesCommitted, policy, Math.Max(1, removed));
        MarkChanged();
        return reset;
    }

    /// <summary>Removes every entry and starts a new history epoch.</summary>
    /// <param name="policy">What to do if entries are already in scrollback.</param>
    public TranscriptMutationResult ClearAll(HistoryChangePolicy policy = HistoryChangePolicy.VisibleEpochBoundary)
    {
        if (PublishedEntryCount != 0 && policy == HistoryChangePolicy.Reject) return CannotRetract();
        var count = _entries.Count;
        var hadCommitted = PublishedEntryCount != 0;
        _entries = TranscriptSequence.Empty;
        _entryKeys.Clear();
        ResetHistory(policy);
        MarkChanged();
        return hadCommitted ? RequiresReset(count, policy) : Applied(count);
    }

    /// <summary>
    /// Replaces all history with one final entry and starts a new history epoch, for example a summary that
    /// supersedes everything before it.
    /// </summary>
    /// <param name="replacement">The entry that becomes the whole history.</param>
    /// <param name="policy">What to do if entries are already in scrollback.</param>
    public TranscriptMutationResult ReplaceHistoryWith(TranscriptEntry replacement,
        HistoryChangePolicy policy = HistoryChangePolicy.VisibleEpochBoundary)
    {
        ArgumentNullException.ThrowIfNull(replacement);

        if (PublishedEntryCount != 0 && policy == HistoryChangePolicy.Reject) return CannotRetract();
        var hadCommitted = PublishedEntryCount != 0;
        _entries = TranscriptSequence.Empty;
        _entryKeys.Clear();
        AddEntry(replacement.AsFinal());
        ResetHistory(policy);
        MarkChanged();
        return hadCommitted ? RequiresReset(1, policy) : Applied();
    }

    /// <summary>Captures the current revision without copying entry storage.</summary>
    public TranscriptSnapshot Snapshot() => new(_entries, Version, _historyEpoch, _committedCount);

    /// <summary>Captures the entries matching <paramref name="predicate"/>.</summary>
    /// <param name="predicate">Selects entries to include.</param>
    public TranscriptSnapshot Snapshot(Func<TranscriptEntry, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return new(TranscriptSequence.Create(_entries.Where(predicate)), Version, _historyEpoch, CommittedCount: 0);
    }

    /// <summary>Releases publication watermarks when terminal history is rebuilt.</summary>
    internal void ResetPublication()
    {
        _committedCount = 0;
        _publishedPartialSource = null;
        _publishedPartialFinal = false;
        MarkChanged();
    }

    /// <summary>Protects the accepted source prefix of the first partly published Markdown entry.</summary>
    internal void CommitPartialMarkdown(string entryId, string sourcePrefix)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourcePrefix);
        if (_committedCount >= _entries.Count || _entries[_committedCount].Id != entryId)
            throw new InvalidOperationException("Partial publication must follow the fully committed entry prefix.");
        if (_publishedPartialSource is { } previous && !sourcePrefix.StartsWith(previous, StringComparison.Ordinal))
            throw new InvalidOperationException("Accepted Markdown source is append-only.");
        _publishedPartialSource = sourcePrefix;
        MarkChanged();
    }

    /// <summary>Protects a final entry whose rows are being published in bounded batches.</summary>
    internal void CommitPartialFinal(string entryId)
    {
        if (_committedCount >= _entries.Count || _entries[_committedCount].Id != entryId ||
            _entries[_committedCount].State != TranscriptEntryState.Final)
            throw new InvalidOperationException("A final continuation must follow the committed prefix.");
        _publishedPartialFinal = true;
        MarkChanged();
    }

    /// <summary>Advances the committed prefix after a complete scrollback publication.</summary>
    internal void CommitPrefix(int expectedStart, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(expectedStart);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (_committedCount != expectedStart)
            throw new InvalidOperationException("The transcript commit watermark changed before publication completed.");
        if (count > _entries.Count - _committedCount) throw new ArgumentOutOfRangeException(nameof(count));
        for (var index = _committedCount; index < _committedCount + count; index++)
        {
            var entry = _entries[index];
            if (entry.State != TranscriptEntryState.Final || entry.Commit == TranscriptCommitPolicy.Never)
                throw new InvalidOperationException("Only a contiguous publishable final prefix can be committed.");
        }
        if (count > 0) { _publishedPartialSource = null; _publishedPartialFinal = false; }
        _committedCount += count;
        MarkChanged();
    }

    private bool CanUpdatePartial(int index, TranscriptEntry replacement)
    {
        if (index == _committedCount && _publishedPartialFinal) return false;
        if (index != _committedCount || _publishedPartialSource is null) return true;
        var current = _entries[index];
        if (replacement.Id != current.Id || replacement.Depth != current.Depth || replacement.Spacing != current.Spacing)
            return false;
        return replacement.Cell is MarkdownCell next && current.Cell is MarkdownCell accepted &&
            ReferenceEquals(next.Stream, accepted.Stream) && next.Title == accepted.Title &&
            next.Stream.Document.Source.StartsWith(_publishedPartialSource, StringComparison.Ordinal);
    }

    private void AddEntry(TranscriptEntry entry)
    {
        _entries = _entries.Append(entry);
        if (entry.Key is not null) _entryKeys[entry.Key] = _entries.Count - 1;
    }

    private void ResetHistory(HistoryChangePolicy policy)
    {
        _committedCount = 0;
        _publishedPartialSource = null;
        _publishedPartialFinal = false;
        _historyResetPolicy = policy;
        _historyEpoch++;
    }

    private TranscriptMutationResult ResetCommittedHistoryIfNeeded(bool touchesCommitted, HistoryChangePolicy policy,
        int affectedCount = 1)
    {
        if (!touchesCommitted) return Applied(affectedCount);
        ResetHistory(policy);
        return RequiresReset(affectedCount, policy);
    }

    private static TranscriptMutationResult Applied(int count = 1) => new(TranscriptMutationStatus.Applied, count);

    private static TranscriptMutationResult CannotRetract() => new(TranscriptMutationStatus.CannotRetract, 0);

    private static TranscriptMutationResult RequiresReset(int count, HistoryChangePolicy policy)
        => new(TranscriptMutationStatus.RequiresPresentationReset, count, policy);

    private void RebuildEntryKeyIndex()
    {
        _entryKeys.Clear();
        for (var i = 0; i < _entries.Count; i++)
            if (_entries[i].Key is { } key) _entryKeys[key] = i;
    }

    private void MarkChanged()
    {
        if (_updateDepth > 0)
        {
            _updatePending = true;
            return;
        }
        OnChanged(ModelChange.Layout);
    }

    private void EndUpdate()
    {
        if (_updateDepth == 0) throw new InvalidOperationException("Transcript update scope was already completed.");
        _updateDepth--;
        if (_updateDepth != 0 || !_updatePending) return;
        _updatePending = false;
        OnChanged(ModelChange.Layout);
    }

    private sealed class UpdateScope(TranscriptModel owner) : IDisposable
    {
        private TranscriptModel? _owner = owner;

        public void Dispose()
        {
            var owner = _owner;
            _owner = null;
            owner?.EndUpdate();
        }
    }
}
