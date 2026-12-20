#nullable enable

using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Twcc;

namespace HPD.Media.Rtcp.Twcc.Tests.Vectors;

/// <summary>
/// Vectors for the span-driven feedback writer and the in-place reader, hand-built from the layout of
/// draft-holmer-rmcat-transport-wide-cc-extensions-01 section 3.1. The draft has no full-message example ("TODO: Add examples",
/// section 3.1.5), only chunk examples, so each vector here is a chunk example of the draft inside a header laid out by section 3.1,
/// with every field explained.
/// </summary>
public sealed class RtcpTwccFeedbackWriterTests
{
    private const uint Sender = 0x01020304;
    private const uint Media = 0xAABBCCDD;

    private static RtcpTwccFeedbackWriter Begin(byte[] destination, byte[] scratch, ushort baseSequence = 0x1000, uint reference = 0x000102, byte count = 7)
    {
        Assert.Equal(RtcpPacketStatus.Success, RtcpTwccFeedbackWriter.TryBegin(destination, scratch, Sender, Media, baseSequence, reference, count, out RtcpTwccFeedbackWriter writer));
        return writer;
    }

    [Fact]
    public void Write_DraftOneBitVectorExample_ProducesTheDraftChunk()
    {
        // Section 3.1.4 example 1: chunk 1|0|0 1 1 1 1 1 0 0 0 1 1 1 0 0 = 0x9F1C is
        // 1x not received, 5x received, 3x not received, 3x received, 2x not received (14 statuses, one-bit symbols).
        // The 8 received packets each carry a one-byte small delta of 0x04 (1 ms).
        byte[] destination = new byte[64];
        byte[] scratch = new byte[64];
        RtcpTwccFeedbackWriter writer = Begin(destination, scratch);
        bool[] received = [false, true, true, true, true, true, false, false, false, true, true, true, false, false];
        foreach (bool one in received)
        {
            Assert.Equal(RtcpTwccAddResult.Added, one ? writer.TryAddReceived(4) : writer.TryAddNotReceived());
        }

        Assert.Equal(RtcpPacketStatus.Success, writer.TryFinish(out int written));

        byte[] expected =
        [
            0x8F, 0xCD,             // V=2 P=0 FMT=15, PT=205
            0x00, 0x07,             // 8 words minus one: 5 header words, one chunk and 8 deltas (10 bytes) padded to 12 = 32 bytes
            0x01, 0x02, 0x03, 0x04, // SSRC of packet sender
            0xAA, 0xBB, 0xCC, 0xDD, // SSRC of media source
            0x10, 0x00,             // base sequence number
            0x00, 0x0E,             // packet status count: 14
            0x00, 0x01, 0x02,       // reference time: 0x000102 x 64 ms
            0x07,                   // feedback packet count
            0x9F, 0x1C,             // the one chunk
            0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04, // eight small deltas
            0x00, 0x00              // zero padding: 20 + 2 + 8 = 30 -> 32
        ];
        Assert.Equal(32, written);
        Assert.Equal(expected, destination[..written]);
    }

    [Fact]
    public void Write_DraftRunLengthExample_ProducesTheDraftChunk()
    {
        // Section 3.1.3 example 1: 0|00|0 0000 1101 1101 = 0x00DD is a run of the "packet not received" status of length 221.
        byte[] destination = new byte[64];
        RtcpTwccFeedbackWriter writer = Begin(destination, new byte[64]);
        for (int i = 0; i < 221; i++)
        {
            Assert.Equal(RtcpTwccAddResult.Added, writer.TryAddNotReceived());
        }

        Assert.Equal(RtcpPacketStatus.Success, writer.TryFinish(out int written));

        Assert.Equal(24, written);   // 20 + 2, padded
        Assert.Equal([0x00, 0xDD, 0x00, 0x00], destination.AsSpan(20, 4).ToArray());
        Assert.Equal([0x00, 0xDD], destination.AsSpan(14, 2).ToArray());     // packet status count 221
    }

    [Fact]
    public void Write_ARunOfSmallDeltas_UsesTheRunLengthChunkOfTheDraftForm()
    {
        // The form of section 3.1.3 example 2 with symbol 01 (received, small delta; the draft's own example shows the
        // reserved symbol 11): 0|01|0 0000 0001 1000 = 0x2018 is a run of 24 received packets. Each has a delta of 0x10.
        byte[] destination = new byte[64];
        RtcpTwccFeedbackWriter writer = Begin(destination, new byte[64]);
        for (int i = 0; i < 24; i++)
        {
            Assert.Equal(RtcpTwccAddResult.Added, writer.TryAddReceived(0x10));
        }

        Assert.Equal(RtcpPacketStatus.Success, writer.TryFinish(out int written));

        Assert.Equal(48, written);   // 20 + 2 + 24 deltas = 46, padded to 48
        Assert.Equal([0x20, 0x18], destination.AsSpan(20, 2).ToArray());
        Assert.All(destination.AsSpan(22, 24).ToArray(), static b => Assert.Equal(0x10, b));
    }

