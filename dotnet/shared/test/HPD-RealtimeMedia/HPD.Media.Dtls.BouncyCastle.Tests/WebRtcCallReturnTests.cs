#nullable enable

using System.Diagnostics;
using System.Net;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls;
using HPD.Calls.Rtp;
using HPD.Calls.WebRTC;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia;
using HPD.Media.Dtls.BouncyCastle.Tests.Logging;
using Xunit;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>A peer that lost its connection to a call and comes back to it with a new one (design V-S9 section 3), in real time.</summary>
public sealed class WebRtcCallReturnTests
{
    private const int PcmuPayloadType = 0;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static WebRtcCallOptions Options(FakeVideoCodecs? codecs = null) => RealtimeMediaDefaults.WebRtc with
    {
        BindAddress = IPAddress.Loopback,
        RtcpInterval = TimeSpan.FromMilliseconds(200),
        Codecs = [RtpAudioCodec.Pcmu()],
        TelephoneEvents = false,
        Video = codecs is null ? null : new RtpVideoOptions { Codecs = codecs }
    };

    [Theory]
    [InlineData(12)]
    [InlineData(40)]
    public async Task APeerThatWasAway_ReturnsToTheSameCall_AndAPlaybackGoesOnWhereItWas(int secondsAway)
    {
        var codecs = new FakeVideoCodecs();
        using var lost = new CutRelay();
        using var fresh = new CutRelay();
        await using var first = new BrowserPeer(waits: true) { Offering = CutRelay.WithoutCandidates, Answering = lost.Redirect };
        WebRtcTransceiver audio = first.AddAudio();
        WebRtcTransceiver camera = first.AddVideo();
        WebRtcCall call = await first.OfferAsync(Options(codecs));
        await first.ConnectedAsync();
        first.StartAudio(audio, new Counting());
        BrowserPeer.Received before = first.ReceiveVideo(camera);
        const int Packets = 1000;
        Task<AudioPlaybackResult> playing = call.Audio.PlayAsync(Tone(Packets), Format);
        using var stop = new CancellationTokenSource();
        byte mark = 1;
        Task showing = ShowAsync(call, () => Volatile.Read(ref mark), stop.Token);
        await UntilAsync(() => before.Marks.Contains((byte)1) && lost.Count(DatagramKind.Rtp, payloadType: PcmuPayloadType) > 100, Timeout);
        RtpCallCounters counted = RtpCallCounters.Of(call);
        WebRtcPeerConnection left = call.PeerConnection;

        long cutAt = Stopwatch.GetTimestamp();
        lost.Cut = true;
        await UntilAsync(() => call.State == CallState.Disconnected, TimeSpan.FromSeconds(12));
        await Task.Delay(TimeSpan.FromSeconds(secondsAway) - Stopwatch.GetElapsedTime(cutAt));
        Assert.Equal(CallState.Disconnected, call.State);
        Assert.Null(call.End);
        Volatile.Write(ref mark, (byte)2);

        await using var second = new BrowserPeer(waits: true) { Offering = CutRelay.WithoutCandidates, Answering = fresh.Redirect };
        WebRtcTransceiver nextAudio = second.AddAudio();
        WebRtcTransceiver nextCamera = second.AddVideo();
        await second.ReturnAsync(call);
        await second.Connection.WaitForConnectedAsync().WaitAsync(Timeout);
        await UntilAsync(() => call.State == CallState.Connected, TimeSpan.FromSeconds(5));
        Assert.NotSame(left, call.PeerConnection);
        var heard = new Counting();
        second.StartAudio(nextAudio, heard);
        BrowserPeer.Received after = second.ReceiveVideo(nextCamera);
        await UntilAsync(() => after.Marks.Contains((byte)2) && heard.Frames > 50, TimeSpan.FromSeconds(5));

        AudioPlaybackResult played = await playing.WaitAsync(Timeout);
        Assert.Equal(AudioPlaybackOutcome.Completed, played.Outcome);
        Assert.Equal(TimeSpan.FromSeconds(Packets / 50), played.Played);
        int all = lost.Count(DatagramKind.Rtp, payloadType: PcmuPayloadType) + fresh.Count(DatagramKind.Rtp, payloadType: PcmuPayloadType);
        Assert.InRange(all, Packets - 5, Packets + 5);
        Assert.True(RtpCallCounters.Of(call).SentPictures > counted.SentPictures, "The counters add up over the connections.");
        Assert.Null(call.Failure);
        stop.Cancel();
        await showing;
    }

