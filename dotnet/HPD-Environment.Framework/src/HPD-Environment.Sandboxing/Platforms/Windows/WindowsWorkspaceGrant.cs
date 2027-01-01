namespace HPD.Environment.Sandboxing.Platforms.Windows;

using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text;

/// <summary>What an AppContainer may do with a folder.</summary>
internal enum WindowsGrantKind
{
    /// <summary>See that the folder is there, and nothing in it. Programs ask this of each folder above the one they work in.</summary>
    See,

    /// <summary>Read and run what is in it.</summary>
    Read,

    /// <summary>Also change it.</summary>
    Write,
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsWorkspaceGrant : IDisposable
{
    private readonly DirectoryInfo _root;
    private readonly SecurityIdentifier _sid;
    private readonly WindowsGrantKind _kind;
    private readonly FileStream _journal;
    private readonly string _journalPath;
    private int _disposed;

    private const string SeeJournal = ".see";

    public WindowsWorkspaceGrant(string path, SecurityIdentifier sid, WindowsGrantKind kind)
    {
        _sid = sid;
        _kind = kind;
        _root = new DirectoryInfo(WindowsSandboxWorkspace.ResolveDirectory(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), null));
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_root.FullName.ToUpperInvariant())));
        string directory = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
            "HPD", "WindowsWorkspaceGrants", key);
        Directory.CreateDirectory(directory);
        // Serialize ACL updates from HPD bindings of this root. Each active grant holds
        // its journal open, so recovery only acts on entries from departed processes.
        using var gate = OpenGate(directory);
        foreach (string file in Directory.EnumerateFiles(directory, "S-1-15-2-*"))
        {
            FileStream stale;
            try { stale = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { continue; }
            using (stale)
            {
                var staleSid = new SecurityIdentifier(Path.GetFileNameWithoutExtension(file));
                Remove(staleSid, file.EndsWith(SeeJournal, StringComparison.Ordinal) ? WindowsGrantKind.See : WindowsGrantKind.Write);
            }
            File.Delete(file);
        }

        _journalPath = Path.Combine(directory, sid.Value + (kind == WindowsGrantKind.See ? SeeJournal : ".grant"));
        _journal = File.Open(_journalPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (kind == WindowsGrantKind.See)
            {
                WindowsObjectAccess.Add(_root.FullName, sid, WindowsAccess.SeeAttributes);
                return;
            }

            var acl = _root.GetAccessControl(AccessControlSections.Access);
            acl.AddAccessRule(new FileSystemAccessRule(sid,
                kind == WindowsGrantKind.Write ? FileSystemRights.Modify : FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            _root.SetAccessControl(acl);
        }
        catch
        {
            _journal.Dispose();
            // A folder's entries may have changed in part, which the next grant takes back.
            if (kind == WindowsGrantKind.See)
                File.Delete(_journalPath);
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            using var gate = OpenGate(Path.GetDirectoryName(_journalPath)!);
            if (_root.Exists)
            {
                WindowsSandboxWorkspace.ResolveDirectory(_root.FullName, null);
                Remove(_sid, _kind);
            }
            _journal.Dispose();
            File.Delete(_journalPath);
        }
        finally
        {
            _journal.Dispose();
        }
    }

    private void Remove(SecurityIdentifier sid, WindowsGrantKind kind)
    {
        if (kind == WindowsGrantKind.See)
        {
            WindowsObjectAccess.Remove(_root.FullName, sid);
            return;
        }

        var acl = _root.GetAccessControl(AccessControlSections.Access);
        acl.PurgeAccessRules(sid);
        _root.SetAccessControl(acl);
    }

    private static FileStream OpenGate(string directory)
    {
        string path = Path.Combine(directory, "acl.lock");
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when ((error.HResult & 0xffff) == 32 &&
                elapsed.Elapsed < TimeSpan.FromSeconds(5))
            {
                Thread.Sleep(25);
            }
        }
    }
}
