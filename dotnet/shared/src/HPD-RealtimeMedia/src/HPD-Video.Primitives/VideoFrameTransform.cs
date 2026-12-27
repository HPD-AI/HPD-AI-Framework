#nullable enable

using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace HPD.Video.Primitives;

/// <summary>
/// Scales, converts and rotates decoded frames into frames the caller provides. Only samples are written: the destination's
/// timestamps, rotation and flags are the caller's. Source and destination must not share memory. In steady state nothing is
/// allocated.
/// </summary>
public static class VideoFrameTransform
{
    /// <summary>
    /// Scales a frame to the destination's size, converting between I420 and NV12 when their pixel formats differ. A
    /// destination of the source's size only converts, or copies.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every destination sample is the average, rounded half up, of the source area it covers: along each axis destination
    /// sample <c>d</c> covers <c>[d·S/D, (d+1)·S/D)</c> of the <c>S</c> source samples, and a sample partly inside counts by the
    /// part that is. Each plane is scaled by its own size, so with odd dimensions the chroma ratio differs a little from the
    /// luma ratio.
    /// </para>
    /// <para>
    /// The same rule enlarges. A destination sample then covers less than one source sample, so it is a copy of that sample,
    /// or a blend of two neighbours where it straddles their edge: a whole factor repeats samples, and other factors give
    /// hard edges rather than a smooth interpolation.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">A frame is not valid (<see cref="VideoFrame.TryValidate"/>).</exception>
    public static void Scale(in VideoFrameView source, in VideoFrame destination) =>
        Scale(source, destination, Vector128.IsHardwareAccelerated);

    /// <summary>Turns a frame clockwise into a destination of the same pixel format.</summary>
    /// <param name="source">The frame.</param>
    /// <param name="rotation">How far to turn it, clockwise; <see cref="VideoRotation.None"/> copies.</param>
    /// <param name="destination">
    /// Of the source's size, or with width and height exchanged for a quarter turn. Its <see cref="VideoFrame.Rotation"/> is
    /// not read or changed.
    /// </param>
    /// <remarks>
    /// Each chroma plane turns as a picture of its own size, NV12's U and V staying together. With an odd dimension, the
    /// chroma sample that covers one luma sample only can move to the other edge, where it covers two.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// A frame is not valid, or the destination's pixel format or size does not fit the source and rotation.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">The rotation is none of the four.</exception>
    public static void Rotate(in VideoFrameView source, VideoRotation rotation, in VideoFrame destination)
    {
        if (rotation is not (VideoRotation.None or VideoRotation.Clockwise90 or VideoRotation.Clockwise180 or VideoRotation.Clockwise270))
        {
            throw new ArgumentOutOfRangeException(nameof(rotation), rotation, "A rotation is 0, 90, 180 or 270 degrees.");
        }

        Validate(source, destination);
        VideoFrameFormat from = source.Format;
        VideoFrameFormat to = destination.Format;
        bool quarter = rotation is VideoRotation.Clockwise90 or VideoRotation.Clockwise270;
        if (to.PixelFormat != from.PixelFormat ||
            to.Width != (quarter ? from.Height : from.Width) ||
            to.Height != (quarter ? from.Width : from.Height))
        {
            throw new ArgumentException(
                $"A {from.PixelFormat} {from.Width}x{from.Height} frame turned {(int)rotation} degrees does not fit a {to.PixelFormat} {to.Width}x{to.Height} frame.",
                nameof(destination));
        }

        RotatePlane<byte>(source.Y, source.StrideY, from.Width, from.Height, destination.Y.Data.Span, destination.Y.Stride, rotation);
        if (from.PixelFormat == VideoPixelFormat.Nv12)
        {
            RotatePlane<ushort>(source.U, source.StrideU, from.ChromaWidth, from.ChromaHeight, destination.U.Data.Span, destination.U.Stride, rotation);
        }
        else
        {
            RotatePlane<byte>(source.U, source.StrideU, from.ChromaWidth, from.ChromaHeight, destination.U.Data.Span, destination.U.Stride, rotation);
            RotatePlane<byte>(source.V, source.StrideV, from.ChromaWidth, from.ChromaHeight, destination.V.Data.Span, destination.V.Stride, rotation);
        }
    }

