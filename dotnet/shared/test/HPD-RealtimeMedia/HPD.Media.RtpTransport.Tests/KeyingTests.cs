#nullable enable

using HPD.Media.Srtp;
using HPD.Media.Transport;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>SRTP keying, SDES rekeying, the early-media queue, key lifetimes, and the SRTP contexts (design section 3.7).</summary>
public sealed class KeyingTests
{
    private static byte[] ProtectRtp(RtpKeying keys, uint ssrc, ushort seq, IPacketProtector? protector = null)
    {
        protector ??= keys.Factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, ssrc);
        byte[] packet = new byte[Wire.Rtp(ssrc, seq, seq * 960u).Length + 32];
        Wire.Rtp(ssrc, seq, seq * 960u).CopyTo(packet, 0);
        Assert.Equal(PacketProtectionStatus.Success, protector.Protect(packet, 32, out int length));
        return packet[..length];
    }

    [Fact]
    public async Task SdesKeying_RoundTripsInBothDirections_WithOneCnameAndNoRejects()
    {
        await using LoopbackPair pair = LoopbackPair.Create();
        for (uint i = 0; i < 5; i++)
        {
            await pair.Left.SendAsync(i * 960);
            await pair.Right.SendAsync(i * 960);
        }

        await SendPathTests.WaitUntilAsync(() => pair.Left.Receiver.Statistics.PacketsReceived == 5 && pair.Right.Receiver.Statistics.PacketsReceived == 5);

        Assert.Equal(0, pair.Left.Transport.Statistics.RejectedSrtpPackets);
        Assert.Equal(0, pair.Right.Transport.Statistics.RejectedSrtpPackets);
        Assert.Equal(5, pair.Left.Transport.Statistics.ReceivedRtpPackets);
    }

    [Fact]
    public void SdesKeying_RefusesMaterialItCannotUse()
    {
        var material = new SrtpProtectionMaterial
        {
            Profile = SrtpProtectionProfile.Aes128CmHmacSha1_80,
            OutboundMasterKey = new byte[16],
            OutboundMasterSalt = new byte[14],
            InboundMasterKey = new byte[16],
            InboundMasterSalt = new byte[14]
        };

        Assert.Throws<ArgumentException>(() => RtpKeying.Sdes(material with { OutboundMasterKey = new byte[5] }));
        Assert.Throws<ArgumentException>(() => RtpKeying.Sdes(material, new SrtpPacketProtectionOptions { ReplayWindowSize = 1025 }));
        Assert.Throws<ArgumentException>(() => RtpKeying.Sdes(material, new SrtpPacketProtectionOptions { ReplayWindowSize = 0 }));
        Assert.Throws<ArgumentException>(() => RtpKeying.Sdes(material with { OutboundKeyLifetime = 0 }));
        Assert.NotNull(RtpKeying.Sdes(material, new SrtpPacketProtectionOptions { ReplayWindowSize = 1024 }));
        Assert.Throws<ArgumentNullException>(() => RtpKeying.Srtp(null!));
        Assert.False(RtpKeying.None.Protects);
        Assert.True(RtpKeying.Srtp(RtpKeying.Sdes(material).Factory).Protects);
    }

    [Fact]
    public async Task ReplayWindow_OfThePeerKeying_DecidesHowLateAPacketMayArrive()
    {
        // RFC 3711 section 3.3.2: 64 packets is the minimum window; the keying passes the larger one the stream needs.
        foreach ((int window, bool accepted) in new[] { (64, false), (1024, true) })
        {
            (RtpKeying left, RtpKeying right) = Keys.Pair(window);
            await using TransportKit receiving = TransportKit.Create(right, ssrc: Wire.PeerSsrc);
            receiving.Transport.Apply(TransportKit.Parameters(receiving.Sender, receiving.Receiver, peerSsrc: Wire.LocalSsrc));
            IPacketProtector sending = left.Factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Wire.LocalSsrc);
            byte[][] packets = [.. Enumerable.Range(0, 1101).Select(i => ProtectRtp(left, Wire.LocalSsrc, (ushort)(1000 + i), sending))];

            foreach (int index in Enumerable.Range(1, 1100).Where(static i => i != 100))
            {
                receiving.Process(packets[index]);
            }

            long rejectedBefore = receiving.Transport.Statistics.RejectedSrtpPackets;
            receiving.Process(packets[100]);                   // 1000 packets behind the newest

            Assert.Equal(accepted ? 0 : 1, receiving.Transport.Statistics.RejectedSrtpPackets - rejectedBefore);
        }
    }

    [Fact]
    public async Task ReplayWindowOf1024_FromADtlsStyleFactory_IsAcceptedThroughSrtpKeying()
    {
        var material = new SrtpProtectionMaterial
        {
            Profile = SrtpProtectionProfile.AeadAes128Gcm,
            OutboundMasterKey = new byte[16],
            OutboundMasterSalt = new byte[12],
            InboundMasterKey = new byte[16],
            InboundMasterSalt = new byte[12]
        };
        IPacketProtectorFactory factory = new SrtpPacketProtectorFactoryBuilder().Create(material, new SrtpPacketProtectionOptions { ReplayWindowSize = 1024 });
        await using TransportKit kit = TransportKit.Create(RtpKeying.Srtp(factory));

        await kit.SendAsync(0);
        byte[] packet = (await kit.Path.WaitForSentAsync(1))[0];

        Assert.Equal(1200 - 12 - 16 - 8, kit.Sender.MaxPayloadSize + 0);
        Assert.Equal(12 + 8 + 20 + 16, packet.Length);
    }

    [Fact]
    public async Task Rekey_AcceptsTheOldKeysForTheGracePeriod_ThenOnlyTheNewOnes()
    {
        (RtpKeying oldLeft, RtpKeying oldRight) = Keys.Pair();
        (RtpKeying newLeft, RtpKeying newRight) = Keys.SecondPair();
        await using TransportKit receiving = TransportKit.Create(oldRight, ssrc: Wire.PeerSsrc);
        receiving.Transport.Apply(TransportKit.Parameters(receiving.Sender, receiving.Receiver, peerSsrc: Wire.LocalSsrc));
        IPacketProtector oldSender = oldLeft.Factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Wire.LocalSsrc);
        IPacketProtector newSender = newLeft.Factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Wire.LocalSsrc);

        receiving.Process(ProtectRtp(oldLeft, Wire.LocalSsrc, 1, oldSender));
        await receiving.Transport.UpdateKeyingAsync(newRight);
        Assert.Equal(2, receiving.Transport.KeyingGeneration);
        receiving.Process(ProtectRtp(oldLeft, Wire.LocalSsrc, 2, oldSender));         // still the old key, inside the 2 s grace
        Assert.Equal(2, receiving.Receiver.Statistics.PacketsReceived);

        receiving.Process(ProtectRtp(newLeft, Wire.LocalSsrc, 3, newSender));         // the first packet with the new key ends the grace for the SSRC
        Assert.Equal(3, receiving.Receiver.Statistics.PacketsReceived);
        receiving.Process(ProtectRtp(oldLeft, Wire.LocalSsrc, 4, oldSender));
        Assert.Equal(3, receiving.Receiver.Statistics.PacketsReceived);
        Assert.Equal(1, receiving.Transport.Statistics.RejectedSrtpPackets);
    }

    [Fact]
    public async Task Rekey_TheGraceEndsAfterTwoSeconds_EvenWithoutANewKeyPacket()
    {
        (RtpKeying oldLeft, RtpKeying oldRight) = Keys.Pair();
        (_, RtpKeying newRight) = Keys.SecondPair();
        await using TransportKit receiving = TransportKit.Create(oldRight, ssrc: Wire.PeerSsrc);
        receiving.Transport.Apply(TransportKit.Parameters(receiving.Sender, receiving.Receiver, peerSsrc: Wire.LocalSsrc));
        IPacketProtector oldSender = oldLeft.Factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Wire.LocalSsrc);
        receiving.Process(ProtectRtp(oldLeft, Wire.LocalSsrc, 1, oldSender));
        await receiving.Transport.UpdateKeyingAsync(newRight);

        receiving.Time.Advance(TimeSpan.FromSeconds(1.9));
        receiving.Process(ProtectRtp(oldLeft, Wire.LocalSsrc, 2, oldSender));
        Assert.Equal(2, receiving.Receiver.Statistics.PacketsReceived);
        receiving.Time.Advance(TimeSpan.FromSeconds(0.2));
        receiving.Process(ProtectRtp(oldLeft, Wire.LocalSsrc, 3, oldSender));

        Assert.Equal(2, receiving.Receiver.Statistics.PacketsReceived);
        Assert.Equal(TimeSpan.FromSeconds(2), RtpTransportLimits.RekeyGrace);
    }

    [Fact]
    public async Task Rekey_OutboundPacketsUseTheNewKeysFromTheNextOne_AndKeepSsrcAndSequence()
    {
        (RtpKeying oldLeft, RtpKeying oldRight) = Keys.Pair();
        (RtpKeying newLeft, RtpKeying newRight) = Keys.SecondPair();
        await using TransportKit sending = TransportKit.Create(oldLeft);
        await using TransportKit receiving = TransportKit.Create(oldRight, ssrc: Wire.PeerSsrc);
        receiving.Transport.Apply(TransportKit.Parameters(receiving.Sender, receiving.Receiver, peerSsrc: Wire.LocalSsrc));
        await sending.SendAsync(0);
        byte[] first = (await sending.Path.WaitForSentAsync(1))[0];
        receiving.Process(first);

        await sending.Transport.UpdateKeyingAsync(newLeft);
        await receiving.Transport.UpdateKeyingAsync(newRight);
        await sending.SendAsync(960);
        byte[] second = (await sending.Path.WaitForSentAsync(2))[1];
        receiving.Process(second);

        Assert.Equal(2, receiving.Receiver.Statistics.PacketsReceived);
        using RtpIncomingPacket packet = (await receiving.Receiver.ReadAsync(new CancellationTokenSource(5000).Token))!.Value;
        Assert.Equal(Wire.LocalSsrc, packet.Header.Ssrc);
        Assert.Equal((ushort)(Wire.Sequence(first) + 1), Wire.Sequence(second));
        Assert.Equal(2, sending.Transport.KeyingGeneration);
    }

    [Fact]
    public async Task EarlyMedia_IsHeldUntilTheFirstKeying_ThenReplayedInOrder()
    {
        var path = new FakePath();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions { Path = path, ReadPath = false, TimeProvider = time });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        transport.Apply(new RtpTransportParameters { Receivers = [new RtpReceiverParameters { Receiver = receiver, Codecs = [Codecs.Opus()], RemoteSources = [new RtpRemoteSource(Wire.LocalSsrc)] }] });
        IPacketProtector peer = left.Factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Wire.LocalSsrc);
        for (ushort seq = 1; seq <= 3; seq++)
        {
            byte[] packet = ProtectRtp(left, Wire.LocalSsrc, seq, peer);
            transport.ProcessDatagram(packet, packet.Length);
        }

        Assert.Equal(0, receiver.Statistics.PacketsReceived);
        Assert.Equal(0, transport.KeyingGeneration);

        await transport.UpdateKeyingAsync(right);

        Assert.Equal(3, receiver.Statistics.PacketsReceived);
        var order = new List<ushort>();
        for (int i = 0; i < 3; i++)
        {
            using RtpIncomingPacket packet = (await receiver.ReadAsync(new CancellationTokenSource(5000).Token))!.Value;
            order.Add(packet.Header.SequenceNumber);
        }

        Assert.Equal([1, 2, 3], order);
    }

    [Fact]
    public async Task EarlyMedia_IsBounded_AndTheOverflowIsCounted()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        (RtpKeying left, _) = Keys.Pair();
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions { Path = new FakePath(), ReadPath = false, TimeProvider = time, EarlyMediaCapacity = 2 });
        IPacketProtector peer = left.Factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Wire.LocalSsrc);

        for (ushort seq = 1; seq <= 5; seq++)
        {
            byte[] packet = ProtectRtp(left, Wire.LocalSsrc, seq, peer);
            transport.ProcessDatagram(packet, packet.Length);
        }

        Assert.Equal(3, transport.Statistics.EarlyMediaDropped);
    }

    [Fact]
    public async Task AKeyThatReachesItsLifetime_RaisesTheKeyExpiredAlertOnce_UntilNewKeysArrive()
    {
        var alerts = new List<RtpTransportAlert>();
        (RtpKeying left, _) = Keys.Pair(leftOutboundLifetime: 2);
        await using TransportKit kit = TransportKit.Create(left, configure: o => o with { Alert = alerts.Add });

        for (uint i = 0; i < 5; i++)
        {
            await kit.SendAsync(i * 960);
        }

        await SendPathTests.WaitUntilAsync(() => kit.Transport.Statistics.SendDroppedPackets >= 3);
        await FakePath.SettleAsync();
        Assert.Equal(2, kit.Path.SentCount);
        Assert.Equal([RtpTransportAlert.KeyExpired], alerts);

        (RtpKeying again, _) = Keys.SecondPair();
        await kit.Transport.UpdateKeyingAsync(again);
        await kit.SendAsync(9999);
        await kit.Path.WaitForSentAsync(3);
        Assert.Single(alerts);
    }

    [Fact]
    public async Task InboundContexts_AreKeptOnlyAfterAPacketAuthenticates_AndCappedAt256()
    {
        Assert.Equal(256, RtpTransportLimits.MaxInboundContexts);
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        await using TransportKit kit = TransportKit.Create(right, ssrc: Wire.PeerSsrc, configure: o => o with { UnknownSsrc = new RtpUnknownSsrcOptions { MaxHeldPackets = 0 } });

        // 300 forged packets of 300 different SSRCs take no context slot.
        for (uint i = 0; i < 300; i++)
        {
            byte[] forged = Wire.Rtp(0x70000 + i, 1, 960, payloadLength: 40);
            Array.Resize(ref forged, forged.Length + 10);
            kit.Process(forged);
        }

        Assert.Equal(300, kit.Transport.Statistics.RejectedSrtpPackets);
        for (uint i = 0; i < 257; i++)
        {
            kit.Process(ProtectRtp(left, 0x10000 + i, 1));
        }

        // 256 authenticated SSRCs fit; the 257th is refused before any work is done for it.
        Assert.Equal(256, kit.Transport.Statistics.ReceivedRtpPackets);
        Assert.Equal(301, kit.Transport.Statistics.RejectedSrtpPackets);
    }

    [Fact]
    public async Task OutboundContexts_OfEndedSsrcs_MakeRoomForNewOnes()
    {
        (RtpKeying left, _) = Keys.Pair();
        await using TransportKit kit = TransportKit.Create(left);
        Assert.Equal(384, RtpTransportLimits.MaxOutboundContexts);      // three encodings, each with an RTX stream, of 64 senders

        // More streams than the transport keeps contexts for, so ended ones must make room.
        for (int i = 0; i < RtpTransportLimits.MaxOutboundContexts + 72; i++)
        {
            kit.Sender.ReplaceSsrc(0);
            await kit.SendAsync((uint)i);

            // The next replacement discards what is still queued, so the packet leaves first.
            int expected = i + 1;
            await SendPathTests.WaitUntilAsync(() => kit.Transport.Statistics.SentRtpPackets >= expected);
        }
        Assert.Equal(0, kit.Transport.Statistics.SendDroppedPackets);
    }

    [Fact]
    public async Task PlainRtp_NeedsNoKeys_AndAnyPayloadTypeOfAReceiverIsValidForLatching()
    {
        await using TransportKit kit = TransportKit.Create(RtpKeying.None);

        kit.Process(Wire.Rtp(Wire.PeerSsrc, 1, 960));

        Assert.Equal(1, kit.Receiver.Statistics.PacketsReceived);
        Assert.Equal(1200 - 12 - 8, kit.Sender.MaxPayloadSize);
    }
}
