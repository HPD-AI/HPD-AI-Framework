using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.MacOS.Native;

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

    /// <summary>The per-application AX messaging timeout, so a hung app answers "cannot complete" instead of blocking.</summary>
    public const float MessagingTimeoutSeconds = 2f;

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

    public static Evidence<T> Classify<T>(AXError e) => e switch
    {
        AXError.AttributeUnsupported or AXError.NoValue or AXError.ActionUnsupported or AXError.ParameterizedAttributeUnsupported
            or AXError.NotImplemented or AXError.NotificationUnsupported => Evidence<T>.Absent("not supported"),
        AXError.InvalidUIElement => Evidence<T>.Absent("gone"),
        AXError.CannotComplete => Evidence<T>.Unknown("cannot complete (the app is busy or did not answer in time)"),
        AXError.APIDisabled => Evidence<T>.Unknown("accessibility is not enabled for this process"),
        _ => Evidence<T>.Unknown($"AXError {e}"),
    };

    /// <summary>Copies one attribute as an owned reference.</summary>
    public static unsafe Evidence<CFRef> Copy(nint element, string attribute)
    {
        nint value;
        var e = AX.AXUIElementCopyAttributeValue(element, CF.Str(attribute), &value);
        if (e != AXError.Success) return Classify<CFRef>(e);
        return value == 0 ? Evidence<CFRef>.Absent("no value") : Evidence<CFRef>.Known(CFRef.Own(value));
    }

    /// <summary>Copies an attribute and renders it as text (see <see cref="Render"/>).</summary>
    public static Evidence<string> CopyText(nint element, string attribute)
    {
        var v = Copy(element, attribute);
        if (!v.IsKnown) return v.IsAbsent ? Evidence<string>.Absent(v.Reason) : Evidence<string>.Unknown(v.Reason);
        using var r = v.Value!;
        return Render(r.Ptr);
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

    public static unsafe Evidence<CGPoint> Point(nint element, string attribute)
    {
        var v = Copy(element, attribute);
        if (!v.IsKnown) return v.IsAbsent ? Evidence<CGPoint>.Absent(v.Reason) : Evidence<CGPoint>.Unknown(v.Reason);
        using var r = v.Value!;
        CGPoint p;
        return CF.CFGetTypeID(r.Ptr) == AX.AXValueGetTypeID() && AX.AXValueGetValue(r.Ptr, AXValueType.CGPoint, &p) != 0 ? Evidence<CGPoint>.Known(p) : Evidence<CGPoint>.Unknown("not a point");
    }

    public static unsafe Evidence<CGSize> Size(nint element, string attribute)
    {
        var v = Copy(element, attribute);
        if (!v.IsKnown) return v.IsAbsent ? Evidence<CGSize>.Absent(v.Reason) : Evidence<CGSize>.Unknown(v.Reason);
        using var r = v.Value!;
        CGSize s;
        return CF.CFGetTypeID(r.Ptr) == AX.AXValueGetTypeID() && AX.AXValueGetValue(r.Ptr, AXValueType.CGSize, &s) != 0 ? Evidence<CGSize>.Known(s) : Evidence<CGSize>.Unknown("not a size");
    }
}
