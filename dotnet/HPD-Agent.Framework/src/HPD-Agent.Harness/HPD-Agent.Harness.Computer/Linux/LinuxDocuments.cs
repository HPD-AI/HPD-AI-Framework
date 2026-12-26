using System.Globalization;
using System.Text;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Linux;

/// <summary>Where the apps beside this process can save: in a sandbox its writable mounts, else everything but the system's own directories.</summary>
internal static class LinuxDocuments
{
    private static readonly string[] Kernel = ["/proc", "/sys", "/dev", "/run"];
    private static readonly string[] System = [.. Kernel, "/usr", "/lib", "/lib32", "/lib64", "/bin", "/sbin", "/boot", "/etc", "/var", "/snap", "/nix"];
    private static readonly string[] NotFiles = ["proc", "sysfs", "devtmpfs", "devpts", "mqueue", "cgroup", "cgroup2", "debugfs", "tracefs", "securityfs", "bpf", "fusectl", "configfs", "autofs", "hugetlbfs", "pstore", "binfmt_misc"];

    public static DocumentFiles Create() => new(() => Roots(Read("/proc/self/mountinfo"), global::System.Environment.GetFolderPath(global::System.Environment.SpecialFolder.UserProfile)), Arguments);

    /// <summary>The home directory when it is writable, then the other writable mounts, the temporary directory last; not what is mounted read-only below them.</summary>
    internal static DocumentPlaces Roots(string mountinfo, string home)
    {
        var mounts = new Dictionary<string, bool>(StringComparer.Ordinal); // a later mount covers an earlier one at the same place
        foreach (var line in mountinfo.Split('\n'))
        {
            var fields = line.Split(' ');
            var dash = Array.IndexOf(fields, "-");
            if (dash < 6 || dash + 1 >= fields.Length) continue;
            mounts[Unescape(fields[4])] = fields[5].Split(',').Contains("rw") && !NotFiles.Contains(fields[dash + 1]);
        }
        var roots = mounts.Where(m => m.Value && m.Key != "/" && !Kernel.Any(k => Below(m.Key, k))).Select(m => m.Key).ToList();
        if (mounts.GetValueOrDefault("/"))
        {
            try { roots.AddRange(Directory.EnumerateDirectories("/").Where(d => !System.Any(s => Below(d, s)))); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        // The mount a path is on: the longest one it lies below.
        if (home.Length > 1 && mounts.Where(m => Below(home, m.Key)).OrderByDescending(m => m.Key.Length).Select(m => m.Value).FirstOrDefault()) roots.Add(home);
        return new([.. roots.Distinct().OrderBy(r => r == home ? 0 : Below(r, "/tmp") ? 2 : 1)], mounts.Where(m => !m.Value).Select(m => m.Key).ToHashSet());
    }

    /// <summary>The files a process was started with, from its command line.</summary>
    internal static IReadOnlyList<string> Arguments(int processId)
    {
        var process = $"/proc/{processId.ToString(CultureInfo.InvariantCulture)}";
        string? directory;
        try { directory = new FileInfo($"{process}/cwd").LinkTarget; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { directory = null; }
        return [.. Read($"{process}/cmdline").Split('\0', StringSplitOptions.RemoveEmptyEntries).Skip(1).Where(a => !a.StartsWith('-'))
            .Select(a => a.StartsWith("file://", StringComparison.Ordinal) && Uri.TryCreate(a, UriKind.Absolute, out var uri) ? uri.LocalPath : a)
            .Select(a => Path.Combine(directory ?? "/", a)).Where(File.Exists)];
    }

    private static bool Below(string path, string directory) => directory == "/" || path == directory || (path.StartsWith(directory, StringComparison.Ordinal) && path[directory.Length] == '/');

    private static string Read(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    /// <summary>mountinfo writes a space, tab, newline and backslash as <c>\040</c> and the like.</summary>
    private static string Unescape(string s)
    {
        if (!s.Contains('\\')) return s;
        var b = new StringBuilder();
        for (var i = 0; i < s.Length; i++)
            if (s[i] == '\\' && i + 3 < s.Length && s.AsSpan(i + 1, 3).IndexOfAnyExceptInRange('0', '7') < 0) { b.Append((char)Convert.ToInt32(s.Substring(i + 1, 3), 8)); i += 3; }
            else b.Append(s[i]);
        return b.ToString();
    }
}
