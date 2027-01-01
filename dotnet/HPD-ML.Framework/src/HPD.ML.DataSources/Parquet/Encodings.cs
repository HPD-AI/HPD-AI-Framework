namespace HPD.ML.DataSources;

using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;

internal static class Bits
{
    public static InvalidDataException Short() => new("A Parquet page is damaged: its values end before their number is reached.");

    /// <summary>The <paramref name="width"/> bits at a bit position, the lowest first.</summary>
    public static ulong Read(ReadOnlySpan<byte> bytes, long at, int width)
    {
        int start = (int)(at >> 3), shift = (int)(at & 7);
        if (start + 9 <= bytes.Length)
        {
            ulong low = BinaryPrimitives.ReadUInt64LittleEndian(bytes[start..]) >> shift;
            if (shift + width > 64)
                low |= (ulong)bytes[start + 8] << (64 - shift);
            return width == 64 ? low : low & ((1UL << width) - 1);
        }
        Span<byte> last = stackalloc byte[16];
        last.Clear();
        bytes[start..].CopyTo(last);
        var word = (ulong)(BinaryPrimitives.ReadUInt128LittleEndian(last) >> shift);
        return width == 64 ? word : word & ((1UL << width) - 1);
    }

    public static uint Varint32(ReadOnlySpan<byte> bytes, ref int at)
    {
        ulong value = Varint(bytes, ref at);
        return value <= uint.MaxValue ? (uint)value : throw Short();
    }

    public static ulong Varint(ReadOnlySpan<byte> bytes, ref int at)
    {
        ulong value = 0;
        for (int shift = 0; shift < 64; shift += 7)
        {
            if (at >= bytes.Length)
                throw Short();
            byte next = bytes[at++];
            value |= (ulong)(next & 0x7F) << shift;
            if (next < 0x80)
                return value;
        }
        throw Short();
    }
}

/// <summary>Parquet's mix of run lengths and bit-packed groups, for levels, dictionary codes and booleans.</summary>
internal sealed class RleDecoder
{
    private readonly ReadOnlyMemory<byte> _bytes;
    private readonly int _width;
    private int _at;
    private long _run, _packed;       // what is left of a run, or of bit-packed values
    private uint _value;
    private long _bit;

    public RleDecoder(ReadOnlyMemory<byte> bytes, int width)
    {
        if ((uint)width > 32)
            throw new InvalidDataException($"A Parquet page is damaged: its values are said to be {width} bits wide.");
        (_bytes, _width) = (bytes, width);
    }

    private void Header()
    {
        var bytes = _bytes.Span;
        uint header = Bits.Varint32(bytes, ref _at);
        long count = header >> 1;
        if (count == 0)
            throw new InvalidDataException("A Parquet page is damaged: it has a run of no values.");
        if ((header & 1) != 0)
        {
            // The last group of a page may be cut short; a value that is not there is an error when it is read.
            _packed = count * 8;
            _bit = (long)_at * 8;
            _at += (int)Math.Min(count * _width, bytes.Length - _at);
        }
        else
        {
            int size = (_width + 7) / 8;
            if (size > bytes.Length - _at)
                throw Bits.Short();
            _value = 0;
            for (int i = 0; i < size; i++)
                _value |= (uint)bytes[_at++] << (8 * i);
            _run = count;
        }
    }

    public void Read<T>(Span<T> into) where T : unmanaged, IBinaryInteger<T>
    {
        var bytes = _bytes.Span;
        while (!into.IsEmpty)
        {
            if (_run > 0)
            {
                int n = (int)Math.Min(_run, into.Length);
                into[..n].Fill(T.CreateTruncating(_value));
                _run -= n;
                into = into[n..];
            }
            else if (_packed > 0)
            {
                int n = (int)Math.Min(_packed, into.Length);
                if (_bit + (long)n * _width > (long)bytes.Length * 8)
                    throw Bits.Short();
                for (int i = 0; i < n; i++, _bit += _width)
                    into[i] = _width == 0 ? T.Zero : T.CreateTruncating(Bits.Read(bytes, _bit, _width));
                _packed -= n;
                into = into[n..];
            }
            else
                Header();
        }
    }

