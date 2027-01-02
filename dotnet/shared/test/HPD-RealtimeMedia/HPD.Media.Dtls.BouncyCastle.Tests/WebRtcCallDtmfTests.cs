#nullable enable

using HPD.Calls.Rtp;
using System.Net;
using HPD.Calls;
using HPD.Audio.Rtp;
using HPD.Calls.WebRTC;
using HPD.RealtimeMedia;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// DTMF on calls (design T-S5 3.4): telephone-event in WebRTC descriptions with Chrome's numbers, RFC 4733 digits
/// between two calls, in-band digits on G.711 without telephone-event, and in-band detection on the receiving call.
/// </summary>
[Collection(RealtimeTimingCollection.Name)]
public sealed class WebRtcCallDtmfTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static WebRtcCallOptions Options => RealtimeMediaDefaults.WebRtc with
    {
        BindAddress = IPAddress.Loopback,
        RtcpInterval = TimeSpan.FromMilliseconds(200)
    };

    [Fact]
    public async Task Descriptions_OfferTelephoneEventBesideEachCodecClock_AndTheAnswerKeepsOnlyClockMatches()
    {
        WebRtcCallOptions both = Options with { Codecs = [RtpAudioCodec.Opus(RtpAudioCodec.Pcmu().Factory), RtpAudioCodec.Pcmu()] };
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(both);
        Assert.Contains("a=rtpmap:110 telephone-event/48000", offerer.LocalDescription.Sdp, StringComparison.Ordinal);
        Assert.Contains("a=fmtp:110 0-15", offerer.LocalDescription.Sdp, StringComparison.Ordinal);
        Assert.Contains("a=rtpmap:126 telephone-event/8000", offerer.LocalDescription.Sdp, StringComparison.Ordinal);
        Assert.Contains("a=fmtp:126 0-15", offerer.LocalDescription.Sdp, StringComparison.Ordinal);
        Assert.Contains("m=audio 9 UDP/TLS/RTP/SAVPF 111 0 110 126", offerer.LocalDescription.Sdp, StringComparison.Ordinal);

        // A PCMU-only answerer keeps telephone-event/8000 and drops /48000 (pjmedia sdp_neg.c:1715-1780).
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options with { Codecs = [RtpAudioCodec.Pcmu()] });
        Assert.Contains("a=rtpmap:126 telephone-event/8000", answerer.LocalDescription.Sdp, StringComparison.Ordinal);
        Assert.DoesNotContain("telephone-event/48000", answerer.LocalDescription.Sdp, StringComparison.Ordinal);

        // Without telephone events nothing is added.
        await using WebRtcCall plain = await WebRtcCall.OfferAsync(Options with { Codecs = [RtpAudioCodec.Pcmu()], TelephoneEvents = false });
        Assert.DoesNotContain("telephone-event", plain.LocalDescription.Sdp, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Descriptions_MoveTelephoneEventOffAPayloadTypeACodecUses()
    {
        WebRtcCallOptions clash = Options with { Codecs = [RtpAudioCodec.L16(8000, payloadType: 126), RtpAudioCodec.Pcmu()] };
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(clash);
        Assert.Contains("a=rtpmap:126 L16/8000", offerer.LocalDescription.Sdp, StringComparison.Ordinal);
        Assert.Contains("a=rtpmap:96 telephone-event/8000", offerer.LocalDescription.Sdp, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SendDtmfAsync_BetweenTwoCalls_ArrivesAsRfc4733Digits()
    {
        (WebRtcCall offerer, WebRtcCall answerer) = await ConnectAsync(Options, Options);
        await using (offerer)
        await using (answerer)
        {
            Assert.True(offerer.Dtmf.CanSend);
            Assert.True(answerer.Dtmf.CanSend);
            Task<List<DtmfEvent>> received = ReadDigitsAsync(answerer, 4);
            await offerer.Dtmf.SendAsync("12#9");

            List<DtmfEvent> digits = await received.WaitAsync(Timeout);
            Assert.Equal("12#9", new string([.. digits.Select(dtmf => DtmfDigits.ToChar(dtmf.Digit))]));
            Assert.All(digits, dtmf => Assert.Equal(DtmfSource.Rfc4733, dtmf.Source));
            Assert.All(digits, dtmf => Assert.InRange(dtmf.Duration!.Value, TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(120)));
        }
    }

    [Fact]
    public async Task WithoutTelephoneEvents_PcmuCallsSendInBandTones_AndADetectingCallReadsThem()
    {
        WebRtcCallOptions pcmu = Options with { Codecs = [RtpAudioCodec.Pcmu()], TelephoneEvents = false };
        (WebRtcCall offerer, WebRtcCall answerer) = await ConnectAsync(pcmu, pcmu with { Audio = new CallAudioOptions { DetectInBandDtmf = true } });
        await using (offerer)
        await using (answerer)
        {
            Assert.Null(offerer.GetPipeline(offerer.Audio)!.MediaMap.SendTelephoneEvent);
            Assert.True(offerer.Dtmf.CanSend);
            Task<List<DtmfEvent>> received = ReadDigitsAsync(answerer, 3);
            _ = DrainAsync(answerer);
            await offerer.Dtmf.SendAsync("47*");

            List<DtmfEvent> digits = await received.WaitAsync(Timeout);
            Assert.Equal("47*", new string([.. digits.Select(dtmf => DtmfDigits.ToChar(dtmf.Digit))]));
            Assert.All(digits, dtmf => Assert.Equal(DtmfSource.InBand, dtmf.Source));
        }
    }

    [Fact]
    public async Task DtmfModeOff_CallCannotSendDtmf()
    {
        WebRtcCallOptions off = Options with { Dtmf = new RtpDtmfOptions { Mode = RtpDtmfMode.Off } };
        (WebRtcCall offerer, WebRtcCall answerer) = await ConnectAsync(off, Options);
        await using (offerer)
        await using (answerer)
        {
            Assert.False(offerer.Dtmf.CanSend);
            await Assert.ThrowsAsync<NotSupportedException>(() => offerer.Dtmf.SendAsync("1").AsTask());
            Assert.True(answerer.Dtmf.CanSend);
        }
    }

    [Fact]
    public async Task InvalidDtmfOptions_AreRefusedWhenTheCallIsCreated()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            WebRtcCall.OfferAsync(Options with { Dtmf = new RtpDtmfOptions { EndPacketCount = 9 } }));
    }

    [Fact]
    public async Task ARenegotiationToReceiveOnly_EndsADigitInProgress_WithItsEndPacketsOnTheWire()
    {
        // A receiver that waits a minute for end packets: a digit that completes within seconds arrived with an end packet.
        WebRtcCallOptions waiting = Options with { Dtmf = new RtpDtmfOptions { ReceiveEndTimeout = TimeSpan.FromMinutes(1) } };
        (WebRtcCall offerer, WebRtcCall answerer) = await ConnectAsync(waiting, Options);
        await using (offerer)
        await using (answerer)
        {
            Task<List<DtmfEvent>> received = ReadDigitsAsync(offerer, 1);
            Task sending = answerer.Dtmf.SendAsync("5").AsTask();
            await Task.Delay(40);
            Assert.False(sending.IsCompleted);

            // The peer now only sends: the answering call stops sending. The transport applies the new state before the call's
            // pipeline hears of it, and the digit still ends with its end packets.
            string sendOnly = offerer.LocalDescription.Sdp.Replace("a=sendrecv", "a=sendonly", StringComparison.Ordinal);
            await answerer.RenegotiateAsync(new WebRtcCallDescription { Sdp = sendOnly }).WaitAsync(Timeout);

            await Assert.ThrowsAnyAsync<Exception>(() => sending.WaitAsync(Timeout));
            List<DtmfEvent> digits = await received.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal('5', DtmfDigits.ToChar(Assert.Single(digits).Digit));
        }
    }

    private static async Task<(WebRtcCall Offerer, WebRtcCall Answerer)> ConnectAsync(WebRtcCallOptions offererOptions, WebRtcCallOptions answererOptions)
    {
        WebRtcCall offerer = await WebRtcCall.OfferAsync(offererOptions);
        WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, answererOptions);
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        return (offerer, answerer);
    }

    private static async Task<List<DtmfEvent>> ReadDigitsAsync(Call call, int count)
    {
        var digits = new List<DtmfEvent>();
        using var timeout = new CancellationTokenSource(Timeout);
        await foreach (DtmfEvent dtmf in call.Dtmf.ReadAsync(timeout.Token))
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
    private static async Task DrainAsync(Call call)
    {
        try
        {
            while ((await call.Audio.Inbound!.ReadAsync()).HasFrame)
            {
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }
}
