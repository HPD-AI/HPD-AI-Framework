using HPD.Agent.ToolHarness.Computer.Linux.Atspi.Bindings;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;
using Tmds.DBus.Protocol;

namespace HPD.Agent.ToolHarness.Computer.Linux;

// Firefox's dropdowns, and scrolling where there is neither a scroll action nor a scroll bar.
public sealed partial class AtspiBackend
{
    private static readonly TimeSpan PopupSettle = TimeSpan.FromSeconds(1);

    /// <summary>
    /// A web page's dropdown in Firefox. Its list opens as a second dropdown directly under the window, and only a click
    /// there counts as the user's choice: SelectChild on the page's own list changes the value without the change event the
    /// page listens for, and its options' action does nothing.
    /// </summary>
    private sealed record PopupDropdown(string Bus, ObjectPath Path, ObjectPath Window, string[] Options);

    private async Task<PopupDropdown?> PopupDropdownAsync(AtspiNodeFacts f, Deadline d, CancellationToken ct)
    {
        if (f.NativeRole != "COMBO_BOX" || !f.Attributes.IsKnown || f.Attributes.Value!.GetValueOrDefault("tag") != "select") return null;
        if (!await IsGeckoAsync(f.Bus, d, ct).ConfigureAwait(false)) return null;
        if (await WindowOfAsync(f.Bus, f.Path, d, ct).ConfigureAwait(false) is not { } window || !TryDecodeWindow(window, out _, out _, out _, out var path)) return null;
        return new(f.Bus, f.Path, new ObjectPath(path), [.. (await DropdownRowsAsync(f.Bus, f.Path, d, ct).ConfigureAwait(false)).Select(r => r.Name)]);
    }

    /// <summary>
    /// Whether a child of the window is the popup of a page's dropdown. A walk leaves it out: it repeats the options the
    /// page's dropdown already has, so each would be found twice, and choosing the page's option goes through it.
    /// </summary>
    private async Task<bool> IsDropdownPopupAsync(AtspiNodeFacts child, Deadline d, CancellationToken ct) =>
        child.NativeRole == "COMBO_BOX" && await IsGeckoAsync(child.Bus, d, ct).ConfigureAwait(false);

    private async Task<bool> IsGeckoAsync(string bus, Deadline d, CancellationToken ct) =>
        await AtspiCall.Run(new Application(_a11y, bus, new ObjectPath(RootPath)).GetToolkitNameAsync, d, ct).ConfigureAwait(false) is { IsKnown: true } toolkit
        && string.Equals(toolkit.Value, "Gecko", StringComparison.OrdinalIgnoreCase);

    /// <summary>A dropdown's options: the children of its one list.</summary>
    private async Task<List<(ObjectPath Path, string Name)>> DropdownRowsAsync(string bus, ObjectPath dropdown, Deadline d, CancellationToken ct)
    {
        var rows = new List<(ObjectPath, string)>();
        var lists = await AtspiCall.Run(new Accessible(_a11y, bus, dropdown).GetChildrenAsync, d, ct).ConfigureAwait(false);
        if (lists is not { IsKnown: true, Value.Length: > 0 }) return rows;
        var children = await AtspiCall.Run(new Accessible(_a11y, bus, lists.Value![0].Item2).GetChildrenAsync, d, ct).ConfigureAwait(false);
        foreach (var (_, p) in children.ValueOr([])!)
            rows.Add((p, (await AtspiCall.Run(new Accessible(_a11y, bus, p).GetNameAsync, d, ct).ConfigureAwait(false)).ValueOr("") ?? ""));
        return rows;
    }

    /// <summary>The name of the option a dropdown's list marks as selected. Absent when it has no list or none is marked.</summary>
    private async Task<Evidence<string>> SelectedOptionAsync(AtspiNodeFacts dropdown, Deadline d, CancellationToken ct)
    {
        var lists = await AtspiCall.Run(new Accessible(_a11y, dropdown.Bus, dropdown.Path).GetChildrenAsync, d, ct).ConfigureAwait(false);
        if (lists is not { IsKnown: true, Value.Length: 1 }) return Evidence<string>.Absent("no list of options");
        var options = await AtspiCall.Run(new Accessible(_a11y, lists.Value![0].Item1, lists.Value[0].Item2).GetChildrenAsync, d, ct).ConfigureAwait(false);
        if (!options.IsKnown) return Evidence<string>.Unknown(options.Reason);
        var states = await Task.WhenAll(options.Value!.Select(o => AtspiCall.Run(new Accessible(_a11y, o.Item1, o.Item2).GetStateAsync, d, ct))).ConfigureAwait(false);
        var chosen = Array.FindIndex(states, s => s.IsKnown && AtspiNodeFacts.StateNames(s.Value!).Contains("SELECTED"));
        if (chosen >= 0) return await AtspiCall.Run(new Accessible(_a11y, options.Value![chosen].Item1, options.Value[chosen].Item2).GetNameAsync, d, ct).ConfigureAwait(false);
        return Array.Find(states, s => s.IsUnknown) is { IsUnknown: true } lost ? Evidence<string>.Unknown(lost.Reason) : Evidence<string>.Absent("nothing selected");
    }

