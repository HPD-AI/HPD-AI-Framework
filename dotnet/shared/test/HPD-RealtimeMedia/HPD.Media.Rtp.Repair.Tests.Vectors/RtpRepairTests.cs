#nullable enable

using HPD.Media.Rtcp.Feedback;
using HPD.Media.Rtp.Repair;

namespace HPD.Media.Rtp.Repair.Tests.Vectors;

public sealed class RtpRepairTests
{
    [Fact]
    public void RtxPayload_WritesAndReadsOriginalSequenceNumber()
    {
        Span<byte> destination = stackalloc byte[8];
        ReadOnlySpan<byte> originalPayload = [0xAA, 0xBB, 0xCC];

        RtpRepairStatus writeStatus = RtpRtxPayload.TryWrite(0x1234, originalPayload, destination, out int bytesWritten);
        RtpRepairStatus readStatus = RtpRtxPayload.TryRead(destination[..bytesWritten], out ushort osn, out ReadOnlySpan<byte> restoredPayload);

        Assert.Equal(RtpRepairStatus.Success, writeStatus);
        Assert.Equal(5, bytesWritten);
        Assert.Equal(RtpRepairStatus.Success, readStatus);
        Assert.Equal(0x1234, osn);
        Assert.True(restoredPayload.SequenceEqual(originalPayload));
    }

    [Fact]
    public void RtxPayload_ReturnsDestinationTooSmall()
    {
        Span<byte> destination = stackalloc byte[3];

        RtpRepairStatus status = RtpRtxPayload.TryWrite(1, [1, 2], destination, out int bytesWritten);

        Assert.Equal(RtpRepairStatus.DestinationTooSmall, status);
        Assert.Equal(0, bytesWritten);
    }

    [Fact]
    public void RtxPayload_ReturnsDestinationTooSmallWhenHeaderDoesNotFit()
    {
        Span<byte> destination = stackalloc byte[1];

        RtpRepairStatus status = RtpRtxPayload.TryWrite(1, [], destination, out int bytesWritten);

        Assert.Equal(RtpRepairStatus.DestinationTooSmall, status);
        Assert.Equal(0, bytesWritten);
    }


    // ---- RFC 4588 section 4 vectors, built by hand from the layout the RFC and RFC 3550 section 5.1 define ----
    //
    // The original packet (RFC 3550 section 5.1 fixed header, 12 bytes, then the payload):
    //   80       V=2, P=0, X=0, CC=0
    //   EF       M=1, PT=111 (0x6F)
    //   45 67    sequence number 0x4567 (this is the OSN of the RTX packet)
    //   01 02 03 04   timestamp 0x01020304
    //   AA BB CC DD   SSRC of the original stream
    //   10 11 12      payload
    private static readonly byte[] OriginalPacket =
        [0x80, 0xEF, 0x45, 0x67, 0x01, 0x02, 0x03, 0x04, 0xAA, 0xBB, 0xCC, 0xDD, 0x10, 0x11, 0x12];

    // The RTX packet of it (RFC 4588 section 4): the same header with the RTX stream's values, then OSN, then the original payload:
    //   80       V=2, P=0, X=0, CC=0
    //   F0       M=1 (copied from the original), PT=112 (0x70, the RTX payload type)
    //   90 01    the RTX stream's own sequence number 0x9001
    //   01 02 03 04   timestamp: the original's, "MUST be set to the original timestamp"
    //   11 22 33 44   SSRC of the RTX stream
    //   45 67    OSN: the original's sequence number
    //   10 11 12      the original payload, as it was
    private static readonly byte[] RtxPacket =
        [0x80, 0xF0, 0x90, 0x01, 0x01, 0x02, 0x03, 0x04, 0x11, 0x22, 0x33, 0x44, 0x45, 0x67, 0x10, 0x11, 0x12];

    private static readonly RtpRtxRepairMapping Mapping = new()
    {
        MediaSsrc = 0xAABBCCDD,
        RtxSsrc = 0x11223344,
        MediaPayloadType = 111,
        RtxPayloadType = 112
    };

