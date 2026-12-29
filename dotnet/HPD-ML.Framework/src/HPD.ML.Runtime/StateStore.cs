namespace HPD.ML.Runtime;

using System.Security.Cryptography;
using System.Text;

/// <summary>
/// Where sessions are kept, so that they outlive the program and the time that they stay in memory. A session is known
/// by its model, its operation and its key.
/// </summary>
public interface IStateStore
{
    /// <summary>The state that was written last, or null if there is none.</summary>
    ValueTask<byte[]?> ReadAsync(string model, string operation, string key, CancellationToken ct = default);

    ValueTask WriteAsync(string model, string operation, string key, ReadOnlyMemory<byte> state, CancellationToken ct = default);

    ValueTask RemoveAsync(string model, string operation, string key, CancellationToken ct = default);
}

/// <summary>Keeps each session in a file of a folder, replaced as a whole when it is written.</summary>
public sealed class FileStateStore : IStateStore
{
    private readonly string _folder;

    public FileStateStore(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        _folder = Directory.CreateDirectory(folder).FullName;
    }

    public async ValueTask<byte[]?> ReadAsync(string model, string operation, string key, CancellationToken ct = default)
    {
        string file = Name(model, operation, key);
        return File.Exists(file) ? await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false) : null;
    }

    public async ValueTask WriteAsync(
        string model, string operation, string key, ReadOnlyMemory<byte> state, CancellationToken ct = default)
    {
        string file = Name(model, operation, key);
        string temporary = $"{file}.{Path.GetRandomFileName()}.tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, state, ct).ConfigureAwait(false);
            File.Move(temporary, file, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public ValueTask RemoveAsync(string model, string operation, string key, CancellationToken ct = default)
    {
        File.Delete(Name(model, operation, key));
        return ValueTask.CompletedTask;
    }

    // A hash, so that no key can name a file outside the folder.
    private string Name(string model, string operation, string key)
        => Path.Combine(_folder, Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{model}\0{operation}\0{key}"))) + ".session");
}
