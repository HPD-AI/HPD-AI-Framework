namespace HPD.ML.NeuralNetworks.Pjrt;

using System.Security.Cryptography;
using System.Text;

/// <summary>
/// Compiled steps, kept on disk for the next start. A step is filed under a SHA-256 of everything that could change it.
/// A saved file is code that will be run, so a folder that others can write to is not used. Whatever goes wrong with
/// the folder, the step is compiled instead.
/// </summary>
/// <param name="folder">Where they are kept, or null for nowhere.</param>
internal sealed class ProgramCache(string? folder)
{
    /// <summary>A folder, or "0" to keep nothing.</summary>
    public const string Where = "HPD_ML_PJRT_CACHE";

    private static ReadOnlySpan<byte> Start => "HPDPJRT1"u8;

    public static ProgramCache FromEnvironment()
    {
        var named = Environment.GetEnvironmentVariable(Where);
        if (named == "0")
            return new(null);
        if (!string.IsNullOrEmpty(named))
            return new(named);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new(string.IsNullOrEmpty(home) ? null : Path.Combine(home, "HPD-ML", "pjrt"));
    }

    /// <param name="identity">The package, the plugin and the device.</param>
    public static string Key(string identity, ReadOnlySpan<byte> options, string module)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in new[] { Encoding.UTF8.GetBytes(identity), options.ToArray(), Encoding.UTF8.GetBytes(module) })
        {
            // With its length, so that no two sets of parts run into the same bytes.
            hash.AppendData(BitConverter.GetBytes(part.Length));
            hash.AppendData(part);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>The saved program, loaded; or one that is compiled, and then saved.</summary>
    /// <param name="load">Fails with a <see cref="PjrtException"/> if the bytes are not a program it can run.</param>
    public T Get<T>(string key, Func<byte[], T> load, Func<T> compile, Func<T, byte[]> save)
    {
        if (Usable() is not { } directory)
            return compile();
        string file = Path.Combine(directory, key + ".bin");
        if (Read(file) is { } saved)
        {
            try
            {
                return load(saved);
            }
            catch (PjrtException)
            {
                Delete(file);
            }
        }
        T made = compile();
        try
        {
            Write(file, save(made));
        }
        // A plugin that cannot serialize, or a folder that is full or read only: the step is there all the same.
        catch (Exception error) when (error is PjrtException or IOException or UnauthorizedAccessException)
        {
        }
        return made;
    }

    private string? Usable()
    {
        if (folder is null)
            return null;
        try
        {
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(folder);
            else
            {
                const UnixFileMode Own = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                Directory.CreateDirectory(folder, Own);
                if ((File.GetUnixFileMode(folder) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                    return null;
            }
            return folder;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The program in a file, if the file is whole. A damaged one is deleted.</summary>
    private static byte[]? Read(string file)
    {
        try
        {
            if (!File.Exists(file))
                return null;
            var all = File.ReadAllBytes(file);
            int head = Start.Length + SHA256.HashSizeInBytes;
            if (all.Length > head && all.AsSpan().StartsWith(Start)
                && SHA256.HashData(all.AsSpan(head)).AsSpan().SequenceEqual(all.AsSpan(Start.Length, SHA256.HashSizeInBytes)))
                return all[head..];
            Delete(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    /// <summary>Beside it first, and then into its place, so that no reader sees half a file.</summary>
    private static void Write(string file, byte[] program)
    {
        string partial = $"{file}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write))
            {
                stream.Write(Start);
                stream.Write(SHA256.HashData(program));
                stream.Write(program);
            }
            File.Move(partial, file, overwrite: true);
        }
        finally
        {
            Delete(partial);
        }
    }

    private static void Delete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }
}
