namespace HPD.Environment.Runtime;

/// <summary>
/// Finds the program of a command on this machine. A system may look for a name in the current folder first, which is often a project that others
/// wrote, so a program lying there would run in place of the one that was meant.
/// </summary>
public static class HostCommand
{
    private static readonly string[] WindowsEndings = [".com", ".exe", ".bat", ".cmd"];

    /// <summary>
    /// The command with the full path of its program. A name is looked up in the folders of <c>PATH</c> that are full paths, and nowhere else;
    /// a path is taken as it is. On Windows a batch file, such as <c>npx</c>, is given to the system's <c>cmd.exe</c>.
    /// </summary>
    /// <exception cref="FileNotFoundException">No folder of <c>PATH</c> has the name.</exception>
    /// <exception cref="ArgumentException">An argument would mean something else to <c>cmd.exe</c>.</exception>
    public static IReadOnlyList<string> Resolve(IReadOnlyList<string> command) => Resolve(
        command,
        System.Environment.GetEnvironmentVariable("PATH"),
        OperatingSystem.IsWindows() ? System.Environment.SystemDirectory : null,
        OperatingSystem.IsWindows() ? File.Exists : CanRun);

    /// <param name="windowsSystem">The system folder of Windows; null on another system.</param>
    internal static IReadOnlyList<string> Resolve(
        IReadOnlyList<string> command, string? path, string? windowsSystem, Func<string, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Count == 0 || string.IsNullOrWhiteSpace(command[0]))
            throw new ArgumentException("There is no command.", nameof(command));
        bool windows = windowsSystem is not null;
        string name = command[0];
        string program = name.Contains('/') || windows && (name.Contains('\\') || name.Contains(':')) ? name : Find();
        if (!windows || !program.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) && !program.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            return [program, .. command.Skip(1)];

        // cmd.exe reads these also where the argument is quoted, or takes one without spaces, which is not quoted, apart at them.
        foreach (string argument in command.Skip(1).Prepend(program))
        {
            if (argument.AsSpan().IndexOfAny("\"%&|<>^\r\n") >= 0)
                throw new ArgumentException(
                    $"'{name}' is a batch file on Windows, and '{argument}' has a character that it would read as something else. Name the program that the batch file starts.",
                    nameof(command));
        }

        // Without "call", cmd.exe takes the first and the last quote away when the path has a space. Where somebody has turned "!" into a sign for
        // variables, it is an ordinary one here.
        return [$"{windowsSystem!.TrimEnd('\\')}\\cmd.exe", "/d", "/v:off", "/c", "call", program, .. command.Skip(1)];

        string Find()
        {
            string[] endings = !windows || WindowsEndings.Any(ending => name.EndsWith(ending, StringComparison.OrdinalIgnoreCase)) ? [""] : WindowsEndings;
            foreach (string entry in (path ?? "").Split(windows ? ';' : ':', StringSplitOptions.RemoveEmptyEntries))
            {
                string folder = windows ? entry.Trim().Trim('"').TrimEnd('\\', '/') : entry;
                if (!IsFull(folder))
                    continue;
                foreach (string ending in endings)
                {
                    string candidate = $"{folder}{(windows ? '\\' : '/')}{name}{ending}";
                    if (exists(candidate))
                        return candidate;
                }
            }

            throw new FileNotFoundException($"'{name}' is in no folder of PATH. Install it, or give its full path.", name);
        }

        bool IsFull(string folder) => !windows ? folder.StartsWith('/')
            : folder.StartsWith(@"\\", StringComparison.Ordinal) || folder.Length >= 2 && char.IsAsciiLetter(folder[0]) && folder[1] == ':' &&
                (folder.Length == 2 || folder[2] is '\\' or '/');
    }

    private static bool CanRun(string path) => !OperatingSystem.IsWindows() && File.Exists(path) &&
        (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
}
