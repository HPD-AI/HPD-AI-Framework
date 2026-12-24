using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace HPD.Agent.ToolHarness.Computer.MacOS.Native;

// Stage-1 bindings. Signatures follow the macOS SDK headers:
//   HIServices AXUIElement.h, AXValue.h, AXError.h, AXObserver (AXUIElement.h)
//   CoreFoundation CFBase.h, CFString.h, CFNumber.h, CFArray.h, CFDictionary.h, CFRunLoop.h
//   CoreGraphics CGWindow.h; libc sysctl.h
// Every signature is blittable ([LibraryImport], DisableRuntimeMarshalling), so Native AOT needs no stubs at run time.

/// <summary>AXError.h.</summary>
internal enum AXError
{
    Success = 0,
    Failure = -25200,
    IllegalArgument = -25201,
    InvalidUIElement = -25202,
    InvalidUIElementObserver = -25203,
    CannotComplete = -25204,
    AttributeUnsupported = -25205,
    ActionUnsupported = -25206,
    NotificationUnsupported = -25207,
    NotImplemented = -25208,
    NotificationAlreadyRegistered = -25209,
    NotificationNotRegistered = -25210,
    APIDisabled = -25211,
    NoValue = -25212,
    ParameterizedAttributeUnsupported = -25213,
    NotEnoughPrecision = -25214,
}

/// <summary>AXValue.h AXValueType.</summary>
internal enum AXValueType
{
    CGPoint = 1,
    CGSize = 2,
    CGRect = 3,
    CFRange = 4,
    AXError = 5, // stands in a batch for an attribute that could not be read
}

[StructLayout(LayoutKind.Sequential)]
internal struct CGPoint { public double X, Y; }

[StructLayout(LayoutKind.Sequential)]
internal struct CFRange { public nint Location, Length; }

[StructLayout(LayoutKind.Sequential)]
internal struct CGSize { public double Width, Height; }

[SupportedOSPlatform("macos")]
internal static unsafe partial class AX
{
    private const string Lib = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";

    [LibraryImport(Lib)] internal static partial byte AXIsProcessTrusted();
    [LibraryImport(Lib)] internal static partial nint AXUIElementCreateApplication(int pid);
    [LibraryImport(Lib)] internal static partial nint AXUIElementCreateSystemWide();
    [LibraryImport(Lib)] internal static partial nuint AXUIElementGetTypeID();
    [LibraryImport(Lib)] internal static partial AXError AXUIElementCopyAttributeValue(nint element, nint attribute, nint* value);
    [LibraryImport(Lib)] internal static partial AXError AXUIElementCopyMultipleAttributeValues(nint element, nint attributes, uint options, nint* values);
    [LibraryImport(Lib)] internal static partial AXError AXUIElementCopyParameterizedAttributeValue(nint element, nint parameterizedAttribute, nint parameter, nint* result);
    [LibraryImport(Lib)] internal static partial AXError AXUIElementCopyAttributeNames(nint element, nint* names);
    [LibraryImport(Lib)] internal static partial AXError AXUIElementCopyActionNames(nint element, nint* names);
    [LibraryImport(Lib)] internal static partial AXError AXUIElementIsAttributeSettable(nint element, nint attribute, byte* settable);
    [LibraryImport(Lib)] internal static partial AXError AXUIElementSetAttributeValue(nint element, nint attribute, nint value);
    [LibraryImport(Lib)] internal static partial AXError AXUIElementGetAttributeValueCount(nint element, nint attribute, nint* count);
    [LibraryImport(Lib)] internal static partial AXError AXUIElementPerformAction(nint element, nint action);
    [LibraryImport(Lib)] internal static partial AXError AXUIElementCopyElementAtPosition(nint application, float x, float y, nint* element);
    [LibraryImport(Lib)] internal static partial AXError AXUIElementGetPid(nint element, int* pid);
    [LibraryImport(Lib)] internal static partial AXError AXUIElementSetMessagingTimeout(nint element, float timeoutInSeconds);
    [LibraryImport(Lib)] internal static partial nuint AXValueGetTypeID();
    [LibraryImport(Lib)] internal static partial AXValueType AXValueGetType(nint value);
    [LibraryImport(Lib)] internal static partial byte AXValueGetValue(nint value, AXValueType type, void* valuePtr);
    [LibraryImport(Lib)] internal static partial nint AXValueCreate(AXValueType type, void* valuePtr);
    [LibraryImport(Lib)] internal static partial AXError AXObserverCreateWithInfoCallback(int pid, delegate* unmanaged<nint, nint, nint, nint, nint, void> callback, nint* observer);
    [LibraryImport(Lib)] internal static partial AXError AXObserverAddNotification(nint observer, nint element, nint notification, nint refcon);
    [LibraryImport(Lib)] internal static partial AXError AXObserverRemoveNotification(nint observer, nint element, nint notification);
    [LibraryImport(Lib)] internal static partial nint AXObserverGetRunLoopSource(nint observer);
}