    /// <summary>The open popup of a dropdown: Known null when none is open, Unknown when several could be its.</summary>
    private async Task<Evidence<ObjectPath?>> PopupOfAsync(PopupDropdown dropdown, Deadline d, CancellationToken ct)
    {
        var children = await AtspiCall.Run(new Accessible(_a11y, dropdown.Bus, dropdown.Window).GetChildrenAsync, d, ct).ConfigureAwait(false);
        if (!children.IsKnown) return Evidence<ObjectPath?>.Unknown(children.Reason);
        var open = new List<ObjectPath>();
        foreach (var (_, p) in children.Value!)
        {
            var role = await AtspiCall.Run(new Accessible(_a11y, dropdown.Bus, p).GetRoleAsync, d, ct).ConfigureAwait(false);
            if (!role.IsKnown || AtspiNumbers.RoleName(role.Value) != "COMBO_BOX") continue;
            var f = await AtspiNodeFacts.ReadAsync(_a11y, dropdown.Bus, p, null, children: false, d, ct).ConfigureAwait(false);
            if (f.Has("EXPANDED") && (await DropdownRowsAsync(dropdown.Bus, p, d, ct).ConfigureAwait(false)).Select(r => r.Name).SequenceEqual(dropdown.Options)) open.Add(p);
        }
        return open.Count > 1 ? Evidence<ObjectPath?>.Unknown("several open dropdowns have these options") : Evidence<ObjectPath?>.Known(open.Count == 1 ? open[0] : default(ObjectPath?)) /* a bare null would become an ObjectPath */;
    }

    /// <summary>Whether an element accepted its action of this name; null when it has none.</summary>
    private async Task<Evidence<bool>?> NamedActionAsync(string bus, ObjectPath path, string name, Deadline d, CancellationToken ct)
    {
        var f = await AtspiNodeFacts.ReadAsync(_a11y, bus, path, null, children: false, d, ct).ConfigureAwait(false);
        var index = f.Actions.IsKnown ? Array.IndexOf(f.Actions.Value!, name) : -1;
        return index < 0 ? null : await ActuateAsync(bus, (c, b) => new Atspi.Bindings.Action(c, b, path).DoActionAsync(index), d, ct).ConfigureAwait(false);
    }

    /// <summary>Chooses an option through the dropdown's popup. Null when the option is in no such dropdown.</summary>
    private async Task<Outcome?> SelectInPopupAsync(AtspiElement el, Deadline d, CancellationToken ct)
    {
        const string Route = "atspi.select:popup.DoAction(click)";
        var acc = new Accessible(_a11y, el.Facts.Bus, el.Facts.Path);
        var list = await AtspiCall.Run(acc.GetParentAsync, d, ct).ConfigureAwait(false);
        if (!list.IsKnown || list.Value.Item2.ToString() == NullPath) return null;
        var owner = await AtspiCall.Run(new Accessible(_a11y, list.Value.Item1, list.Value.Item2).GetParentAsync, d, ct).ConfigureAwait(false);
        if (!owner.IsKnown || owner.Value.Item2.ToString() == NullPath) return null;
        var box = await AtspiNodeFacts.ReadAsync(_a11y, owner.Value.Item1, owner.Value.Item2, null, children: false, d, ct).ConfigureAwait(false);
        if (await PopupDropdownAsync(box, d, ct).ConfigureAwait(false) is not { } dropdown) return null;

        var index = await AtspiCall.Run(acc.GetIndexInParentAsync, d, ct).ConfigureAwait(false);
        if (!index.IsKnown || index.Value < 0 || index.Value >= dropdown.Options.Length)
            return Outcome.Refused(RefusalCode.StaleElement, Route, "The option's place in its dropdown could not be read.");
        if (el.Facts.Has("SELECTED")) return new Outcome(Delivery.NotDelivered, ActionEffect.Confirmed, Route, [new EvidenceItem("state_readback", "already selected")]);
        if (!el.Facts.Has("ENABLED") && el.Facts.States.IsKnown) return Outcome.Refused(RefusalCode.ElementDisabled, Route);

        var popup = await PopupOfAsync(dropdown, d, ct).ConfigureAwait(false);
        if (!popup.IsKnown) return Outcome.Refused(RefusalCode.AmbiguousTarget, Route, $"The dropdown's popup could not be told apart ({popup.Reason}); nothing sent.");
        if (popup.Value is null)
        {
            if (await NamedActionAsync(dropdown.Bus, dropdown.Path, "open", d, ct).ConfigureAwait(false) is not { IsKnown: true, Value: true })
                return Outcome.Refused(RefusalCode.ActionUnsupported, Route, "The dropdown did not open.");
            await UntilAsync(async () => (popup = await PopupOfAsync(dropdown, d, ct).ConfigureAwait(false)) is { IsKnown: true, Value: not null }, d, ct).ConfigureAwait(false);
        }
        if (popup is not { IsKnown: true, Value: { } shown })
            return new Outcome(Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop, Route, [], Hint: "The dropdown was asked to open and its popup was not seen; nothing was chosen. Observe before retrying.");
        var rows = await DropdownRowsAsync(dropdown.Bus, shown, d, ct).ConfigureAwait(false);
        if (index.Value >= rows.Count || await NamedActionAsync(dropdown.Bus, rows[index.Value].Path, "click", d, ct).ConfigureAwait(false) is not { } clicked)
            return new Outcome(Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop, Route, [], Hint: "The option cannot be clicked in the open popup; nothing was chosen, and the popup is still open.");
        if (!clicked.IsKnown) return Outcome.Uncertain(Route, clicked.Reason);
        var chosen = await UntilAsync(async () =>
            await PopupOfAsync(dropdown, d, ct).ConfigureAwait(false) is { IsKnown: true, Value: null }
            && (await AtspiNodeFacts.ReadAsync(_a11y, el.Facts.Bus, el.Facts.Path, null, children: false, d, ct).ConfigureAwait(false)).Has("SELECTED"), d, ct).ConfigureAwait(false);
        return chosen
            ? new Outcome(Delivery.DeliveredVerified, ActionEffect.Confirmed, Route, [new EvidenceItem("state_readback", "selected, and the popup closed")])
            : new Outcome(Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop, Route, [], Hint: "The option does not read as selected; observe before retrying.");
    }

