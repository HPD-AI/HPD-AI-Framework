namespace HPD.ML.DataSources;

using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using K4os.Compression.LZ4;
using Snappier;

internal static class Compression
{
    public static bool Reads(Codec codec) => codec is Codec.Uncompressed or Codec.Snappy or Codec.Gzip or Codec.Zstd or Codec.Lz4 or Codec.Lz4Raw;

    /// <summary>The most bytes that <see cref="Compress"/> can give for this many.</summary>
    public static int Bound(ParquetCompression compression, int length) => compression switch
    {
        ParquetCompression.Snappy => Snappy.GetMaxCompressedLength(length),
        ParquetCompression.Lz4 => LZ4Codec.MaximumOutputSize(length),
        // Zstandard's and gzip's bounds are a little over the input; this is over both.
        _ => checked(length + (length >> 7) + 1024)
    };

    /// <summary>The codec that a file names for this compression. LZ4 is the bare block, LZ4_RAW.</summary>
    public static Codec CodecOf(ParquetCompression compression) => compression switch
    {
        ParquetCompression.Snappy => Codec.Snappy,
        ParquetCompression.Gzip => Codec.Gzip,
        ParquetCompression.Zstd => Codec.Zstd,
        ParquetCompression.Lz4 => Codec.Lz4Raw,
        _ => Codec.Uncompressed
    };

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

/// <summary>
/// Compresses the pages that one thread writes, and keeps what that takes from page to page. Each page is compressed on
/// its own, so its bytes are the same whichever instance compresses it.
/// </summary>
internal sealed class PageCompressor(ParquetCompression compression) : IDisposable
{
#if !NET11_0_OR_GREATER
    private ZstdSharp.Compressor? _zstd;
#endif

    /// <summary>
    /// Compresses into <paramref name="to"/>, of at least <see cref="Compression.Bound"/> bytes, and says how many it
    /// took.
    /// </summary>
    public int Compress(ReadOnlySpan<byte> from, Span<byte> to)
    {
        switch (compression)
        {
            case ParquetCompression.Snappy:
                return Snappy.Compress(from, to);
            case ParquetCompression.Lz4:
                return from.IsEmpty ? 0 : LZ4Codec.Encode(from, to) is > 0 and var size ? size : throw new InvalidOperationException("LZ4 could not compress a page.");
            case ParquetCompression.Zstd:
#if NET11_0_OR_GREATER
                return ZstandardEncoder.TryCompress(from, to, out int written) ? written : throw new InvalidOperationException("Zstandard could not compress a page.");
#else
                return (_zstd ??= new()).Wrap(from, to);
#endif
            case ParquetCompression.Gzip:
            {
                var buffer = new MemoryStream();
                using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
                    gzip.Write(from);
                buffer.GetBuffer().AsSpan(0, (int)buffer.Length).CopyTo(to);
                return (int)buffer.Length;
            }
            default:
                throw new NotSupportedException($"There is no compression {compression}.");
        }
    }

    public void Dispose()
    {
#if !NET11_0_OR_GREATER
        _zstd?.Dispose();
#endif
    }
}