[SupportedOSPlatform("macos")]
internal static unsafe partial class CF
{
    internal const string Lib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint Utf8 = 0x08000100; // kCFStringEncodingUTF8
    internal const int NumberSInt64 = 4;  // kCFNumberSInt64Type
    internal const int NumberDouble = 13; // kCFNumberDoubleType

    [LibraryImport(Lib)] internal static partial nint CFRetain(nint cf);
    [LibraryImport(Lib)] internal static partial void CFRelease(nint cf);
    [LibraryImport(Lib)] internal static partial nuint CFGetTypeID(nint cf);
    [LibraryImport(Lib)] internal static partial byte CFEqual(nint a, nint b);
    [LibraryImport(Lib)] internal static partial nuint CFHash(nint cf);
    [LibraryImport(Lib)] internal static partial nuint CFStringGetTypeID();
    [LibraryImport(Lib)] internal static partial nuint CFArrayGetTypeID();
    [LibraryImport(Lib)] internal static partial nuint CFBooleanGetTypeID();
    [LibraryImport(Lib)] internal static partial nuint CFNumberGetTypeID();
    [LibraryImport(Lib)] internal static partial nuint CFDictionaryGetTypeID();
    [LibraryImport(Lib)] internal static partial nuint CFURLGetTypeID();
    [LibraryImport(Lib)] internal static partial nint CFStringCreateWithBytes(nint alloc, byte* bytes, nint numBytes, uint encoding, byte isExternalRepresentation);
    [LibraryImport(Lib)] internal static partial nint CFStringGetLength(nint s);
    [LibraryImport(Lib)] internal static partial nint CFStringGetMaximumSizeForEncoding(nint length, uint encoding);
    [LibraryImport(Lib)] internal static partial byte CFStringGetCString(nint s, byte* buffer, nint size, uint encoding);
    [LibraryImport(Lib)] internal static partial nint CFURLGetString(nint url);
    [LibraryImport(Lib)] internal static partial nint CFArrayGetCount(nint array);
    [LibraryImport(Lib)] internal static partial nint CFArrayGetValueAtIndex(nint array, nint index);
    [LibraryImport(Lib)] internal static partial nint CFArrayCreate(nint alloc, nint* values, nint count, nint callbacks);
    [LibraryImport(Lib)] internal static partial byte CFBooleanGetValue(nint boolean);
    [LibraryImport(Lib)] internal static partial nint CFNumberCreate(nint alloc, int type, void* value);
    [LibraryImport(Lib)] internal static partial byte CFNumberGetValue(nint number, int type, void* value);
    [LibraryImport(Lib)] internal static partial byte CFNumberIsFloatType(nint number);
    [LibraryImport(Lib)] internal static partial nint CFDictionaryGetValue(nint dict, nint key);
    [LibraryImport(Lib)] internal static partial nint CFRunLoopGetCurrent();
    [LibraryImport(Lib)] internal static partial void CFRunLoopAddSource(nint runLoop, nint source, nint mode);
    [LibraryImport(Lib)] internal static partial void CFRunLoopRun();
    internal const int RunLoopRunFinished = 1; // kCFRunLoopRunFinished: the mode has nothing to wait for
    [LibraryImport(Lib)] internal static partial int CFRunLoopRunInMode(nint mode, double seconds, byte returnAfterSourceHandled);
    [LibraryImport(Lib)] internal static partial void CFRunLoopStop(nint runLoop);

