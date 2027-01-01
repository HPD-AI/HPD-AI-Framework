namespace HPD.ML.DataSources;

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

    /// <summary>Fills <paramref name="into"/>[i], which is as long as <paramref name="ranges"/>[i], with that range's bytes.</summary>
    ValueTask ReadAsync(IReadOnlyList<ByteRange> ranges, IReadOnlyList<Memory<byte>> into, CancellationToken ct);
}

/// <summary>A local file. Reading it completes at once. A file that has changed since it was opened is refused.</summary>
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

    public ValueTask ReadAsync(IReadOnlyList<ByteRange> ranges, IReadOnlyList<Memory<byte>> into, CancellationToken ct)
    {
        using SafeFileHandle handle = File.OpenHandle(Name);
        if (RandomAccess.GetLength(handle) != Length || File.GetLastWriteTimeUtc(handle) != _written)
            throw new IOException($"'{Name}' changed since it was opened. Open it again.");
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
        return ValueTask.CompletedTask;
    }
}

/// <summary>Bytes in memory.</summary>
public sealed class MemoryRandomAccessSource(ReadOnlyMemory<byte> bytes, string name = "memory") : IRandomAccessSource
{
    public string Name => name;
    public long Length => bytes.Length;

    public ValueTask ReadAsync(IReadOnlyList<ByteRange> ranges, IReadOnlyList<Memory<byte>> into, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        for (int i = 0; i < ranges.Count; i++)
            bytes.Span.Slice(checked((int)ranges[i].Start), ranges[i].Length).CopyTo(into[i].Span);
        return ValueTask.CompletedTask;
    }
}
