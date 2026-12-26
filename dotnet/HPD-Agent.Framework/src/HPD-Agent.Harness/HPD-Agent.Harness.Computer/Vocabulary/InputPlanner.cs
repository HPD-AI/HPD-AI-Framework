using System.Globalization;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>The input kinds the generated ladders are keyed by.</summary>
internal enum InputKind
{
    Keyboard,
    Text,
    Pointer,
}

/// <summary>A route chosen for one request, or the refusal when none fits.</summary>
internal readonly record struct InputPlan(InputRoute? Route, RefusalCode? Refusal, string Detail)
{
    public bool Chosen => Route is not null;
}

/// <summary>
/// Chooses the route for one physical request from the generated ladders (spec <c>ladders</c>): background
/// routes first (they have no effects), then the foreground ones; the first that this session offers and whose
/// effects the policy allows wins. Shortcuts on the generated blocked list are refused unless authorized.
/// Nothing here sends input: backends run the chosen route.
/// </summary>
internal static class InputPlanner
{
    public static InputKind KindOf(InputRequest request) => request switch
    {
        KeyChordInput => InputKind.Keyboard,
        TextInput => InputKind.Text,
        _ => InputKind.Pointer,
    };

    public static InputPlan Choose(string platform, InputKind kind, Effect allowed, IReadOnlyCollection<InputRoute> available)
    {
        ArgumentNullException.ThrowIfNull(available);
        var token = kind.ToString().ToLowerInvariant();
        var ladder = InputRouteCatalog.Ladder(platform, token + "_background").Concat(InputRouteCatalog.Ladder(platform, token)).Distinct().ToList();
        if (ladder.Count == 0) return new(null, RefusalCode.ActionUnsupported, $"no {token} routes on {platform}");
        InputRoute? needsMore = null;
        foreach (var id in ladder)
        {
            if (available.FirstOrDefault(r => r.Id == id) is not { } route) continue;
            if ((route.Effects & ~allowed) != 0) { needsMore ??= route; continue; }
            return new(route, null, route.Id);
        }
        return needsMore is not null
            ? new(null, RefusalCode.PolicyDenied, $"{needsMore.Id} needs {needsMore.Effects & ~allowed}; allowed: {allowed}")
            : new(null, RefusalCode.BackgroundUnavailable, $"none of {string.Join(", ", ladder)} is available in this session");
    }

    /// <summary>
    /// Runs a request down the ladder: background rungs first, then foreground ones, each only if the session offers
    /// it and the policy allows its effects. <paramref name="attempt"/> runs one rung; a rung whose requirements do not
    /// hold answers <see cref="Skip"/> and the next is tried. When none applies the request is refused: policy_denied
    /// when a rung needed an effect the policy does not allow, else background_unavailable; the hint names every reason.
    /// </summary>
    public static async ValueTask<Outcome> RunAsync(string platform, InputKind kind, Effect allowed, IReadOnlyCollection<InputRoute> available,
        Func<InputRoute, ValueTask<Outcome>> attempt)
    {
        ArgumentNullException.ThrowIfNull(available);
        ArgumentNullException.ThrowIfNull(attempt);
        var token = kind.ToString().ToLowerInvariant();
        var ladder = InputRouteCatalog.Ladder(platform, token + "_background").Concat(InputRouteCatalog.Ladder(platform, token)).Distinct().ToList();
        if (ladder.Count == 0) return Outcome.Refused(RefusalCode.ActionUnsupported, $"{platform}.{token}", $"no {token} routes on {platform}");
        var reasons = new List<string>();
        var denied = false;
        foreach (var id in ladder)
        {
            if (available.FirstOrDefault(r => r.Id == id) is not { } route) { reasons.Add($"{id}: not available here"); continue; }
            if ((route.Effects & ~allowed) != 0) { denied = true; reasons.Add($"{id}: needs {route.Effects & ~allowed}"); continue; }
            var o = await attempt(route).ConfigureAwait(false);
            if (o.Refusal == RefusalCode.BackgroundUnavailable && o.Route == SkipRoute) { reasons.Add($"{id}: {o.Hint}"); continue; }
            return o;
        }
        var hint = $"allowed: {allowed}; " + string.Join("; ", reasons);
        return denied ? Outcome.Refused(RefusalCode.PolicyDenied, $"{platform}.{token}", hint) : Outcome.Refused(RefusalCode.BackgroundUnavailable, $"{platform}.{token}", hint);
    }

