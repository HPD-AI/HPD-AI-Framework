#nullable enable

namespace HPD.Video.Codecs;

// Reads the bits of a NAL unit's payload, skipping emulation prevention bytes as it goes, so no copy of the unit is made.
// A read past the end, or an Exp-Golomb code longer than 32 bits, sets Failed; every read after that returns zero.
internal ref struct H264BitReader(ReadOnlySpan<byte> payload)
{
    private readonly ReadOnlySpan<byte> data = payload;
    private int position;
    private int zeros;
    private int current;
    private int bitsLeft;

    public bool Failed { get; private set; }

    public uint ReadBit()
    {
        if (bitsLeft == 0 && !TryLoad())
        {
            Failed = true;
        }

        if (Failed)
        {
            return 0;
        }

        bitsLeft--;
        return (uint)(current >> bitsLeft) & 1;
    }

    public uint ReadBits(int count)
    {
        uint value = 0;
        for (int i = 0; i < count; i++)
        {
            value = (value << 1) | ReadBit();
        }

        return value;
    }

    public bool ReadFlag() => ReadBit() != 0;

    // ue(v), section 9.1.
    public uint ReadUnsignedExpGolomb()
    {
        int leadingZeros = 0;
        while (ReadBit() == 0)
        {
            if (Failed || ++leadingZeros > 31)
            {
                Failed = true;
                return 0;
            }
        }

        uint suffix = ReadBits(leadingZeros);
        return Failed ? 0 : (uint)((1UL << leadingZeros) - 1 + suffix);
    }

    // se(v), section 9.1.1.
    public long ReadSignedExpGolomb()
    {
        long code = ReadUnsignedExpGolomb();
        return (code & 1) != 0 ? (code + 1) / 2 : -(code / 2);
    }

    private bool TryLoad()
    {
        if (position < data.Length && zeros >= 2 && data[position] == 0x03)
        {
            position++;
            zeros = 0;
        }

        if (position >= data.Length)
        {
            return false;
        }

        current = data[position++];
        zeros = current == 0 ? zeros + 1 : 0;
        bitsLeft = 8;
        return true;
    }
}
