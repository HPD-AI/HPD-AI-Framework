#nullable enable

using System.Net;
using HPD.Audio.Calls;
using HPD.Audio.Rtp;
using HPD.Audio.WebRTC;
using HPD.RealtimeMedia;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// DTMF on calls (design T-S5 3.4): telephone-event in WebRTC descriptions with Chrome's numbers, RFC 4733 digits
/// between two calls, in-band digits on G.711 without telephone-event, and in-band detection on the receiving call.
/// </summary>
[Collection(RealtimeTimingCollection.Name)]
public sealed class WebRtcAudioCallDtmfTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static WebRtcAudioCallOptions Options => RealtimeMediaDefaults.WebRtc with
    {
        BindAddress = IPAddress.Loopback,
        RtcpInterval = TimeSpan.FromMilliseconds(200)
    };

    [Fact]
    public async Task Descriptions_OfferTelephoneEventBesideEachCodecClock_AndTheAnswerKeepsOnlyClockMatches()
    {
        WebRtcAudioCallOptions both = Options with { Codecs = [RtpAudioCodec.Opus(RtpAudioCodec.Pcmu().Factory), RtpAudioCodec.Pcmu()] };
        await using WebRtcAudioCall offerer = await WebRtcAudioCall.OfferAsync(both);
        Assert.Contains("a=rtpmap:110 telephone-event/48000", offerer.LocalDescription, StringComparison.Ordinal);
        Assert.Contains("a=fmtp:110 0-15", offerer.LocalDescription, StringComparison.Ordinal);
        Assert.Contains("a=rtpmap:126 telephone-event/8000", offerer.LocalDescription, StringComparison.Ordinal);
        Assert.Contains("a=fmtp:126 0-15", offerer.LocalDescription, StringComparison.Ordinal);
        Assert.Contains("m=audio 9 UDP/TLS/RTP/SAVPF 111 0 110 126", offerer.LocalDescription, StringComparison.Ordinal);

        // A PCMU-only answerer keeps telephone-event/8000 and drops /48000 (pjmedia sdp_neg.c:1715-1780).
        await using WebRtcAudioCall answerer = await WebRtcAudioCall.AnswerAsync(offerer.LocalDescription, Options with { Codecs = [RtpAudioCodec.Pcmu()] });
        Assert.Contains("a=rtpmap:126 telephone-event/8000", answerer.LocalDescription, StringComparison.Ordinal);
        Assert.DoesNotContain("telephone-event/48000", answerer.LocalDescription, StringComparison.Ordinal);

        // Without telephone events nothing is added.
        await using WebRtcAudioCall plain = await WebRtcAudioCall.OfferAsync(Options with { Codecs = [RtpAudioCodec.Pcmu()], TelephoneEvents = false });
        Assert.DoesNotContain("telephone-event", plain.LocalDescription, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Descriptions_MoveTelephoneEventOffAPayloadTypeACodecUses()
    {
        WebRtcAudioCallOptions clash = Options with { Codecs = [RtpAudioCodec.L16(8000, payloadType: 126), RtpAudioCodec.Pcmu()] };
        await using WebRtcAudioCall offerer = await WebRtcAudioCall.OfferAsync(clash);
        Assert.Contains("a=rtpmap:126 L16/8000", offerer.LocalDescription, StringComparison.Ordinal);
        Assert.Contains("a=rtpmap:96 telephone-event/8000", offerer.LocalDescription, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SendDtmfAsync_BetweenTwoCalls_ArrivesAsRfc4733Digits()
    {
        (WebRtcAudioCall offerer, WebRtcAudioCall answerer) = await ConnectAsync(Options, Options);
        await using (offerer)
        await using (answerer)
        {
            Assert.True(offerer.CanSendDtmf);
            Assert.True(answerer.CanSendDtmf);
            Task<List<DtmfEvent>> received = ReadDigitsAsync(answerer, 4);
            await offerer.SendDtmfAsync("12#9");

            List<DtmfEvent> digits = await received.WaitAsync(Timeout);
            Assert.Equal("12#9", new string([.. digits.Select(dtmf => DtmfDigits.ToChar(dtmf.Digit))]));
            Assert.All(digits, dtmf => Assert.Equal(DtmfSource.Rfc4733, dtmf.Source));
            Assert.All(digits, dtmf => Assert.InRange(dtmf.Duration!.Value, TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(120)));
        }
    }

    [Fact]
    public async Task WithoutTelephoneEvents_PcmuCallsSendInBandTones_AndADetectingCallReadsThem()
    {
        WebRtcAudioCallOptions pcmu = Options with { Codecs = [RtpAudioCodec.Pcmu()], TelephoneEvents = false };
        (WebRtcAudioCall offerer, WebRtcAudioCall answerer) = await ConnectAsync(pcmu, pcmu with { DetectInBandDtmf = true });
        await using (offerer)
        await using (answerer)
        {
            Assert.Null(offerer.Session!.MediaMap.SendTelephoneEvent);
            Assert.True(offerer.CanSendDtmf);
            Task<List<DtmfEvent>> received = ReadDigitsAsync(answerer, 3);
            _ = DrainAsync(answerer);
            await offerer.SendDtmfAsync("47*");

            List<DtmfEvent> digits = await received.WaitAsync(Timeout);
            Assert.Equal("47*", new string([.. digits.Select(dtmf => DtmfDigits.ToChar(dtmf.Digit))]));
            Assert.All(digits, dtmf => Assert.Equal(DtmfSource.InBand, dtmf.Source));
        }
    }

    [Fact]
    public async Task DtmfModeOff_CallCannotSendDtmf()
    {
        WebRtcAudioCallOptions off = Options with { Dtmf = new RtpDtmfOptions { Mode = RtpDtmfMode.Off } };
        (WebRtcAudioCall offerer, WebRtcAudioCall answerer) = await ConnectAsync(off, Options);
        await using (offerer)
        await using (answerer)
        {
            Assert.False(offerer.CanSendDtmf);
            await Assert.ThrowsAsync<NotSupportedException>(() => offerer.SendDtmfAsync("1").AsTask());
            Assert.True(answerer.CanSendDtmf);
        }
    }

    [Fact]
    public async Task InvalidDtmfOptions_AreRefusedWhenTheCallIsCreated()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            WebRtcAudioCall.OfferAsync(Options with { Dtmf = new RtpDtmfOptions { EndPacketCount = 9 } }));
    }

    private static async Task<(WebRtcAudioCall Offerer, WebRtcAudioCall Answerer)> ConnectAsync(WebRtcAudioCallOptions offererOptions, WebRtcAudioCallOptions answererOptions)
    {
        WebRtcAudioCall offerer = await WebRtcAudioCall.OfferAsync(offererOptions);
        WebRtcAudioCall answerer = await WebRtcAudioCall.AnswerAsync(offerer.LocalDescription, answererOptions);
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        return (offerer, answerer);
    }

    private static async Task<List<DtmfEvent>> ReadDigitsAsync(AudioCall call, int count)
    {
        var digits = new List<DtmfEvent>();
        using var timeout = new CancellationTokenSource(Timeout);
        await foreach (DtmfEvent dtmf in call.ReadDtmfAsync(timeout.Token))
        {
            digits.Add(dtmf);
            if (digits.Count == count)
            {
                break;
            }
        }

        return digits;
    }

    /// <summary>Reads the call's inbound audio so its bounded pipe never fills while the detector runs on it.</summary>
    private static async Task DrainAsync(AudioCall call)
    {
        try
        {
            while ((await call.InboundAudio!.ReadAsync()).HasFrame)
            {
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }
}