    // The tests choose the path; both give the same bytes.
    internal static void Scale(in VideoFrameView source, in VideoFrame destination, bool vectorize)
    {
        Validate(source, destination);
        VideoFrameFormat from = source.Format;
        VideoFrameFormat to = destination.Format;
        bool sameSize = from.Width == to.Width && from.Height == to.Height;

        if (sameSize)
        {
            CopyRows(source.Y, source.StrideY, destination.Y.Data.Span, destination.Y.Stride, from.Width, from.Height);
        }
        else
        {
            var y = new Channel(destination.Y.Data.Span, destination.Y.Stride, 1);
            ScalePlane(source.Y, source.StrideY, from.Width, from.Height, to.Width, to.Height, y, default, vectorize);
        }

        bool fromNv12 = from.PixelFormat == VideoPixelFormat.Nv12;
        bool toNv12 = to.PixelFormat == VideoPixelFormat.Nv12;
        Span<byte> destinationU = destination.U.Data.Span;
        Span<byte> destinationV = destination.V.Data.Span;
        if (sameSize)
        {
            int width = from.ChromaWidth;
            int height = from.ChromaHeight;
            if (fromNv12 == toNv12)
            {
                CopyRows(source.U, source.StrideU, destinationU, destination.U.Stride, from.ChromaRowLength, height);
                if (!fromNv12)
                {
                    CopyRows(source.V, source.StrideV, destinationV, destination.V.Stride, width, height);
                }

                return;
            }

            for (int row = 0; row < height; row++)
            {
                if (toNv12)
                {
                    Interleave(
                        source.U.Slice(row * source.StrideU, width),
                        source.V.Slice(row * source.StrideV, width),
                        destinationU.Slice(row * destination.U.Stride, width * 2),
                        vectorize);
                }
                else
                {
                    Deinterleave(
                        source.U.Slice(row * source.StrideU, width * 2),
                        destinationU.Slice(row * destination.U.Stride, width),
                        destinationV.Slice(row * destination.V.Stride, width),
                        vectorize);
                }
            }

            return;
        }

        Channel u = new(destinationU, destination.U.Stride, toNv12 ? 2 : 1);
        Channel v = toNv12
            ? new Channel(destinationU[1..], destination.U.Stride, 2)
            : new Channel(destinationV, destination.V.Stride, 1);
        if (fromNv12)
        {
            ScalePlane(source.U, source.StrideU, from.ChromaWidth, from.ChromaHeight, to.ChromaWidth, to.ChromaHeight, u, v, vectorize);
        }
        else
        {
            ScalePlane(source.U, source.StrideU, from.ChromaWidth, from.ChromaHeight, to.ChromaWidth, to.ChromaHeight, u, default, vectorize);
            ScalePlane(source.V, source.StrideV, from.ChromaWidth, from.ChromaHeight, to.ChromaWidth, to.ChromaHeight, v, default, vectorize);
        }
    }

    private static void Validate(in VideoFrameView source, in VideoFrame destination)
    {
        if (!source.TryValidate(out string? reason))
        {
            throw new ArgumentException(reason, nameof(source));
        }

        if (!destination.TryValidate(out reason))
        {
            throw new ArgumentException(reason, nameof(destination));
        }
    }

    private static void CopyRows(ReadOnlySpan<byte> source, int sourceStride, Span<byte> destination, int destinationStride, int rowLength, int rows)
    {
        for (int row = 0; row < rows; row++)
        {
            source.Slice(row * sourceStride, rowLength).CopyTo(destination[(row * destinationStride)..]);
        }
    }

    // Scales one source plane of one channel (second is empty) or two interleaved ones. Positions are counted in units of
    // 1/D of a source sample, after S/D is reduced, so that source sample s covers [s·D, (s+1)·D), destination sample d
    // covers [d·S, (d+1)·S), and every weight is a whole number. A destination sample is the weighted sum over Sx·Sy.
    // Rows are summed first, into one line of column sums, and the columns of that line second.
    private static void ScalePlane(
        ReadOnlySpan<byte> source,
        int sourceStride,
        int sourceWidth,
        int sourceHeight,
        int width,
        int height,
        Channel first,
        Channel second,
        bool vectorize)
    {
        int channels = second.Data.IsEmpty ? 1 : 2;
        (int unitsX, int perX) = Reduce(sourceWidth, width);
        (int unitsY, int perY) = Reduce(sourceHeight, height);
        int rowLength = sourceWidth * channels;

        // A column sum is at most 255·16384, which 32 bits hold; a whole sample's sum can need 37.
        ulong total = (ulong)unitsX * (ulong)unitsY;
        ulong reciprocal = total > 1 ? (ulong.MaxValue / total) + 1 : 0;

        uint[] sums = ArrayPool<uint>.Shared.Rent(rowLength);
        Tap[] taps = ArrayPool<Tap>.Shared.Rent(width);
        for (int x = 0; x < width; x++)
        {
            taps[x] = Tap.Of(x, unitsX, perX);
        }

        for (int y = 0; y < height; y++)
        {
            Tap rows = Tap.Of(y, unitsY, perY);
            Span<uint> line = sums.AsSpan(0, rowLength);
            line.Clear();
            for (int row = rows.First; row <= rows.Last; row++)
            {
                AddRow(source.Slice(row * sourceStride, rowLength), line, (uint)rows.WeightOf(row, perY), vectorize);
            }

            SumColumns(line, 0, channels, taps.AsSpan(0, width), perX, total, reciprocal, first, y);
            if (channels == 2)
            {
                SumColumns(line, 1, channels, taps.AsSpan(0, width), perX, total, reciprocal, second, y);
            }
        }

        ArrayPool<Tap>.Shared.Return(taps);
        ArrayPool<uint>.Shared.Return(sums);
    }

