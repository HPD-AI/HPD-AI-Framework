using HPD.Agent.ToolHarness.Computer.Linux.Atspi.Bindings;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Linux;

public sealed partial class AtspiBackend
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
                    var at = target.Start;
                    foreach (var rune in s.Value!.EnumerateRunes())
                    {
                        var index = at++;
                        if (System.Text.Rune.IsWhiteSpace(rune)) { pieces.Space(rune.Value is '\n' or '\r'); continue; }
                        var e = await AtspiCall.Run(() => t.GetCharacterExtentsAsync(index, space.Coordinates), deadline, cancellationToken).ConfigureAwait(false);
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
                    // An empty text has a formatting too: what is typed into it gets that.
                    for (var i = target.Start; i < end || (i == target.Start && target.Length == 0);)
                    {
                        if (runs.Count == TextFormats.MaxRuns) return Evidence<TextAnswer>.Unknown($"more than {TextFormats.MaxRuns} runs of formatting");
                        var index = i;
                        var run = await AtspiCall.Run(() => t.GetAttributeRunAsync(index, true), deadline, cancellationToken).ConfigureAwait(false);
                        if (!run.IsKnown) return run.IsAbsent ? Evidence<TextAnswer>.Absent(run.Reason) : Evidence<TextAnswer>.Unknown(run.Reason);
                        var (attributes, _, stop) = run.Value;
                        if (attributes.Count == 0 && i == target.Start) return Evidence<TextAnswer>.Absent("the text has no attributes");
                        stop = Math.Clamp(stop, Math.Min(i + 1, end), end); // an app can answer a run that ends where it starts
                        runs.Add(new TextPiece(i, stop - i, TextUnits.Slice(s.Value!, i - target.Start, stop - i), Format: TextFormats.Of(AccessibilityPlatform.Atspi, attributes)));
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
}