    [Fact]
    public void RtxPacketizer_WritesTheRfc4588Layout()
    {
        byte[] destination = new byte[64];

        RtpRepairStatus status = RtpRtxPacketizer.TryPacketize(OriginalPacket, Mapping, 0x9001, destination, out int written);

        Assert.Equal(RtpRepairStatus.Success, status);
        Assert.Equal(RtxPacket, destination[..written]);
    }

    [Fact]
    public void RtxRepairer_RestoresTheOriginalFromTheRfc4588Layout()
    {
        byte[] destination = new byte[64];

        RtpRepairStatus status = RtpRtxRepairer.TryRepair(RtxPacket, Mapping, destination, out int written);

        Assert.Equal(RtpRepairStatus.Success, status);
        Assert.Equal(OriginalPacket, destination[..written]);
    }

    [Fact]
    public void RtxRepairer_InPlace_MovesTheHeaderOverTheOsnAndGivesTheSameBytes()
    {
        byte[] packet = (byte[])RtxPacket.Clone();

        RtpRepairStatus status = RtpRtxRepairer.TryRepairInPlace(packet, Mapping, out int offset, out int length, out ushort osn);

        Assert.Equal(RtpRepairStatus.Success, status);
        Assert.Equal(2, offset);
        Assert.Equal(0x4567, osn);
        Assert.Equal(OriginalPacket, packet.AsSpan(offset, length).ToArray());
    }

    [Fact]
    public void RtxPacketizer_CopiesCsrcsAndTheExtensionBlockAsTheyAre()
    {
        // RFC 4588 section 4: the marker, CC and CSRC list of the original are copied "as is", the header extension is placed right
        // after the fixed header and CSRCs, and the OSN comes after it.
        //   90       V=2, P=0, X=1, CC=0 ... with CC=2 it is 0x92
        byte[] original =
        [
            0x92, 0x6F,                         // V=2 P=0 X=1 CC=2; M=0 PT=111
            0x45, 0x67, 0x01, 0x02, 0x03, 0x04, // seq, timestamp
            0xAA, 0xBB, 0xCC, 0xDD,             // SSRC
            0xCA, 0xFE, 0x00, 0x01,             // CSRC 1
            0xCA, 0xFE, 0x00, 0x02,             // CSRC 2
            0xBE, 0xDE, 0x00, 0x01,             // RFC 8285 one-byte profile, length 1 word
            0x10, 0x7F, 0x00, 0x00,             // id 1, length 1: 0x7F (audio level), two padding bytes
            0x10, 0x11, 0x12                    // payload
        ];
        byte[] expected =
        [
            0x92, 0x70,
            0x90, 0x01, 0x01, 0x02, 0x03, 0x04,
            0x11, 0x22, 0x33, 0x44,
            0xCA, 0xFE, 0x00, 0x01,
            0xCA, 0xFE, 0x00, 0x02,
            0xBE, 0xDE, 0x00, 0x01,
            0x10, 0x7F, 0x00, 0x00,
            0x45, 0x67,                         // OSN after the extension block
            0x10, 0x11, 0x12
        ];
        byte[] destination = new byte[64];

        RtpRepairStatus status = RtpRtxPacketizer.TryPacketize(original, Mapping, 0x9001, destination, out int written);

        Assert.Equal(RtpRepairStatus.Success, status);
        Assert.Equal(expected, destination[..written]);
        byte[] back = new byte[64];
        Assert.Equal(RtpRepairStatus.Success, RtpRtxRepairer.TryRepair(destination.AsSpan(0, written), Mapping, back, out int restored));
        Assert.Equal(original, back[..restored]);
    }

    [Fact]
    public void RtxPacketizer_RemovesThePaddingOfThePaddedOriginal()
    {
        // RFC 4588 section 4: "If the original RTP packet contained RTP padding, that padding MUST be removed before constructing the
        // retransmission packet." The original has P=1 and three padding bytes, the last of which holds the count (RFC 3550 section 5.1).
        byte[] padded =
        [
            0xA0, 0xEF,                         // V=2 P=1 X=0 CC=0; M=1 PT=111
            0x45, 0x67, 0x01, 0x02, 0x03, 0x04,
            0xAA, 0xBB, 0xCC, 0xDD,
            0x10, 0x11, 0x12,                   // payload
            0x00, 0x00, 0x03                    // padding: 3 bytes, the last one is the count
        ];
        byte[] destination = new byte[64];

        RtpRepairStatus status = RtpRtxPacketizer.TryPacketize(padded, Mapping, 0x9001, destination, out int written);

        Assert.Equal(RtpRepairStatus.Success, status);
        Assert.Equal(RtxPacket, destination[..written]);
    }