    private static (int Source, int Destination) Reduce(int source, int destination)
    {
        int divisor = source;
        int remainder = destination;
        while (remainder != 0)
        {
            (divisor, remainder) = (remainder, divisor % remainder);
        }

        return (source / divisor, destination / divisor);
    }

    private static void AddRow(ReadOnlySpan<byte> row, Span<uint> sums, uint weight, bool vectorize)
    {
        int i = 0;
        if (vectorize)
        {
            ref byte from = ref MemoryMarshal.GetReference(row);
            ref uint to = ref MemoryMarshal.GetReference(sums[..row.Length]);
            Vector128<uint> factor = Vector128.Create(weight);
            for (; i <= row.Length - Vector128<byte>.Count; i += Vector128<byte>.Count)
            {
                (Vector128<ushort> low, Vector128<ushort> high) = Vector128.Widen(Vector128.LoadUnsafe(ref from, (nuint)i));
                (Vector128<uint> a, Vector128<uint> b) = Vector128.Widen(low);
                (Vector128<uint> c, Vector128<uint> d) = Vector128.Widen(high);
                (Vector128.LoadUnsafe(ref to, (nuint)i) + (a * factor)).StoreUnsafe(ref to, (nuint)i);
                (Vector128.LoadUnsafe(ref to, (nuint)(i + 4)) + (b * factor)).StoreUnsafe(ref to, (nuint)(i + 4));
                (Vector128.LoadUnsafe(ref to, (nuint)(i + 8)) + (c * factor)).StoreUnsafe(ref to, (nuint)(i + 8));
                (Vector128.LoadUnsafe(ref to, (nuint)(i + 12)) + (d * factor)).StoreUnsafe(ref to, (nuint)(i + 12));
            }
        }

        for (; i < row.Length; i++)
        {
            sums[i] += row[i] * weight;
        }
    }

    private static void SumColumns(
        ReadOnlySpan<uint> sums,
        int channel,
        int channels,
        ReadOnlySpan<Tap> taps,
        int perSource,
        ulong total,
        ulong reciprocal,
        Channel destination,
        int y)
    {
        Span<byte> output = destination.Data[(y * destination.Stride)..];
        ulong half = total / 2;
        for (int x = 0; x < taps.Length; x++)
        {
            Tap tap = taps[x];
            ulong sum = (ulong)sums[(tap.First * channels) + channel] * (uint)tap.FirstWeight;
            if (tap.Last != tap.First)
            {
                for (int column = tap.First + 1; column < tap.Last; column++)
                {
                    sum += (ulong)sums[(column * channels) + channel] * (uint)perSource;
                }

                sum += (ulong)sums[(tap.Last * channels) + channel] * (uint)tap.LastWeight;
            }

            // Division by the total as a multiplication by its reciprocal, exact for every sum a frame can give.
            ulong value = reciprocal == 0 ? sum : Math.BigMul(sum + half, reciprocal, out _);
            output[x * destination.Step] = (byte)value;
        }
    }

    private static void Interleave(ReadOnlySpan<byte> u, ReadOnlySpan<byte> v, Span<byte> uv, bool vectorize)
    {
        int i = 0;
        if (vectorize && BitConverter.IsLittleEndian)
        {
            ref byte fromU = ref MemoryMarshal.GetReference(u);
            ref byte fromV = ref MemoryMarshal.GetReference(v[..u.Length]);
            ref byte to = ref MemoryMarshal.GetReference(uv[..(u.Length * 2)]);
            for (; i <= u.Length - Vector128<byte>.Count; i += Vector128<byte>.Count)
            {
                (Vector128<ushort> uLow, Vector128<ushort> uHigh) = Vector128.Widen(Vector128.LoadUnsafe(ref fromU, (nuint)i));
                (Vector128<ushort> vLow, Vector128<ushort> vHigh) = Vector128.Widen(Vector128.LoadUnsafe(ref fromV, (nuint)i));
                (uLow | (vLow << 8)).AsByte().StoreUnsafe(ref to, (nuint)(2 * i));
                (uHigh | (vHigh << 8)).AsByte().StoreUnsafe(ref to, (nuint)((2 * i) + 16));
            }
        }

        for (; i < u.Length; i++)
        {
            uv[2 * i] = u[i];
            uv[(2 * i) + 1] = v[i];
        }
    }

