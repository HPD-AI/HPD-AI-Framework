using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>How a wait ended. <see cref="Matched"/> is the ref of the window or element that satisfied it.</summary>
internal sealed record WaitResult(bool Satisfied, string? Matched, WindowId? Window, string Detail, RefusalCode? Refusal = null, string? Note = null);

/// <summary>
/// Waits for a condition (Act.Proposal.md section 5.8), the same for Act's wait step and Observe's wait action. The
/// condition is re-read when the session's change feed signals and at least every <see cref="ActRules.WaitPollMs"/>
/// for apps that emit nothing; it must hold on <see cref="ActRules.WaitStableSamples"/> reads in a row, so a flicker
/// does not satisfy it. A read that cannot tell (an app that did not answer, a cut-short walk asked to prove absence)
/// counts as not holding, never as holding.
/// </summary>
internal static class WaitEngine
{
    /// <summary>Checks the condition's shape before anything runs.</summary>
    public static ComputerError? Validate(WaitCondition? until, int? timeoutMs, RefTable refs)
    {
        if (until is null) return new("invalid_argument", "wait needs an until condition: one of window, element, ref, text, or settle: true to wait for changes to stop.");
        var given = (until.Window is not null ? 1 : 0) + (until.Element is not null ? 1 : 0) + (until.Ref is not null ? 1 : 0) + (until.Text is not null ? 1 : 0) + (until.Settle ? 1 : 0);
        if (given != 1) return new("invalid_argument", $"until needs exactly one of window, element, ref, text or settle ({given} given).");
        if (timeoutMs is not null && until.TimeoutMs is not null && timeoutMs != until.TimeoutMs) return new("invalid_argument", "timeoutMs is given twice, with different values.");
        if ((timeoutMs ?? until.TimeoutMs) is < 1 or > ActRules.WaitMaxTimeoutMs) return new("invalid_argument", $"timeoutMs must be 1 to {ActRules.WaitMaxTimeoutMs}.");
        if (until.Window is { TitleContains: not { Length: > 0 } }) return new("invalid_argument", "window needs titleContains.");
        if (until.Text is { Contains: not { Length: > 0 } }) return new("invalid_argument", "text needs contains.");
        if (until.Element is { } element && ActTargets.Parse(element.Find, refs, out _) is { } bad) return bad;
        if (until.Ref is { } r)
        {
            var found = refs.LookUp(r.Ref, out _);
            if (found == RefLookup.Unknown) return new("unknown_ref", $"'{r.Ref}' is not an element ref of this session.");
            if (found == RefLookup.Expired) return new("stale_element", RefTable.ExpiredMessage(r.Ref), "Observe again for a current ref.");
            if (r.State is null && r.ValueContains is null) return new("invalid_argument", "ref needs a state or valueContains.");
            if (r.State is { } st && !StateInfo.TryParse(st, out _)) return new("invalid_argument", $"'{st}' is not a state.");
        }
        return null;
    }

    public static TimeSpan Timeout(WaitCondition until, int? timeoutMs) => TimeSpan.FromMilliseconds(timeoutMs ?? until.TimeoutMs ?? ActRules.WaitDefaultTimeoutMs);

