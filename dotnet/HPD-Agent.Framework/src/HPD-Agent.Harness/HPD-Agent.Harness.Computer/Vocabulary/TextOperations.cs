using System.Globalization;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>Code points, the unit the model sees (spec <c>text.units.canonical</c>), and conversions to UTF-16.</summary>
public static class TextUnits
{
    public static int CodePoints(string s)
    {
        ArgumentNullException.ThrowIfNull(s);
        var n = 0;
        for (var i = 0; i < s.Length; i++, n++)
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
        return n;
    }

    /// <summary>The UTF-16 index of code point <paramref name="codePoint"/> (clamped to the end).</summary>
    public static int Utf16Index(string s, int codePoint)
    {
        ArgumentNullException.ThrowIfNull(s);
        var i = 0;
        for (var n = 0; n < codePoint && i < s.Length; n++)
            i += char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]) ? 2 : 1;
        return i;
    }

    /// <summary>The code-point index of UTF-16 index <paramref name="utf16"/>.</summary>
    public static int CodePointIndex(string s, int utf16) => CodePoints(s[..Math.Clamp(utf16, 0, s.Length)]);

    /// <summary>Code points [start, start + length) of <paramref name="s"/>, clamped.</summary>
    public static string Slice(string s, int start, int length)
    {
        var a = Utf16Index(s, start);
        var b = Utf16Index(s, start + length);
        return s[a..b];
    }
}

/// <summary>What a text operation is given: a code-point range and, for writes, the unique text at it.</summary>
public readonly record struct TextTarget(int Start, int Length, string Substring = "");

/// <summary>
/// A text operation's answer: <see cref="Text"/> for text, <see cref="Start"/>/<see cref="Length"/> for a range,
/// <see cref="Start"/> for an offset, <see cref="Length"/> for a count, <see cref="Route"/> for a write.
/// </summary>
public sealed record TextAnswer(string? Text = null, int Start = 0, int Length = 0, string? Route = null);

/// <summary>A page of text (spec: at most 4000 code points, with the total and where the next page starts).</summary>
public sealed record TextPage(string Text, int Start, int Total)
{
    public int? Next => Start + TextUnits.CodePoints(Text) < Total ? Start + TextUnits.CodePoints(Text) : null;
}

/// <summary>
/// Runs text operations through the generated per-OS steps (<c>text.operations</c>), and the shared parts every
/// OS uses: paging, select by unique text, set caret, each write read back through its proof operation.
/// Backends supply only "run this one step".
/// </summary>
public static class TextOperations
{
    /// <summary>The reason a backend gives for not reading a secure element.</summary>
    public const string SecureReason = "secure: never read";

    public const int PageSize = 4000;

    /// <summary>The longest text searched for a selection target.</summary>
    public const int SearchLimit = 1_000_000;

    public static async ValueTask<Evidence<TextAnswer>> RunAsync(
        AccessibilityPlatform platform, TextOperation operation, Func<TextRoute, ValueTask<Evidence<TextAnswer>>> step)
    {
        ArgumentNullException.ThrowIfNull(step);
        var routes = NativeTextRoutes.For(platform, operation).ToList();
        var token = TextOperationInfo.Token(operation);
        if (routes.Count == 0) return Evidence<TextAnswer>.Absent($"{token} is not exposed on {platform}");
        string? unknown = null;
        foreach (var route in routes)
        {
            var e = await step(route).ConfigureAwait(false);
            if (e.IsKnown) return e;
            if (e.IsAbsent && e.Reason == SecureReason) return e;
            if (e.IsUnknown) unknown ??= e.Reason ?? "unreadable";
        }
        return unknown is not null ? Evidence<TextAnswer>.Unknown(unknown) : Evidence<TextAnswer>.Absent($"{token}: no step answered");
    }

    /// <summary>A page; Unknown if the length changed during the read (spec text.rules).</summary>
    public static async ValueTask<Evidence<TextPage>> ReadAsync(IAccessibilityBackend backend, LiveElement element, int start, int max, Deadline deadline, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (start < 0 || max <= 0) return Evidence<TextPage>.Absent("start must be >= 0 and max > 0");
        max = Math.Min(max, PageSize);
        var before = await backend.TextAsync(element, TextOperation.Length, default, deadline, ct).ConfigureAwait(false);
        if (!before.IsKnown) return Fail<TextPage>(before);
        var total = before.Value!.Length;
        if (start > total) return Evidence<TextPage>.Absent($"start {start} is past the end ({total})");
        var read = await backend.TextAsync(element, TextOperation.ReadRange, new TextTarget(start, Math.Min(max, total - start)), deadline, ct).ConfigureAwait(false);
        if (!read.IsKnown) return Fail<TextPage>(read);
        var after = await backend.TextAsync(element, TextOperation.Length, default, deadline, ct).ConfigureAwait(false);
        if (!after.IsKnown) return Fail<TextPage>(after);
        if (after.Value!.Length != total) return Evidence<TextPage>.Unknown($"the text changed during the read ({total} -> {after.Value.Length})");
        return Evidence<TextPage>.Known(new TextPage(read.Value!.Text ?? "", start, total));
    }

    /// <summary>The whole text, page by page, up to <see cref="SearchLimit"/>.</summary>
    public static async ValueTask<Evidence<string>> ReadAllAsync(IAccessibilityBackend backend, LiveElement element, Deadline deadline, CancellationToken ct = default)
    {
        var sb = new System.Text.StringBuilder();
        int? next = 0;
        int? total = null;
        while (next is { } at)
        {
            var page = await ReadAsync(backend, element, at, PageSize, deadline, ct).ConfigureAwait(false);
            if (!page.IsKnown) return Fail<string>(page);
            if (total is { } t && t != page.Value!.Total) return Evidence<string>.Unknown("the text changed during the read");
            total = page.Value!.Total;
            if (total > SearchLimit) return Evidence<string>.Absent($"text longer than {SearchLimit} code points");
            sb.Append(page.Value.Text);
            next = page.Value.Next;
        }
        return Evidence<string>.Known(sb.ToString());
    }

