using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.MacOS.Native;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.MacOS;

[SupportedOSPlatform("macos")]
internal sealed partial class AxBackend
{
    /// <summary>Text steps this backend runs; a unit test checks the generated routes against it.</summary>
    internal static readonly HashSet<string> HandledTextMembers = new(StringComparer.Ordinal)
    {
        "AXNumberOfCharacters", "AXValue", "AXStringForRange", "AXSelectedTextRange", "AXVisibleCharacterRange", "AXBoundsForRange", "AXRangeForPosition",
    };

    // AX ranges count UTF-16 units (spec text.units.ax): every step converts against the element's text.
    public ValueTask<Evidence<TextAnswer>> TextAsync(LiveElement element, TextOperation operation, TextTarget target, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (element is not AxElement el) throw new ArgumentException("Not an AX element.", nameof(element));
        return TextOperations.RunAsync(AccessibilityPlatform.Ax, operation, route =>
            new ValueTask<Evidence<TextAnswer>>(HandledTextMembers.Contains(route.Member)
                ? AxCall.Run(() => TextStep(el, route, operation, target), deadline, cancellationToken)
                : Task.FromResult(Evidence<TextAnswer>.Unknown($"text step {route.Member} not handled by the AX backend"))));
    }

    private static Evidence<TextAnswer> TextStep(AxElement el, TextRoute route, TextOperation operation, TextTarget target)
    {
        var f = AxNodeFacts.Read(el.Facts.Element, el.Facts.ParentRole);
        if (f.NativeRole is null) return Evidence<TextAnswer>.Absent("gone");
        if (f.Secure) return Evidence<TextAnswer>.Absent(TextOperations.SecureReason);
        var ptr = el.Facts.Element.Ptr;
        var all = route.Member == "AXStringForRange" ? StringForWholeRange(ptr) : StringValue(ptr);
        if (!all.IsKnown) return all.IsAbsent ? Evidence<TextAnswer>.Absent(all.Reason) : Evidence<TextAnswer>.Unknown(all.Reason);
        var text = all.Value!;
        switch (operation)
        {
            case TextOperation.Length:
                return Evidence<TextAnswer>.Known(new TextAnswer(Length: TextUnits.CodePoints(text)));
            case TextOperation.ReadRange:
                return Evidence<TextAnswer>.Known(new TextAnswer(Text: TextUnits.Slice(text, target.Start, target.Length), Start: target.Start));
            case TextOperation.RangeBounds:
            {
                var a = TextUnits.Utf16Index(text, target.Start);
                var b = TextUnits.Utf16Index(text, target.Start + target.Length);
                using var range = AxCall.RangeValue(a, b - a);
                var v = AxCall.CopyParameterized(ptr, route.Member, range.Ptr);
                if (!v.IsKnown) return v.IsAbsent ? Evidence<TextAnswer>.Absent(v.Reason) : Evidence<TextAnswer>.Unknown(v.Reason);
                using var r = v.Value!;
                return AxCall.RectOf(r.Ptr) is { } rect
                    ? Evidence<TextAnswer>.Known(new TextAnswer(Start: target.Start, Length: target.Length, Bounds: rect))
                    : Evidence<TextAnswer>.Unknown("AXBoundsForRange is not a rect");
            }
            case TextOperation.OffsetAtPoint:
            {
                using var point = AxCall.PointValue(target.X, target.Y);
                var v = AxCall.CopyParameterized(ptr, route.Member, point.Ptr);
                if (!v.IsKnown) return v.IsAbsent ? Evidence<TextAnswer>.Absent(v.Reason) : Evidence<TextAnswer>.Unknown(v.Reason);
                using var r = v.Value!;
                return AxCall.RangeOf(r.Ptr) is { } hit
                    ? Evidence<TextAnswer>.Known(new TextAnswer(Start: TextUnits.CodePointIndex(text, (int)hit.Location)))
                    : Evidence<TextAnswer>.Unknown("AXRangeForPosition is not a range");
            }
            case TextOperation.VisibleRange:
            case TextOperation.ReadSelection:
            case TextOperation.ReadCaret:
            {
                var r = AxCall.Range(ptr, route.Member);
                if (!r.IsKnown) return r.IsAbsent ? Evidence<TextAnswer>.Absent(r.Reason) : Evidence<TextAnswer>.Unknown(r.Reason);
                var start = TextUnits.CodePointIndex(text, (int)r.Value.Location);
                var end = TextUnits.CodePointIndex(text, (int)(r.Value.Location + r.Value.Length));
                return Evidence<TextAnswer>.Known(new TextAnswer(Start: start, Length: end - start));
            }
            case TextOperation.SelectRange:
            case TextOperation.SetCaret:
            {
                if (route.Kind != TextMemberKind.WriteAttribute) return Evidence<TextAnswer>.Unknown($"{route.Member} is not a write");
                var a = TextUnits.Utf16Index(text, target.Start);
                var b = TextUnits.Utf16Index(text, target.Start + target.Length);
                using var value = AxCall.RangeValue(a, b - a);
                var e = AX.AXUIElementSetAttributeValue(ptr, CF.Str(route.Member), value.Ptr);
                return e == AXError.Success ? Evidence<TextAnswer>.Known(new TextAnswer(Route: $"{route.Member}={a}+{b - a}")) : AxCall.Classify<TextAnswer>(e);
            }
            default:
                return Evidence<TextAnswer>.Unknown($"{TextOperationInfo.Token(operation)} not handled");
        }
    }

    /// <summary>AXValue as a string (never a number or element placeholder).</summary>
    private static Evidence<string> StringValue(nint el)
    {
        var v = AxCall.Copy(el, "AXValue");
        if (!v.IsKnown) return v.IsAbsent ? Evidence<string>.Absent(v.Reason) : Evidence<string>.Unknown(v.Reason);
        using var r = v.Value!;
        return CF.CFGetTypeID(r.Ptr) == CF.CFStringGetTypeID() ? Evidence<string>.Known(CF.ToStr(r.Ptr) ?? "") : Evidence<string>.Absent("AXValue is not text");
    }

    /// <summary>AXStringForRange over 0..AXNumberOfCharacters.</summary>
    private static Evidence<string> StringForWholeRange(nint el)
    {
        var count = AxCall.CopyText(el, "AXNumberOfCharacters");
        if (!count.IsKnown || !long.TryParse(count.Value, out var units)) return count.IsAbsent ? Evidence<string>.Absent(count.Reason) : Evidence<string>.Unknown(count.Reason ?? "unreadable");
        using var range = AxCall.RangeValue(0, units);
        var v = AxCall.CopyParameterized(el, "AXStringForRange", range.Ptr);
        if (!v.IsKnown) return v.IsAbsent ? Evidence<string>.Absent(v.Reason) : Evidence<string>.Unknown(v.Reason);
        using var r = v.Value!;
        return Evidence<string>.Known(CF.ToStr(r.Ptr) ?? "");
    }
}
