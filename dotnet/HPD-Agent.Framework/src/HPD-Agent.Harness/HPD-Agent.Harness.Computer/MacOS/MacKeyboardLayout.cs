using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.MacOS.Native;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer.MacOS;

/// <summary>
/// Which key has a character on the keyboard layout in use, for chords: an app reads a shortcut from the character its key
/// types, and the key of a US "a" types "q" on a French layout (spec modifiers.rules).
/// </summary>
/// <remarks>
/// HIToolbox reads the layout. An app with a user interface may ask it only on its main thread, any other process on one
/// thread at a time; breaking that ends the process. So the question goes to the main thread where that serves its queue,
/// and is asked here, one at a time, where nothing does.
/// </remarks>
[SupportedOSPlatform("macos")]
internal static unsafe partial class MacKeyboardLayout
{
    private static readonly Lock OneAtATime = new();
    private static volatile bool _serving, _stalled;

    /// <summary>Lets the main thread, which must be the caller, answer for the system's libraries until <paramref name="work"/> is done.</summary>
    public static T Serve<T>(Task<T> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (pthread_main_np() == 0) return work.GetAwaiter().GetResult();
        _serving = true;
        var loop = CF.CFRunLoopGetCurrent();
        _ = work.ContinueWith(_ => CF.CFRunLoopStop(loop), TaskScheduler.Default);
        while (!work.IsCompleted)
            if (CF.CFRunLoopRunInMode(CF.RunLoopDefaultMode, 1, 0) == CF.RunLoopRunFinished) System.Threading.Thread.Sleep(20);
        return work.GetAwaiter().GetResult();
    }

    /// <summary>The key that types what this one is named for, and whether it takes Shift. Null: the layout has none, or did not answer.</summary>
    internal static (ushort Code, bool Shift)? KeyFor(Key key, bool command)
    {
        // The printable keys' X11 names are their ASCII characters.
        if (NativeKeyCodes.X11Keysym(key) is not { } c || c is <= ' ' or > '~') return null;
        var read = new Reading((char)c, command);
        if (pthread_main_np() != 0) read.Run();
        else if (_serving || *NSApp != 0)
        {
            // A main thread that is busy costs one wait, not one for every key.
            if (_stalled) return null;
            var handle = GCHandle.Alloc(read);
            dispatch_async_f(MainQueue, GCHandle.ToIntPtr(handle), &OnMain);
            if (!read.Done.Wait(TimeSpan.FromSeconds(1))) { _stalled = true; return null; }
        }
        else lock (OneAtATime) read.Run();
        return read.Found;
    }

    /// <summary>
    /// The key whose own character is <paramref name="wanted"/>, else the one that types it with Shift. Digits too: on a French
    /// layout the plain key of "1" types "&amp;", and a menu's cmd+1 does not answer to it, nor to the keypad's 1 (live macOS runs).
    /// </summary>
    internal static (ushort Code, bool Shift)? Find(char wanted, Func<ushort, bool, char?> types)
    {
        foreach (var shift in new[] { false, true })
            for (ushort code = 0; code < 128; code++)
                if (!Keypad.Keys.Contains(code) && types(code, shift) == wanted) return (code, shift);
        return null;
    }

    /// <summary>The keypad types digits and signs without Shift on every layout, but is not the key a shortcut names. 0x47 and 0x51 are its Clear and "=", which no key here is named for.</summary>
    private static class Keypad
    {
        public static readonly HashSet<ushort> Keys =
            [0x47, 0x51, .. Enum.GetValues<Key>().Where(k => k.ToString().StartsWith("Kp", StringComparison.Ordinal)).Select(NativeKeyCodes.MacVirtualKey).OfType<ushort>()];
    }

    private sealed class Reading(char wanted, bool command)
    {
        public ManualResetEventSlim Done { get; } = new();
        public (ushort, bool)? Found { get; private set; }

        public void Run()
        {
            using var source = CFRef.Own(TISCopyCurrentKeyboardLayoutInputSource());
            if (!source.IsInvalid && TISGetInputSourceProperty(source.Ptr, LayoutData) is var data && data != 0 && CFDataGetBytePtr(data) is var layout && layout != 0)
            {
                var keyboard = (uint)LMGetKbdType();
                Found = Find(wanted, (code, shift) => Types(layout, keyboard, code, shift));
            }
            Done.Set();
        }

        /// <summary>The one character a key types; none for a dead key or a ligature. Some layouts change their letters while Command is held.</summary>
        private char? Types(nint layout, uint keyboard, ushort code, bool shift)
        {
            uint dead = 0;
            nuint length = 0;
            var text = stackalloc char[4];
            var state = (command ? 1u : 0u) | (shift ? 2u : 0u);
            return UCKeyTranslate(layout, code, 0, state, keyboard, 0, &dead, 4, &length, text) == 0 && dead == 0 && length == 1 ? char.ToLowerInvariant(text[0]) : null;
        }
    }

    [UnmanagedCallersOnly]
    private static void OnMain(nint context)
    {
        var handle = GCHandle.FromIntPtr(context);
        var read = (Reading)handle.Target!;
        handle.Free();
        read.Run();
        _stalled = false;
    }

    private const string Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon";
    private const string LibSystem = "/usr/lib/libSystem.B.dylib";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    private static readonly nint LayoutData = *(nint*)NativeLibrary.GetExport(NativeLibrary.Load(Carbon), "kTISPropertyUnicodeKeyLayoutData");
    /// <summary>Set once the process has a user interface.</summary>
    private static readonly nint* NSApp = (nint*)NativeLibrary.GetExport(NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit"), "NSApp");
    private static readonly nint MainQueue = NativeLibrary.GetExport(NativeLibrary.Load(LibSystem), "_dispatch_main_q");

    [LibraryImport(Carbon)] private static partial nint TISCopyCurrentKeyboardLayoutInputSource();
    [LibraryImport(Carbon)] private static partial nint TISGetInputSourceProperty(nint source, nint key);
    [LibraryImport(Carbon)] private static partial byte LMGetKbdType();
    [LibraryImport(Carbon)] private static partial int UCKeyTranslate(nint layout, ushort code, ushort action, uint modifiers, uint keyboard, uint options, uint* dead, nuint max, nuint* length, char* text);
    [LibraryImport(CoreFoundation)] private static partial nint CFDataGetBytePtr(nint data);
    [LibraryImport(LibSystem)] private static partial int pthread_main_np();
    [LibraryImport(LibSystem)] private static partial void dispatch_async_f(nint queue, nint context, delegate* unmanaged<nint, void> work);
}
