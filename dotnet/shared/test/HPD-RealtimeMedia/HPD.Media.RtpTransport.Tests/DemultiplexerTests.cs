#nullable enable

namespace HPD.Media.RtpTransport.Tests;

/// <summary>The RFC 9143 section 9.2 rules of the demultiplexer, in order, one test per rule (design section 3.5).</summary>
public sealed class DemultiplexerTests
{
    private sealed class Kit : IAsyncDisposable
    {
        public required ManualTimeProvider Time { get; init; }

        public required RtpTransport Transport { get; init; }

        public required RtpReceiver[] Receivers { get; init; }

        public static Kit Create(byte[] payloadTypes, Func<RtpTransportOptions, RtpTransportOptions>? configure = null, uint[][]? remoteSsrcs = null, bool midExtension = true)
        {
            var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
            RtpTransportOptions options = new()
            {
                Path = new FakePath(),
                ReadPath = false,
                Keying = RtpKeying.None,
                TimeProvider = time,
                RandomSource = static () => 0.5
            };
            RtpTransport transport = RtpTransport.Create(configure is null ? options : configure(options));
            var receivers = new RtpReceiver[payloadTypes.Length];
            var parameters = new List<RtpReceiverParameters>();
            for (int i = 0; i < receivers.Length; i++)
            {
                receivers[i] = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
                parameters.Add(new RtpReceiverParameters
                {
                    Receiver = receivers[i],
                    Mid = i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Codecs = [new RtpCodecParameters { PayloadType = payloadTypes[i], MimeType = "audio/opus", ClockRate = 48000, Channels = 2 }],
                    RemoteSources = remoteSsrcs?[i].Select(static ssrc => new RtpRemoteSource(ssrc)).ToArray() ?? []
                });
            }

            transport.Apply(new RtpTransportParameters
            {
                HeaderExtensions = midExtension ? [new RtpHeaderExtension { Id = 4, Uri = RtpHeaderExtension.MidUri }] : [],
                Receivers = parameters
            });
            return new Kit { Time = time, Transport = transport, Receivers = receivers };
        }

        public void Process(byte[] packet)
        {
            byte[] copy = packet.ToArray();
            Transport.ProcessDatagram(copy, copy.Length);
        }

        public long Received(int index) => Receivers[index].Statistics.PacketsReceived;

        public ValueTask DisposeAsync() => Transport.DisposeAsync();
    }

    private static byte[] WithMid(uint ssrc, ushort seq, byte payloadType, string mid) =>
        Wire.Rtp(ssrc, seq, seq * 960u, payloadType, extension: Wire.OneByteExtension((4, Wire.Ascii(mid))));

    [Fact]
    public async Task Rule1_AnUnknownMid_IsDiscarded_AndNeverHeld()
    {
        await using Kit kit = Kit.Create([111, 112]);

        kit.Process(WithMid(0xA1, 1, 111, "7"));

        Assert.Equal(0, kit.Received(0));
        Assert.Equal(0, kit.Received(1));
        Assert.Equal(0, kit.Transport.Statistics.HeldUnknownSsrcPackets);
        Assert.Equal(1, kit.Transport.Statistics.DroppedRtpPackets);
    }

    [Fact]
    public async Task Rule2_AKnownMid_BindsTheSsrc_SoLaterPacketsWithoutItFollow()
    {
        await using Kit kit = Kit.Create([111, 111]);      // both sections take payload type 111

        kit.Process(WithMid(0xA1, 10, 111, "1"));
        kit.Process(Wire.Rtp(0xA1, 11, 11 * 960u, 111));
        kit.Process(Wire.Rtp(0xA1, 12, 12 * 960u, 111));

        Assert.Equal(0, kit.Received(0));
        Assert.Equal(3, kit.Received(1));
        Assert.Same(kit.Receivers[1], kit.Transport.FindReceiver(0xA1));
        Assert.Equal([0xA1u], kit.Receivers[1].RemoteSsrcs);
    }

    [Fact]
    public async Task Rule2_ANewerMid_UpdatesTheBinding_AnOlderOneDoesNot()
    {
        await using Kit kit = Kit.Create([111, 111]);

        kit.Process(WithMid(0xA1, 100, 111, "0"));
        kit.Process(WithMid(0xA1, 101, 111, "1"));       // newer extended sequence number: the SSRC moves to section 1
        kit.Process(WithMid(0xA1, 99, 111, "0"));        // older than the last change: not applied (RFC 7941 section 4.2.6)
        kit.Process(Wire.Rtp(0xA1, 102, 102 * 960u, 111));

        Assert.Equal(1, kit.Received(0));
        Assert.Equal(3, kit.Received(1));
        Assert.Same(kit.Receivers[1], kit.Transport.FindReceiver(0xA1));
    }

