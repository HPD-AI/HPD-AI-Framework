namespace HPD.TUI.Transcript;

/// <summary>One entry in a <see cref="TranscriptModel"/>: a cell plus how it is placed and committed.</summary>
/// <param name="Id">A stable id, unique within the transcript.</param>
/// <param name="Cell">What the entry shows.</param>
/// <param name="Key">The key of a live entry, used to update, finalize or remove it.</param>
/// <param name="Depth">The nesting level; each level indents the entry by two columns.</param>
/// <param name="Spacing">Blank rows after the entry.</param>
/// <param name="State">Whether the entry is still changing.</param>
/// <param name="Commit">When the entry may be written into terminal scrollback.</param>
/// <param name="Properties">Application data carried with the entry; the transcript does not read it.</param>
public sealed record TranscriptEntry(
    string Id,
    TranscriptCell Cell,
    string? Key = null,
    int Depth = 0,
    int Spacing = 2,
    TranscriptEntryState State = TranscriptEntryState.Final,
    TranscriptCommitPolicy Commit = TranscriptCommitPolicy.Immediate,
    IReadOnlyDictionary<string, object?>? Properties = null)
{
    /// <summary>Returns a live copy of the entry.</summary>
    /// <param name="commit">The commit policy, or <see langword="null"/> for <see cref="TranscriptCommitPolicy.WhenFinal"/> (a <see cref="TranscriptCommitPolicy.Never"/> entry stays never).</param>
    public TranscriptEntry AsLive(TranscriptCommitPolicy? commit = null)
        => this with
        {
            State = TranscriptEntryState.Live,
            Commit = commit ?? (Commit == TranscriptCommitPolicy.Never ? TranscriptCommitPolicy.Never : TranscriptCommitPolicy.WhenFinal)
        };

    /// <summary>Returns a final copy of the entry.</summary>
    /// <param name="commit">The commit policy, or <see langword="null"/> for <see cref="TranscriptCommitPolicy.Immediate"/> (a <see cref="TranscriptCommitPolicy.Never"/> entry stays never).</param>
    public TranscriptEntry AsFinal(TranscriptCommitPolicy? commit = null)
        => this with
        {
            State = TranscriptEntryState.Final,
            Commit = commit ?? (Commit == TranscriptCommitPolicy.Never ? TranscriptCommitPolicy.Never : TranscriptCommitPolicy.Immediate)
        };
}

/// <summary>Whether a transcript entry is still changing.</summary>
public enum TranscriptEntryState
{
    /// <summary>The entry may still be updated, finalized or removed by its key.</summary>
    Live,
    /// <summary>The entry is done.</summary>
    Final
}

/// <summary>When a transcript entry may be written into terminal scrollback.</summary>
public enum TranscriptCommitPolicy
{
    /// <summary>Never; the entry and everything after it stay in the live area.</summary>
    Never,
    /// <summary>As soon as it reaches the front of the uncommitted entries.</summary>
    Immediate,
    /// <summary>Once it is final.</summary>
    WhenFinal
}

/// <summary>The severity of a <see cref="NoticeCell"/>.</summary>
public enum TranscriptSeverity
{
    /// <summary>Information.</summary>
    Info,
    /// <summary>Success.</summary>
    Success,
    /// <summary>A warning.</summary>
    Warning,
    /// <summary>An error.</summary>
    Error
}

/// <summary>Where a <see cref="TranscriptView"/> keeps older history.</summary>
public enum TranscriptHistoryPresentation
{
    /// <summary>The view shows a fixed-height viewport; PageUp and PageDown scroll through history inside it.</summary>
    Viewport,

    /// <summary>Finished entries are written into terminal scrollback; the view shows only what is not yet written.</summary>
    TerminalScrollback
}