    private static readonly nint Handle = NativeLibrary.Load(Lib);

    /// <summary>An exported CF constant (a CFTypeRef variable or a struct), by symbol name.</summary>
    private static nint Export(string name) => NativeLibrary.GetExport(Handle, name);

    internal static readonly nint True = *(nint*)Export("kCFBooleanTrue");
    internal static readonly nint False = *(nint*)Export("kCFBooleanFalse");
    internal static readonly nint Null = *(nint*)Export("kCFNull");
    internal static readonly nint RunLoopDefaultMode = *(nint*)Export("kCFRunLoopDefaultMode");
    internal static readonly nint TypeArrayCallBacks = Export("kCFTypeArrayCallBacks");

    private static readonly Dictionary<string, nint> Interned = new(StringComparer.Ordinal);

    /// <summary>A CFString for an attribute, action or notification name, created once for the process.</summary>
    internal static nint Str(string s)
    {
        lock (Interned)
        {
            if (Interned.TryGetValue(s, out var cf)) return cf;
            return Interned[s] = CreateString(s);
        }
    }

    /// <summary>A new CFString (caller releases).</summary>
    internal static nint CreateString(string s)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(s);
        fixed (byte* p = bytes) return CFStringCreateWithBytes(0, p, bytes.Length, Utf8, 0);
    }

    internal static string? ToStr(nint s)
    {
        if (s == 0 || CFGetTypeID(s) != CFStringGetTypeID()) return null;
        var size = CFStringGetMaximumSizeForEncoding(CFStringGetLength(s), Utf8) + 1;
        var buf = new byte[size];
        fixed (byte* p = buf)
            if (CFStringGetCString(s, p, size, Utf8) == 0) return null;
        var n = Array.IndexOf(buf, (byte)0);
        return System.Text.Encoding.UTF8.GetString(buf, 0, n >= 0 ? n : buf.Length);
    }

    internal static List<string> ToStringList(nint array)
    {
        var list = new List<string>();
        if (array == 0 || CFGetTypeID(array) != CFArrayGetTypeID()) return list;
        var n = CFArrayGetCount(array);
        for (nint i = 0; i < n; i++) if (ToStr(CFArrayGetValueAtIndex(array, i)) is { } s) list.Add(s);
        return list;
    }

    internal static nint CreateNumber(double d) => CFNumberCreate(0, NumberDouble, &d);

    internal static nint CreateNumber(long l) => CFNumberCreate(0, NumberSInt64, &l);

    /// <summary>A CFArray holding CF objects (caller releases).</summary>
    internal static nint CreateArray(params ReadOnlySpan<nint> items)
    {
        fixed (nint* p = items) return CFArrayCreate(0, p, items.Length, TypeArrayCallBacks);
    }
}

[SupportedOSPlatform("macos")]
internal static unsafe partial class CG
{
    private const string Lib = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    internal const uint OnScreenOnly = 1;          // kCGWindowListOptionOnScreenOnly
    internal const uint ExcludeDesktopElements = 16; // kCGWindowListExcludeDesktopElements

    [LibraryImport(Lib)] internal static partial nint CGWindowListCopyWindowInfo(uint option, uint relativeToWindow);

    // CGDisplayConfiguration.h, CGWindow.h (screen capture access, macOS 10.15+)
    [StructLayout(LayoutKind.Sequential)]
    internal struct CGRect { public double X, Y, Width, Height; }

    [LibraryImport(Lib)] internal static partial uint CGMainDisplayID();
    [LibraryImport(Lib)] internal static partial CGRect CGDisplayBounds(uint display);
    [LibraryImport(Lib)] internal static partial byte CGPreflightScreenCaptureAccess();
    [LibraryImport(Lib)] internal static partial nuint CGDisplayPixelsWide(uint display);

