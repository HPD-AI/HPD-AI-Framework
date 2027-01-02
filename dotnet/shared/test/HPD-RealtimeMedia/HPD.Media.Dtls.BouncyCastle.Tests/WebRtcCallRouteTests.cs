#nullable enable

using HPD.Media.TestSupport;
using HPD.Media.RtpTransport;
using HPD.Calls.Rtp;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using HPD.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls.WebRTC;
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
public sealed class WebRtcCallRouteTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static WebRtcCallOptions Options => RealtimeMediaDefaults.WebRtc with
    {
        BindAddress = IPAddress.Loopback,
        Codecs = [RtpAudioCodec.Pcmu()]
    };

    // ---- identity ----

    [Fact]
    public async Task AnswerAndOffer_TakeTheirPartiesAsFromAndTo()
    {
        var alice = new CallParty { UserId = "alice", DisplayName = "Alice" };
        var service = new CallParty { DisplayName = "Support" };
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options, from: service, to: alice);
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options, from: alice, to: service);

        Assert.Same(service, offerer.From);
        Assert.Same(alice, offerer.To);
        Assert.Equal(CallDirection.Outbound, offerer.Direction);
        Assert.Same(alice, answerer.From);
        Assert.Same(service, answerer.To);
        Assert.Equal(CallDirection.Inbound, answerer.Direction);
        Assert.Equal(WebRtcCall.RouteName, answerer.Route);
    }

    [Fact]
    public async Task Endpoint_TheCallerBecomesFromAndToIsNull()
    {
        var alice = new CallParty { UserId = "alice" };
        await using var host = new CallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        await using var endpoint = new WebRtcCallEndpoint(host, Options);
        await using WebRtcCall client = await WebRtcCall.OfferAsync(Options);

        WebRtcOfferResponse response = await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription.Sdp }, alice);

        Assert.True(host.TryGetCall(response.PcId, out Call? hosted));
        Assert.Same(alice, hosted.From);
        Assert.Null(hosted.To);
        Assert.Equal("webrtc", hosted.Route);
        Assert.Equal("alice", hosted.From!.ToString());
    }

    [Fact]
    public async Task Endpoint_StoppingWaitsUntilTheHostHasReportedACallThatWasAlreadyEnding()
    {
        using var reporting = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        await using var host = new CallHost(
            (_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct),
            new CallHostOptions
            {
                CallEnded = _ =>
                {
                    reporting.Set();
                    release.Wait(Timeout);
                }
            });
        await using var endpoint = new WebRtcCallEndpoint(host, Options);
        await using WebRtcCall client = await WebRtcCall.OfferAsync(Options);
        WebRtcOfferResponse response = await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription.Sdp }, caller: null);
        Assert.True(host.TryGetCall(response.PcId, out Call? hosted));
        _ = hosted.HangUpAsync().AsTask();
        Assert.True(reporting.Wait(Timeout));

        // The call ends on its own and the host is still reporting it: stopping the route waits for that report, so that
        // the CallEnded order across routes is the order the routes stopped in. A second is far longer than a stop that
        // does not wait takes.
        Task stopping = endpoint.DisposeAsync().AsTask();
        try
        {
            Assert.NotSame(stopping, await Task.WhenAny(stopping, Task.Delay(TimeSpan.FromSeconds(1))));
        }
        finally
        {
            release.Set();
        }

        await stopping.WaitAsync(Timeout);
    }

    [Fact]
    public async Task Endpoint_AnOfferWithItsOwnHandler_RunsItInsteadOfTheHosts_WithTheCaller()
    {
        var alice = new CallParty { UserId = "alice" };
        var hostRan = 0;
        var own = new TaskCompletionSource<Call>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new CallHost((_, ct) =>
        {
            Interlocked.Increment(ref hostRan);
            return Task.Delay(System.Threading.Timeout.Infinite, ct);
        });
        await using var endpoint = new WebRtcCallEndpoint(host, Options);
        await using WebRtcCall client = await WebRtcCall.OfferAsync(Options);

        WebRtcOfferResponse response = await endpoint.HandleOfferAsync(
            new WebRtcOfferRequest { Sdp = client.LocalDescription.Sdp },
            alice,
            (call, ct) =>
            {
                own.TrySetResult(call);
                return Task.Delay(System.Threading.Timeout.Infinite, ct);
            });
        await client.AcceptAnswerAsync(new WebRtcCallDescription { Sdp = response.Sdp });

        Call handled = await own.Task.WaitAsync(Timeout);
        Assert.Equal(response.PcId, handled.Id);
        Assert.Same(alice, handled.From);
        Assert.Equal(0, Volatile.Read(ref hostRan));
    }

    [Fact]
    public async Task Endpoint_WithoutACallerBothPartiesAreNull()
    {
        await using var host = new CallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        await using var endpoint = new WebRtcCallEndpoint(host, Options);
        await using WebRtcCall client = await WebRtcCall.OfferAsync(Options);

        WebRtcOfferResponse response = await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription.Sdp });

        Assert.True(host.TryGetCall(response.PcId, out Call? hosted));
        Assert.Null(hosted.From);
        Assert.Null(hosted.To);
    }

    [Fact]
    public async Task Endpoint_RestartPcKeepsTheCallerWhenTheRequestNamesNone()
    {
        var alice = new CallParty { UserId = "alice" };
        await using var host = new CallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        await using var endpoint = new WebRtcCallEndpoint(host, Options);
        await using WebRtcCall first = await WebRtcCall.OfferAsync(Options);
        WebRtcOfferResponse admitted = await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = first.LocalDescription.Sdp }, alice);
        Assert.True(host.TryGetCall(admitted.PcId, out Call? old));

        await using WebRtcCall second = await WebRtcCall.OfferAsync(Options);
        WebRtcOfferResponse restarted = await endpoint.HandleOfferAsync(
            new WebRtcOfferRequest { Sdp = second.LocalDescription.Sdp, PcId = admitted.PcId, RestartPc = true });

        Assert.Equal(admitted.PcId, restarted.PcId);
        await old!.WaitForEndAsync().WaitAsync(Timeout);
        Assert.Equal(CallEnd.RemoteHungUp, old.End);
        Assert.True(host.TryGetCall(restarted.PcId, out Call? replacement));
        Assert.NotSame(old, replacement);
        Assert.Same(alice, replacement.From);
        Assert.Null(replacement.To);
        Assert.Equal(1, host.ActiveCalls);
    }

    [Fact]
    public async Task Endpoint_RestartPcTakesTheCallerTheRequestNames()
    {
        var alice = new CallParty { UserId = "alice" };
        var bob = new CallParty { UserId = "bob" };
        await using var host = new CallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        await using var endpoint = new WebRtcCallEndpoint(host, Options);
        await using WebRtcCall first = await WebRtcCall.OfferAsync(Options);
        WebRtcOfferResponse admitted = await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = first.LocalDescription.Sdp }, alice);

        await using WebRtcCall second = await WebRtcCall.OfferAsync(Options);
        WebRtcOfferResponse restarted = await endpoint.HandleOfferAsync(
            new WebRtcOfferRequest { Sdp = second.LocalDescription.Sdp, PcId = admitted.PcId, RestartPc = true }, bob);

        Assert.True(host.TryGetCall(restarted.PcId, out Call? replacement));
        Assert.Same(bob, replacement.From);
    }

    [Fact]
    public async Task Endpoint_RestartPcForAnEndedCallAdmitsAFreshCallWithTheRequestsCaller()
    {
        var carol = new CallParty { UserId = "carol" };
        await using var host = new CallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        await using var endpoint = new WebRtcCallEndpoint(host, Options);
        await using WebRtcCall client = await WebRtcCall.OfferAsync(Options);

        WebRtcOfferResponse response = await endpoint.HandleOfferAsync(
            new WebRtcOfferRequest { Sdp = client.LocalDescription.Sdp, PcId = "pc_gone", RestartPc = true }, carol);

        // Nothing shows that the id was this client's: the server makes another.
        Assert.NotEqual("pc_gone", response.PcId);
        Assert.NotNull(response.ResumeToken);
        Assert.True(host.TryGetCall(response.PcId, out Call? hosted));
        Assert.Same(carol, hosted.From);
    }

    [Fact]
    public async Task Endpoint_RenegotiationKeepsTheRunningCallAndItsIdentity()
    {
        var alice = new CallParty { UserId = "alice" };
        await using var host = new CallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        await using var endpoint = new WebRtcCallEndpoint(host, Options);
        await using WebRtcCall client = await WebRtcCall.OfferAsync(Options);
        WebRtcOfferResponse admitted = await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription.Sdp }, alice);
        await client.AcceptAnswerAsync(new WebRtcCallDescription { Sdp = admitted.Sdp });
        await client.WaitForConnectedAsync().WaitAsync(Timeout);
        Assert.True(host.TryGetCall(admitted.PcId, out Call? running));
        await running.WaitForConnectedAsync().WaitAsync(Timeout);

        WebRtcOfferResponse renegotiated = await endpoint.HandleOfferAsync(
            new WebRtcOfferRequest { Sdp = client.LocalDescription.Sdp, PcId = admitted.PcId },
            new CallParty { UserId = "mallory" });

        Assert.Equal(admitted.PcId, renegotiated.PcId);
        Assert.True(host.TryGetCall(admitted.PcId, out Call? same));
        Assert.Same(running, same);
        Assert.Same(alice, same.From);
    }

    // ---- one-way negotiations ----

    [Fact]
    public async Task RecvOnlyOffer_AnswererOnlySends_OffererOnlyReceives_AndTheMissingDirectionsStayOpenAndIdle()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options);
        IAudioSource offererInbound = offerer.Audio.Inbound;
        IAudioSink offererOutbound = offerer.Audio.Outbound;

        // A listen-only client (for example a browser with no microphone) offers recvonly.
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription with { Sdp = WithDirection(offerer.LocalDescription.Sdp, "recvonly") }, Options);
        Assert.Contains("a=sendonly", answerer.LocalDescription.Sdp, StringComparison.Ordinal);
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);

        Assert.True(answerer.Audio.State.CanSend);
        Assert.False(answerer.Audio.State.CanReceive);
        Assert.True(offerer.Audio.State.CanReceive);
        Assert.False(offerer.Audio.State.CanSend);

        // The endpoints are the ones the offer created; the missing direction is idle, not completed.
        Assert.Same(offererInbound, offerer.Audio.Inbound);
        Assert.Same(offererOutbound, offerer.Audio.Outbound);
        await AssertDroppingOutboundAsync(offerer.Audio.Outbound);
        AssertIdleInbound(answerer.Audio.Inbound);

        // The direction that works carries audio.
        Task<int> heard = CountFramesAsync(offerer.Audio.Inbound, 20);
        await StreamToneAsync(answerer.Audio.Outbound, 40);
        Assert.Equal(20, await heard.WaitAsync(Timeout));
    }

    [Fact]
    public async Task SendOnlyOffer_AnswererOnlyReceives_OffererOnlySends_AndTheMissingDirectionsStayOpenAndIdle()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options);
        IAudioSource offererInbound = offerer.Audio.Inbound;
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription with { Sdp = WithDirection(offerer.LocalDescription.Sdp, "sendonly") }, Options);
        Assert.Contains("a=recvonly", answerer.LocalDescription.Sdp, StringComparison.Ordinal);
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);

        Assert.False(answerer.Audio.State.CanSend);
        Assert.True(answerer.Audio.State.CanReceive);
        Assert.False(offerer.Audio.State.CanReceive);
        Assert.True(offerer.Audio.State.CanSend);

        Assert.Same(offererInbound, offerer.Audio.Inbound);
        AssertIdleInbound(offerer.Audio.Inbound);
        await AssertDroppingOutboundAsync(answerer.Audio.Outbound);

        Task<int> heard = CountFramesAsync(answerer.Audio.Inbound, 20);
        await StreamToneAsync(offerer.Audio.Outbound, 40);
        Assert.Equal(20, await heard.WaitAsync(Timeout));
    }

    [Fact]
    public async Task RecvOnlyAnswerToTheOffer_NarrowsTheOfferersEndpointsAfterTheyWereCreated()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options);
        IAudioSource inbound = offerer.Audio.Inbound;
        IAudioSink outbound = offerer.Audio.Outbound;
        Assert.True(offerer.Audio.State.CanReceive);
        Assert.True(offerer.Audio.State.CanSend);

        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options);

        // The answer is edited to receive only: the offerer then only sends.
        await offerer.AcceptAnswerAsync(answerer.LocalDescription with { Sdp = WithDirection(answerer.LocalDescription.Sdp, "recvonly") });

        Assert.True(offerer.Audio.State.CanSend);
        Assert.False(offerer.Audio.State.CanReceive);
        Assert.Same(inbound, offerer.Audio.Inbound);
        Assert.Same(outbound, offerer.Audio.Outbound);
        AssertIdleInbound(offerer.Audio.Inbound);
        Assert.Equal(AudioSinkState.Open, offerer.Audio.Outbound.State);
    }

    [Fact]
    public async Task Renegotiation_TurnsAnAudioDirectionOffAndOnAgain_InTheCallsState()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options);
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options);
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        var both = new CallAudioState { CanReceive = true, CanSend = true };
        await using IAsyncEnumerator<CallAudioState> states = answerer.Audio.ReadStatesAsync().GetAsyncEnumerator();
        Assert.True(await states.MoveNextAsync());
        Assert.Equal(both, states.Current);

        await answerer.RenegotiateAsync(offerer.LocalDescription with { Sdp = WithDirection(offerer.LocalDescription.Sdp, "sendonly") }).WaitAsync(Timeout);
        Assert.True(await states.MoveNextAsync().AsTask().WaitAsync(Timeout));
        Assert.Equal(new CallAudioState { CanReceive = true }, states.Current);

        await answerer.RenegotiateAsync(offerer.LocalDescription).WaitAsync(Timeout);
        Assert.True(await states.MoveNextAsync().AsTask().WaitAsync(Timeout));
        Assert.Equal(both, states.Current);
        Assert.Equal(AudioSinkState.Open, answerer.Audio.Outbound.State);
        Assert.Equal(AudioSourceState.Open, answerer.Audio.Inbound.State);
    }

    // ---- endpoint lifetime ----

    [Fact]
    public async Task Endpoint_AnOfferAfterDisposeIsRefusedWithAClearError()
    {
        await using var host = new CallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        var endpoint = new WebRtcCallEndpoint(host, Options);
        await endpoint.DisposeAsync();
        await using WebRtcCall client = await WebRtcCall.OfferAsync(Options);

        var refused = await Assert.ThrowsAsync<CallException>(
            () => endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription.Sdp }));

        Assert.Equal(CallFailure.InvalidState, refused.Reason);
        Assert.Contains("stopped", refused.Message, StringComparison.Ordinal);
        Assert.Equal(0, host.ActiveCalls);
        Assert.False(host.IsDisposed);
    }

    [Fact]
    public async Task Endpoint_DisposeEndsOnlyItsOwnCalls()
    {
        await using var host = new CallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        var first = new WebRtcCallEndpoint(host, Options);
        await using var second = new WebRtcCallEndpoint(host, Options);
        await using WebRtcCall a = await WebRtcCall.OfferAsync(Options);
        await using WebRtcCall b = await WebRtcCall.OfferAsync(Options);
        WebRtcOfferResponse ours = await first.HandleOfferAsync(new WebRtcOfferRequest { Sdp = a.LocalDescription.Sdp });
        WebRtcOfferResponse theirs = await second.HandleOfferAsync(new WebRtcOfferRequest { Sdp = b.LocalDescription.Sdp });
        Assert.True(host.TryGetCall(ours.PcId, out Call? ourCall));

        await first.DisposeAsync();

        Assert.Equal(CallEnd.HostStopped, ourCall!.End);
        Assert.False(host.TryGetCall(ours.PcId, out _));
        Assert.True(host.TryGetCall(theirs.PcId, out Call? theirCall));
        Assert.Null(theirCall.End);
        Assert.Equal(1, host.ActiveCalls);
    }

    [Fact]
    public async Task Endpoint_DisposeCancelsAnOfferStillGatheringAndRefusesIt()
    {
        // A STUN server that never answers keeps the offer gathering candidates for seconds.
        using var silentStun = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        silentStun.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        WebRtcCallOptions slow = Options with
        {
            IceServers = new[] { new IceServerOptions { Uri = new Uri($"stun:127.0.0.1:{((IPEndPoint)silentStun.LocalEndPoint!).Port}") } },
            GatheringTimeout = TimeSpan.FromSeconds(20)
        };
        await using var host = new CallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        var endpoint = new WebRtcCallEndpoint(host, slow);
        await using WebRtcCall client = await WebRtcCall.OfferAsync(Options);

        Task<WebRtcOfferResponse> offer = endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription.Sdp });
        await ReceiveAsync(silentStun).WaitAsync(Timeout);   // the offer is mid-gathering
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await endpoint.DisposeAsync().AsTask().WaitAsync(Timeout);

        var refused = await Assert.ThrowsAsync<CallException>(() => offer.WaitAsync(Timeout));
        Assert.Equal(CallFailure.InvalidState, refused.Reason);
        Assert.True(clock.Elapsed < slow.GatheringTimeout / 2, $"Disposing took {clock.Elapsed}; it must not wait for gathering to finish.");
        Assert.Equal(0, host.ActiveCalls);

        // The host still admits calls: the cancelled admission released its reservation.
        await using var next = new WebRtcCallEndpoint(host, Options);
        await using WebRtcCall again = await WebRtcCall.OfferAsync(Options);
        await next.HandleOfferAsync(new WebRtcOfferRequest { Sdp = again.LocalDescription.Sdp });
        Assert.Equal(1, host.ActiveCalls);
    }

    [Fact]
    public async Task Endpoint_DisposeConcurrentWithManyOffersLeavesNoCallRunning()
    {
        const int Offers = 12;
        await using var host = new CallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        var endpoint = new WebRtcCallEndpoint(host, Options);
        var clients = new List<WebRtcCall>();
        try
        {
            for (int i = 0; i < Offers; i++)
            {
                clients.Add(await WebRtcCall.OfferAsync(Options));
            }

            using var go = new ManualResetEventSlim();
            Task<WebRtcOfferResponse>[] offers = clients
                .Select(client => Task.Run(() =>
                {
                    go.Wait();
                    return endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription.Sdp });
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
                catch (CallException refused)
                {
                    Assert.Equal(CallFailure.InvalidState, refused.Reason);
                }
            }

            Assert.Equal(0, host.ActiveCalls);
            Assert.InRange(answered, 0, Offers);
        }
        finally
        {
            foreach (WebRtcCall client in clients)
            {
                await client.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task Endpoint_TheHostStoppingFirstRefusesOffersWithAClearError()
    {
        var host = new CallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        await using var endpoint = new WebRtcCallEndpoint(host, Options);
        await host.DisposeAsync();
        await using WebRtcCall client = await WebRtcCall.OfferAsync(Options);

        var refused = await Assert.ThrowsAsync<CallException>(
            () => endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription.Sdp }));

        Assert.Equal(CallFailure.InvalidState, refused.Reason);
        Assert.Contains("host is stopped", refused.Message, StringComparison.Ordinal);
    }

    // ---- logging ----

    [Fact]
    public async Task Logging_AnAnsweredCallWritesTheWebRtcAndRtpEventsWithTheCallScope()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        var alice = new CallParty { UserId = "alice-user-7731" };
        WebRtcCallOptions logged = Options with { LoggerFactory = logs };
        await using var host = new CallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        var endpoint = new WebRtcCallEndpoint(host, logged);
        await using WebRtcCall client = await WebRtcCall.OfferAsync(Options);
        WebRtcOfferResponse response = await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription.Sdp }, alice);
        await client.AcceptAnswerAsync(new WebRtcCallDescription { Sdp = response.Sdp });
        await client.WaitForConnectedAsync().WaitAsync(Timeout);
        Assert.True(host.TryGetCall(response.PcId, out Call? hosted));
        await hosted.WaitForConnectedAsync().WaitAsync(Timeout);
        await endpoint.DisposeAsync();
        await WaitUntilAsync(() => logs.WithId(5202).Count == 1);

        CapturedLog answered = Assert.Single(logs.WithId(5000));
        Assert.Equal("HPD.Calls.WebRTC.WebRtcCallEndpoint", answered.Category);
        Assert.Equal(response.PcId, answered["CallId"]);

        CapturedLog identified = Assert.Single(logs.WithId(5001));
        Assert.Equal(LogLevel.Debug, identified.Level);
        Assert.Same(alice, identified["Caller"]);

        CapturedLog gathered = Assert.Single(logs.WithId(5050));
        Assert.Equal("HPD.Calls.WebRTC.WebRtcCall", gathered.Category);
        Assert.Equal(1, gathered["HostCount"]);

        Assert.Single(logs.WithId(5063));
        CapturedLog connected = Assert.Single(logs.WithId(5052));
        Assert.Equal(response.PcId, connected["CallId"]);
        Assert.Single(logs.WithId(5055));

        CapturedLog started = Assert.Single(logs.WithId(5200));
        Assert.Equal("HPD.Audio.Rtp.AudioPipeline", started.Category);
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
        await using var host = new CallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        await using var endpoint = new WebRtcCallEndpoint(host, Options with { LoggerFactory = logs });
        await using WebRtcCall client = await WebRtcCall.OfferAsync(Options);
        WebRtcOfferResponse admitted = await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription.Sdp });
        await client.AcceptAnswerAsync(new WebRtcCallDescription { Sdp = admitted.Sdp });
        await client.WaitForConnectedAsync().WaitAsync(Timeout);
        Assert.True(host.TryGetCall(admitted.PcId, out Call? running));
        await running.WaitForConnectedAsync().WaitAsync(Timeout);

        await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = client.LocalDescription.Sdp, PcId = admitted.PcId });
        Assert.Single(logs.WithId(5003));
        Assert.Single(logs.WithId(5062));

        // New ICE credentials: an ICE restart.
        await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = WithIceCredentials(client.LocalDescription.Sdp, "rst1"), PcId = admitted.PcId });
        CapturedLog restart = Assert.Single(logs.WithId(5059));
        Assert.Equal(LogLevel.Information, restart.Level);

        await using WebRtcCall replacement = await WebRtcCall.OfferAsync(Options);
        await endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = replacement.LocalDescription.Sdp, PcId = admitted.PcId, RestartPc = true });
        CapturedLog restartPc = Assert.Single(logs.WithId(5002));
        Assert.Equal(LogLevel.Information, restartPc.Level);
        Assert.Equal(admitted.PcId, restartPc["CallId"]);
    }

    [Fact]
    public async Task Logging_ADtlsFailureIsAWarningAndRefusalsAreDebug()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        WebRtcCallOptions logged = Options with { LoggerFactory = logs };
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(logged);
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options);
        await using WebRtcCall stranger = await WebRtcCall.OfferAsync(Options);
        await offerer.AcceptAnswerAsync(new WebRtcCallDescription { Sdp = ReplaceFingerprint(answerer.LocalDescription.Sdp, stranger.LocalDescription.Sdp) });
        await Assert.ThrowsAsync<CallException>(() => offerer.WaitForConnectedAsync().WaitAsync(Timeout));

        CapturedLog dtls = Assert.Single(logs.WithId(5054));
        Assert.Equal(LogLevel.Warning, dtls.Level);
        Assert.Equal(offerer.Id, dtls["CallId"]);
        Assert.NotNull(dtls.Exception);
        // DTLS runs at the peer connection, which logs the failure; no media session starts.
        CapturedLog connection = Assert.Single(logs.WithId(5722));
        Assert.Equal("HPD.Media.WebRTC.WebRtcPeerConnection", connection.Category);
        Assert.Equal(LogLevel.Warning, connection.Level);
        Assert.Empty(logs.WithId(5200));

        await using var host = new CallHost((_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        await using var endpoint = new WebRtcCallEndpoint(host, logged);
        await Assert.ThrowsAsync<CallException>(
            () => endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = "v=0", PcId = "pc_unknown" }));
        CapturedLog refused = Assert.Single(logs.WithId(5004));
        Assert.Equal(LogLevel.Debug, refused.Level);
        Assert.Equal(CallFailure.UnknownCall, refused["Failure"]);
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
        WebRtcCallOptions unreachable = Options with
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
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(unreachable);
        TimeSpan gathering = clock.Elapsed;

        // Both servers ran at once within the one budget, not 3 s each in turn, and the call keeps its host candidate.
        Assert.InRange(gathering, unreachable.GatheringTimeout * 0.9, unreachable.GatheringTimeout + TimeSpan.FromSeconds(3));
        Assert.Contains("typ host", offerer.LocalDescription.Sdp, StringComparison.Ordinal);
        Assert.DoesNotContain("typ srflx", offerer.LocalDescription.Sdp, StringComparison.Ordinal);
        Assert.DoesNotContain("typ relay", offerer.LocalDescription.Sdp, StringComparison.Ordinal);
        Assert.Empty(logs.WithId(5051));

        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options);
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        Assert.Equal(CallState.Connected, offerer.State);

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
        WebRtcCallOptions options = Options with
        {
            LoggerFactory = logs,
            GatheringTimeout = TimeSpan.FromSeconds(2),
            IceServers = new[]
            {
                stun.Options,
                new IceServerOptions { Uri = new Uri($"turn:127.0.0.1:{Port(blackHoleTurn)}"), Username = RelayingTurnServer.Username, Credential = RelayingTurnServer.Password }
            }
        };

        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(options);

        Assert.Contains("typ host", offerer.LocalDescription.Sdp, StringComparison.Ordinal);
        Assert.Contains("203.0.113.44", offerer.LocalDescription.Sdp, StringComparison.Ordinal);
        Assert.Contains("typ srflx", offerer.LocalDescription.Sdp, StringComparison.Ordinal);

        // Gathering reports its outcome as it completes, which can land just after the description under load.
        await WaitUntilAsync(() => logs.WithId(5155).Count == 1);
        Assert.Single(logs.WithId(5152));
        string servers = Assert.IsType<string>(Assert.Single(logs.WithId(5155))["Servers"]);
        Assert.StartsWith("turn:", servers, StringComparison.Ordinal);
        Assert.DoesNotContain("stun:", servers, StringComparison.Ordinal);

        // The unreachable srflx address does not matter: the call connects on its host candidate.
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options);
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
    }

    [Fact]
    public async Task Gathering_ReachableTurnWithUnreachableStun_IncludesTheRelayCandidate()
    {
        await using var turn = new RelayingTurnServer();
        using var blackHoleStun = BlackHole();
        WebRtcCallOptions options = Options with
        {
            GatheringTimeout = TimeSpan.FromSeconds(2),
            IceServers = new[] { new IceServerOptions { Uri = new Uri($"stun:127.0.0.1:{Port(blackHoleStun)}") }, turn.Options }
        };

        var clock = System.Diagnostics.Stopwatch.StartNew();
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(options);

        Assert.InRange(clock.Elapsed, options.GatheringTimeout * 0.75, options.GatheringTimeout + TimeSpan.FromSeconds(3));
        Assert.Contains("typ host", offerer.LocalDescription.Sdp, StringComparison.Ordinal);
        Assert.Contains("typ relay", offerer.LocalDescription.Sdp, StringComparison.Ordinal);
        Assert.Single(turn.RelayedEndPoints);
    }

    [Fact]
    public async Task Gathering_RelayOnlyWithAnUnreachableTurnServer_FailsWithTheRelayOnlyError()
    {
        using var blackHoleTurn = BlackHole();
        WebRtcCallOptions relayOnly = Options with
        {
            IcePolicy = IceGatheringPolicy.RelayOnly,
            GatheringTimeout = TimeSpan.FromSeconds(1.5),
            IceServers = new[] { new IceServerOptions { Uri = new Uri($"turn:127.0.0.1:{Port(blackHoleTurn)}"), Username = "u", Credential = "c" } }
        };

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var failure = await Assert.ThrowsAsync<CallException>(() => WebRtcCall.OfferAsync(relayOnly));

        Assert.Equal(CallFailure.IceFailed, failure.Reason);
        Assert.Contains("relay-only", failure.Message, StringComparison.Ordinal);
        Assert.InRange(clock.Elapsed, relayOnly.GatheringTimeout * 0.75, relayOnly.GatheringTimeout + TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Gathering_ATurnServerThatRefusesTheCredentialsIsAWarningAndTheCallGoesOn()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        await using var turn = new RelayingTurnServer();
        WebRtcCallOptions options = Options with
        {
            LoggerFactory = logs,
            GatheringTimeout = TimeSpan.FromSeconds(2),
            IceServers = new[] { new IceServerOptions { Uri = turn.Options.Uri, Username = RelayingTurnServer.Username, Credential = "wrong-secret-5517" } }
        };

        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(options);

        Assert.Contains("typ host", offerer.LocalDescription.Sdp, StringComparison.Ordinal);
        Assert.DoesNotContain("typ relay", offerer.LocalDescription.Sdp, StringComparison.Ordinal);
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

    private static async Task AssertDroppingOutboundAsync(IAudioSink sink)
    {
        Assert.Equal(AudioSinkState.Open, sink.State);
        AudioFormat format = sink.PreferredFormat!.Value;
        int samples = format.SampleRate / 50;
        var frame = new AudioFrame { Data = new byte[samples * format.ChannelCount * 2], Format = format, SamplesPerChannel = samples };
        Assert.True(sink.TryWrite(frame));   // taken and dropped, not an error
        await sink.WriteAsync(frame);
    }

    private static void AssertIdleInbound(IAudioSource source)
    {
        Assert.Equal(AudioSourceState.Open, source.State);
        Assert.False(source.TryRead(out _));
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
