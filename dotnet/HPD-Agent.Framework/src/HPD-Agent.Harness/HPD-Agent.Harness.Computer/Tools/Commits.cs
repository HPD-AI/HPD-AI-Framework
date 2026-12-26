using System.Globalization;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// Whether the app took a value (physical-vocabulary.yaml <c>commit</c>). set_value ends the
/// edit with the field's own end-of-edit gesture from the generated <see cref="CommitRules"/> and reads the value back;
/// typed text is keystrokes and is judged later, when focus is seen to leave the field. A field in a window that shows
/// a web page gets no gesture (a key there can accept a suggestion) and stays unproven.
/// </summary>
internal static class Commits
{
    /// <summary>Ends the edit a set_value started and proves whether the value held. <paramref name="set"/> is the set_value's own outcome.</summary>
    public static async Task<Outcome> AfterSetValueAsync(IAccessibilityBackend a11y, IInputBackend? input, LiveElement field, string requested, Outcome set,
        Effect allowed, Deadline deadline, CancellationToken ct, bool again = false)
    {
        // Nothing sent (already so, or refused): there is no edit to end.
        if (set.Delivery == Delivery.NotDelivered || set.Effect != ActionEffect.Confirmed) return set;
        var id = field.Identity;
        var where = await LocateAsync(a11y, id, deadline, ct).ConfigureAwait(false);
        if (where is not { } place)
            return Unproven(set, "the field was not found in its window's walk, so it is not proven outside web content: nothing sent to end the edit");
        if (place.Node.States.Present.Contains(State.Secure)) return Unproven(set, "a secure field is never read back");
        // A value of several lines is in a field of several lines, whether its app says so or not.
        var variant = place.Node.Role is { Role: Role.TextBox, Variant: null } && requested.Contains('\n', StringComparison.Ordinal) ? "multiline" : place.Node.Role.Variant;
        if (CommitRules.For(place.Node.Role.Role, variant) is not { } rule) return set; // a slider, a checkbox: no edit to end
        if (place.ByWebPage)
            return Unproven(set, "the field is in a document or in a window with a web page: an end-of-edit key there can accept a suggestion, so none was sent");
        if (place.Stopped is { } stopped)
            return Unproven(set, $"the window was not read to its end ({stopped}), so it can hold a web page: no end-of-edit key was sent");
        if (CommitRules.Nudges(a11y.Platform, place.Node.Role.Role, variant))
            return input is null ? Unproven(set, "no key can be sent here to have the app notice the text") : await NudgeAsync(a11y, input, field, requested, set, allowed, deadline, ct).ConfigureAwait(false);
        if (rule.Gesture.Length == 0) return Unproven(set, rule.Reason);

        string? used = null;
        foreach (var step in rule.Gesture)
        {
            if (step.Action is { } action)
            {
                var done = await a11y.PerformAsync(field, new AccessibleActionRequest(action), deadline, CancellationToken.None).ConfigureAwait(false);
                if (done.Refusal == RefusalCode.ActionUnsupported) continue;
                if (done.Delivery == Delivery.NotDelivered) return Unproven(set, $"the {AccessibleActionInfo.Token(action)} that ends the edit was refused ({done.Hint})");
                used = AccessibleActionInfo.Token(action);
                break;
            }
            if (step.Key is { } key && input is not null)
            {
                // A key goes to the focused control: the field gets focus first (nothing is sent when it has it).
                var focus = await a11y.PerformAsync(field, new AccessibleActionRequest(AccessibleAction.Focus), deadline, CancellationToken.None).ConfigureAwait(false);
                if (focus.Delivery == Delivery.DeliveryUncertain || (focus.Effect == ActionEffect.Refused && focus.Refusal != RefusalCode.ActionUnsupported))
                    return Unproven(set, "the field could not be given focus for its end-of-edit key");
                if (focus.Effect != ActionEffect.Confirmed && !await HasKeyboardAsync(a11y, input, id, deadline, ct).ConfigureAwait(false))
                    return Unproven(set, "nothing shows that the field has the keyboard, so no end-of-edit key was sent");
                var sent = await input.SendAsync(new KeyChordInput([], key) { Field = id }, id.Window, allowed, deadline, CancellationToken.None).ConfigureAwait(false);
                if (sent.Delivery == Delivery.NotDelivered) continue;
                used = KeyInfo.Token(key);
                break;
            }
        }
        if (used is null) return Unproven(set, "no end-of-edit gesture could be sent here");

        await Task.Delay(CommitRules.SettleMs, ct).ConfigureAwait(false);
        var now = await ValueAsync(a11y, field, deadline, ct).ConfigureAwait(false);
        var route = $"{set.Route}+commit:{used}";
        if (!now.IsKnown) return Unproven(set with { Route = route }, $"the value could not be read after {used} ({now.Reason})");
        if (used == KeyInfo.Token(Key.Tab) && now.Value!.Contains('\t', StringComparison.Ordinal) && !requested.Contains('\t', StringComparison.Ordinal))
        {
            // Tab was text here, and may have replaced what was set.
            var back = await a11y.PerformAsync(field, new AccessibleActionRequest(AccessibleAction.SetValue, requested), deadline, CancellationToken.None).ConfigureAwait(false);
            if (back.Effect == ActionEffect.Confirmed) return Unproven(set, "the field takes a tab as text, so there is no key that ends its edit; the value was set once more");
        }
        if (Kept(now.Value!, requested))
            return set with { Route = route, Committed = CommitState.Committed, Evidence = [.. set.Evidence, new("commit_readback", Same(now.Value!, requested) ? $"the value held after {used}" : $"after {used} the field shows it as \"{now.Value}\"")] };
        // An app still filling its fields for a new selection writes over what was set: the second time it is done with that.
        if (!again && await a11y.PerformAsync(field, new AccessibleActionRequest(AccessibleAction.SetValue, requested), deadline, CancellationToken.None).ConfigureAwait(false) is { Effect: ActionEffect.Confirmed } once
            && once.Delivery != Delivery.NotDelivered)
            return await AfterSetValueAsync(a11y, input, field, requested, once, allowed, deadline, ct, again: true).ConfigureAwait(false);
        return set with
            {
                Route = route, Committed = CommitState.NotCommitted, Effect = ActionEffect.SuspectedNoop,
                Evidence = [.. set.Evidence, new("commit_readback", $"after {used} the field shows \"{TextUnits.Slice(now.Value!, 0, 200)}\"")],
                Hint = $"The app did not keep the value: after {used} the field shows \"{TextUnits.Slice(now.Value!, 0, 200)}\". Type the value or pick it from the field's own list.",
            };
    }

