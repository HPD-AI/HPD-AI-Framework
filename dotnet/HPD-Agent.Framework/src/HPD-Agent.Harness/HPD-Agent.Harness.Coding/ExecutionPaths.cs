namespace HPD.Agent.ToolHarness.Coding;

/// <summary>
/// Full paths where the agent's programs run. That is not always the application's own system: on Windows with a container they are Linux paths,
/// which <see cref="Path"/> would take for paths of the current drive.
/// </summary>
internal static class ExecutionPaths
{
    /// <summary>Whether a full path is one of Linux or macOS while the application runs on Windows, where two slashes begin the name of another computer.</summary>
    private static bool IsForeign(string path) => OperatingSystem.IsWindows() && path.StartsWith('/') && !path.StartsWith("//", StringComparison.Ordinal);

    /// <summary>The path without <c>.</c> and <c>..</c>, and without a slash at its end.</summary>
    /// <param name="path">A full path, or one in <paramref name="directory"/>.</param>
    /// <param name="directory">A full path.</param>
    public static string Full(string path, string? directory = null) =>
        IsForeign(directory ?? path) || IsForeign(path) ? Unix.Full(path, directory)
        : WithDrive(Path.TrimEndingDirectorySeparator(directory is null ? Path.GetFullPath(path) : Path.GetFullPath(path, directory)));

    // Windows takes both, and programs write both. A path has to be known again by its text.
    private static string WithDrive(string path) =>
        path.Length > 1 && path[1] == ':' && OperatingSystem.IsWindows() ? char.ToUpperInvariant(path[0]) + path[1..] : path;

    /// <summary>The folder a full path is in; null for the root.</summary>
    public static string? Directory(string path) => IsForeign(path) ? Unix.Directory(path) : Path.GetDirectoryName(path);

    public static string Combine(string directory, string name) => IsForeign(directory) ? Unix.Combine(directory, name) : Path.Combine(directory, name);

    /// <summary>How to get from one full path to another.</summary>
    public static string Relative(string from, string to) => IsForeign(from) ? Unix.Relative(from, to) : Path.GetRelativePath(from, to);

    public static bool Same(string left, string right) => string.Equals(
        Full(left), Full(right), OperatingSystem.IsWindows() && !IsForeign(left) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>Whether a full path is this folder or somewhere in it.</summary>
    public static bool IsWithin(string path, string folder)
    {
        if (Same(path, folder))
            return true;
        (path, folder) = (Full(path), Full(folder));
        char end = IsForeign(folder) ? '/' : Path.DirectorySeparatorChar;
        return path.StartsWith(folder.TrimEnd(end) + end, OperatingSystem.IsWindows() && !IsForeign(folder) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    /// <summary>The address of a file or folder, as language servers and editors name it.</summary>
    public static string ToUri(string path) => IsForeign(path) ? Unix.ToUri(path) : new Uri(Full(path)).AbsoluteUri;

    /// <summary>
    /// The path of such an address; null when it is none of a file. There are several for one file: some programs also write characters as numbers
    /// that need not be, such as the colon of a drive.
    /// </summary>
    public static string? FromUri(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var address) && address.IsFile
            ? Full(OperatingSystem.IsWindows() ? WithoutSlash(address.LocalPath) : address.LocalPath)
            : null;

    // What is left of an address whose drive is not written as one, as in "file:///c%3A/app".
    internal static string WithoutSlash(string path) =>
        path is ['/' or '\\', var drive, ':', ..] && char.IsAsciiLetter(drive) ? path[1..] : path;

    /// <summary>The same on a system whose paths begin with a slash, whatever this one is.</summary>
    internal static class Unix
    {
        public static string Full(string path, string? directory)
        {
            var parts = new List<string>();
            foreach (string part in (path.StartsWith('/') ? path : $"{directory}/{path}").Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part == ".." && parts.Count > 0)
                    parts.RemoveAt(parts.Count - 1);
                else if (part is not ("." or ".."))
                    parts.Add(part);
            }
            return "/" + string.Join('/', parts);
        }

        public static string? Directory(string path) => path.TrimEnd('/') switch
        {
            "" => null,
            var file when file.LastIndexOf('/') is > 0 and var end => file[..end],
            _ => "/",
        };

        public static string Combine(string directory, string name) => name.StartsWith('/') ? name : directory.TrimEnd('/') + "/" + name;

        public static string Relative(string from, string to)
        {
            string[] start = Full(from, null).Split('/', StringSplitOptions.RemoveEmptyEntries), end = Full(to, null).Split('/', StringSplitOptions.RemoveEmptyEntries);
            int shared = start.Zip(end).TakeWhile(static pair => pair.First == pair.Second).Count();
            return shared == start.Length && shared == end.Length ? "."
                : string.Join('/', Enumerable.Repeat("..", start.Length - shared).Concat(end.Skip(shared)));
        }

        // Uri escapes the rest itself. These would mean something else in an address, and a backslash is part of a name here.
        public static string ToUri(string path) => new Uri("file://" + Full(path, null)
            .Replace("%", "%25", StringComparison.Ordinal).Replace("#", "%23", StringComparison.Ordinal)
            .Replace("?", "%3F", StringComparison.Ordinal).Replace(@"\", "%5C", StringComparison.Ordinal)).AbsoluteUri;
    }
}
