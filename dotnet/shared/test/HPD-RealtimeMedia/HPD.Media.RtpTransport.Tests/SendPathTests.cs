#nullable enable

using System.Buffers.Binary;
using HPD.Media.Transport;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>The send path (design section 3.3): the sender owns the header, the sequence numbers, and the order.</summary>
public sealed class SendPathTests
{
    [Fact]
    public async Task Send_WritesTheHeaderFromThePayload_AndTheEgressWriterAddsTheNegotiatedExtensions()
    {
        await using TransportKit kit = TransportKit.Create();

        await kit.SendAsync(timestamp: 960, marker: true, level: new RtpAudioLevel(30, voice: true));
        byte[] packet = (await kit.Path.WaitForSentAsync(1))[0];

        Assert.True(RtpWire.TryParse(packet, out RtpWireView view));
        Assert.Equal(111, view.PayloadType);
        Assert.True(view.Marker);
        Assert.Equal(960u, view.Timestamp);
        Assert.Equal(Wire.LocalSsrc, view.Ssrc);
        Assert.Equal(20, view.PayloadLength);
        Assert.All(packet.AsSpan(view.PayloadOffset, view.PayloadLength).ToArray(), static b => Assert.Equal(0x5A, b));
        RtpReceivedExtensions read = RtpHeaderExtensionReader.Read(kit.Transport.ExtensionMap, packet, view);
        Assert.Equal(30, read.AudioLevel.Level);
        Assert.True(read.AudioLevel.Voice);
        Assert.Equal(Wire.Ascii("0"), read.Mid.ToArray());
    }