    /// <summary>
    /// Types something and takes it back at the start of the text (<see cref="CommitRules.Nudge"/>): only typing tells the
    /// app that its document changed. Then the caret goes to the end, where setting the text leaves it.
    /// </summary>
    private static async Task<Outcome> NudgeAsync(IAccessibilityBackend a11y, IInputBackend input, LiveElement field, string requested, Outcome set, Effect allowed, Deadline deadline, CancellationToken ct)
    {
        const string Unheard = "the text is set, but the app may not count it as an edit (nothing to undo or save)";
        var focus = await a11y.PerformAsync(field, new AccessibleActionRequest(AccessibleAction.Focus), deadline, CancellationToken.None).ConfigureAwait(false);
        if (focus.Effect != ActionEffect.Confirmed && !await HasKeyboardAsync(a11y, input, field.Identity, deadline, ct).ConfigureAwait(false))
            return Unproven(set, $"{Unheard}: nothing shows that the field has the keyboard");
        // A selection would be typed over.
        if ((await TextOperations.SetCaretAsync(a11y, field, 0, deadline, CancellationToken.None).ConfigureAwait(false)).Effect != ActionEffect.Confirmed)
            return Unproven(set, $"{Unheard}: the caret could not be placed");
        foreach (var key in CommitRules.Nudge)
            if ((await input.SendAsync(new KeyChordInput([], key) { Field = field.Identity }, field.Identity.Window, allowed, deadline, CancellationToken.None).ConfigureAwait(false)).Delivery == Delivery.NotDelivered && key == CommitRules.Nudge[0])
                return Unproven(set, $"{Unheard}: no key could be sent");
        await Task.Delay(CommitRules.SettleMs, ct).ConfigureAwait(false);
        var now = await ValueAsync(a11y, field, deadline, ct).ConfigureAwait(false);
        await TextOperations.SetCaretAsync(a11y, field, TextUnits.CodePoints(requested), deadline, CancellationToken.None).ConfigureAwait(false);
        var typed = string.Join(", ", CommitRules.Nudge.Select(KeyInfo.Token));
        var route = $"{set.Route}+commit:{typed}";
        return !now.IsKnown ? Unproven(set with { Route = route }, $"the text could not be read after {typed} ({now.Reason})")
            : Same(now.Value!, requested) ? set with { Route = route, Committed = CommitState.Committed, Evidence = [.. set.Evidence, new("commit_readback", $"the app took {typed} as an edit and the text is as set")] }
            : set with { Route = route, Committed = CommitState.NotCommitted, Effect = ActionEffect.Partial, Evidence = [.. set.Evidence, new("commit_readback", $"after {typed} the field shows \"{TextUnits.Slice(now.Value!, 0, 200)}\"")], Hint = "The text is not as it was set. Read it and correct it by typing." };
    }

