using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// Whether a step that saves did (physical-vocabulary.yaml <c>act.saves</c>): the file the window's title names was written
/// after the step, or the title's unsaved mark was seen to go away. It says that the file was saved, never that an edit is right.
/// </summary>
internal static class Saves
{
    public const string FileWritten = "file_written", MarkGone = "title_mark";

    /// <param name="Confirmed">What proves the save; null when nothing does.</param>
    /// <param name="Note">What a caller should know when nothing does.</param>
    /// <param name="Asked">Where the app asks something the save waits for.</param>
    public sealed record Result(EvidenceItem? Confirmed, string? Note, Asked Asked = Asked.Nothing);

    public enum Asked { Nothing, InItsOwnWindow, InTheDocuments }

    private const string Asks = "The app asks something: nothing is saved until it is answered.";

    /// <summary>A shortcut that saves, or a button or menu item whose label starts with a word for it.</summary>
    public static bool IsSave(string os, ActStep step, KeyChordInput? chord, string? label) => step switch
    {
        ActKeys => chord is not null && SaveRules.Chords.Any(c => c.Key == chord.Key && Same(os, c, chord)),
        ActMenu menu => Says(menu.Path[^1]),
        ActPress or ActClick or ActConfirm or ActSelect => Says(label),
        _ => false,
    };

    /// <summary>A step that can answer a save's question: Enter, or a press in the window that asks.</summary>
    public static bool IsAnswer(ActStep step, KeyChordInput? chord) => step is ActPress or ActConfirm || (step is ActKeys && chord is { Key: Key.Enter, Modifiers.Count: 0 });

    private static bool Same(string os, KeyChordInput a, KeyChordInput b) =>
        ((KeyChordInput)InputPlanner.Resolved(os, a)).Modifiers.ToHashSet().SetEquals(((KeyChordInput)InputPlanner.Resolved(os, b)).Modifiers);

    private static bool Says(string? label) =>
        label?.TrimStart().Split([' ', '.', '…', '_'], 2)[0].ToLowerInvariant() is { } first && SaveRules.LabelWords.Contains(first);

    /// <summary>A title that shows unsaved changes: a mark at one of its ends, or against one word of it. Between spaces it separates.</summary>
    public static bool IsMarked(string title)
    {
        for (var i = 0; i < title.Length; i++)
            if (SaveRules.UnsavedMarks.Contains(title[i]) && ((i == 0 || title[i - 1] == ' ') != (i == title.Length - 1 || title[i + 1] == ' ') || i == 0 || i == title.Length - 1)) return true;
        return false;
    }

    /// <summary>
    /// Looks until the save shows, a window opened to ask something, or the time is up. <paramref name="before"/> is the
    /// window list from just before the step.
    /// </summary>
    /// <param name="press">The step pressed a button: a question inside the window may be the one it answered, so it counts only when it stays.</param>
    /// <param name="question">The save's question the step answers: no save when it closes and nothing is written, and none to speak of when it stays.</param>
    public static async Task<Result> AfterAsync(IDocumentFiles files, IAccessibilityBackend a11y, WindowInventory before, WindowId window, DateTimeOffset sentAt, bool press, SaveQuestion? question, Deadline deadline, CancellationToken ct)
    {
        if (before.Windows.FirstOrDefault(w => w.Id == window) is not { } was) return new(null, null);
        var marked = was.Title.IsKnown && IsMarked(was.Title.Value!);
        var limit = Deadline.After(TimeSpan.FromMilliseconds(Math.Min(SaveRules.WaitMs, deadline.Remaining.TotalMilliseconds)));
        DateTimeOffset? unmarked = null, closed = null;
        while (true)
        {
            var now = await a11y.ListWindowsAsync(deadline, ct).ConfigureAwait(false);
            if (await WrittenAsync(files, Titles(before, now, was.ProcessId), was.ProcessId, sentAt, limit, ct).ConfigureAwait(false) is var (proof, written) && proof is not null) return new(proof, null);
            if (now.Windows.Any(w => w.ProcessId == was.ProcessId && before.Windows.All(b => b.Id != w.Id))) return new(null, Asks, Asked.InItsOwnWindow);
            if (written.Asking && !press && question is null) return new(null, Asks, Asked.InTheDocuments);
            var title = now.Windows.FirstOrDefault(w => w.Id == window) is { Title: { IsKnown: true } t } ? t.Value : null;
            var cleared = marked && title is not null && !IsMarked(title);
            unmarked = cleared ? unmarked ?? DateTimeOffset.UtcNow : null;
            if (unmarked is { } since && (DateTimeOffset.UtcNow - since).TotalMilliseconds >= SaveRules.MarkMs)
                return new(new EvidenceItem(MarkGone, "the title's mark for unsaved changes went away"), null);
            var open = question is { Within: not null } ? written.Asking : now.Windows.Any(w => w.Id == window);
            closed = question is not null && !open ? closed ?? DateTimeOffset.UtcNow : null;
            if (closed is { } gone && (DateTimeOffset.UtcNow - gone).TotalMilliseconds >= SaveRules.MarkMs) return new(null, null);
            if (limit.Expired && question is not null) return new(null, null, !open ? Asked.Nothing : question.Within is null ? Asked.InItsOwnWindow : Asked.InTheDocuments);
            if (limit.Expired && written.Asking) return new(null, Asks, Asked.InTheDocuments);
            if (limit.Expired)
                return new(null, title is not null && IsMarked(title)
                    ? "Not saved, as far as can be seen: the window's title still marks unsaved changes."
                    : $"No write of the window's file was seen{(written.Complete ? "" : $" ({written.Reason})")}. The app may have had nothing new to save; looking at its window again will not tell more.");
            await Task.Delay(SaveRules.PollMs, ct).ConfigureAwait(false);
        }
    }

    /// <summary>One look, for a batch that answered a dialog: the document its app now shows, if it was written since.</summary>
    public static async Task<EvidenceItem?> AnsweredAsync(IDocumentFiles files, WindowInventory before, WindowInventory after, int processId, DateTimeOffset sentAt, Deadline deadline, CancellationToken ct) =>
        (await WrittenAsync(files, Titles(before, after, processId), processId, sentAt, deadline, ct).ConfigureAwait(false)).Proof;

    private static async Task<(EvidenceItem? Proof, DocumentWrites Written)> WrittenAsync(IDocumentFiles files, List<string> titles, int processId, DateTimeOffset sentAt, Deadline deadline, CancellationToken ct)
    {
        var written = await files.WrittenAsync(processId, titles, DateTimeOffset.UtcNow - sentAt, deadline, ct).ConfigureAwait(false);
        // Ages are of the moment of the answer, by the clock over there: only the two durations are compared.
        var elapsed = DateTimeOffset.UtcNow - sentAt;
        return written.Files is [var file, ..]
            ? (new EvidenceItem(FileWritten, $"{file.Path} was written {Math.Max(0, (int)(elapsed - file.Age).TotalMilliseconds)} ms after this step"), written)
            : (null, written);
    }

    /// <summary>The titles of one app's windows: a save can rename the document's window, and answering a dialog closes one.</summary>
    private static List<string> Titles(WindowInventory before, WindowInventory now, int processId) =>
        [.. now.Windows.Concat(before.Windows).Where(w => w.ProcessId == processId && w.Title.IsKnown && w.Title.Value is { Length: > 0 }).Select(w => w.Title.Value!).Distinct()];
}
