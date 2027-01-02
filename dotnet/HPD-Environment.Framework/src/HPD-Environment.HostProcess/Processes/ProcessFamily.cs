using System.Diagnostics;
using System.Runtime.InteropServices;

namespace HPD.Environment.HostProcess;

/// <summary>What a program started and what that started, to be ended when the program itself has ended first.</summary>
internal static partial class ProcessFamily
{
    /// <summary>All that run now. Each is known by its start too, so another process that gets its number later is not taken for it.</summary>
    public static IReadOnlyList<Process> Of(int pid)
    {
        List<Process> family = [];
        HashSet<int> seen = [pid];
        Queue<int> open = new([pid]);
        while (open.TryDequeue(out int parent))
        {
            foreach (int child in OperatingSystem.IsMacOS() ? (IReadOnlyList<int>)MacChildren(parent) : UnixSignals.Children(parent))
            {
                if (!seen.Add(child))
                    continue;
                open.Enqueue(child);
                try
                {
                    var process = Process.GetProcessById(child);
                    _ = process.StartTime;
                    family.Add(process);
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // It has just ended.
                }
            }
        }

        return family;
    }

    public static void End(IReadOnlyList<Process> family)
    {
        foreach (var process in family)
        {
            using (process)
            {
                try { process.Kill(); }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // It has ended, or belongs to another user now.
                }
            }
        }
    }

    private static unsafe int[] MacChildren(int parent)
    {
        int[] found = new int[256];
        while (true)
        {
            int count;
            fixed (int* buffer = found)
                count = proc_listchildpids(parent, buffer, found.Length * sizeof(int));
            if (count < found.Length)
                return count <= 0 ? [] : found[..count];
            found = new int[found.Length * 2];
        }
    }

    /// <returns>How many there are.</returns>
    [LibraryImport("libproc")]
    private static unsafe partial int proc_listchildpids(int parent, int* buffer, int size);
}
