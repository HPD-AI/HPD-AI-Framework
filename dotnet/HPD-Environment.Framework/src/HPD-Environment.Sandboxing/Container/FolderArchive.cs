using System.Formats.Tar;

namespace HPD.Environment.Sandboxing.Container;

/// <summary>
/// A folder on its way into a container or back: a tar of its directories and files. Links and special files stay behind, because a link can
/// mean something else at the other end.
/// </summary>
internal static class FolderArchive
{
    private const UnixFileMode Permissions = (UnixFileMode)0b111_111_111;

    /// <summary>Writes a folder, and returns what could not be part of it.</summary>
    public static async Task<IReadOnlyList<string>> WriteAsync(string folder, Stream archive, CancellationToken cancellationToken = default)
    {
        var leftOut = new List<string>();
        bool empty = true;
        var tar = new TarWriter(archive, TarEntryFormat.Pax, leaveOpen: true);
        await using (tar.ConfigureAwait(false))
            await WriteAsync(new DirectoryInfo(folder), string.Empty).ConfigureAwait(false);
        // The writer ends an archive only when something is in it, and nothing at all is no archive.
        if (empty)
            await archive.WriteAsync(new byte[2 * 512], cancellationToken).ConfigureAwait(false);
        return leftOut;

        async Task WriteAsync(DirectoryInfo directory, string name)
        {
            FileSystemInfo[] entries;
            try { entries = directory.GetFileSystemInfos(); }
            catch (UnauthorizedAccessException error) when (name.Length > 0)
            {
                leftOut.Add($"{name} ({error.Message})");
                return;
            }

            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string path = name + entry.Name;
                if (entry.LinkTarget is not null)
                {
                    leftOut.Add($"{path} (a link)");
                }
                else if (entry is DirectoryInfo inner)
                {
                    await tar.WriteEntryAsync(entry.FullName, path + '/', cancellationToken).ConfigureAwait(false);
                    empty = false;
                    await WriteAsync(inner, path + '/').ConfigureAwait(false);
                }
                else
                {
                    try
                    {
                        if (OperatingSystem.IsWindows())
                            await WriteFileAsync(entry.FullName, path).ConfigureAwait(false);
                        else
                            await tar.WriteEntryAsync(entry.FullName, path, cancellationToken).ConfigureAwait(false);
                        empty = false;
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { leftOut.Add($"{path} ({error.Message})"); }
                }
            }
        }

        // The writer itself takes a file for a special one when Windows has not marked it for a backup, as many that are read-only. Windows does not
        // know which files are programs, so all of them can be started.
        async Task WriteFileAsync(string file, string name)
        {
            await using var content = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, name)
            {
                DataStream = content, ModificationTime = File.GetLastWriteTimeUtc(file), Mode = (UnixFileMode)0b111_101_101,
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Adds what an archive holds to a folder, over what is there, and returns what it has no place for. Nothing in it can reach outside the folder.</summary>
    public static async Task<IReadOnlyList<string>> ReadAsync(Stream archive, string folder, CancellationToken cancellationToken = default)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        Directory.CreateDirectory(root);
        var leftOut = new List<string>();
        await using var tar = new TarReader(archive, leaveOpen: true);
        while (await tar.GetNextEntryAsync(cancellationToken: cancellationToken).ConfigureAwait(false) is { } entry)
        {
            string path = Place(root, entry.Name);
            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(path);
                    SetMode(path, entry.Mode | UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    break;
                case TarEntryType.RegularFile:
                    await ReplaceAsync(path, entry, file => entry.DataStream?.CopyToAsync(file, cancellationToken) ?? Task.CompletedTask).ConfigureAwait(false);
                    break;
                case TarEntryType.HardLink:
                    // The same file under a second name: here it becomes a file of its own.
                    await using (var first = File.OpenRead(Place(root, entry.LinkName)))
                        await ReplaceAsync(path, entry, file => first.CopyToAsync(file, cancellationToken)).ConfigureAwait(false);
                    break;
                default:
                    leftOut.Add($"{entry.Name} (not a file)");
                    break;
            }
        }

        return leftOut;
    }

    // Works also over a file that is read-only itself, and never leaves half of one.
    private static async Task ReplaceAsync(string path, TarEntry entry, Func<Stream, Task> write)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string partial = $"{path}.{Guid.NewGuid():N}";
        try
        {
            await using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write))
                await write(file).ConfigureAwait(false);
            File.SetLastWriteTimeUtc(partial, entry.ModificationTime.UtcDateTime);
            SetMode(partial, entry.Mode);
            // Windows replaces no file that is read-only.
            bool readOnly = OperatingSystem.IsWindows() && File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly);
            if (readOnly)
                File.SetAttributes(path, FileAttributes.Normal);
            try { File.Move(partial, path, overwrite: true); }
            finally
            {
                if (readOnly)
                    File.SetAttributes(path, FileAttributes.ReadOnly);
            }
        }
        catch
        {
            File.Delete(partial);
            throw;
        }
    }

    /// <summary>Where an entry goes. A link on the way there could lead out of the folder.</summary>
    private static string Place(string root, string name)
    {
        string path = root;
        foreach (string part in name.TrimEnd('/').Split('/'))
        {
            if (part is "" or "." or ".." || part.AsSpan().ContainsAny(Path.GetInvalidFileNameChars()))
                throw new InvalidDataException($"The archive holds '{name}', which is no name in this folder.");
            path = Path.Combine(path, part);
            if (new FileInfo(path).LinkTarget is not null)
                throw new IOException($"'{path}' is a link, so nothing is written through it.");
        }
        return path;
    }

    private static void SetMode(string path, UnixFileMode mode)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, mode & Permissions);
    }
}
