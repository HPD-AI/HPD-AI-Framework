namespace HPD.Environment.Sandboxing;

using System.Runtime.InteropServices;

/// <summary>
/// A program that comes with one of our packages, as <c>runtimes/&lt;rid&gt;/native/&lt;name&gt;</c>: NuGet puts that beside the application, or in
/// its folder when it is published for one system.
/// </summary>
internal static class PackagedProgram
{
    /// <summary>Where it is, ready to run; null when the package has none for this system.</summary>
    /// <param name="name">Without <c>.exe</c>.</param>
    /// <param name="application">The application's folder; this one's when null.</param>
    public static string? Find(string name, string? application = null)
    {
        application ??= AppContext.BaseDirectory;
        if (OperatingSystem.IsWindows())
            name += ".exe";
        string system = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        string platform = $"{system}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";
        foreach (string path in new[] { Path.Combine(application, name), Path.Combine(application, "runtimes", platform, "native", name) })
        {
            if (!File.Exists(path))
                continue;
            MakeExecutable(path);
            return path;
        }

        return null;
    }

    /// <summary>What to type to run it, on Windows in PowerShell: its full path where it is there, else its name.</summary>
    public static string Command(string name) => Find(name) is { } path ? Quote(path, OperatingSystem.IsWindows()) : name;

    /// <summary>A path with spaces is text to PowerShell, and no command, without the sign in front of it.</summary>
    internal static string Quote(string path, bool powerShell) =>
        !path.Any(char.IsWhiteSpace) ? path : powerShell ? $"& \"{path}\"" : $"\"{path}\"";

    /// <summary>NuGet does not always keep that a file is a program.</summary>
    private static void MakeExecutable(string path)
    {
        if (OperatingSystem.IsWindows())
            return;
        try
        {
            var mode = File.GetUnixFileMode(path);
            if ((mode & UnixFileMode.UserExecute) == 0)
                File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            // Another user's file: then starting it says what is wrong.
        }
    }
}
