namespace HPD.ML.NeuralNetworks.Pjrt;

using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Text;

/// <summary>
/// The processor this runs on. A plugin compiles for the processor it finds, and a program that uses instructions
/// another one lacks ends the process when it runs, with nothing to catch. No plugin says which processor that is in
/// what it says of itself or of its devices, so it is asked here and is part of what a compiled step is filed under.
/// </summary>
internal static class Processor
{
    public static string Description { get; } = Describe();

    private static string Describe()
    {
        var text = new StringBuilder().Append(RuntimeInformation.ProcessArchitecture);
        if (X86Base.IsSupported)
            X86(text);
        else if (OperatingSystem.IsLinux())
            Linux(text);
        else if (OperatingSystem.IsMacOS())
            Mac(text);
        else
            text.Append(' ').Append(Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"));
        return text.ToString();
    }

    /// <summary>What the processor says of itself: its maker, its model and every word of its features.</summary>
    private static void X86(StringBuilder text)
    {
        var (most, maker1, maker3, maker2) = X86Base.CpuId(0, 0);
        text.Append($" {maker1:X8}{maker2:X8}{maker3:X8}");
        var (model, _, ecx, edx) = X86Base.CpuId(1, 0);
        // Not the second register: it holds the number of the core that happens to be asked.
        text.Append($" {model:X8} {ecx:X8}{edx:X8}");
        if (most >= 7)
        {
            var (last, ebx, ecx7, edx7) = X86Base.CpuId(7, 0);
            text.Append($" {ebx:X8}{ecx7:X8}{edx7:X8}");
            if (last >= 1)
            {
                var (eax, _, _, edx1) = X86Base.CpuId(7, 1);
                text.Append($" {eax:X8}{edx1:X8}");
            }
        }
        var (extended, _, _, _) = X86Base.CpuId(unchecked((int)0x80000000), 0);
        if (unchecked((uint)extended) >= 0x80000001)
        {
            var (_, _, ecxMore, edxMore) = X86Base.CpuId(unchecked((int)0x80000001), 0);
            text.Append($" {ecxMore:X8}{edxMore:X8}");
        }
        // An operating system may leave the wide registers off on a processor that has them.
        text.Append($" {Avx.IsSupported} {Avx512F.IsSupported}");
    }

    /// <summary>The lines about the kinds of core and their features, each once: cores of one machine may differ.</summary>
    private static void Linux(StringBuilder text)
    {
        try
        {
            foreach (var line in File.ReadLines("/proc/cpuinfo")
                .Where(l => l.StartsWith("Features", StringComparison.Ordinal) || l.StartsWith("CPU ", StringComparison.Ordinal))
                .Distinct().Order(StringComparer.Ordinal))
                text.Append('\n').Append(line);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static unsafe void Mac(StringBuilder text)
    {
        byte* name = stackalloc byte[256];
        nuint length = 256;
        if (sysctlbyname("machdep.cpu.brand_string", name, &length, null, 0) == 0)
            text.Append(' ').Append(Marshal.PtrToStringUTF8((nint)name));
    }

    [DllImport("libSystem.dylib")]
    private static extern unsafe int sysctlbyname(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, void* value, nuint* length, void* given, nuint givenLength);
}
