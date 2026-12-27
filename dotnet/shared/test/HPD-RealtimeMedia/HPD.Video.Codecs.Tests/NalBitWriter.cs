#nullable enable

namespace HPD.Video.Codecs.Tests;

/// <summary>
/// Writes a NAL unit from the syntax elements of ITU-T H.264: fixed-width fields and Exp-Golomb codes, then the RBSP
/// trailing bits, with emulation prevention bytes inserted. Test vectors are built with it.
/// </summary>
internal sealed class NalBitWriter
{
    private readonly List<bool> bits = [];

    public NalBitWriter Bits(uint value, int count)
    {
        for (int i = count - 1; i >= 0; i--)
        {
            bits.Add(((value >> i) & 1) != 0);
        }

        return this;
    }

    public NalBitWriter Flag(bool value) => Bits(value ? 1u : 0u, 1);

    public NalBitWriter Ue(uint value)
    {
        ulong code = value + 1UL;
        int length = 64 - System.Numerics.BitOperations.LeadingZeroCount(code);
        for (int i = 0; i < length - 1; i++)
        {
            bits.Add(false);
        }

        for (int i = length - 1; i >= 0; i--)
        {
            bits.Add(((code >> i) & 1) != 0);
        }

        return this;
    }

    public NalBitWriter Se(int value) => Ue(value > 0 ? (uint)(2 * value) - 1 : (uint)(-2 * value));

    public byte[] ToNalUnit(byte header)
    {
        List<bool> all = [.. bits, true];
        while (all.Count % 8 != 0)
        {
            all.Add(false);
        }

        var nal = new List<byte> { header };
        int zeros = 0;
        for (int i = 0; i < all.Count; i += 8)
        {
            byte value = 0;
            for (int bit = 0; bit < 8; bit++)
            {
                value = (byte)((value << 1) | (all[i + bit] ? 1 : 0));
            }

            if (zeros >= 2 && value <= 3)
            {
                nal.Add(3);
                zeros = 0;
            }

            nal.Add(value);
            zeros = value == 0 ? zeros + 1 : 0;
        }

        return [.. nal];
    }
}
