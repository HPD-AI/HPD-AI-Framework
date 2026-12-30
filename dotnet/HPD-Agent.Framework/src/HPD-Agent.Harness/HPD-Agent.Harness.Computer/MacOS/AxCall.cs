using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.MacOS.Native;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.MacOS;

/// <summary>An owned CoreFoundation reference (an AXUIElement or any CFType), released when collected or disposed.</summary>
[SupportedOSPlatform("macos")]
internal sealed class CFRef : SafeHandle
{
    private CFRef(nint handle) : base(0, ownsHandle: true) => SetHandle(handle);

    /// <summary>Takes ownership of a +1 reference (a Copy or Create result).</summary>
    public static CFRef Own(nint handle) => new(handle);

    /// <summary>Retains a reference borrowed from a container (an element of a CFArray).</summary>
    public static CFRef Retain(nint handle) => new(CF.CFRetain(handle));

    public override bool IsInvalid => handle == 0;

    public nint Ptr => handle;

    protected override bool ReleaseHandle()
    {
        CF.CFRelease(handle);
        return true;
    }
}

/// <summary>
/// Runs AX work within the deadline and classifies AXError as evidence: an unsupported attribute,
/// action or empty value is Absent (an answer); an invalid element is Absent("gone"); "cannot
/// complete" (the app is busy or the messaging timeout passed) and anything else are Unknown.
/// </summary>
[SupportedOSPlatform("macos")]
internal static class AxCall
{
    public static readonly TimeSpan PerCall = TimeSpan.FromSeconds(3);

    /// <summary>The AX messaging timeout, so a hung app answers "cannot complete" instead of blocking.</summary>
    public const float MessagingTimeoutSeconds = 2f;

    /// <summary>
    /// The system-wide element. A timeout set on it holds for every element in this process; one set on an application holds
    /// for that reference alone and not for the elements read from it (AXUIElement.h).
    /// </summary>
    public static readonly nint SystemWide = AX.AXUIElementCreateSystemWide();

    static AxCall() => AX.AXUIElementSetMessagingTimeout(SystemWide, MessagingTimeoutSeconds);

