using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>The clipboard's text as one read found it.</summary>
internal sealed record ClipboardText(Evidence<string> Text, string Route, RefusalCode? Refusal = null, string? Hint = null);

/// <summary>
/// Clipboard text over the generated ladders (window-vocabulary.yaml <c>clipboard</c>): the first route whose requirements
/// hold and that applies here runs; a write is read back through the read ladder and is verified only when the read
/// returns the written text (clipboard.rules). Effects are checked first: reading the clipboard can expose what another
/// app or the user put there (clipboard_read).
/// </summary>
internal static class ClipboardOperations
{
    public static async ValueTask<ClipboardText> ReadAsync(WindowSystem system, IWindowSystem? windows, Effect allowed, Deadline deadline, CancellationToken ct = default)
    {
        const string route = "clipboard.read_text";
        if (Refusal(WindowSubject.ClipboardReadText, allowed, windows, route) is { } refused) return new(Evidence<string>.Absent(refused.Hint), route, refused.Refusal, refused.Hint);
        foreach (var rung in WindowCatalog.Ladder(WindowSubject.ClipboardReadText, system))
        {
            if (rung.Unsupported != UnsupportedCause.None) return new(Evidence<string>.Absent("unsupported"), route, RefusalCode.ActionUnsupported, "This window system offers no clipboard to this helper.");
            if (rung.Route is null || rung.Requires.Any(r => !windows!.Requirements.Contains(r))) continue;
            var read = await windows!.ReadClipboardAsync(rung.Route, deadline, ct).ConfigureAwait(false);
            switch (read.Attempt.Kind)
            {
                case WindowAttemptKind.NotApplicable: continue;
                case WindowAttemptKind.Refused: return new(Evidence<string>.Absent(read.Attempt.Detail), $"{route}:{rung.Route}", read.Attempt.Refusal ?? RefusalCode.ActionUnsupported, read.Attempt.Detail);
                default: return new(read.Text, $"{route}:{rung.Route}");
            }
        }
        return new(Evidence<string>.Absent("no route"), route, NoRoute(WindowSubject.ClipboardReadText, system, windows), Missing(WindowSubject.ClipboardReadText, system, windows));
    }

    public static async ValueTask<Outcome> WriteAsync(WindowSystem system, IWindowSystem? windows, string text, Effect allowed, Deadline deadline, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        const string route = "clipboard.write_text";
        if (Refusal(WindowSubject.ClipboardWriteText, allowed, windows, route) is { } refused) return refused;
        foreach (var rung in WindowCatalog.Ladder(WindowSubject.ClipboardWriteText, system))
        {
            if (rung.Unsupported != UnsupportedCause.None) return Outcome.Refused(RefusalCode.ActionUnsupported, route, "This window system offers no clipboard to this helper.");
            if (rung.Route is null || rung.Requires.Any(r => !windows!.Requirements.Contains(r))) continue;
            var rungRoute = $"{route}:{rung.Route}";
            var sent = await windows!.WriteClipboardAsync(rung.Route, text, deadline, ct).ConfigureAwait(false);
            switch (sent.Kind)
            {
                case WindowAttemptKind.NotApplicable: continue;
                case WindowAttemptKind.Refused: return Outcome.Refused(sent.Refusal ?? RefusalCode.ActionUnsupported, rungRoute, sent.Detail);
                case WindowAttemptKind.Uncertain: return Outcome.Uncertain(rungRoute, sent.Detail);
            }
            // The read-back: through the read ladder; reading what we just wrote exposes nothing new, so no clipboard_read check.
            var back = await ReadAsync(system, windows, allowed | Effect.ClipboardRead, deadline, ct).ConfigureAwait(false);
            if (back.Text.IsKnown && back.Text.Value == text)
                return new Outcome(Delivery.DeliveredVerified, ActionEffect.Confirmed, rungRoute, [new("readback", $"the clipboard holds the {TextUnits.CodePoints(text)} written code points")]);
            return back.Text.IsKnown
                ? new Outcome(Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop, rungRoute, [], Hint: "The clipboard holds other text: another app may have taken it.")
                : new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, rungRoute, [], Hint: $"The clipboard could not be read back ({back.Text.Reason}).");
        }
        return Outcome.Refused(NoRoute(WindowSubject.ClipboardWriteText, system, windows), route, Missing(WindowSubject.ClipboardWriteText, system, windows));
    }

    private static Outcome? Refusal(WindowSubject subject, Effect allowed, IWindowSystem? windows, string route)
    {
        var effects = WindowCatalog.Effects(subject);
        if ((effects & ~allowed) != 0) return Outcome.Refused(RefusalCode.PolicyDenied, route, $"needs {effects}; allowed: {allowed}");
        return windows is null ? Outcome.Refused(RefusalCode.ActionUnsupported, route, "No window system backend.") : null;
    }

    /// <summary>
    /// The refusal when no rung ran: clipboard_shared where only the window station is missing (a Windows desktop unit in
    /// the user's window station: private_session_clipboard), action_unsupported otherwise.
    /// </summary>
    private static RefusalCode NoRoute(WindowSubject subject, WindowSystem system, IWindowSystem? windows) =>
        windows is not null && !windows.Requirements.Contains(WindowRequirements.WindowStationPrivate)
        && WindowCatalog.Ladder(subject, system).Any(r => r.Requires.Contains(WindowRequirements.WindowStationPrivate))
            ? RefusalCode.ClipboardShared
            : RefusalCode.ActionUnsupported;

    /// <summary>Why no rung ran: the requirements none of the rungs had (clipboard_shared for a window station that is not the session's own).</summary>
    private static string Missing(WindowSubject subject, WindowSystem system, IWindowSystem? windows) =>
        "No clipboard route applies here; missing: " + string.Join(", ", WindowCatalog.Ladder(subject, system)
            .SelectMany(r => r.Requires).Where(r => windows is null || !windows.Requirements.Contains(r)).Distinct());
}