    private const string SkipRoute = "(skip)";

    /// <summary>What a rung answers when its requirements do not hold: try the next one.</summary>
    public static Outcome Skip(string why) => Outcome.Refused(RefusalCode.BackgroundUnavailable, SkipRoute, why);

    /// <summary>
    /// The request with <see cref="Modifier.Primary"/> as the modifier it is on this OS, and text with one line break a line. Every backend sends this one: a key
    /// table has no code for primary, and a route that masks modifiers would send the wrong one.
    /// </summary>
    public static InputRequest Resolved(string os, InputRequest request)
    {
        IReadOnlyList<Modifier> On(IReadOnlyList<Modifier> all) =>
            all.Contains(Modifier.Primary) ? [.. all.Select(m => m == Modifier.Primary ? NativeKeyCodes.Primary(os == "macos") : m)] : all;
        return request switch
        {
            KeyChordInput k => k with { Modifiers = On(k.Modifiers) },
            ClickInput { Modifiers: { } held } c => c with { Modifiers = On(held) },
            ScrollInput { Modifiers: { } held } s => s with { Modifiers = On(held) },
            DragInput { Modifiers: { } held } d => d with { Modifiers = On(held) },
            // Windows line ends are one Enter each, not two.
            TextInput t when t.Text.Contains('\r') => t with { Text = TextUnits.Lines(t.Text) },
            _ => request,
        };
    }

    /// <summary>Whether a chord is on this OS's generated blocked list (key equal, held modifiers a superset).</summary>
    public static bool IsBlocked(string os, KeyChordInput chord)
    {
        ArgumentNullException.ThrowIfNull(chord);
        var list = os switch { "windows" => BlockedCombos.Windows, "macos" => BlockedCombos.MacOs, _ => BlockedCombos.Linux };
        var held = ((KeyChordInput)Resolved(os, chord)).Modifiers.Select(Generic).ToHashSet();
        foreach (var combo in list)
            foreach (var (mods, key) in Expand(combo))
                if (key == chord.Key && mods.All(held.Contains)) return true;
        return false;
    }

    /// <summary>A side-specific modifier counts as its generic one for matching.</summary>
    private static Modifier Generic(Modifier m) => m switch
    {
        Modifier.LeftCtrl or Modifier.RightCtrl => Modifier.Ctrl,
        Modifier.LeftShift or Modifier.RightShift => Modifier.Shift,
        Modifier.LeftAlt or Modifier.RightAlt => Modifier.Alt,
        Modifier.LeftMeta or Modifier.RightMeta => Modifier.Meta,
        _ => m,
    };

