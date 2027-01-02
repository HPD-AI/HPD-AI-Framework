namespace HPD.Environment.Sandboxing.Platforms.Windows;

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

/// <summary>What is asked of a folder or a device, by the numbers that Windows has for it.</summary>
internal static class WindowsAccess
{
    /// <summary>What a program needs to open the null device as its input or output.</summary>
    public const int ReadAndWrite = 0x0012019f;

    /// <summary>Read the attributes of a folder: that it exists and is no link. Not the names in it.</summary>
    public const int SeeAttributes = 0x00100080;

    /// <summary>
    /// The same from an administrator, for good. It also lets the access entries be read, by which the two are told apart: one that a sandbox adds
    /// and takes back leaves this one alone.
    /// </summary>
    public const int SeeAttributesForGood = SeeAttributes | 0x00020000;

    public const string NullDevice = @"\\.\NUL";

    /// <summary>It knows which drive a folder is on. Windows asks it when a program wants the full name of a folder it has open.</summary>
    public const string MountPoints = @"\\.\MountPointManager";
}

/// <summary>
/// The access entries of one folder or device, and of nothing below it. The ordinary way to change a folder's entries walks through everything
/// in it, which for a drive or a user's folder takes minutes, even when nothing is inherited.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsObjectAccess
{
    private const uint ReadControl = 0x00020000;
    private const uint WriteDacl = 0x00040000;
    private const uint ShareAll = 7;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint DaclSecurityInformation = 4;

    /// <summary>Whether one of these identities is named with all of this access.</summary>
    public static bool Has(string path, int access, params ReadOnlySpan<SecurityIdentifier> identities)
    {
        using var handle = Open(path, ReadControl);
        if (Read(handle).DiscretionaryAcl is not { } entries)
            return true;
        foreach (var entry in entries)
        {
            if (entry is CommonAce { AceQualifier: AceQualifier.AccessAllowed } allowed &&
                (allowed.AceFlags & AceFlags.InheritOnly) == 0 && (allowed.AccessMask & access) == access &&
                identities.Contains(allowed.SecurityIdentifier))
                return true;
        }

        return false;
    }

    /// <summary>Whether the identity is named with exactly this access, here and not further up.</summary>
    public static bool HasExactly(string path, SecurityIdentifier identity, int access)
    {
        using var handle = Open(path, ReadControl);
        return Read(handle).DiscretionaryAcl is { } entries && entries.Cast<GenericAce>().Any(entry => Is(entry, identity, access));
    }

    public static void Add(string path, SecurityIdentifier identity, int access)
    {
        using var turn = WaitForTurn();
        using var handle = Open(path, ReadControl | WriteDacl);
        var security = Read(handle);
        if (security.DiscretionaryAcl is not { } entries)
            return;
        Purge(entries, identity, access);
        int index = 0;
        while (index < entries.Count && (entries[index].AceFlags & AceFlags.Inherited) == 0)
            index++;
        entries.InsertAce(index, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, access, identity, isCallback: false, opaque: null));
        Write(handle, security);
    }

    /// <summary>Takes back what <see cref="Add"/> gave, and nothing else that the identity has.</summary>
    public static void Remove(string path, SecurityIdentifier identity, int access)
    {
        using var turn = WaitForTurn();
        using var handle = Open(path, ReadControl | WriteDacl);
        var security = Read(handle);
        if (security.DiscretionaryAcl is { } entries && Purge(entries, identity, access))
            Write(handle, security);
    }

    /// <summary>
    /// Windows takes all entries at once, so of two accounts that change a folder at the same time one would undo the other's. A file that every
    /// account can read, and only one can have open, lets them take turns. Who cannot have it goes on: a program that keeps it stops nobody.
    /// </summary>
    private static FileStream? WaitForTurn()
    {
        string file = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.CommonApplicationData), "hpd-folder-access.lock");
        for (long start = System.Diagnostics.Stopwatch.GetTimestamp(); ; Thread.Sleep(5))
        {
            try { return new FileStream(file, FileMode.OpenOrCreate, FileAccess.Read, FileShare.None); }
            catch (IOException) when (System.Diagnostics.Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(5)) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    private static bool Is(GenericAce entry, SecurityIdentifier identity, int access) =>
        entry is CommonAce { AceQualifier: AceQualifier.AccessAllowed } allowed && allowed.AceFlags == AceFlags.None && allowed.AccessMask == access &&
        allowed.SecurityIdentifier.Equals(identity);

    private static bool Purge(RawAcl entries, SecurityIdentifier identity, int access)
    {
        bool found = false;
        for (int i = entries.Count - 1; i >= 0; i--)
        {
            if (!Is(entries[i], identity, access))
                continue;
            entries.RemoveAce(i);
            found = true;
        }

        return found;
    }

    private static SafeFileHandle Open(string path, uint access)
    {
        var handle = CreateFileW(path, access, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (!handle.IsInvalid)
            return handle;
        int error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw new Win32Exception(error, $"Could not open '{path}' for its access entries (Win32 error {error}).");
    }

    private static RawSecurityDescriptor Read(SafeFileHandle handle)
    {
        GetKernelObjectSecurity(handle, DaclSecurityInformation, null, 0, out uint size);
        var bytes = new byte[size];
        if (size == 0 || !GetKernelObjectSecurity(handle, DaclSecurityInformation, bytes, size, out _))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not read access entries.");
        return new RawSecurityDescriptor(bytes, 0);
    }

    private static void Write(SafeFileHandle handle, RawSecurityDescriptor security)
    {
        // Without the request Windows forgets that the folder takes entries from the one above it.
        if ((security.ControlFlags & ControlFlags.DiscretionaryAclAutoInherited) != 0)
            security.SetFlags(security.ControlFlags | ControlFlags.DiscretionaryAclAutoInheritRequired);
        var bytes = new byte[security.BinaryLength];
        security.GetBinaryForm(bytes, 0);
        if (!SetKernelObjectSecurity(handle, DaclSecurityInformation, bytes))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not change access entries.");
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetKernelObjectSecurity(SafeFileHandle handle, uint information, [Out] byte[]? descriptor, uint size, out uint needed);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetKernelObjectSecurity(SafeFileHandle handle, uint information, byte[] descriptor);
}