    [Fact]
    public async Task Rule2_TheExtendedSequenceNumber_CountsTheRolloverAsNewer()
    {
        await using Kit kit = Kit.Create([111, 111]);

        kit.Process(WithMid(0xA1, 65534, 111, "0"));
        kit.Process(WithMid(0xA1, 2, 111, "1"));          // 2 follows 65534 across the wrap: newer
        kit.Process(WithMid(0xA1, 65535, 111, "0"));      // from before the wrap: older, ignored

        Assert.Same(kit.Receivers[1], kit.Transport.FindReceiver(0xA1));
    }

    [Fact]
    public void Extend_PicksTheExtendedSequenceNumberNearestTheHighestSeen()
    {
        Assert.Equal(5L, RtpDemultiplexer.Extend(3, 5));
        Assert.Equal(65536L + 2, RtpDemultiplexer.Extend(65534, 2));
        Assert.Equal(65535L, RtpDemultiplexer.Extend(65536 + 1, 65535));
        Assert.Equal(65536L + 10, RtpDemultiplexer.Extend(65536 + 20, 10));
    }

    [Fact]
    public async Task Rule3_AKnownSsrc_GoesToItsSection_ByTheSsrcTable()
    {
        await using Kit kit = Kit.Create([111, 111], remoteSsrcs: [[0xB1], [0xB2]], midExtension: false);

        kit.Process(Wire.Rtp(0xB2, 1, 960, 111));
        kit.Process(Wire.Rtp(0xB1, 1, 960, 111));
        kit.Process(Wire.Rtp(0xB2, 2, 1920, 111));

        Assert.Equal(1, kit.Received(0));
        Assert.Equal(2, kit.Received(1));
    }

    [Fact]
    public async Task Rule3_AKnownSsrcWhosePayloadTypeItsSectionDoesNotTake_IsDiscarded()
    {
        await using Kit kit = Kit.Create([111, 112], remoteSsrcs: [[0xB1], []], midExtension: false);

        kit.Process(Wire.Rtp(0xB1, 1, 960, 112));        // 112 belongs to section 1, but SSRC 0xB1 belongs to section 0 (RFC 9143 section 9.2)

        Assert.Equal(0, kit.Received(0));
        Assert.Equal(0, kit.Received(1));
        Assert.Equal(0, kit.Transport.Statistics.HeldUnknownSsrcPackets);
        Assert.Equal(1, kit.Transport.Statistics.DroppedRtpPackets);
    }

    [Fact]
    public async Task Rule3_TheOwnerOfADiscardedPacket_ReadsASkipMarkerInOrder_WithoutItsPayload()
    {
        await using Kit kit = Kit.Create([111, 112], remoteSsrcs: [[0xB1], []], midExtension: false);

        kit.Process(Wire.Rtp(0xB1, 1, 960, 111));
        kit.Process(Wire.Rtp(0xB1, 2, 1920, 112));      // not section 0's payload type: dropped, but its sequence number is announced
        kit.Process(Wire.Rtp(0xB1, 3, 2880, 111));

        using var timeout = new CancellationTokenSource(5000);
        using RtpIncomingPacket first = (await kit.Receivers[0].ReadAsync(timeout.Token))!.Value;
        using RtpIncomingPacket skipped = (await kit.Receivers[0].ReadAsync(timeout.Token))!.Value;
        using RtpIncomingPacket third = (await kit.Receivers[0].ReadAsync(timeout.Token))!.Value;

        Assert.False(first.IsSkipped);
        Assert.True(skipped.IsSkipped);
        Assert.Equal(2, skipped.Header.SequenceNumber);
        Assert.True(skipped.Payload.IsEmpty);
        Assert.False(third.IsSkipped);
        Assert.Equal(2, kit.Received(0));
        Assert.Equal(0, kit.Received(1));
    }

    [Fact]
    public async Task Rule3_ASectionThatDoesNotReceive_DiscardsItsPackets()
    {
        await using Kit kit = Kit.Create([111], remoteSsrcs: [[0xB1]], midExtension: false);
        kit.Transport.Apply(new RtpTransportParameters
        {
            Receivers = [new RtpReceiverParameters { Receiver = kit.Receivers[0], CanReceive = false, Codecs = [Codecs.Opus()], RemoteSources = [new RtpRemoteSource(0xB1)] }]
        });

        kit.Process(Wire.Rtp(0xB1, 1, 960, 111));

        Assert.Equal(0, kit.Received(0));
        Assert.Equal(1, kit.Transport.Statistics.DroppedRtpPackets);
    }