    [Fact]
    public void Write_AnyLargeDelta_ForcesTheTwoBitVector()
    {
        // Statuses: received small (delta 5), not received, received large (delta -20 = 0xFFEC), received small (delta 1).
        // Two-bit symbols 01 00 10 01 then three 00 padding symbols, with T=1 S=1: 11 01 00 10 01 00 00 00 = 0xD240... computed as
        // 1 1 | 01 00 10 01 00 00 00 -> bits 15..0 = 1101 0010 0100 0000 = 0xD240.
        byte[] destination = new byte[64];
        RtcpTwccFeedbackWriter writer = Begin(destination, new byte[64]);
        Assert.Equal(RtcpTwccAddResult.Added, writer.TryAddReceived(5));
        Assert.Equal(RtcpTwccAddResult.Added, writer.TryAddNotReceived());
        Assert.Equal(RtcpTwccAddResult.Added, writer.TryAddReceived(-20));
        Assert.Equal(RtcpTwccAddResult.Added, writer.TryAddReceived(1));
        Assert.Equal(RtcpPacketStatus.Success, writer.TryFinish(out int written));

        Assert.Equal(28, written);   // 20 + 2 + (1 + 2 + 1) = 26 -> 28
        Assert.Equal([0xD2, 0x40, 0x05, 0xFF, 0xEC, 0x01, 0x00, 0x00], destination.AsSpan(20, 8).ToArray());
    }

    [Fact]
    public void Write_ASmallDeltaRange_And_TheLargeDeltaBounds()
    {
        byte[] destination = new byte[64];
        RtcpTwccFeedbackWriter writer = Begin(destination, new byte[64]);

        Assert.Equal(RtcpTwccAddResult.Added, writer.TryAddReceived(255));      // 63.75 ms: the largest small delta
        Assert.Equal(RtcpTwccAddResult.Added, writer.TryAddReceived(256));      // 64 ms: large
        Assert.Equal(RtcpTwccAddResult.Added, writer.TryAddReceived(-1));       // negative: large
        Assert.Equal(RtcpTwccAddResult.Added, writer.TryAddReceived(32767));    // +8191.75 ms: the largest large delta
        Assert.Equal(RtcpTwccAddResult.Added, writer.TryAddReceived(-32768));   // -8192.0 ms: the smallest
        Assert.Equal(RtcpTwccAddResult.DeltaOutOfRange, writer.TryAddReceived(32768));
        Assert.Equal(RtcpTwccAddResult.DeltaOutOfRange, writer.TryAddReceived(-32769));
        Assert.Equal(5, writer.StatusCount);
    }

    [Fact]
    public void Write_TheSymbolOfEveryPacket_ParsesBackExactly_AcrossChunkBoundaries()
    {
        // 60 statuses chosen to cross every chunk kind: a long not-received run, a mixed small/large stretch, a run of small deltas.
        var expected = new List<(bool Received, int Delta)>();
        for (int i = 0; i < 20; i++)
        {
            expected.Add((false, 0));
        }

        for (int i = 0; i < 20; i++)
        {
            expected.Add(i % 3 == 0 ? (false, 0) : (true, i % 5 == 0 ? -(i * 3) : i));
        }

        for (int i = 0; i < 20; i++)
        {
            expected.Add((true, 7));
        }

        byte[] destination = new byte[400];
        RtcpTwccFeedbackWriter writer = Begin(destination, new byte[400]);
        foreach ((bool received, int delta) in expected)
        {
            Assert.Equal(RtcpTwccAddResult.Added, received ? writer.TryAddReceived(delta) : writer.TryAddNotReceived());
        }

        Assert.Equal(RtcpPacketStatus.Success, writer.TryFinish(out int written));

        Assert.Equal(RtcpPacketStatus.Success, RtcpTwccPacketReader.TryRead(destination.AsSpan(0, written), out RtcpTwccFeedbackView view));
        Assert.Equal(60, view.PacketStatusCount);
        int index = 0;
        foreach (RtcpTwccPacketStatus status in view)
        {
            (bool received, int delta) = expected[index++];
            Assert.Equal(received, status.Symbol != RtcpTwccPacketStatusSymbol.NotReceived);
            if (received)
            {
                Assert.Equal(delta, status.Delta250Microseconds);
                Assert.Equal(delta is >= 0 and <= 255 ? RtcpTwccPacketStatusSymbol.SmallDelta : RtcpTwccPacketStatusSymbol.LargeOrNegativeDelta, status.Symbol);
            }
        }

        Assert.Equal(60, index);
    }