    [Fact]
    public async Task Send_OwnsTheSequenceNumbers_OnePerPacketPerSsrc_AcrossTheRollover()
    {
        await using TransportKit kit = TransportKit.Create();
        RtpSender second = kit.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = 0x33333333 });
        kit.Transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = Codecs.Standard(),
            Senders =
            [
                new RtpSenderParameters { Sender = kit.Sender, Codec = Codecs.Opus(), Mid = "0" },
                new RtpSenderParameters { Sender = second, Codec = Codecs.Opus(), Mid = "1" }
            ],
            Receivers = [new RtpReceiverParameters { Receiver = kit.Receiver, Codecs = [Codecs.Opus()], Mid = "0" }]
        });
        kit.Sender.SetNextSequenceNumberForTesting(0xFFFD);
        second.SetNextSequenceNumberForTesting(0x0100);

        for (uint i = 0; i < 6; i++)
        {
            await kit.SendAsync(i * 960);
        }

        second.Send(0, new RtpOutgoingPayload { Payload = new byte[10], Timestamp = 5 });
        IReadOnlyList<byte[]> sent = await kit.Path.WaitForSentAsync(7);

        ushort[] first = [.. sent.Where(p => Wire.Ssrc(p) == Wire.LocalSsrc).Select(Wire.Sequence)];
        Assert.Equal([0xFFFD, 0xFFFE, 0xFFFF, 0x0000, 0x0001, 0x0002], first);
        Assert.Equal([0x0100], sent.Where(p => Wire.Ssrc(p) == 0x33333333).Select(Wire.Sequence).ToArray());
    }

    [Fact]
    public async Task Send_StartsAtARandomSequenceNumber_AndAnEachSenderHasItsOwn()
    {
        var starts = new HashSet<ushort>();
        for (int i = 0; i < 6; i++)
        {
            await using TransportKit kit = TransportKit.Create();
            await kit.SendAsync(0);
            starts.Add(Wire.Sequence((await kit.Path.WaitForSentAsync(1))[0]));
        }

        Assert.True(starts.Count > 1, "The initial sequence number must not be a constant.");
    }

    [Fact]
    public async Task Send_ReleasesPacketsInTheOrderTheyWereWritten()
    {
        await using TransportKit kit = TransportKit.Create();

        for (uint i = 0; i < 50; i++)
        {
            await kit.SendAsync(i);
        }

        IReadOnlyList<byte[]> sent = await kit.Path.WaitForSentAsync(50);
        Assert.Equal(Enumerable.Range(0, 50).Select(static i => (uint)i), sent.Select(Wire.Timestamp));
        for (int i = 1; i < 50; i++)
        {
            Assert.Equal((ushort)(Wire.Sequence(sent[i - 1]) + 1), Wire.Sequence(sent[i]));
        }
    }

    [Fact]
    public async Task Send_UsesTheNegotiatedAuxiliaryPayloadTypeOnTheSameSsrcAndSequenceSpace()
    {
        await using TransportKit kit = TransportKit.Create();

        await kit.SendAsync(0);
        await kit.SendAsync(160, length: 4, payloadType: 101);
        await kit.SendAsync(960);
        IReadOnlyList<byte[]> sent = await kit.Path.WaitForSentAsync(3);

        Assert.Equal([111, 101, 111], sent.Select(static p => p[1] & 0x7F).Select(static v => (int)v));
        Assert.Equal((ushort)(Wire.Sequence(sent[0]) + 1), Wire.Sequence(sent[1]));
        Assert.Equal((ushort)(Wire.Sequence(sent[0]) + 2), Wire.Sequence(sent[2]));
        await Assert.ThrowsAsync<ArgumentException>(() => kit.SendAsync(0, payloadType: 99));
    }

    [Fact]
    public async Task Send_ThrowsBeforeNegotiation_AndRefusesRetransmissionAndVideoPriority()
    {
        await using TransportKit kit = TransportKit.Create(negotiate: false);

        await Assert.ThrowsAsync<InvalidOperationException>(() => kit.SendAsync(0));
        kit.Transport.Apply(TransportKit.Parameters(kit.Sender, kit.Receiver));
        await Assert.ThrowsAsync<ArgumentException>(() => kit.SendAsync(0, priority: RtpPacketPriority.Retransmission));
        await Assert.ThrowsAsync<ArgumentException>(() => kit.SendAsync(0, priority: RtpPacketPriority.Video));
        await Assert.ThrowsAsync<ArgumentException>(() => kit.SendAsync(0, priority: (RtpPacketPriority)9));
    }

    [Fact]
    public async Task Send_ThrowsForAPayloadLargerThanMaxPayloadSize_AndTakesOneExactlyThatLarge()
    {
        await using TransportKit kit = TransportKit.Create();
        int max = kit.Sender.MaxPayloadSize;

        await kit.SendAsync(0, length: max);
        await Assert.ThrowsAsync<ArgumentException>(() => kit.SendAsync(0, length: max + 1));
        byte[] packet = (await kit.Path.WaitForSentAsync(1))[0];

        Assert.True(packet.Length <= kit.Transport.MaxPacketSize);
    }

    [Fact]
    public async Task MaxPayloadSize_IsMaxPacketSizeMinusHeaderExtensionBlockAndSrtpTag()
    {
        (RtpKeying left, _) = Keys.Pair();
        await using TransportKit plain = TransportKit.Create();
        await using TransportKit srtp = TransportKit.Create(left);
        await using TransportKit noExtensions = TransportKit.Create(extensions: false, mid: null);

        // 1200 - 12 (RTP header) - 8 (block header 4, audio level 2 and mid 2 padded to 4) = 1180; SRTP HMAC-SHA1-80 adds 10.
        Assert.Equal(1200, plain.Transport.MaxPacketSize);
        Assert.Equal(1180, plain.Sender.MaxPayloadSize);
        Assert.Equal(1170, srtp.Sender.MaxPayloadSize);
        Assert.Equal(1188, noExtensions.Sender.MaxPayloadSize);
    }

    [Fact]
    public async Task MaxPayloadSize_UsesThePendingExpansion_WhileKeysArePending_AndTheRealOneAfter()
    {
        var path = new FakePath();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions { Path = path, ReadPath = false, TimeProvider = time });
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio });
        transport.Apply(new RtpTransportParameters { Senders = [new RtpSenderParameters { Sender = sender, Codec = Codecs.Opus() }] });

        Assert.Equal(0, transport.KeyingGeneration);
        Assert.Equal(1200 - 12 - 16, sender.MaxPayloadSize);

        (RtpKeying keying, _) = Keys.Pair();
        await transport.UpdateKeyingAsync(keying);

        Assert.Equal(1, transport.KeyingGeneration);
        Assert.Equal(1200 - 12 - 10, sender.MaxPayloadSize);
    }

    [Fact]
    public async Task Send_BeforeKeysExist_IsSuppressedAndCounted_ThenSendsOnceKeyed()
    {
        var path = new FakePath();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions { Path = path, ReadPath = false, TimeProvider = time });
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio });
        transport.Apply(new RtpTransportParameters { Senders = [new RtpSenderParameters { Sender = sender, Codec = Codecs.Opus() }] });

        Assert.Equal(RtpSendResult.Suppressed, sender.Send(0, new RtpOutgoingPayload { Payload = new byte[10], Timestamp = 1 }));
        (RtpKeying keying, _) = Keys.Pair();
        await transport.UpdateKeyingAsync(keying);
        Assert.Equal(RtpSendResult.Queued, sender.Send(0, new RtpOutgoingPayload { Payload = new byte[10], Timestamp = 2 }));
        IReadOnlyList<byte[]> sent = await path.WaitForSentAsync(1);

        Assert.Single(sent);
        Assert.Equal(1, sender.GetStatistics(0).PacketsSuppressed);
        Assert.Equal(1u, sender.GetStatistics(0).PacketCount);
    }

    [Fact]
    public async Task Send_ProtectsWithSrtp_AndThePeerReadsTheOriginal()
    {
        await using LoopbackPair pair = LoopbackPair.Create();

        await pair.Left.SendAsync(480, marker: true, level: new RtpAudioLevel(12, voice: true));
        using RtpIncomingPacket packet = (await pair.Right.Receiver.ReadAsync(new CancellationTokenSource(10000).Token))!.Value;

        Assert.Equal(480u, packet.Header.Timestamp);
        Assert.True(packet.Header.Marker);
        Assert.Equal(Wire.LocalSsrc, packet.Header.Ssrc);
        Assert.Equal(20, packet.Payload.Length);
        Assert.All(packet.Payload.ToArray(), static b => Assert.Equal(0x5A, b));
        Assert.Equal(12, packet.Extensions.AudioLevel.Level);
        Assert.True(packet.Extensions.AudioLevel.Voice);
        Assert.NotEqual(new byte[20], pair.Left.Path.Sent[0].AsSpan(^20).ToArray());
    }

    [Fact]
    public async Task Send_WhenTheEncodingIsInactiveOrTheDirectionDoesNotSend_SuppressesWithoutTakingSequenceNumbers()
    {
        await using TransportKit kit = TransportKit.Create();
        await kit.SendAsync(0);
        RtpSendParameters parameters = kit.Sender.GetParameters();
        kit.Sender.SetParameters(parameters with { Encodings = [parameters.Encodings[0] with { Active = false }] });

        await kit.SendAsync(960);
        await kit.SendAsync(1920);
        parameters = kit.Sender.GetParameters();
        kit.Sender.SetParameters(parameters with { Encodings = [parameters.Encodings[0] with { Active = true }] });
        await kit.SendAsync(2880);
        IReadOnlyList<byte[]> sent = await kit.Path.WaitForSentAsync(2);

        Assert.Equal(2, sent.Count);
        Assert.Equal((ushort)(Wire.Sequence(sent[0]) + 1), Wire.Sequence(sent[1]));
        Assert.Equal(2, kit.Sender.GetStatistics(0).PacketsSuppressed);

        kit.Transport.Apply(new RtpTransportParameters
        {
            Senders = [new RtpSenderParameters { Sender = kit.Sender, Codec = Codecs.Opus(), CanSend = false }]
        });
        await kit.SendAsync(3840);
        Assert.Equal(3, kit.Sender.GetStatistics(0).PacketsSuppressed);
    }

    [Fact]
    public async Task ReplaceSsrc_StartsANewStream_AndTheOldOneEndsWithABye()
    {
        await using TransportKit kit = TransportKit.Create();
        await kit.SendAsync(0);
        await kit.Path.WaitForSentAsync(1);

        uint replacement = kit.Sender.ReplaceSsrc(0, 0x44444444);
        await kit.SendAsync(960);
        IReadOnlyList<byte[]> sent = await kit.Path.WaitForSentAsync(3);

        Assert.Equal(0x44444444u, replacement);
        Assert.Equal(0x44444444u, kit.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault());
        Assert.Equal(1u, kit.Sender.GetStatistics(0).PacketCount);
        Assert.Equal(0x44444444u, Wire.Ssrc(sent.Last(static p => !Wire.IsRtcp(p))));
        byte[] bye = sent.First(static p => Wire.IsRtcp(p));
        Assert.Contains(sent, p => Wire.IsRtcp(p) && ContainsByeFor(p, Wire.LocalSsrc));
        Assert.NotEmpty(bye);
    }

    [Fact]
    public async Task ReplaceSsrc_RefusesAnSsrcAnotherSenderUses()
    {
        await using TransportKit kit = TransportKit.Create();
        RtpSender other = kit.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = 0x55555555 });

        Assert.Throws<ArgumentException>(() => other.ReplaceSsrc(0, Wire.LocalSsrc));
        Assert.Throws<ArgumentException>(() => kit.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = Wire.LocalSsrc }));
    }

    [Fact]
    public async Task Apply_OfAnotherClockRateAfterSending_StartsANewStream_AndTheOldOneEndsWithABye()
    {
        await using TransportKit kit = TransportKit.Create();
        var pcmu = new RtpTransportParameters { Senders = [new RtpSenderParameters { Sender = kit.Sender, Codec = Codecs.Pcmu() }] };
        await kit.SendAsync(0);
        await kit.Path.WaitForSentAsync(1);

        kit.Transport.Apply(pcmu);
        uint replacement = kit.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault();
        await kit.SendAsync(160);
        IReadOnlyList<byte[]> sent = await kit.Path.WaitForSentAsync(3);

        Assert.NotEqual(Wire.LocalSsrc, replacement);
        Assert.Equal(0, kit.Sender.GetParameters().Codec!.PayloadType);
        Assert.Equal(1u, kit.Sender.GetStatistics(0).PacketCount);
        Assert.Equal(replacement, Wire.Ssrc(sent.Last(static p => !Wire.IsRtcp(p))));
        Assert.Contains(sent, p => Wire.IsRtcp(p) && ContainsByeFor(p, Wire.LocalSsrc));

        // The same clock rate again keeps the stream.
        kit.Transport.Apply(pcmu);
        Assert.Equal(replacement, kit.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault());
    }

    [Fact]
    public async Task RemoveSender_SendsAByeForItsSsrc_AndItsSendsThrow()
    {
        await using TransportKit kit = TransportKit.Create();
        await kit.SendAsync(0);
        await kit.Path.WaitForSentAsync(1);                                        // a removal discards what is still queued

        Assert.True(kit.Transport.RemoveSender(kit.Sender));
        IReadOnlyList<byte[]> sent = await kit.Path.WaitForSentAsync(2);

        Assert.Contains(sent, p => Wire.IsRtcp(p) && ContainsByeFor(p, Wire.LocalSsrc));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => kit.SendAsync(1));
        Assert.False(kit.Transport.RemoveSender(kit.Sender));
        Assert.Empty(kit.Transport.Senders);
    }

    [Fact]
    public async Task Transport_HoldsAtMostTheDocumentedNumberOfSendersAndReceivers()
    {
        await using TransportKit kit = TransportKit.Create();
        for (int i = 1; i < RtpTransportLimits.MaxSendersAndReceivers; i++)
        {
            kit.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio });
            kit.Transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        }

        Assert.Equal(64, RtpTransportLimits.MaxSendersAndReceivers);
        Assert.Throws<InvalidOperationException>(() => kit.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio }));
        Assert.Throws<InvalidOperationException>(() => kit.Transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio }));
    }

    internal static bool ContainsByeFor(byte[] compound, uint ssrc)
    {
        int cursor = 0;
        while (cursor + 4 <= compound.Length)
        {
            int length = (BinaryPrimitives.ReadUInt16BigEndian(compound.AsSpan(cursor + 2)) + 1) * 4;
            if (compound[cursor + 1] == 203)
            {
                int count = compound[cursor] & 0x1F;
                for (int i = 0; i < count; i++)
                {
                    if (BinaryPrimitives.ReadUInt32BigEndian(compound.AsSpan(cursor + 4 + (i * 4))) == ssrc)
                    {
                        return true;
                    }
                }
            }

            cursor += length;
        }

        return false;
    }

    /// <summary>
    /// Waits until the path holds the one packet queued (<c>FakePath.SendGate</c>). A packet that only left the pacer has no number yet.
    /// </summary>
    internal static Task WaitUntilHeldAsync(TransportKit kit, RtpPacketPriority priority) =>
        WaitUntilAsync(() => kit.Transport.Pacer.QueuedPackets(priority) == 0 && kit.Path.IsHolding);

    internal static async Task WaitUntilAsync(Func<bool> condition, int timeoutMilliseconds = 10000)
    {
        using var timeout = new CancellationTokenSource(timeoutMilliseconds);
        while (!condition())
        {
            await Task.Delay(2, timeout.Token);
        }
    }
}
