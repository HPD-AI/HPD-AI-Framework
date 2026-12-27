#nullable enable

using System.Buffers.Binary;
using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Tests.Shared;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>One RTCP packet of a compound: its type, its count or format field, and its bytes.</summary>
internal sealed record RtcpItem(byte Type, int Format, byte[] Bytes)
{
    public uint SenderSsrc => BinaryPrimitives.ReadUInt32BigEndian(Bytes.AsSpan(4, 4));

    public uint MediaSsrc => Bytes.Length >= 12 ? BinaryPrimitives.ReadUInt32BigEndian(Bytes.AsSpan(8, 4)) : 0;
}

/// <summary>What the repair tests read from the packets a transport sent.</summary>
internal static class RepairKit
{
    public const byte RtxPayloadType = 112;
    public const uint RtxPeerSsrc = 0x33333333;

    /// <summary>An RTX format for the payload type of <see cref="Codecs.Opus"/>: <c>audio/rtx</c>, with the clock rate of its primary and the <c>apt</c> parameter (RFC 4588 section 8.1).</summary>
    public static RtpCodecParameters RtxCodec(byte apt = 111, string? extra = null) => new()
    {
        PayloadType = RtxPayloadType,
        MimeType = "audio/rtx",
        ClockRate = 48000,
        Channels = 2,
        SdpFmtpLine = extra is null ? $"apt={apt}" : $"apt={apt};{extra}"
    };

    public static List<RtcpItem> Split(byte[] compound)
    {
        Assert.Equal(RtcpPacketStatus.Success, RtcpPacketReader.TryReadCompound(compound, out _));
        var packets = new List<RtcpItem>();
        int cursor = 0;
        while (cursor < compound.Length)
        {
            int length = (BinaryPrimitives.ReadUInt16BigEndian(compound.AsSpan(cursor + 2)) + 1) * 4;
            packets.Add(new RtcpItem(compound[cursor + 1], compound[cursor] & 0x1F, compound[cursor..(cursor + length)]));
            cursor += length;
        }

        return packets;
    }

    /// <summary>Every RTCP packet of a type and format among the datagrams sent so far.</summary>
    public static List<RtcpItem> Feedback(IEnumerable<byte[]> sent, byte type, int format) =>
        [.. sent.Where(Wire.IsRtcp).SelectMany(Split).Where(item => item.Type == type && item.Format == format)];

    /// <summary>The sequence numbers a generic NACK requests, in the order of its entries (RFC 4585 section 6.2.1: the packet identifier, then each set bit of the bitmask).</summary>
    public static List<ushort> Requested(RtcpItem nack)
    {
        Assert.Equal(RtcpPacketStatus.Success, RtcpFeedbackPacketReader.TryReadGenericNack(nack.Bytes, out _, out _, out RtcpNackEntryEnumerator entries));
        var result = new List<ushort>();
        while (entries.MoveNext())
        {
            RtcpNackEntry entry = entries.Current;
            result.Add(entry.PacketId);
            for (int bit = 0; bit < 16; bit++)
            {
                if ((entry.LostPacketBitmask & (1 << bit)) != 0)
                {
                    result.Add((ushort)(entry.PacketId + bit + 1));
                }
            }
        }

        return result;
    }

    /// <summary>The NACK packets sent so far, as (media SSRC, requested numbers).</summary>
    public static List<(uint MediaSsrc, List<ushort> Sequences)> Nacks(IEnumerable<byte[]> sent) =>
        [.. Feedback(sent, 205, 1).Select(item => (item.MediaSsrc, Requested(item)))];

    /// <summary>
    /// Lets the egress loops catch up: waits until <paramref name="progress"/> has not moved for <paramref name="quietMilliseconds"/> milliseconds of real time. Fake time does not move
    /// meanwhile; the egress loops run on the pool and finish their work in microseconds.
    /// </summary>
    public static async Task SettleAsync(Func<long> progress, double quietMilliseconds = 1.0)
    {
        long last = progress();
        long quietSince = System.Diagnostics.Stopwatch.GetTimestamp();
        long started = Environment.TickCount64;
        while (true)
        {
            await Task.Yield();
            long now = progress();
            if (now != last)
            {
                last = now;
                quietSince = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            else if (System.Diagnostics.Stopwatch.GetElapsedTime(quietSince).TotalMilliseconds >= quietMilliseconds)
            {
                return;
            }

            if (Environment.TickCount64 - started > 10000)
            {
                throw new TimeoutException("The path did not go quiet.");
            }
        }
    }

    public static async Task SettleAsync(FakePath path)
    {
        await path.WaitForSenderIdleAsync();
        await SettleAsync(() => path.SentCount);
    }

    /// <summary>Moves fake time by <paramref name="step"/> and lets the egress loop catch up.</summary>
    public static async Task StepAsync(ManualTimeProvider time, FakePath path, TimeSpan step)
    {
        time.Advance(step);
        await SettleAsync(path);
    }

    /// <summary>
    /// Builds an RTX packet by hand (RFC 4588 section 4): the fixed header of RFC 3550 section 5.1 with the RTX SSRC, the RTX payload type and the RTX stream's own
    /// sequence number and the original's timestamp, then the two-byte OSN, then the original payload; with <paramref name="padding"/> bytes of RTP padding
    /// (P bit set, the last byte holding the count) when asked.
    /// </summary>
    public static byte[] Rtx(ushort originalSequence, ushort rtxSequence, uint timestamp, byte[] payload, uint rtxSsrc = RtxPeerSsrc, byte payloadType = RtxPayloadType, bool marker = false, int padding = 0)
    {
        byte[] packet = new byte[12 + 2 + payload.Length + padding];
        packet[0] = (byte)(0x80 | (padding > 0 ? 0x20 : 0));
        packet[1] = (byte)(payloadType | (marker ? 0x80 : 0));
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), rtxSequence);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), rtxSsrc);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(12), originalSequence);
        payload.CopyTo(packet, 14);
        if (padding > 0)
        {
            packet[^1] = (byte)padding;
        }

        return packet;
    }

    /// <summary>A packet of the peer's stream with the given sequence number, timestamp following it at 20 ms of 48 kHz audio.</summary>
    public static byte[] Media(ushort sequence, uint ssrc = Wire.PeerSsrc, byte payloadType = 111, int payloadLength = 20) =>
        Wire.Rtp(ssrc, sequence, (uint)sequence * 960, payloadType, payloadLength);
}
