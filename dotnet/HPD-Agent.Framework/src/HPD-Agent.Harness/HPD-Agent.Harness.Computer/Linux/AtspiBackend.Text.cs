using HPD.Agent.ToolHarness.Computer.Linux.Atspi.Bindings;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Linux;

internal sealed partial class AtspiBackend
{
    /// <summary>Text steps this backend runs; a unit test checks the generated routes against it.</summary>
    internal static readonly HashSet<string> HandledTextMembers = new(StringComparer.Ordinal)
    {
        "Text.CharacterCount", "Text.GetText", "Text.GetSelection", "Text.CaretOffset",
        "Text.SetSelection", "Text.AddSelection", "Text.SetCaretOffset",
        "Text.GetBoundedRanges", "Text.GetRangeExtents", "Text.GetOffsetAtPoint", "Text.ScrollSubstringTo", "Text.GetCharacterExtents",
        "Text.GetAttributeRun",
    };

    // AT-SPI Text offsets count characters, i.e. code points (spec text.units.atspi): no conversion.
    public ValueTask<Evidence<TextAnswer>> TextAsync(LiveElement element, TextOperation operation, TextTarget target, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (element is not AtspiElement el) throw new ArgumentException("Not an AT-SPI element.", nameof(element));
        return TextOperations.RunAsync(AccessibilityPlatform.Atspi, operation, async route =>
        {
            var member = $"{route.Owner}.{route.Member}";
            if (!HandledTextMembers.Contains(member)) return Evidence<TextAnswer>.Unknown($"text step {member} not handled by the AT-SPI backend");
            var f = await AtspiNodeFacts.ReadAsync(_places, el.Facts.Bus, el.Facts.Path, el.Facts.ParentRole, deadline, cancellationToken).ConfigureAwait(false);
            if (f.NativeRole is null) return Evidence<TextAnswer>.Absent("gone");
            if (SecureOrUnknown(f)) return Evidence<TextAnswer>.Absent(TextOperations.SecureReason);
            if (!f.Implements("Text")) return Evidence<TextAnswer>.Absent("no Text interface");
            var t = new Text(_a11y, f.Bus, f.Path);
            var space = AtspiSpace.Screen;
            if (route.Member is "GetBoundedRanges" or "GetRangeExtents" or "GetOffsetAtPoint" or "GetCharacterExtents")
            {
                if (await _places.SpaceAsync(f.Bus, f.Path, null, deadline, cancellationToken).ConfigureAwait(false) is not { } known) return Evidence<TextAnswer>.Unknown("the app does not say where on the screen its text is");
                space = known;
            }
            async Task<Evidence<TextAnswer>> Run<T>(Func<Task<T>> call, Func<T, TextAnswer> map) =>
                (await AtspiCall.Run(call, deadline, cancellationToken).ConfigureAwait(false)).Map(map);
            switch (route.Member)
            {
                case "CharacterCount": return await Run(t.GetCharacterCountAsync, n => new TextAnswer(Length: n)).ConfigureAwait(false);
                case "GetText": return await Run(() => t.GetTextAsync(target.Start, target.Start + target.Length), s => new TextAnswer(Text: s, Start: target.Start)).ConfigureAwait(false);
                case "CaretOffset": return await Run(t.GetCaretOffsetAsync, c => new TextAnswer(Start: c)).ConfigureAwait(false);
                case "GetSelection":
                {
                    var n = await AtspiCall.Run(t.GetNSelectionsAsync, deadline, cancellationToken).ConfigureAwait(false);
                    if (!n.IsKnown) return n.IsAbsent ? Evidence<TextAnswer>.Absent(n.Reason) : Evidence<TextAnswer>.Unknown(n.Reason);
                    if (n.Value == 0) return await Run(t.GetCaretOffsetAsync, c => new TextAnswer(Start: c, Length: 0)).ConfigureAwait(false); // nothing selected: the caret
                    return await Run(() => t.GetSelectionAsync(0), r => new TextAnswer(Start: r.Item1, Length: r.Item2 - r.Item1)).ConfigureAwait(false);
                }
                case "SetSelection":
                {
                    var n = await AtspiCall.Run(t.GetNSelectionsAsync, deadline, cancellationToken).ConfigureAwait(false);
                    if (!n.IsKnown || n.Value == 0) return Evidence<TextAnswer>.Absent("no selection to set; add one"); // the next step adds
                    return await Write(() => t.SetSelectionAsync(0, target.Start, target.Start + target.Length), member).ConfigureAwait(false);
                }
                case "AddSelection": return await Write(() => t.AddSelectionAsync(target.Start, target.Start + target.Length), member).ConfigureAwait(false);
                case "SetCaretOffset": return await Write(() => t.SetCaretOffsetAsync(target.Start), member).ConfigureAwait(false);
                case "GetBoundedRanges":
                {
                    if (!f.Bounds.IsKnown) return Evidence<TextAnswer>.Unknown("the element's extents are unknown");
                    var b = f.Bounds.Value;
                    // Unclipped (ATSPI_TEXT_CLIP_NONE): GTK 3 drops the last character when clipped (spec note).
                    var ranges = await AtspiCall.Run(() => t.GetBoundedRangesAsync((int)(b.X - space.X), (int)(b.Y - space.Y), (int)b.Width, (int)b.Height, space.Coordinates, 0, 0), deadline, cancellationToken).ConfigureAwait(false);
                    if (!ranges.IsKnown) return ranges.IsAbsent ? Evidence<TextAnswer>.Absent(ranges.Reason) : Evidence<TextAnswer>.Unknown(ranges.Reason);
                    if (ranges.Value!.Length == 0) return Evidence<TextAnswer>.Known(new TextAnswer(Start: 0, Length: 0));
                    var start = ranges.Value.Min(r => r.Item1);
                    var end = ranges.Value.Max(r => r.Item2);
                    return Evidence<TextAnswer>.Known(new TextAnswer(Start: start, Length: end - start));
                }
                case "GetRangeExtents" when target.Length <= 300 && await FirstLetterAsync(t, f, deadline, cancellationToken).ConfigureAwait(false) is { Mark: > 0 and var mark }:
                {
                    Rect? all = null; // letter by letter: a range that ends past the text's own length is refused
                    for (var i = target.Start; i < target.Start + target.Length; i++)
                    {
                        var index = i + mark;
                        var e = await AtspiCall.Run(() => t.GetCharacterExtentsAsync(index, space.Coordinates), deadline, cancellationToken).ConfigureAwait(false);
                        if (!e.IsKnown) return e.IsAbsent ? Evidence<TextAnswer>.Absent(e.Reason) : Evidence<TextAnswer>.Unknown(e.Reason);
                        if (e.Value is not { Item3: > 0, Item4: > 0 }) continue;
                        var box = space.ToScreen(e.Value);
                        if (all is not { } so) { all = box; continue; }
                        double x = Math.Min(so.X, box.X), y = Math.Min(so.Y, box.Y);
                        all = new Rect(x, y, Math.Max(so.X + so.Width, box.X + box.Width) - x, Math.Max(so.Y + so.Height, box.Y + box.Height) - y);
                    }
                    return all is null ? Evidence<TextAnswer>.Unknown("the app gives these letters no place") : Evidence<TextAnswer>.Known(new TextAnswer(Start: target.Start, Length: target.Length, Bounds: all));
                }
                case "GetRangeExtents":
                    return await Run(() => t.GetRangeExtentsAsync(target.Start, target.Start + target.Length, space.Coordinates), e => new TextAnswer(Start: target.Start, Length: target.Length, Bounds: space.ToScreen(e))).ConfigureAwait(false);
                case "GetOffsetAtPoint":
                {
                    var at = await AtspiCall.Run(() => t.GetOffsetAtPointAsync((int)Math.Round(target.X - space.X), (int)Math.Round(target.Y - space.Y), space.Coordinates), deadline, cancellationToken).ConfigureAwait(false);
                    if (at.IsKnown && at.Value < 0) return Evidence<TextAnswer>.Absent("no character at the point");
                    return at.Map(o => new TextAnswer(Start: o));
                }
                case "GetCharacterExtents" when operation == TextOperation.PlaceText:
                {
                    var s = await AtspiCall.Run(() => t.GetTextAsync(target.Start, target.Start + target.Length), deadline, cancellationToken).ConfigureAwait(false);
                    if (!s.IsKnown) return s.IsAbsent ? Evidence<TextAnswer>.Absent(s.Reason) : Evidence<TextAnswer>.Unknown(s.Reason);
                    var pieces = new TextPlacer();
                    var (mark, _) = await FirstLetterAsync(t, f, deadline, cancellationToken).ConfigureAwait(false);
                    var at = target.Start;
                    foreach (var rune in s.Value!.EnumerateRunes())
                    {
                        var index = at++;
                        if (System.Text.Rune.IsWhiteSpace(rune)) { pieces.Space(rune.Value is '\n' or '\r'); continue; }
                        var e = await AtspiCall.Run(() => t.GetCharacterExtentsAsync(index + mark, space.Coordinates), deadline, cancellationToken).ConfigureAwait(false);
                        if (!e.IsKnown) return e.IsAbsent ? Evidence<TextAnswer>.Absent(e.Reason) : Evidence<TextAnswer>.Unknown(e.Reason);
                        pieces.Add(index, rune.ToString(), space.ToScreen(e.Value));
                    }
                    return Evidence<TextAnswer>.Known(new TextAnswer(Start: target.Start, Length: target.Length) { Pieces = pieces.Done() });
                }
                case "GetAttributeRun":
                {
                    var s = await AtspiCall.Run(() => t.GetTextAsync(target.Start, target.Start + target.Length), deadline, cancellationToken).ConfigureAwait(false);
                    if (!s.IsKnown) return s.IsAbsent ? Evidence<TextAnswer>.Absent(s.Reason) : Evidence<TextAnswer>.Unknown(s.Reason);
                    var runs = new List<TextPiece>();
                    var end = target.Start + TextUnits.CodePoints(s.Value!);
                    var (mark, letter) = await FirstLetterAsync(t, f, deadline, cancellationToken).ConfigureAwait(false);
                    var from = letter is { } x ? await FromLeftAsync(f, x, deadline, cancellationToken).ConfigureAwait(false) : null;
                    var fresh = await FreshLookAsync(t, f, target.Start, mark, deadline, cancellationToken).ConfigureAwait(false);
                    // Only the paragraphs of a shape keep a mark out of their text; an empty one gives the place of its caret, with or without a mark.
                    var blank = end == target.Start;
                    var list = mark > 0 ? TextFormats.ListMark(mark) : from is null ? null : blank ? TextFormats.UnknownListMark : TextFormats.NoListMark;
                    if (!fresh || blank) from = null;
                    Dictionary<string, string> Known(Dictionary<string, string> said) => fresh ? said : said.Where(a => !OfParagraph.Contains(a.Key)).ToDictionary();
                    // Of a text that starts at the left; centred, its place says nothing about an indent.
                    var borders = f.NativeRole == "TABLE_CELL" && await f.AttributesAsync(_a11y, deadline, cancellationToken).ConfigureAwait(false) is { IsKnown: true, Value: { } cell }
                        ? TextFormats.Borders(cell) : null;
                    IReadOnlyList<string> Look(IReadOnlyList<string> formats) => [.. list is null ? (string[])[] : [list], .. formats, .. borders is null ? (string[])[] : [borders],
                        .. from is { } px && !formats.Any(l => l is "align center" or "align right") ? (string[])[TextFormats.FromLeft(px)] : []];
                    // An empty text has a formatting too: what is typed into it gets that.
                    for (var i = target.Start; i < end || (i == target.Start && target.Length == 0);)
                    {
                        if (runs.Count == TextFormats.MaxRuns) return Evidence<TextAnswer>.Unknown($"more than {TextFormats.MaxRuns} runs of formatting");
                        var index = i;
                        var run = await AtspiCall.Run(() => t.GetAttributeRunAsync(index, true), deadline, cancellationToken).ConfigureAwait(false);
                        if (!run.IsKnown) return run.IsAbsent ? Evidence<TextAnswer>.Absent(run.Reason) : Evidence<TextAnswer>.Unknown(run.Reason);
                        var (attributes, _, stop) = run.Value;
                        if (mark > 0)
                        {
                            // The run's ends count the text alone, its look is that of the character the mark pushed there.
                            var own = await AtspiCall.Run(() => t.GetAttributeRunAsync(index + mark, true), deadline, cancellationToken).ConfigureAwait(false);
                            if (!own.IsKnown) return own.IsAbsent ? Evidence<TextAnswer>.Absent(own.Reason) : Evidence<TextAnswer>.Unknown(own.Reason);
                            stop = Math.Clamp(stop, Math.Min(i + 1, end), end);
                            // Past the text's end the app answers with an empty run: how the last characters look cannot be asked.
                            var past = own.Value.Item2 >= own.Value.Item3;
                            runs.Add(new TextPiece(i, stop - i, TextUnits.Slice(s.Value!, i - target.Start, stop - i), Format: Look(past ? [] : TextFormats.Of(AccessibilityPlatform.Atspi, Known(own.Value.Item1)))) { ParagraphUnknown = !fresh });
                            if (stop == i) break;
                            i = stop;
                            continue;
                        }
                        if (attributes.Count == 0 && i == target.Start) return Evidence<TextAnswer>.Absent("the text has no attributes");
                        stop = Math.Clamp(stop, Math.Min(i + 1, end), end); // an app can answer a run that ends where it starts
                        runs.Add(new TextPiece(i, stop - i, TextUnits.Slice(s.Value!, i - target.Start, stop - i), Format: Look(TextFormats.Of(AccessibilityPlatform.Atspi, Known(attributes)))) { ParagraphUnknown = !fresh });
                        if (stop == i) break;
                        i = stop;
                    }
                    return Evidence<TextAnswer>.Known(new TextAnswer(Start: target.Start, Length: target.Length) { Pieces = runs });
                }
                case "GetCharacterExtents":
                {
                    // Hit-test each character, at most the first 2000 (a page of an entry or a visible stretch).
                    var n = await AtspiCall.Run(t.GetCharacterCountAsync, deadline, cancellationToken).ConfigureAwait(false);
                    if (!n.IsKnown) return n.IsAbsent ? Evidence<TextAnswer>.Absent(n.Reason) : Evidence<TextAnswer>.Unknown(n.Reason);
                    for (var i = 0; i < Math.Min(n.Value, 2000); i++)
                    {
                        var index = i;
                        var e = await AtspiCall.Run(() => t.GetCharacterExtentsAsync(index, space.Coordinates), deadline, cancellationToken).ConfigureAwait(false);
                        if (!e.IsKnown) return e.IsAbsent ? Evidence<TextAnswer>.Absent(e.Reason) : Evidence<TextAnswer>.Unknown(e.Reason);
                        var box = space.ToScreen(e.Value);
                        if (target.X >= box.X && target.X < box.X + box.Width && target.Y >= box.Y && target.Y < box.Y + box.Height) return Evidence<TextAnswer>.Known(new TextAnswer(Start: i));
                    }
                    return Evidence<TextAnswer>.Absent("no character at the point");
                }
                // ATSPI_SCROLL_ANYWHERE (6): the least scrolling that shows the substring.
                case "ScrollSubstringTo": return await Write(() => t.ScrollSubstringToAsync(target.Start, target.Start + target.Length, 6), member).ConfigureAwait(false);
                default: return Evidence<TextAnswer>.Unknown($"{member} not handled");
            }

            async Task<Evidence<TextAnswer>> Write(Func<Task<bool>> call, string name)
            {
                var ok = await AtspiCall.Run(call, deadline, cancellationToken).ConfigureAwait(false);
                if (!ok.IsKnown) return ok.IsAbsent ? Evidence<TextAnswer>.Absent(ok.Reason) : Evidence<TextAnswer>.Unknown(ok.Reason);
                return ok.Value ? Evidence<TextAnswer>.Known(new TextAnswer(Route: name)) : Evidence<TextAnswer>.Absent($"{name} returned false");
            }
        });
    }

