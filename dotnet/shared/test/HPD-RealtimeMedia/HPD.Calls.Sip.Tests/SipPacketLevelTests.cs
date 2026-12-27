#nullable enable

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using HPD.Calls.Sip;
using HPD.Media.Sdes;
using HPD.Media.Srtp;
using HPD.Media.TestSupport;
using HPD.Media.Transport;
using static HPD.Calls.Sip.Tests.SipTestKit;

namespace HPD.Calls.Sip.Tests;

/// <summary>
/// What a SIP call puts on the wire, read from raw UDP sockets that stand in for the far end: G.711 RTP and RTCP, plain and
/// with SDES-SRTP. The expectations are the wire behaviour of the media before it moved onto the shared RTP transport (RFC 3550
/// sections 5.1, 6.4.1 and 6.5; RFC 3551 section 4.5.14; RFC 3711 sections 3.1 and 3.4; RFC 4568): the V-S1 baseline, captured
/// from the code before the reshape, has the same header layout, SSRC behaviour, RTCP port and SRTP expansion.
/// </summary>
public sealed class SipPacketLevelTests
{
    private const int PacketCount = 25;

    [Fact]
    public async Task PlainPcmu_HasTheBaselineRtpAndRtcpLayoutOnThePortPair()
    {
        await using FarEnd far = FarEnd.Bind();
        await using SipRtpMedia media = await far.StartCallAsync(new SipMediaOptions { Sdes = SdesMode.Off, Inactivity = null, RtcpInterval = TimeSpan.FromMilliseconds(250) }, srtp: false);

        await using var machine = new StallMonitor();
        (List<byte[]> rtp, long[] arrivals) = await far.CollectRtpAsync(media, PacketCount);

        AssertRtpStream(rtp, arrivals, machine, media.LocalAddresses.RtpPort, expectedLength: 12 + 160, out uint ssrc);
        for (int i = 0; i < rtp.Count; i++)
        {
            Assert.Equal(160, rtp[i].Length - 12);
        }

        // RTCP goes to the far end's RTP port + 1 from this side's RTCP port (RFC 3550 section 11): a sender report and the source
        // description that carries the CNAME (section 6.1: a compound starts with SR or RR, and has an SDES).
        (byte[] compound, int fromPort) = await far.ReceiveSenderReportAsync(static compound => compound);
        Assert.Equal(media.LocalAddresses.RtcpPort, fromPort);
        Assert.Equal(media.LocalAddresses.RtpPort + 1, media.LocalAddresses.RtcpPort);
        AssertSenderReportCompound(compound, ssrc);

        // Closing sends a BYE for the source (section 6.6).
        await media.DisposeAsync();
        Assert.True(await far.ReceivesByeAsync(ssrc), "No RTCP BYE followed the close.");
    }

    [Fact]
    public async Task SdesPcmu_HasTheBaselineSrtpAndSrtcpExpansion()
    {
        await using FarEnd far = FarEnd.Bind();
        await using SipRtpMedia media = await far.StartCallAsync(
            new SipMediaOptions { Sdes = SdesMode.BestEffort, CryptoSuites = [SdesCryptoSuite.AesCm128HmacSha1_80], Inactivity = null, RtcpInterval = TimeSpan.FromMilliseconds(250) },
            srtp: true);
        Assert.NotNull(far.Negotiated!.Srtp);

        await using var machine = new StallMonitor();
        (List<byte[]> protectedPackets, long[] arrivals) = await far.CollectRtpAsync(media, PacketCount);

        // SRTP adds the 10-byte authentication tag of the _80 suite and nothing else (RFC 3711 section 4.1.1, 4.2): the RTP header
        // stays in the clear and has the plain layout.
        AssertRtpStream(protectedPackets, arrivals, machine, media.LocalAddresses.RtpPort, expectedLength: 12 + 160 + 10, out uint ssrc);
        IPacketProtectorFactory factory = new SrtpPacketProtectorFactoryBuilder().Create(far.PeerMaterial, new SrtpPacketProtectionOptions());
        IPacketProtector rtpIn = factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Inbound, ssrc);
        foreach (byte[] packet in protectedPackets)
        {
            byte[] work = (byte[])packet.Clone();
            Assert.Equal(PacketProtectionStatus.Success, rtpIn.Unprotect(work, work.Length, out int length));
            Assert.Equal(12 + 160, length);
        }