    [Fact]
    public async Task Rule4_AnUniquePayloadType_RoutesAndLearnsTheSsrc()
    {
        await using Kit kit = Kit.Create([111, 112], midExtension: false);

        kit.Process(Wire.Rtp(0xC1, 1, 960, 112));
        kit.Process(Wire.Rtp(0xC1, 2, 1920, 112));

        Assert.Equal(0, kit.Received(0));
        Assert.Equal(2, kit.Received(1));
        Assert.Same(kit.Receivers[1], kit.Transport.FindReceiver(0xC1));
    }

    [Fact]
    public async Task Rule4_APayloadTypeTwoSectionsTake_IsNotUnique_SoThePacketIsHeld()
    {
        await using Kit kit = Kit.Create([111, 111], midExtension: false);

        kit.Process(Wire.Rtp(0xC1, 1, 960, 111));

        Assert.Equal(0, kit.Received(0) + kit.Received(1));
        Assert.Equal(1, kit.Transport.Statistics.HeldUnknownSsrcPackets);
    }

    [Fact]
    public async Task Rule5_HeldPackets_AreReplayedInOrderWhenASignaledMappingNamesTheSsrc()
    {
        await using Kit kit = Kit.Create([111, 111], midExtension: false);
        kit.Process(Wire.Rtp(0xC1, 1, 960, 111, fill: 1));
        kit.Process(Wire.Rtp(0xC1, 2, 1920, 111, fill: 2));
        kit.Process(Wire.Rtp(0xC1, 3, 2880, 111, fill: 3));

        Assert.True(kit.Transport.MapRemoteSsrc(0xC1, kit.Receivers[1]));

        Assert.Equal(3, kit.Received(1));
        Assert.Equal(0, kit.Transport.Statistics.HeldUnknownSsrcPackets);
        var sequence = new List<ushort>();
        using var timeout = new CancellationTokenSource(5000);
        for (int i = 0; i < 3; i++)
        {
            using RtpIncomingPacket packet = (await kit.Receivers[1].ReadAsync(timeout.Token))!.Value;
            sequence.Add(packet.Header.SequenceNumber);
        }

        Assert.Equal([1, 2, 3], sequence);
    }

    [Fact]
    public async Task Rule5_HeldPackets_AreReplayedWhenTheDescriptionNamesTheSsrc()
    {
        await using Kit kit = Kit.Create([111, 111], midExtension: false);
        kit.Process(Wire.Rtp(0xC1, 1, 960, 111));

        kit.Transport.Apply(new RtpTransportParameters
        {
            Receivers =
            [
                new RtpReceiverParameters { Receiver = kit.Receivers[0], Codecs = [Codecs.Opus()], RemoteSources = [new RtpRemoteSource(0xC1)] },
                new RtpReceiverParameters { Receiver = kit.Receivers[1], Codecs = [Codecs.Opus()] }
            ]
        });

        Assert.Equal(1, kit.Received(0));
    }

    [Fact]
    public async Task Rule5_HeldPackets_AreDroppedAndCountedAfterTheHoldTime()
    {
        await using Kit kit = Kit.Create([111, 111], midExtension: false, configure: o => o with { UnknownSsrc = new RtpUnknownSsrcOptions { HoldTime = TimeSpan.FromSeconds(1) } });
        kit.Process(Wire.Rtp(0xC1, 1, 960, 111));
        kit.Process(Wire.Rtp(0xC1, 2, 1920, 111));

        kit.Time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(2, kit.Transport.Statistics.HeldUnknownSsrcPackets);
        kit.Time.Advance(TimeSpan.FromMilliseconds(600));

        Assert.Equal(0, kit.Transport.Statistics.HeldUnknownSsrcPackets);
        Assert.Equal(2, kit.Transport.Statistics.DroppedUnknownSsrcPackets);
    }