    private static async Task<bool> HasKeyboardAsync(IAccessibilityBackend a11y, IInputBackend input, ElementIdentity id, Deadline deadline, CancellationToken ct)
    {
        var held = await a11y.FocusedAsync(deadline, ct).ConfigureAwait(false);
        return held.IsKnown && (held.Value!.Identity.Key == id.Key || await KeyboardFocus.HoldsAsync(a11y, id, held.Value.Identity, deadline).ConfigureAwait(false))
            || await KeyboardFocus.ProvenAsync(a11y, input, id, deadline).ConfigureAwait(false);
    }

    /// <summary>For typed text, once focus has left the field: committed if the value held, not_committed if it changed.</summary>
    public static async Task<CommitState?> AfterFocusLeftAsync(IAccessibilityBackend a11y, ElementIdentity field, string expected, Deadline deadline, CancellationToken ct)
    {
        var live = await a11y.ResolveAsync(field, deadline, ct).ConfigureAwait(false);
        if (!live.IsKnown) return null;
        var now = await ValueAsync(a11y, live.Value!, deadline, ct).ConfigureAwait(false);
        return now.IsKnown ? Kept(now.Value!, expected) ? CommitState.Committed : CommitState.NotCommitted : null;
    }

    /// <summary>
    /// For text typed into a cell's editor, once focus has left the cell: committed when the cell reads differently than while
    /// it was edited (a formula shows its result, so the typed text is not looked for). Unchanged proves nothing.
    /// </summary>
    public static async Task<CommitState?> AfterEditorClosedAsync(IAccessibilityBackend a11y, ElementIdentity cell, string before, Deadline deadline, CancellationToken ct)
    {
        var live = await a11y.ResolveAsync(cell, deadline, ct).ConfigureAwait(false);
        if (!live.IsKnown) return null;
        var tries = 0;
        for (var until = DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(CommitRules.SettleMs); ; await Task.Delay(Readback.Pause(tries++), ct).ConfigureAwait(false))
        {
            var now = await ValueAsync(a11y, live.Value!, deadline, ct).ConfigureAwait(false);
            if (now.IsKnown && !Same(now.Value!, before)) return CommitState.Committed;
            if (!now.IsKnown || DateTimeOffset.UtcNow >= until || deadline.Expired) return null;
        }
    }

    public static async Task<Evidence<string>> ValueAsync(IAccessibilityBackend a11y, LiveElement field, Deadline deadline, CancellationToken ct) =>
        (await a11y.ReadPropertiesAsync(field, [Property.Value], deadline, ct).ConfigureAwait(false)).TryGetValue(Property.Value, out var v) ? v : Evidence<string>.Unknown("not read");

    private sealed record Place(ObservedNode Node, bool ByWebPage, string? Stopped);

