namespace HPD.ML.DataSources;

using System.IO.Hashing;
using Microsoft.Win32.SafeHandles;

/// <summary>A run of bytes of a source.</summary>
public readonly record struct ByteRange(long Start, int Length);

/// <summary>
/// Bytes that can be read at any place, such as a local file or an object in remote storage. Several threads may read at
/// once. The bytes do not change while the source is in use.
/// </summary>
public interface IRandomAccessSource
{
    /// <summary>What to call it in messages.</summary>
    string Name { get; }

    long Length { get; }

    /// <summary>
    /// Text that differs whenever the bytes differ, such as an object's ETag, generation or stored hash; null if you
    /// have none. A saved read position holds only for the same version, and over a null one it is not taken up.
    /// </summary>
    string? Version { get; }

    /// <summary>Fills <paramref name="into"/>[i], which is as long as <paramref name="ranges"/>[i], with that range's bytes.</summary>
    ValueTask ReadAsync(IReadOnlyList<ByteRange> ranges, IReadOnlyList<Memory<byte>> into, CancellationToken ct);
}

/// <summary>
/// A local file. Reading it completes at once. Its version is the time it was written, so a file whose length or write
/// time has changed since it was opened is refused. A change that leaves both (a tool that sets the time back, or two
/// writes within the file system's clock tick) is not seen here.
/// </summary>
public sealed class FileRandomAccessSource : IRandomAccessSource
{
    private readonly DateTime _written;

    public FileRandomAccessSource(string path)
    {
        var file = new FileInfo(path);
        (Name, Length, _written) = (file.FullName, file.Length, file.LastWriteTimeUtc);
    }

    public string Name { get; }
    public long Length { get; }
    public string Version => _written.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private void Unchanged(SafeFileHandle handle)
    {
        if (RandomAccess.GetLength(handle) != Length || File.GetLastWriteTimeUtc(handle) != _written)
            throw new IOException($"'{Name}' changed since it was opened. Open it again.");
    }

    public ValueTask ReadAsync(IReadOnlyList<ByteRange> ranges, IReadOnlyList<Memory<byte>> into, CancellationToken ct)
    {
        using SafeFileHandle handle = File.OpenHandle(Name);
        Unchanged(handle);
        for (int i = 0; i < ranges.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var rest = into[i].Span;
            long at = ranges[i].Start;
            while (!rest.IsEmpty)
            {
                int read = RandomAccess.Read(handle, rest, at);
                if (read == 0)
                    throw new EndOfStreamException($"'{Name}' ends before byte {at + rest.Length}.");
                rest = rest[read..];
                at += read;
            }
        }
        Unchanged(handle);                              // written while it was read
        return ValueTask.CompletedTask;
    }
}

/// <summary>Bytes in memory. Its version is a hash of them, taken when first asked for.</summary>
public sealed class MemoryRandomAccessSource(ReadOnlyMemory<byte> bytes, string name = "memory") : IRandomAccessSource
{
    public string Name => name;
    public long Length => bytes.Length;
    public string Version => _version ??= Convert.ToHexString(XxHash128.Hash(bytes.Span));

    private string? _version;

    public ValueTask ReadAsync(IReadOnlyList<ByteRange> ranges, IReadOnlyList<Memory<byte>> into, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        for (int i = 0; i < ranges.Count; i++)
            bytes.Span.Slice(checked((int)ranges[i].Start), ranges[i].Length).CopyTo(into[i].Span);
        return ValueTask.CompletedTask;
    }
}
