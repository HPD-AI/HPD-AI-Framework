namespace HPD.ML.DataSources;

using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using K4os.Compression.LZ4;
using Snappier;

internal static class Compression
{
    public static bool Reads(Codec codec) => codec is Codec.Uncompressed or Codec.Snappy or Codec.Gzip or Codec.Zstd or Codec.Lz4 or Codec.Lz4Raw;

    /// <summary>Fills <paramref name="to"/>, which has the size that the page says, with exactly that many bytes.</summary>
    public static void Decompress(Codec codec, ReadOnlyMemory<byte> from, Span<byte> to)
    {
        bool right;
        try
        {
            right = codec switch
            {
                Codec.Snappy => Snappy.GetUncompressedLength(from.Span) == to.Length && Snappy.Decompress(from.Span, to) == to.Length,
                Codec.Lz4Raw => to.IsEmpty ? from.Length <= 1 : LZ4Codec.Decode(from.Span, to) == to.Length,
                Codec.Lz4 => Hadoop(from.Span, to) || LZ4Codec.Decode(from.Span, to) == to.Length,
                Codec.Gzip => Gzip(from, to),
                Codec.Zstd => Zstd(from.Span, to),
                _ => throw new NotSupportedException($"Parquet pages compressed with {codec} are not read.")
            };
        }
        catch (Exception error) when (error is not (NotSupportedException or InvalidDataException or OutOfMemoryException))
        {
            throw new InvalidDataException($"A {codec} page is damaged: {error.Message}", error);
        }
        if (!right)
            throw new InvalidDataException($"A {codec} page does not decompress to the {to.Length} bytes that its header says.");
    }

    // The codec that is called LZ4 and deprecated: Hadoop's blocks, each after its two lengths, and from some writers a
    // bare block, as LZ4_RAW.
    private static bool Hadoop(ReadOnlySpan<byte> from, Span<byte> to)
    {
        while (from.Length >= 8)
        {
            int size = BinaryPrimitives.ReadInt32BigEndian(from), packed = BinaryPrimitives.ReadInt32BigEndian(from[4..]);
            from = from[8..];
            if ((uint)size > (uint)to.Length || (uint)packed > (uint)from.Length || LZ4Codec.Decode(from[..packed], to[..size]) != size)
                return false;
            from = from[packed..];
            to = to[size..];
        }
        return from.IsEmpty && to.IsEmpty;
    }

    private static bool Gzip(ReadOnlyMemory<byte> from, Span<byte> to)
    {
        if (!MemoryMarshal.TryGetArray(from, out var array))
            array = from.ToArray();
        using var stream = new GZipStream(new MemoryStream(array.Array!, array.Offset, array.Count, writable: false), CompressionMode.Decompress);
        return stream.ReadAtLeast(to, to.Length, throwOnEndOfStream: false) == to.Length && stream.ReadByte() < 0;
    }

#if NET11_0_OR_GREATER
    private static bool Zstd(ReadOnlySpan<byte> from, Span<byte> to)
        => ZstandardDecoder.TryDecompress(from, to, out int written) && written == to.Length;
#else
    private static bool Zstd(ReadOnlySpan<byte> from, Span<byte> to)
    {
        using var decompressor = new ZstdSharp.Decompressor();
        return decompressor.TryUnwrap(from, to, out int written) && written == to.Length;
    }
#endif
}