    private static async Task<bool> UntilAsync(Func<Task<bool>> done, Deadline d, CancellationToken ct)
    {
        for (var until = DateTime.UtcNow + PopupSettle; ; await Task.Delay(30, ct).ConfigureAwait(false))
        {
            if (await done().ConfigureAwait(false)) return true;
            if (DateTime.UtcNow > until || d.Expired) return false;
        }
    }

    // AtspiScrollType (at-spi2-core atspi-constants.h).
    private const uint TopEdge = 2, BottomEdge = 3, LeftEdge = 4, RightEdge = 5;

    /// <summary>The part of a scrolled area to bring to the opposite edge. <paramref name="Path"/> is null when nothing more is that way.</summary>
    private sealed record ScrollEdge(string Bus, ObjectPath? Path, uint Edge)
    {
        /// <summary>Only a pixel or two is out of view: when that does not move, it is rounding and the end.</summary>
        public bool Rounding { get; init; }
    }

    /// <summary>
    /// One page by content: the first part that is not wholly in view on the side scrolled to goes to the opposite edge.
    /// Null when everything fits (nothing there scrolls) or the places cannot be read.
    /// </summary>
    private async Task<ScrollEdge?> ScrollEdgeAsync(AtspiElement el, string? direction, Deadline d, CancellationToken ct)
    {
        const int Slack = 2, MostParts = 1000;
        if (direction is not ("up" or "down" or "left" or "right")) return null;
        var vertical = direction is "up" or "down";
        var forward = direction is "down" or "right";
        var edge = direction switch { "down" => TopEdge, "up" => BottomEdge, "right" => LeftEdge, _ => RightEdge };
        var (bus, path) = (el.Facts.Bus, el.Facts.Path);
        // A document is as tall as its content: what shows of it is its container.
        var viewOf = path;
        if (el.Facts.NativeRole?.StartsWith("DOCUMENT", StringComparison.Ordinal) == true)
        {
            var parent = await AtspiCall.Run(new Accessible(_a11y, bus, path).GetParentAsync, d, ct).ConfigureAwait(false);
            if (!parent.IsKnown || parent.Value.Item2.ToString() == NullPath) return null;
            viewOf = parent.Value.Item2;
        }
        if (await SpanAsync(viewOf).ConfigureAwait(false) is not var (from, to) || to - from < 1) return null;

        for (var depth = 0; depth < 6; depth++)
        {
            var children = await AtspiCall.Run(new Accessible(_a11y, bus, path).GetChildrenAsync, d, ct).ConfigureAwait(false);
            if (children is not { IsKnown: true, Value.Length: > 0 and <= MostParts }) return null;
            var parts = forward ? children.Value! : [.. children.Value!.Reverse()];
            (ObjectPath Path, int From, int To)? next = null;
            var behind = false;
            foreach (var (_, p) in parts)
            {
                if (await SpanAsync(p).ConfigureAwait(false) is not var (a, b) || b <= a) continue;
                if (forward ? b > to : a < from) { next = (p, a, b); break; }
                behind |= forward ? a < from : b > to;
            }
            if (next is not { } n) return behind ? new(bus, null, edge) : null;
            // A part that already reaches past the edge it would go to fills the view: page through its own parts.
            if (forward ? n.From > from + Slack : n.To < to - Slack) return new(bus, n.Path, edge) { Rounding = (forward ? n.To - to : from - n.From) <= Slack };
            path = n.Path;
        }
        return null;

        async Task<(int From, int To)?> SpanAsync(ObjectPath p)
        {
            var e = await AtspiCall.Run(() => new Component(_a11y, bus, p).GetExtentsAsync(0), d, ct).ConfigureAwait(false);
            if (!e.IsKnown) return null;
            var (x, y, w, h) = e.Value;
            return vertical ? (y, y + h) : (x, x + w);
        }
    }
}
