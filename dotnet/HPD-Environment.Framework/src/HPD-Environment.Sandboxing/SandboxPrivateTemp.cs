namespace HPD.Environment.Sandboxing;

using System.Text;
using HPD.Environment.Contracts;
using HPD.Environment.Sandboxing.Platforms.Linux;
using HPD.Environment.Sandboxing.Platforms.MacOS;

/// <summary>
/// The temporary directory of one execution unit, created with the unit and deleted with it. On Linux every
/// sandboxed process of the unit sees it as /tmp and /var/tmp, so the unit's processes (services, their readiness checks,
/// the commands an agent runs) share temporary files and sockets with each other and with nothing else: the host's own
/// /tmp is never mounted in. On macOS, whose sandbox cannot remap a path, TMPDIR points at it and /tmp is the host's.
/// </summary>
internal static class SandboxPrivateTemp
{
    public static SchemaId Schema { get; } = new("hpd.environment.sandbox.private-temp.v1");

    /// <summary>How the directory of every unit begins, by which the macOS sandbox knows those of others.</summary>
    public const string Prefix = "hpd-unit-";

    /// <summary>Creates the unit's directory (owner-only) with its tmp and var-tmp halves.</summary>
    public static string Create()
    {
        // A short name: a Unix socket's path holds about 100 characters, and macOS's own temp path takes half of them.
        var root = Directory.CreateTempSubdirectory(Prefix).FullName;
        foreach (var path in new[] { Tmp(root), VarTmp(root) })
        {
            Directory.CreateDirectory(path);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        if (OperatingSystem.IsMacOS())
            MacBuildCaches.Prepare(Caches(root), System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile));
        return root;
    }

    public static string Tmp(string root) => Path.Combine(root, "tmp");

    public static string VarTmp(string root) => Path.Combine(root, "var-tmp");

    /// <summary>What build tools download and compile, on macOS (<see cref="MacBuildCaches"/>).</summary>
    public static string Caches(string root) => Path.Combine(root, "caches");

    /// <summary>Deletes them, and on Linux what the unit wrote in its home folder.</summary>
    public static void Delete(string root)
    {
        if (!OperatingSystem.IsWindows())
            LinuxHomeLayer.Delete(root);
        // A program of the unit could have put a link in its place.
        if (!OperatingSystem.IsWindows() && new DirectoryInfo(root).LinkTarget is null)
            OpenForDeletion(Caches(root));
        try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Go takes the right to write away from the folders of each module it has downloaded, and then nothing in them can be deleted.</summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void OpenForDeletion(string folder)
    {
        try
        {
            if (!Directory.Exists(folder) || new DirectoryInfo(folder).LinkTarget is not null)
                return;
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            foreach (string inner in Directory.EnumerateDirectories(folder))
                OpenForDeletion(inner);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public static ProviderExtensionData Extension(string root) =>
        new(new ProviderId("hpd.environment.sandboxing"), Schema, new ContentType("text/plain"), Encoding.UTF8.GetBytes(root));

    /// <summary>The unit's directory a plan carries, or null for a process outside any unit.</summary>
    public static string? Read(SandboxIsolationPlan plan) =>
        plan.ProviderExtensions
            .Where(extension => extension.SchemaId.Equals(Schema))
            .Select(extension => Encoding.UTF8.GetString(extension.Payload.Span))
            .FirstOrDefault(Directory.Exists);
}