    [Fact]
    public async Task ThePeersSound_ReachesTheSameReader_AfterItReturned()
    {
        await using var first = new BrowserPeer(waits: true);
        WebRtcTransceiver audio = first.AddAudio();
        WebRtcCall call = await first.OfferAsync(Options());
        await first.ConnectedAsync();
        using var stop = new CancellationTokenSource();
        int read = 0;
        Task reading = Task.Run(async () =>
        {
            await foreach (AudioFrame _ in call.Audio.ReadAsync(stop.Token))
            {
                Interlocked.Increment(ref read);
            }
        });
        using var talking = new CancellationTokenSource();
        Task sending = SendAsync(first.StartAudio(audio, new Counting()).OutboundAudio!, talking.Token);
        await UntilAsync(() => Volatile.Read(ref read) > 20, Timeout);

        // While the old connection still works, as in Firefox when only its data channel failed.
        await using var second = new BrowserPeer(waits: true);
        WebRtcTransceiver next = second.AddAudio();
        await second.ReturnAsync(call);
        await second.Connection.WaitForConnectedAsync().WaitAsync(Timeout);
        talking.Cancel();
        await sending;
        WebRtcPeerConnection old = first.Connection;
        await UntilAsync(() => !ReferenceEquals(call.PeerConnection, old) && call.State == CallState.Connected, TimeSpan.FromSeconds(5));
        int atReturn = Volatile.Read(ref read);
        using var talkingAgain = new CancellationTokenSource();
        sending = SendAsync(second.StartAudio(next, new Counting()).OutboundAudio!, talkingAgain.Token);
        await UntilAsync(() => Volatile.Read(ref read) > atReturn + 20, TimeSpan.FromSeconds(5));
        Assert.False(reading.IsCompleted);
        talkingAgain.Cancel();
        await sending;
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
    }

    [Fact]
    public async Task ThePeerClosesItsOldConnectionOnTheWayBack_WhichIsNoGoodbye()
    {
        await using var first = new BrowserPeer(waits: true);
        first.AddAudio();
        WebRtcCall call = await first.OfferAsync(Options());
        await first.ConnectedAsync();

        // Its new connection is answered and cannot connect yet: the close arrives in between.
        await using var second = new BrowserPeer(waits: true) { Offering = CutRelay.WithoutCandidates, Answering = CutRelay.WithoutCandidates };
        second.AddAudio();
        await second.ReturnAsync(call);
        await first.Connection.DisposeAsync();
        await UntilAsync(() => call.State == CallState.Disconnected, TimeSpan.FromSeconds(5));
        Assert.Null(call.End);

        // A later return takes the place of one that does not get through.
        await using var third = new BrowserPeer(waits: true);
        third.AddAudio();
        await third.ReturnAsync(call);
        await third.Connection.WaitForConnectedAsync().WaitAsync(Timeout);
        await UntilAsync(() => call.State == CallState.Connected, TimeSpan.FromSeconds(5));
        Assert.Null(call.End);

        // And this one is the one in use: its goodbye counts.
        await third.Connection.DisposeAsync();
        await call.WaitForEndAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(CallEnd.RemoteHungUp, call.End);
    }