    // CGImage.h, CGBitmapContext.h, CGColorSpace.h (drawing a CGImage into BGRA bytes)
    internal const uint BitmapBgraPremultiplied = 2 | (2 << 12); // kCGImageAlphaPremultipliedFirst | kCGBitmapByteOrder32Little
    [LibraryImport(Lib)] internal static partial nuint CGImageGetWidth(nint image);
    [LibraryImport(Lib)] internal static partial nuint CGImageGetHeight(nint image);
    [LibraryImport(Lib)] internal static partial nint CGColorSpaceCreateDeviceRGB();
    [LibraryImport(Lib)] internal static partial void CGColorSpaceRelease(nint space);
    [LibraryImport(Lib)] internal static partial nint CGBitmapContextCreate(void* data, nuint width, nuint height, nuint bitsPerComponent, nuint bytesPerRow, nint space, uint bitmapInfo);
    [LibraryImport(Lib)] internal static partial void CGContextDrawImage(nint context, CGRect rect, nint image);
    [LibraryImport(Lib)] internal static partial void CGContextRelease(nint context);

    // CGEvent.h, CGEventTypes.h
    internal const uint HidEventTap = 0;            // kCGHIDEventTap
    internal const uint SessionEventTap = 1;        // kCGSessionEventTap
    internal const ulong FlagShift = 0x20000;       // kCGEventFlagMaskShift
    internal const ulong FlagControl = 0x40000;     // kCGEventFlagMaskControl
    internal const ulong FlagAlternate = 0x80000;   // kCGEventFlagMaskAlternate
    internal const ulong FlagSecondaryFn = 0x800000; // kCGEventFlagMaskSecondaryFn
    internal const ulong FlagCommand = 0x100000;    // kCGEventFlagMaskCommand

    [LibraryImport(Lib)] internal static partial nint CGEventCreateKeyboardEvent(nint source, ushort virtualKey, byte keyDown);
    [LibraryImport(Lib)] internal static partial void CGEventSetFlags(nint ev, ulong flags);
    [LibraryImport(Lib)] internal static partial nint CGEventCreateMouseEvent(nint source, uint type, CGPoint point, uint button);
    [LibraryImport(Lib)] internal static partial void CGEventSetIntegerValueField(nint ev, uint field, long value);
    [LibraryImport(Lib)] internal static partial nint CGEventCreateScrollWheelEvent2(nint source, uint units, uint wheelCount, int wheel1, int wheel2, int wheel3);

    // CGEventType, CGMouseButton, CGEventField, CGScrollEventUnit
    internal const uint LeftDown = 1, LeftUp = 2, RightDown = 3, RightUp = 4, MouseMoved = 5, LeftDragged = 6, RightDragged = 7, OtherDown = 25, OtherUp = 26, OtherDragged = 27;
    internal const uint ButtonLeft = 0, ButtonRight = 1, ButtonCenter = 2;
    internal const uint MouseEventClickState = 1; // kCGMouseEventClickState
    internal const uint ScrollUnitLine = 1;       // kCGScrollEventUnitLine
    [LibraryImport(Lib)] internal static partial void CGEventPost(uint tap, nint ev);
    [LibraryImport(Lib)] internal static partial void CGEventPostToPid(int pid, nint ev);
    [LibraryImport(Lib)] internal static partial nint CGSessionCopyCurrentDictionary();
    [LibraryImport(Lib)] internal static partial void CGEventKeyboardSetUnicodeString(nint ev, nuint length, char* unicodeString);
}

[SupportedOSPlatform("macos")]
internal static unsafe partial class LibC
{
    private const string Lib = "/usr/lib/libSystem.B.dylib";

    [LibraryImport(Lib)] internal static partial int sysctl(int* name, uint namelen, void* oldp, nuint* oldlenp, void* newp, nuint newlen);

    /// <summary>
    /// A process's start time in microseconds since the epoch (kinfo_proc.kp_proc.p_starttime, the
    /// first field of struct kinfo_proc), or -1. Pid plus start time is the process generation.
    /// </summary>
    internal static long ProcessStart(int pid)
    {
        int* mib = stackalloc int[4] { 1, 14, 1, pid }; // CTL_KERN, KERN_PROC, KERN_PROC_PID
        var buffer = stackalloc byte[1024];               // sizeof(struct kinfo_proc) is 648 on arm64 and x86_64
        nuint len = 1024;
        if (sysctl(mib, 4, buffer, &len, null, 0) != 0 || len < 16) return -1;
        var seconds = *(long*)buffer;
        var micros = *(int*)(buffer + 8);
        return seconds == 0 ? -1 : seconds * 1_000_000 + micros;
    }
}
