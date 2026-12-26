using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using Microsoft.Win32;
using Windows.Win32;
using Windows.Win32.System.Threading;

namespace HPD.Agent.ToolHarness.Computer.Windows;

/// <summary>Where the user's apps save: the profile, then the local drives without the system's own directories.</summary>
[SupportedOSPlatform("windows10.0")]
internal static partial class WindowsDocuments
{
    private static readonly string[] System = ["Windows", "Windows.old", "Program Files", "Program Files (x86)", "ProgramData", "Recovery", "PerfLogs", "$Recycle.Bin", "$WinREAgent", "System Volume Information", "Config.Msi"];

    public static DocumentFiles Create() => new(Places, Arguments, ExtensionsHidden);

    /// <summary>Network drives are not walked: one that does not answer holds a look for many seconds.</summary>
    private static DocumentPlaces Places()
    {
        var drives = DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable && d.IsReady).Select(d => d.RootDirectory.FullName).ToList();
        return new([global::System.Environment.GetFolderPath(global::System.Environment.SpecialFolder.UserProfile), .. drives],
            drives.SelectMany(d => System.Select(s => Path.Combine(d, s))).ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Explorer's "Hide extensions for known file types", which apps follow in their titles. Windows hides them unless told otherwise.</summary>
    private static bool ExtensionsHidden()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            return key?.GetValue("HideFileExt") is not 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or global::System.Security.SecurityException) { return true; }
    }

    /// <summary>The files a process was started with, from its command line. A relative one is left out: its directory is not known.</summary>
    private static unsafe IReadOnlyList<string> Arguments(int processId)
    {
        const int CommandLineInformation = 60;
        var process = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)processId);
        if (process.IsNull) return [];
        try
        {
            _ = NtQueryInformationProcess((nint)process.Value, CommandLineInformation, null, 0, out var size);
            if (size is 0 or > 1 << 20) return [];
            var buffer = new byte[size];
            fixed (byte* at = buffer)
            {
                if (NtQueryInformationProcess((nint)process.Value, CommandLineInformation, at, size, out _) < 0) return [];
                var text = (UnicodeString*)at;
                if (text->Buffer is null || text->Length == 0) return [];
                var line = new string(text->Buffer, 0, text->Length / sizeof(char));
                var split = CommandLineToArgvW(line, out var count);
                if (split is null) return [];
                try
                {
                    var files = new List<string>();
                    for (var i = 1; i < count; i++)
                        if (Marshal.PtrToStringUni(split[i]) is { } argument && DocumentFiles.IsLocal(argument) && File.Exists(argument)) files.Add(argument);
                    return files;
                }
                finally { LocalFree(split); }
            }
        }
        finally { PInvoke.CloseHandle(process); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct UnicodeString
    {
        public ushort Length, MaximumLength;
        public char* Buffer;
    }

    [LibraryImport("ntdll.dll")] private static unsafe partial int NtQueryInformationProcess(nint process, int information, void* buffer, uint size, out uint needed);
    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)] private static unsafe partial nint* CommandLineToArgvW(string line, out int count);
    [LibraryImport("kernel32.dll")] private static unsafe partial nint LocalFree(void* memory);
}