    public static async Task<Evidence<T>> Run<T>(Func<Evidence<T>> call, Deadline deadline, CancellationToken ct)
    {
        var budget = deadline.Remaining < PerCall ? deadline.Remaining : PerCall;
        if (budget <= TimeSpan.Zero) return Evidence<T>.Unknown("deadline expired");
        try
        {
            return await Task.Run(call, ct).WaitAsync(budget, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return Evidence<T>.Unknown("timeout");
        }
    }

    /// <summary>How an AXError reads as evidence comes from the spec (errors.ax); unlisted is Unknown.</summary>
    public static Evidence<T> Classify<T>(AXError e) => Evidence.FromNativeError<T>(NativeErrors.Ax(e.ToString()), $"AXError {e}");

    /// <summary>Copies one attribute as an owned reference.</summary>
    public static unsafe Evidence<CFRef> Copy(nint element, string attribute)
    {
        nint value;
        var e = AX.AXUIElementCopyAttributeValue(element, CF.Str(attribute), &value);
        if (e != AXError.Success) return Classify<CFRef>(e);
        return value == 0 ? Evidence<CFRef>.Absent("no value") : Evidence<CFRef>.Known(CFRef.Own(value));
    }

    /// <summary>What <paramref name="read"/> makes of a value that is there; an absent or unknown one stays that.</summary>
    public static Evidence<T> Then<T>(this Evidence<nint> value, Func<nint, Evidence<T>> read) => value.IsKnown ? read(value.Value) : value.Map<T>(_ => default!);

    private static Evidence<T> Copy<T>(nint element, string attribute, Func<nint, Evidence<T>> read)
    {
        var v = Copy(element, attribute);
        using var owned = v.Value;
        return v.Map(r => r.Ptr).Then(read);
    }

    /// <summary>Attribute names to ask for together.</summary>
    public sealed class Names(params string[] names)
    {
        private nint _array;
        public string[] All { get; } = names;
        public nint Array => _array != 0 ? _array : _array = CF.CreateArray([.. All.Select(CF.Str)]);
    }

    /// <summary>
    /// Asks for several attributes in one request and hands on each answer, borrowed for the call. An attribute the batch says
    /// nothing about, or all of them when the app does not take a batch, is read by itself.
    /// </summary>
    public static unsafe void Batch(nint element, Names names, Action<string, Evidence<nint>> each)
    {
        nint values = 0;
        var e = AX.AXUIElementCopyMultipleAttributeValues(element, names.Array, 0, &values);
        using var owned = CFRef.Own(values);
        var answered = e == AXError.Success && values != 0 && CF.CFArrayGetCount(values) == names.All.Length;
        for (var i = 0; i < names.All.Length; i++)
        {
            var v = answered ? CF.CFArrayGetValueAtIndex(values, i) : 0;
            // An app that did not answer in time, or an element that is gone, says the same to every single read.
            if (e is AXError.CannotComplete or AXError.InvalidUIElement) each(names.All[i], Classify<nint>(e));
            else if (v != 0 && v != CF.Null) each(names.All[i], ErrorIn(v) is { } failed ? Classify<nint>(failed) : Evidence<nint>.Known(v));
            else
            {
                var single = Copy(element, names.All[i]);
                using var one = single.Value;
                each(names.All[i], single.Map(r => r.Ptr));
            }
        }
    }

    internal static unsafe AXError? ErrorIn(nint v)
    {
        AXError e;
        return CF.CFGetTypeID(v) == AX.AXValueGetTypeID() && AX.AXValueGetType(v) == AXValueType.AXError && AX.AXValueGetValue(v, AXValueType.AXError, &e) != 0 ? e : null;
    }

    /// <summary>Copies an attribute and renders it as text (see <see cref="Render"/>).</summary>
    public static Evidence<string> CopyText(nint element, string attribute) => Copy(element, attribute, Render);

    public static unsafe Evidence<HashSet<string>> AttributeNames(nint element)
    {
        nint names;
        var e = AX.AXUIElementCopyAttributeNames(element, &names);
        if (e != AXError.Success) return Classify<HashSet<string>>(e);
        using var list = CFRef.Own(names);
        return Evidence<HashSet<string>>.Known(CF.ToStringList(names).ToHashSet(StringComparer.Ordinal));
    }

    public static unsafe Evidence<bool> Settable(nint element, string attribute)
    {
        byte settable;
        var e = AX.AXUIElementIsAttributeSettable(element, CF.Str(attribute), &settable);
        return e == AXError.Success ? Evidence<bool>.Known(settable != 0) : Classify<bool>(e);
    }

    public static unsafe Evidence<long> Count(nint element, string attribute)
    {
        nint count;
        var e = AX.AXUIElementGetAttributeValueCount(element, CF.Str(attribute), &count);
        return e == AXError.Success ? Evidence<long>.Known(count) : Classify<long>(e);
    }

    /// <summary>
    /// The text form the rules test: CFBoolean as true/false, integral CFNumber as an integer,
    /// other numbers invariant, CFString as is, CFURL as its string, AXValue points/sizes as x,y.
    /// </summary>
    public static unsafe Evidence<string> Render(nint v)
    {
        var type = CF.CFGetTypeID(v);
        if (type == CF.CFStringGetTypeID()) return Evidence<string>.Known(CF.ToStr(v) ?? "");
        if (type == CF.CFBooleanGetTypeID()) return Evidence<string>.Known(CF.CFBooleanGetValue(v) != 0 ? "true" : "false");
        if (type == CF.CFNumberGetTypeID())
        {
            double d;
            if (CF.CFNumberGetValue(v, CF.NumberDouble, &d) == 0) return Evidence<string>.Unknown("number unreadable");
            return Evidence<string>.Known(d == Math.Floor(d) && Math.Abs(d) < 1e15
                ? ((long)d).ToString(CultureInfo.InvariantCulture)
                : d.ToString("R", CultureInfo.InvariantCulture));
        }
        if (type == CF.CFURLGetTypeID()) return Evidence<string>.Known(CF.ToStr(CF.CFURLGetString(v)) ?? "");
        if (type == AX.AXValueGetTypeID())
        {
            switch (AX.AXValueGetType(v))
            {
                case AXValueType.CGPoint:
                {
                    CGPoint p;
                    return AX.AXValueGetValue(v, AXValueType.CGPoint, &p) != 0 ? Evidence<string>.Known(PropertyFormatXY(p.X, p.Y)) : Evidence<string>.Unknown("point unreadable");
                }
                case AXValueType.CGSize:
                {
                    CGSize s;
                    return AX.AXValueGetValue(v, AXValueType.CGSize, &s) != 0 ? Evidence<string>.Known(PropertyFormatXY(s.Width, s.Height)) : Evidence<string>.Unknown("size unreadable");
                }
            }
            return Evidence<string>.Unknown("unhandled AXValue type");
        }
        if (type == CF.CFArrayGetTypeID()) return Evidence<string>.Known("array:" + CF.CFArrayGetCount(v).ToString(CultureInfo.InvariantCulture));
        if (type == AX.AXUIElementGetTypeID()) return Evidence<string>.Known("element");
        return Evidence<string>.Unknown("unhandled CF type");
    }

    private static string PropertyFormatXY(double a, double b) =>
        a.ToString("R", CultureInfo.InvariantCulture) + "," + b.ToString("R", CultureInfo.InvariantCulture);

    public static Evidence<CGPoint> Point(nint element, string attribute) => Copy(element, attribute, PointOf);

    public static unsafe Evidence<CGPoint> PointOf(nint v)
    {
        CGPoint p;
        return CF.CFGetTypeID(v) == AX.AXValueGetTypeID() && AX.AXValueGetValue(v, AXValueType.CGPoint, &p) != 0 ? Evidence<CGPoint>.Known(p) : Evidence<CGPoint>.Unknown("not a point");
    }

    public static Evidence<CGSize> Size(nint element, string attribute) => Copy(element, attribute, SizeOf);

    public static unsafe Evidence<CGSize> SizeOf(nint v)
    {
        CGSize s;
        return CF.CFGetTypeID(v) == AX.AXValueGetTypeID() && AX.AXValueGetValue(v, AXValueType.CGSize, &s) != 0 ? Evidence<CGSize>.Known(s) : Evidence<CGSize>.Unknown("not a size");
    }

    public static Evidence<CFRange> Range(nint element, string attribute) =>
        Copy(element, attribute, v => RangeOf(v) is { } range ? Evidence<CFRange>.Known(range) : Evidence<CFRange>.Unknown("not a range"));

    /// <summary>An array attribute's items, retained; a missing attribute is an empty list only when <paramref name="missingIsEmpty"/>.</summary>
    public static Evidence<List<CFRef>> Items(nint element, string attribute, bool missingIsEmpty = false)
    {
        var items = Copy(element, attribute, ItemsOf);
        return items.IsAbsent && missingIsEmpty ? Evidence<List<CFRef>>.Known([]) : items;
    }

    public static Evidence<List<CFRef>> ItemsOf(nint array)
    {
        if (CF.CFGetTypeID(array) != CF.CFArrayGetTypeID()) return Evidence<List<CFRef>>.Unknown("not an array");
        var n = CF.CFArrayGetCount(array);
        var list = new List<CFRef>((int)n);
        for (nint i = 0; i < n; i++) list.Add(CFRef.Retain(CF.CFArrayGetValueAtIndex(array, i)));
        return Evidence<List<CFRef>>.Known(list);
    }

    /// <summary>Copies a parameterized attribute with a CF parameter (borrowed).</summary>
    public static unsafe Evidence<CFRef> CopyParameterized(nint element, string attribute, nint parameter)
    {
        nint value;
        var e = AX.AXUIElementCopyParameterizedAttributeValue(element, CF.Str(attribute), parameter, &value);
        if (e != AXError.Success) return Classify<CFRef>(e);
        return value == 0 ? Evidence<CFRef>.Absent("no value") : Evidence<CFRef>.Known(CFRef.Own(value));
    }

    /// <summary>A new AXValue holding a CGPoint (owned).</summary>
    public static unsafe CFRef PointValue(double x, double y)
    {
        var pt = new CGPoint { X = x, Y = y };
        return CFRef.Own(AX.AXValueCreate(AXValueType.CGPoint, &pt));
    }

    /// <summary>An AXValue's CGRect, or null.</summary>
    public static unsafe Rect? RectOf(nint v)
    {
        if (CF.CFGetTypeID(v) != AX.AXValueGetTypeID()) return null;
        CG.CGRect r;
        return AX.AXValueGetValue(v, AXValueType.CGRect, &r) != 0 ? new Rect(r.X, r.Y, r.Width, r.Height) : null;
    }

    /// <summary>An AXValue's CFRange, or null.</summary>
    public static unsafe CFRange? RangeOf(nint v)
    {
        if (CF.CFGetTypeID(v) != AX.AXValueGetTypeID()) return null;
        CFRange r;
        return AX.AXValueGetValue(v, AXValueType.CFRange, &r) != 0 ? r : null;
    }

    /// <summary>A new AXValue holding a CFRange (owned).</summary>
    public static unsafe CFRef RangeValue(long location, long length)
    {
        var r = new CFRange { Location = (nint)location, Length = (nint)length };
        return CFRef.Own(AX.AXValueCreate(AXValueType.CFRange, &r));
    }

    /// <summary>Copies a parameterized attribute whose parameter is an array of integers (AXCellForColumnAndRow: [column, row]).</summary>
    public static unsafe Evidence<CFRef> CopyParameterized(nint element, string attribute, params long[] parameter)
    {
        var numbers = new nint[parameter.Length];
        try
        {
            for (var i = 0; i < parameter.Length; i++) numbers[i] = CF.CreateNumber(parameter[i]);
            nint array;
            fixed (nint* p = numbers) array = CF.CFArrayCreate(0, p, numbers.Length, CF.TypeArrayCallBacks);
            using var arr = CFRef.Own(array);
            nint value;
            var e = AX.AXUIElementCopyParameterizedAttributeValue(element, CF.Str(attribute), arr.Ptr, &value);
            if (e != AXError.Success) return Classify<CFRef>(e);
            return value == 0 ? Evidence<CFRef>.Absent("no value") : Evidence<CFRef>.Known(CFRef.Own(value));
        }
        finally
        {
            foreach (var n in numbers) if (n != 0) CF.CFRelease(n);
        }
    }
}