    /// <summary>"ctrl+alt+f1-f12" -> one entry per key; an entry naming no key (a bare "meta") cannot match a chord.</summary>
    private static IEnumerable<(List<Modifier> Mods, Key Key)> Expand(string combo)
    {
        var parts = combo.Split('+');
        var mods = new List<Modifier>();
        foreach (var p in parts[..^1])
            if (KeyInfo.Parse(p, out _, out var m, out _) == KeyParseResult.Modifier) mods.Add(Generic(m));
        var last = parts[^1];
        var dash = last.IndexOf('-', StringComparison.Ordinal);
        var keys = new List<string>();
        if (dash > 0 && last[0] == 'f'
            && int.TryParse(last.AsSpan(1, dash - 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var a)
            && int.TryParse(last.AsSpan(dash + 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out var b))
            for (var i = a; i <= b; i++) keys.Add("f" + i.ToString(CultureInfo.InvariantCulture));
        else keys.Add(last);
        foreach (var k in keys)
            if (KeyInfo.Parse(k, out var key, out _, out _) == KeyParseResult.Key) yield return (mods, key);
    }
}

/// <summary>
/// Types text into a field and proves it by reading the field back (spec text.rules, route evidence
/// <c>field_readback</c>): confirmed when the field holds the text; otherwise text_dropped with the length that arrived.
/// A secure field is never read: its typing is unverifiable.
/// </summary>
internal static class TextTyping
{
    /// <summary>Whether the text sent last through a backend was seen to arrive: then nothing sent before is still waiting for an app.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IInputBackend, System.Runtime.CompilerServices.StrongBox<bool>> Arrived = new();

    /// <summary>Sends text without reading it back, and says so if all text before it was seen to arrive.</summary>
    public static ValueTask<Outcome> SendAsync(IInputBackend input, TextInput text, WindowId window, Effect allowed, Deadline deadline, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(text);
        var arrived = Arrived.GetOrCreateValue(input);
        var before = arrived.Value;
        arrived.Value = false;
        return input.SendAsync(text with { CaughtUp = before }, window, allowed, deadline, ct);
    }

    /// <param name="mode">
    /// <see cref="TypingMode.Insert"/> types at the caret and looks for the text in the new value;
    /// <see cref="TypingMode.Replace"/> empties the field first (set_value, else selecting everything so the typing
    /// replaces it) and compares the whole value (physical-vocabulary.yaml text.modes).
    /// </param>
    public static async ValueTask<Outcome> TypeAsync(IInputBackend input, IAccessibilityBackend accessibility, LiveElement field, WindowId window, string text,
        Effect allowed, Deadline deadline, CancellationToken ct = default, TypingMode mode = TypingMode.Insert)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(accessibility);
        ArgumentException.ThrowIfNullOrEmpty(text);
        var keys = TextUnits.Lines(text);
        text = Plain(text); // compared with what the field holds, whatever line ends and spaces the app uses
        var before = await ValueAsync(accessibility, field, deadline, ct).ConfigureAwait(false);
        var secure = before.IsAbsent && before.Reason == TextOperations.SecureReason;
        var cleared = false;
        var original = before;
        // With no route that may be used the send below is refused: nothing is cleared for it.
        var routes = input.AvailableRoutes.Where(r => r.Kinds.Contains("text")).ToList();
        var mayType = routes.Count == 0 || routes.Any(r => (r.Effects & ~allowed) == 0);
        bool? opensEditor = null, number = null, next = null;
        var inElements = false;
        var sameNumber = false;
        if (mode == TypingMode.Replace && mayType && !(before.IsKnown && before.Value!.Length == 0))
        {
            // A cell that cannot be cleared is replaced by typing into it: the editor's whole text is compared.
            var refused = await ClearAsync(accessibility, field, before, deadline, ct).ConfigureAwait(false);
            if (refused is not null && !(refused.Delivery == Delivery.NotDelivered && await OpensEditorAsync().ConfigureAwait(false))) return refused;
            cleared = refused is null;
            if (!secure) before = await ValueAsync(accessibility, field, deadline, ct).ConfigureAwait(false);
        }
        // Typing replaces what is selected, so what it put there shows against the value without the selection.
        var kept = mode == TypingMode.Insert && before.IsKnown && before.Value!.Length > 0 ? await UnselectedAsync(accessibility, field, before.Value, deadline, ct).ConfigureAwait(false) is { } rest ? Plain(rest) : null : null;
        // A line break typed into a paragraph makes the next one: the lines around it are compared with those from before.
        var breaks = text.Count(c => c == '\n');
        string[] olds = mode == TypingMode.Replace || !before.IsKnown ? [""] : kept is null ? [Plain(before.Value!)] : [kept, Plain(before.Value!)];
        var linesBefore = breaks > 0 && mayType && !secure && await RoleOfAsync(accessibility, field.Identity, deadline, ct).ConfigureAwait(false) is { } line && TypingRules.LinePerElement.Contains(line)
            ? (await LinesAroundAsync(accessibility, field.Identity, breaks, deadline, ct).ConfigureAwait(false)).Lines : null;
        var sent = await SendAllAsync().ConfigureAwait(false);
        // A refusal after the field was emptied: the old content is put back, or said to be gone.
        if (sent.Delivery == Delivery.NotDelivered)
        {
            if (!cleared || (before.IsKnown && original.IsKnown && before.Value == original.Value)) return sent;
            var restored = original.IsKnown && await accessibility.PerformAsync(field, new AccessibleActionRequest(AccessibleAction.SetValue, original.Value), deadline, CancellationToken.None).ConfigureAwait(false) is { Effect: ActionEffect.Confirmed };
            return sent with { Hint = $"{sent.Hint} {(restored ? "Nothing was typed; the field holds its old text again." : "The field was emptied first and nothing was typed: its old text is gone.")}".Trim() };
        }
        if (secure)
            return sent with { Effect = ActionEffect.Unverifiable, Typing = TypingOutcome.Unverifiable, Hint = "Secure field: the value is never read back." };
        var total = TextUnits.CodePoints(text);
        // An app shows typed text a moment after it arrives: read until it is there, or the read-back window ends.
        Evidence<string> after;
        string? inserted;
        string? editor = null;
        var tries = 0;
        // An app can be long behind with a long text: as long as more of it keeps showing up, it is not judged yet.
        var (shown, around) = (-1, 0);
        var latest = DateTimeOffset.UtcNow + Readback.Window + TimeSpan.FromMilliseconds((double)TypingRules.BehindPerCharMs * total);
        for (var until = DateTimeOffset.UtcNow + Patience(0); ; await Task.Delay(Readback.Pause(tries++), ct).ConfigureAwait(false))
        {
            after = await ValueAsync(accessibility, field, deadline, ct).ConfigureAwait(false);
            if (after.IsKnown) after = Evidence<string>.Known(Plain(after.Value!));
            // What the typing put there: the replaced value, or the middle that differs between before and after (the caret
            // can be anywhere). Without a reading from before, insert can only look for the text in the value.
            inserted = !after.IsKnown ? null : mode == TypingMode.Replace ? after.Value! : before.IsKnown ? Typed(Plain(before.Value!), after.Value!) : null;
            if (after.IsKnown && Holds()) break;
            if (await InElementsAroundAsync().ConfigureAwait(false)) break;
            if (sameNumber = await SameNumberAsync().ConfigureAwait(false)) break;
            if (await OpensEditorAsync().ConfigureAwait(false))
            {
                editor = await EditorTextAsync(accessibility, field.Identity, deadline, ct).ConfigureAwait(false);
                if (editor is not null && (mode == TypingMode.Replace ? editor == text : editor.Contains(text, StringComparison.Ordinal))) break;
            }
            else if (!after.IsKnown) break;
            if ((after.IsKnown ? after.Value!.Length : 0) + (editor?.Length ?? 0) + around is var now && now != shown)
            {
                shown = now;
                until = DateTimeOffset.UtcNow + Patience(inserted?.Length ?? editor?.Length ?? 0) is var more && more < latest ? more : latest;
            }
            if (DateTimeOffset.UtcNow >= until || deadline.Expired) break;
        }
        if (editor is not null && !(after.IsKnown && Holds()))
        {
            var whole = mode == TypingMode.Replace ? editor == text : editor.Contains(text, StringComparison.Ordinal);
            return sent with
            {
                Delivery = Delivery.DeliveredVerified,
                Effect = whole ? ActionEffect.Confirmed : ActionEffect.Partial,
                Typing = whole ? TypingOutcome.Confirmed : TypingOutcome.Contradicted,
                Count = whole ? new PartialCount(total, total) : null,
                Evidence = [new EvidenceItem(EditorReadback, whole ? $"the cell's editor holds the {total} typed code points" : $"the cell's editor shows \"{TextUnits.Slice(editor, 0, 200)}\"")],
                Hint = whole ? "The text is in the cell's open editor: enter, tab or a step on another cell keeps it, escape drops it." : "The cell's editor shows other text than typed. Do not retype; escape drops the edit.",
            };
        }
        // All at once; where an app's queue has an end, a long text goes in parts, each once the field shows the one before.
        async ValueTask<Outcome> SendAllAsync()
        {
            Outcome? last = null;
            var (at, seen) = (0, false);
            // Old text that typing replaces cannot be told from what arrived.
            var parts = accessibility.Platform == AccessibilityPlatform.Uia && before.IsKnown && (mode == TypingMode.Insert || before.Value!.Length == 0);
            while (true)
            {
                var end = parts && (at == 0 || seen) ? Math.Min(keys.Length, at + TypingRules.WindowsPart) : keys.Length;
                if (end < keys.Length && char.IsHighSurrogate(keys[end - 1])) end--;
                var part = await SendAsync(input, new TextInput(keys[at..end]) { Field = field.Identity }, window, allowed, deadline, ct).ConfigureAwait(false);
                // What went before a part that was refused did go: the read-back says how much.
                if (part.Delivery == Delivery.NotDelivered) return last is null ? part : last with { Hint = part.Hint };
                last = part;
                at = end;
                if (at == keys.Length || part.Refusal is not null) return part;
                Arrived.GetOrCreateValue(input).Value = seen = await ShowsAsync(at).ConfigureAwait(false);
            }
        }
        // Whether the field holds that many characters more: as long as they keep coming, it is waited for.
        async ValueTask<bool> ShowsAsync(int count)
        {
            var had = (kept ?? before.Value!).TrimEnd('\n').Length; // an empty rich text can hold a line break that goes with the first letter
            var (most, turn) = (0, 0);
            for (var until = DateTimeOffset.UtcNow + Patience(text.Length - count); ; await Task.Delay(Readback.Pause(turn++), ct).ConfigureAwait(false))
            {
                var more = await ValueAsync(accessibility, field, deadline, ct).ConfigureAwait(false) is { IsKnown: true } now ? now.Value!.Length - had : 0;
                if (more >= count) return true;
                if (more > most) (most, until) = (more, DateTimeOffset.UtcNow + Patience(text.Length - count + more));
                if (DateTimeOffset.UtcNow >= until || deadline.Expired) return false;
            }
        }
        // An app that is busy with a text can show nothing of it for a while: the more is missing, the longer.
        TimeSpan Patience(int arrived) => Readback.Window + TimeSpan.FromMilliseconds((double)(accessibility.Platform == AccessibilityPlatform.Uia ? TypingRules.WindowsThenMs : TypingRules.PerCharMs) * Math.Max(0, text.Length - arrived));
        // Each line in an element of its own: the text is in the ones around this, and what was in this one is at its ends.
        async ValueTask<bool> InElementsAroundAsync()
        {
            if (linesBefore is null || !after.IsKnown) return false;
            var lines = await LinesAroundAsync(accessibility, field.Identity, breaks, deadline, ct).ConfigureAwait(false);
            around = lines.Lines.Sum(l => l.Length + 1);
            if (olds.Any(old => Times(lines.Lines, text, old) > Times(linesBefore, text, old))) return inElements = true;
            next = lines.Next;
            if (string.Join('\n', lines.Lines.Skip(lines.At)) is var on && text.StartsWith(on, StringComparison.Ordinal)) inserted = on; // that much is there
            return false;
        }
        async ValueTask<bool> OpensEditorAsync() => opensEditor ??= await RoleOfAsync(accessibility, field.Identity, deadline, ct).ConfigureAwait(false) is { } role && TypingRules.OpensEditor.Contains(role);
        string Typed(string old, string now) => Inserted(old, now) is var plain && (kept is null || plain == text) ? plain
            : Inserted(kept, now) is var over && (over == text || now != old) ? over : "";
        // A number field shows the number, not the digits typed: 03 is 3.
        async ValueTask<bool> SameNumberAsync() => after.IsKnown && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var typed)
            && double.TryParse(after.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var shown) && typed == shown
            && (number ??= await RoleOfAsync(accessibility, field.Identity, deadline, ct).ConfigureAwait(false) == Role.SpinButton) == true;
        bool Holds() => sameNumber || inElements || (inserted is null ? after.Value!.Contains(text, StringComparison.Ordinal) : inserted == text);
        if (!after.IsKnown)
            return sent with { Effect = ActionEffect.Unverifiable, Typing = TypingOutcome.Unverifiable, Hint = $"field unreadable after typing ({after.Reason})" };
        if (Holds())
        {
            Arrived.GetOrCreateValue(input).Value = true;
            return sent with
            {
                Delivery = Delivery.DeliveredVerified,
                Effect = ActionEffect.Confirmed,
                Typing = TypingOutcome.Confirmed,
                Count = new PartialCount(total, total),
                Evidence = [new EvidenceItem("field_readback", sameNumber ? $"the field reads {after.Value}" : $"the field holds the {total} typed code points")],
                Hint = null,
            };
        }
        if (inserted is null || inserted.Length == 0)
            return sent with { Effect = ActionEffect.SuspectedNoop, Hint = "the field does not show the typed text; observe before retrying" };
        // Only part arrived: what was inserted is the start of the text.
        if (text.StartsWith(inserted, StringComparison.Ordinal))
        {
            var arrived = TextUnits.CodePoints(inserted);
            // Up to a line break, and nothing after it could be read: no sign that anything is missing.
            if (next == false)
                return sent with { Effect = ActionEffect.Unverifiable, Typing = TypingOutcome.Unverifiable, Hint = $"the first {arrived} of {total} code points are there; what follows a line break is in elements that could not be read. Read them before retyping." };
            return sent with
            {
                Effect = ActionEffect.Partial, Typing = TypingOutcome.Partial, Count = new PartialCount(arrived, total),
                Refusal = RefusalCode.TextDropped, Hint = $"{arrived} of {total} code points arrived",
            };
        }
        // The field changed to something else than typed (autocorrect, autocomplete, an input mask): reported, never retyped.
        return sent with
        {
            Delivery = Delivery.DeliveredVerified, Effect = ActionEffect.Partial, Typing = TypingOutcome.Contradicted,
            Evidence = [new EvidenceItem("field_readback", $"the field shows \"{TextUnits.Slice(inserted, 0, 200)}\" where the text was typed")],
            Hint = "The field shows other text than typed (autocorrect, autocomplete or an input mask). Do not retype; read the field and decide.",
        };
    }

