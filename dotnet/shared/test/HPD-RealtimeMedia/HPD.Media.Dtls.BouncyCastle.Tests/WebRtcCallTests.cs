#nullable enable

using HPD.Calls.Rtp;
using System.Buffers.Binary;
using System.Net;
using System.Text.Json;
using HPD.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls.WebRTC;
using HPD.Media.Stun;
using HPD.Media.Tests.Shared;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia;
using Xunit;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>The call facade and its HTTP endpoint, between two HPD peers on loopback.</summary>
public sealed class WebRtcCallTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static WebRtcCallOptions Options => RealtimeMediaDefaults.WebRtc with
    {
        BindAddress = IPAddress.Loopback,
        RtcpInterval = TimeSpan.FromMilliseconds(200)
    };

    [Fact]
    public async Task OfferAndAnswer_AudioFlowsBothWaysAndRtcpReportsComeBack()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options);
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options);
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        Assert.Equal(CallState.Connected, offerer.State);
        Assert.Equal(CallState.Connected, answerer.State);

        await AssertToneBothWaysAsync(offerer, answerer);
        await WaitUntilAsync(() => offerer.Statistics.RoundTripTime is not null && answerer.Statistics.RoundTripTime is not null);
        Assert.Equal(0, offerer.Audio.Statistics.DroppedPackets);
        Assert.Equal(0, answerer.Audio.Statistics.DroppedPackets);
        Assert.Equal(CallMediaKinds.Audio, offerer.Media);
        Assert.Equal(CallMediaKinds.Audio, answerer.Media);
    }

    [Fact]
    public async Task OfferPath_EndpointsExistFromTheOffer_AndStayTheSameAfterTheAnswer()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options);
        IAudioSource inbound = offerer.Audio.Inbound;
        IAudioSink outbound = offerer.Audio.Outbound;
        Assert.True(offerer.Audio.State.CanReceive);
        Assert.True(offerer.Audio.State.CanSend);
        Assert.Equal(WebRtcCall.RouteName, offerer.Route);
        Assert.Null(offerer.From);
        Assert.Null(offerer.To);

        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options);
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);

        Assert.Same(inbound, offerer.Audio.Inbound);
        Assert.Same(outbound, offerer.Audio.Outbound);
        Assert.Equal("webrtc", answerer.Route);
        await AssertToneBothWaysAsync(offerer, answerer);
    }

    [Fact]
    public async Task RelayOnly_CallConnectsThroughTheTurnServerAndHostsStayHidden()
    {
        await using var turn = new RelayingTurnServer();
        WebRtcCallOptions relayOnly = Options with
        {
            IceServers = new[] { turn.Options },
            IcePolicy = IceGatheringPolicy.RelayOnly
        };
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(relayOnly);
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, relayOnly);
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);

        Assert.DoesNotContain("typ host", offerer.LocalDescription.Sdp, StringComparison.Ordinal);
        Assert.DoesNotContain("typ host", answerer.LocalDescription.Sdp, StringComparison.Ordinal);
        await AssertToneBothWaysAsync(offerer, answerer);
        Assert.All(turn.PeerSources, source => Assert.Contains(source, turn.RelayedEndPoints));
    }

    /// <summary>
    /// The answerer of an offer is normally controlled, but a lite peer (a=ice-lite) never checks or nominates: the call
    /// checks it and nominates with USE-CANDIDATE as the controlling agent.
    /// </summary>
    [Fact]
    public async Task AnswerAsync_ToAnIceLiteOffer_ChecksAndNominatesAsTheControllingAgent()
    {
        using var peer = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
        peer.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)peer.LocalEndPoint!).Port;
        const string PeerUfrag = "litepeer";
        const string PeerPassword = "lite-peer-password-0123";
        string offer = string.Join("\r\n",
            "v=0",
            "o=- 1 1 IN IP4 127.0.0.1",
            "s=-",
            "t=0 0",
            "a=ice-lite",
            "a=group:BUNDLE 0",
            "m=audio 9 UDP/TLS/RTP/SAVPF 0",
            "c=IN IP4 0.0.0.0",
            "a=mid:0",
            "a=sendrecv",
            "a=rtcp-mux",
            "a=rtpmap:0 PCMU/8000",
            $"a=ice-ufrag:{PeerUfrag}",
            $"a=ice-pwd:{PeerPassword}",
            "a=fingerprint:sha-256 " + string.Join(':', Enumerable.Repeat("AB", 32)),
            "a=setup:actpass",
            $"a=candidate:1 1 udp 2130706431 127.0.0.1 {port} typ host",
            "a=end-of-candidates",
            string.Empty);

        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(new WebRtcCallDescription { Sdp = offer }, Options with { Codecs = [RtpAudioCodec.Pcmu()] });
        string callUfrag = System.Text.RegularExpressions.Regex.Match(answerer.LocalDescription.Sdp, @"a=ice-ufrag:(\S+)").Groups[1].Value;
        byte[] key = IceStunMessage.CreateShortTermKey(PeerPassword);
        byte[] buffer = new byte[2048];
        byte[] response = new byte[IceStunMessage.MaxMessageLength];
        using var timeout = new CancellationTokenSource(Timeout);
        bool controlling = false;
        bool nominated = false;
        while (!nominated)
        {
            System.Net.Sockets.SocketReceiveFromResult received = await peer.ReceiveFromAsync(buffer, System.Net.Sockets.SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), timeout.Token);
            ReadOnlySpan<byte> packet = buffer.AsSpan(0, received.ReceivedBytes);
            if (!IceStunMessage.TryParse(packet, out IceStunMessageView check) ||
                check.Username != PeerUfrag + ":" + callUfrag ||
                !IceStunMessage.VerifyIntegrity(packet, check, key))
            {
                continue;
            }

            controlling = check.IceControlling is not null && check.IceControlled is null;
            Assert.True(controlling, "The call checked the lite peer without claiming the controlling role.");
            nominated = check.UseCandidate;
            Assert.True(IceStunMessage.TryWriteBindingSuccessResponse(response, check.TransactionId, (IPEndPoint)received.RemoteEndPoint, key, out int length));
            await peer.SendToAsync(response.AsMemory(0, length), System.Net.Sockets.SocketFlags.None, received.RemoteEndPoint);
        }

        Assert.True(controlling);
    }

    [Fact]
    public async Task AnswerAsync_RefusesAnOfferWithNoCommonCodec()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options with { Codecs = [RtpAudioCodec.Pcma()] });
        var failure = await Assert.ThrowsAsync<CallException>(
            () => WebRtcCall.AnswerAsync(offerer.LocalDescription, Options with { Codecs = [RtpAudioCodec.Pcmu()] }));
        Assert.Equal(CallFailure.NoCommonCodec, failure.Reason);
    }

    [Fact]
    public async Task AnswerAsync_RefusesAnOfferThatIsNotSdp()
    {
        var failure = await Assert.ThrowsAsync<CallException>(() => WebRtcCall.AnswerAsync(new WebRtcCallDescription { Sdp = "not sdp" }, Options));
        Assert.Equal(CallFailure.OfferRejected, failure.Reason);
    }

    [Fact]
    public async Task AcceptAnswerAsync_RefusesAnAnswerThatIsNotSdp_AndASecondAnswer()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options);
        var rejected = await Assert.ThrowsAsync<CallException>(() => offerer.AcceptAnswerAsync(new WebRtcCallDescription { Sdp = "not sdp" }));
        Assert.Equal(CallFailure.AnswerRejected, rejected.Reason);

        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options);
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        var twice = await Assert.ThrowsAsync<CallException>(() => offerer.AcceptAnswerAsync(answerer.LocalDescription));
        Assert.Equal(CallFailure.InvalidState, twice.Reason);
    }

    [Fact]
    public async Task Connect_FailsWithDtlsFailedWhenTheFingerprintDoesNotMatch()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options);
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options);

        // An answer carrying a fingerprint for some other certificate.
        await using WebRtcCall stranger = await WebRtcCall.OfferAsync(Options);
        string forged = ReplaceFingerprint(answerer.LocalDescription.Sdp, stranger.LocalDescription.Sdp);
        await offerer.AcceptAnswerAsync(new WebRtcCallDescription { Sdp = forged });

        var failure = await Assert.ThrowsAsync<CallException>(() => offerer.WaitForConnectedAsync().WaitAsync(Timeout));
        Assert.Equal(CallFailure.DtlsFailed, failure.Reason);
        Assert.Equal(CallState.Failed, offerer.State);
        Assert.Equal(CallFailure.DtlsFailed, offerer.Failure);
    }

    [Fact]
    public async Task RenegotiateAsync_RefusesBeforeTheFirstExchange()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options);
        var failure = await Assert.ThrowsAsync<CallException>(() => offerer.RenegotiateAsync(offerer.LocalDescription));
        Assert.Equal(CallFailure.InvalidState, failure.Reason);
    }

    [Fact]
    public async Task Endpoint_AnswersACallAndRunsTheHandlerUntilItReturns()
    {
        var handlerDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopEcho = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new CallHost(async (call, ct) =>
        {
            // Echo what the client sends until told to stop.
            await call.WaitForConnectedAsync(ct);
            Task echo = EchoAsync(call, stopEcho.Task);
            await echo;
            handlerDone.TrySetResult();
        });
        await using var endpoint = new WebRtcCallEndpoint(host, Options);

        await using WebRtcCall client = await WebRtcCall.OfferAsync(Options);
        WebRtcOfferResponse response = await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription.Sdp });
        Assert.StartsWith("pc_", response.PcId, StringComparison.Ordinal);
        Assert.Equal("answer", response.Type);
        await client.AcceptAnswerAsync(new WebRtcCallDescription { Sdp = response.Sdp });
        await client.WaitForConnectedAsync().WaitAsync(Timeout);
        Assert.Equal(1, host.ActiveCalls);
        Assert.True(host.TryGetCall(response.PcId, out Call? hosted));
        Assert.IsType<WebRtcCall>(hosted);

        Task<short[]> echoed = ReceiveAsync(client.Audio.Inbound!, frames: 40);
        await StreamToneAsync(client.Audio.Outbound!, 440, frames: 60);
        AssertTone(await echoed.WaitAsync(Timeout), client.Audio.Inbound!.Format.SampleRate, 440, 1300);

        stopEcho.SetResult();
        await handlerDone.Task.WaitAsync(Timeout);
        await WaitUntilAsync(() => host.ActiveCalls == 0);
        await hosted!.WaitForEndAsync().WaitAsync(Timeout);
        Assert.Equal(CallEnd.HungUp, hosted.End);
    }

    [Fact]
    public async Task Endpoint_RejectsUnknownCallsAndASecondCallInSingleCallMode()
    {
        var hold = new TaskCompletionSource();
        await using var host = new CallHost((_, _) => hold.Task, new CallHostOptions { MaxCalls = 1 });
        await using var endpoint = new WebRtcCallEndpoint(host, Options);
        await using WebRtcCall first = await WebRtcCall.OfferAsync(Options);
        await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = first.LocalDescription.Sdp });

        await using WebRtcCall second = await WebRtcCall.OfferAsync(Options);
        var busy = await Assert.ThrowsAsync<CallException>(
            () => endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = second.LocalDescription.Sdp }));
        Assert.Equal(CallFailure.Busy, busy.Reason);

        var unknown = await Assert.ThrowsAsync<CallException>(
            () => endpoint.HandleCandidatesAsync(new WebRtcCandidateRequest { PcId = "pc_missing", Candidates = [] }));
        Assert.Equal(CallFailure.UnknownCall, unknown.Reason);
        hold.SetResult();
    }

    [Fact]
    public async Task Endpoint_DisposeEndsItsCallsWithHostStoppedAndTheHostKeepsRunning()
    {
        await using var host = new CallHost((call, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        var endpoint = new WebRtcCallEndpoint(host, Options);
        await using WebRtcCall client = await WebRtcCall.OfferAsync(Options);
        WebRtcOfferResponse response = await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription.Sdp });
        await client.AcceptAnswerAsync(new WebRtcCallDescription { Sdp = response.Sdp });
        await client.WaitForConnectedAsync().WaitAsync(Timeout);
        Assert.True(host.TryGetCall(response.PcId, out Call? hosted));

        await endpoint.DisposeAsync();

        Assert.Equal(0, host.ActiveCalls);
        await hosted!.WaitForEndAsync().WaitAsync(Timeout);
        Assert.Equal(CallEnd.HostStopped, hosted.End);

        // The host still admits calls through another endpoint.
        await using var next = new WebRtcCallEndpoint(host, Options);
        await using WebRtcCall second = await WebRtcCall.OfferAsync(Options);
        await next.HandleOfferAsync(new WebRtcOfferRequest { Sdp = second.LocalDescription.Sdp });
        Assert.Equal(1, host.ActiveCalls);
    }

    [Fact]
    public async Task Host_AHandlerThatThrowsEndsTheCallWithHandlerFaultedAndIsReported()
    {
        var reported = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new CallHost(
            async (call, ct) =>
            {
                await call.WaitForConnectedAsync(ct);
                throw new InvalidOperationException("handler failed");
            },
            new CallHostOptions { HandlerFailed = (_, exception) => reported.TrySetResult(exception) });
        await using var endpoint = new WebRtcCallEndpoint(host, Options);
        await using WebRtcCall client = await WebRtcCall.OfferAsync(Options);
        WebRtcOfferResponse response = await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription.Sdp });
        Assert.True(host.TryGetCall(response.PcId, out Call? hosted));
        await client.AcceptAnswerAsync(new WebRtcCallDescription { Sdp = response.Sdp });

        Exception failure = await reported.Task.WaitAsync(Timeout);
        Assert.Equal("handler failed", failure.Message);
        await hosted!.WaitForEndAsync().WaitAsync(Timeout);
        Assert.Equal(CallEnd.HandlerFaulted, hosted.End);
        await WaitUntilAsync(() => host.ActiveCalls == 0);
    }

    [Fact]
    public void EndpointJson_UsesPipecatsPropertyNames()
    {
        WebRtcOfferRequest? request = JsonSerializer.Deserialize(
            """{"sdp":"v=0","type":"offer","pc_id":"pc_1","restart_pc":false}""",
            WebRtcCallJsonContext.Default.WebRtcOfferRequest);
        Assert.Equal("pc_1", request!.PcId);

        WebRtcCandidateRequest? patch = JsonSerializer.Deserialize(
            """{"pc_id":"pc_1","candidates":[{"candidate":"candidate:1 1 udp 1 10.0.0.1 5000 typ host","sdp_mid":"0","sdp_mline_index":0}]}""",
            WebRtcCallJsonContext.Default.WebRtcCandidateRequest);
        Assert.Equal("0", patch!.Candidates[0].SdpMid);

        string response = JsonSerializer.Serialize(new WebRtcOfferResponse { Sdp = "v=0", Sections = new Dictionary<string, WebRtcSectionKind> { ["0"] = WebRtcSectionKind.ScreenAudio }, PcId = "pc_1" }, WebRtcCallJsonContext.Default.WebRtcOfferResponse);
        Assert.Equal("""{"sdp":"v=0","sections":{"0":"screenAudio"},"type":"answer","pc_id":"pc_1"}""", response);
    }

    private static async Task AssertToneBothWaysAsync(WebRtcCall offerer, WebRtcCall answerer)
    {
        const int Frames = 50;
        Task<short[]> atAnswerer = ReceiveAsync(answerer.Audio.Inbound!, Frames);
        Task<short[]> atOfferer = ReceiveAsync(offerer.Audio.Inbound!, Frames);
        await Task.WhenAll(StreamToneAsync(offerer.Audio.Outbound!, 440, Frames), StreamToneAsync(answerer.Audio.Outbound!, 600, Frames)).WaitAsync(Timeout);
        AssertTone(await atAnswerer.WaitAsync(Timeout), answerer.Audio.Inbound!.Format.SampleRate, 440, 1300);
        AssertTone(await atOfferer.WaitAsync(Timeout), offerer.Audio.Inbound!.Format.SampleRate, 600, 1500);
    }

    private static async Task EchoAsync(Call call, Task stop)
    {
        while (!stop.IsCompleted)
        {
            Task<AudioReadResult> read = call.Audio.Inbound!.ReadAsync().AsTask();
            if (await Task.WhenAny(read, stop) == stop)
            {
                return;
            }

            AudioReadResult result = await read;
            if (!result.HasFrame)
            {
                return;
            }

            call.Audio.Outbound!.TryWrite(result.Frame);
        }
    }

    private static async Task StreamToneAsync(IAudioSink sink, double frequency, int frames)
    {
        AudioFormat format = sink.PreferredFormat!.Value;
        int samples = format.SampleRate / 50;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        for (int frame = 0; frame < frames; frame++)
        {
            await timer.WaitForNextTickAsync();
            byte[] pcm = new byte[samples * format.ChannelCount * 2];
            for (int i = 0; i < samples; i++)
            {
                short value = (short)(Math.Sin(2 * Math.PI * frequency * ((frame * samples) + i) / format.SampleRate) * 10000);
                for (int channel = 0; channel < format.ChannelCount; channel++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * format.ChannelCount) + channel) * 2), value);
                }
            }

            Assert.True(sink.TryWrite(new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples }));
        }
    }

    private static async Task<short[]> ReceiveAsync(IAudioSource source, int frames)
    {
        var samples = new List<short>();
        for (int i = 0; i < frames; i++)
        {
            AudioReadResult result = await source.ReadAsync();
            Assert.True(result.HasFrame);
            ReadOnlySpan<byte> data = result.Frame.Data.Span;
            int stride = result.Frame.Format.ChannelCount * 2;
            for (int offset = 0; offset < data.Length; offset += stride)
            {
                samples.Add(BinaryPrimitives.ReadInt16LittleEndian(data[offset..]));
            }
        }

        return [.. samples];
    }

    private static void AssertTone(short[] samples, int sampleRate, double tone, double other)
    {
        ReadOnlySpan<short> steady = samples.AsSpan(sampleRate / 10);
        double toneEnergy = Goertzel(steady, sampleRate, tone);
        double otherEnergy = Goertzel(steady, sampleRate, other);
        Assert.True(toneEnergy > otherEnergy * 50, $"{tone} Hz energy {toneEnergy:E2} vs {other} Hz {otherEnergy:E2}.");
    }

    private static double Goertzel(ReadOnlySpan<short> samples, int sampleRate, double frequency)
    {
        double coefficient = 2 * Math.Cos(2 * Math.PI * frequency / sampleRate);
        double previous = 0;
        double beforePrevious = 0;
        foreach (short value in samples)
        {
            double current = value + (coefficient * previous) - beforePrevious;
            beforePrevious = previous;
            previous = current;
        }

        return (previous * previous) + (beforePrevious * beforePrevious) - (coefficient * previous * beforePrevious);
    }

    private static string ReplaceFingerprint(string sdp, string other)
    {
        string Fingerprint(string description) => description.Split('\n').First(line => line.StartsWith("a=fingerprint:", StringComparison.Ordinal)).TrimEnd('\r');
        return sdp.Replace(Fingerprint(sdp), Fingerprint(other), StringComparison.Ordinal);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), "The condition did not hold within 10 s.");
            await Task.Delay(20);
        }
    }
}
