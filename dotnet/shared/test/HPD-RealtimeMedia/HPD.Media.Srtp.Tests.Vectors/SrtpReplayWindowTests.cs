#nullable enable

using HPD.Media.Transport;

namespace HPD.Media.Srtp.Tests.Vectors;

/// <summary>
/// The replay window of RFC 3711 section 3.3.2: 64 packets is the minimum and the default; windows up to 1024 packets are
/// accepted for streams that reorder more, and behave as a sliding window of exactly the configured size.
/// </summary>
public sealed class SrtpReplayWindowTests
{
    private const uint Ssrc = 0x0A0B0C0D;

    [Fact]
    public void Options_DefaultToTheRfc3711Minimum()
    {
        Assert.Equal(64, new SrtpPacketProtectionOptions().ReplayWindowSize);
        Assert.Equal(1, SrtpPacketProtectionOptions.MinimumReplayWindowSize);
        Assert.Equal(1024, SrtpPacketProtectionOptions.MaximumReplayWindowSize);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(512)]
    [InlineData(1024)]
    public void IsSupported_AcceptsWindowsFromOneTo1024(int size)
    {
        Assert.True(SrtpPacketProtectorFactoryBuilder.IsSupported(Material(), new SrtpPacketProtectionOptions { ReplayWindowSize = size }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1025)]
    [InlineData(4096)]
    public void IsSupported_RejectsWindowsOutsideOneTo1024(int size)
    {
        Assert.False(SrtpPacketProtectorFactoryBuilder.IsSupported(Material(), new SrtpPacketProtectionOptions { ReplayWindowSize = size }));
    }

    [Fact]
    public void Window_RejectsADuplicateAndAcceptsEachNewIndexOnce()
    {
        var window = new ReplayWindow(1024);
        for (ulong index = 100; index < 1200; index++)
        {
            Assert.False(window.WouldReplay(index));
            window.Mark(index);
            Assert.True(window.WouldReplay(index));
        }
    }

    [Theory]
    [InlineData(64)]
    [InlineData(100)]
    [InlineData(1024)]
    public void Window_AcceptsAnUnseenIndexInsideTheWindowAndRejectsOneOutside(int size)
    {
        var window = new ReplayWindow(size);
        window.Mark(5000);

        // delta = size - 1 is the oldest index still inside the window; delta = size has fallen out.
        Assert.False(window.WouldReplay(5000 - (ulong)(size - 1)));
        Assert.True(window.WouldReplay(5000 - (ulong)size));
        Assert.True(window.WouldReplay(5000 - (ulong)size - 1));
        window.Mark(5000 - (ulong)(size - 1));
        Assert.True(window.WouldReplay(5000 - (ulong)(size - 1)));
    }

    [Fact]
    public void Window_ForgetsIndicesThatSlideOut_SoALaterIndexReusingTheirSlotIsAccepted()
    {
        var window = new ReplayWindow(1024);
        window.Mark(10);
        window.Mark(10 + 1024 + 5);

        // Index 10 left the window and is replay by age; 10 + 1024 shares its bitmap slot and is unseen, not a replay.
        Assert.True(window.WouldReplay(10));
        Assert.False(window.WouldReplay(10 + 1024));
        Assert.False(window.WouldReplay(10 + 1024 + 4));
        Assert.True(window.WouldReplay(10 + 1024 + 5));
    }

    [Fact]
    public void Window_AJumpOfAWholeWindowOrMoreClearsEveryOldIndex()
    {
        var window = new ReplayWindow(1024);
        for (ulong index = 0; index < 500; index++)
        {
            window.Mark(index);
        }

        window.Mark(500 + 5000);

        Assert.True(window.WouldReplay(499));
        Assert.False(window.WouldReplay(5500 - 1));
        Assert.False(window.WouldReplay(5500 - 1023));
        Assert.True(window.WouldReplay(5500));
    }

    [Fact]
    public void Window_OfSizeOneAcceptsOnlyNewerIndices()
    {
        var window = new ReplayWindow(1);
        window.Mark(7);

        Assert.True(window.WouldReplay(7));
        Assert.True(window.WouldReplay(6));
        Assert.False(window.WouldReplay(8));
    }

    [Fact]
    public void Rtp_Window1024_AcceptsAPacketThatArrives1000PacketsLate()
    {
        (IPacketProtector outbound, IPacketProtector inbound) = RtpPair(replayWindowSize: 1024);
        byte[][] packets = new byte[1100][];
        for (int i = 0; i < packets.Length; i++)
        {
            packets[i] = ProtectRtp(outbound, (ushort)(1000 + i));
        }

        // The first 1099 arrive in order, then the very first one arrives 1099 packets late: inside a 1024 window only if
        // it is 1023 or fewer behind, so deliver packet 100 (999 behind the newest).
        for (int i = 1; i < packets.Length; i++)
        {
            if (i == 100)
            {
                continue;
            }

            Assert.Equal(PacketProtectionStatus.Success, Unprotect(inbound, packets[i]));
        }

        Assert.Equal(PacketProtectionStatus.Success, Unprotect(inbound, packets[100]));
        Assert.Equal(PacketProtectionStatus.ReplayRejected, Unprotect(inbound, packets[100]));
    }

    [Fact]
    public void Rtp_Window1024_RejectsAPacketOlderThanTheWindow()
    {
        (IPacketProtector outbound, IPacketProtector inbound) = RtpPair(replayWindowSize: 1024);
        byte[] oldest = ProtectRtp(outbound, 2000);
        byte[] newest = default!;
        for (int i = 1; i <= 1024; i++)
        {
            newest = ProtectRtp(outbound, (ushort)(2000 + i));
        }

        Assert.Equal(PacketProtectionStatus.Success, Unprotect(inbound, newest));

        // 2000 is 1024 behind 3024: outside the 1024-packet window.
        Assert.Equal(PacketProtectionStatus.ReplayRejected, Unprotect(inbound, oldest));
    }

    [Fact]
    public void Rtp_DefaultWindow_RejectsWhatWindow1024Accepts()
    {
        (IPacketProtector outbound64, IPacketProtector inbound64) = RtpPair(replayWindowSize: 64);
        byte[] late = ProtectRtp(outbound64, 3000);
        byte[] newest = default!;
        for (int i = 1; i <= 200; i++)
        {
            newest = ProtectRtp(outbound64, (ushort)(3000 + i));
        }

        Assert.Equal(PacketProtectionStatus.Success, Unprotect(inbound64, newest));
        Assert.Equal(PacketProtectionStatus.ReplayRejected, Unprotect(inbound64, late));

        (IPacketProtector outbound1024, IPacketProtector inbound1024) = RtpPair(replayWindowSize: 1024);
        late = ProtectRtp(outbound1024, 3000);
        for (int i = 1; i <= 200; i++)
        {
            newest = ProtectRtp(outbound1024, (ushort)(3000 + i));
        }

        Assert.Equal(PacketProtectionStatus.Success, Unprotect(inbound1024, newest));
        Assert.Equal(PacketProtectionStatus.Success, Unprotect(inbound1024, late));
    }

    [Fact]
    public void Rtcp_Window1024_AcceptsAReportThatArrives500ReportsLate()
    {
        IPacketProtectorFactory factory = Factory(1024);
        IPacketProtector outbound = factory.Create(PacketProtectionPurpose.Rtcp, PacketDirection.Outbound, Ssrc);
        IPacketProtector inbound = factory.Create(PacketProtectionPurpose.Rtcp, PacketDirection.Inbound, Ssrc);
        byte[] late = ProtectRtcp(outbound);
        byte[] newest = default!;
        for (int i = 0; i < 500; i++)
        {
            newest = ProtectRtcp(outbound);
        }

        Assert.Equal(PacketProtectionStatus.Success, Unprotect(inbound, newest));
        Assert.Equal(PacketProtectionStatus.Success, Unprotect(inbound, late));
        Assert.Equal(PacketProtectionStatus.ReplayRejected, Unprotect(inbound, late));
    }

    private static (IPacketProtector Outbound, IPacketProtector Inbound) RtpPair(int replayWindowSize)
    {
        IPacketProtectorFactory factory = Factory(replayWindowSize);
        return (
            factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Ssrc),
            factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Inbound, Ssrc));
    }

    private static SrtpProtectionMaterial Material() => new()
    {
        Profile = SrtpProtectionProfile.Aes128CmHmacSha1_80,
        OutboundMasterKey = Convert.FromHexString("E1F97A0D3E018BE0D64FA32C06DE4139"),
        OutboundMasterSalt = Convert.FromHexString("0EC675AD498AFEEBB6960B3AABE6"),
        InboundMasterKey = Convert.FromHexString("E1F97A0D3E018BE0D64FA32C06DE4139"),
        InboundMasterSalt = Convert.FromHexString("0EC675AD498AFEEBB6960B3AABE6")
    };

    private static IPacketProtectorFactory Factory(int replayWindowSize) =>
        new SrtpPacketProtectorFactoryBuilder().Create(Material(), new SrtpPacketProtectionOptions { ReplayWindowSize = replayWindowSize });

    private static byte[] ProtectRtp(IPacketProtector protector, ushort sequenceNumber)
    {
        byte[] packet = new byte[64];
        packet[0] = 0x80;
        packet[1] = 0x60;
        packet[2] = (byte)(sequenceNumber >> 8);
        packet[3] = (byte)sequenceNumber;
        packet[8] = 0x0A;
        packet[9] = 0x0B;
        packet[10] = 0x0C;
        packet[11] = 0x0D;
        for (int i = 12; i < 24; i++)
        {
            packet[i] = (byte)i;
        }

        Assert.Equal(PacketProtectionStatus.Success, protector.Protect(packet, 24, out int length));
        return packet[..length];
    }

    private static byte[] ProtectRtcp(IPacketProtector protector)
    {
        byte[] packet = new byte[64];
        packet[0] = 0x80;
        packet[1] = 0xC9;
        packet[3] = 0x01;
        packet[4] = 0x0A;
        packet[5] = 0x0B;
        packet[6] = 0x0C;
        packet[7] = 0x0D;
        Assert.Equal(PacketProtectionStatus.Success, protector.Protect(packet, 8, out int length));
        return packet[..length];
    }

    private static PacketProtectionStatus Unprotect(IPacketProtector protector, byte[] protectedPacket)
    {
        byte[] copy = protectedPacket.ToArray();
        return protector.Unprotect(copy, copy.Length, out _);
    }

    [Theory]
    [InlineData(SrtpProtectionProfile.Aes128CmHmacSha1_80)]
    [InlineData(SrtpProtectionProfile.AeadAes128Gcm)]
    public void Outbound_ReProtectsAPacketFromBeforeTheRollover_WithoutMovingTheRocOrSl(SrtpProtectionProfile profile)
    {
        // RFC 3711 section 3.3.1: the sender's own ROC and s_l give the index; a packet behind s_l is indexed without moving them.
        bool aead = profile == SrtpProtectionProfile.AeadAes128Gcm;
        var material = new SrtpProtectionMaterial
        {
            Profile = profile,
            OutboundMasterKey = Convert.FromHexString("E1F97A0D3E018BE0D64FA32C06DE4139"),
            OutboundMasterSalt = aead ? new byte[12] : Convert.FromHexString("0EC675AD498AFEEBB6960B3AABE6"),
            InboundMasterKey = Convert.FromHexString("E1F97A0D3E018BE0D64FA32C06DE4139"),
            InboundMasterSalt = aead ? new byte[12] : Convert.FromHexString("0EC675AD498AFEEBB6960B3AABE6")
        };
        IPacketProtectorFactory factory = new SrtpPacketProtectorFactoryBuilder().Create(material, new SrtpPacketProtectionOptions());
        IPacketProtector outbound = factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Ssrc);
        var protectedBySeq = new Dictionary<ushort, byte[]>();
        ushort[] sequence = [65530, 65531, 65532, 65533, 65534, 65535, 0, 1, 2, 3, 4, 5];
        foreach (ushort seq in sequence)
        {
            protectedBySeq[seq] = ProtectRtp(outbound, seq);
        }

        byte[] again = ProtectRtp(outbound, 65533);
        byte[] next = ProtectRtp(outbound, 6);

        // The same key, ROC (0) and sequence number give the same packet.
        Assert.Equal(protectedBySeq[65533], again);
        // A fresh inbound protector that never saw 65533 accepts the packet and gets the original payload.
        IPacketProtector inbound = factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Inbound, Ssrc);
        foreach (ushort seq in new ushort[] { 65530, 65531, 65532, 65534, 65535, 0, 1, 2, 3, 4, 5 })
        {
            Assert.Equal(PacketProtectionStatus.Success, Unprotect(inbound, protectedBySeq[seq]));
        }

        byte[] copy = again.ToArray();
        Assert.Equal(PacketProtectionStatus.Success, inbound.Unprotect(copy, copy.Length, out int length));
        Assert.Equal(24, length);
        Assert.Equal(Enumerable.Range(12, 12).Select(static i => (byte)i), copy.AsSpan(12, 12).ToArray());
        // The next new packet still protects (ROC 1) and unprotects correctly.
        Assert.Equal(PacketProtectionStatus.Success, Unprotect(inbound, next));
    }
}
