namespace HPD.ML.DataSources;

using System.Buffers.Binary;

/// <summary>
/// The RLE and bit-packed hybrid of levels and dictionary codes: a run of 8 or more equal values is written once,
/// and the rest in groups of 8.
/// </summary>
internal static class RleWriter
{
    public static void Write<T>(ReadOnlySpan<T> values, int width, Appending<byte> into) where T : unmanaged, System.Numerics.IBinaryInteger<T>
    {
        int i = 0;
        while (i < values.Length)
        {
            if (Long(values, i))
            {
                int other = values[i..].IndexOfAnyExcept(values[i]);
                int run = other < 0 ? values.Length - i : other;
                Varint((ulong)run << 1, into);
                uint value = uint.CreateTruncating(values[i]);
                for (int b = 0; b < (width + 7) / 8; b++)
                    into.Add((byte)(value >> (8 * b)));
                i += run;
                continue;
            }
            // Whole groups of 8 up to where a long run begins; only the last group of all may be padded.
            int end = i + 8;
            while (end < values.Length && !Long(values, end))
                end += 8;
            int groups = (end - i) / 8;
            Varint((ulong)groups << 1 | 1, into);
            Pack(values[i..Math.Min(end, values.Length)], width, into.Extend(groups * width));
            i = Math.Min(end, values.Length);
        }
    }

    // Whether 8 or more equal values begin here.
    private static bool Long<T>(ReadOnlySpan<T> values, int at) where T : unmanaged, System.Numerics.IBinaryInteger<T>
    {
        if (values.Length - at < 8)
            return false;
        var eight = values.Slice(at, 8);
        for (int i = 1; i < eight.Length; i++)
            if (eight[i] != eight[0])
                return false;
        return true;
    }

    // The values at the given width, the first in the lowest bits; what is left of the bytes is zero.
    private static void Pack<T>(ReadOnlySpan<T> values, int width, Span<byte> into) where T : unmanaged, System.Numerics.IBinaryInteger<T>
    {
        ulong pending = 0;
        int bits = 0;
        foreach (var value in values)
        {
            pending |= (ulong)uint.CreateTruncating(value) << bits;
            bits += width;
            if (bits >= 32)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(into, (uint)pending);
                into = into[4..];
                pending >>= 32;
                bits -= 32;
            }
        }
        for (int i = 0; i < into.Length; i++, pending >>= 8)
            into[i] = (byte)pending;
    }

    private static void Varint(ulong value, Appending<byte> into)
    {
        for (; value >= 0x80; value >>= 7)
            into.Add((byte)(value | 0x80));
        into.Add((byte)value);
    }
}
