using System.Globalization;

namespace HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>
/// What a text looks like, in canonical terms (spec <c>text.formats</c>): <c>bold</c>, <c>subscript</c>, <c>size 24</c>. A list of
/// them describes a run; two lists compare by their words.
/// </summary>
internal static class TextFormats
{
    /// <summary>Runs read of one text at most.</summary>
    public const int MaxRuns = 200;

    /// <summary>The formats that platform's text attributes amount to.</summary>
    public static IReadOnlyList<string> Of(AccessibilityPlatform platform, IReadOnlyDictionary<string, string> attributes)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        var formats = new List<string>();
        foreach (var rule in TextFormatRules.All)
        {
            if (rule.Platform != platform || Array.Find(rule.Attributes, attributes.ContainsKey) is not { } name) continue;
            var value = attributes[name].Trim();
            if (rule.Value == TextFormatValue.None) { if (Holds(rule, value)) formats.Add(rule.Token); }
            else if (!rule.NotIn.Contains(value, StringComparer.OrdinalIgnoreCase) && (rule.Value == TextFormatValue.Color ? Color(value) : value) is { Length: > 0 } shown) formats.Add($"{rule.Token} {shown}");
        }
        return formats;
    }

    /// <summary>The format of a paragraph with a bullet or a number that the app keeps out of its text: only how long it is can be told.</summary>
    internal static string ListMark(int characters) => $"bullet/number ({characters} character{(characters == 1 ? "" : "s")})";

    /// <summary>The format of a paragraph seen to have none.</summary>
    internal const string NoListMark = "bullet/number none";

    /// <summary>The format of a paragraph without text, of which the app says nothing of a bullet or number.</summary>
    internal const string UnknownListMark = "bullet/number unknown until there is text";

    /// <summary>The format of a paragraph whose first letter is that far right of its text area's edge, as shown on the screen.</summary>
    internal static string FromLeft(int pixels) => $"{FromLeftToken} {pixels}px";

    private const string FromLeftToken = "text_from_left";

    /// <summary>
    /// The lines around a cell (spec <c>tables.borders</c>), sides alike together: <c>borders left right 0.05pt / top 0.75pt</c>,
    /// or <c>borders none</c>. Null when the attributes say nothing of lines.
    /// </summary>
    internal static string? Borders(IReadOnlyDictionary<string, string> attributes)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        if (!AtspiCellBorders.Sides.Any(s => attributes.ContainsKey(s.Attribute))) return null;
        var lines = AtspiCellBorders.Sides.Select(s => (s.Side, Line: Line(attributes.GetValueOrDefault(s.Attribute) ?? ""))).Where(s => s.Line is not null)
            .GroupBy(s => s.Line, StringComparer.Ordinal).Select(g => $"{string.Join(' ', g.Select(s => s.Side))} {g.Key}").ToList();
        return $"{BordersToken} {(lines.Count == 0 ? "none" : string.Join(" / ", lines))}";

        static string? Line(string value)
        {
            var parts = value.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0].Trim(), p => p[1].Trim(), StringComparer.Ordinal);
            double Of(string key) => parts.TryGetValue(key, out var said) && double.TryParse(said, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : 0;
            var (outer, inner) = (Of(AtspiCellBorders.Width), Of(AtspiCellBorders.Inner));
            if (outer + inner <= 0) return null;
            var points = Math.Max(0.05, Math.Round((outer + inner) * 72 / 2540 * 20) / 20); // the steps apps offer
            var color = (int)Of(AtspiCellBorders.Color) & 0xffffff;
            return string.Create(CultureInfo.InvariantCulture, $"{points:0.##}pt{(inner > 0 ? " double" : "")}{(color != 0 ? $" #{color:x6}" : "")}");
        }
    }

    private const string BordersToken = "borders", HighlightToken = "highlight";

    /// <summary>Whether a format is seen of a cell or text with nothing in it.</summary>
    internal static bool ShowsWhenEmpty(string format) => Kind(format) is BordersToken or HighlightToken;

    private static string Kind(string format) => format.IndexOf(' ', StringComparison.Ordinal) is var i and > 0 ? format[..i] : format;

    private static bool Holds(TextFormatRule rule, string value)
    {
        if (rule.In.Contains(value, StringComparer.OrdinalIgnoreCase)) return true;
        if (rule.NotIn.Length > 0) return !rule.NotIn.Contains(value, StringComparer.OrdinalIgnoreCase);
        // "-8%", "600", "3pt": the number a value starts with.
        var digits = value.AsSpan()[..(value.AsSpan().IndexOfAnyExcept("+-.0123456789") is var i and >= 0 ? i : value.Length)];
        if (!double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return false;
        return (rule.AtLeast is { } least && number >= least) || (rule.Sign != 0 && Math.Sign(number) == rule.Sign);
    }

    /// <summary><c>255,0,0</c>, <c>rgb(255, 0, 0)</c> and GTK's 16-bit <c>65535,0,0</c> as <c>#ff0000</c>; null for none (transparent) and for what is no colour.</summary>
    private static string? Color(string value)
    {
        var numbers = System.Text.RegularExpressions.Regex.Matches(value, @"\d+(\.\d+)?").Select(m => double.Parse(m.Value, CultureInfo.InvariantCulture)).ToList();
        if (numbers.Count is not (3 or 4) || numbers is [_, _, _, 0]) return null;
        if (numbers.Take(3).Any(n => n > 255)) for (var i = 0; i < 3; i++) numbers[i] /= 257;
        return "#" + string.Concat(numbers.Take(3).Select(n => ((int)Math.Clamp(Math.Round(n), 0, 255)).ToString("x2", CultureInfo.InvariantCulture)));
    }

    /// <summary>
    /// What a run has that another formatting does not, and what it lacks: <c>bold, not italic, size 24</c>. A format with a value
    /// has only its own shown.
    /// </summary>
    public static string Difference(IReadOnlyList<string> of, IReadOnlyList<string> from)
    {
        ArgumentNullException.ThrowIfNull(of);
        ArgumentNullException.ThrowIfNull(from);
        var kinds = of.Select(Kind).ToHashSet(StringComparer.Ordinal);
        return string.Join(", ", of.Except(from).Concat(from.Where(f => !kinds.Contains(Kind(f))).Select(f => "not " + Kind(f))));
    }

    /// <summary>What all of these formattings have, and the kinds they differ in: <c>bold, font Arial, mixed size</c>.</summary>
    public static string Common(IReadOnlyList<IReadOnlyList<string>> of)
    {
        ArgumentNullException.ThrowIfNull(of);
        var all = of.SelectMany(f => f).Distinct(StringComparer.Ordinal).ToList();
        var shared = all.Where(f => of.All(o => o.Contains(f))).ToList();
        return string.Join(", ", shared.Concat(all.Except(shared).Select(f => "mixed " + Kind(f)).Distinct(StringComparer.Ordinal)));
    }

    /// <summary>
    /// Between two readings of one text whose words stayed the same: each part whose formatting changed, and how. Empty when none
    /// did, or when the text itself is another.
    /// </summary>
    public static IReadOnlyList<(string Text, string Change)> Changes(IReadOnlyList<TextPiece> before, IReadOnlyList<TextPiece> after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var changes = new List<(string Text, string Change)>();
        if (string.Concat(before.Select(p => p.Text)) != string.Concat(after.Select(p => p.Text))) return changes;
        // What only one of the readings says is no change.
        var half = before.Concat(after).Any(p => p.ParagraphUnknown);
        for (int a = 0, b = 0, at = before.Count > 0 ? before[0].Start : 0; a < before.Count && b < after.Count;)
        {
            int endA = before[a].Start + before[a].Length, endB = after[b].Start + after[b].Length, end = Math.Min(endA, endB);
            var how = Difference(Kept(after[b]), Kept(before[a]));
            if (how.Length > 0 && end > at)
            {
                var part = TextUnits.Slice(after[b].Text, at - after[b].Start, end - at);
                if (changes is [.., var last] && last.Change == how) changes[^1] = (last.Text + part, how);
                else changes.Add((part, how));
            }
            else if (end > at && changes.Count > 0) changes.Add(("", "")); // parts that are apart stay apart
            at = end;
            if (endA == end) a++;
            if (endB == end) b++;
        }
        return changes.Where(c => c.Change.Length > 0).ToList();

        // Pixels change with the zoom too, which an opening side panel is enough for.
        IReadOnlyList<string> Kept(TextPiece piece) => [.. (piece.Format ?? []).Where(f => Kind(f) is var kind && kind != FromLeftToken && f != UnknownListMark && (!half || !TextFormatRules.OfParagraph.Contains(kind)))];
    }
}