    /// <summary>The part of <paramref name="after"/> that is not in <paramref name="before"/>: after less their common prefix and suffix.</summary>
    internal static string Inserted(string before, string after)
    {
        var prefix = 0;
        while (prefix < before.Length && prefix < after.Length && before[prefix] == after[prefix]) prefix++;
        var suffix = 0;
        while (suffix < before.Length - prefix && suffix < after.Length - prefix && before[^(suffix + 1)] == after[^(suffix + 1)]) suffix++;
        // Never split a surrogate pair at either edge.
        if (prefix > 0 && prefix < after.Length && char.IsLowSurrogate(after[prefix])) prefix--;
        return after.Substring(prefix, after.Length - prefix - suffix);
    }

    /// <summary>The evidence kind of text read back from a cell's open editor: the cell itself does not hold it yet.</summary>
    internal const string EditorReadback = "editor_readback";

    private static async ValueTask<Role?> RoleOfAsync(IAccessibilityBackend a11y, ElementIdentity id, Deadline d, CancellationToken ct) =>
        (await a11y.ReadTreeAsync(id.Window, new TreeQuery(MaxNodes: 1, Root: id), d, ct).ConfigureAwait(false)).Nodes is [var node, ..] ? node.Role.Role : null;

    /// <summary>
    /// The text of an element that holds a line (<see cref="TypingRules.LinePerElement"/>) with up to <paramref name="count"/> such lines
    /// on either side of it, where it is in them, and whether as many as asked could be read after it.
    /// </summary>
    private static async ValueTask<(List<string> Lines, int At, bool Next)> LinesAroundAsync(IAccessibilityBackend a11y, ElementIdentity id, int count, Deadline d, CancellationToken ct)
    {
        var nodes = (await a11y.ReadTreeAsync(id.Window, new TreeQuery(), d, ct).ConfigureAwait(false)).Nodes;
        if (nodes.FirstOrDefault(n => n.Identity.Key == id.Key) is not { } self) return ([], 0, false);
        var beside = nodes.Where(n => n.Parent == self.Parent).OrderBy(n => n.Index).ToList();
        var at = beside.IndexOf(self);
        List<string> lines = [];
        for (var i = at; i >= 0 && i >= at - count && await LineAsync(beside[i]).ConfigureAwait(false) is { } text; i--) lines.Insert(0, text);
        if (lines.Count == 0) return ([], 0, false);
        var (own, read) = (lines.Count - 1, 0);
        for (var i = at + 1; i < beside.Count && i <= at + count && await LineAsync(beside[i]).ConfigureAwait(false) is { } text; i++, read++) lines.Add(text);
        return (lines, own, read == count);

        async ValueTask<string?> LineAsync(ObservedNode n)
        {
            if (!TypingRules.LinePerElement.Contains(n.Role.Role)) return null;
            var value = n.Properties.GetValueOrDefault(Property.Value);
            if (value.IsUnknown && await a11y.ResolveAsync(n.Identity, d, ct).ConfigureAwait(false) is { IsKnown: true } live) value = await ValueAsync(a11y, live.Value!, d, ct).ConfigureAwait(false);
            return value.IsKnown ? Plain(value.Value!) : value.IsAbsent ? "" : null;
        }
    }