    /// <summary>
    /// How many characters the bullet or number before a paragraph takes (0 for none), and where the first letter of the text
    /// starts. LibreOffice's slides leave the mark out of the text and say nothing of it, yet count it when asked for a
    /// character's look or place: the first answers are the mark's. It shows in the places: the mark's characters all answer
    /// with the mark's own box, which is not as high as the line and stands apart from the letter after it. Without a mark and
    /// without a place for the letter, there may be one: the first box is low, but joined to the next as a small letter is.
    /// </summary>
    private static async Task<(int Mark, int? Letter)> FirstLetterAsync(Text t, AtspiNodeFacts f, Deadline d, CancellationToken ct)
    {
        const int Longest = 8; // "(viii) "
        if (f.NativeRole != "PARAGRAPH") return (0, null);
        async Task<(int X, int Y, int Width, int Height)?> BoxAsync(int i) =>
            await AtspiCall.Run(() => t.GetCharacterExtentsAsync(i, AtspiSpace.Screen.Coordinates), d, ct).ConfigureAwait(false) is { IsKnown: true, Value: var (x, y, w, h) } && w > 0 && h > 0 ? (x, y, w, h) : null;
        if (await BoxAsync(0).ConfigureAwait(false) is not { } first) return (0, null);
        for (var i = 1; i <= Longest; i++)
        {
            if (await BoxAsync(i).ConfigureAwait(false) is not { } next) return (0, first.X);
            if (next.X == first.X && next.Width == first.Width) continue;
            // Letters never share a box: what does is a number, however close the text is to it.
            if (IsListMark(first, next) || (i > 1 && first.Height < next.Height)) return (i, next.X > first.X ? next.X : null);
            return (0, first.Height < next.Height ? null : first.X);
        }
        return (0, null);
    }