    public void Skip(long count)
    {
        while (count > 0)
        {
            if (_run > 0)
            {
                long n = Math.Min(_run, count);
                (_run, count) = (_run - n, count - n);
            }
            else if (_packed > 0)
            {
                long n = Math.Min(_packed, count);
                (_packed, _bit, count) = (_packed - n, _bit + n * _width, count - n);
            }
            else
                Header();
        }
    }
}

internal static class Delta
{
    /// <summary>Decodes a whole DELTA_BINARY_PACKED stream and gives the number of bytes it took.</summary>
    /// <param name="most">The most values that the page can hold.</param>
    public static int Decode(ReadOnlySpan<byte> bytes, long most, Growing<long> into)
    {
        int at = 0;
        ulong block = Bits.Varint(bytes, ref at), miniblocks = Bits.Varint(bytes, ref at), total = Bits.Varint(bytes, ref at);
        ulong zigzag = Bits.Varint(bytes, ref at);
        if (block == 0 || block % 128 != 0 || block > 1 << 24 || miniblocks == 0 || block % miniblocks != 0
            || block / miniblocks % 32 != 0 || total > (ulong)most)
            throw new InvalidDataException("A Parquet page is damaged: its delta encoding has an impossible header.");
        into.Clear();
        into.Reserve((long)total);
        if (total == 0)
            return at;
        var values = into.Extend((long)total);
        ulong last = (zigzag >> 1) ^ (ulong)-(long)(zigzag & 1);
        values[0] = (long)last;
        int perMiniblock = (int)(block / miniblocks);
        for (int i = 1; i < values.Length;)
        {
            ulong low = Bits.Varint(bytes, ref at);
            ulong smallest = (low >> 1) ^ (ulong)-(long)(low & 1);
            if (miniblocks > (ulong)(bytes.Length - at))
                throw Bits.Short();
            var widths = bytes.Slice(at, (int)miniblocks);
            at += widths.Length;
            for (int m = 0; m < widths.Length && i < values.Length; m++)
            {
                int width = widths[m];
                if (width > 64)
                    throw new InvalidDataException("A Parquet page is damaged: a delta is wider than 64 bits.");
                long size = (long)perMiniblock * width / 8;
                int wanted = Math.Min(perMiniblock, values.Length - i);
                // A last miniblock should be full; only what the values need must be there.
                if ((wanted * (long)width + 7) / 8 > bytes.Length - at)
                    throw Bits.Short();
                var packed = bytes[at..];
                for (int k = 0; k < wanted; k++)
                {
                    last += smallest + (width == 0 ? 0 : Bits.Read(packed, (long)k * width, width));
                    values[i++] = (long)last;
                }
                at += (int)Math.Min(size, bytes.Length - at);
            }
        }
        return at;
    }
}

/// <summary>The present values of one page, in order. Fixed-width values are read as their bytes, others one by one.</summary>
internal abstract class ValueDecoder
{
    public virtual void Read(Span<byte> into, int count) => throw new NotSupportedException();
    public virtual ReadOnlySpan<byte> Next() => throw new NotSupportedException();
    public abstract void Skip(int count);
}

internal sealed class PlainFixed(ReadOnlyMemory<byte> bytes, int width) : ValueDecoder
{
    private long _at;

    public override void Read(Span<byte> into, int count)
    {
        var length = (long)count * width;
        if (length > bytes.Length - _at)
            throw Bits.Short();
        bytes.Span.Slice((int)_at, (int)length).CopyTo(into);
        _at += length;
    }

    public override void Skip(int count) => _at += (long)count * width;
}

internal sealed class PlainBoolean(ReadOnlyMemory<byte> bytes) : ValueDecoder
{
    private long _at;

    public override void Read(Span<byte> into, int count)
    {
        var from = bytes.Span;
        if (_at + count > (long)from.Length * 8)
            throw Bits.Short();
        for (int i = 0; i < count; i++, _at++)
            into[i] = (byte)((from[(int)(_at >> 3)] >> (int)(_at & 7)) & 1);
    }

    public override void Skip(int count) => _at += count;
}

