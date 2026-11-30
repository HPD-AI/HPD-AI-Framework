#nullable enable

using System.Buffers.Binary;
using System.Numerics;

namespace HPD.Media.Sctp;

/// <summary>
/// The SCTP checksum (RFC 9260 appendix A): CRC32c (Castagnoli) over the whole packet with the checksum field zeroed,
/// stored in the packet in little-endian byte order, as every deployed stack writes it.
/// </summary>
internal static class SctpCrc32c
{
    /// <summary>Computes CRC32c over <paramref name="data"/> (initial value all ones, final complement).</summary>
    public static uint Compute(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        while (data.Length >= 8)
        {
            crc = BitOperations.Crc32C(crc, BinaryPrimitives.ReadUInt64LittleEndian(data));
            data = data[8..];
        }

        foreach (byte value in data)
        {
            crc = BitOperations.Crc32C(crc, value);
        }

        return ~crc;
    }

    /// <summary>Computes the checksum of a packet whose checksum field (bytes 8-11) may hold anything, as if it were zero.</summary>
    public static uint ComputePacket(ReadOnlySpan<byte> packet)
    {
        uint crc = 0xFFFFFFFFu;
        crc = BitOperations.Crc32C(crc, BinaryPrimitives.ReadUInt64LittleEndian(packet));
        crc = BitOperations.Crc32C(crc, 0u);
        ReadOnlySpan<byte> rest = packet[12..];
        while (rest.Length >= 8)
        {
            crc = BitOperations.Crc32C(crc, BinaryPrimitives.ReadUInt64LittleEndian(rest));
            rest = rest[8..];
        }

        foreach (byte value in rest)
        {
            crc = BitOperations.Crc32C(crc, value);
        }

        return ~crc;
    }

    /// <summary>Writes the checksum of a complete packet into bytes 8-11.</summary>
    public static void Write(Span<byte> packet) => BinaryPrimitives.WriteUInt32LittleEndian(packet[8..], ComputePacket(packet));

    /// <summary>Checks the checksum of a complete packet.</summary>
    public static bool Verify(ReadOnlySpan<byte> packet) =>
        packet.Length >= 12 && BinaryPrimitives.ReadUInt32LittleEndian(packet[8..]) == ComputePacket(packet);
}

/// <summary>Serial number arithmetic (RFC 1982) for 32-bit TSNs and 16-bit stream sequence numbers.</summary>
internal static class Serial
{
    public static bool Lt(uint a, uint b) => a != b && (int)(a - b) < 0;

    public static bool Le(uint a, uint b) => a == b || (int)(a - b) < 0;

    public static bool Gt(uint a, uint b) => Lt(b, a);

    public static bool Ge(uint a, uint b) => Le(b, a);

    public static bool Lt(ushort a, ushort b) => a != b && (short)(a - b) < 0;

    public static bool Le(ushort a, ushort b) => a == b || (short)(a - b) < 0;

    public static bool Gt(ushort a, ushort b) => Lt(b, a);
}
