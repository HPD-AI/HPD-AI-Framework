#nullable enable

using HPD.Media.Sdp;
using HPD.Video.Codecs;
using static HPD.Media.Rtp.Video.Sdp.Tests.Vectors.SdpVectors;

namespace HPD.Media.Rtp.Video.Sdp.Tests.Vectors;

public sealed class H264RuleTests
{
    private static bool Matches(string? offered, string? local)
    {
        ISdpFormatRules rules = VideoSdpFormatRules.Default.Find("H264");
        return rules.TryMatch(Format(100, "H264", offered), Format(100, "H264", local));
    }

    private static string? AnswerOf(string? offered, string? local)
    {
        Assert.True(Answer(Offer(Format(100, "H264", offered)), Local(Format(96, "H264", local)), out SdpMediaSection answer));
        return FmtpOf(answer, 100);
    }

    // RFC 6184 section 8.1, Table 5, and Constrained High.
    [Theory]
    [InlineData("42e01f", H264Profile.ConstrainedBaseline)]
    [InlineData("42c01f", H264Profile.ConstrainedBaseline)]
    [InlineData("4d801f", H264Profile.ConstrainedBaseline)]
    [InlineData("58c01f", H264Profile.ConstrainedBaseline)]
    [InlineData("42001f", H264Profile.Baseline)]
    [InlineData("42801f", H264Profile.Baseline)]
    [InlineData("58801f", H264Profile.Baseline)]
    [InlineData("4d001f", H264Profile.Main)]
    [InlineData("64001f", H264Profile.High)]
    [InlineData("640c1f", H264Profile.ConstrainedHigh)]
    [InlineData("f4001f", H264Profile.PredictiveHigh444)]
    [InlineData("42E01F", H264Profile.ConstrainedBaseline)]
    public void TheProfileClassOfAProfileLevelId(string id, H264Profile profile)
    {
        Assert.True(VideoSdpParameters.TryReadH264Parameters("profile-level-id=" + id, out H264Parameters parameters));
        Assert.Equal(profile, parameters.Profile);
        Assert.Equal(H264Level.Level3_1, parameters.Level);
    }

