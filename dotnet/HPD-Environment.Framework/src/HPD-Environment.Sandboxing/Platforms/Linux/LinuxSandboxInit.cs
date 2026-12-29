using System.Runtime.InteropServices;

namespace HPD.Environment.Sandboxing.Platforms.Linux;

/// <summary>
/// Where <c>hpd-sandbox-init</c> is, the first process in a sandbox (<c>Native/hpd-sandbox-init.c</c>). It comes with the package.
/// </summary>
internal static class LinuxSandboxInit
{
    public const string FileName = "hpd-sandbox-init";

    /// <summary>Where it is in a sandbox. <c>/dev</c> is new in each one, so nothing has to exist there before, and no path of the host shows.</summary>
    public const string InSandbox = "/dev/hpd/init";

    /// <summary>Its argument to do nothing and succeed: a command that every sandbox has, to see whether one can start.</summary>
    public const string Check = "--check";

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
    internal static void AllowRunning(string path)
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
