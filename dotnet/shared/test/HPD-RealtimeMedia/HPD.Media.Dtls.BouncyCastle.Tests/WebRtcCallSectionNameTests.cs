#nullable enable

using System.Net;
using HPD.Calls;
using HPD.Calls.Rtp;
using HPD.Calls.WebRTC;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia;
using Xunit;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>The names of a browser call's sections (design V-S8 section 3.2).</summary>
public sealed class WebRtcCallSectionNameTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static WebRtcCallOptions Options => RealtimeMediaDefaults.WebRtc with
    {
        BindAddress = IPAddress.Loopback,
        Codecs = [RtpAudioCodec.Pcmu()],
        Video = new RtpVideoOptions { Codecs = new FakeVideoCodecs() }
    };

    // The offer's sections are 0 voice, 1 camera, 2 screen, 3 screen sound, and the data channel's.
    [Theory]
    [InlineData("1=Camera,2=Camera")]
    [InlineData("0=Voice,3=Voice")]
    [InlineData("0=Camera")]
    [InlineData("1=Voice")]
    [InlineData("2=ScreenAudio")]
    [InlineData("3=Screen")]
    [InlineData("9=Voice")]
    [InlineData("0=9")]
    public async Task AnOfferWithAWrongName_IsAnInvalidRequest(string names)
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options);
        WebRtcCallDescription wrong = offerer.LocalDescription with { Sections = Names(names) };

        CallException refused = await Assert.ThrowsAsync<CallException>(() => WebRtcCall.AnswerAsync(wrong, Options));

        Assert.Equal(CallFailure.InvalidRequest, refused.Reason);
    }

    [Fact]
    public async Task AnAnswerWithAWrongName_IsRefused_AndTheRightOneIsStillTaken()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options);
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options);

        CallException refused = await Assert.ThrowsAsync<CallException>(
            () => offerer.AcceptAnswerAsync(answerer.LocalDescription with { Sections = Names("1=Screen") }));
        Assert.Equal(CallFailure.InvalidRequest, refused.Reason);

        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
    }

    [Fact]
    public async Task ALaterOffer_MayRepeatANameOrLeaveItOut_AndMayNotChangeOrDoubleOne()
    {
        await using var peer = new BrowserPeer();
        WebRtcTransceiver microphone = peer.AddAudio();
        WebRtcTransceiver screen = peer.AddScreen();
        WebRtcCall call = await peer.OfferAsync(Options);
        await peer.ConnectedAsync();
        Assert.Equal(WebRtcSectionKind.Screen, peer.AnswerNames[screen.Mid]);

        // Left out: it is still the screen, and the new video section beside it is the camera.
        peer.Names.Clear();
        WebRtcTransceiver camera = peer.AddVideo();
        await peer.OfferAsync();
        Assert.Equal(WebRtcSectionKind.Screen, peer.AnswerNames[screen.Mid]);
        Assert.Equal(WebRtcSectionKind.Camera, peer.AnswerNames[camera.Mid]);
        Assert.Equal(WebRtcSectionKind.Voice, peer.AnswerNames[microphone.Mid]);

        // A further video section, to be refused under a name a living section has.
        WebRtcTransceiver further = peer.AddVideo();
        WebRtcLocalOffer offer = await peer.Connection.CreateOfferAsync();
        WebRtcCallDescription before = call.LocalDescription;
        foreach (string names in (string[])
        [
            $"{screen.Mid}=Camera",
            $"{further.Mid}=Screen",
            $"{further.Mid}=Camera",
            $"{further.Mid}=Voice"
        ])
        {
            CallException refused = await Assert.ThrowsAsync<CallException>(
                () => call.RenegotiateAsync(new WebRtcCallDescription { Sdp = offer.Description.Sdp, Sections = Names(names) }).WaitAsync(Timeout));
            Assert.Equal(CallFailure.InvalidRequest, refused.Reason);
            Assert.Same(before, call.LocalDescription);
        }

        // Nothing was changed: the same offer, rightly named, is answered, and the further section is not in use.
        WebRtcCallDescription answer = await call.RenegotiateAsync(new WebRtcCallDescription { Sdp = offer.Description.Sdp }).WaitAsync(Timeout);
        Assert.Equal(WebRtcSessionStatus.Success, await peer.Connection.SetRemoteAnswerAsync(answer.Sdp, offer.OfferId));
        Assert.False(answer.Sections.ContainsKey(further.Mid));

        // It has appeared, so a name given to it now does not count.
        peer.Names[further] = WebRtcSectionKind.Screen;
        screen.Stop();
        await peer.OfferAsync();
        Assert.False(peer.AnswerNames.ContainsKey(further.Mid));
        Assert.Equal("inactive", peer.Answered(further));

        // The stopped section's name is free for a new one.
        WebRtcTransceiver again = peer.AddScreen();
        await peer.OfferAsync();
        Assert.Equal(WebRtcSectionKind.Screen, peer.AnswerNames[again.Mid]);
        Assert.Equal(CallState.Connected, call.State);
    }

    [Fact]
    public async Task TheOrderOfTheSectionsSaysNothing_AndAnUnnamedOneIsTheVoiceOrTheCameraWhileNoSectionIs()
    {
        await using var peer = new BrowserPeer();
        WebRtcTransceiver screen = peer.AddScreen();
        WebRtcTransceiver camera = peer.AddVideo();
        WebRtcTransceiver further = peer.AddVideo();
        WebRtcTransceiver sound = peer.AddScreenAudio();
        WebRtcTransceiver microphone = peer.AddAudio();
        WebRtcTransceiver second = peer.AddAudio();

        await peer.OfferAsync(Options);

        Assert.Equal(WebRtcSectionKind.Screen, peer.AnswerNames[screen.Mid]);
        Assert.Equal(WebRtcSectionKind.Camera, peer.AnswerNames[camera.Mid]);
        Assert.Equal(WebRtcSectionKind.ScreenAudio, peer.AnswerNames[sound.Mid]);
        Assert.Equal(WebRtcSectionKind.Voice, peer.AnswerNames[microphone.Mid]);
        Assert.Equal(4, peer.AnswerNames.Count);
        Assert.Equal("inactive", peer.Answered(further));
        Assert.Equal("inactive", peer.Answered(second));
    }

    [Fact]
    public async Task ARestartWithAWrongName_LeavesTheOldCallAsItWas()
    {
        await using var host = new CallHost((_, _) => Task.CompletedTask);
        await using var endpoint = new WebRtcCallEndpoint(host, Options);
        await using WebRtcCall first = await WebRtcCall.OfferAsync(Options);
        WebRtcOfferResponse admitted = await endpoint.HandleOfferAsync(
            new WebRtcOfferRequest { Sdp = first.LocalDescription.Sdp, Sections = first.LocalDescription.Sections });
        Assert.Equal(first.LocalDescription.Sections.OrderBy(named => named.Key), admitted.Sections.OrderBy(named => named.Key));
        Assert.True(host.TryGetCall(admitted.PcId, out Call? old));

        await using WebRtcCall second = await WebRtcCall.OfferAsync(Options);
        CallException refused = await Assert.ThrowsAsync<CallException>(() => endpoint.HandleOfferAsync(
            new WebRtcOfferRequest { Sdp = second.LocalDescription.Sdp, Sections = Names("0=Camera"), PcId = admitted.PcId, RestartPc = true }));

        Assert.Equal(CallFailure.InvalidRequest, refused.Reason);
        Assert.Null(old!.End);
        Assert.True(host.TryGetCall(admitted.PcId, out Call? still));
        Assert.Same(old, still);
    }

    [Fact]
    public async Task FormatParameters_AreWrittenOnTheirSectionAlone_OfferedAndAnswered()
    {
        RtpCodecCapability opus = BrowserPeer.Opus with { SdpFmtpLine = "useinbandfec=1" };
        await using var offering = new BrowserPeer([opus]);
        await using var answering = new BrowserPeer([opus]);
        WebRtcTransceiver first = offering.AddAudio();
        WebRtcTransceiver second = offering.AddAudio();
        second.SetFormatParameters("audio/opus", "stereo=1; useinbandfec=0");

        WebRtcLocalOffer offer = await offering.Connection.CreateOfferAsync();
        Assert.DoesNotContain("stereo=1", Fmtp(offer.Description.Sdp, first.Mid), StringComparison.Ordinal);
        Assert.Contains("stereo=1", Fmtp(offer.Description.Sdp, second.Mid), StringComparison.Ordinal);
        Assert.Contains("useinbandfec=0", Fmtp(offer.Description.Sdp, second.Mid), StringComparison.Ordinal);
        Assert.DoesNotContain("useinbandfec=1", Fmtp(offer.Description.Sdp, second.Mid), StringComparison.Ordinal);
        Assert.Contains("useinbandfec=1", Fmtp(offer.Description.Sdp, first.Mid), StringComparison.Ordinal);

        WebRtcRemoteOfferResult remote = await answering.Connection.SetRemoteOfferAsync(offer.Description.Sdp);
        Assert.Equal(WebRtcSessionStatus.Success, remote.Status);
        WebRtcTransceiver there = Assert.Single(answering.Connection.Transceivers, transceiver => transceiver.Mid == second.Mid);
        there.SetFormatParameters("audio/opus", "sprop-stereo=1;maxaveragebitrate=64000");
        string answer = (await answering.Connection.CreateAnswerAsync()).Sdp;
        Assert.Contains("sprop-stereo=1;maxaveragebitrate=64000", Fmtp(answer, second.Mid), StringComparison.Ordinal);
        Assert.DoesNotContain("sprop-stereo", Fmtp(answer, first.Mid), StringComparison.Ordinal);
        Assert.DoesNotContain("maxaveragebitrate", Fmtp(answer, first.Mid), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FormatParameters_AreRemovedWithNull_AndWrongOnesAreRefused()
    {
        await using var peer = new BrowserPeer([BrowserPeer.Opus]);
        WebRtcTransceiver audio = peer.AddAudio();
        audio.SetFormatParameters("audio/opus", "stereo=1");
        audio.SetFormatParameters("audio/opus", null);

        WebRtcLocalOffer offer = await peer.Connection.CreateOfferAsync();
        Assert.DoesNotContain("stereo=1", offer.Description.Sdp, StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() => audio.SetFormatParameters("video/VP8", "stereo=1"));
        Assert.Throws<ArgumentException>(() => audio.SetFormatParameters("audio/", "stereo=1"));
        Assert.Throws<ArgumentException>(() => audio.SetFormatParameters("audio/opus", "stereo"));
        Assert.Throws<ArgumentException>(() => audio.SetFormatParameters("audio/opus", "stereo=1\r\na=x"));
        audio.Stop();
        Assert.Throws<InvalidOperationException>(() => audio.SetFormatParameters("audio/opus", "stereo=1"));
    }

    private static string Fmtp(string sdp, string mid)
    {
        string section = Assert.Single(sdp.Split("\r\nm="), section => section.Contains($"\r\na=mid:{mid}\r\n", StringComparison.Ordinal));
        return Assert.Single(section.Split("\r\n"), line => line.StartsWith("a=fmtp:111 ", StringComparison.Ordinal));
    }

    // "0=Voice,1=Camera"; a number is the value of no name.
    private static Dictionary<string, WebRtcSectionKind> Names(string names) =>
        names.Split(',').Select(named => named.Split('=')).ToDictionary(named => named[0], named => Enum.Parse<WebRtcSectionKind>(named[1]));
}