    [Fact]
    public void Write_EndsThePacketAtTheSizeTheCallerChose_AndEveryPartParsesToTheSameStatuses()
    {
        // 3000 statuses with a fixed-seed pattern, written in packets of at most 1200 bytes: the caller starts a new packet on PacketFull.
        var random = new Random(20261220);
        var inputs = new List<(bool Received, int Delta)>();
        for (int i = 0; i < 3000; i++)
        {
            bool received = random.Next(4) != 0;
            inputs.Add((received, received ? random.Next(-300, 4000) : 0));
        }

        var outputs = new List<(bool Received, int Delta)>();
        byte[] destination = new byte[1200];
        byte[] scratch = new byte[1200];
        int index = 0;
        int packets = 0;
        while (index < inputs.Count)
        {
            RtcpTwccFeedbackWriter writer = Begin(destination, scratch, baseSequence: (ushort)index);
            while (index < inputs.Count)
            {
                (bool received, int delta) = inputs[index];
                RtcpTwccAddResult result = received ? writer.TryAddReceived(delta) : writer.TryAddNotReceived();
                if (result == RtcpTwccAddResult.PacketFull)
                {
                    break;
                }

                Assert.Equal(RtcpTwccAddResult.Added, result);
                index++;
            }

            Assert.Equal(RtcpPacketStatus.Success, writer.TryFinish(out int written));
            Assert.InRange(written, 24, 1200);
            Assert.Equal(0, written % 4);
            packets++;
            Assert.Equal(RtcpPacketStatus.Success, RtcpTwccPacketReader.TryRead(destination.AsSpan(0, written), out RtcpTwccFeedbackView view));
            foreach (RtcpTwccPacketStatus status in view)
            {
                bool received = status.Symbol != RtcpTwccPacketStatusSymbol.NotReceived;
                outputs.Add((received, received ? status.Delta250Microseconds : 0));
            }
        }

        Assert.True(packets >= 3, "3000 statuses with deltas do not fit three 1200-byte packets.");
        Assert.Equal(inputs, outputs);
    }

    [Fact]
    public void Write_AFullPacketLeavesRoomForItsOwnPaddingAndNeverExceedsTheDestination()
    {
        // A destination of 40 bytes: 20 header, 20 more. Large deltas cost a chunk's worth each, so it fills quickly.
        byte[] destination = new byte[40];
        RtcpTwccFeedbackWriter writer = Begin(destination, new byte[40]);
        int added = 0;
        while (writer.TryAddReceived(-100 - added) == RtcpTwccAddResult.Added)
        {
            added++;
        }

        Assert.True(added > 0);
        Assert.True(writer.Length <= 40);
        Assert.Equal(RtcpPacketStatus.Success, writer.TryFinish(out int written));
        Assert.True(written <= 40);
        Assert.Equal(RtcpPacketStatus.Success, RtcpTwccPacketReader.TryRead(destination.AsSpan(0, written), out RtcpTwccFeedbackView view));
        Assert.Equal(added, view.PacketStatusCount);
    }

    [Fact]
    public void Write_StopsAtTheStatusCountTheWireFieldHolds()
    {
        byte[] destination = new byte[200];
        RtcpTwccFeedbackWriter writer = Begin(destination, new byte[200]);
        for (int i = 0; i < ushort.MaxValue; i++)
        {
            Assert.Equal(RtcpTwccAddResult.Added, writer.TryAddNotReceived());
        }

        Assert.Equal(RtcpTwccAddResult.StatusCountExceeded, writer.TryAddNotReceived());
        Assert.Equal(RtcpPacketStatus.Success, writer.TryFinish(out int written));

        // 65535 = 8 runs of 8191 (65528) and one of 7: nine chunks.
        Assert.Equal(20 + 18 + 2, written);
        Assert.Equal(RtcpPacketStatus.Success, RtcpTwccPacketReader.TryRead(destination.AsSpan(0, written), out RtcpTwccFeedbackView view));
        Assert.Equal(ushort.MaxValue, view.PacketStatusCount);
        int seen = 0;
        foreach (RtcpTwccPacketStatus _ in view)
        {
            seen++;
        }

        Assert.Equal(ushort.MaxValue, seen);
    }

