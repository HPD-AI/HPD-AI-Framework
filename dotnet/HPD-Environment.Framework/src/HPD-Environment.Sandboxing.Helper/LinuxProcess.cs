using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace HPD.Environment.Sandboxing.Helper;

/// <summary>A process of this container. Its start time tells it from a later one with the same number.</summary>
internal sealed partial record LinuxProcess(int Id, string StartTime)
{
    public const int Terminate = 15;
    public const int Kill = 9;

    private const int ChildEnded = 17;

    /// <summary>The process, or null when there is none.</summary>
    public static LinuxProcess? Find(int id) => Read(id) is { } facts ? new LinuxProcess(id, facts.StartTime) : null;

    public bool IsRunning => Read(Id) is { } facts && facts.StartTime == StartTime;

    /// <summary>The processes it started and that still run.</summary>
    public IReadOnlyList<LinuxProcess> Children
    {
        get
        {
            string parent = Id.ToString(CultureInfo.InvariantCulture);
            var children = new List<LinuxProcess>();
            foreach (string directory in Directory.EnumerateDirectories("/proc"))
            {
                if (int.TryParse(Path.GetFileName(directory), CultureInfo.InvariantCulture, out int id) &&
                    Read(id) is { } facts && facts.Parent == parent)
                    children.Add(new LinuxProcess(id, facts.StartTime));
            }
            return children;
        }
    }

    public void Signal(int number)
    {
        if (IsRunning)
            _ = SendSignal(Id, number);
    }

    /// <summary>Whether it ended within this time.</summary>
    public async Task<bool> HasEndedAsync(TimeSpan within)
    {
        for (long start = Stopwatch.GetTimestamp(); IsRunning; await Task.Delay(10).ConfigureAwait(false))
        {
            if (Stopwatch.GetElapsedTime(start) >= within)
                return false;
        }
        return true;
    }

    /// <summary>Children that end leave nothing behind.</summary>
    public static void LetChildrenGo() => _ = SetSignalHandler(ChildEnded, 1 /* ignore */);

    /// <summary>The user and the group a folder belongs to, as this container sees them.</summary>
    public static (uint User, uint Group) OwnerOf(string folder)
    {
        // struct statx, which is the same on every processor: the user is its sixth number, and the group the next.
        var facts = new uint[64];
        return GetFacts(-100 /* relative to here */, folder, 0, 0x18 /* user and group */, facts) == 0
            ? (facts[5], facts[6])
            : throw new IOException($"The owner of {folder} cannot be read (error {Marshal.GetLastPInvokeError()}).");
    }

    private static (string Parent, string StartTime)? Read(int id)
    {
        string text;
        try { text = File.ReadAllText($"/proc/{id}/stat"); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        // The second field is the program's name in brackets, which may hold anything.
        string[] fields = text[(text.LastIndexOf(')') + 2)..].Split(' ');
        return fields[0] is "Z" or "X" ? null : (fields[1], fields[19]);
    }

    [LibraryImport("libc", EntryPoint = "kill")]
    private static partial int SendSignal(int process, int signal);

    [LibraryImport("libc", EntryPoint = "statx", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int GetFacts(int relativeTo, string path, int flags, uint wanted, uint[] facts);

    [LibraryImport("libc", EntryPoint = "signal")]
    private static partial nint SetSignalHandler(int signal, nint handler);
}
