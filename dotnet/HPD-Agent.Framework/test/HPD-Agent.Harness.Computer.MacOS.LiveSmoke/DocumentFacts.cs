using System.Runtime.InteropServices;

/// <summary>What each window of a process says of its document: the file it names, and whether its close button marks it as edited.</summary>
internal static partial class DocumentFacts
{
    private const string Ax = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
    private const string Cf = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    [LibraryImport(Ax)] private static partial nint AXUIElementCreateApplication(int pid);
    [LibraryImport(Ax)] private static partial int AXUIElementCopyAttributeValue(nint element, nint attribute, out nint value);
    [LibraryImport(Cf, StringMarshalling = StringMarshalling.Utf8)] private static partial nint CFStringCreateWithCString(nint allocator, string text, uint encoding);
    [LibraryImport(Cf)] private static partial nint CFArrayGetCount(nint array);
    [LibraryImport(Cf)] private static partial nint CFArrayGetValueAtIndex(nint array, nint index);
    [LibraryImport(Cf)] private static partial nint CFCopyDescription(nint value);
    [LibraryImport(Cf)] private static partial int CFStringGetCString(nint text, [Out] byte[] buffer, nint size, uint encoding);
    [LibraryImport(Cf)] private static partial void CFRelease(nint value);
    private const uint Utf8 = 0x08000100;

    public static string Of(int processId)
    {
        var app = AXUIElementCreateApplication(processId);
        var error = Copy(app, "AXWindows", out var windows);
        if (error != 0) { CFRelease(app); return $"documents of {processId}: error {error}"; }
        var said = new List<string>();
        for (nint i = 0; i < CFArrayGetCount(windows); i++)
        {
            var window = CFArrayGetValueAtIndex(windows, i);
            var edited = "no close button";
            if (Copy(window, "AXCloseButton", out var close) == 0) { edited = Text(close, "AXEdited"); CFRelease(close); }
            said.Add($"{Text(window, "AXTitle")}: document {Text(window, "AXDocument")}, edited {edited}, window edited {Text(window, "AXEdited")}");
        }
        CFRelease(windows);
        CFRelease(app);
        return string.Join("\n     ", said);
    }

    private static int Copy(nint element, string attribute, out nint value)
    {
        var name = CFStringCreateWithCString(0, attribute, Utf8);
        try { return AXUIElementCopyAttributeValue(element, name, out value); }
        finally { CFRelease(name); }
    }

    private static string Text(nint element, string attribute)
    {
        var error = Copy(element, attribute, out var value);
        if (error != 0 || value == 0) return $"(error {error})";
        var described = CFCopyDescription(value);
        var buffer = new byte[2048];
        var ok = CFStringGetCString(described, buffer, buffer.Length, Utf8) != 0;
        CFRelease(described);
        CFRelease(value);
        return ok ? System.Text.Encoding.UTF8.GetString(buffer, 0, Array.IndexOf(buffer, (byte)0)) : "(long)";
    }
}
