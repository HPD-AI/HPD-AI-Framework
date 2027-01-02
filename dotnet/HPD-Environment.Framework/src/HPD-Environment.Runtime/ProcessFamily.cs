using System.Diagnostics;
using System.Runtime.InteropServices;

namespace HPD.Environment.Runtime;

/// <summary>A program, what it started and what that started, to be ended together.</summary>
internal static partial class ProcessFamily
{
    /// <summary>Ends a process and all below it at once.</summary>
    /// <remarks>
    /// To be used in place of <c>Kill(entireProcessTree: true)</c>. On macOS that one stops each process before it ends it, and the system can
    /// then tell everything in the caller's own process group to end too: the terminal that the application runs in, for example. .NET 10 has
    /// this and keeps it (dotnet/runtime#131944).
    /// </remarks>
    public static void KillTree(this Process process)
    {
        if (!OperatingSystem.IsMacOS())
        {
            process.Kill(entireProcessTree: true);
            return;
        }

        // Nothing below one that has ended can be found by its number, which may be another program's by now.
        if (process.HasExited)
            return;

        var open = new Queue<Process>(Of(process.Id));
        HashSet<int> seen = [process.Id, .. open.Select(static one => one.Id)];
        process.Kill();
        while (open.TryDequeue(out Process? one))
        {
            // It was not stopped, so it can have started more since.
            foreach (Process late in Of(one.Id))
            {
                if (seen.Add(late.Id))
                    open.Enqueue(late);
                else
                    late.Dispose();
            }

            End([one]);
        }
    }

    /// <summary>All below a process that run now. Each is known by its start too, so another process that gets its number later is not taken for it.</summary>
    public static IReadOnlyList<Process> Of(int pid)
    {
        List<Process> family = [];
        HashSet<int> seen = [pid];
        Queue<int> open = new([pid]);
        while (open.TryDequeue(out int parent))
        {
            foreach (int child in Children(parent))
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

    /// <summary>What a process has started itself and still runs, on Linux and macOS.</summary>
    public static IReadOnlyList<int> Children(int pid) => OperatingSystem.IsMacOS() ? MacChildren(pid) : LinuxChildren(pid);

    private static List<int> LinuxChildren(int pid)
    {
        var children = new List<int>();
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), out var candidate)) continue;
            try
            {
                // /proc/<pid>/stat: "pid (comm) state ppid ..."; comm may hold spaces and parentheses.
                var stat = File.ReadAllText(Path.Combine(directory, "stat"));
                var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                if (fields.Length > 1 && int.TryParse(fields[1], out var parent) && parent == pid) children.Add(candidate);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return children;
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
