using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// Chooses an option by its name on what holds it: a dropdown, a menu button that opens a list, a list
/// (physical-vocabulary.yaml <c>act.choices</c>). The list is opened only when the option is not in the tree without that,
/// and the dropdown showing the option is what proves the choice, since the option is usually gone by then.
/// </summary>
internal static class Choices
{
    private const string Route = "select:option";
    private static readonly HashSet<State> Opens = [State.HasPopup, State.Expanded, State.Collapsed];

    /// <summary>Whether an element opens a list to choose from: a list, a tree or a row of tabs is one already.</summary>
    public static bool IsDropdown(ObservedNode node) =>
        node.Role.Role is Role.ComboBox or Role.MenuButton || node.Role.Role == Role.Button && node.States.Present.Overlaps(Opens);

    public static async Task<Outcome> SelectAsync(IAccessibilityBackend a11y, IInputBackend? input, LiveElement live, ObservedNode holder, string wanted, Effect allowed, Deadline deadline, CancellationToken ct)
    {
        // The button drawn in a hidden dropdown's place opens the list; the field beside it, if there is one, shows the choice.
        var stand = await StandIns.ForAsync(a11y, holder, deadline, ct).ConfigureAwait(false);
        if (stand is not null && stand.Button.Identity.Key != holder.Identity.Key)
        {
            var button = await a11y.ResolveAsync(stand.Button.Identity, deadline, ct).ConfigureAwait(false);
            if (!button.IsKnown) return Outcome.Refused(RefusalCode.StaleElement, Route, $"The button that opens the list could not be found again ({button.Reason}).");
            (live, holder) = (button.Value!, stand.Button);
        }
        var shower = stand is null ? holder : stand.Field;
        var id = holder.Identity;
        wanted = wanted.Trim();
        if (holder.States.Present.Contains(State.Disabled)) return Outcome.Refused(RefusalCode.ElementDisabled, Route);
        var dropdown = stand is not null || IsDropdown(holder);
        var before = await ShownAsync(a11y, shower, deadline, ct).ConfigureAwait(false);
        if (dropdown && before.Any(s => s == wanted))
            return new Outcome(Delivery.NotDelivered, ActionEffect.Confirmed, Route, [new("value_readback", $"already {wanted}")]);

        var rows = await RowsAsync(a11y, id.Window, id, ChoiceRules.OptionRoles, deadline, ct).ConfigureAwait(false);
        var option = Pick(rows, wanted, out var several);
        var opened = false;
        WindowId? popup = null;
        if (option is null && !several && dropdown)
        {
            // Only what appears once the list is open counts where it is not under the dropdown itself.
            var there = (await RowsAsync(a11y, id.Window, null, ChoiceRules.PopupRoles, deadline, ct).ConfigureAwait(false)).Select(r => r.Identity.Key).ToHashSet();
            var windows = (await a11y.ListWindowsAsync(deadline, ct).ConfigureAwait(false)).Windows.Select(w => w.Id).ToHashSet();
            if (!holder.States.Present.Contains(State.Expanded))
            {
                if (await OpenAsync(a11y, live, deadline).ConfigureAwait(false) is { } refused) return refused;
                opened = true;
            }
            await UntilAsync(async () =>
            {
                List<ObservedNode> seen = [.. await RowsAsync(a11y, id.Window, id, ChoiceRules.OptionRoles, deadline, ct).ConfigureAwait(false)];
                // A list that was open before the step is found by what is in the window, without a "before" to compare with.
                seen.AddRange((await RowsAsync(a11y, id.Window, null, ChoiceRules.PopupRoles, deadline, ct).ConfigureAwait(false)).Where(r => !opened || !there.Contains(r.Identity.Key)));
                foreach (var w in (await a11y.ListWindowsAsync(deadline, ct).ConfigureAwait(false)).Windows)
                    if (!windows.Contains(w.Id) && await RowsAsync(a11y, w.Id, null, ChoiceRules.OptionRoles, deadline, ct).ConfigureAwait(false) is { Count: > 0 } own)
                    {
                        popup = w.Id;
                        seen.AddRange(own);
                    }
                rows = [.. seen.DistinctBy(r => r.Identity.Key)];
                option = Pick(rows, wanted, out several);
                return option is not null || several;
            }, deadline, ct).ConfigureAwait(false);
        }
        if (option is null)
        {
            if (opened) await CloseAsync(a11y, input, id, popup, allowed, deadline, ct).ConfigureAwait(false);
            if (several) return Outcome.Refused(RefusalCode.AmbiguousTarget, Route, $"It has several options named \"{wanted}\"; nothing chosen. Select one by its own ref.");
            var names = rows.Select(NameOf).Where(n => n.Length > 0).Distinct().ToList();
            return Outcome.Refused(RefusalCode.OptionNotFound, Route, names.Count == 0
                ? $"No options could be read in it{(opened ? ", also once it was open" : "")}; nothing chosen."
                : $"It has no option named \"{wanted}\"; nothing chosen. It has: {string.Join(", ", names.Take(ChoiceRules.NamesShown).Select(n => $"\"{TextUnits.Slice(n, 0, 80)}\""))}{(names.Count > ChoiceRules.NamesShown ? $" and {names.Count - ChoiceRules.NamesShown} more" : "")}.");
        }

        var name = NameOf(option);
        var inPopup = option.Identity.Window == popup;
        if (inPopup && option.States.Present.Contains(State.Selected))
        {
            await CloseAsync(a11y, input, id, popup, allowed, deadline, ct).ConfigureAwait(false);
            return new Outcome(Delivery.DeliveredVerified, ActionEffect.Confirmed, Route, [new("state_readback", $"already {name}; its list was opened to see that, and closed")]);
        }
        var chosen = await ChooseAsync(a11y, input, option, inPopup, allowed, deadline, ct).ConfigureAwait(false);
        if (chosen.Delivery is Delivery.NotDelivered or Delivery.DeliveryUncertain && chosen.Effect != ActionEffect.Confirmed)
        {
            if (opened && chosen.Delivery == Delivery.NotDelivered) await CloseAsync(a11y, input, id, popup, allowed, deadline, ct).ConfigureAwait(false);
            return chosen;
        }
        if (!dropdown) return chosen;

        // Nothing shows the choice while the list is closed.
        if (inPopup && shower is null)
            return await ReopenAsync(a11y, input, live, id, popup!.Value, name, chosen, allowed, deadline, ct).ConfigureAwait(false);

        IReadOnlyList<string> now = [];
        // A label of its own may only contain the option ("City: Lisbon"): it proves the choice when it did not before.
        async Task<bool> ShowsAsync() => await UntilAsync(async () =>
        {
            now = await ShownAsync(a11y, shower, deadline, ct).ConfigureAwait(false);
            return now.Contains(name) || now.Any(s => s.Contains(name, StringComparison.Ordinal)) && !before.Any(s => s.Contains(name, StringComparison.Ordinal));
        }, deadline, ct).ConfigureAwait(false);
        var shows = await ShowsAsync().ConfigureAwait(false);
        // A list the page draws can mark the option selected and not tell the page, which waits for a click: then it is pressed.
        if (!shows && now.SequenceEqual(before) && await a11y.ResolveAsync(option.Identity, deadline, ct).ConfigureAwait(false) is { IsKnown: true } still)
        {
            var pressed = await a11y.PerformAsync(still.Value!, new AccessibleActionRequest(AccessibleAction.Press), deadline, CancellationToken.None).ConfigureAwait(false);
            if (pressed.Delivery == Delivery.DeliveryUncertain) return pressed;
            if (pressed.Effect != ActionEffect.Refused)
            {
                chosen = pressed with { Route = $"{chosen.Route}+{pressed.Route}" };
                shows = await ShowsAsync().ConfigureAwait(false);
            }
        }
        if (await NodeAsync(a11y, id, deadline, ct).ConfigureAwait(false) is { } after && after.States.Present.Contains(State.Expanded) && !holder.States.Present.Contains(State.Expanded))
            await CloseAsync(a11y, input, id, popup, allowed, deadline, ct).ConfigureAwait(false);
        if (shows)
            return chosen with { Delivery = Delivery.DeliveredVerified, Effect = ActionEffect.Confirmed, Evidence = [new("value_readback", $"it shows \"{TextUnits.Slice(now.First(s => s.Contains(name, StringComparison.Ordinal)), 0, 200)}\"")], Hint = null };
        if (now.Count == 0) return chosen;
        var shown = $"it shows \"{TextUnits.Slice(string.Join("\", \"", now), 0, 200)}\"";
        return now.SequenceEqual(before)
            ? chosen with { Effect = ActionEffect.SuspectedNoop, Evidence = [new("value_readback", shown)], Hint = $"\"{name}\" was selected in the list, but the dropdown looks as before; observe before retrying." }
            : chosen with { Effect = ActionEffect.Unverifiable, Evidence = [new("value_readback", shown)], Hint = $"\"{name}\" was selected in the list, and the dropdown changed to something without that name; check that it is right." };
    }

    /// <summary>An option's name without the mark its list puts before it.</summary>
    private static string NameOf(ObservedNode option) =>
        option.Name.ValueOr("").Trim() is { Length: > 2 } n && ChoiceRules.ListMarks.Contains(n[0]) && char.IsWhiteSpace(n[1]) ? n[2..].Trim() : option.Name.ValueOr("").Trim();

    /// <summary>The option of that name: an exact one, else the only one that differs in case.</summary>
    internal static ObservedNode? Pick(IReadOnlyList<ObservedNode> rows, string wanted, out bool several)
    {
        foreach (var how in new[] { StringComparison.Ordinal, StringComparison.OrdinalIgnoreCase })
        {
            var hits = rows.Where(r => string.Equals(NameOf(r), wanted, how) || string.Equals(r.Name.ValueOr("").Trim(), wanted, how)).ToList();
            // A list item and the cell or row in it are one option: the outer one comes first.
            several = hits.Count > 1 && hits.Count(h => h.Role.Role == hits[0].Role.Role) > 1;
            if (hits.Count > 0) return several ? null : hits[0];
        }
        several = false;
        return null;
    }

    private static async Task<Outcome> ChooseAsync(IAccessibilityBackend a11y, IInputBackend? input, ObservedNode option, bool inPopup, Effect allowed, Deadline deadline, CancellationToken ct)
    {
        var live = await a11y.ResolveAsync(option.Identity, deadline, ct).ConfigureAwait(false);
        if (!live.IsKnown) return Outcome.Refused(RefusalCode.StaleElement, Route, $"The option could not be found again ({live.Reason}).");
        // In a list of its own window a cell or row that is only marked selected is not the choice yet.
        if (inPopup && option.Role.Role is Role.Cell or Role.Row)
            return await a11y.PerformAsync(live.Value!, new AccessibleActionRequest(AccessibleAction.Press), deadline, CancellationToken.None).ConfigureAwait(false);
        var selected = await a11y.PerformAsync(live.Value!, new AccessibleActionRequest(AccessibleAction.Select), deadline, CancellationToken.None).ConfigureAwait(false);
        if (selected.Refusal != RefusalCode.ActionUnsupported) return selected;
        if (input is not null && await DropdownKeys.SelectAsync(a11y, input, option.Identity, allowed, deadline, ct).ConfigureAwait(false) is { } keyed) return keyed;
        return await a11y.PerformAsync(live.Value!, new AccessibleActionRequest(AccessibleAction.Press), deadline, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<Outcome?> OpenAsync(IAccessibilityBackend a11y, LiveElement live, Deadline deadline)
    {
        var o = await a11y.PerformAsync(live, new AccessibleActionRequest(AccessibleAction.Expand), deadline, CancellationToken.None).ConfigureAwait(false);
        if (o.Refusal == RefusalCode.ActionUnsupported)
            o = await a11y.PerformAsync(live, new AccessibleActionRequest(AccessibleAction.Press), deadline, CancellationToken.None).ConfigureAwait(false);
        // Whether it opened shows in its options.
        return o.Effect == ActionEffect.Refused || o.Delivery == Delivery.DeliveryUncertain ? o with { Route = $"{Route}/{o.Route}" } : null;
    }

    /// <summary>Opens the list once more to read which option it has selected, and closes it.</summary>
    private static async Task<Outcome> ReopenAsync(IAccessibilityBackend a11y, IInputBackend? input, LiveElement live, ElementIdentity id, WindowId first, string name, Outcome chosen, Effect allowed, Deadline deadline, CancellationToken ct)
    {
        const string Unproven = "it was pressed in the list, and what is chosen shows only while the list is open";
        // A list still on its way out is not the one opened next.
        HashSet<WindowId> windows = [];
        string? selected = null;
        WindowId? popup = null;
        async Task<HashSet<WindowId>> ListAsync() => [.. (await a11y.ListWindowsAsync(deadline, ct).ConfigureAwait(false)).Windows.Select(w => w.Id)];
        if (chosen.Effect == ActionEffect.Refused) return chosen;
        await UntilAsync(async () => !(windows = await ListAsync().ConfigureAwait(false)).Contains(first), deadline, ct).ConfigureAwait(false);
        if (input is null || await OpenAsync(a11y, live, deadline).ConfigureAwait(false) is not null)
            return chosen with { Effect = ActionEffect.Unverifiable, Hint = $"\"{name}\" is not proven: {Unproven}." };
        await UntilAsync(async () =>
        {
            foreach (var w in await ListAsync().ConfigureAwait(false))
                if (!windows.Contains(w) && await RowsAsync(a11y, w, null, ChoiceRules.OptionRoles, deadline, ct).ConfigureAwait(false) is { Count: > 0 } rows)
                {
                    popup = w;
                    selected = rows.FirstOrDefault(r => r.States.Present.Contains(State.Selected)) is { } row ? NameOf(row) : null;
                }
            return selected is not null;
        }, deadline, ct).ConfigureAwait(false);
        await CloseAsync(a11y, input, id, popup, allowed, deadline, ct).ConfigureAwait(false);
        return selected == name ? chosen with { Delivery = Delivery.DeliveredVerified, Effect = ActionEffect.Confirmed, Evidence = [new("state_readback", $"\"{name}\" is the selected one when the list is opened again")], Hint = null }
            : selected is null ? chosen with { Effect = ActionEffect.Unverifiable, Hint = $"\"{name}\" is not proven: {Unproven}." }
            : chosen with { Effect = ActionEffect.SuspectedNoop, Evidence = [new("state_readback", $"\"{selected}\" is the selected one when the list is opened again")], Hint = $"\"{name}\" was pressed in the list and not taken." };
    }

    private static async Task CloseAsync(IAccessibilityBackend a11y, IInputBackend? input, ElementIdentity id, WindowId? popup, Effect allowed, Deadline deadline, CancellationToken ct)
    {
        if (popup is { } own)
        {
            // Only while the list is there: Escape without it would close the dialog it belongs to.
            if (input is not null && (await a11y.ListWindowsAsync(deadline, ct).ConfigureAwait(false)).Windows.Any(w => w.Id == own))
            {
                await input.SendAsync(new KeyChordInput([], Key.Escape), own, allowed, deadline, CancellationToken.None).ConfigureAwait(false);
                await UntilAsync(async () => !(await a11y.ListWindowsAsync(deadline, ct).ConfigureAwait(false)).Windows.Any(w => w.Id == own), deadline, ct).ConfigureAwait(false);
            }
            return;
        }
        var live = await a11y.ResolveAsync(id, deadline, ct).ConfigureAwait(false);
        if (!live.IsKnown) return;
        var o = await a11y.PerformAsync(live.Value!, new AccessibleActionRequest(AccessibleAction.Collapse), deadline, CancellationToken.None).ConfigureAwait(false);
        if (o.Effect == ActionEffect.Confirmed || input is null) return;
        if (await NodeAsync(a11y, id, deadline, ct).ConfigureAwait(false) is { } node && node.States.Present.Contains(State.Expanded))
            await input.SendAsync(new KeyChordInput([], Key.Escape), id.Window, allowed, deadline, CancellationToken.None).ConfigureAwait(false);
    }

    public static async Task<ObservedNode?> NodeAsync(IAccessibilityBackend a11y, ElementIdentity id, Deadline deadline, CancellationToken ct) =>
        (await a11y.ReadTreeAsync(id.Window, new TreeQuery(MaxNodes: 1, Root: id), deadline, ct).ConfigureAwait(false)).Nodes is [var node, ..] ? node : null;

    private static async Task<IReadOnlyList<ObservedNode>> RowsAsync(IAccessibilityBackend a11y, WindowId window, ElementIdentity? root, IReadOnlySet<Role> roles, Deadline deadline, CancellationToken ct) =>
        [.. (await a11y.FindAsync(window, new ElementSearch(Root: root, Roles: roles, Limit: 1000), deadline, ct).ConfigureAwait(false)).Matches.Where(n => n.Identity.Key != root?.Key)];

    /// <summary>
    /// What the element shows: its value and its name. A button that took the option as its label no longer answers to the
    /// label it was seen with: then it is what stands where it stood, with its role.
    /// </summary>
    private static async Task<IReadOnlyList<string>> ShownAsync(IAccessibilityBackend a11y, ObservedNode? holder, Deadline deadline, CancellationToken ct)
    {
        if (holder is null) return [];
        var id = holder.Identity;
        var live = await a11y.ResolveAsync(id, deadline, ct).ConfigureAwait(false);
        if (!live.IsKnown)
        {
            var same = await a11y.FindAsync(id.Window, new ElementSearch(Roles: new HashSet<Role> { holder.Role.Role }, Limit: 1000), deadline, ct).ConfigureAwait(false);
            if (same.Matches.FirstOrDefault(n => n.Identity.Key == id.Key) is not { } moved) return [];
            live = await a11y.ResolveAsync(moved.Identity, deadline, ct).ConfigureAwait(false);
            if (!live.IsKnown) return [];
        }
        var read = await a11y.ReadPropertiesAsync(live.Value!, [Property.Value, Property.Name], deadline, ct).ConfigureAwait(false);
        return [.. new[] { Property.Value, Property.Name }.Select(p => read.TryGetValue(p, out var v) ? v.ValueOr("").Trim() : "").Where(s => s.Length > 0)];
    }

    private static async Task<bool> UntilAsync(Func<Task<bool>> done, Deadline deadline, CancellationToken ct)
    {
        for (var until = DateTime.UtcNow + TimeSpan.FromMilliseconds(ChoiceRules.AppearMs); ; await Task.Delay(50, ct).ConfigureAwait(false))
        {
            if (await done().ConfigureAwait(false)) return true;
            if (DateTime.UtcNow > until || deadline.Expired) return false;
        }
    }
}