    [Fact]
    public async Task Rule5_AtMostMaxHeldPackets_AreHeld_TheOldestGoesFirst()
    {
        await using Kit kit = Kit.Create([111, 111], midExtension: false, configure: o => o with { UnknownSsrc = new RtpUnknownSsrcOptions { MaxHeldPackets = 3 } });

        for (ushort i = 1; i <= 5; i++)
        {
            kit.Process(Wire.Rtp(0xC1, i, i * 960u, 111));
        }

        Assert.Equal(3, kit.Transport.Statistics.HeldUnknownSsrcPackets);
        Assert.Equal(2, kit.Transport.Statistics.DroppedUnknownSsrcPackets);
        kit.Transport.MapRemoteSsrc(0xC1, kit.Receivers[0]);
        using RtpIncomingPacket first = (await kit.Receivers[0].ReadAsync(new CancellationTokenSource(5000).Token))!.Value;
        Assert.Equal(3, first.Header.SequenceNumber);
    }

    [Fact]
    public async Task Rule5_WithNoHoldingConfigured_AnUnknownSsrcIsDroppedAtOnce()
    {
        await using Kit kit = Kit.Create([111, 111], midExtension: false, configure: o => o with { UnknownSsrc = new RtpUnknownSsrcOptions { MaxHeldPackets = 0 } });

        kit.Process(Wire.Rtp(0xC1, 1, 960, 111));

        Assert.Equal(0, kit.Transport.Statistics.HeldUnknownSsrcPackets);
        Assert.Equal(1, kit.Transport.Statistics.DroppedUnknownSsrcPackets);
    }

    [Fact]
    public async Task AnRtcpSdesMidItem_BindsTheSsrc_ButNeverOverridesAnRtpMidBinding()
    {
        await using Kit kit = Kit.Create([111, 111]);

        kit.Process(Wire.Sdes(0xD1, "peer", mid: "1"));
        kit.Process(Wire.Rtp(0xD1, 1, 960, 111));
        Assert.Equal(1, kit.Received(1));

        kit.Process(WithMid(0xD2, 1, 111, "0"));
        kit.Process(Wire.Sdes(0xD2, "peer", mid: "1"));
        kit.Process(Wire.Rtp(0xD2, 2, 1920, 111));

        Assert.Equal(2, kit.Received(0));
        Assert.Equal(1, kit.Received(1));
        Assert.Same(kit.Receivers[0], kit.Transport.FindReceiver(0xD2));
    }

    [Fact]
    public async Task AByeRemovesALearnedRoute_AfterTheStragglerDelay_ButNotADescriptionRoute()
    {
        await using Kit kit = Kit.Create([111, 112], remoteSsrcs: [[0xB1], []], midExtension: false);
        kit.Process(Wire.Rtp(0xC1, 1, 960, 112));
        Assert.Same(kit.Receivers[1], kit.Transport.FindReceiver(0xC1));
        Assert.Same(kit.Receivers[0], kit.Transport.FindReceiver(0xB1));

        kit.Process(Wire.Bye(0xC1, 0xB1));
        kit.Process(Wire.Rtp(0xC1, 2, 1920, 112));                 // a straggler still routes
        Assert.Equal(2, kit.Received(1));
        kit.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Same(kit.Receivers[1], kit.Transport.FindReceiver(0xC1));
        kit.Time.Advance(TimeSpan.FromSeconds(1.5));

        Assert.Null(kit.Transport.FindReceiver(0xC1));
        Assert.Same(kit.Receivers[0], kit.Transport.FindReceiver(0xB1));
        Assert.Equal(2, RtpTransportLimits.ByeStragglerDelay.TotalSeconds);
    }

    [Fact]
    public async Task RemovingAReceiver_RemovesItsRoutes_AndCompletesIt()
    {
        await using Kit kit = Kit.Create([111, 112], remoteSsrcs: [[0xB1], []], midExtension: false);

        Assert.True(kit.Transport.RemoveReceiver(kit.Receivers[0]));

        Assert.Null(kit.Transport.FindReceiver(0xB1));
        Assert.True(kit.Receivers[0].IsCompleted);
        Assert.Null(await kit.Receivers[0].ReadAsync());
        Assert.False(kit.Transport.RemoveReceiver(kit.Receivers[0]));
    }

    [Fact]
    public async Task ASectionSetByApply_TakesTheMidAndPayloadTypesOfTheNewState()
    {
        await using Kit kit = Kit.Create([111]);

        Assert.Equal("0", kit.Receivers[0].Mid);
        kit.Process(WithMid(0xE1, 1, 111, "0"));
        Assert.Equal(1, kit.Received(0));
        Assert.Equal(1, kit.Receivers[0].Statistics.PacketsReceived);
        Assert.Equal(12 + 4 + 4 + 20, kit.Receivers[0].Statistics.BytesReceived);
    }
}