    /// <summary>Selects the one occurrence of <paramref name="text"/>; refused when it is absent or repeated; proven by reading the selection back.</summary>
    public static async ValueTask<Outcome> SelectAsync(IAccessibilityBackend backend, LiveElement element, string text, Deadline deadline, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        const string route = "text.select_range";
        var all = await ReadAllAsync(backend, element, deadline, ct).ConfigureAwait(false);
        if (!all.IsKnown) return Unreadable(route, all);
        var at = all.Value!.IndexOf(text, StringComparison.Ordinal);
        if (at < 0) return Outcome.Refused(RefusalCode.TextNotFound, route);
        if (all.Value.IndexOf(text, at + 1, StringComparison.Ordinal) >= 0) return Outcome.Refused(RefusalCode.TextAmbiguous, route);
        var target = new TextTarget(TextUnits.CodePointIndex(all.Value, at), TextUnits.CodePoints(text), text);
        return await WriteAsync(backend, element, TextOperation.SelectRange, target, deadline, ct,
            got => got.Start == target.Start && got.Length == target.Length,
            got => $"selected {got.Start}+{got.Length}, the {target.Length} code points of the requested text at {target.Start}").ConfigureAwait(false);
    }

    /// <summary>Puts the caret at a code-point offset; proven by reading the caret back.</summary>
    public static async ValueTask<Outcome> SetCaretAsync(IAccessibilityBackend backend, LiveElement element, int offset, Deadline deadline, CancellationToken ct = default)
    {
        const string route = "text.set_caret";
        var all = await ReadAllAsync(backend, element, deadline, ct).ConfigureAwait(false);
        if (!all.IsKnown) return Unreadable(route, all);
        var total = TextUnits.CodePoints(all.Value!);
        if (offset < 0 || offset > total) return Outcome.Refused(RefusalCode.TextNotFound, route, $"offset {offset} is outside 0..{total}");
        var target = new TextTarget(offset, 0, UniqueFrom(all.Value!, TextUnits.Utf16Index(all.Value!, offset)));
        return await WriteAsync(backend, element, TextOperation.SetCaret, target, deadline, ct,
            got => got.Start == offset, got => $"caret at {got.Start}").ConfigureAwait(false);
    }

    /// <summary>The shortest text starting at <paramref name="utf16"/> that occurs once ("" at the end): how UIA finds a position.</summary>
    internal static string UniqueFrom(string s, int utf16)
    {
        for (var len = 1; utf16 + len <= s.Length; len++)
        {
            var piece = s.Substring(utf16, len);
            if (s.IndexOf(piece, StringComparison.Ordinal) == utf16 && s.IndexOf(piece, utf16 + 1, StringComparison.Ordinal) < 0) return piece;
        }
        return utf16 >= s.Length ? "" : s[utf16..];
    }

    private static async ValueTask<Outcome> WriteAsync(IAccessibilityBackend backend, LiveElement element, TextOperation write, TextTarget target, Deadline deadline, CancellationToken ct,
        Func<TextAnswer, bool> holds, Func<TextAnswer, string> describe)
    {
        var token = "text." + TextOperationInfo.Token(write);
        var sent = await backend.TextAsync(element, write, target, deadline, ct).ConfigureAwait(false);
        if (sent.IsAbsent) return sent.Reason == SecureReason ? Outcome.Refused(RefusalCode.SecureText, token) : Outcome.Refused(RefusalCode.ActionUnsupported, token, sent.Reason);
        var route = sent.IsKnown ? $"{token}:{sent.Value!.Route}" : token;
        if (!sent.IsKnown) return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: $"the write's result is unknown ({sent.Reason}); read before retrying");
        var proof = TextOperationInfo.Proof(write) ?? throw new InvalidOperationException($"{token} has no proof operation.");
        var back = await backend.TextAsync(element, proof, default, deadline, ct).ConfigureAwait(false);
        if (!back.IsKnown) return new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, route, [], Hint: $"read-back unavailable ({back.Reason})");
        return holds(back.Value!)
            ? new Outcome(Delivery.DeliveredVerified, ActionEffect.Confirmed, route, [new EvidenceItem(TextOperationInfo.Token(proof), describe(back.Value!))])
            : new Outcome(Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop, route, [],
                Hint: $"read back {back.Value!.Start}+{back.Value.Length}, asked {target.Start}+{target.Length}; observe before retrying");
    }

    private static Outcome Unreadable<T>(string route, Evidence<T> e) =>
        e.IsAbsent && e.Reason == SecureReason ? Outcome.Refused(RefusalCode.SecureText, route)
        : e.IsAbsent ? Outcome.Refused(RefusalCode.ActionUnsupported, route, e.Reason)
        : new Outcome(Delivery.NotDelivered, ActionEffect.Refused, route, [], RefusalCode.StaleElement, $"the text could not be read ({e.Reason}); nothing sent");

    private static Evidence<T> Fail<T>(Evidence<TextAnswer> e) => e.IsAbsent ? Evidence<T>.Absent(e.Reason) : Evidence<T>.Unknown(e.Reason);

    private static Evidence<T> Fail<T>(Evidence<TextPage> e) => e.IsAbsent ? Evidence<T>.Absent(e.Reason) : Evidence<T>.Unknown(e.Reason);

    internal static string Show(int n) => n.ToString(CultureInfo.InvariantCulture);
}
