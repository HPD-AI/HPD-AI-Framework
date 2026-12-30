using System.Globalization;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// Puts the caret or a selection where it was asked with arrow keys, in a text whose app refuses both through accessibility
/// and says where they are (physical-vocabulary.yaml <c>act.text_keys</c>). The caret is read after every move and the next
/// move starts from there, so wrapped lines and characters of several code points need no rule of their own.
/// </summary>
internal sealed class TextKeys(IAccessibilityBackend a11y, IInputBackend input, LiveElement field, string text, Effect allowed, Deadline deadline)
{
    private int _sent;

    /// <summary>
    /// Selects <paramref name="length"/> code points from <paramref name="start"/>, or with none puts the caret there. Null
    /// when the app does not say where its caret is, or it is too far for keys: nothing was sent then. The field has the keyboard.
    /// </summary>
    public async Task<Outcome?> RunAsync(int start, int length)
    {
        var route = length > 0 ? "text.select_range:keys" : "text.set_caret:keys";
        if (await CaretAsync().ConfigureAwait(false) is not { } at || Way(at, start).Presses + Way(start, start + length).Presses > ActRules.TextKeysMax) return null;
        if ((await SelectionAsync().ConfigureAwait(false)).Length > 0)
        {
            // An arrow gives up a selection and goes to its end, so it is no step yet.
            if (await PressAsync(Key.Left, 1, []).ConfigureAwait(false) is { } refused) return refused with { Route = route };
            at = await SettledAsync(CaretAsync, at).ConfigureAwait(false) ?? at;
        }
        var (caret, stopped) = await GoAsync(CaretAsync, at, start, []).ConfigureAwait(false);
        if (stopped is null && length > 0) (caret, stopped) = await GoAsync(async () => await EndAsync(start).ConfigureAwait(false), start, start + length, [Modifier.Shift]).ConfigureAwait(false);
        if (stopped is { Delivery: Delivery.NotDelivered } && _sent == 0) return stopped with { Route = route };

        var selection = await SelectionAsync().ConfigureAwait(false);
        var holds = stopped is null && (length > 0 ? selection == (start, length) : caret == start && selection.Length == 0);
        var says = selection.Length > 0 ? $"selected {selection.Start}+{selection.Length}" : $"caret at {caret}";
        return holds
            ? new Outcome(_sent == 0 ? Delivery.NotDelivered : Delivery.DeliveredVerified, ActionEffect.Confirmed, route, [new EvidenceItem(length > 0 ? "read_selection" : "read_caret", says)])
            : new Outcome(Delivery.DeliveredUnverified, ActionEffect.Partial, route, [new EvidenceItem("read_caret", says)],
                Hint: $"The arrow keys did not get there: asked {start}{(length > 0 ? $"+{length}" : "")}, {says}. {stopped?.Hint}".Trim());
    }

    /// <summary>Goes from one place to another; where it ended, and why when that is not the place asked for.</summary>
    private async Task<(int At, Outcome? Stopped)> GoAsync(Func<Task<int?>> read, int at, int to, IReadOnlyList<Modifier> held)
    {
        while (at != to)
        {
            var (key, presses, lines) = Way(at, to);
            if (_sent + presses > ActRules.TextKeysMax || deadline.Expired) return (at, Outcome.Refused(RefusalCode.ActionUnsupported, "keys", "It is too far for keys."));
            if (await PressAsync(key, presses, held).ConfigureAwait(false) is { } refused) return (at, refused);
            var now = await SettledAsync(read, at, lines == 0 ? to : null).ConfigureAwait(false);
            if (now is not { } there) return (at, Outcome.Refused(RefusalCode.ActionUnsupported, "keys", "The app stopped saying where its caret is."));
            var left = Way(there, to).Lines;
            if (left > lines || (left == lines && Math.Abs(to - there) >= Math.Abs(to - at))) return (there, Outcome.Refused(RefusalCode.ActionUnsupported, "keys", "A key brought it no nearer."));
            at = there;
        }
        return (at, null);
    }

    /// <summary>The key that leads from one place to another, how often, and the line ends between them.</summary>
    private (Key Key, int Presses, int Lines) Way(int from, int to)
    {
        var (first, last) = (Math.Min(from, to), Math.Max(from, to));
        var between = text[TextUnits.Utf16Index(text, first)..TextUnits.Utf16Index(text, last)];
        var lines = between.AsSpan().Count('\n');
        return lines > 0 ? (to > from ? Key.Down : Key.Up, lines, lines) : (to > from ? Key.Right : Key.Left, new StringInfo(between).LengthInTextElements, 0);
    }

    private async Task<Outcome?> PressAsync(Key key, int times, IReadOnlyList<Modifier> held)
    {
        var o = await input.SendAsync(new KeyChordInput(held, key) { Field = field.Identity, Taps = times }, field.Identity.Window, allowed, deadline, CancellationToken.None).ConfigureAwait(false);
        if (o.Delivery == Delivery.NotDelivered || o.Effect == ActionEffect.Refused) return o;
        _sent += times;
        return null;
    }

    /// <summary>Where the caret is once the app has worked off the keys: at the place expected, or where two reads agree after it moved.</summary>
    private async Task<int?> SettledAsync(Func<Task<int?>> read, int from, int? expected = null)
    {
        int? last = null;
        var tries = 0;
        for (var until = DateTimeOffset.UtcNow + Readback.Window; ; await Task.Delay(Readback.Pause(tries++), CancellationToken.None).ConfigureAwait(false))
        {
            var now = await read().ConfigureAwait(false);
            // The first looks come too close together to tell that it stands.
            if (now is null || now == expected || (tries > 4 && now == last && now != from) || DateTimeOffset.UtcNow >= until || deadline.Expired) return now;
            last = now;
        }
    }

    private async Task<int?> CaretAsync() =>
        await a11y.TextAsync(field, TextOperation.ReadCaret, default, deadline, CancellationToken.None).ConfigureAwait(false) is { IsKnown: true } e ? e.Value!.Start : null;

    private async Task<(int Start, int Length)> SelectionAsync() =>
        await a11y.TextAsync(field, TextOperation.ReadSelection, default, deadline, CancellationToken.None).ConfigureAwait(false) is { IsKnown: true, Value: { Length: > 0 } s } ? (s.Start, s.Length) : default;

    /// <summary>The far end of a selection that began at a place; the place itself while nothing is selected. Null for any other selection.</summary>
    private async Task<int?> EndAsync(int start)
    {
        var s = await SelectionAsync().ConfigureAwait(false);
        return s.Length == 0 ? start : s.Start == start ? start + s.Length : null;
    }
}
