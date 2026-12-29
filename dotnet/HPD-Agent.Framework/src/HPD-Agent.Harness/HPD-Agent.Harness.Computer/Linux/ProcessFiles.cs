using System.Globalization;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>What <c>/proc</c> says about a process.</summary>
internal static class ProcessFiles
{
    // In a sandbox inside a container /proc is the container's, where our ids name other processes.
    private static readonly bool Ours = IsOurs(ReadStatus());

    /// <summary>The folder of a process, or null when <c>/proc</c> counts processes in another PID namespace than ours.</summary>
    internal static string? Folder(int processId) => Ours ? $"/proc/{processId.ToString(CultureInfo.InvariantCulture)}" : null;

    /// <param name="status">Our own status file: it lists our id in every PID namespace from the one of <c>/proc</c> to ours.</param>
    internal static bool IsOurs(string status)
    {
        var line = status.Split('\n').FirstOrDefault(l => l.StartsWith("NSpid:", StringComparison.Ordinal));
        return line is null || line["NSpid:".Length..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length <= 1;
    }

    private static string ReadStatus()
    {
        try { return File.ReadAllText("/proc/self/status"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }
}
