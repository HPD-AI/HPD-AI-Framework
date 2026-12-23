#nullable enable

using HPD.Video.Codecs;

namespace HPD.Media.Rtp.Video.Sdp.Tests.Vectors;

public sealed class ParameterSetTests
{
    // A 1920x1080 SPS of sequence_parameter_set_id 0: header, profile_idc, constraint flags, level_idc, then the rest.
    private const string SpsRest = "8c680780227e5807844235";

    // pic_parameter_set_id 0 and 1 of SPS 0, and 0 of SPS 1.
    private const string Pps = "68ce3c80";
    private const string SecondPps = "685380";
    private const string PpsOfSpsOne = "68a8";

    [Fact]
    public void TheSetsOfTheNegotiatedProfileAndLevelAreReturnedSpsFirst()
    {
        // The list's order is not the order of the result, and there may be any number of sets.
        string peer = Peer("42e01f", Pps, Sps("42c01f"), SecondPps);

        Assert.True(VideoSdpParameters.TryReadParameterSets(peer, Local("42e01f"), out IReadOnlyList<ReadOnlyMemory<byte>> sets));

        Assert.Equal([Sps("42c01f"), Pps, SecondPps], Hex(sets));
        Assert.True(H264Sps.TryParse(sets[0].Span, out H264Sps sps));
        Assert.Equal(H264Level.Level3_1, sps.Level);
    }

    [Theory]
    [InlineData("42e01f", false, "42e028", false)] // Symmetric: the lower of the levels is the peer's.
    [InlineData("42e01f", true, "42e01f", true)]   // Asymmetric, and both at one level.
    [InlineData("42e01f", true, "42e028", false)]  // Asymmetry needs both sides.
    public void TheLevelOfThePeersDirectionIsThePeers(string peerId, bool peerAsymmetry, string localId, bool localAsymmetry)
    {
        string peer = Peer(peerId, Sps("42c01f"), Pps) + Asymmetry(peerAsymmetry);

        Assert.True(VideoSdpParameters.TryReadParameterSets(peer, Local(localId) + Asymmetry(localAsymmetry), out var sets));

        Assert.Equal(2, sets.Count);
    }

    [Theory]
    [InlineData("42e028", false, "42e01f", false)] // Symmetric: the level in use is the local, lower one.
    [InlineData("42e01f", true, "42e028", true)]   // Asymmetric: the peer sends at this side's level.
    [InlineData("42e028", true, "42e01f", true)]
    public void SetsOfADefaultLevelThatIsNotInUseAreIgnored(string peerId, bool peerAsymmetry, string localId, bool localAsymmetry)
    {
        string peer = Peer(peerId, Sps("42c0" + peerId[4..]), Pps) + Asymmetry(peerAsymmetry);

        Assert.True(VideoSdpParameters.TryReadParameterSets(peer, Local(localId) + Asymmetry(localAsymmetry), out var sets));

        Assert.Empty(sets);
    }

    [Fact]
    public void AnotherProfileOnThisSideIgnoresTheSets()
    {
        Assert.True(VideoSdpParameters.TryReadParameterSets(Peer("42e01f", Sps("42c01f"), Pps), Local("64001f"), out var sets));

        Assert.Empty(sets);
    }

    [Theory]
    [InlineData("42c028")] // Another level than profile-level-id.
    [InlineData("42c01e")]
    [InlineData("4d001f")] // Another profile.
    [InlineData("42001f")] // Baseline is not Constrained Baseline.
    public void AnSpsOfAnotherProfileOrLevelIsLeftOutWithItsPps(string profileLevel)
    {
        Assert.True(VideoSdpParameters.TryReadParameterSets(Peer("42e01f", Sps(profileLevel), Pps), Local("42e01f"), out var sets));

        Assert.Empty(sets);
    }

