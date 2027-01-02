#nullable enable

using HPD.Media.Tests.Shared;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>The video header extensions (design V-S4 section 3.7) and what a video receiver gets from the transport (sections 3.6 and 3.8).</summary>
public sealed class VideoExtensionAndReceiveTests
{
    private const int OrientationId = 6;
    private const int DelayId = 7;

    private static RtpHeaderExtensionMap Map() => RtpHeaderExtensionMap.Create(
        [
            new RtpHeaderExtension { Id = 1, Uri = RtpHeaderExtension.AudioLevelUri },
            new RtpHeaderExtension { Id = OrientationId, Uri = RtpHeaderExtension.VideoOrientationUri },
            new RtpHeaderExtension { Id = DelayId, Uri = RtpHeaderExtension.PlayoutDelayUri }
        ],
        allowMixed: false);

    private static byte[] Write(in RtpExtensionValues values)
    {
        byte[] packet = Wire.Rtp(Wire.PeerSsrc, 1, 1);
        byte[] destination = new byte[1200];
        Assert.True(RtpHeaderExtensionWriter.TryWrite(Map(), packet, values, default, destination, out int length, out int omitted));
        Assert.Equal(0, omitted);
        return destination[..length];
    }

    private static RtpReceivedExtensionsCopy Read(byte[] packet)
    {
        Assert.True(RtpWire.TryParse(packet, out RtpWireView view));
        RtpReceivedExtensions read = RtpHeaderExtensionReader.Read(Map(), packet, view);
        return new RtpReceivedExtensionsCopy(read.VideoOrientation, read.PlayoutDelay);
    }

    private sealed record RtpReceivedExtensionsCopy(RtpVideoOrientation? Orientation, RtpPlayoutDelay? Delay);

    private static byte[] Element(int id, params byte[] data) => Wire.Rtp(Wire.PeerSsrc, 1, 1, extension: Wire.OneByteExtension((id, data)));

    private static byte[] ElementData(byte[] packet, int id)
    {
        // The one-byte form of RFC 8285 section 4.2, after the fixed header and the four bytes of the block header.
        for (int at = 16; at < packet.Length;)
        {
            if (packet[at] == 0)
            {
                at++;
                continue;
            }

            int length = (packet[at] & 0x0F) + 1;
            if (packet[at] >> 4 == id)
            {
                return packet[(at + 1)..(at + 1 + length)];
            }

            at += 1 + length;
        }

        return [];
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(90, 1)]
    [InlineData(180, 2)]
    [InlineData(270, 3)]
    public void TheOrientation_IsOneByte_WithTheClockwiseRotationInItsLastTwoBits(int degrees, int wire)
    {
        byte[] packet = Write(new RtpExtensionValues { VideoOrientation = new RtpVideoOrientation(degrees) });

        Assert.Equal([(byte)wire], ElementData(packet, OrientationId));
        Assert.Equal(degrees, Read(packet).Orientation!.Value.Degrees);
    }