internal sealed class RleBoolean(RleDecoder runs) : ValueDecoder
{
    public override void Read(Span<byte> into, int count)
    {
        runs.Read(into[..count]);
        foreach (byte value in into[..count])
            if (value > 1)
                throw new InvalidDataException("A Parquet page is damaged: a boolean is neither 0 nor 1.");
    }

    public override void Skip(int count) => runs.Skip(count);
}

/// <summary>BYTE_STREAM_SPLIT: all first bytes, then all second bytes, and so on.</summary>
internal sealed class SplitStreams(ReadOnlyMemory<byte> bytes, int width) : ValueDecoder
{
    private readonly int _values = bytes.Length / width;
    private long _at;

    public override void Read(Span<byte> into, int count)
    {
        if (_at + count > _values)
            throw Bits.Short();
        var from = bytes.Span;
        for (int b = 0; b < width; b++)
        {
            var stream = from.Slice(b * _values + (int)_at, count);
            for (int i = 0; i < stream.Length; i++)
                into[i * width + b] = stream[i];
        }
        _at += count;
    }

    public override void Skip(int count) => _at += count;
}

internal sealed class DeltaIntegers(ReadOnlyMemory<long> values, int width) : ValueDecoder
{
    private long _at;

    public override void Read(Span<byte> into, int count)
    {
        if (_at + count > values.Length)
            throw Bits.Short();
        var from = values.Span.Slice((int)_at, count);
        if (width == 8)
            MemoryMarshal.AsBytes(from).CopyTo(into);
        else
        {
            var to = MemoryMarshal.Cast<byte, int>(into);
            for (int i = 0; i < from.Length; i++)
                to[i] = unchecked((int)from[i]);
        }
        _at += count;
    }

    public override void Skip(int count) => _at += count;
}

internal sealed class PlainBinary(ReadOnlyMemory<byte> bytes) : ValueDecoder
{
    private int _at;

    public override ReadOnlySpan<byte> Next()
    {
        var from = bytes.Span;
        if (from.Length - _at < 4)
            throw Bits.Short();
        int length = BinaryPrimitives.ReadInt32LittleEndian(from[_at..]);
        if ((uint)length > (uint)(from.Length - _at - 4))
            throw Bits.Short();
        var value = from.Slice(_at + 4, length);
        _at += 4 + length;
        return value;
    }

    public override void Skip(int count)
    {
        for (int i = 0; i < count; i++)
            Next();
    }
}

/// <summary>DELTA_LENGTH_BYTE_ARRAY: the lengths first, then the bytes of all values together.</summary>
internal sealed class DeltaLengthBinary(ReadOnlyMemory<long> lengths, ReadOnlyMemory<byte> bytes) : ValueDecoder
{
    private int _at, _next;

    public override ReadOnlySpan<byte> Next()
    {
        if (_next >= lengths.Length)
            throw Bits.Short();
        long length = lengths.Span[_next++];
        if ((ulong)length > (ulong)(bytes.Length - _at))
            throw Bits.Short();
        var value = bytes.Span.Slice(_at, (int)length);
        _at += (int)length;
        return value;
    }

    public override void Skip(int count)
    {
        for (int i = 0; i < count; i++)
            Next();
    }
}

/// <summary>DELTA_BYTE_ARRAY: each value is a prefix of the one before and a suffix of its own.</summary>
internal sealed class DeltaBinary(ReadOnlyMemory<long> prefixes, DeltaLengthBinary suffixes, Growing<byte> value) : ValueDecoder
{
    private int _next, _length;

    public override ReadOnlySpan<byte> Next()
    {
        var suffix = suffixes.Next();
        if (_next >= prefixes.Length)
            throw Bits.Short();
        long prefix = prefixes.Span[_next++];
        if ((ulong)prefix > (ulong)_length)
            throw new InvalidDataException("A Parquet page is damaged: a value takes more of the one before than there is.");
        int length = checked((int)prefix + suffix.Length);
        if (length > value.Count)
            value.Extend(length - value.Count);
        var all = value.Written;
        suffix.CopyTo(all[(int)prefix..]);
        // The buffer keeps its largest length, and this one says how much of it is the value now.
        _length = length;
        return all[..length];
    }

    public override void Skip(int count)
    {
        for (int i = 0; i < count; i++)
            Next();
    }
}
