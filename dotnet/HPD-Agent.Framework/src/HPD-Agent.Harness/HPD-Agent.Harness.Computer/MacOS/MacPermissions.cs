using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace HPD.Agent.ToolHarness.Computer.MacOS;

/// <summary>
/// The two permissions (TCC) the macOS backends need, for this process: Accessibility (the AX tree and posted
/// input) and Screen Recording (capture). Granted per user and per program, by the user, in System Settings.
/// </summary>
[SupportedOSPlatform("macos")]
internal static unsafe partial class MacPermissions
{
    private const string ApplicationServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    /// <summary>Whether this process may use the accessibility API and post events.</summary>
    public static bool Accessibility => AXIsProcessTrusted() != 0;

    /// <summary>Whether this process may capture the screen.</summary>
    public static bool ScreenRecording => CGPreflightScreenCaptureAccess() != 0;

    /// <summary>
    /// Asks for whichever is missing: the system shows its prompts (and lists this program in System Settings) in
    /// this process's GUI session. Nothing changes until the user approves there.
    /// </summary>
    public static void Request()
    {
        if (!Accessibility)
        {
            var handle = NativeLibrary.Load(ApplicationServices);
            var cf = NativeLibrary.Load(CoreFoundation);
            var key = *(nint*)NativeLibrary.GetExport(handle, "kAXTrustedCheckOptionPrompt");
            var yes = *(nint*)NativeLibrary.GetExport(cf, "kCFBooleanTrue");
            var dict = CFDictionaryCreate(0, &key, &yes, 1, NativeLibrary.GetExport(cf, "kCFTypeDictionaryKeyCallBacks"),
                NativeLibrary.GetExport(cf, "kCFTypeDictionaryValueCallBacks"));
            try { AXIsProcessTrustedWithOptions(dict); }
            finally { if (dict != 0) CFRelease(dict); }
        }
        if (!ScreenRecording) CGRequestScreenCaptureAccess();
    }

    [LibraryImport(ApplicationServices)] private static partial byte AXIsProcessTrusted();
    [LibraryImport(ApplicationServices)] private static partial byte AXIsProcessTrustedWithOptions(nint options);
    [LibraryImport(CoreGraphics)] private static partial byte CGPreflightScreenCaptureAccess();
    [LibraryImport(CoreGraphics)] private static partial byte CGRequestScreenCaptureAccess();
    [LibraryImport(CoreFoundation)] private static partial nint CFDictionaryCreate(nint allocator, nint* keys, nint* values, nint count, nint keyCallbacks, nint valueCallbacks);
    [LibraryImport(CoreFoundation)] private static partial void CFRelease(nint cf);
}
