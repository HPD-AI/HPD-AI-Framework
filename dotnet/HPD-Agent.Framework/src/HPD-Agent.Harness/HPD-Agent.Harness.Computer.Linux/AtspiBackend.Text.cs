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
    };

    // AT-SPI Text offsets count characters, i.e. code points (spec text.units.atspi): no conversion.
    public ValueTask<Evidence<TextAnswer>> TextAsync(LiveElement element, TextOperation operation, TextTarget target, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (element is not AtspiElement el) throw new ArgumentException("Not an AT-SPI element.", nameof(element));
        return TextOperations.RunAsync(AccessibilityPlatform.Atspi, operation, async route =>
        {
            var member = $"{route.Owner}.{route.Member}";
            if (!HandledTextMembers.Contains(member)) return Evidence<TextAnswer>.Unknown($"text step {member} not handled by the AT-SPI backend");
            var f = await AtspiNodeFacts.ReadAsync(_a11y, el.Facts.Bus, el.Facts.Path, el.Facts.ParentRole, children: false, deadline, cancellationToken).ConfigureAwait(false);
            if (f.NativeRole is null) return Evidence<TextAnswer>.Absent("gone");
            if (SecureOrUnknown(f)) return Evidence<TextAnswer>.Absent(TextOperations.SecureReason);
            if (!f.Implements("Text")) return Evidence<TextAnswer>.Absent("no Text interface");
            var t = new Text(_a11y, f.Bus, f.Path);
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