    /// <summary>The field in its window's walk, and whether a key there could reach a web page's or an address bar's suggestions. Null when the walk did not reach it.</summary>
    private static async Task<Place?> LocateAsync(IAccessibilityBackend a11y, ElementIdentity id, Deadline deadline, CancellationToken ct)
    {
        var tree = await a11y.ReadTreeAsync(id.Window, new TreeQuery(MaxNodes: ProjectionRules.WalkMaxNodes), deadline, ct).ConfigureAwait(false);
        var key = id.Key;
        var index = -1;
        for (var i = 0; i < tree.Nodes.Count; i++)
            if (tree.Nodes[i].Identity.Key == key) { index = i; break; }
        if (index < 0) return null;
        return new Place(tree.Nodes[index], ByWebPage(tree.Nodes, index), !tree.Complete && tree.IncompleteReason is "max_nodes" or "deadline" ? tree.IncompleteReason : null);
    }

    internal static bool ByWebPage(IReadOnlyList<ObservedNode> nodes, int index)
    {
        if (nodes.Any(n => CommitRules.NoGestureBeside.Contains(n.Role.Role))) return true;
        for (var p = nodes[index].Parent; p is { } k && k >= 0 && k < nodes.Count; p = nodes[k].Parent)
            if (CommitRules.NoGestureInside.Contains(nodes[k].Role.Role)) return true;
        return false;
    }

    private static Outcome Unproven(Outcome set, string why) =>
        set with { Committed = CommitState.Unproven, Evidence = [.. set.Evidence, new("commit", why)] };

    /// <summary>The same value: numbers compare as numbers (a slider reads 60 for "60.0"), text as text.</summary>
    internal static bool Same(string actual, string wanted) =>
        double.TryParse(actual, NumberStyles.Float, CultureInfo.InvariantCulture, out var a) && double.TryParse(wanted, NumberStyles.Float, CultureInfo.InvariantCulture, out var w)
            ? Math.Abs(a - w) < 1e-9
            : actual == wanted;

    /// <summary>The value as the field writes it: with its unit or another sign for the one given, or rounded to the decimals it shows.</summary>
    internal static bool Kept(string shown, string wanted)
    {
        if (Same(shown, wanted)) return true;
        if (Measure(shown) is not { } s || Measure(wanted) is not { } w) return false;
        if (w.Unit.Length > 0 && s.Unit != w.Unit)
        {
            // The app's own unit: what was asked for, in the unit the field shows.
            if (CommitRules.Unit(w.Unit) is not { } from || CommitRules.Unit(s.Unit) is not { } to || from.Kind != to.Kind) return false;
            w.Number *= from.Size / to.Size;
        }
        var rounded = Math.Abs(s.Number - w.Number) <= 0.5 * Math.Pow(10, -s.Decimals) + 1e-9;
        return rounded && (s.Number != 0 || w.Number == 0); // 0 for 0.4 is as well a field that went back to nothing
    }

    /// <summary>The seconds of 1:30 or 00:01:30; null for anything else.</summary>
    private static double? Clock(string text)
    {
        var parts = text.Split(':');
        if (parts.Length is not (2 or 3)) return null;
        double sum = 0;
        foreach (var part in parts)
        {
            if (!double.TryParse(part, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n)) return null;
            sum = (sum * 60) + n;
        }
        return sum;
    }

    private static (double Number, int Decimals, string Unit)? Measure(string value)
    {
        var text = value.Trim();
        if (Clock(text) is { } seconds) return (seconds, 0, CommitRules.ClockUnit);
        var end = text.AsSpan().IndexOfAnyExcept("+-.0123456789") is var i and >= 0 ? i : text.Length;
        if (!double.TryParse(text.AsSpan(0, end), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return null;
        var unit = text[end..].Trim().ToLowerInvariant().Replace("''", "\"", StringComparison.Ordinal).Replace('″', '"').Replace('”', '"').Replace('′', '\'').Replace('’', '\'');
        if (unit.Any(char.IsDigit)) return null; // a date, a time, a sentence
        return (number, text.AsSpan(0, end).IndexOf('.') is var dot and >= 0 ? end - dot - 1 : 0, unit);
    }
}
