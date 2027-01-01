namespace HPD.ML.DataSources;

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
            int run = Run(values[i..]);
            if (run >= 8)
            {
                Varint((ulong)run << 1, into);
                uint value = uint.CreateTruncating(values[i]);
                for (int b = 0; b < (width + 7) / 8; b++)
                    into.Add((byte)(value >> (8 * b)));
                i += run;
                continue;
            }
            // Whole groups of 8 up to where a long run begins; only the last group of all may be padded.
            int end = i + 8;
            while (end < values.Length && Run(values[end..Math.Min(end + 8, values.Length)]) < 8)
                end += 8;
            int groups = (end - i) / 8;
            Varint((ulong)groups << 1 | 1, into);
            ulong pending = 0;
            int bits = 0;
            for (int k = i; k < end; k++)
            {
                pending |= (ulong)(k < values.Length ? uint.CreateTruncating(values[k]) : 0) << bits;
                for (bits += width; bits >= 8; bits -= 8, pending >>= 8)
                    into.Add((byte)pending);
            }
            i = Math.Min(end, values.Length);
        }
    }

    private static int Run<T>(ReadOnlySpan<T> values) where T : unmanaged, System.Numerics.IBinaryInteger<T>
    {
        int other = values.IndexOfAnyExcept(values[0]);
        return other < 0 ? values.Length : other;
    }

    private static void Varint(ulong value, Appending<byte> into)
    {
        for (; value >= 0x80; value >>= 7)
            into.Add((byte)(value | 0x80));
        into.Add((byte)value);
    }
}
