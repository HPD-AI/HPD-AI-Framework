#nullable enable

using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.RtpTransport;
using HPD.Media.Transport;

namespace HPD.Audio.Rtp.Tests.Pipeline;

/// <summary>
/// The outbound pump's auxiliary packets (design T-S5 2.6) and the packet-time rules: an event packet shares the
/// sequence counter and protector, keeps the audio timeline, and counts in the Sender Report.
/// </summary>
public sealed class RtpAudioOutboundEventTests
{
    private static readonly AudioFormat Pcm8k = new() { SampleRate = 8000, ChannelCount = 1, SampleFormat = AudioSampleFormat.Pcm16 };
    private static readonly EncodedAudioFormat Pcmu = new() { Encoding = AudioEncoding.Pcmu, SampleRate = 8000, ChannelCount = 1, RtpClockRate = 8000 };
    private static readonly EncodedAudioFormat Opus = new() { Encoding = AudioEncoding.Opus, SampleRate = 48000, ChannelCount = 2, RtpClockRate = 48000 };
    private static readonly EncodedAudioFormat L16Mono48 = new() { Encoding = AudioEncoding.L16, SampleRate = 48000, ChannelCount = 1, RtpClockRate = 48000 };
    private static readonly EncodedAudioFormat L16Mono16 = new() { Encoding = AudioEncoding.L16, SampleRate = 16000, ChannelCount = 1, RtpClockRate = 16000 };

    [Fact]
    public async Task WriteEventPacket_SharesTheSequence_KeepsTheTimeline_AndCountsInTheSenderReport()
    {
        var map = new RtpAudioFormatMap(1, [new RtpAudioFormatBinding { PayloadType = 0, EncodedFormat = Pcmu, DefaultPacketTime = TimeSpan.FromMilliseconds(20) }]);
        await using SenderKit kit = SenderKit.Create(SenderKit.Pcmu(), 0x0A0B0C0D, auxiliary: SenderKit.TelephoneEvent());
        var pump = new RtpAudioOutboundPump(new SilentEncoder(Pcm8k, Pcmu), map, kit.Sender, 0, 5000);
        byte[] pcm = new byte[320];

        Assert.Equal(RtpAudioOutboundStatus.Success, pump.ProcessFrame(new AudioFrameView(pcm, Pcm8k, 160)));
        Assert.Equal(5160u, pump.NextTimestamp);

        byte[] payload = new byte[4];
        Assert.True(new RtpTelephoneEvent(5, false, 10, 160).TryWrite(payload));
        Assert.Equal(RtpAudioOutboundStatus.Success, pump.WriteEventPacket(101, payload, 5160, marker: true, timelineTimestamp: 5160));
        Assert.Equal(RtpAudioOutboundStatus.Success, pump.WriteEventPacket(101, payload, 5160, marker: false, timelineTimestamp: 5320));
        Assert.Equal(5160u, pump.NextTimestamp);
        Assert.Equal(5320u, pump.LastTimestamp);

        // After the event the sender moves the timeline past its slots; audio continues there, without a marker.
        pump.NextTimestamp = 5160 + 320;
        Assert.Equal(RtpAudioOutboundStatus.Success, pump.ProcessFrame(new AudioFrameView(pcm, Pcm8k, 160)));

        var written = await kit.WaitForRtpAsync(4);
        Assert.Equal([0, 101, 101, 0], written.Select(packet => (int)packet.Header.PayloadType));
        ushort first = written[0].Header.SequenceNumber;
        Assert.Equal([first, (ushort)(first + 1), (ushort)(first + 2), (ushort)(first + 3)], written.Select(packet => packet.Header.SequenceNumber));
        Assert.Equal([5000u, 5160u, 5160u, 5480u], written.Select(packet => packet.Header.Timestamp));
        Assert.Equal([false, true, false, false], written.Select(packet => packet.Header.Marker));
        Assert.All(written, packet => Assert.Equal(0x0A0B0C0Du, packet.Header.Ssrc));

        RtpSenderStatistics statistics = kit.Sender.GetStatistics(0);
        Assert.Equal(4u, statistics.PacketCount);
        Assert.Equal((uint)(160 + 4 + 4 + 160), statistics.OctetCount);
        Assert.Equal(5480u, pump.LastTimestamp);
        Assert.Equal(8000, pump.LastClockRate);
    }

