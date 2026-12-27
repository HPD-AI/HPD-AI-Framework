#nullable enable

using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;

namespace HPD.Media.Rtp.Video.Sdp.Tests.Vectors;

public sealed class CompositionTests
{
    private static SdpRtpMap Map(byte payloadType, string name, int clockRate = 90000) =>
        new() { PayloadType = payloadType, EncodingName = name, ClockRate = clockRate };

    private static SdpFormatRules Static(params SdpRtpMap[] maps) => SdpFormatRules.Empty.WithStaticPayloadTypes(maps);

    [Fact]
    public void TheAudioRulesWithRtxAndTheVideoRulesCompose()
    {
        SdpFormatRules audioRtxAndVideo = AudioSdpFormatRules.WithRtx.With(VideoSdpFormatRules.Default);
        // Both sides list RTX, with the shared instance.
        SdpFormatRules both = audioRtxAndVideo.With(VideoSdpFormatRules.Default.With("RTX", RtxSdpFormatRules.Instance));

        foreach (SdpFormatRules rules in new[] { audioRtxAndVideo, both })
        {
            Assert.Same(RtxSdpFormatRules.Instance, rules.Find("rtx"));
            Assert.Same(VideoSdpFormatRules.Default.Find("H264"), rules.Find("h264"));
            Assert.Same(VideoSdpFormatRules.Default.Find("VP8"), rules.Find("VP8"));
            Assert.Same(AudioSdpFormatRules.Default.Find("telephone-event"), rules.Find("telephone-event"));
            Assert.True(rules.TryGetStaticPayloadType(8, out SdpRtpMap map));
            Assert.Equal("PCMA", map.EncodingName);
        }

        // The sets composed are unchanged.
        Assert.False(VideoSdpFormatRules.Default.TryGet("rtx", out _));
        Assert.False(VideoSdpFormatRules.Default.TryGetStaticPayloadType(8, out _));
        Assert.False(AudioSdpFormatRules.WithRtx.TryGet("H264", out _));
    }

    [Fact]
    public void DifferentRulesOfOneEncodingAreRefused()
    {
        SdpFormatRules other = SdpFormatRules.Empty.With("h264", SdpCodecFormatRules.Instance);

        Assert.Throws<ArgumentException>(() => VideoSdpFormatRules.Default.With(other));
        Assert.Throws<ArgumentException>(() => other.With(VideoSdpFormatRules.Default));
    }

    [Fact]
    public void StaticPayloadTablesAreUnitedAndAConflictIsRefused()
    {
        SdpFormatRules one = Static(Map(31, "H261"), Map(32, "MPV"));

        SdpFormatRules united = one.With(Static(Map(32, "mpv"), Map(34, "H263")));

        foreach (byte payloadType in new byte[] { 31, 32, 34 })
        {
            Assert.True(united.TryGetStaticPayloadType(payloadType, out _));
        }

        Assert.Throws<ArgumentException>(() => one.With(Static(Map(31, "H263"))));
        Assert.Throws<ArgumentException>(() => one.With(Static(Map(31, "H261", 8000))));
    }

    [Theory]
    [InlineData("a=1; B = two ;flag", "b", true, "two")]
    [InlineData("a=1;a=2", "a", true, "1")]
    [InlineData("a=1;flag", "flag", true, "")]
    [InlineData("ab=1", "a", false, "")]
    [InlineData(null, "a", false, "")]
    public void FmtpParametersAreRead(string? fmtp, string name, bool found, string value)
    {
        Assert.Equal(found, SdpFormatText.TryGetParameter(fmtp, name, out ReadOnlySpan<char> read));
        Assert.Equal(value, read.ToString());
    }
}
