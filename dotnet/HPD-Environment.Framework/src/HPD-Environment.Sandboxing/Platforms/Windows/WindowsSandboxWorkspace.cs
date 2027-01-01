namespace HPD.Environment.Sandboxing.Platforms.Windows;

using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

/// <summary>Owns a fresh writable directory for a low-integrity Windows command.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsSandboxWorkspace : IDisposable
{
    private readonly DirectoryInfo _directory;

    private WindowsSandboxWorkspace(DirectoryInfo directory) => _directory = directory;

    public string Path => _directory.FullName;

    internal static string ResolveDirectory(string root, string? requestedPath)
    {
        string path = string.IsNullOrWhiteSpace(requestedPath) ? root : System.IO.Path.GetFullPath(requestedPath, root);
        if (!ContainsDirectory(root, path))
            throw new UnauthorizedAccessException("The working directory is outside the bound workspace.");
        for (var entry = new DirectoryInfo(path); entry is not null; entry = entry.Parent)
        {
            RejectReparsePoint(entry);
        }
        return path;
    }

    internal static bool ContainsDirectory(string root, string path)
    {
        string relative = System.IO.Path.GetRelativePath(root, path);
        return !System.IO.Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith("..\\", StringComparison.Ordinal);
    }

    private static void RejectReparsePoint(FileSystemInfo entry)
    {
        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Project inputs cannot include reparse points: {entry.FullName}");
    }

    /// <summary>One that only this user can open, until a container is made with it.</summary>
    public static WindowsSandboxWorkspace Create() => new(Directory.CreateTempSubdirectory("hpd-windows-workspace-"));

    public static WindowsSandboxWorkspace Create(SecurityIdentifier workspaceSid)
    {
        ArgumentNullException.ThrowIfNull(workspaceSid);
        var directory = Directory.CreateTempSubdirectory("hpd-windows-workspace-");
        try
        {
            var acl = directory.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(
                workspaceSid, FileSystemRights.Modify,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            directory.SetAccessControl(acl);

            var start = new ProcessStartInfo(
                System.IO.Path.Combine(System.Environment.SystemDirectory, "icacls.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add(directory.FullName);
            start.ArgumentList.Add("/setintegritylevel");
            start.ArgumentList.Add("(OI)(CI)L");
            using var label = Process.Start(start)
                ?? throw new InvalidOperationException("Could not start the Windows workspace integrity label tool.");
            label.WaitForExit();
            if (label.ExitCode != 0)
                throw new InvalidOperationException($"Could not set the Windows workspace integrity label (exit code {label.ExitCode}).");

            return new WindowsSandboxWorkspace(directory);
        }
        catch
        {
            directory.Delete(recursive: true);
            throw;
        }
    }

    /// <summary>Whether something was read-only.</summary>
    private bool MakeWritable()
    {
        bool found = false;
        var all = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var entry in _directory.EnumerateFileSystemInfos("*", all))
        {
            if (!entry.Attributes.HasFlag(FileAttributes.ReadOnly))
                continue;
            entry.Attributes &= ~FileAttributes.ReadOnly;
            found = true;
        }

        return found;
    }

    public void Dispose()
    {
        // Windows lets go of an ended process's program file and working directory a moment after the process itself.
        // A browser with a window is many processes, and on a busy machine that took more than two seconds.
        for (var waited = Stopwatch.StartNew(); Directory.Exists(Path);)
        {
            try
            {
                _directory.Delete(recursive: true);
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException && MakeWritable())
            {
                // Git's objects and Go's modules, files and folders, are read-only, and Windows deletes neither.
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException && waited.Elapsed < TimeSpan.FromSeconds(10))
            {
                Thread.Sleep(20);
            }
        }
    }
}
