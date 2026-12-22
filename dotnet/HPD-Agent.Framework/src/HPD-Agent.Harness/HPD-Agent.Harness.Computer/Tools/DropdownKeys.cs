using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// Chooses a dropdown's option as a person at the keyboard does, where accessibility offers no way (a Qt dropdown takes a
/// choice only from its popup's current row, which only keys move): open it, go to the row, Enter. Every key is sent only
/// once the row before it was seen to be current, so no option but the wanted one is ever committed; when the row cannot
/// be reached the popup is closed again and nothing was chosen.
/// </summary>
internal static class DropdownKeys
{
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(1);
    private static readonly HashSet<Role> Options = [Role.Option, Role.ListItem];

    /// <summary>Null when the element is not an option of a dropdown.</summary>
    public static async Task<Outcome?> SelectAsync(IAccessibilityBackend a11y, IInputBackend input, ElementIdentity option, Effect allowed, Deadline deadline, CancellationToken ct)
    {
        const string Route = "select:dropdown_keys";
        if (await DropdownOfAsync(a11y, option, deadline, ct).ConfigureAwait(false) is not var (dropdown, wanted)) return null;
        var rows = await RowsAsync(a11y, dropdown, deadline, ct).ConfigureAwait(false);
        var target = rows.FindIndex(r => r.Name.ValueOr("") == wanted);
        if (target < 0 || rows.FindLastIndex(r => r.Name.ValueOr("") == wanted) != target)
            return Outcome.Refused(RefusalCode.AmbiguousTarget, Route, $"The dropdown has several options named \"{wanted}\"; nothing sent.");
        if (await ShowsAsync(a11y, dropdown, wanted, deadline, ct).ConfigureAwait(false))
            return new Outcome(Delivery.NotDelivered, ActionEffect.Confirmed, Route, [new("value_readback", $"already {wanted}")]);

        var live = await a11y.ResolveAsync(dropdown, deadline, ct).ConfigureAwait(false);
        if (!live.IsKnown) return Outcome.Refused(RefusalCode.StaleElement, Route, $"The dropdown could not be found again ({live.Reason}).");
        var opened = await a11y.PerformAsync(live.Value!, new AccessibleActionRequest(AccessibleAction.Expand), deadline, CancellationToken.None).ConfigureAwait(false);
        if (opened.Effect != ActionEffect.Confirmed) return opened with { Route = $"{Route}/{opened.Route}" };

        var at = -1;
        await UntilAsync(async () => (at = Current(rows = await RowsAsync(a11y, dropdown, deadline, ct).ConfigureAwait(false))) >= 0, deadline, ct).ConfigureAwait(false);
        string? stopped = at < 0 ? "no option of the open dropdown reads as the current one" : null;
        while (stopped is null && at != target)
        {
            var from = at;
            var sent = await input.SendAsync(new KeyChordInput([], target > from ? Key.Down : Key.Up), option.Window, allowed, deadline, CancellationToken.None).ConfigureAwait(false);
            if (sent.Delivery == Delivery.NotDelivered) { stopped = sent.Hint ?? "the key was refused"; break; }
            // Separators and disabled rows are jumped over, so any row further on will do; past the target it cannot be reached.
            if (!await UntilAsync(async () => (at = Current(await RowsAsync(a11y, dropdown, deadline, ct).ConfigureAwait(false))) >= 0 && at != from, deadline, ct).ConfigureAwait(false))
                stopped = "the current option did not move";
            else if (target > from ? at > target || at < from : at < target || at > from)
                stopped = $"\"{wanted}\" was skipped: it may be disabled";
        }
        if (stopped is null)
        {
            var enter = await input.SendAsync(new KeyChordInput([], Key.Enter), option.Window, allowed, deadline, CancellationToken.None).ConfigureAwait(false);
            if (enter.Delivery != Delivery.NotDelivered)
                return await UntilAsync(() => ShowsAsync(a11y, dropdown, wanted, deadline, ct), deadline, ct).ConfigureAwait(false)
                    ? new Outcome(Delivery.DeliveredVerified, ActionEffect.Confirmed, Route, [new("value_readback", $"the dropdown shows {wanted}")])
                    : new Outcome(Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop, Route, [], Hint: $"The dropdown does not show \"{wanted}\"; observe before retrying.");
            stopped = enter.Hint ?? "Enter was refused";
        }
        await input.SendAsync(new KeyChordInput([], Key.Escape), option.Window, allowed, deadline, CancellationToken.None).ConfigureAwait(false);
        return new Outcome(Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop, Route, [], Hint: $"\"{wanted}\" was not chosen ({stopped}); the dropdown was closed again without choosing.");
    }

    /// <summary>The dropdown an option is in, and the option's name.</summary>
    private static async Task<(ElementIdentity Dropdown, string Option)?> DropdownOfAsync(IAccessibilityBackend a11y, ElementIdentity option, Deadline deadline, CancellationToken ct)
    {
        var dropdowns = await a11y.FindAsync(option.Window, new ElementSearch(Roles: new HashSet<Role> { Role.ComboBox }, Limit: 50), deadline, ct).ConfigureAwait(false);
        foreach (var d in dropdowns.Matches)
            if ((await RowsAsync(a11y, d.Identity, deadline, ct).ConfigureAwait(false)).FirstOrDefault(r => r.Identity.NativeId == option.NativeId)?.Name is { IsKnown: true, Value: { Length: > 0 } name })
                return (d.Identity, name);
        return null;
    }

    private static async Task<List<ObservedNode>> RowsAsync(IAccessibilityBackend a11y, ElementIdentity dropdown, Deadline deadline, CancellationToken ct) =>
        [.. (await a11y.FindAsync(dropdown.Window, new ElementSearch(Root: dropdown, Roles: Options, Limit: 500), deadline, ct).ConfigureAwait(false)).Matches];

    private static int Current(List<ObservedNode> rows) => rows.FindIndex(r => r.States.Present.Contains(State.Focused));

    /// <summary>Whether the dropdown shows an option as chosen: its value, or its name where it has no label of its own.</summary>
    private static async Task<bool> ShowsAsync(IAccessibilityBackend a11y, ElementIdentity dropdown, string option, Deadline deadline, CancellationToken ct)
    {
        var live = await a11y.ResolveAsync(dropdown, deadline, ct).ConfigureAwait(false);
        if (!live.IsKnown) return false;
        var read = await a11y.ReadPropertiesAsync(live.Value!, [Property.Value, Property.Name], deadline, ct).ConfigureAwait(false);
        return read.Values.Any(v => v.IsKnown && v.Value == option);
    }

    private static async Task<bool> UntilAsync(Func<Task<bool>> done, Deadline deadline, CancellationToken ct)
    {
        for (var until = DateTime.UtcNow + Settle; ; await Task.Delay(30, ct).ConfigureAwait(false))
        {
            if (await done().ConfigureAwait(false)) return true;
            if (DateTime.UtcNow > until || deadline.Expired) return false;
        }
    }
}