    [Fact]
    public void Write_RefusesAnEmptyPacket_AReferenceAbove24Bits_AndTinyStorage()
    {
        byte[] destination = new byte[64];
        RtcpTwccFeedbackWriter writer = Begin(destination, new byte[64]);
        Assert.Equal(RtcpPacketStatus.InvalidPacket, writer.TryFinish(out _));

        Assert.Equal(RtcpPacketStatus.InvalidPacket, RtcpTwccFeedbackWriter.TryBegin(destination, new byte[64], 1, 2, 3, 0x0100_0000, 4, out _));
        Assert.Equal(RtcpPacketStatus.DestinationTooSmall, RtcpTwccFeedbackWriter.TryBegin(new byte[23], new byte[23], 1, 2, 3, 4, 5, out _));
        Assert.Equal(RtcpPacketStatus.InvalidPacket, RtcpTwccFeedbackWriter.TryBegin(destination, new byte[10], 1, 2, 3, 4, 5, out _));
    }

    [Fact]
    public void Read_TheDraftTwoBitVectorExampleWithTheReservedSymbol_IsRefused()
    {
        // Section 3.1.4 example 2 is 1|1|00 11 01 01 01 00 00 and uses symbol 11, which section 3.1.1 calls reserved. HPD never writes
        // it and refuses a packet that carries it, as libwebrtc does: this is the draft's own conflict (design departure).
        byte[] packet =
        [
            0x8F, 0xCD, 0x00, 0x06,
            0x01, 0x02, 0x03, 0x04, 0xAA, 0xBB, 0xCC, 0xDD,
            0x10, 0x00, 0x00, 0x07,   // 7 statuses
            0x00, 0x00, 0x00, 0x00,
            0xCD, 0x50,               // the draft's chunk: 11 | 00 11 01 01 01 00 00 -> 1100 1101 0101 0000 = 0xCD50
            0x01, 0x01, 0x01, 0x00    // three deltas (for the 3 'received' of example 2) and padding
        ];

        Assert.Equal(RtcpPacketStatus.InvalidPacket, RtcpTwccPacketReader.TryRead(packet, out _));
    }

    [Fact]
    public void Read_ReferenceTimeIsASignedTwentyFourBitInteger()
    {
        byte[] destination = new byte[64];
        RtcpTwccFeedbackWriter writer = Begin(destination, new byte[64], reference: 0x00FFFFFF);
        Assert.Equal(RtcpTwccAddResult.Added, writer.TryAddReceived(1));
        Assert.Equal(RtcpPacketStatus.Success, writer.TryFinish(out int written));

        Assert.Equal(RtcpPacketStatus.Success, RtcpTwccPacketReader.TryRead(destination.AsSpan(0, written), out RtcpTwccFeedbackView view));

        Assert.Equal(0x00FFFFFFu, view.ReferenceTime64Milliseconds);
        Assert.Equal(-1, view.SignedReferenceTime64Milliseconds);
        Assert.Equal((byte)7, view.FeedbackPacketCount);
        Assert.Equal(Media, view.MediaSsrc);
        Assert.Equal(Sender, view.SenderSsrc);
    }

    [Fact]
    public void Read_RejectsATruncatedOrMisleadingPacket()
    {
        byte[] destination = new byte[64];
        RtcpTwccFeedbackWriter writer = Begin(destination, new byte[64]);
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(RtcpTwccAddResult.Added, writer.TryAddReceived(3));
        }

        Assert.Equal(RtcpPacketStatus.Success, writer.TryFinish(out int written));
        byte[] good = destination[..written];

        byte[] shortDeltas = [.. good];
        shortDeltas[15] = 0x08;            // claims 8 statuses: the chunks cover 4 and the run is 4
        byte[] nonZeroPadding = [.. good];
        nonZeroPadding[^1] = 1;
        byte[] wrongType = [.. good];
        wrongType[0] = 0x81;               // FMT 1: a NACK

        Assert.Equal(RtcpPacketStatus.InvalidPacket, RtcpTwccPacketReader.TryRead(shortDeltas, out _));
        Assert.Equal(RtcpPacketStatus.InvalidPacket, RtcpTwccPacketReader.TryRead(nonZeroPadding, out _));
        Assert.Equal(RtcpPacketStatus.UnsupportedPacketType, RtcpTwccPacketReader.TryRead(wrongType, out _));
        Assert.Equal(RtcpPacketStatus.InvalidPacket, RtcpTwccPacketReader.TryRead(good.AsSpan(0, 18), out _));
    }
}