    /// <param name="window">The window text and element conditions read: the batch's current window, or Observe's.</param>
    /// <param name="baseline">When the input a settle wait follows was sent: changes since then count.</param>
    public static async Task<WaitResult> RunAsync(IAccessibilityBackend a11y, RefTable refs, WaitCondition until, WindowId? window,
        DateTimeOffset baseline, ChangeFeed? feed, TimeSpan timeout, Deadline outer, CancellationToken ct)
    {
        var deadline = Deadline.After(timeout < outer.Remaining ? timeout : outer.Remaining);
        if (until.Settle) return await SettleAsync(feed, baseline, deadline, ct).ConfigureAwait(false);
        if ((until.Element is not null || until.Text is not null) && window is null)
            return new(false, null, null, "no window to read", RefusalCode.WindowChanged, "Name the window (or start the batch in one) for element and text waits.");

        ParsedQuery? query = null;
        if (until.Element is { } element) ActTargets.Parse(element.Find, refs, out query);
        var stable = 0;
        Probe last = default;
        while (true)
        {
            // Each read gets what is left of the wait, so a hung app ends the wait instead of outlasting it.
            var probe = await ProbeAsync(a11y, refs, until, query, window, deadline, ct).ConfigureAwait(false);
            if (probe.Holds == true)
            {
                if (++stable >= ActRules.WaitStableSamples)
                    return new(true, probe.Matched, probe.Window, probe.Detail ?? "holds");
            }
            else stable = 0;
            last = probe;
            if (deadline.Expired)
                return new(false, null, null, last.Detail ?? "not satisfied", RefusalCode.WaitTimeout,
                    $"Not satisfied after {timeout.TotalMilliseconds:0} ms ({last.Detail ?? "the condition did not hold"}).");
            await ActTargets.Pause(feed, ct).ConfigureAwait(false);
        }
    }

    private readonly record struct Probe(bool? Holds, string? Matched, WindowId? Window, string? Detail);

    private static async Task<Probe> ProbeAsync(IAccessibilityBackend a11y, RefTable refs, WaitCondition until, ParsedQuery? query, WindowId? window, Deadline deadline, CancellationToken ct)
    {
        if (until.Window is { } w)
        {
            var inventory = await a11y.ListWindowsAsync(deadline, ct).ConfigureAwait(false);
            var hit = inventory.Windows.FirstOrDefault(x => x.Title.IsKnown && x.Title.Value!.Contains(w.TitleContains, StringComparison.OrdinalIgnoreCase));
            if (!w.Gone)
                return hit is null
                    ? new(false, null, null, $"no window titled like \"{w.TitleContains}\"")
                    : new(true, refs.Window(hit.Id), hit.Id, $"window \"{hit.Title.Value}\"");
            if (hit is not null) return new(false, null, null, $"window \"{hit.Title.Value}\" still open");
            // Gone is proven only by a complete listing: an app that did not answer may still show it.
            return inventory.Complete ? new(true, null, null, $"no window titled like \"{w.TitleContains}\"") : new(null, null, null, "the window listing was incomplete");
        }
        if (until.Element is { } e)
        {
            var match = await ActTargets.SearchAsync(a11y, window!.Value, query!, deadline, ct).ConfigureAwait(false);
            if (!e.Gone)
            {
                if (match.Node is { } node) return new(true, refs.Element(node.Identity), window, $"{RoleInfo.Token(node.Role.Role)} \"{node.Name.ValueOr("")}\"");
                return new(false, null, null, match.Ambiguous ? $"{match.Candidates.Count} elements match; add nth" : "no element matches");
            }
            if (match.Candidates.Count > 0) return new(false, null, null, $"{match.Candidates.Count} still match");
            return match.Complete ? new(true, null, window, "no element matches") : new(null, null, null, $"the search was cut short ({match.IncompleteReason})");
        }
        if (until.Ref is { } r)
        {
            if (!refs.TryElement(r.Ref, out var identity)) return new(null, null, null, $"{r.Ref} expired");
            var tree = await a11y.ReadTreeAsync(identity.Window, new TreeQuery(MaxNodes: 1, MaxDepth: 0, Properties: new HashSet<Property> { Property.Value }, Root: identity), deadline, ct).ConfigureAwait(false);
            if (tree.Nodes is not [var node, ..])
                return new(null, null, null, tree.IncompleteReason == TreeQuery.StaleRoot ? $"{r.Ref} is gone" : $"{r.Ref} could not be read ({tree.IncompleteReason})");
            var holds = true;
            var detail = new List<string>();
            if (r.State is { } token && StateInfo.TryParse(token, out var state))
            {
                if (node.States.Unknown.Contains(state)) return new(null, null, null, $"{token} unreadable");
                var present = node.States.Present.Contains(state);
                holds &= present != r.Absent;
                detail.Add((present ? "" : "not ") + token);
            }
            if (r.ValueContains is { } text)
            {
                var value = node.Properties.TryGetValue(Property.Value, out var v) ? v : Evidence<string>.Unknown("not read");
                if (!value.IsKnown) return new(null, null, null, $"value unreadable ({value.Reason})");
                holds &= value.Value!.Contains(text, StringComparison.OrdinalIgnoreCase);
                detail.Add($"value \"{TextUnits.Slice(value.Value, 0, 80)}\"");
            }
            return new(holds, holds ? r.Ref : null, identity.Window, string.Join(", ", detail));
        }
        // text
        var t = until.Text!;
        var walk = await a11y.ReadTreeAsync(window!.Value, new TreeQuery(MaxNodes: ProjectionRules.WalkMaxNodes, Properties: new HashSet<Property> { Property.Value }), deadline, ct).ConfigureAwait(false);
        var shown = walk.Nodes.FirstOrDefault(n => Has(n.Name, t.Contains) || Has(n.Description, t.Contains) || (ActTargets.Value(n) is { } v2 && v2.Contains(t.Contains, StringComparison.OrdinalIgnoreCase)));
        if (!t.Gone)
            return shown is null
                ? new(false, null, null, $"\"{t.Contains}\" not shown")
                : new(true, refs.Element(shown.Identity), window, $"shown by {RoleInfo.Token(shown.Role.Role)} \"{shown.Name.ValueOr("")}\"");
        if (shown is not null) return new(false, null, null, $"\"{t.Contains}\" still shown");
        return walk.Complete ? new(true, null, window, $"\"{t.Contains}\" not shown") : new(null, null, null, $"the walk was cut short ({walk.IncompleteReason})");
    }