    [Fact]
    public void TheCameraAndFlipBits_AreIgnored_AndAnotherAngleCannotBeMade()
    {
        Assert.Equal(90, Read(Element(OrientationId, 0b1101)).Orientation!.Value.Degrees);
        Assert.Equal(270, Read(Element(OrientationId, 0xFF)).Orientation!.Value.Degrees);
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtpVideoOrientation(45));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtpVideoOrientation(360));
    }

    [Theory]
    [InlineData(0, 0, "000000")]
    [InlineData(0, 40950, "000FFF")]
    [InlineData(40950, 40950, "FFFFFF")]
    [InlineData(100, 2000, "00A0C8")]
    [InlineData(109, 2009, "00A0C8")]
    public void ThePlayoutDelay_IsTwoTwelveBitNumbersOfTenMilliseconds(int min, int max, string wire)
    {
        var delay = new RtpPlayoutDelay(TimeSpan.FromMilliseconds(min), TimeSpan.FromMilliseconds(max));
        byte[] packet = Write(new RtpExtensionValues { PlayoutDelay = delay });

        Assert.Equal(wire, Convert.ToHexString(ElementData(packet, DelayId)));
        Assert.Equal(delay, Read(packet).Delay);
    }

    [Fact]
    public void APlayoutDelayOutOfRange_CannotBeMade()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtpPlayoutDelay(TimeSpan.FromMilliseconds(-1), TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtpPlayoutDelay(TimeSpan.Zero, TimeSpan.FromMilliseconds(40951)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtpPlayoutDelay(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void HostileValues_AreNotRead()
    {
        Assert.Null(Read(Element(DelayId, 0x0C, 0x80, 0x0A)).Delay);                 // minimum 200 above maximum 10
        Assert.Null(Read(Element(DelayId, 0x00, 0x00)).Delay);
        Assert.Null(Read(Element(DelayId, 0x00, 0x00, 0x01, 0x02)).Delay);
        Assert.Null(Read(Element(OrientationId, 0x01, 0x02)).Orientation);
        Assert.Null(Read(Element(OrientationId + 8, 0x01)).Orientation);            // an identifier nobody negotiated
    }

    [Fact]
    public void WhatIsNotNegotiated_IsNotWritten()
    {
        byte[] packet = Wire.Rtp(Wire.PeerSsrc, 1, 1);
        byte[] destination = new byte[1200];
        var values = new RtpExtensionValues { VideoOrientation = new RtpVideoOrientation(90), PlayoutDelay = new RtpPlayoutDelay(TimeSpan.Zero, TimeSpan.Zero) };

        Assert.True(RtpHeaderExtensionWriter.TryWrite(RtpHeaderExtensionMap.Empty, packet, values, default, destination, out int length, out _));

        Assert.Equal(packet.Length, length);
    }

    private const int DescriptorId = 9;

    private static RtpHeaderExtension Descriptor { get; } = new() { Id = DescriptorId, Uri = RtpHeaderExtension.DependencyDescriptorUri };

    [Theory]
    [InlineData(3, false, true)]
    [InlineData(16, false, true)]
    [InlineData(17, false, false)]
    [InlineData(3, true, true)]
    [InlineData(17, true, true)]
    [InlineData(32, true, true)]
    public void ADependencyDescriptor_IsCarriedAsItIs_InTwoByteElementsWhenItIsLong(int length, bool allowMixed, bool written)
    {
        byte[] bytes = [.. Enumerable.Range(1, length).Select(static i => (byte)i)];
        RtpHeaderExtensionMap map = RtpHeaderExtensionMap.Create([Descriptor, new RtpHeaderExtension { Id = OrientationId, Uri = RtpHeaderExtension.VideoOrientationUri }], allowMixed);
        var values = new RtpExtensionValues { DependencyDescriptor = new RtpExtensionBytes(bytes), VideoOrientation = new RtpVideoOrientation(90) };
        byte[] packet = new byte[200];

        Assert.True(RtpHeaderExtensionWriter.TryWrite(map, Wire.Rtp(Wire.PeerSsrc, 1, 1), values, default, packet, out int total, out int omitted));
        Assert.Equal(written ? 0 : 1, omitted);
        Assert.True(RtpWire.TryParse(packet.AsSpan(0, total), out RtpWireView view));
        RtpReceivedExtensions read = RtpHeaderExtensionReader.Read(map, packet.AsSpan(0, total), view);

        Assert.Equal(written ? bytes : [], read.DependencyDescriptor.ToArray());
        Assert.Equal(90, read.VideoOrientation!.Value.Degrees);
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtpExtensionBytes(new byte[33]));
    }

    [Fact]
    public async Task AReceivedDependencyDescriptor_IsHandedOnWhole_HoweverLong()
    {
        TransportKit kit = TransportKit.Create(RtpKeying.None, negotiate: false);
        await using TransportKit _ = kit;
        RtpReceiver video = kit.Transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Video });
        kit.Transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = [Descriptor],
            AllowMixedHeaderExtensions = true,
            Receivers =
            [
                new RtpReceiverParameters
                {
                    Receiver = video,
                    Codecs = [new RtpCodecParameters { PayloadType = 111, MimeType = "video/VP9", ClockRate = 90_000 }],
                    RemoteSources = [new RtpRemoteSource(Wire.PeerSsrc)],
                },
            ],
        });
        using var timeout = new CancellationTokenSource(5000);

        // Nine layers in one structure are some ninety bytes.
        byte[] bytes = [.. Enumerable.Range(1, 95).Select(static i => (byte)i)];
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 1, 1, extension: [DescriptorId, 95, .. bytes, 0, 0, 0], extensionProfile: 0x1000));
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 2, 1));
        using RtpIncomingPacket first = (await video.ReadAsync(timeout.Token))!.Value;
        using RtpIncomingPacket second = (await video.ReadAsync(timeout.Token))!.Value;

        Assert.Equal(bytes, first.DependencyDescriptor.ToArray());
        Assert.True(second.DependencyDescriptor.IsEmpty);
    }

    private static (TransportKit Kit, RtpReceiver Receiver) VideoReceiving(Func<RtpTransportOptions, RtpTransportOptions>? configure = null)
    {
        TransportKit kit = TransportKit.Create(RtpKeying.None, configure, negotiate: false);
        RtpReceiver video = kit.Transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Video });
        kit.Transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions =
            [
                new RtpHeaderExtension { Id = OrientationId, Uri = RtpHeaderExtension.VideoOrientationUri },
                new RtpHeaderExtension { Id = DelayId, Uri = RtpHeaderExtension.PlayoutDelayUri }
            ],
            Receivers =
            [
                new RtpReceiverParameters
                {
                    Receiver = video,
                    Codecs = [new RtpCodecParameters { PayloadType = 111, MimeType = "video/VP8", ClockRate = 90_000, RtcpFeedback = [RtpRtcpFeedback.Nack] }],
                    RemoteSources = [new RtpRemoteSource(Wire.PeerSsrc)]
                }
            ]
        });
        return (kit, video);
    }

    [Fact]
    public async Task AReceivedPacket_CarriesItsOrientationAndPlayoutDelay()
    {
        (TransportKit kit, RtpReceiver receiver) = VideoReceiving();
        await using TransportKit _ = kit;

        kit.Process(Wire.Rtp(Wire.PeerSsrc, 1, 1, extension: Wire.OneByteExtension((OrientationId, [2]), (DelayId, [0x00, 0x10, 0x02]))));
        using RtpIncomingPacket packet = (await receiver.ReadAsync(new CancellationTokenSource(5000).Token))!.Value;

        Assert.Equal(180, packet.Extensions.VideoOrientation!.Value.Degrees);
        Assert.Equal(new RtpPlayoutDelay(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20)), packet.Extensions.PlayoutDelay);
    }

    [Theory]
    [InlineData(null, 2048)]
    [InlineData(300, 300)]
    public async Task AVideoReceiver_BuffersItsOwnCapacity(int? configured, int capacity)
    {
        (TransportKit kit, RtpReceiver receiver) = VideoReceiving(configured is { } value ? o => o with { VideoReceiveCapacity = value, AudioReceiveCapacity = 4 } : null);
        await using TransportKit _ = kit;

        for (ushort sequence = 1; sequence <= capacity + 5; sequence++)
        {
            kit.Process(Wire.Rtp(Wire.PeerSsrc, sequence, sequence));
        }

        Assert.Equal(5, receiver.Statistics.PacketsDropped);
    }

    [Fact]
    public async Task StopRepairBefore_ForgetsTheMissingNumbersBeforeTheGivenOne_OfThatReceiversSsrcOnly()
    {
        (TransportKit kit, RtpReceiver receiver) = VideoReceiving();
        await using TransportKit _ = kit;
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 65534, 1));
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 3, 2));                                  // 65535, 0, 1 and 2 are missing
        int Missing() => kit.Transport.ReceiveFeedback.MissingCount(Wire.PeerSsrc);
        Assert.Equal(4, Missing());
        await SendPathTests.WaitUntilAsync(() => RepairKit.Nacks(kit.Path.Sent).Count == 1);    // the first request goes at once

        kit.Receiver.StopRepairBefore(Wire.PeerSsrc, 1);                             // another receiver's SSRC: nothing
        Assert.Equal(4, Missing());
        receiver.StopRepairBefore(Wire.PeerSsrc + 1, 1);
        Assert.Equal(4, Missing());

        receiver.StopRepairBefore(Wire.PeerSsrc, 1);                                  // across the rollover
        Assert.Equal(2, Missing());
        int before = kit.Path.SentCount;
        for (int i = 0; i < 20; i++)
        {
            await RepairKit.StepAsync(kit.Time, kit.Path, TimeSpan.FromMilliseconds(10));
        }

        List<ushort> asked = [.. RepairKit.Nacks([.. kit.Path.Sent.Skip(before)]).SelectMany(static n => n.Sequences)];
        Assert.NotEmpty(asked);
        Assert.All(asked, static number => Assert.InRange(number, (ushort)1, (ushort)2));
    }

    [Fact]
    public async Task RoundTripTime_IsNullUntilOneIsMeasured()
    {
        await using TransportKit kit = TransportKit.Create();
        Assert.Null(kit.Receiver.RoundTripTime);

        kit.Transport.ReportIceRoundTrip(TimeSpan.FromMilliseconds(80));

        Assert.Equal(TimeSpan.FromMilliseconds(80), kit.Receiver.RoundTripTime);
    }
}
