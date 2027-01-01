namespace HPD.Environment.Sandboxing.Platforms.Windows;

using System.Runtime.Versioning;

/// <summary>
/// Lets our AppContainers see that a folder is there, and nothing in it, as long as one of them needs it: programs, Node.js first of all, ask of
/// each folder above the one they work in whether it is a link.
/// <para>
/// It names the capability that all of ours have, and not the one AppContainer: Windows keeps programs of low integrity, as browsers start them,
/// out of whatever names a single AppContainer, and these are the folders of the user. So the folder has one entry for all of an account, which
/// goes with the last. Another account has its own, as neither can see whether the other still needs it.
/// </para>
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsFolderSight : IDisposable
{
    private const string Uses = "*.see";

    private readonly string _folder;
    private readonly string _journal;
    private FileStream? _use;

    private WindowsFolderSight(string folder, string journal, FileStream use) => (_folder, _journal, _use) = (folder, journal, use);

    /// <summary>Null when the folder can be seen without this, as one that an administrator opened.</summary>
    /// <exception cref="System.ComponentModel.Win32Exception">This user may not change who can use the folder.</exception>
    public static WindowsFolderSight? Open(string folder)
    {
        folder = Path.GetFullPath(folder); // Also writes a short name, such as RUNNER~1, out, so that one folder has one journal.
        if (WindowsObjectAccess.Has(folder, WindowsAccess.SeeAttributes, WindowsSandboxCapability.EveryAppContainer) ||
            WindowsObjectAccess.Has(folder, WindowsAccess.SeeAttributesForGood, WindowsSandboxCapability.Sid))
            return null;
        string journal = WindowsWorkspaceGrant.JournalOf(folder);
        using var gate = WindowsWorkspaceGrant.OpenGate(journal);
        // The entry is there as long as a use is written down. One that an ended process left behind is used on, and goes with this use.
        bool ours = Directory.EnumerateFiles(journal, Uses).Any() &&
            WindowsObjectAccess.HasExactly(folder, WindowsSandboxCapability.Sid, WindowsAccess.SeeAttributes);
        // Held open while it is in use, so one that can be opened belongs to a process that has ended.
        string file = Path.Combine(journal, $"{Guid.NewGuid():N}.see");
        var use = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (!ours)
                WindowsObjectAccess.Add(folder, WindowsSandboxCapability.Sid, WindowsAccess.SeeAttributes);
        }
        catch
        {
            use.Dispose();
            File.Delete(file);
            throw;
        }

        return new WindowsFolderSight(folder, journal, use);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _use, null) is not { } use)
            return;
        using var gate = WindowsWorkspaceGrant.OpenGate(_journal);
        use.Dispose();
        bool inUse = false;
        foreach (string other in Directory.EnumerateFiles(_journal, Uses))
        {
            try { File.Delete(other); }
            catch (IOException) { inUse = true; }
        }

        if (!inUse && Directory.Exists(_folder))
            WindowsObjectAccess.Remove(_folder, WindowsSandboxCapability.Sid, WindowsAccess.SeeAttributes);
    }
}
