using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Accessibility;

namespace HPD.Agent.ToolHarness.Computer.Windows;

[SupportedOSPlatform("windows10.0")]
public sealed partial class UiaBackend
{
    /// <summary>Text steps this backend runs; a unit test checks the generated routes against it.</summary>
    internal static readonly HashSet<string> HandledTextMembers = new(StringComparer.Ordinal)
    {
        "Text.DocumentRange.GetText", "Value.ValueValue", "Text.GetSelection", "Text.FindText", "Text.GetVisibleRanges", "Text.RangeFromPoint", "Text.DocumentRange.GetBoundingRectangles",
    };

    /// <summary>Whether this backend runs a generated text step (the member and its <c>then</c>).</summary>
    internal static bool HandlesText(TextRoute r) =>
        HandledTextMembers.Contains($"{r.Owner}.{r.Member}") && r.Then is null or "Select" or "GetBoundingRectangles" or "ScrollIntoView";

    // UIA has no offsets (spec text.units.uia): positions are text ranges, measured by their text from the
    // document start in code points; writes find their range by its unique text.
    public ValueTask<Evidence<TextAnswer>> TextAsync(LiveElement element, TextOperation operation, TextTarget target, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (element is not UiaElement el) throw new ArgumentException("Not a UIA element.", nameof(element));
        return TextOperations.RunAsync(AccessibilityPlatform.Uia, operation, async route =>
        {
            var member = $"{route.Owner}.{route.Member}";
            if (!HandlesText(route))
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
            case "GetVisibleRanges":
            {
                var ranges = text.GetVisibleRanges();
                if (ranges is null || ranges.get_Length() == 0) return Evidence<TextAnswer>.Known(new TextAnswer(Start: 0, Length: 0));
                var first = ranges.GetElement(0);
                var last = ranges.GetElement(ranges.get_Length() - 1);
                var start = Measure(doc, first, TextPatternRangeEndpoint.TextPatternRangeEndpoint_Start);
                var end = Measure(doc, last, TextPatternRangeEndpoint.TextPatternRangeEndpoint_End);
                return Evidence<TextAnswer>.Known(new TextAnswer(Start: start, Length: end - start));
            }
            case "RangeFromPoint":
            {
                var r = text.RangeFromPoint(new System.Drawing.Point((int)Math.Round(target.X), (int)Math.Round(target.Y)));
                if (r is null) return Evidence<TextAnswer>.Absent("no text at the point");
                return Evidence<TextAnswer>.Known(new TextAnswer(Start: Measure(doc, r, TextPatternRangeEndpoint.TextPatternRangeEndpoint_Start)));
            }
            case "DocumentRange.GetBoundingRectangles":
            {
                // Hit-test character by character from the start (at most 2000): a one-character range at a time.
                var r = doc.Clone();
                r.MoveEndpointByRange(TextPatternRangeEndpoint.TextPatternRangeEndpoint_End, r, TextPatternRangeEndpoint.TextPatternRangeEndpoint_Start);
                for (var i = 0; i < 2000; i++)
                {
                    if (r.MoveEndpointByUnit(TextPatternRangeEndpoint.TextPatternRangeEndpoint_End, TextUnit.TextUnit_Character, 1) == 0) break;
                    if (Rects(r) is { } c && target.X >= c.X && target.X < c.X + c.Width && target.Y >= c.Y && target.Y < c.Y + c.Height)
                        return Evidence<TextAnswer>.Known(new TextAnswer(Start: Measure(doc, r, TextPatternRangeEndpoint.TextPatternRangeEndpoint_Start)));
                    r.MoveEndpointByRange(TextPatternRangeEndpoint.TextPatternRangeEndpoint_Start, r, TextPatternRangeEndpoint.TextPatternRangeEndpoint_End);
                }
                return Evidence<TextAnswer>.Absent("no character at the point");
            }
            case "FindText" when route.Then is "GetBoundingRectangles" or "ScrollIntoView":
            {
                if (target.Substring.Length == 0) return Evidence<TextAnswer>.Absent("a range is found by its text");
                var r = Find(doc, target.Substring);
                if (r is null) return Evidence<TextAnswer>.Absent("text not found");
                if (route.Then == "ScrollIntoView")
                {
                    r.ScrollIntoView(true);
                    return Evidence<TextAnswer>.Known(new TextAnswer(Route: "FindText+ScrollIntoView"));
                }
                return Rects(r) is { } union ? Evidence<TextAnswer>.Known(new TextAnswer(Start: target.Start, Length: target.Length, Bounds: union)) : Evidence<TextAnswer>.Absent("the range has no rectangles (off screen)");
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

    /// <summary>The code-point offset of an endpoint of a range, measured as the text from the document start.</summary>
    private static int Measure(IUIAutomationTextRange doc, IUIAutomationTextRange r, TextPatternRangeEndpoint endpoint)
    {
        var before = doc.Clone();
        before.MoveEndpointByRange(TextPatternRangeEndpoint.TextPatternRangeEndpoint_End, r, endpoint);
        return TextUnits.CodePoints(GetText(before));
    }

    private static IUIAutomationTextRange? Find(IUIAutomationTextRange doc, string text)
    {
        var bstr = Marshal.StringToBSTR(text);
        try { return doc.FindText(new BSTR(bstr), false, false); }
        finally { Marshal.FreeBSTR(bstr); }
    }

    /// <summary>The union of a range's bounding rectangles (a SAFEARRAY of x, y, w, h doubles per line); null when it has none.</summary>
    private static unsafe Rect? Rects(IUIAutomationTextRange r)
    {
        var psa = r.GetBoundingRectangles();
        if (psa is null) return null;
        try
        {
            if (PInvoke.SafeArrayGetLBound(psa, 1, out var lo).Failed || PInvoke.SafeArrayGetUBound(psa, 1, out var hi).Failed) return null;
            if (PInvoke.SafeArrayAccessData(psa, out var data).Failed) return null;
            try
            {
                var d = (double*)data;
                var n = (hi - lo + 1) / 4;
                if (n == 0) return null;
                double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
                for (var i = 0; i < n; i++)
                {
                    x0 = Math.Min(x0, d[i * 4]); y0 = Math.Min(y0, d[i * 4 + 1]);
                    x1 = Math.Max(x1, d[i * 4] + d[i * 4 + 2]); y1 = Math.Max(y1, d[i * 4 + 1] + d[i * 4 + 3]);
                }
                return new Rect(x0, y0, x1 - x0, y1 - y0);
            }
            finally { PInvoke.SafeArrayUnaccessData(psa); }
        }
        finally { PInvoke.SafeArrayDestroy(psa); }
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
