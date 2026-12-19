using System.Globalization;

namespace HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>The input kinds the generated ladders are keyed by.</summary>
public enum InputKind
{
    Keyboard,
    Text,
    Pointer,
}

/// <summary>A route chosen for one request, or the refusal when none fits.</summary>
public readonly record struct InputPlan(InputRoute? Route, RefusalCode? Refusal, string Detail)
{
    public bool Chosen => Route is not null;
}

/// <summary>
/// Chooses the route for one physical request from the generated ladders (spec <c>ladders</c>): background
/// routes first (they have no effects), then the foreground ones; the first that this session offers and whose
/// effects the policy allows wins. Shortcuts on the generated blocked list are refused unless authorized.
/// Nothing here sends input: backends run the chosen route.
/// </summary>
public static class InputPlanner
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

    /// <summary>Whether a chord is on this OS's generated blocked list (key equal, held modifiers a superset).</summary>
    public static bool IsBlocked(string os, KeyChordInput chord)
    {
        ArgumentNullException.ThrowIfNull(chord);
        var list = os switch { "windows" => BlockedCombos.Windows, "macos" => BlockedCombos.MacOs, _ => BlockedCombos.Linux };
        var held = chord.Modifiers.Select(Generic).ToHashSet();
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
public static class TextTyping
{
    public static async ValueTask<Outcome> TypeAsync(IInputBackend input, IAccessibilityBackend accessibility, LiveElement field, WindowId window, string text,
        Effect allowed, Deadline deadline, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(accessibility);
        ArgumentException.ThrowIfNullOrEmpty(text);
        var before = (await accessibility.ReadPropertiesAsync(field, [Property.Value], deadline, ct).ConfigureAwait(false))[Property.Value];
        var sent = await input.SendAsync(new TextInput(text), window, allowed, deadline, ct).ConfigureAwait(false);
        if (sent.Delivery == Delivery.NotDelivered) return sent;
        if (before.IsAbsent && before.Reason == "secure: never read")
            return sent with { Effect = ActionEffect.Unverifiable, Hint = "Secure field: the value is never read back." };
        var after = (await accessibility.ReadPropertiesAsync(field, [Property.Value], deadline, ct).ConfigureAwait(false))[Property.Value];
        if (!after.IsKnown) return sent with { Effect = ActionEffect.Unverifiable, Hint = $"field unreadable after typing ({after.Reason})" };
        if (after.Value!.Contains(text, StringComparison.Ordinal) && (!before.IsKnown || after.Value != before.Value))
            return sent with
            {
                Delivery = Delivery.DeliveredVerified,
                Effect = ActionEffect.Confirmed,
                Evidence = [new EvidenceItem("field_readback", $"the field holds the {TextUnits.CodePoints(text)} typed code points")],
                Hint = null,
            };
        var arrived = 0;
        for (var n = text.Length; n > 0; n--)
            if (after.Value.Contains(text[..n], StringComparison.Ordinal) && (!before.IsKnown || !before.Value!.Contains(text[..n], StringComparison.Ordinal))) { arrived = TextUnits.CodePoints(text[..n]); break; }
        return arrived == 0
            ? sent with { Effect = ActionEffect.SuspectedNoop, Hint = "the field does not show the typed text; observe before retrying" }
            : sent with { Effect = ActionEffect.Partial, Refusal = RefusalCode.TextDropped, Hint = $"{arrived} of {TextUnits.CodePoints(text)} code points arrived" };
    }
}
