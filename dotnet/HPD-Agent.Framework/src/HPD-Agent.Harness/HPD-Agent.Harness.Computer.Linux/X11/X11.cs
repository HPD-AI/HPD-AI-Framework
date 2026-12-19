using System.Runtime.InteropServices;

namespace HPD.Agent.ToolHarness.Computer.Linux.X11;

// Hand-written Xlib and XTest bindings (X11/Xlib.h, X11/extensions/XTest.h). XIDs (Window, Atom,
// KeySym) are C `unsigned long`: nuint on LP64 Linux. All calls run under X11Input's lock.
internal static unsafe partial class Xlib
{
    private const string Lib = "libX11.so.6";
    private const string Tst = "libXtst.so.6";

    public const int RevertToParent = 2;
    public const int IsViewable = 2;
    public const nuint PointerRoot = 1;
    public const nuint AnyPropertyType = 0;

    [LibraryImport(Lib)] public static partial int XInitThreads();
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial nint XOpenDisplay(string? name);
    [LibraryImport(Lib)] public static partial int XCloseDisplay(nint display);
    [LibraryImport(Lib)] public static partial nuint XDefaultRootWindow(nint display);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial nuint XInternAtom(nint display, string name, int onlyIfExists);
    [LibraryImport(Lib)] public static partial int XGetWindowProperty(nint display, nuint w, nuint property, nint offset, nint length, int delete, nuint reqType,
        nuint* actualType, int* actualFormat, nuint* nitems, nuint* bytesAfter, byte** prop);
    [LibraryImport(Lib)] public static partial int XQueryTree(nint display, nuint w, nuint* root, nuint* parent, nuint** children, uint* count);
    [LibraryImport(Lib)] public static partial int XGetWindowAttributes(nint display, nuint w, byte* attributes);
    [LibraryImport(Lib)] public static partial int XFree(void* data);
    [LibraryImport(Lib)] public static partial int XGetInputFocus(nint display, nuint* focus, int* revertTo);
    [LibraryImport(Lib)] public static partial int XSetInputFocus(nint display, nuint focus, int revertTo, nuint time);
    [LibraryImport(Lib)] public static partial int XRaiseWindow(nint display, nuint w);
    [LibraryImport(Lib)] public static partial byte XKeysymToKeycode(nint display, nuint keysym);
    [LibraryImport(Lib)] public static partial nuint* XGetKeyboardMapping(nint display, byte firstKeycode, int count, int* keysymsPerKeycode);
    [LibraryImport(Lib)] public static partial int XChangeKeyboardMapping(nint display, int firstKeycode, int keysymsPerKeycode, nuint* keysyms, int numCodes);
    [LibraryImport(Lib)] public static partial int XDisplayKeycodes(nint display, int* min, int* max);
    [LibraryImport(Lib)] public static partial int XSync(nint display, int discard);
    [LibraryImport(Lib)] public static partial int XTranslateCoordinates(nint display, nuint src, nuint dst, int srcX, int srcY, int* dstX, int* dstY, nuint* child);
    [LibraryImport(Lib)] public static partial nint XGetImage(nint display, nuint drawable, int x, int y, uint width, uint height, nuint planeMask, int format);
    [LibraryImport(Lib)] public static partial int XDestroyImage(nint image);
    [LibraryImport(Tst)] public static partial int XTestQueryExtension(nint display, int* eventBase, int* errorBase, int* major, int* minor);
    [LibraryImport(Tst)] public static partial int XTestFakeMotionEvent(nint display, int screen, int x, int y, nuint delay);
    [LibraryImport(Tst)] public static partial int XTestFakeButtonEvent(nint display, uint button, int isPress, nuint delay);
    [LibraryImport(Tst)] public static partial int XTestFakeKeyEvent(nint display, uint keycode, int isPress, nuint delay);

    public const int ZPixmap = 2;

    /// <summary>XImage (LP64): width 0, height 4, data 16, bytes_per_line 44, bits_per_pixel 48, red/green/blue masks 56/64/72.</summary>
    public const int ImageData = 16, ImageBytesPerLine = 44, ImageBitsPerPixel = 48, ImageRedMask = 56, ImageBlueMask = 72;

    /// <summary>XWindowAttributes is 136 bytes on LP64; map_state is the int at offset 92, width/height at 8/12.</summary>
    public const int AttributesSize = 136, MapStateOffset = 92, WidthOffset = 8, HeightOffset = 12;
}
