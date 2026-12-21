#nullable enable

using System.Net;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls;
using HPD.Calls.Rtp;
using HPD.Calls.WebRTC;
using HPD.Media.RtpTransport;
using HPD.RealtimeMedia;
using Xunit;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>A circuit breaker stop ends a WebRTC call as <see cref="CallFailure.MediaCongested"/> (V-S2 design section 4.5), as it does a SIP call.</summary>
public sealed class WebRtcCallCircuitBreakerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static WebRtcCallOptions Options => RealtimeMediaDefaults.WebRtc with
    {
        BindAddress = IPAddress.Loopback,
        Codecs = [RtpAudioCodec.Pcmu()],
        TelephoneEvents = false,
        RtcpInterval = TimeSpan.FromMilliseconds(200)
    };

    /// <summary>
    /// A real stop: the answerer sends no RTCP (a five-minute interval; PCMU asks for no congestion feedback), so the offerer's breaker trips on the RTCP
    /// timeout (RFC 8083 section 4.1, about fifteen seconds of real time) once the call has sent media.
    /// </summary>
    [Fact]
    public async Task ARealBreakerStop_FailsTheCall_WithMediaCongested_AndItsWireName()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options);
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options with { RtcpInterval = TimeSpan.FromMinutes(5) });
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);

        using var stop = new CancellationTokenSource();
        Task sending = SendAsync(offerer.Audio.Outbound!, stop.Token);
        await offerer.WaitForEndAsync().WaitAsync(TimeSpan.FromSeconds(60));
        stop.Cancel();
        await sending;

        Assert.Equal(CallState.Failed, offerer.State);
        Assert.Equal(CallFailure.MediaCongested, offerer.Failure);
        Assert.Equal("media_congested", CallMetrics.FailureName(offerer.Failure!.Value));
        Assert.NotEqual(CallFailure.MediaCongested, answerer.Failure);
    }

    private static async Task SendAsync(IAudioSink sink, CancellationToken cancellationToken)
    {
        AudioFormat format = sink.PreferredFormat!.Value;
        int samples = format.SampleRate / 50;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                _ = sink.TryWrite(new AudioFrame { Data = new byte[samples * format.ChannelCount * 2], Format = format, SamplesPerChannel = samples });
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Fact]
    public async Task ABreakerStop_OfACallThatIsClosing_FailsNothing()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options);
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options);
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);

        await offerer.HangUpAsync();
        offerer.PeerConnection.RaiseTransportAlertForTesting(RtpTransportAlert.CircuitBreaker);
        await Task.Delay(200);

        Assert.Equal(CallEnd.HungUp, offerer.End);
        Assert.Null(offerer.Failure);
    }
}