        // SRTCP: the compound, then the 31-bit index with the E bit, then the tag (RFC 3711 section 3.4).
        IPacketProtector rtcpIn = factory.Create(PacketProtectionPurpose.Rtcp, PacketDirection.Inbound, ssrc);
        (byte[] compound, int fromPort) = await far.ReceiveSenderReportAsync(srtcp =>
        {
            byte[] plain = (byte[])srtcp.Clone();
            Assert.Equal(PacketProtectionStatus.Success, rtcpIn.Unprotect(plain, plain.Length, out int plainLength));
            Assert.Equal(plainLength + 4 + 10, srtcp.Length);
            Assert.True((BinaryPrimitives.ReadUInt32BigEndian(srtcp.AsSpan(plainLength)) & 0x8000_0000u) != 0, "The SRTCP E bit is not set.");
            return plain.AsSpan(0, plainLength).ToArray();
        });
        Assert.Equal(media.LocalAddresses.RtcpPort, fromPort);
        AssertSenderReportCompound(compound, ssrc);
    }

    // The plain layout of an RTP stream of one G.711 source (RFC 3550 section 5.1, RFC 3551 section 4.5.14): version 2, no padding,
    // extension or CSRC; payload type 0; the marker on the first packet of the talkspurt only; sequence numbers up by one and
    // timestamps up by one packet time (160 samples at 8 kHz) from the first; one SSRC; sent from the advertised RTP port.
    // The call sends a packet every 20 ms, silence where the source is late. Only a stall of the machine keeps it from that: the
    // next packet then begins a talkspurt, and its timestamp carries the pause (RFC 3551 section 4.1), no longer than the stall
    // and one packet time.
    private static void AssertRtpStream(List<byte[]> packets, long[] arrivals, StallMonitor machine, int expectedSourcePort, int expectedLength, out uint ssrc)
    {
        Assert.Equal(PacketCount, packets.Count);
        ssrc = BinaryPrimitives.ReadUInt32BigEndian(packets[0].AsSpan(8));
        Assert.NotEqual(0u, ssrc);
        ushort firstSequence = BinaryPrimitives.ReadUInt16BigEndian(packets[0].AsSpan(2));
        uint expected = BinaryPrimitives.ReadUInt32BigEndian(packets[0].AsSpan(4));
        for (int i = 0; i < packets.Count; i++)
        {
            byte[] packet = packets[i];
            uint timestamp = BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(4));
            double pause = unchecked((int)(timestamp - expected)) / 8.0;
            if (pause != 0)
            {
                // The packets before the stall may be read only after it.
                TimeSpan stalled = machine.During(arrivals[i] - (long)((pause + 100) / 1000 * Stopwatch.Frequency), arrivals[i]);
                Assert.True(
                    pause > 0 && stalled > TimeSpan.Zero && pause <= stalled.TotalMilliseconds + 20,
                    $"The timestamp of packet {i} is {pause} ms off, and the machine stalled for {stalled.TotalMilliseconds:F0} ms before it.");
            }

            expected = timestamp + 160;
            Assert.Equal(expectedLength, packet.Length);
            Assert.Equal(2, packet[0] >> 6);
            Assert.Equal(0, packet[0] & 0x3F);
            Assert.Equal(i == 0 || pause > 0 ? 0x80 : 0, packet[1] & 0x80);
            Assert.Equal(0, packet[1] & 0x7F);
            Assert.Equal((ushort)(firstSequence + i), BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2)));
            Assert.Equal(ssrc, BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(8)));
        }
    }

    // A sender report for the source, then a source description with its CNAME (RFC 3550 sections 6.4.1 and 6.5.1).
    private static void AssertSenderReportCompound(byte[] compound, uint ssrc)
    {
        Assert.Equal(2, compound[0] >> 6);
        Assert.Equal(200, compound[1]);
        Assert.Equal(ssrc, BinaryPrimitives.ReadUInt32BigEndian(compound.AsSpan(4)));
        int length = (BinaryPrimitives.ReadUInt16BigEndian(compound.AsSpan(2)) + 1) * 4;
        Assert.Equal(202, compound[length + 1]);
        Assert.Equal(ssrc, BinaryPrimitives.ReadUInt32BigEndian(compound.AsSpan(length + 4)));
        Assert.Equal(1, compound[length + 8]);
        Assert.True(compound[length + 9] > 0, "The CNAME is empty.");
    }

    /// <summary>Two UDP sockets on an RTP and RTCP port pair, a stand-in for the far end of a call.</summary>
    private sealed class FarEnd : IAsyncDisposable
    {
        private readonly Socket rtp;
        private readonly Socket rtcp;

        private FarEnd(Socket rtp, Socket rtcp)
        {
            this.rtp = rtp;
            this.rtcp = rtcp;
        }

        public SipNegotiatedMedia? Negotiated { get; private set; }

        public SrtpProtectionMaterial PeerMaterial { get; private set; }

        public static FarEnd Bind()
        {
            for (int attempt = 0; attempt < 64; attempt++)
            {
                int port = 45000 + (Random.Shared.Next(0, 2000) * 2);
                var first = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                var second = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                try
                {
                    first.Bind(new IPEndPoint(IPAddress.Loopback, port));
                    second.Bind(new IPEndPoint(IPAddress.Loopback, port + 1));
                    return new FarEnd(first, second);
                }
                catch (SocketException)
                {
                    first.Dispose();
                    second.Dispose();
                }
            }

            throw new InvalidOperationException("No free UDP port pair.");
        }

        public async Task<SipRtpMedia> StartCallAsync(SipMediaOptions options, bool srtp)
        {
            SipRtpMedia media = SipRtpMedia.Bind(options, IPAddress.Loopback, null, null);
            int port = ((IPEndPoint)rtp.LocalEndPoint!).Port;
            var lines = new List<string>
            {
                "v=0",
                "o=far 1000 1000 IN IP4 127.0.0.1",
                "s=-",
                "c=IN IP4 127.0.0.1",
                "t=0 0",
                $"m=audio {port} {(srtp ? "RTP/SAVP" : "RTP/AVP")} 0 101",
                "a=rtpmap:0 PCMU/8000",
                "a=rtpmap:101 telephone-event/8000",
                "a=fmtp:101 0-16",
                "a=ptime:20"
            };
            if (srtp)
            {
                lines.Add("a=crypto:" + CryptoValue(1, SdesCryptoSuite.AesCm128HmacSha1_80));
            }

            lines.Add("a=sendrecv");
            var negotiator = new SipSdpNegotiator(options, media.LocalAddresses);
            (_, SipNegotiatedMedia negotiated) = await negotiator.AnswerAsync(Sdp([.. lines]));
            Negotiated = negotiated;
            if (negotiated.Srtp is { } ours)
            {
                // The far end's keys are ours reversed: it protects with what this side accepts, and accepts what this side protects with.
                PeerMaterial = new SrtpProtectionMaterial
                {
                    Profile = ours.Profile,
                    OutboundMasterKey = ours.InboundMasterKey,
                    OutboundMasterSalt = ours.InboundMasterSalt,
                    InboundMasterKey = ours.OutboundMasterKey,
                    InboundMasterSalt = ours.OutboundMasterSalt
                };
            }

            await media.StartAsync(negotiated, inbound: null);
            return media;
        }

        public async Task<(List<byte[]> Packets, long[] Arrivals)> CollectRtpAsync(SipRtpMedia media, int count)
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            Task sending = SendToneAsync(media.Pipeline!.OutboundAudio!, 440, count + 10, cancel.Token);
            var packets = new List<byte[]>(count);
            var arrivals = new List<long>(count);
            byte[] buffer = new byte[2048];
            while (packets.Count < count)
            {
                SocketReceiveFromResult received = await rtp.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cancel.Token);
                Assert.Equal(media.LocalAddresses.RtpPort, ((IPEndPoint)received.RemoteEndPoint).Port);
                if (buffer[1] is >= 192 and <= 223 && (buffer[1] & 0x7F) is >= 72 and <= 76)
                {
                    continue;
                }

                arrivals.Add(Stopwatch.GetTimestamp());
                packets.Add(buffer.AsSpan(0, received.ReceivedBytes).ToArray());
            }

            await sending;
            return (packets, [.. arrivals]);
        }

        /// <summary>
        /// Reads RTCP up to the first sender report. The call's first report may fall due before its first RTP packet has left, and is then a receiver
        /// report (RFC 3550 section 6.4: a sender report only from a participant that has sent). One is possible: the media starts right after the call,
        /// and the next report is an interval later.
        /// </summary>
        public async Task<(byte[] Compound, int FromPort)> ReceiveSenderReportAsync(Func<byte[], byte[]> unprotect)
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            byte[] buffer = new byte[2048];
            for (int reports = 0; ; reports++)
            {
                SocketReceiveFromResult received = await rtcp.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cancel.Token);
                byte[] compound = unprotect(buffer.AsSpan(0, received.ReceivedBytes).ToArray());
                if (reports == 0 && compound[1] == 201)
                {
                    continue;
                }

                return (compound, ((IPEndPoint)received.RemoteEndPoint).Port);
            }
        }

        public async Task<bool> ReceivesByeAsync(uint ssrc)
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            byte[] buffer = new byte[2048];
            try
            {
                while (true)
                {
                    SocketReceiveFromResult received = await rtcp.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cancel.Token);
                    ReadOnlySpan<byte> data = buffer.AsSpan(0, received.ReceivedBytes);
                    int offset = 0;
                    while (offset + 8 <= data.Length)
                    {
                        int length = (BinaryPrimitives.ReadUInt16BigEndian(data[(offset + 2)..]) + 1) * 4;
                        if (data[offset + 1] == 203 && BinaryPrimitives.ReadUInt32BigEndian(data[(offset + 4)..]) == ssrc)
                        {
                            return true;
                        }

                        offset += length;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        public ValueTask DisposeAsync()
        {
            rtp.Dispose();
            rtcp.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
