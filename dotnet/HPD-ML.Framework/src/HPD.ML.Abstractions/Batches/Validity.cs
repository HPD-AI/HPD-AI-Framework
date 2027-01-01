using System.Numerics;

namespace HPD.ML.Abstractions;

/// <summary>Which values are there. One bit each, the first in the lowest bit of the first byte, as in Arrow; 1 is there.</summary>
public readonly ref struct Validity
{
    internal Validity(ReadOnlySpan<byte> bits, int offset, int length)
    {
        Bits = bits;
        Offset = offset;
        Length = length;
    }

    /// <summary>The bits, or empty when every value is there. The first value's bit is number <see cref="Offset"/>.</summary>
    public ReadOnlySpan<byte> Bits { get; }
    public int Offset { get; }
    public int Length { get; }

    public bool this[int index]
    {
        get
        {
            if ((uint)index >= (uint)Length)
                throw new ArgumentOutOfRangeException(nameof(index), index, $"There are {Length} values.");
            return Bits.IsEmpty || GetBit(Bits, Offset + index);
        }
    }

    /// <summary>True when there are no bits because nothing can be missing.</summary>
    public bool AllValid => Bits.IsEmpty;

    public int CountMissing()
    {
        if (Bits.IsEmpty)
            return 0;
        int missing = 0, i = 0;
        for (; i < Length && ((Offset + i) & 7) != 0; i++)
            missing += GetBit(Bits, Offset + i) ? 0 : 1;
        for (; i + 8 <= Length; i += 8)
            missing += 8 - BitOperations.PopCount(Bits[(Offset + i) >> 3]);
        for (; i < Length; i++)
            missing += GetBit(Bits, Offset + i) ? 0 : 1;
        return missing;
    }

    internal static bool GetBit(ReadOnlySpan<byte> bits, int index) => (bits[index >> 3] & (1 << (index & 7))) != 0;

    internal static void SetBit(Span<byte> bits, int index, bool value)
    {
        if (value)
            bits[index >> 3] |= (byte)(1 << (index & 7));
        else
            bits[index >> 3] &= (byte)~(1 << (index & 7));
    }
}
