using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;

namespace HPD.Agent.ToolHarness.Computer.Windows;

[SupportedOSPlatform("windows10.0")]
public sealed partial class UiaBackend
{
    /// <summary>Text steps this backend runs; a unit test checks the generated routes against it.</summary>
    internal static readonly HashSet<string> HandledTextMembers = new(StringComparer.Ordinal)
    {
        "Text.DocumentRange.GetText", "Value.ValueValue", "Text.GetSelection", "Text.FindText",
    };

    // UIA has no offsets (spec text.units.uia): positions are text ranges, measured by their text from the
    // document start in code points; writes find their range by its unique text.
    public ValueTask<Evidence<TextAnswer>> TextAsync(LiveElement element, TextOperation operation, TextTarget target, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (element is not UiaElement el) throw new ArgumentException("Not a UIA element.", nameof(element));
        return TextOperations.RunAsync(AccessibilityPlatform.Uia, operation, async route =>
        {
            var member = $"{route.Owner}.{route.Member}";
            if (!HandledTextMembers.Contains(member) || route.Then is not (null or "Select"))
                return Evidence<TextAnswer>.Unknown($"text step {member} not handled by the UIA backend");
            var fresh = await UiaCall.Run(() => UiaNodeFacts.FromCache(el.Element.BuildUpdatedCache(_cache), el.Facts.ParentRole), deadline, cancellationToken).ConfigureAwait(false);
            if (!fresh.IsKnown) return fresh.IsAbsent ? Evidence<TextAnswer>.Absent(fresh.Reason) : Evidence<TextAnswer>.Unknown(fresh.Reason);
            if (SecureOrUnknown(fresh.Value!)) return Evidence<TextAnswer>.Absent(TextOperations.SecureReason);
            var got = await UiaCall.Run(() => TextStep(el.Element, route, operation, target), deadline, cancellationToken).ConfigureAwait(false);
            return got.IsKnown ? got.Value : got.IsAbsent ? Evidence<TextAnswer>.Absent(got.Reason) : Evidence<TextAnswer>.Unknown(got.Reason);
        });
    }

    private static Evidence<TextAnswer> TextStep(IUIAutomationElement e, TextRoute route, TextOperation operation, TextTarget target)
    {
        if (route.Owner == "Value")
        {
            var v = Current(e, UIA_PROPERTY_ID.UIA_ValueValuePropertyId, "ValueValue");
            if (!v.IsKnown) return v.IsAbsent ? Evidence<TextAnswer>.Absent(v.Reason) : Evidence<TextAnswer>.Unknown(v.Reason);
            return Evidence<TextAnswer>.Known(Whole(v.Value!, operation, target));
        }
        if (e.GetCurrentPattern(UIA_PATTERN_ID.UIA_TextPatternId) is not IUIAutomationTextPattern text) return Evidence<TextAnswer>.Absent("no Text pattern");
        var doc = text.get_DocumentRange();
        switch (route.Member)
        {
            case "DocumentRange.GetText":
                return Evidence<TextAnswer>.Known(Whole(GetText(doc), operation, target));
            case "GetSelection":
            {
                var sel = text.GetSelection();
                if (sel is null || sel.get_Length() == 0) return Evidence<TextAnswer>.Absent("no selection or caret");
                var r = sel.GetElement(0);
                var before = doc.Clone();
                before.MoveEndpointByRange(TextPatternRangeEndpoint.TextPatternRangeEndpoint_End, r, TextPatternRangeEndpoint.TextPatternRangeEndpoint_Start);
                return Evidence<TextAnswer>.Known(new TextAnswer(Start: TextUnits.CodePoints(GetText(before)), Length: TextUnits.CodePoints(GetText(r))));
            }
            case "FindText":
            {
                IUIAutomationTextRange? r;
                if (target.Substring.Length == 0)
                {
                    if (target.Length != 0) return Evidence<TextAnswer>.Absent("a range is found by its text");
                    r = doc.Clone(); // the document end
                    r.MoveEndpointByRange(TextPatternRangeEndpoint.TextPatternRangeEndpoint_Start, doc, TextPatternRangeEndpoint.TextPatternRangeEndpoint_End);
                }
                else
                {
                    var bstr = Marshal.StringToBSTR(target.Substring);
                    try { r = doc.FindText(new BSTR(bstr), false, false); }
                    finally { Marshal.FreeBSTR(bstr); }
                    if (r is null) return Evidence<TextAnswer>.Absent("text not found");
                    if (target.Length == 0) // a caret: the found range collapsed to its start
                        r.MoveEndpointByRange(TextPatternRangeEndpoint.TextPatternRangeEndpoint_End, r, TextPatternRangeEndpoint.TextPatternRangeEndpoint_Start);
                }
                r.Select();
                return Evidence<TextAnswer>.Known(new TextAnswer(Route: "FindText+Select"));
            }
            default:
                return Evidence<TextAnswer>.Unknown($"{route.Member} not handled");
        }
    }

    /// <summary>A whole-text read answering a length or a range read.</summary>
    private static TextAnswer Whole(string all, TextOperation operation, TextTarget target) =>
        operation == TextOperation.Length ? new TextAnswer(Length: TextUnits.CodePoints(all)) : new TextAnswer(Text: TextUnits.Slice(all, target.Start, target.Length), Start: target.Start);

    private static unsafe string GetText(IUIAutomationTextRange r)
    {
        var b = r.GetText(-1);
        try { return b.ToString() ?? ""; }
        finally { Marshal.FreeBSTR((nint)b.Value); }
    }
}
