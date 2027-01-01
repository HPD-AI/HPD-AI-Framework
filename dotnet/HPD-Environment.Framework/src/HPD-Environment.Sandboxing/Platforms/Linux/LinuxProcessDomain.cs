using System.Runtime.InteropServices;

namespace HPD.Environment.Sandboxing.Platforms.Linux;

/// <summary>
/// Whether the kernel can keep the processes of a sandbox apart without process ids of their own: a Landlock domain that also covers
/// signals, which Linux has from 6.12. <c>hpd-sandbox-init --own-domain</c> uses it.
/// </summary>
internal static partial class LinuxProcessDomain
{
    private const nint CreateRuleset = 444;
    private const ulong Signals = 1 << 1;

    /// <summary>Tried, not read from a version: a kernel can be built or started without it, and a container's rules can refuse it.</summary>
    public static bool IsAvailable { get; } = OperatingSystem.IsLinux() && Try();

    private static bool Try()
    {
        var rules = new Rules { Scoped = Signals };
        nint file = Call(CreateRuleset, in rules, (nuint)Marshal.SizeOf<Rules>(), 0);
        if (file < 0)
            return false;
        _ = Close((int)file);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rules
    {
        public ulong Files;
        public ulong Network;
        public ulong Scoped;
    }

    [LibraryImport("libc", EntryPoint = "syscall")]
    private static partial nint Call(nint number, in Rules rules, nuint size, uint flags);

    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int file);
}
