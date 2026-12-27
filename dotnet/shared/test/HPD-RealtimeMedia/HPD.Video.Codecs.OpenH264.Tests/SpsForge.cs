#nullable enable

namespace HPD.Video.Codecs.OpenH264.Tests;

/// <summary>Writes sequence parameter sets bit by bit (ITU-T H.264 section 7.3.2.1.1).</summary>
internal sealed class SpsForge
{
    private readonly List<bool> bits = [];

    /// <summary>
    /// An Annex B sequence parameter set of the given coded size in macroblocks. The cropping offsets are in crop units, two
    /// luma samples each way for 4:2:0.
    /// </summary>
    public static byte[] AccessUnit(int widthInMacroblocks, int heightInMacroblocks, byte profile = 66, int chromaFormat = 1, int bitDepth = 8, uint cropRight = 0, uint cropBottom = 0)
    {
        var forge = new SpsForge();
        forge.Bits(profile, 8);
        forge.Bits(0, 8); // constraint flags
        forge.Bits(52, 8); // level_idc
        forge.Unsigned(0); // seq_parameter_set_id
        if (profile == 100)
        {
            forge.Unsigned((uint)chromaFormat);
            forge.Unsigned((uint)bitDepth - 8);
            forge.Unsigned((uint)bitDepth - 8);
            forge.Bits(0, 2); // transform bypass, scaling matrix
        }

        forge.Unsigned(0); // log2_max_frame_num_minus4
        forge.Unsigned(2); // pic_order_cnt_type
        forge.Unsigned(1); // max_num_ref_frames
        forge.Bits(0, 1); // gaps_in_frame_num
        forge.Unsigned((uint)widthInMacroblocks - 1);
        forge.Unsigned((uint)heightInMacroblocks - 1);
        forge.Bits(0b11, 2); // frame_mbs_only, direct_8x8_inference
        if (cropRight == 0 && cropBottom == 0)
        {
            forge.Bits(0, 1); // frame_cropping_flag
        }
        else
        {
            forge.Bits(1, 1);
            forge.Unsigned(0);
            forge.Unsigned(cropRight);
            forge.Unsigned(0);
            forge.Unsigned(cropBottom);
        }

        forge.Bits(0, 1); // no VUI
        forge.Bits(1, 1); // rbsp_stop_one_bit
        return [0, 0, 0, 1, 0x67, .. forge.Escaped()];
    }

    private void Bits(uint value, int count)
    {
        for (int i = count - 1; i >= 0; i--)
        {
            bits.Add(((value >> i) & 1) != 0);
        }
    }

    private void Unsigned(uint value)
    {
        int length = 32 - System.Numerics.BitOperations.LeadingZeroCount(value + 1);
        Bits(0, length - 1);
        Bits(value + 1, length);
    }

    // The bytes, with emulation prevention.
    private List<byte> Escaped()
    {
        var bytes = new List<byte>();
        int zeros = 0;
        for (int i = 0; i < bits.Count; i += 8)
        {
            int value = 0;
            for (int bit = 0; bit < 8; bit++)
            {
                value = (value << 1) | (i + bit < bits.Count && bits[i + bit] ? 1 : 0);
            }

            if (zeros >= 2 && value <= 3)
            {
                bytes.Add(3);
                zeros = 0;
            }

            bytes.Add((byte)value);
            zeros = value == 0 ? zeros + 1 : 0;
        }

        return bytes;
    }
}