    [Fact]
    public async Task ACallNobodyReturnsTo_FailsWhenItsTimeIsOver_AndNotBefore()
    {
        using var relay = new CutRelay();
        await using var peer = new BrowserPeer(waits: true) { Offering = CutRelay.WithoutCandidates, Answering = relay.Redirect };
        peer.AddAudio();
        WebRtcCall call = await peer.OfferAsync(Options() with { ReturnTimeout = TimeSpan.FromSeconds(38) });
        await peer.ConnectedAsync();
        using var stop = new CancellationTokenSource();
        Task sending = SendAsync(call.Audio.Outbound!, stop.Token);
        await UntilAsync(() => relay.Count(DatagramKind.Rtp) > 20, Timeout);

        long cutAt = Stopwatch.GetTimestamp();
        relay.Cut = true;
        await Task.Delay(TimeSpan.FromSeconds(31));
        long overAt = Stopwatch.GetTimestamp();
        Assert.Equal(CallState.Disconnected, call.State);
        await call.WaitForEndAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.InRange(Stopwatch.GetElapsedTime(cutAt).TotalSeconds, 32, 39.5);
        Assert.Equal(CallFailure.IceFailed, call.Failure);

        // Past the 30 s nothing at all may be sent (RFC 7675 section 5.1).
        Assert.Equal(0, relay.Count(DatagramKind.Rtp, overAt) + relay.Count(DatagramKind.Rtcp, overAt) + relay.Count(DatagramKind.Stun, overAt));
        stop.Cancel();
        await sending;
    }

    [Fact]
    public async Task AnOfferThatIsRefused_ChangesNothing_AndAnEndedCallTakesNone()
    {
        await using var peer = new BrowserPeer(waits: true);
        peer.AddAudio();
        WebRtcCall call = await peer.OfferAsync(Options());
        await peer.ConnectedAsync();
        WebRtcPeerConnection used = call.PeerConnection;

        await Assert.ThrowsAsync<CallException>(() => call.ReturnAsync(new WebRtcCallDescription { Sdp = "v=0\r\n" }));
        await using var video = new BrowserPeer(waits: true);
        video.AddVideo();
        await Assert.ThrowsAsync<CallException>(() => video.ReturnAsync(call));
        Assert.Same(used, call.PeerConnection);
        Assert.Equal(CallState.Connected, call.State);

        await call.HangUpAsync();
        Assert.False(call.CanReturn);
        await using var late = new BrowserPeer(waits: true);
        late.AddAudio();
        CallException refused = await Assert.ThrowsAsync<CallException>(() => late.ReturnAsync(call));
        Assert.Equal(CallFailure.InvalidState, refused.Reason);
    }