    /// <summary>The attributes a paragraph has as a whole.</summary>
    private static readonly HashSet<string> OfParagraph = new(StringComparer.Ordinal)
        { "justification", "line-height", "indent", "left-margin", "right-margin", "pixels-above-lines", "pixels-below-lines", "writing-mode" };

    /// <summary>
    /// Has a shape's paragraph forget how it looked. While its text is edited, LibreOffice keeps the last answer for one range of
    /// letters and one paragraph, also after a change to them, and gives it again to the same question. Asking for another
    /// paragraph of the shape makes it forget both, asking for another letter only the first. False when what is said of the
    /// paragraph as a whole can be old: it is the only one, and being edited.
    /// </summary>
    private async Task<bool> FreshLookAsync(Text t, AtspiNodeFacts f, int start, int mark, Deadline d, CancellationToken ct)
    {
        if (f.NativeRole != "PARAGRAPH" || f.ParentRole is { } known && known != Role.Group) return true;
        var self = new Accessible(_a11y, f.Bus, f.Path);
        if (await AtspiCall.Run(self.GetParentAsync, d, ct).ConfigureAwait(false) is { IsKnown: true, Value: var (bus, parent) } && bus == f.Bus
            && await AtspiCall.Run(new Accessible(_a11y, bus, parent).GetChildrenAsync, d, ct).ConfigureAwait(false) is { IsKnown: true, Value: { } all }
            && all.FirstOrDefault(c => c.Item2.ToString() != f.Path.ToString()) is { Item1.Length: > 0 } other
            && await AtspiCall.Run(() => new Text(_a11y, other.Item1, other.Item2).GetAttributeRunAsync(0, true), d, ct).ConfigureAwait(false) is { IsKnown: true }) return true;
        if (await AtspiCall.Run(t.GetCharacterCountAsync, d, ct).ConfigureAwait(false) is { IsKnown: true, Value: var count } && OtherLetter(start, mark, count) is { } letter)
            await AtspiCall.Run(() => t.GetAttributeRunAsync(letter, true), d, ct).ConfigureAwait(false);
        return await AtspiCall.Run(t.GetCaretOffsetAsync, d, ct).ConfigureAwait(false) is not { IsKnown: true, Value: >= 0 };
    }