    [Fact]
    public void OfSetsWithOneIdentifierTheLastCounts()
    {
        Assert.True(VideoSdpParameters.TryReadParameterSets(Peer("42e01f", Sps("42c028"), Sps("42c01f"), Pps), Local("42e01f"), out var sets));
        Assert.Equal([Sps("42c01f"), Pps], Hex(sets));

        Assert.True(VideoSdpParameters.TryReadParameterSets(Peer("42e01f", Sps("42c01f"), Sps("42c028"), Pps), Local("42e01f"), out sets));
        Assert.Empty(sets);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("profile-level-id=42e01f;packetization-mode=1")]
    public void NoParameterGivesNoSets(string? peer)
    {
        Assert.True(VideoSdpParameters.TryReadParameterSets(peer, Local("42e01f"), out var sets));

        Assert.Empty(sets);
    }

    public static TheoryData<string> Broken => new()
    {
        "",
        Base64(Sps("42c01f")) + ",",
        "!!!!",
        Base64(Sps("42c01f")) + "," + Base64(Pps).TrimEnd('=') + "x===",
        Base64("6588840010"),                       // An IDR slice is no parameter set.
        Base64("6742c01f"),                         // A truncated SPS.
        Base64("68"),                               // A truncated PPS.
        Base64(Pps),                                // Its SPS is missing.
        Base64(Sps("42c01f")) + "," + Base64(PpsOfSpsOne),
    };

    [Theory]
    [MemberData(nameof(Broken))]
    public void ABrokenListIsRefused(string sprop)
    {
        string peer = "profile-level-id=42e01f;sprop-parameter-sets=" + sprop;

        Assert.False(VideoSdpParameters.TryReadParameterSets(peer, Local("42e01f"), out var sets));
        Assert.Empty(sets);

        // Broken is broken, whether or not the level would let the sets be used.
        Assert.False(VideoSdpParameters.TryReadParameterSets(peer, Local("42e015"), out _));
    }

    [Fact]
    public void AnUnreadableFmtpIsRefused()
    {
        Assert.False(VideoSdpParameters.TryReadParameterSets("profile-level-id=zz", Local("42e01f"), out _));
        Assert.False(VideoSdpParameters.TryReadParameterSets(Peer("42e01f", Sps("42c01f")), "profile-level-id=zz", out _));
    }

    [Fact]
    public void MoreSetsThanTheLimitAreRefused()
    {
        string[] most = [Sps("42c01f"), .. Enumerable.Repeat(Pps, VideoSdpParameters.MaxParameterSets - 1)];

        Assert.True(VideoSdpParameters.TryReadParameterSets(Peer("42e01f", most), Local("42e01f"), out var sets));
        Assert.Equal(2, sets.Count);
        Assert.False(VideoSdpParameters.TryReadParameterSets(Peer("42e01f", [.. most, Pps]), Local("42e01f"), out _));
    }

    [Fact]
    public void MoreBytesThanTheLimitAreRefused()
    {
        // A PPS is read for its identifiers only, so trailing bytes make one of any length.
        string sps = Sps("42c01f");
        string Padded(int length) => Pps + new string('f', (length * 2) - Pps.Length);
        int rest = VideoSdpParameters.MaxParameterSetBytes - (sps.Length / 2);

        Assert.True(VideoSdpParameters.TryReadParameterSets(Peer("42e01f", sps, Padded(rest)), Local("42e01f"), out _));
        Assert.False(VideoSdpParameters.TryReadParameterSets(Peer("42e01f", sps, Padded(rest + 1)), Local("42e01f"), out _));
    }

    private static string Sps(string profileLevel) => "67" + profileLevel + SpsRest;

    private static string Base64(string hex) => Convert.ToBase64String(Convert.FromHexString(hex));

    private static string Peer(string profileLevelId, params string[] sets) =>
        $"packetization-mode=1;profile-level-id={profileLevelId};sprop-parameter-sets={string.Join(',', sets.Select(Base64))}";

    private static string Local(string profileLevelId) => "packetization-mode=1;profile-level-id=" + profileLevelId;

    private static string Asymmetry(bool allowed) => allowed ? ";level-asymmetry-allowed=1" : string.Empty;

    private static string[] Hex(IReadOnlyList<ReadOnlyMemory<byte>> sets) =>
        [.. sets.Select(set => Convert.ToHexStringLower(set.Span))];
}