    [Fact]
    public async Task OnlyTheCallsOwnClient_ReturnsThroughTheEndpoint_AndItsHandlerRunsOnce()
    {
        int handled = 0;
        var logs = new CapturingLoggerFactory();
        WebRtcCallOptions options = Options() with { LoggerFactory = logs };
        await using var host = new CallHost((_, ct) =>
        {
            Interlocked.Increment(ref handled);
            return Task.Delay(System.Threading.Timeout.Infinite, ct);
        });
        await using var endpoint = new WebRtcCallEndpoint(host, options);
        var alice = new CallParty { UserId = "alice" };
        await using WebRtcCall first = await WebRtcCall.OfferAsync(Options());
        WebRtcOfferResponse admitted = await OfferAsync(endpoint, first, caller: alice);
        string token = Assert.IsType<string>(admitted.ResumeToken);
        Assert.Equal(64, token.Length);
        await first.WaitForConnectedAsync().WaitAsync(Timeout);
        Assert.True(host.TryGetCall(admitted.PcId, out Call? found));
        var call = Assert.IsType<WebRtcCall>(found);
        await UntilAsync(() => call.CanReturn && Volatile.Read(ref handled) == 1, Timeout);

        // The client shows its token, as HPD's does with its first candidates: from then on nothing goes without it.
        await endpoint.HandleCandidatesAsync(new WebRtcCandidateRequest { PcId = admitted.PcId, Candidates = [], ResumeToken = token });
        await using WebRtcCall stranger = await WebRtcCall.OfferAsync(Options());
        foreach (string? wrong in new[] { null, string.Empty, new string('0', 64), token.ToUpperInvariant(), token[..63] })
        {
            await RefusedAsync(() => OfferAsync(endpoint, stranger, admitted.PcId, restart: true, wrong));
            await RefusedAsync(() => OfferAsync(endpoint, stranger, admitted.PcId, restart: false, wrong));
            await RefusedAsync(() => endpoint.HandleCandidatesAsync(new WebRtcCandidateRequest { PcId = admitted.PcId, Candidates = [], ResumeToken = wrong }));
            await RefusedAsync(() => endpoint.HandleHangUpAsync(new WebRtcHangUpRequest { PcId = admitted.PcId, ResumeToken = wrong }));
        }

        await RefusedAsync(() => OfferAsync(endpoint, stranger, admitted.PcId, restart: true, token, new CallParty { UserId = "bob" }));
        Assert.Equal(CallState.Connected, call.State);
        WebRtcPeerConnection used = call.PeerConnection;

        // And with it the client is back in the same call; nothing says that it is a new one.
        await using WebRtcCall again = await WebRtcCall.OfferAsync(Options());
        WebRtcOfferResponse returned = await OfferAsync(endpoint, again, admitted.PcId, restart: true, token, alice);
        Assert.Equal(admitted.PcId, returned.PcId);
        Assert.Null(returned.ResumeToken);
        await UntilAsync(() => !ReferenceEquals(call.PeerConnection, used) && call.State == CallState.Connected, TimeSpan.FromSeconds(10));
        Assert.Equal(1, Volatile.Read(ref handled));
        Assert.Equal(1, host.ActiveCalls);
        Assert.Same(alice, call.From);

        await endpoint.HandleHangUpAsync(new WebRtcHangUpRequest { PcId = admitted.PcId, ResumeToken = token });
        Assert.Equal(CallEnd.RemoteHungUp, call.End);

        // The call is over: its client gets a new one, whose id the server makes.
        await using WebRtcCall late = await WebRtcCall.OfferAsync(Options());
        WebRtcOfferResponse anew = await OfferAsync(endpoint, late, admitted.PcId, restart: true, token);
        Assert.NotEqual(admitted.PcId, anew.PcId);
        Assert.NotNull(anew.ResumeToken);
        Assert.NotEqual(token, anew.ResumeToken);
        Assert.NotEmpty(logs.Entries);
        Assert.DoesNotContain(logs.Entries, log => log.AllText.Contains(token, StringComparison.OrdinalIgnoreCase) || log.AllText.Contains(anew.ResumeToken!, StringComparison.OrdinalIgnoreCase));

        static async Task RefusedAsync(Func<Task> request)
        {
            CallException refused = await Assert.ThrowsAsync<CallException>(request);
            Assert.Equal(CallFailure.ResumeDenied, refused.Reason);
        }
    }

