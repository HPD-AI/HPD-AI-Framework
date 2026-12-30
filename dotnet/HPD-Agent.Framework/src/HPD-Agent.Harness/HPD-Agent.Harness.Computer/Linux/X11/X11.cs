using System.Runtime.InteropServices;

namespace HPD.Agent.ToolHarness.Computer.Linux.X11;

// Hand-written Xlib and XTest bindings (X11/Xlib.h, X11/extensions/XTest.h). XIDs (Window, Atom,
// KeySym) are C `unsigned long`: nuint on LP64 Linux. All calls run under X11Input's lock.
internal static unsafe partial class Xlib
{
    private const string Lib = "libX11.so.6";
    private const string Tst = "libXtst.so.6";
    private const string Res = "libXRes.so.1";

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
    [LibraryImport(Lib)] public static partial int XMapRaised(nint display, nuint w);
    [LibraryImport(Lib)] public static partial nuint XCreateSimpleWindow(nint display, nuint parent, int x, int y, uint width, uint height, uint borderWidth, nuint border, nuint background);
    [LibraryImport(Lib)] public static partial int XDestroyWindow(nint display, nuint w);
    [LibraryImport(Lib)] public static partial int XSetSelectionOwner(nint display, nuint selection, nuint owner, nuint time);
    [LibraryImport(Lib)] public static partial nuint XGetSelectionOwner(nint display, nuint selection);
    [LibraryImport(Lib)] public static partial int XConvertSelection(nint display, nuint selection, nuint target, nuint property, nuint requestor, nuint time);
    [LibraryImport(Lib)] public static partial int XChangeProperty(nint display, nuint w, nuint property, nuint type, int format, int mode, byte* data, int count);
    [LibraryImport(Lib)] public static partial int XNextEvent(nint display, byte* ev);
    [LibraryImport(Lib)] public static partial int XPending(nint display);
    [LibraryImport(Lib)] public static partial int XConnectionNumber(nint display);
    [LibraryImport(Lib)] public static partial int XFlush(nint display);
    [LibraryImport(Lib)] public static partial nint XSetErrorHandler(delegate* unmanaged<nint, nint, int> handler);

    /// <summary>
    /// Xlib's default error handler exits the process; a window that vanishes between two requests (BadWindow) must not
    /// end the helper. Installed once; every caller reads the result of its own requests instead.
    /// </summary>
    public static void IgnoreErrors()
    {
        if (Interlocked.Exchange(ref s_errorsIgnored, 1) == 0) XSetErrorHandler(&OnError);
    }

    private static int s_errorsIgnored;

    [System.Runtime.InteropServices.UnmanagedCallersOnly]
    private static int OnError(nint display, nint error) => 0;
    [LibraryImport(Lib)] public static partial int XMoveResizeWindow(nint display, nuint w, int x, int y, uint width, uint height);
    [LibraryImport(Lib)] public static partial byte XKeysymToKeycode(nint display, nuint keysym);
    [LibraryImport(Lib)] public static partial int XkbLookupKeySym(nint display, byte keycode, uint state, uint* consumed, nuint* keysym);
    [LibraryImport(Lib)] public static partial uint XkbKeysymToModifiers(nint display, nuint keysym);
    [LibraryImport(Lib)] public static partial int XkbGetState(nint display, uint device, byte* state);
    [LibraryImport(Lib)] public static partial int XkbLockModifiers(nint display, uint device, uint affect, uint values);

    /// <summary>XkbStateRec is 18 bytes: the active group at 0, the locked modifiers at 9.</summary>
    public const int XkbStateSize = 18, XkbGroupOffset = 0, XkbLockedModsOffset = 9;
    public const uint XkbUseCoreKbd = 0x100, ShiftMask = 1, LockMask = 2;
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

    [LibraryImport(Res)] public static partial int XResQueryClientIds(nint display, nint count, ClientIdSpec* specs, nint* found, ClientIdValue** ids);
    [LibraryImport(Res)] public static partial int XResGetClientPid(ClientIdValue* value);
    [LibraryImport(Res)] public static partial void XResClientIdsDestroy(nint count, ClientIdValue* ids);

    /// <summary>XResClientIdSpec (X11/extensions/XRes.h): any id of a client, and which of its ids are asked for.</summary>
    [StructLayout(LayoutKind.Sequential)] public struct ClientIdSpec { public nuint Client; public uint Mask; }
    [StructLayout(LayoutKind.Sequential)] public struct ClientIdValue { public ClientIdSpec Spec; public nint Length; public void* Value; }
    public const uint LocalClientPid = 2;

    public const int ZPixmap = 2;

    // XEvent is a 192-byte union. XKeyEvent/XButtonEvent (LP64): type 0, serial 8, send_event 16, display 24, window 32,
    // root 40, subwindow 48, time 56, x 64, y 68, x_root 72, y_root 76, state 80, keycode/button 84, same_screen 88.
    public const int EventSize = 192;
    public const nint KeyPressMask = 1, KeyReleaseMask = 2, ButtonPressMask = 4, ButtonReleaseMask = 8;

    [LibraryImport(Lib)] public static partial int XSendEvent(nint display, nuint w, int propagate, nint eventMask, byte* ev);

    public static void FillKey(byte* ev, bool press, nint display, nuint window, nuint root, uint state, uint keycode)
    {
        new Span<byte>(ev, EventSize).Clear();
        *(int*)ev = press ? 2 : 3; // KeyPress, KeyRelease
        *(int*)(ev + 16) = 1;
        *(nint*)(ev + 24) = display;
        *(nuint*)(ev + 32) = window;
        *(nuint*)(ev + 40) = root;
        *(uint*)(ev + 80) = state;
        *(uint*)(ev + 84) = keycode;
        *(int*)(ev + 88) = 1;
    }

    public static void FillButton(byte* ev, bool press, nint display, nuint window, nuint root, int x, int y, int xRoot, int yRoot, uint button)
    {
        new Span<byte>(ev, EventSize).Clear();
        *(int*)ev = press ? 4 : 5; // ButtonPress, ButtonRelease
        *(int*)(ev + 16) = 1;
        *(nint*)(ev + 24) = display;
        *(nuint*)(ev + 32) = window;
        *(nuint*)(ev + 40) = root;
        *(int*)(ev + 64) = x; *(int*)(ev + 68) = y; *(int*)(ev + 72) = xRoot; *(int*)(ev + 76) = yRoot;
        *(uint*)(ev + 80) = press ? 0u : 256u << (int)(button - 1 > 4 ? 0 : button - 1); // Button1Mask.. held on release
        *(uint*)(ev + 84) = button;
        *(int*)(ev + 88) = 1;
    }

    /// <summary>XImage (LP64): width 0, height 4, data 16, bytes_per_line 44, bits_per_pixel 48, red/green/blue masks 56/64/72.</summary>
    public const int ImageData = 16, ImageBytesPerLine = 44, ImageBitsPerPixel = 48, ImageRedMask = 56, ImageBlueMask = 72;

    /// <summary>XWindowAttributes is 136 bytes on LP64; map_state is the int at offset 92, width/height at 8/12.</summary>
    public const int AttributesSize = 136, MapStateOffset = 92, OverrideRedirectOffset = 120, WidthOffset = 8, HeightOffset = 12;
}
