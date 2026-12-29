using System.Runtime.InteropServices;

namespace HPD.Environment.Sandboxing.Platforms.Linux;

/// <summary>
/// Where <c>hpd-sandbox-init</c> is, the first process in a sandbox (<c>Native/hpd-sandbox-init.c</c>). It comes with the package.
/// </summary>
internal static class LinuxSandboxInit
{
    public const string FileName = "hpd-sandbox-init";

    public static string? Find(string? directory = null)
    {
        directory ??= AppContext.BaseDirectory;
        string architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        string? found = new[] { Path.Combine(directory, "runtimes", $"linux-{architecture}", "native", FileName), Path.Combine(directory, FileName) }
            .FirstOrDefault(File.Exists);
        if (found is not null && !OperatingSystem.IsWindows())
            AllowRunning(found);
        return found;
    }

    /// <summary>A package's files can arrive without the permission to run them.</summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void AllowRunning(string path)
    {
        const UnixFileMode Run = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        UnixFileMode mode = File.GetUnixFileMode(path);
        if ((mode & Run) != Run)
        {
            try { File.SetUnixFileMode(path, mode | Run); }
            catch (UnauthorizedAccessException) { }
        }
    }
}