    /// <summary>The text with every line break as a line feed, and every space a field may show for a typed one as that.</summary>
    private static string Plain(string s)
    {
        s = TextUnits.Lines(s);
        foreach (var space in TypingRules.SameSpace) s = s.Replace(space, ' ');
        return s;
    }

    /// <summary>How often whole lines are <paramref name="old"/> with <paramref name="text"/> put in somewhere.</summary>
    private static int Times(List<string> lines, string text, string old)
    {
        var parts = text.Split('\n');
        var times = 0;
        for (var i = 0; i + parts.Length <= lines.Count; i++)
        {
            // The first line is old's start with the text's first line, the last one the text's last line with old's end.
            var (first, last) = (lines[i], lines[i + parts.Length - 1]);
            if (!first.EndsWith(parts[0], StringComparison.Ordinal) || !last.StartsWith(parts[^1], StringComparison.Ordinal)) continue;
            if (first[..^parts[0].Length] + last[parts[^1].Length..] == old && lines.Skip(i + 1).Take(parts.Length - 2).SequenceEqual(parts.Skip(1).Take(parts.Length - 2))) times++;
        }
        return times;
    }

    /// <summary>The text of the element that took the keyboard from a cell in the same window; null when none did.</summary>
    private static async ValueTask<string?> EditorTextAsync(IAccessibilityBackend a11y, ElementIdentity cell, Deadline d, CancellationToken ct)
    {
        var focused = await a11y.FocusedAsync(d, ct).ConfigureAwait(false);
        if (!focused.IsKnown || focused.Value!.Identity is not { IsWindowOnly: false } id || id.Window != cell.Window || id.Key == cell.Key
            || TypingRules.OpensEditor.Contains(focused.Value.Role.Role)) return null;
        var live = await a11y.ResolveAsync(id, d, ct).ConfigureAwait(false);
        return live.IsKnown && await ValueAsync(a11y, live.Value!, d, ct).ConfigureAwait(false) is { IsKnown: true } value ? Plain(value.Value!) : null;
    }