    [Fact]
    public void RtxRepairer_RemovesPaddingOfAPaddedRtxPacket()
    {
        // The RTX packet may be padded as any RTP packet is (RFC 4588 section 4): P=1, two padding bytes.
        byte[] padded =
        [
            0xA0, 0xF0,
            0x90, 0x01, 0x01, 0x02, 0x03, 0x04,
            0x11, 0x22, 0x33, 0x44,
            0x45, 0x67, 0x10, 0x11, 0x12,
            0x00, 0x02
        ];
        byte[] destination = new byte[64];

        Assert.Equal(RtpRepairStatus.Success, RtpRtxRepairer.TryRepair(padded, Mapping, destination, out int written));
        Assert.Equal(OriginalPacket, destination[..written]);
        RtpRepairStatus inPlace = RtpRtxRepairer.TryRepairInPlace(padded, Mapping, out int offset, out int length, out _);
        Assert.Equal(RtpRepairStatus.Success, inPlace);
        Assert.Equal(OriginalPacket, padded.AsSpan(offset, length).ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RtxRepairer_ReportsAPaddingOnlyPacketAsPaddingOnly(bool withPaddingBit)
    {
        // A packet on the RTX SSRC that carries padding and no payload is a probe or padding (RFC 4588 section 4): after the RTP padding
        // is removed the payload is empty, so there is no OSN and no original. The unpadded form (no payload at all) is the same thing.
        byte[] packet = withPaddingBit
            ?
            [
                0xA0, 0x70,                         // V=2 P=1 X=0 CC=0; M=0 PT=112
                0x90, 0x01, 0x01, 0x02, 0x03, 0x04,
                0x11, 0x22, 0x33, 0x44,
                0x00, 0x00, 0x00, 0x04              // 4 padding bytes, no payload
            ]
            :
            [
                0x80, 0x70,
                0x90, 0x01, 0x01, 0x02, 0x03, 0x04,
                0x11, 0x22, 0x33, 0x44
            ];
        byte[] copy = (byte[])packet.Clone();

        Assert.Equal(RtpRepairStatus.PaddingOnly, RtpRtxRepairer.TryRepair(packet, Mapping, new byte[64], out int written));
        Assert.Equal(0, written);
        Assert.Equal(RtpRepairStatus.PaddingOnly, RtpRtxRepairer.TryRepairInPlace(packet, Mapping, out _, out _, out _));
        Assert.Equal(copy, packet);
    }

    [Fact]
    public void RtxRepairer_RejectsAOneByteRtxPayload()
    {
        // The OSN is two bytes: one byte of payload cannot hold it, which is malformed (not padding).
        byte[] packet =
        [
            0x80, 0x70,
            0x90, 0x01, 0x01, 0x02, 0x03, 0x04,
            0x11, 0x22, 0x33, 0x44,
            0x45
        ];

        Assert.Equal(RtpRepairStatus.InvalidPacket, RtpRtxRepairer.TryRepair(packet, Mapping, new byte[64], out _));
        Assert.Equal(RtpRepairStatus.InvalidPacket, RtpRtxRepairer.TryRepairInPlace(packet, Mapping, out _, out _, out _));
    }

    [Fact]
    public void RtxRepairer_AcceptsAPayloadOfExactlyTheOsn()
    {
        // An original with an empty payload is possible (RFC 4588 does not forbid it): the RTX payload is the OSN alone.
        byte[] packet =
        [
            0x80, 0x70,
            0x90, 0x01, 0x01, 0x02, 0x03, 0x04,
            0x11, 0x22, 0x33, 0x44,
            0x45, 0x67
        ];

        Assert.Equal(RtpRepairStatus.Success, RtpRtxRepairer.TryRepair(packet, Mapping, new byte[64], out int written));
        Assert.Equal(12, written);
    }

    [Fact]
    public void RtxRepairer_RejectsAMismatchedPayloadTypeOrSsrc()
    {
        byte[] wrongType = (byte[])RtxPacket.Clone();
        wrongType[1] = 0xF1;
        byte[] wrongSsrc = (byte[])RtxPacket.Clone();
        wrongSsrc[11] = 0x45;

        Assert.Equal(RtpRepairStatus.MappingMismatch, RtpRtxRepairer.TryRepair(wrongType, Mapping, new byte[64], out _));
        Assert.Equal(RtpRepairStatus.MappingMismatch, RtpRtxRepairer.TryRepair(wrongSsrc, Mapping, new byte[64], out _));
        Assert.Equal(RtpRepairStatus.MappingMismatch, RtpRtxRepairer.TryRepairInPlace(wrongType, Mapping, out _, out _, out _));
    }

    [Fact]
    public void RtxPacketizer_RejectsAMismatchedOriginal()
    {
        byte[] wrongType = (byte[])OriginalPacket.Clone();
        wrongType[1] = 0xE0;
        byte[] wrongSsrc = (byte[])OriginalPacket.Clone();
        wrongSsrc[8] = 0x00;

        Assert.Equal(RtpRepairStatus.MappingMismatch, RtpRtxPacketizer.TryPacketize(wrongType, Mapping, 1, new byte[64], out _));
        Assert.Equal(RtpRepairStatus.MappingMismatch, RtpRtxPacketizer.TryPacketize(wrongSsrc, Mapping, 1, new byte[64], out _));
    }

    [Fact]
    public void RtxForms_RejectAnOutOfRangePayloadTypeInTheMapping()
    {
        var bad = new RtpRtxRepairMapping { MediaSsrc = 0xAABBCCDD, RtxSsrc = 0x11223344, MediaPayloadType = 200, RtxPayloadType = 112 };
        var badRtx = new RtpRtxRepairMapping { MediaSsrc = 0xAABBCCDD, RtxSsrc = 0x11223344, MediaPayloadType = 111, RtxPayloadType = 200 };

        Assert.Equal(RtpRepairStatus.InvalidPacket, RtpRtxPacketizer.TryPacketize(OriginalPacket, bad, 1, new byte[64], out _));
        Assert.Equal(RtpRepairStatus.InvalidPacket, RtpRtxRepairer.TryRepair(RtxPacket, badRtx, new byte[64], out _));
    }

    [Fact]
    public void RtxForms_RejectMalformedPackets()
    {
        // RFC 3550 section 5.1 structure: a version other than 2, a CSRC list that is cut short, an extension block that is cut short, a
        // padding count of 0 or beyond the payload, and a one-byte extension block with the reserved id 15 (RFC 8285 section 4.2).
        byte[] version = (byte[])OriginalPacket.Clone();
        version[0] = 0x40;
        byte[] csrc = [.. OriginalPacket[..12]];
        csrc[0] = 0x82;
        byte[] extension = [0x90, 0x6F, 0x45, 0x67, 0x01, 0x02, 0x03, 0x04, 0xAA, 0xBB, 0xCC, 0xDD, 0xBE, 0xDE, 0x00, 0x02, 0x10, 0x7F];
        byte[] zeroPadding = [.. OriginalPacket];
        zeroPadding[0] = 0xA0;
        zeroPadding[^1] = 0;
        byte[] longPadding = [.. OriginalPacket];
        longPadding[0] = 0xA0;
        longPadding[^1] = 200;
        byte[] reserved = [0x90, 0x6F, 0x45, 0x67, 0x01, 0x02, 0x03, 0x04, 0xAA, 0xBB, 0xCC, 0xDD, 0xBE, 0xDE, 0x00, 0x01, 0xF0, 0x00, 0x00, 0x00, 0x10];

        foreach (byte[] malformed in new[] { version, csrc, extension, zeroPadding, longPadding, reserved, OriginalPacket[..8] })
        {
            Assert.Equal(RtpRepairStatus.InvalidPacket, RtpRtxPacketizer.TryPacketize(malformed, Mapping, 1, new byte[64], out int written));
            Assert.Equal(0, written);
        }
    }

    [Fact]
    public void RtxForms_ReportAnUndersizedDestination()
    {
        Assert.Equal(RtpRepairStatus.DestinationTooSmall, RtpRtxPacketizer.TryPacketize(OriginalPacket, Mapping, 1, new byte[RtxPacket.Length - 1], out int written));
        Assert.Equal(0, written);
        Assert.Equal(RtpRepairStatus.DestinationTooSmall, RtpRtxRepairer.TryRepair(RtxPacket, Mapping, new byte[OriginalPacket.Length - 1], out written));
        Assert.Equal(0, written);
    }

    [Fact]
    public void RtxPacketizeAndRepair_RoundTripEveryOsn()
    {
        // The OSN rolls over with the 16-bit sequence number: packetize then repair gives back each original, including at the wrap.
        byte[] destination = new byte[64];
        byte[] back = new byte[64];
        foreach (ushort sequence in new ushort[] { 0, 1, 0x7FFF, 0x8000, 0xFFFE, 0xFFFF })
        {
            byte[] original = (byte[])OriginalPacket.Clone();
            original[2] = (byte)(sequence >> 8);
            original[3] = (byte)sequence;

            Assert.Equal(RtpRepairStatus.Success, RtpRtxPacketizer.TryPacketize(original, Mapping, (ushort)(sequence + 7), destination, out int written));
            Assert.Equal(RtpRepairStatus.Success, RtpRtxRepairer.TryRepair(destination.AsSpan(0, written), Mapping, back, out int restored));
            Assert.Equal(original, back[..restored]);
        }
    }

    [Fact]
    public void RtxPacketizeAndRepair_DoNotAllocate()
    {
        byte[] destination = new byte[64];
        byte[] back = new byte[64];
        byte[] inPlace = new byte[64];
        for (int i = 0; i < 32; i++)
        {
            RunOnce(i);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            RunOnce(i);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);

        void RunOnce(int i)
        {
            if (RtpRtxPacketizer.TryPacketize(OriginalPacket, Mapping, (ushort)i, destination, out int written) != RtpRepairStatus.Success ||
                RtpRtxRepairer.TryRepair(destination.AsSpan(0, written), Mapping, back, out int restored) != RtpRepairStatus.Success ||
                restored != OriginalPacket.Length)
            {
                throw new InvalidOperationException("RTP RTX packetize/repair failed during allocation measurement.");
            }

            destination.AsSpan(0, written).CopyTo(inPlace);
            if (RtpRtxRepairer.TryRepairInPlace(inPlace.AsSpan(0, written), Mapping, out _, out int length, out _) != RtpRepairStatus.Success || length != OriginalPacket.Length)
            {
                throw new InvalidOperationException("RTP RTX in-place repair failed during allocation measurement.");
            }
        }
    }

    [Fact]
    public void NackReader_ExpandsPacketIdsAndBitmask()
    {
        RtcpNackEntry[] entries =
        [
            new() { PacketId = 100, LostPacketBitmask = 0b0000_0000_0000_0101 }
        ];
        var nack = new RtcpNackPacket
        {
            SenderSsrc = 1,
            MediaSsrc = 0xAABBCCDD,
            Entries = entries
        };
        var sink = new CollectingRepairRequestSink();

        bool accepted = RtpRepairRequestReader.TryWriteRequests(nack, sink);

        Assert.True(accepted);
        Assert.Equal(3, sink.Count);
        Assert.Equal(100, sink.Requests[0].SequenceNumber);
        Assert.Equal(101, sink.Requests[1].SequenceNumber);
        Assert.Equal(103, sink.Requests[2].SequenceNumber);
        Assert.All(sink.Requests[..sink.Count], request => Assert.Equal(0xAABBCCDDu, request.MediaSsrc));
    }

    [Fact]
    public void NackWriter_CoalescesRepairRequestsIntoEntries()
    {
        RtpRepairRequest[] requests =
        [
            new() { MediaSsrc = 0xAABBCCDD, SequenceNumber = 100 },
            new() { MediaSsrc = 0xAABBCCDD, SequenceNumber = 101 },
            new() { MediaSsrc = 0xAABBCCDD, SequenceNumber = 103 },
            new() { MediaSsrc = 0xAABBCCDD, SequenceNumber = 117 },
            new() { MediaSsrc = 0xAABBCCDD, SequenceNumber = 118 }
        ];
        RtcpNackEntry[] entries = new RtcpNackEntry[2];

        RtpRepairStatus status = RtpRepairRequestWriter.TryWriteNackEntries(
            0xAABBCCDD,
            requests,
            entries,
            out int entriesWritten);

        Assert.Equal(RtpRepairStatus.Success, status);
        Assert.Equal(2, entriesWritten);
        Assert.Equal(100, entries[0].PacketId);
        Assert.Equal(0b0000_0000_0000_0101, entries[0].LostPacketBitmask);
        Assert.Equal(117, entries[1].PacketId);
        Assert.Equal(0b0000_0000_0000_0001, entries[1].LostPacketBitmask);
    }

    [Fact]
    public void NackWriter_HandlesSequenceWrapAndDuplicates()
    {
        RtpRepairRequest[] requests =
        [
            new() { MediaSsrc = 0xAABBCCDD, SequenceNumber = 65534 },
            new() { MediaSsrc = 0xAABBCCDD, SequenceNumber = 65535 },
            new() { MediaSsrc = 0xAABBCCDD, SequenceNumber = 65535 },
            new() { MediaSsrc = 0xAABBCCDD, SequenceNumber = 0 }
        ];
        RtcpNackEntry[] entries = new RtcpNackEntry[1];

        RtpRepairStatus status = RtpRepairRequestWriter.TryWriteNackEntries(
            0xAABBCCDD,
            requests,
            entries,
            out int entriesWritten);

        Assert.Equal(RtpRepairStatus.Success, status);
        Assert.Equal(1, entriesWritten);
        Assert.Equal(65534, entries[0].PacketId);
        Assert.True(entries[0].Contains(65535));
        Assert.True(entries[0].Contains(0));
    }

    [Fact]
    public void NackWriter_ReturnsStatusForInvalidInputs()
    {
        RtpRepairRequest[] twoEntries =
        [
            new() { MediaSsrc = 0xAABBCCDD, SequenceNumber = 100 },
            new() { MediaSsrc = 0xAABBCCDD, SequenceNumber = 117 }
        ];
        RtpRepairRequest[] mismatchedSsrc =
        [
            new() { MediaSsrc = 0xAABBCCDD, SequenceNumber = 100 },
            new() { MediaSsrc = 0x11223344, SequenceNumber = 101 }
        ];
        RtpRepairRequest[] unsorted =
        [
            new() { MediaSsrc = 0xAABBCCDD, SequenceNumber = 100 },
            new() { MediaSsrc = 0xAABBCCDD, SequenceNumber = 99 }
        ];
        RtcpNackEntry[] oneEntry =
        [
            new() { PacketId = 0xEEEE, LostPacketBitmask = 0xFFFF }
        ];
        RtcpNackEntry[] twoEntryBuffer =
        [
            new() { PacketId = 0xEEEE, LostPacketBitmask = 0xFFFF },
            new() { PacketId = 0xDDDD, LostPacketBitmask = 0xAAAA }
        ];

        RtpRepairStatus destinationStatus = RtpRepairRequestWriter.TryWriteNackEntries(
            0xAABBCCDD,
            twoEntries,
            oneEntry,
            out int destinationEntriesWritten);
        RtpRepairStatus mappingStatus = RtpRepairRequestWriter.TryWriteNackEntries(
            0xAABBCCDD,
            mismatchedSsrc,
            twoEntryBuffer,
            out int mappingEntriesWritten);
        RtpRepairStatus unsortedStatus = RtpRepairRequestWriter.TryWriteNackEntries(
            0xAABBCCDD,
            unsorted,
            twoEntryBuffer,
            out int unsortedEntriesWritten);

        Assert.Equal(RtpRepairStatus.DestinationTooSmall, destinationStatus);
        Assert.Equal(0, destinationEntriesWritten);
        Assert.Equal(0xEEEE, oneEntry[0].PacketId);
        Assert.Equal(0xFFFF, oneEntry[0].LostPacketBitmask);
        Assert.Equal(RtpRepairStatus.MappingMismatch, mappingStatus);
        Assert.Equal(0, mappingEntriesWritten);
        Assert.Equal(0xEEEE, twoEntryBuffer[0].PacketId);
        Assert.Equal(0xFFFF, twoEntryBuffer[0].LostPacketBitmask);
        Assert.Equal(0xDDDD, twoEntryBuffer[1].PacketId);
        Assert.Equal(0xAAAA, twoEntryBuffer[1].LostPacketBitmask);
        Assert.Equal(RtpRepairStatus.InvalidPacket, unsortedStatus);
        Assert.Equal(0, unsortedEntriesWritten);
        Assert.Equal(0xEEEE, twoEntryBuffer[0].PacketId);
        Assert.Equal(0xFFFF, twoEntryBuffer[0].LostPacketBitmask);
        Assert.Equal(0xDDDD, twoEntryBuffer[1].PacketId);
        Assert.Equal(0xAAAA, twoEntryBuffer[1].LostPacketBitmask);
    }

    [Fact]
    public void NackWriter_ReportsMappingMismatchBeforeDestinationPressure()
    {
        RtpRepairRequest[] requests =
        [
            new() { MediaSsrc = 0x11223344, SequenceNumber = 100 }
        ];

        RtpRepairStatus status = RtpRepairRequestWriter.TryWriteNackEntries(
            0xAABBCCDD,
            requests,
            [],
            out int entriesWritten);

        Assert.Equal(RtpRepairStatus.MappingMismatch, status);
        Assert.Equal(0, entriesWritten);
    }



    [Fact]
    public void NackReader_DoesNotAllocate()
    {
        RtcpNackEntry[] entries =
        [
            new() { PacketId = 100, LostPacketBitmask = 0b0000_0000_0000_0101 }
        ];
        var nack = new RtcpNackPacket
        {
            SenderSsrc = 1,
            MediaSsrc = 0xAABBCCDD,
            Entries = entries
        };
        var sink = new CountingRepairRequestSink();

        for (int i = 0; i < 32; i++)
        {
            sink.Reset();
            if (!RtpRepairRequestReader.TryWriteRequests(nack, sink) || sink.Count != 3)
            {
                throw new InvalidOperationException("RTP repair request warmup failed.");
            }
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            sink.Reset();
            if (!RtpRepairRequestReader.TryWriteRequests(nack, sink) || sink.Count != 3)
            {
                throw new InvalidOperationException("RTP repair request expansion failed during allocation measurement.");
            }
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void NackWriter_DoesNotAllocate()
    {
        RtpRepairRequest[] requests =
        [
            new() { MediaSsrc = 0xAABBCCDD, SequenceNumber = 100 },
            new() { MediaSsrc = 0xAABBCCDD, SequenceNumber = 101 },
            new() { MediaSsrc = 0xAABBCCDD, SequenceNumber = 103 },
            new() { MediaSsrc = 0xAABBCCDD, SequenceNumber = 117 },
            new() { MediaSsrc = 0xAABBCCDD, SequenceNumber = 118 }
        ];
        RtcpNackEntry[] entries = new RtcpNackEntry[2];

        for (int i = 0; i < 32; i++)
        {
            if (RtpRepairRequestWriter.TryWriteNackEntries(0xAABBCCDD, requests, entries, out int entriesWritten) != RtpRepairStatus.Success ||
                entriesWritten != 2)
            {
                throw new InvalidOperationException("RTP repair request write warmup failed.");
            }
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            if (RtpRepairRequestWriter.TryWriteNackEntries(0xAABBCCDD, requests, entries, out int entriesWritten) != RtpRepairStatus.Success ||
                entriesWritten != 2)
            {
                throw new InvalidOperationException("RTP repair request write failed during allocation measurement.");
            }
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
    }

    private sealed class CollectingRepairRequestSink : IRtpRepairRequestSink
    {
        public RtpRepairRequest[] Requests { get; } = new RtpRepairRequest[16];

        public int Count { get; private set; }

        public bool TryWrite(in RtpRepairRequest request)
        {
            Requests[Count++] = request;
            return true;
        }
    }

    private sealed class CountingRepairRequestSink : IRtpRepairRequestSink
    {
        public int Count { get; private set; }

        public void Reset()
        {
            Count = 0;
        }

        public bool TryWrite(in RtpRepairRequest request)
        {
            Count++;
            return true;
        }
    }
}
