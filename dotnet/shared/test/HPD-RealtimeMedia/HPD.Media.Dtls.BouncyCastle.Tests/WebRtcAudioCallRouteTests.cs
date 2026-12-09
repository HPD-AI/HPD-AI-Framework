#nullable enable

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using HPD.Audio.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Audio.WebRTC;
using HPD.Media.Dtls.BouncyCastle.Tests.Logging;
using HPD.Media.Tests.Shared;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia;
using Microsoft.Extensions.Logging;
using Xunit;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// The WebRTC route (T-S8 4.1, 4.3, 5, 8.1): caller identity through the endpoint and restarts, one-way negotiations on
/// the offer and answer paths, the endpoint's lifetime with offers in flight, and the WebRTC and RTP log events.
/// </summary>
public sealed class WebRtcAudioCallRouteTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static WebRtcAudioCallOptions Options => RealtimeMediaDefaults.WebRtc with
    {
        BindAddress = IPAddress.Loopback,
        Codecs = [RtpAudioCodec.Pcmu()]
    };

    // ---- identity ----

    [Fact]
    public async Task AnswerAndOffer_TakeTheirPartiesAsFromAndTo()
    {
        var alice = new AudioCallParty { UserId = "alice", DisplayName = "Alice" };
        var service = new AudioCallParty { DisplayName = "Support" };
        await using WebRtcAudioCall offerer = await WebRtcAudioCall.OfferAsync(Options, from: service, to: alice);
        await using WebRtcAudioCall answerer = await WebRtcAudioCall.AnswerAsync(offerer.LocalDescription, Options, from: alice, to: service);

        Assert.Same(service, offerer.From);
        Assert.Same(alice, offerer.To);
        Assert.Equal(AudioCallDirection.Outbound, offerer.Direction);
        Assert.Same(alice, answerer.From);
        Assert.Same(service, answerer.To);
        Assert.Equal(AudioCallDirection.Inbound, answerer.Direction);
        Assert.Equal(WebRtcAudioCall.RouteName, answerer.Route);
    }

    [Fact]
    public async Task Endpoint_TheCallerBecomesFromAndToIsNull()
    {
        var alice = new AudioCallParty { UserId = "alice" };
        await using var host = new AudioCallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        await using var endpoint = new WebRtcAudioCallEndpoint(host, Options);
        await using WebRtcAudioCall client = await WebRtcAudioCall.OfferAsync(Options);

        WebRtcOfferResponse response = await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription }, alice);

        Assert.True(host.TryGetCall(response.PcId, out AudioCall? hosted));
        Assert.Same(alice, hosted.From);
        Assert.Null(hosted.To);
        Assert.Equal("webrtc", hosted.Route);
        Assert.Equal("alice", hosted.From!.ToString());
    }

    [Fact]
    public async Task Endpoint_AnOfferWithItsOwnHandler_RunsItInsteadOfTheHosts_WithTheCaller()
    {
        var alice = new AudioCallParty { UserId = "alice" };
        var hostRan = 0;
        var own = new TaskCompletionSource<AudioCall>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new AudioCallHost((_, ct) =>
        {
            Interlocked.Increment(ref hostRan);
            return Task.Delay(System.Threading.Timeout.Infinite, ct);
        });
        await using var endpoint = new WebRtcAudioCallEndpoint(host, Options);
        await using WebRtcAudioCall client = await WebRtcAudioCall.OfferAsync(Options);

        WebRtcOfferResponse response = await endpoint.HandleOfferAsync(
            new WebRtcOfferRequest { Sdp = client.LocalDescription },
            alice,
            (call, ct) =>
            {
                own.TrySetResult(call);
                return Task.Delay(System.Threading.Timeout.Infinite, ct);
            });
        await client.AcceptAnswerAsync(response.Sdp);

        AudioCall handled = await own.Task.WaitAsync(Timeout);
        Assert.Equal(response.PcId, handled.Id);
        Assert.Same(alice, handled.From);
        Assert.Equal(0, Volatile.Read(ref hostRan));
    }

    [Fact]
    public async Task Endpoint_WithoutACallerBothPartiesAreNull()
    {
        await using var host = new AudioCallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        await using var endpoint = new WebRtcAudioCallEndpoint(host, Options);
        await using WebRtcAudioCall client = await WebRtcAudioCall.OfferAsync(Options);

        WebRtcOfferResponse response = await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription });

        Assert.True(host.TryGetCall(response.PcId, out AudioCall? hosted));
        Assert.Null(hosted.From);
        Assert.Null(hosted.To);
    }

    [Fact]
    public async Task Endpoint_RestartPcKeepsTheCallerWhenTheRequestNamesNone()
    {
        var alice = new AudioCallParty { UserId = "alice" };
        await using var host = new AudioCallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        await using var endpoint = new WebRtcAudioCallEndpoint(host, Options);
        await using WebRtcAudioCall first = await WebRtcAudioCall.OfferAsync(Options);
        WebRtcOfferResponse admitted = await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = first.LocalDescription }, alice);
        Assert.True(host.TryGetCall(admitted.PcId, out AudioCall? old));

        await using WebRtcAudioCall second = await WebRtcAudioCall.OfferAsync(Options);
        WebRtcOfferResponse restarted = await endpoint.HandleOfferAsync(
            new WebRtcOfferRequest { Sdp = second.LocalDescription, PcId = admitted.PcId, RestartPc = true });

        Assert.Equal(admitted.PcId, restarted.PcId);
        await old!.WaitForEndAsync().WaitAsync(Timeout);
        Assert.Equal(AudioCallEnd.RemoteHungUp, old.End);
        Assert.True(host.TryGetCall(restarted.PcId, out AudioCall? replacement));
        Assert.NotSame(old, replacement);
        Assert.Same(alice, replacement.From);
        Assert.Null(replacement.To);
        Assert.Equal(1, host.ActiveCalls);
    }

    [Fact]
    public async Task Endpoint_RestartPcTakesTheCallerTheRequestNames()
    {
        var alice = new AudioCallParty { UserId = "alice" };
        var bob = new AudioCallParty { UserId = "bob" };
        await using var host = new AudioCallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        await using var endpoint = new WebRtcAudioCallEndpoint(host, Options);
        await using WebRtcAudioCall first = await WebRtcAudioCall.OfferAsync(Options);
        WebRtcOfferResponse admitted = await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = first.LocalDescription }, alice);

        await using WebRtcAudioCall second = await WebRtcAudioCall.OfferAsync(Options);
        WebRtcOfferResponse restarted = await endpoint.HandleOfferAsync(
            new WebRtcOfferRequest { Sdp = second.LocalDescription, PcId = admitted.PcId, RestartPc = true }, bob);

        Assert.True(host.TryGetCall(restarted.PcId, out AudioCall? replacement));
        Assert.Same(bob, replacement.From);
    }

    [Fact]
    public async Task Endpoint_RestartPcForAnEndedCallAdmitsAFreshCallWithTheRequestsCaller()
    {
        var carol = new AudioCallParty { UserId = "carol" };
        await using var host = new AudioCallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        await using var endpoint = new WebRtcAudioCallEndpoint(host, Options);
        await using WebRtcAudioCall client = await WebRtcAudioCall.OfferAsync(Options);

        WebRtcOfferResponse response = await endpoint.HandleOfferAsync(
            new WebRtcOfferRequest { Sdp = client.LocalDescription, PcId = "pc_gone", RestartPc = true }, carol);

        Assert.Equal("pc_gone", response.PcId);
        Assert.True(host.TryGetCall("pc_gone", out AudioCall? hosted));
        Assert.Same(carol, hosted.From);
    }

    [Fact]
    public async Task Endpoint_RenegotiationKeepsTheRunningCallAndItsIdentity()
    {
        var alice = new AudioCallParty { UserId = "alice" };
        await using var host = new AudioCallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        await using var endpoint = new WebRtcAudioCallEndpoint(host, Options);
        await using WebRtcAudioCall client = await WebRtcAudioCall.OfferAsync(Options);
        WebRtcOfferResponse admitted = await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription }, alice);
        await client.AcceptAnswerAsync(admitted.Sdp);
        await client.WaitForConnectedAsync().WaitAsync(Timeout);
        Assert.True(host.TryGetCall(admitted.PcId, out AudioCall? running));
        await running.WaitForConnectedAsync().WaitAsync(Timeout);

        WebRtcOfferResponse renegotiated = await endpoint.HandleOfferAsync(
            new WebRtcOfferRequest { Sdp = client.LocalDescription, PcId = admitted.PcId },
            new AudioCallParty { UserId = "mallory" });

        Assert.Equal(admitted.PcId, renegotiated.PcId);
        Assert.True(host.TryGetCall(admitted.PcId, out AudioCall? same));
        Assert.Same(running, same);
        Assert.Same(alice, same.From);
    }

    // ---- one-way negotiations ----

    [Fact]
    public async Task RecvOnlyOffer_AnswererOnlySends_OffererOnlyReceives_AndTheMissingDirectionsAreCompleted()
    {
        await using WebRtcAudioCall offerer = await WebRtcAudioCall.OfferAsync(Options);
        IAudioSource offererInbound = offerer.InboundAudio;
        IAudioSink offererOutbound = offerer.OutboundAudio;

        // A listen-only client (for example a browser with no microphone) offers recvonly.
        await using WebRtcAudioCall answerer = await WebRtcAudioCall.AnswerAsync(WithDirection(offerer.LocalDescription, "recvonly"), Options);
        Assert.Contains("a=sendonly", answerer.LocalDescription, StringComparison.Ordinal);
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);

        Assert.True(answerer.CanSendAudio);
        Assert.False(answerer.CanReceiveAudio);
        Assert.True(offerer.CanReceiveAudio);
        Assert.False(offerer.CanSendAudio);

        // The endpoints are the ones the offer created; the missing direction is completed, not null.
        Assert.Same(offererInbound, offerer.InboundAudio);
        Assert.Same(offererOutbound, offerer.OutboundAudio);
        await AssertCompletedOutboundAsync(offerer.OutboundAudio);
        await AssertEndedInboundAsync(answerer.InboundAudio);

        // The direction that works carries audio.
        Task<int> heard = CountFramesAsync(offerer.InboundAudio, 20);
        await StreamToneAsync(answerer.OutboundAudio, 40);
        Assert.Equal(20, await heard.WaitAsync(Timeout));
    }

    [Fact]
    public async Task SendOnlyOffer_AnswererOnlyReceives_OffererOnlySends_AndTheMissingDirectionsAreCompleted()
    {
        await using WebRtcAudioCall offerer = await WebRtcAudioCall.OfferAsync(Options);
        IAudioSource offererInbound = offerer.InboundAudio;
        await using WebRtcAudioCall answerer = await WebRtcAudioCall.AnswerAsync(WithDirection(offerer.LocalDescription, "sendonly"), Options);
        Assert.Contains("a=recvonly", answerer.LocalDescription, StringComparison.Ordinal);
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);

        Assert.False(answerer.CanSendAudio);
        Assert.True(answerer.CanReceiveAudio);
        Assert.False(offerer.CanReceiveAudio);
        Assert.True(offerer.CanSendAudio);

        Assert.Same(offererInbound, offerer.InboundAudio);
        await AssertEndedInboundAsync(offerer.InboundAudio);
        await AssertCompletedOutboundAsync(answerer.OutboundAudio);

        Task<int> heard = CountFramesAsync(answerer.InboundAudio, 20);
        await StreamToneAsync(offerer.OutboundAudio, 40);
        Assert.Equal(20, await heard.WaitAsync(Timeout));
    }

    [Fact]
    public async Task RecvOnlyAnswerToTheOffer_NarrowsTheOfferersEndpointsAfterTheyWereCreated()
    {
        await using WebRtcAudioCall offerer = await WebRtcAudioCall.OfferAsync(Options);
        IAudioSource inbound = offerer.InboundAudio;
        IAudioSink outbound = offerer.OutboundAudio;
        Assert.True(offerer.CanReceiveAudio);
        Assert.True(offerer.CanSendAudio);

        await using WebRtcAudioCall answerer = await WebRtcAudioCall.AnswerAsync(offerer.LocalDescription, Options);

        // The answer is edited to receive only: the offerer then only sends.
        await offerer.AcceptAnswerAsync(WithDirection(answerer.LocalDescription, "recvonly"));

        Assert.True(offerer.CanSendAudio);
        Assert.False(offerer.CanReceiveAudio);
        Assert.Same(inbound, offerer.InboundAudio);
        Assert.Same(outbound, offerer.OutboundAudio);
        await AssertEndedInboundAsync(offerer.InboundAudio);
        Assert.Equal(AudioSinkState.Open, offerer.OutboundAudio.State);
    }

    // ---- endpoint lifetime ----

    [Fact]
    public async Task Endpoint_AnOfferAfterDisposeIsRefusedWithAClearError()
    {
        await using var host = new AudioCallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        var endpoint = new WebRtcAudioCallEndpoint(host, Options);
        await endpoint.DisposeAsync();
        await using WebRtcAudioCall client = await WebRtcAudioCall.OfferAsync(Options);

        var refused = await Assert.ThrowsAsync<AudioCallException>(
            () => endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription }));

        Assert.Equal(AudioCallFailure.InvalidState, refused.Reason);
        Assert.Contains("stopped", refused.Message, StringComparison.Ordinal);
        Assert.Equal(0, host.ActiveCalls);
        Assert.False(host.IsDisposed);
    }

    [Fact]
    public async Task Endpoint_DisposeEndsOnlyItsOwnCalls()
    {
        await using var host = new AudioCallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        var first = new WebRtcAudioCallEndpoint(host, Options);
        await using var second = new WebRtcAudioCallEndpoint(host, Options);
        await using WebRtcAudioCall a = await WebRtcAudioCall.OfferAsync(Options);
        await using WebRtcAudioCall b = await WebRtcAudioCall.OfferAsync(Options);
        WebRtcOfferResponse ours = await first.HandleOfferAsync(new WebRtcOfferRequest { Sdp = a.LocalDescription });
        WebRtcOfferResponse theirs = await second.HandleOfferAsync(new WebRtcOfferRequest { Sdp = b.LocalDescription });
        Assert.True(host.TryGetCall(ours.PcId, out AudioCall? ourCall));

        await first.DisposeAsync();

        Assert.Equal(AudioCallEnd.HostStopped, ourCall!.End);
        Assert.False(host.TryGetCall(ours.PcId, out _));
        Assert.True(host.TryGetCall(theirs.PcId, out AudioCall? theirCall));
        Assert.Null(theirCall.End);
        Assert.Equal(1, host.ActiveCalls);
    }

    [Fact]
    public async Task Endpoint_DisposeCancelsAnOfferStillGatheringAndRefusesIt()
    {
        // A STUN server that never answers keeps the offer gathering candidates for seconds.
        using var silentStun = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        silentStun.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        WebRtcAudioCallOptions slow = Options with
        {
            IceServers = new[] { new IceServerOptions { Uri = new Uri($"stun:127.0.0.1:{((IPEndPoint)silentStun.LocalEndPoint!).Port}") } },
            GatheringTimeout = TimeSpan.FromSeconds(20)
        };
        await using var host = new AudioCallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        var endpoint = new WebRtcAudioCallEndpoint(host, slow);
        await using WebRtcAudioCall client = await WebRtcAudioCall.OfferAsync(Options);

        Task<WebRtcOfferResponse> offer = endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription });
        await ReceiveAsync(silentStun).WaitAsync(Timeout);   // the offer is mid-gathering
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await endpoint.DisposeAsync().AsTask().WaitAsync(Timeout);

        var refused = await Assert.ThrowsAsync<AudioCallException>(() => offer.WaitAsync(Timeout));
        Assert.Equal(AudioCallFailure.InvalidState, refused.Reason);
        Assert.True(clock.Elapsed < slow.GatheringTimeout / 2, $"Disposing took {clock.Elapsed}; it must not wait for gathering to finish.");
        Assert.Equal(0, host.ActiveCalls);

        // The host still admits calls: the cancelled admission released its reservation.
        await using var next = new WebRtcAudioCallEndpoint(host, Options);
        await using WebRtcAudioCall again = await WebRtcAudioCall.OfferAsync(Options);
        await next.HandleOfferAsync(new WebRtcOfferRequest { Sdp = again.LocalDescription });
        Assert.Equal(1, host.ActiveCalls);
    }

    [Fact]
    public async Task Endpoint_DisposeConcurrentWithManyOffersLeavesNoCallRunning()
    {
        const int Offers = 12;
        await using var host = new AudioCallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        var endpoint = new WebRtcAudioCallEndpoint(host, Options);
        var clients = new List<WebRtcAudioCall>();
        try
        {
            for (int i = 0; i < Offers; i++)
            {
                clients.Add(await WebRtcAudioCall.OfferAsync(Options));
            }

            using var go = new ManualResetEventSlim();
            Task<WebRtcOfferResponse>[] offers = clients
                .Select(client => Task.Run(() =>
                {
                    go.Wait();
                    return endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription });
                }))
                .ToArray();
            Task[] disposals = [Task.Run(async () => { go.Wait(); await Task.Delay(5); await endpoint.DisposeAsync(); }),
                                Task.Run(async () => { go.Wait(); await Task.Delay(5); await endpoint.DisposeAsync(); })];
            go.Set();
            await Task.WhenAll(disposals).WaitAsync(Timeout);

            int answered = 0;
            foreach (Task<WebRtcOfferResponse> offer in offers)
            {
                try
                {
                    WebRtcOfferResponse response = await offer.WaitAsync(Timeout);
                    answered++;
                    Assert.False(host.TryGetCall(response.PcId, out _), $"Call {response.PcId} still runs after the endpoint stopped.");
                }
                catch (AudioCallException refused)
                {
                    Assert.Equal(AudioCallFailure.InvalidState, refused.Reason);
                }
            }

            Assert.Equal(0, host.ActiveCalls);
            Assert.InRange(answered, 0, Offers);
        }
        finally
        {
            foreach (WebRtcAudioCall client in clients)
            {
                await client.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task Endpoint_TheHostStoppingFirstRefusesOffersWithAClearError()
    {
        var host = new AudioCallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        await using var endpoint = new WebRtcAudioCallEndpoint(host, Options);
        await host.DisposeAsync();
        await using WebRtcAudioCall client = await WebRtcAudioCall.OfferAsync(Options);

        var refused = await Assert.ThrowsAsync<AudioCallException>(
            () => endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription }));

        Assert.Equal(AudioCallFailure.InvalidState, refused.Reason);
        Assert.Contains("host is stopped", refused.Message, StringComparison.Ordinal);
    }

    // ---- logging ----

    [Fact]
    public async Task Logging_AnAnsweredCallWritesTheWebRtcAndRtpEventsWithTheCallScope()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        var alice = new AudioCallParty { UserId = "alice-user-7731" };
        WebRtcAudioCallOptions logged = Options with { LoggerFactory = logs };
        await using var host = new AudioCallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        var endpoint = new WebRtcAudioCallEndpoint(host, logged);
        await using WebRtcAudioCall client = await WebRtcAudioCall.OfferAsync(Options);
        WebRtcOfferResponse response = await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription }, alice);
        await client.AcceptAnswerAsync(response.Sdp);
        await client.WaitForConnectedAsync().WaitAsync(Timeout);
        Assert.True(host.TryGetCall(response.PcId, out AudioCall? hosted));
        await hosted.WaitForConnectedAsync().WaitAsync(Timeout);
        await endpoint.DisposeAsync();
        await WaitUntilAsync(() => logs.WithId(5202).Count == 1);

        CapturedLog answered = Assert.Single(logs.WithId(5000));
        Assert.Equal("HPD.Audio.WebRTC.WebRtcAudioCallEndpoint", answered.Category);
        Assert.Equal(response.PcId, answered["CallId"]);

        CapturedLog identified = Assert.Single(logs.WithId(5001));
        Assert.Equal(LogLevel.Debug, identified.Level);
        Assert.Same(alice, identified["Caller"]);

        CapturedLog gathered = Assert.Single(logs.WithId(5050));
        Assert.Equal("HPD.Audio.WebRTC.WebRtcAudioCall", gathered.Category);
        Assert.Equal(1, gathered["HostCount"]);

        Assert.Single(logs.WithId(5063));
        CapturedLog connected = Assert.Single(logs.WithId(5052));
        Assert.Equal(response.PcId, connected["CallId"]);
        Assert.Single(logs.WithId(5055));

        CapturedLog started = Assert.Single(logs.WithId(5200));
        Assert.Equal("HPD.Audio.Rtp.RtpAudioSession", started.Category);
        Assert.Equal(response.PcId, started.Scope("CallId"));
        Assert.Equal("webrtc", started.Scope("Route"));
        CapturedLog stopped = Assert.Single(logs.WithId(5202));
        Assert.Equal(response.PcId, stopped.Scope("CallId"));

        CapturedLog stop = Assert.Single(logs.WithId(5008));
        Assert.Equal(LogLevel.Information, stop.Level);
        Assert.Equal(1, stop["CallCount"]);

        // The caller's identity stays below Information.
        Assert.All(logs.Entries.Where(entry => entry.Level >= LogLevel.Information),
            entry => Assert.DoesNotContain("alice-user-7731", entry.AllText, StringComparison.Ordinal));
        Assert.All(logs.Entries, entry => Assert.DoesNotContain("ice-pwd", entry.AllText, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Logging_RestartAndRenegotiationAreLogged()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        await using var host = new AudioCallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        await using var endpoint = new WebRtcAudioCallEndpoint(host, Options with { LoggerFactory = logs });
        await using WebRtcAudioCall client = await WebRtcAudioCall.OfferAsync(Options);
        WebRtcOfferResponse admitted = await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription });
        await client.AcceptAnswerAsync(admitted.Sdp);
        await client.WaitForConnectedAsync().WaitAsync(Timeout);
        Assert.True(host.TryGetCall(admitted.PcId, out AudioCall? running));
        await running.WaitForConnectedAsync().WaitAsync(Timeout);

        await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription, PcId = admitted.PcId });
        Assert.Single(logs.WithId(5003));
        Assert.Single(logs.WithId(5062));

        // New ICE credentials: an ICE restart.
        await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = WithIceCredentials(client.LocalDescription, "rst1"), PcId = admitted.PcId });
        CapturedLog restart = Assert.Single(logs.WithId(5059));
        Assert.Equal(LogLevel.Information, restart.Level);

        await using WebRtcAudioCall replacement = await WebRtcAudioCall.OfferAsync(Options);
        await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = replacement.LocalDescription, PcId = admitted.PcId, RestartPc = true });
        CapturedLog restartPc = Assert.Single(logs.WithId(5002));
        Assert.Equal(LogLevel.Information, restartPc.Level);
        Assert.Equal(admitted.PcId, restartPc["CallId"]);
    }

    [Fact]
    public async Task Logging_ADtlsFailureIsAWarningAndRefusalsAreDebug()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        WebRtcAudioCallOptions logged = Options with { LoggerFactory = logs };
        await using WebRtcAudioCall offerer = await WebRtcAudioCall.OfferAsync(logged);
        await using WebRtcAudioCall answerer = await WebRtcAudioCall.AnswerAsync(offerer.LocalDescription, Options);
        await using WebRtcAudioCall stranger = await WebRtcAudioCall.OfferAsync(Options);
        await offerer.AcceptAnswerAsync(ReplaceFingerprint(answerer.LocalDescription, stranger.LocalDescription));
        await Assert.ThrowsAsync<AudioCallException>(() => offerer.WaitForConnectedAsync().WaitAsync(Timeout));

        CapturedLog dtls = Assert.Single(logs.WithId(5054));
        Assert.Equal(LogLevel.Warning, dtls.Level);
        Assert.Equal(offerer.Id, dtls["CallId"]);
        Assert.NotNull(dtls.Exception);
        // DTLS runs at the peer connection, which logs the failure; no media session starts.
        CapturedLog connection = Assert.Single(logs.WithId(5722));
        Assert.Equal("HPD.Media.WebRTC.WebRtcPeerConnection", connection.Category);
        Assert.Equal(LogLevel.Warning, connection.Level);
        Assert.Empty(logs.WithId(5200));

        await using var host = new AudioCallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        await using var endpoint = new WebRtcAudioCallEndpoint(host, logged);
        await Assert.ThrowsAsync<AudioCallException>(
            () => endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = "v=0", PcId = "pc_unknown" }));
        CapturedLog refused = Assert.Single(logs.WithId(5004));
        Assert.Equal(LogLevel.Debug, refused.Level);
        Assert.Equal(AudioCallFailure.UnknownCall, refused["Failure"]);
    }

    // ---- candidate gathering with unreachable servers ----

    [Fact]
    public async Task Gathering_UnreachableStunAndTurn_UnderTheDefaultTimeout_StillConnectOnHostCandidates_AndWarnNamingTheServers()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        using var blackHoleStun = BlackHole();
        using var blackHoleTurn = BlackHole();
        int stunPort = Port(blackHoleStun);
        int turnPort = Port(blackHoleTurn);
        WebRtcAudioCallOptions unreachable = Options with
        {
            LoggerFactory = logs,
            IceServers = new[]
            {
                new IceServerOptions { Uri = new Uri($"stun:127.0.0.1:{stunPort}") },
                new IceServerOptions { Uri = new Uri($"turn:127.0.0.1:{turnPort}"), Username = "turn-user", Credential = "turn-secret-8812" }
            }
        };
        Assert.Equal(TimeSpan.FromSeconds(5), unreachable.GatheringTimeout);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        await using WebRtcAudioCall offerer = await WebRtcAudioCall.OfferAsync(unreachable);
        TimeSpan gathering = clock.Elapsed;

        // Both servers ran at once within the one budget, not 3 s each in turn, and the call keeps its host candidate.
        Assert.InRange(gathering, unreachable.GatheringTimeout * 0.9, unreachable.GatheringTimeout + TimeSpan.FromSeconds(3));
        Assert.Contains("typ host", offerer.LocalDescription, StringComparison.Ordinal);
        Assert.DoesNotContain("typ srflx", offerer.LocalDescription, StringComparison.Ordinal);
        Assert.DoesNotContain("typ relay", offerer.LocalDescription, StringComparison.Ordinal);
        Assert.Empty(logs.WithId(5051));

        await using WebRtcAudioCall answerer = await WebRtcAudioCall.AnswerAsync(offerer.LocalDescription, Options);
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        Assert.Equal(AudioCallState.Connected, offerer.State);

        CapturedLog warning = Assert.Single(logs.WithId(5155));
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Equal("HPD.Media.WebRTC.FullIceDatagramPathFactory", warning.Category);
        string servers = Assert.IsType<string>(warning["Servers"]);
        Assert.Contains($"stun:127.0.0.1:{stunPort}", servers, StringComparison.Ordinal);
        Assert.Contains($"turn:127.0.0.1:{turnPort}", servers, StringComparison.Ordinal);
        Assert.Empty(logs.WithId(5154));
        Assert.All(logs.Entries, entry =>
        {
            Assert.DoesNotContain("turn-secret-8812", entry.AllText, StringComparison.Ordinal);
            Assert.DoesNotContain("turn-user", entry.AllText, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Gathering_ReachableStunWithUnreachableTurn_IncludesTheServerReflexiveCandidate()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        await using var stun = new LoopbackStunServer(IPAddress.Parse("203.0.113.44"));
        using var blackHoleTurn = BlackHole();
        WebRtcAudioCallOptions options = Options with
        {
            LoggerFactory = logs,
            GatheringTimeout = TimeSpan.FromSeconds(2),
            IceServers = new[]
            {
                stun.Options,
                new IceServerOptions { Uri = new Uri($"turn:127.0.0.1:{Port(blackHoleTurn)}"), Username = RelayingTurnServer.Username, Credential = RelayingTurnServer.Password }
            }
        };

        await using WebRtcAudioCall offerer = await WebRtcAudioCall.OfferAsync(options);

        Assert.Contains("typ host", offerer.LocalDescription, StringComparison.Ordinal);
        Assert.Contains("203.0.113.44", offerer.LocalDescription, StringComparison.Ordinal);
        Assert.Contains("typ srflx", offerer.LocalDescription, StringComparison.Ordinal);

        // Gathering reports its outcome as it completes, which can land just after the description under load.
        await WaitUntilAsync(() => logs.WithId(5155).Count == 1);
        Assert.Single(logs.WithId(5152));
        string servers = Assert.IsType<string>(Assert.Single(logs.WithId(5155))["Servers"]);
        Assert.StartsWith("turn:", servers, StringComparison.Ordinal);
        Assert.DoesNotContain("stun:", servers, StringComparison.Ordinal);

        // The unreachable srflx address does not matter: the call connects on its host candidate.
        await using WebRtcAudioCall answerer = await WebRtcAudioCall.AnswerAsync(offerer.LocalDescription, Options);
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
    }

    [Fact]
    public async Task Gathering_ReachableTurnWithUnreachableStun_IncludesTheRelayCandidate()
    {
        await using var turn = new RelayingTurnServer();
        using var blackHoleStun = BlackHole();
        WebRtcAudioCallOptions options = Options with
        {
            GatheringTimeout = TimeSpan.FromSeconds(2),
            IceServers = new[] { new IceServerOptions { Uri = new Uri($"stun:127.0.0.1:{Port(blackHoleStun)}") }, turn.Options }
        };

        var clock = System.Diagnostics.Stopwatch.StartNew();
        await using WebRtcAudioCall offerer = await WebRtcAudioCall.OfferAsync(options);

        Assert.InRange(clock.Elapsed, options.GatheringTimeout * 0.75, options.GatheringTimeout + TimeSpan.FromSeconds(3));
        Assert.Contains("typ host", offerer.LocalDescription, StringComparison.Ordinal);
        Assert.Contains("typ relay", offerer.LocalDescription, StringComparison.Ordinal);
        Assert.Single(turn.RelayedEndPoints);
    }

    [Fact]
    public async Task Gathering_RelayOnlyWithAnUnreachableTurnServer_FailsWithTheRelayOnlyError()
    {
        using var blackHoleTurn = BlackHole();
        WebRtcAudioCallOptions relayOnly = Options with
        {
            IcePolicy = IceGatheringPolicy.RelayOnly,
            GatheringTimeout = TimeSpan.FromSeconds(1.5),
            IceServers = new[] { new IceServerOptions { Uri = new Uri($"turn:127.0.0.1:{Port(blackHoleTurn)}"), Username = "u", Credential = "c" } }
        };

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var failure = await Assert.ThrowsAsync<AudioCallException>(() => WebRtcAudioCall.OfferAsync(relayOnly));

        Assert.Equal(AudioCallFailure.IceFailed, failure.Reason);
        Assert.Contains("relay-only", failure.Message, StringComparison.Ordinal);
        Assert.InRange(clock.Elapsed, relayOnly.GatheringTimeout * 0.75, relayOnly.GatheringTimeout + TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Gathering_ATurnServerThatRefusesTheCredentialsIsAWarningAndTheCallGoesOn()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        await using var turn = new RelayingTurnServer();
        WebRtcAudioCallOptions options = Options with
        {
            LoggerFactory = logs,
            GatheringTimeout = TimeSpan.FromSeconds(2),
            IceServers = new[] { new IceServerOptions { Uri = turn.Options.Uri, Username = RelayingTurnServer.Username, Credential = "wrong-secret-5517" } }
        };

        await using WebRtcAudioCall offerer = await WebRtcAudioCall.OfferAsync(options);

        Assert.Contains("typ host", offerer.LocalDescription, StringComparison.Ordinal);
        Assert.DoesNotContain("typ relay", offerer.LocalDescription, StringComparison.Ordinal);
        await WaitUntilAsync(() => logs.WithId(5154).Count == 1);
        CapturedLog refused = Assert.Single(logs.WithId(5154));
        Assert.Equal(LogLevel.Warning, refused.Level);
        Assert.Empty(logs.WithId(5155));
        Assert.All(logs.Entries, entry => Assert.DoesNotContain("wrong-secret-5517", entry.AllText, StringComparison.Ordinal));
    }

    private static Socket BlackHole()
    {
        // A bound socket that never answers: requests to it are lost without an ICMP error.
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }

    private static int Port(Socket socket) => ((IPEndPoint)socket.LocalEndPoint!).Port;

    // ---- helpers ----

    private static string WithDirection(string sdp, string direction) =>
        sdp.Replace("a=sendrecv", "a=" + direction, StringComparison.Ordinal);

    private static string WithIceCredentials(string sdp, string ufrag)
    {
        string[] lines = sdp.Split("\r\n");
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("a=ice-ufrag:", StringComparison.Ordinal))
            {
                lines[i] = "a=ice-ufrag:" + ufrag;
            }
            else if (lines[i].StartsWith("a=ice-pwd:", StringComparison.Ordinal))
            {
                lines[i] = "a=ice-pwd:" + ufrag + "-restart-password-0123456789";
            }
        }

        return string.Join("\r\n", lines);
    }

    private static string ReplaceFingerprint(string sdp, string other)
    {
        string Fingerprint(string description) => description.Split('\n').First(line => line.StartsWith("a=fingerprint:", StringComparison.Ordinal)).TrimEnd('\r');
        return sdp.Replace(Fingerprint(sdp), Fingerprint(other), StringComparison.Ordinal);
    }

    private static async Task AssertCompletedOutboundAsync(IAudioSink sink)
    {
        Assert.Equal(AudioSinkState.Completed, sink.State);
        AudioFormat format = sink.PreferredFormat!.Value;
        int samples = format.SampleRate / 50;
        var frame = new AudioFrame { Data = new byte[samples * format.ChannelCount * 2], Format = format, SamplesPerChannel = samples };
        Assert.False(sink.TryWrite(frame));
        await sink.WriteAsync(frame);   // dropped, not an error
    }

    private static async Task AssertEndedInboundAsync(IAudioSource source)
    {
        AudioReadResult result = await source.ReadAsync().AsTask().WaitAsync(Timeout);
        Assert.False(result.HasFrame);
    }

    private static async Task<int> CountFramesAsync(IAudioSource source, int frames)
    {
        int count = 0;
        while (count < frames)
        {
            AudioReadResult result = await source.ReadAsync();
            if (!result.HasFrame)
            {
                break;
            }

            count++;
        }

        return count;
    }

    private static async Task StreamToneAsync(IAudioSink sink, int frames)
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
                short value = (short)(Math.Sin(2 * Math.PI * 440 * ((frame * samples) + i) / format.SampleRate) * 10000);
                for (int channel = 0; channel < format.ChannelCount; channel++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * format.ChannelCount) + channel) * 2), value);
                }
            }

            Assert.True(sink.TryWrite(new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples }));
        }
    }

    private static async Task ReceiveAsync(Socket socket)
    {
        byte[] buffer = new byte[1500];
        _ = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0));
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