    private static async ValueTask<Evidence<string>> ValueAsync(IAccessibilityBackend a11y, LiveElement field, Deadline d, CancellationToken ct) =>
        (await a11y.ReadPropertiesAsync(field, [Property.Value], d, ct).ConfigureAwait(false))[Property.Value];

    /// <summary>The value without its selected part; null when nothing is selected or the field does not say.</summary>
    private static async ValueTask<string?> UnselectedAsync(IAccessibilityBackend a11y, LiveElement field, string value, Deadline d, CancellationToken ct)
    {
        var selection = await a11y.TextAsync(field, TextOperation.ReadSelection, default, d, ct).ConfigureAwait(false);
        if (selection is not { IsKnown: true, Value: { Start: { } start, Length: { } length } } || length <= 0 || start < 0 || start + length > TextUnits.CodePoints(value)) return null;
        return value[..TextUnits.Utf16Index(value, start)] + value[TextUnits.Utf16Index(value, start + length)..];
    }

    /// <summary>Empties the field for a replace, or leaves its content selected so typing replaces it; a refusal when neither works.</summary>
    private static async ValueTask<Outcome?> ClearAsync(IAccessibilityBackend a11y, LiveElement field, Evidence<string> before, Deadline d, CancellationToken ct)
    {
        var set = await a11y.PerformAsync(field, new AccessibleActionRequest(AccessibleAction.SetValue, ""), d, ct).ConfigureAwait(false);
        if (set.Delivery == Delivery.DeliveryUncertain) return set;
        if (set.Effect == ActionEffect.Confirmed) return null;
        // A secure field's set_value cannot be read back: delivered is as much as there is.
        if (set.Delivery != Delivery.NotDelivered && before.IsAbsent && before.Reason == TextOperations.SecureReason) return null;
        // A field can answer being emptied with a text of its own (a box that takes the first of its list): what it holds now is selected.
        if (set.Delivery != Delivery.NotDelivered) before = await ValueAsync(a11y, field, d, ct).ConfigureAwait(false);
        if (before.IsKnown)
        {
            var all = TextUnits.CodePoints(before.Value!);
            var selected = await a11y.TextAsync(field, TextOperation.SelectRange, new TextTarget(0, all), d, ct).ConfigureAwait(false);
            if (selected.IsKnown) return null;
        }
        return Outcome.Refused(RefusalCode.ActionUnsupported, "text.replace", "The field's content can neither be set nor selected, so it cannot be replaced; nothing typed. Type with mode insert, or select the text with keys first.");
    }
}