    /// <summary>A change after the baseline, then quiet; nothing changing at all fails, still changing at the deadline passes with a note.</summary>
    private static async Task<WaitResult> SettleAsync(ChangeFeed? feed, DateTimeOffset baseline, Deadline deadline, CancellationToken ct)
    {
        if (feed is null)
            return new(false, null, null, "no change events", RefusalCode.ActionUnsupported,
                "This desktop sends no change events, so settling cannot be seen; wait for a window, element, ref or text instead.");
        var quiet = TimeSpan.FromMilliseconds(ActRules.WaitSettleQuietMs);
        if (baseline == DateTimeOffset.MinValue // nothing was sent yet, so nothing can have been left undone
            && await feed.SettleAsync(baseline, Deadline.After(quiet < deadline.Remaining ? quiet : deadline.Remaining), quiet, ct).ConfigureAwait(false) != SettleResult.StillChanging)
            return new(true, null, null, $"quiet for {ActRules.WaitSettleQuietMs} ms", Note: "Nothing was sent before this wait, and nothing is changing.");
        var result = await feed.SettleAsync(baseline, deadline, quiet, ct).ConfigureAwait(false);
        return result switch
        {
            SettleResult.Settled => new(true, null, null, $"changed, then quiet for {ActRules.WaitSettleQuietMs} ms"),
            SettleResult.StillChanging when ActRules.SettleStillChangingPasses => new(true, null, null, "still changing at the timeout", Note: "The UI kept changing until the timeout; it may not be done."),
            SettleResult.NoChange when ActRules.SettleNoChangeFails => new(false, null, null, "nothing changed", RefusalCode.NoChange,
                "Nothing changed after the previous step: the steps after this one assume it did. Observe before going on."),
            _ => new(true, null, null, "settle ended"),
        };
    }

    private static bool Has(Evidence<string> e, string needle) => e.IsKnown && e.Value!.Contains(needle, StringComparison.OrdinalIgnoreCase);
}