    private static void Deinterleave(ReadOnlySpan<byte> uv, Span<byte> u, Span<byte> v, bool vectorize)
    {
        int i = 0;
        if (vectorize && BitConverter.IsLittleEndian)
        {
            ref byte from = ref MemoryMarshal.GetReference(uv[..(u.Length * 2)]);
            ref byte toU = ref MemoryMarshal.GetReference(u);
            ref byte toV = ref MemoryMarshal.GetReference(v[..u.Length]);
            Vector128<ushort> lowByte = Vector128.Create((ushort)0x00FF);
            for (; i <= u.Length - Vector128<byte>.Count; i += Vector128<byte>.Count)
            {
                Vector128<ushort> a = Vector128.LoadUnsafe(ref from, (nuint)(2 * i)).AsUInt16();
                Vector128<ushort> b = Vector128.LoadUnsafe(ref from, (nuint)((2 * i) + 16)).AsUInt16();
                Vector128.Narrow(a & lowByte, b & lowByte).StoreUnsafe(ref toU, (nuint)i);
                Vector128.Narrow(a >>> 8, b >>> 8).StoreUnsafe(ref toV, (nuint)i);
            }
        }

        for (; i < u.Length; i++)
        {
            u[i] = uv[2 * i];
            v[i] = uv[(2 * i) + 1];
        }
    }

    // One element is a sample, or NV12's U and V pair, which turns as one.
    private static void RotatePlane<T>(
        ReadOnlySpan<byte> source,
        int sourceStride,
        int width,
        int height,
        Span<byte> destination,
        int destinationStride,
        VideoRotation rotation)
        where T : unmanaged, IBinaryInteger<T>
    {
        int size = Unsafe.SizeOf<T>();
        if (rotation == VideoRotation.None)
        {
            CopyRows(source, sourceStride, destination, destinationStride, width * size, height);
            return;
        }

        // Where the source's first element goes, and how far one step right or down in the source moves in the destination.
        int origin;
        int stepX;
        int stepY;
        switch (rotation)
        {
            case VideoRotation.Clockwise90: // The first row becomes the last column.
                origin = (height - 1) * size;
                stepX = destinationStride;
                stepY = -size;
                break;
            case VideoRotation.Clockwise180:
                origin = ((height - 1) * destinationStride) + ((width - 1) * size);
                stepX = -size;
                stepY = -destinationStride;
                break;
            default: // 270: the first row becomes the first column, bottom up.
                origin = (width - 1) * destinationStride;
                stepX = -destinationStride;
                stepY = size;
                break;
        }

        // In tiles, so that a quarter turn does not miss the cache on every element of a column.
        const int Tile = 32;
        for (int top = 0; top < height; top += Tile)
        {
            for (int left = 0; left < width; left += Tile)
            {
                int bottom = Math.Min(top + Tile, height);
                int right = Math.Min(left + Tile, width);
                for (int y = top; y < bottom; y++)
                {
                    ReadOnlySpan<byte> row = source.Slice(y * sourceStride, width * size);
                    int at = origin + (y * stepY) + (left * stepX);
                    for (int x = left; x < right; x++, at += stepX)
                    {
                        MemoryMarshal.Write(destination[at..], MemoryMarshal.Read<T>(row[(x * size)..]));
                    }
                }
            }
        }
    }

    // One channel of a destination plane: its first sample, the row stride, and the distance from a sample to the next.
    private readonly ref struct Channel(Span<byte> data, int stride, int step)
    {
        public Span<byte> Data { get; } = data;

        public int Stride { get; } = stride;

        public int Step { get; } = step;
    }

    // The source samples one destination sample covers along an axis, and how much of the first and last it covers. Those
    // between are covered whole.
    private readonly record struct Tap(int First, int Last, int FirstWeight, int LastWeight)
    {
        public static Tap Of(int index, int sourceUnits, int destinationUnits)
        {
            long start = (long)index * sourceUnits;
            long end = start + sourceUnits;
            int first = (int)(start / destinationUnits);
            int last = (int)((end - 1) / destinationUnits);
            int firstWeight = (int)(Math.Min((first + 1L) * destinationUnits, end) - start);
            int lastWeight = (int)(end - ((long)last * destinationUnits));
            return new Tap(first, last, firstWeight, lastWeight);
        }

        public int WeightOf(int sample, int whole) => sample == First ? FirstWeight : sample == Last ? LastWeight : whole;
    }
}