/// <summary>
/// Puts characters together into the pieces a reader sees: characters on one line that follow each other. A space inside a line
/// stays in its piece; a gap wider than one and a half line heights, a step back or another line starts a new one.
/// </summary>
internal sealed class TextPlacer
{
    private readonly List<TextPiece> _pieces = [];
    private readonly System.Text.StringBuilder _text = new();
    private Rect _bounds;
    private int _start, _end;
    private bool _space;

    public void Space(bool lineEnd)
    {
        if (lineEnd) Close();
        else _space = true;
    }

    public void Add(int index, string character, Rect at)
    {
        if (at.Width <= 0 || at.Height <= 0) return; // not drawn
        if (_text.Length > 0)
        {
            var right = _bounds.X + _bounds.Width;
            var line = Math.Min(_bounds.Height, at.Height);
            var overlap = Math.Min(_bounds.Y + _bounds.Height, at.Y + at.Height) - Math.Max(_bounds.Y, at.Y);
            // A word joined to the one before it without a space is a label of its own when more than a letter's room is between them.
            var gap = _space ? 1.5 * line : 0.5 * line;
            if (overlap < line / 2 || at.X < right - line || at.X - right > gap) Close();
        }
        if (_text.Length == 0) (_start, _bounds) = (index, at);
        else
        {
            if (_space) _text.Append(' ');
            double x = Math.Min(_bounds.X, at.X), y = Math.Min(_bounds.Y, at.Y);
            _bounds = new Rect(x, y, Math.Max(_bounds.X + _bounds.Width, at.X + at.Width) - x, Math.Max(_bounds.Y + _bounds.Height, at.Y + at.Height) - y);
        }
        _space = false;
        _text.Append(character);
        _end = index + 1;
    }

    public IReadOnlyList<TextPiece> Done()
    {
        Close();
        return _pieces;
    }

    private void Close()
    {
        if (_text.Length > 0) _pieces.Add(new TextPiece(_start, _end - _start, _text.ToString(), _bounds));
        _text.Clear();
        _space = false;
    }
}