    [Fact]
    public async Task AnIceRestartForAConnectionThatIsOver_IsToldToComeWithANewOne()
    {
        using var relay = new CutRelay();
        await using var host = new CallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        await using var endpoint = new WebRtcCallEndpoint(host, Options());
        await using WebRtcCall client = await WebRtcCall.OfferAsync(Options());
        WebRtcOfferResponse admitted = await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = CutRelay.WithoutCandidates(client.LocalDescription.Sdp) });
        await client.AcceptAnswerAsync(new WebRtcCallDescription { Sdp = relay.Redirect(admitted.Sdp) });
        await client.WaitForConnectedAsync().WaitAsync(Timeout);
        Assert.True(host.TryGetCall(admitted.PcId, out Call? call));
        relay.Cut = true;
        await Task.Delay(TimeSpan.FromSeconds(31.5));
        Assert.Equal(CallState.Disconnected, call.State);

        CallException refused = await Assert.ThrowsAsync<CallException>(() => endpoint.HandleOfferAsync(
            new WebRtcOfferRequest { Sdp = client.LocalDescription.Sdp, PcId = admitted.PcId, ResumeToken = admitted.ResumeToken }));
        Assert.Equal(CallFailure.ConnectionLost, refused.Reason);

        await using WebRtcCall again = await WebRtcCall.OfferAsync(Options());
        await OfferAsync(endpoint, again, admitted.PcId, restart: true, admitted.ResumeToken);
        await UntilAsync(() => call.State == CallState.Connected, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AHangUpWhileTheCallWaits_EndsItAtOnce()
    {
        using var relay = new CutRelay();
        WebRtcCallOptions options = Options() with { ReconnectTimeout = TimeSpan.FromSeconds(9) };
        await using var host = new CallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        await using var endpoint = new WebRtcCallEndpoint(host, options);
        await using WebRtcCall client = await WebRtcCall.OfferAsync(Options());
        WebRtcOfferResponse admitted = await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = CutRelay.WithoutCandidates(client.LocalDescription.Sdp) });
        await client.AcceptAnswerAsync(new WebRtcCallDescription { Sdp = relay.Redirect(admitted.Sdp) });
        await client.WaitForConnectedAsync().WaitAsync(Timeout);
        Assert.True(host.TryGetCall(admitted.PcId, out Call? call));
        relay.Cut = true;
        await Task.Delay(TimeSpan.FromSeconds(10.5)); // Past the 9 s: the connection is over, and the call waits.
        Assert.Equal(CallState.Disconnected, call.State);

        await endpoint.HandleHangUpAsync(new WebRtcHangUpRequest { PcId = admitted.PcId, ResumeToken = admitted.ResumeToken }).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(CallEnd.RemoteHungUp, call.End);
        Assert.Equal(0, host.ActiveCalls);
    }

    private static async Task<WebRtcOfferResponse> OfferAsync(
        WebRtcCallEndpoint endpoint, WebRtcCall client, string? id = null, bool restart = false, string? token = null, CallParty? caller = null)
    {
        WebRtcOfferResponse response = await endpoint.HandleOfferAsync(
            new WebRtcOfferRequest { Sdp = client.LocalDescription.Sdp, PcId = id, RestartPc = restart ? true : null, ResumeToken = token }, caller);
        await client.AcceptAnswerAsync(new WebRtcCallDescription { Sdp = response.Sdp });
        return response;
    }

    [Fact]
    public async Task TwentyReturns_LeaveOneConnection()
    {
        var peers = new List<BrowserPeer>();
        var left = new List<WebRtcPeerConnection>();
        var codecs = new FakeVideoCodecs();
        var peer = new BrowserPeer(waits: true);
        peers.Add(peer);
        peer.AddAudio();
        peer.AddVideo();
        WebRtcCall call = await peer.OfferAsync(Options(codecs));
        await peer.ConnectedAsync();
        for (int i = 0; i < 20; i++)
        {
            left.Add(call.PeerConnection);
            peer = new BrowserPeer(waits: true);
            peers.Add(peer);
            peer.AddAudio();
            peer.AddVideo();
            await peer.ReturnAsync(call);
            await UntilAsync(() => !ReferenceEquals(call.PeerConnection, left[^1]) && call.State == CallState.Connected, TimeSpan.FromSeconds(10));
        }

        await UntilAsync(() => left.TrueForAll(connection => connection.State == WebRtcPeerConnectionState.Closed), TimeSpan.FromSeconds(10));
        Assert.Null(call.End);
        await call.HangUpAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        foreach (BrowserPeer one in peers)
        {
            await one.DisposeAsync();
        }
    }

    private static AudioFormat Format { get; } = new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 8000, ChannelCount = 1 };

    private static short[] Tone(int packets)
    {
        short[] tone = new short[packets * 160];
        for (int i = 0; i < tone.Length; i++)
        {
            tone[i] = (short)(8000 * Math.Sin(2 * Math.PI * 440 * i / 8000));
        }

        return tone;
    }

    private readonly record struct RtpCallCounters(long SentPictures)
    {
        public static RtpCallCounters Of(Call call) => new(call.Video.Statistics.Outbound.Encodings.Sum(encoding => encoding.Frames));
    }

    private sealed class Counting : IAudioFrameViewSink
    {
        private int frames;

        public int Frames => Volatile.Read(ref frames);

        public bool TryWrite(in AudioFrameView frame)
        {
            Interlocked.Increment(ref frames);
            return true;
        }
    }

    private static async Task ShowAsync(WebRtcCall call, Func<byte> mark, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(40));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                call.Video.Outbound.TryWrite(WebRtcCallVideoTests.Picture(mark()));
            }
        }
        catch (OperationCanceledException)
        {
        }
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

    private static async Task UntilAsync(Func<bool> condition, TimeSpan within)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < within, $"The condition did not hold within {within.TotalSeconds} s.");
            await Task.Delay(20);
        }
    }
}