    [Theory]
    [InlineData("profile-level-id=")]
    [InlineData("profile-level-id=42e0")]
    [InlineData("profile-level-id=42e01f00")]
    [InlineData("profile-level-id=zze01f")]
    [InlineData("profile-level-id=+2e01f")]
    [InlineData("profile-level-id=6e001f")]
    [InlineData("profile-level-id=58001f")]
    [InlineData("profile-level-id=42e001")]
    [InlineData("profile-level-id=42e11f")]
    [InlineData("packetization-mode=2;profile-level-id=42e01f")]
    [InlineData("packetization-mode=x")]
    public void AnUnreadableFmtpMatchesNothing(string fmtp)
    {
        Assert.False(VideoSdpParameters.TryReadH264Parameters(fmtp, out _));
        Assert.False(Matches(fmtp, fmtp));
        Assert.False(Matches(fmtp, H264("42e01f")));
        Assert.False(Matches(H264("42e01f"), fmtp));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void TheDefaultsAreBaselineLevel1AndMode0(string? fmtp)
    {
        Assert.True(VideoSdpParameters.TryReadH264Parameters(fmtp, out H264Parameters parameters));
        Assert.Equal(
            new H264Parameters { Profile = H264Profile.Baseline, Level = H264Level.Level1, Mode = H264PacketizationMode.SingleNal },
            parameters);
    }

    [Theory]
    [InlineData("level-asymmetry-allowed=1", true)]
    [InlineData("level-asymmetry-allowed=0", false)]
    [InlineData("level-asymmetry-allowed=true", false)]
    [InlineData("level-asymmetry-allowed", false)]
    [InlineData("level-asymmetry-allowed=01", false)]
    public void LevelAsymmetryIsAllowedOnlyByTheLiteral1(string fmtp, bool allowed)
    {
        Assert.True(VideoSdpParameters.TryReadH264Parameters(fmtp, out H264Parameters parameters));
        Assert.Equal(allowed, parameters.LevelAsymmetryAllowed);
    }

    [Theory]
    [InlineData("42001f", "42001f", true)]
    [InlineData("42e01f", "42c00a", true)]
    [InlineData("4d801f", "42e01f", true)]
    [InlineData("58c01f", "42e01f", true)]
    [InlineData("42001f", "42e01f", false)]
    [InlineData("4d001f", "42e01f", false)]
    [InlineData("640c1f", "64001f", false)]
    [InlineData("64001f", "640c1f", false)]
    public void FormatsMatchByProfileClass(string offered, string local, bool matches)
    {
        Assert.Equal(matches, Matches(H264(offered), H264(local)));
    }

    [Fact]
    public void FormatsMatchByEqualPacketizationModeAndClock()
    {
        Assert.False(Matches(H264("42e01f", mode: 0), H264("42e01f", mode: 1)));
        Assert.True(Matches("profile-level-id=42e01f", H264("42e01f", mode: 0)));
        Assert.False(Matches("profile-level-id=42e01f", H264("42e01f", mode: 1)));
        Assert.True(Matches(null, null));
        Assert.False(Matches("packetization-mode=1", null));
        Assert.True(Matches("packetization-mode=1", "packetization-mode=1"));
        SdpMediaFormat other = Format(100, "H264") with { RtpMap = new SdpRtpMap { PayloadType = 100, EncodingName = "H264", ClockRate = 8000 } };
        Assert.False(VideoSdpFormatRules.Default.Find("H264").TryMatch(other, Format(96, "H264")));
    }

    [Theory]
    // Both allow asymmetry: the local level, higher or lower than the offer's.
    [InlineData("42e01f", true, "42e015", true, "42e015")]
    [InlineData("42e015", true, "42e01f", true, "42e01f")]
    // Either side does not: the lower level.
    [InlineData("42e01f", false, "42e015", true, "42e015")]
    [InlineData("42e015", false, "42e01f", true, "42e015")]
    [InlineData("42e01f", true, "42e015", false, "42e015")]
    [InlineData("42e015", true, "42e01f", false, "42e015")]
    [InlineData("42e015", false, "42e01f", false, "42e015")]
    // The offer's profile bytes are kept, whatever the local ones.
    [InlineData("42c01f", true, "42e01f", true, "42c01f")]
    [InlineData("4d801f", true, "42e015", true, "4d8015")]
    public void TheAnswerCopiesTheOffersProfileBytesAndNegotiatesTheLevel(
        string offered, bool offeredAsymmetry, string local, bool localAsymmetry, string answered)
    {
        Assert.Equal(
            H264(answered),
            AnswerOf(H264(offered, asymmetry: offeredAsymmetry), localAsymmetry ? H264(local) : "level-asymmetry-allowed=0;" + H264(local, asymmetry: false)));
    }

    [Theory]
    [InlineData("42f00b", H264Level.Level1b)]
    [InlineData("42100b", H264Level.Level1b)]
    [InlineData("42e00b", H264Level.Level1_1)]
    [InlineData("42e009", H264Level.Level1b)]
    [InlineData("640009", H264Level.Level1b)]
    [InlineData("64000b", H264Level.Level1_1)]
    public void Level1bIsReadApartFromLevel11(string id, H264Level level)
    {
        Assert.True(VideoSdpParameters.TryReadH264Parameters("profile-level-id=" + id, out H264Parameters parameters));
        Assert.Equal(level, parameters.Level);
    }

    [Theory]
    // Level 1b is below 1.1 and above 1.
    [InlineData("42f00b", "42e01f", "42f00b")]
    [InlineData("42e01f", "42f00b", "42f00b")]
    [InlineData("42e00b", "42f00b", "42f00b")]
    [InlineData("42f00b", "42e00b", "42f00b")]
    [InlineData("42f00b", "42e00a", "42e00a")]
    [InlineData("42e00b", "42e01f", "42e00b")]
    [InlineData("42e01f", "42e00b", "42e00b")]
    [InlineData("64001f", "640009", "640009")]
    [InlineData("640009", "64001f", "640009")]
    [InlineData("64001f", "64000b", "64000b")]
    public void Level1bSortsBetweenLevel1AndLevel11(string offered, string local, string answered)
    {
        Assert.Equal(H264(answered), AnswerOf(H264(offered, asymmetry: false), H264(local)));
    }

    [Fact]
    public void WithAsymmetryTheConstraintFlagFollowsTheLocalLevel()
    {
        Assert.Equal(H264("42e01f"), AnswerOf(H264("42f00b"), H264("42e01f")));
        Assert.Equal(H264("42e00b"), AnswerOf(H264("42f00b"), H264("42e00b")));
        Assert.Equal(H264("42f00b"), AnswerOf(H264("42e00b"), H264("42f00b")));
    }

    [Fact]
    public void AnAbsentProfileLevelIdIsAnsweredOnlyWhenOneSideHasOne()
    {
        Assert.Equal("level-asymmetry-allowed=1;packetization-mode=0", AnswerOf(null, null));
        Assert.Equal("packetization-mode=1;level-asymmetry-allowed=1", AnswerOf("packetization-mode=1", "packetization-mode=1"));
        Assert.Equal(H264("42000a", mode: 0), AnswerOf(null, H264("42001f", mode: 0)));
        Assert.Equal("level-asymmetry-allowed=1;packetization-mode=0;profile-level-id=42000a", AnswerOf("profile-level-id=42001f", null));
    }

    [Fact]
    public void TheAnswerKeepsTheLocalParameterOrderAndIsExplicit()
    {
        Assert.Equal(
            "packetization-mode=1;profile-level-id=42e01f;level-asymmetry-allowed=1",
            AnswerOf(H264("42e01f"), "packetization-mode=1;profile-level-id=42e01f"));
        Assert.Equal(
            "profile-level-id=42e01f;max-fs=3600;level-asymmetry-allowed=1;packetization-mode=0",
            AnswerOf("profile-level-id=42e01f;max-fs=99", "profile-level-id=42e01f; max-fs=3600 ;"));
    }

    [Fact]
    public void SpropParameterSetsIsNeverAnswered()
    {
        const string Sprop = ";sprop-parameter-sets=Z0IACpZTBYmI,aMljiA==";

        Assert.Equal(H264("42e01f"), AnswerOf(H264("42e01f") + Sprop, H264("42e01f") + Sprop));
    }

    [Theory]
    [InlineData("sps-pps-idr-in-keyframe", true)]
    [InlineData("packetization-mode=1; sps-pps-idr-in-keyframe ;profile-level-id=42e01f", true)]
    [InlineData("SPS-PPS-IDR-IN-KEYFRAME=1", true)]
    [InlineData("packetization-mode=1", false)]
    [InlineData(null, false)]
    public void SpsPpsIdrInKeyFrameIsReadWithOrWithoutAValue(string? fmtp, bool required)
    {
        Assert.Equal(required, VideoSdpParameters.RequiresSpsPpsIdrInKeyFrame(fmtp));
    }
}