    [Fact]
    public async Task MarkNextPacket_SetsTheMarkerOnTheNextAudioPacketOnly()
    {
        var map = new RtpAudioFormatMap(1, [new RtpAudioFormatBinding { PayloadType = 0, EncodedFormat = Pcmu }]);
        await using SenderKit kit = SenderKit.Create(SenderKit.Pcmu(), 1);
        var pump = new RtpAudioOutboundPump(new SilentEncoder(Pcm8k, Pcmu), map, kit.Sender, 0);
        byte[] pcm = new byte[320];

        pump.MarkNextPacket();
        Assert.Equal(RtpAudioOutboundStatus.Success, pump.ProcessFrame(new AudioFrameView(pcm, Pcm8k, 160)));
        Assert.Equal(RtpAudioOutboundStatus.Success, pump.ProcessFrame(new AudioFrameView(pcm, Pcm8k, 160)));

        var packets = await kit.WaitForRtpAsync(2);
        Assert.Equal([true, false], packets.Select(packet => packet.Header.Marker));
    }

    [Theory]
    [InlineData(30, null, 30)]
    [InlineData(25, null, 20)]
    [InlineData(5, null, 10)]
    [InlineData(40, 30, 30)]
    [InlineData(200, null, 180)]
    [InlineData(250, null, 180)]
    [InlineData(20, 5, 20)]
    public void Pcmu_PacketTimeIsAMultipleOf10ThatFitsTheDatagram(int requested, int? maxPacketTime, int expected)
    {
        TimeSpan? max = maxPacketTime is { } value ? TimeSpan.FromMilliseconds(value) : null;
        Assert.Equal(TimeSpan.FromMilliseconds(expected), RtpSendPacketTime.Clamp(TimeSpan.FromMilliseconds(requested), max, Pcmu, 1488));
    }

    [Theory]
    [InlineData(10, 10)]
    [InlineData(20, 20)]
    [InlineData(30, 20)]
    [InlineData(50, 40)]
    [InlineData(60, 60)]
    [InlineData(120, 60)]
    public void Opus_PacketTimeIs10_20_40_Or60(int requested, int expected)
    {
        Assert.Equal(TimeSpan.FromMilliseconds(expected), RtpSendPacketTime.Clamp(TimeSpan.FromMilliseconds(requested), null, Opus, 1488));
    }

    [Fact]
    public void L16_PacketTimeShrinksToFitTheDatagram_ButNotBelow10()
    {
        // 16 kHz mono: 320 bytes per 10 ms, so 40 ms (1280 bytes) fits and 50 ms does not.
        Assert.Equal(TimeSpan.FromMilliseconds(40), RtpSendPacketTime.Clamp(TimeSpan.FromMilliseconds(60), null, L16Mono16, 1488));

        // 48 kHz mono: 960 bytes per 10 ms; 10 ms is the floor, and the codec splits anything larger than 1200 bytes.
        Assert.Equal(TimeSpan.FromMilliseconds(10), RtpSendPacketTime.Clamp(TimeSpan.FromMilliseconds(20), null, L16Mono48, 1488));

        // A protector's expansion shrinks the budget: 180 ms of PCMU (1440 bytes) no longer fits in 1438 bytes.
        Assert.Equal(TimeSpan.FromMilliseconds(170), RtpSendPacketTime.Clamp(TimeSpan.FromMilliseconds(180), null, Pcmu, 1438));
    }

    /// <summary>Encodes a frame to one byte per sample, like G.711.</summary>
    private sealed class SilentEncoder(AudioFormat inputFormat, EncodedAudioFormat outputFormat) : IRealtimeAudioEncoder
    {
        private readonly byte[] encoded = new byte[960];

        public AudioFormat InputFormat { get; } = inputFormat;

        public EncodedAudioFormat OutputFormat { get; } = outputFormat;

        public AudioCodecStatus Encode(in AudioFrameView frame, IEncodedAudioFrameViewSink sink) =>
            sink.TryWrite(new EncodedAudioFrameView(OutputFormat, encoded.AsSpan(0, frame.SamplesPerChannel), frame.Duration))
                ? AudioCodecStatus.Success
                : AudioCodecStatus.SinkBackpressure;
    }
}