    /// <summary>A letter of the text that is neither of the two about to be asked for, or null in a text too short to have one.</summary>
    internal static int? OtherLetter(int start, int mark, int count) =>
        new[] { start + 1, start + 2, start - 1, start - 2 }.Where(i => i >= 0 && i < count && i != start + mark).Select(i => (int?)i).FirstOrDefault();

    /// <summary>
    /// How far right of its shape's text area a slide's paragraph starts, in pixels as shown; null when at the edge or not in a
    /// shape. The app's own left margin is 0 for every paragraph with a bullet, so lines with and without one compare only by this.
    /// </summary>
    private async Task<int?> FromLeftAsync(AtspiNodeFacts f, int letter, Deadline d, CancellationToken ct) =>
        (f.ParentRole ?? await ParentRoleAsync(f, d, ct).ConfigureAwait(false)) == Role.Group // in a document its box takes in the page's margin
        && await AtspiCall.Run(() => new Component(_a11y, f.Bus, f.Path).GetExtentsAsync(AtspiSpace.Screen.Coordinates), d, ct).ConfigureAwait(false) is { IsKnown: true, Value: var (x, _, width, _) }
        && width > 0 ? Math.Abs(letter - x) <= 2 ? 0 : letter - x : null;

    /// <summary>What a paragraph found by the keyboard is in: nobody walked down to it.</summary>
    private async Task<Role?> ParentRoleAsync(AtspiNodeFacts f, Deadline d, CancellationToken ct) =>
        await AtspiCall.Run(new Accessible(_a11y, f.Bus, f.Path).GetParentAsync, d, ct).ConfigureAwait(false) is { IsKnown: true, Value: var (bus, path) }
        && await AtspiNodeFacts.ReadAsync(_places, bus, path, null, d, ct).ConfigureAwait(false) is { NativeRole: not null } parent
            ? RoleResolver.Resolve(AccessibilityPlatform.Atspi, parent).Role : null;

    /// <summary>Whether the first box is a bullet or number and the other one the letter after it: on one line, the first not as high, and the two not joined as letters are.</summary>
    internal static bool IsListMark((int X, int Y, int Width, int Height) mark, (int X, int Y, int Width, int Height) letter)
    {
        var line = letter.Height;
        var apart = Math.Max(letter.X - (mark.X + mark.Width), mark.X - (letter.X + letter.Width)); // before it, or after it in a right-to-left text; below 0 they overlap
        return mark.Y < letter.Y + line && letter.Y < mark.Y + line && mark.Height < line && Math.Abs(apart) > line / 10;
    }
}
