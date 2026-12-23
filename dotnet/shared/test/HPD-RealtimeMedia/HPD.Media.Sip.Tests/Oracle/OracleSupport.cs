#nullable enable

using System.Collections.Concurrent;
using System.Net;
using System.Threading.Channels;
using HPD.Media.Sip.Tests.Transport;
using HPD.Media.Tests.Shared.Sip;
using WireNameAddress = HPD.Media.Tests.Shared.Sip.SipNameAddress;
using WireVia = HPD.Media.Tests.Shared.Sip.SipVia;

namespace HPD.Media.Sip.Tests.Oracle;

/// <summary>
/// A <see cref="SipStack"/> on a real UDP socket on loopback and the independent scripted peer (manual mode) on another:
/// the oracle checks of design section 13.5 drive the stack through its public API and judge it only by the bytes the
/// peer receives.
/// </summary>
internal sealed class OracleRig : IAsyncDisposable
{
    /// <summary>Timers short enough for real-time tests: 64·T1 = 3.2 s.</summary>
    public static readonly SipTimerOptions FastTimers = new() { T1 = TimeSpan.FromMilliseconds(50), T2 = TimeSpan.FromMilliseconds(400), T4 = TimeSpan.FromMilliseconds(500) };

    private readonly Channel<SipIncomingInvite> invites = Channel.CreateUnbounded<SipIncomingInvite>();

    private OracleRig(SipStack stack, ScriptedSipPeer peer, ConcurrentManualTime? clock)
    {
        Stack = stack;
        Peer = peer;
        Clock = clock;
        StackEndPoint = stack.Listeners.Single(l => l.Protocol == SipTransportProtocol.Udp).BoundEndPoint;
        stack.IncomingInvite = (invite, _) =>
        {
            invites.Writer.TryWrite(invite);
            return ValueTask.CompletedTask;
        };
    }

    /// <summary>Waits for the next new INVITE the stack hands to its application (the handler only queues it).</summary>
    public async Task<SipIncomingInvite> NextInviteAsync(TimeSpan? timeout = null)
    {
        using var cancel = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        return await invites.Reader.ReadAsync(cancel.Token);
    }

    public SipStack Stack { get; }

    public ScriptedSipPeer Peer { get; }

    /// <summary>Gets the manual clock the stack runs on, or null for the system clock.</summary>
    public ConcurrentManualTime? Clock { get; }

    public IPEndPoint StackEndPoint { get; }

    /// <summary>Gets the pump to pass to the peer's waits: fires the manual clock's due (zero-delay) timers; null on the system clock.</summary>
    public Action? Pump => Clock is { } clock ? () => clock.Advance(TimeSpan.Zero) : null;

    /// <summary>Gets the stack's address as a Request-URI for the peer.</summary>
    public string StackUri(string user = "stack") => $"sip:{user}@127.0.0.1:{StackEndPoint.Port}";

    /// <summary>Gets the peer's address as a target for the stack.</summary>
    public SipUri PeerTarget(string user = "oracle") => SipUri.Parse($"sip:{user}@127.0.0.1:{Peer.LocalEndPoint.Port}");

    /// <summary>Gets where the peer sends: the stack's socket.</summary>
    public IPEndPoint To => StackEndPoint;

    public static async Task<OracleRig> StartAsync(Func<SipStackOptions, SipStackOptions>? configure = null, ConcurrentManualTime? clock = null)
    {
        var options = new SipStackOptions
        {
            Listeners = [new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = new IPEndPoint(IPAddress.Loopback, 0) }],
            UserAgent = "HPD-Oracle-Test",
            TimeProvider = clock ?? TimeProvider.System
        };
        options = configure?.Invoke(options) ?? options;
        SipStack stack = await SipStack.StartAsync(options);
        ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { BindAddress = IPAddress.Loopback, Manual = true, UserName = "oracle" });
        return new OracleRig(stack, peer, clock);
    }

    /// <summary>Creates a user agent client session toward the peer.</summary>
    public SipInviteSession Call(OracleDescriptions descriptions, Func<SipInviteOptions, SipInviteOptions>? configure = null)
    {
        var options = new SipInviteOptions { Target = PeerTarget(), From = SipNameAddress.Parse("\"Stack\" <sip:stack@127.0.0.1>") };
        return Stack.CreateInvite(configure?.Invoke(options) ?? options, descriptions);
    }

    /// <summary>Waits for a message at the peer (pumping the manual clock, if any).</summary>
    public Task<ScriptedSipDatagram> TakeAsync(Func<SipWireMessage, bool> predicate, TimeSpan? timeout = null, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(predicate))] string? what = null) =>
        Peer.TakeAsync(predicate, timeout, Pump, what);

    /// <summary>Waits for a request with <paramref name="method"/> (and Call-ID, when given).</summary>
    public async Task<SipWireMessage> RequestAsync(string method, string? callId = null, TimeSpan? timeout = null) =>
        (await Peer.TakeAsync(m => m.IsRequest && m.Method == method && (callId is null || m.CallId == callId), timeout, Pump, $"{method} {callId}")).Wire;

    /// <summary>Waits for a response with <paramref name="status"/> to a request of <paramref name="cseqMethod"/> in <paramref name="callId"/>.</summary>
    public async Task<SipWireMessage> ResponseAsync(int status, string cseqMethod, string callId, TimeSpan? timeout = null) =>
        (await Peer.TakeAsync(m => !m.IsRequest && m.StatusCode == status && m.CSeqMethod == cseqMethod && m.CallId == callId, timeout, Pump, $"{status} to {cseqMethod} {callId}")).Wire;

    /// <summary>Sends a message from the peer to the stack.</summary>
    public Task SendAsync(SipWireMessage message) => Peer.SendRawAsync(message.ToBytes(), StackEndPoint);

    /// <summary>
    /// With the manual clock: moves to <paramref name="instant"/> (measured from <paramref name="origin"/>) minus 1 ms and
    /// asserts nothing matching arrives, then to the instant itself and returns the message that must arrive then.
    /// </summary>
    public async Task<ScriptedSipDatagram> ExpectAtAsync(TimeSpan origin, TimeSpan instant, Func<SipWireMessage, bool> predicate, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(predicate))] string? what = null)
    {
        ConcurrentManualTime clock = Clock ?? throw new InvalidOperationException("The rig runs on the system clock.");

        // The stack arms the timer that sends at the instant on its own thread. Were the clock moved first, the timer would
        // count from the later time.
        await Ua.UaWait.UntilAsync(() => clock.IsArmedAt(origin + instant));
        TimeSpan before = origin + instant - TimeSpan.FromMilliseconds(1);
        long mark = Peer.Mark();
        await AdvanceToAsync(before);
        await Task.Delay(50);
        IReadOnlyList<ScriptedSipDatagram> early = Peer.Since(mark, predicate);
        Assert.True(early.Count == 0, $"{what} arrived before {instant.TotalMilliseconds} ms: {string.Join(", ", early.Select(d => d.StartLine))}");
        clock.Advance(TimeSpan.FromMilliseconds(1));
        return await Peer.TakeAsync(predicate, null, Pump, what);
    }

    /// <summary>With the manual clock: moves to <paramref name="target"/> (clock elapsed time) in steps of at most 500 ms.</summary>
    public async Task AdvanceToAsync(TimeSpan target)
    {
        ConcurrentManualTime clock = Clock ?? throw new InvalidOperationException("The rig runs on the system clock.");
        while (clock.Elapsed < target)
        {
            TimeSpan step = target - clock.Elapsed;
            clock.Advance(step > TimeSpan.FromMilliseconds(500) ? TimeSpan.FromMilliseconds(500) : step);
            await Task.Delay(5);
        }
    }

    /// <summary>Moves the manual clock forward in steps, letting real I/O complete between them.</summary>
    public async Task AdvanceAsync(TimeSpan by, TimeSpan? step = null)
    {
        ConcurrentManualTime clock = Clock ?? throw new InvalidOperationException("The rig runs on the system clock.");
        await clock.AdvanceInStepsAsync(by, step ?? by, settleMilliseconds: 10);
    }

    /// <summary>Asserts the stack still serves requests: an OPTIONS from a new Call-ID gets 200.</summary>
    public async Task AssertHealthyAsync()
    {
        SipWireMessage options = Peer.CreateRequest("OPTIONS", StackUri());
        await SendAsync(options);
        SipWireMessage ok = await ResponseAsync(200, "OPTIONS", options.CallId);
        Assert.Equal(options.TopVia!.Branch, ok.TopVia!.Branch);
    }

    public async ValueTask DisposeAsync()
    {
        if (Clock is { } clock)
        {
            Task dispose = Stack.DisposeAsync().AsTask();
            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            while (!dispose.IsCompleted && DateTime.UtcNow < deadline)
            {
                clock.Advance(TimeSpan.FromMilliseconds(500));
                await Task.Delay(2);
            }

            await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        }
        else
        {
            await Stack.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }

        await Peer.DisposeAsync();
    }
}

/// <summary>A description handler with fixed SDP that records every call the session makes.</summary>
internal sealed class OracleDescriptions : ISipSessionDescriptionHandler
{
    public const string StackSdp = "v=0\r\no=stack 1 1 IN IP4 127.0.0.1\r\ns=-\r\nc=IN IP4 127.0.0.1\r\nt=0 0\r\nm=audio 40000 RTP/AVP 0\r\n";

    private readonly ConcurrentQueue<string> log = new();

    public IReadOnlyList<string> ContentTypes { get; init; } = ["application/sdp"];

    /// <summary>Gets or sets a task AnswerAsync waits for first (holds an incoming offer unanswered), or null.</summary>
    public Func<Task>? AnswerGate { get; set; }

    public ConcurrentQueue<(SipOfferContext Context, SipBody Offer)> Offers { get; } = new();

    public ConcurrentQueue<(SipOfferContext Context, SipBody Offer)> Answered { get; } = new();

    public ConcurrentQueue<(SipAnswerContext Context, SipBody Answer)> Applied { get; } = new();

    public ConcurrentQueue<(SipOfferContext Context, SipResponse? Response)> Failed { get; } = new();

    public IReadOnlyList<string> Log => [.. log];

    public ValueTask<SipBody> CreateOfferAsync(SipOfferContext context, CancellationToken cancellationToken)
    {
        SipBody offer = SipBody.Sdp(StackSdp);
        Offers.Enqueue((context, offer));
        log.Enqueue("offer " + context.Kind);
        return ValueTask.FromResult(offer);
    }

    public async ValueTask<SipAnswerResult> AnswerAsync(SipBody offer, SipOfferContext context, CancellationToken cancellationToken)
    {
        if (AnswerGate is { } gate)
        {
            await gate();
        }

        Answered.Enqueue((context, offer));
        log.Enqueue("answer " + context.Kind);
        return SipAnswerResult.Accept(SipBody.Sdp(StackSdp));
    }

    public ValueTask<SipApplyResult> ApplyAnswerAsync(SipBody answer, SipAnswerContext context, CancellationToken cancellationToken)
    {
        Applied.Enqueue((context, answer));
        log.Enqueue("apply " + context.OfferKind + (context.Provisional ? " provisional" : string.Empty) + (context.Reliable ? " reliable" : string.Empty));
        return ValueTask.FromResult(SipApplyResult.Accept());
    }

    public void OfferFailed(SipOfferContext context, SipResponse? response)
    {
        Failed.Enqueue((context, response));
        log.Enqueue("offer-failed " + context.Kind + " " + (response?.StatusCode ?? 0));
    }

    public void AnswerDiscarded(SipOfferContext context) => log.Enqueue("answer-discarded " + context.Kind);
}

/// <summary>Reads a session's events as they arrive.</summary>
internal sealed class OracleEvents
{
    private readonly ConcurrentQueue<SipSessionEvent> events = new();

    public OracleEvents(SipInviteSession session)
    {
        Completion = Task.Run(async () =>
        {
            await foreach (SipSessionEvent e in session.ReadEventsAsync())
            {
                events.Enqueue(e);
            }
        });
    }

    public Task Completion { get; }

    public IReadOnlyList<T> OfType<T>() where T : SipSessionEvent => events.OfType<T>().ToList();

    public SipSessionTermination? Terminated => events.OfType<SipSessionEvent.Terminated>().FirstOrDefault()?.Termination;
}

/// <summary>Assertions and small helpers on wire messages.</summary>
internal static class Wire
{
    /// <summary>The SDP the scripted peer offers and answers with.</summary>
    public const string PeerSdp = "v=0\r\no=oracle 7 7 IN IP4 127.0.0.1\r\ns=-\r\nc=IN IP4 127.0.0.1\r\nt=0 0\r\nm=audio 41000 RTP/AVP 0\r\n";

    public static bool IsRequest(this SipWireMessage message, string method, string callId) =>
        message.IsRequest && message.Method == method && message.CallId == callId;

    public static bool IsResponse(this SipWireMessage message, int status, string cseqMethod, string callId) =>
        !message.IsRequest && message.StatusCode == status && message.CSeqMethod == cseqMethod && message.CallId == callId;

    /// <summary>Gets the URI of a name-addr header (From, To, Contact).</summary>
    public static string UriOf(string header) => WireNameAddress.Parse(header).Uri;

    /// <summary>Gets the tag of a name-addr header.</summary>
    public static string? TagOf(string header) => WireNameAddress.Parse(header).Tag;

    /// <summary>Asserts a Reason header (RFC 3326) with protocol SIP and <paramref name="cause"/>.</summary>
    public static void AssertReason(SipWireMessage message, int cause)
    {
        string? reason = message.Get("Reason");
        Assert.False(reason is null, $"{message.Describe()} carries no Reason.");
        string[] parts = reason!.Split(';', StringSplitOptions.TrimEntries);
        Assert.Equal("SIP", parts[0], ignoreCase: true);
        Assert.Contains(parts, p => p.Replace(" ", string.Empty, StringComparison.Ordinal).Equals("cause=" + cause, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Asserts the request follows RFC 3261 section 8.1.1: magic-cookie branch, Max-Forwards, From tag, Call-ID, CSeq.</summary>
    public static void AssertWellFormedRequest(SipWireMessage request)
    {
        Assert.NotNull(request.TopVia);
        Assert.Equal("UDP", request.TopVia!.Transport, ignoreCase: true);
        Assert.StartsWith(WireVia.MagicCookie, request.TopVia.Branch, StringComparison.Ordinal);
        Assert.True(request.TopVia.Branch!.Length > WireVia.MagicCookie.Length);
        Assert.NotEqual("0.0.0.0", request.TopVia.Host);
        Assert.NotNull(request.Get("Max-Forwards"));
        Assert.NotNull(request.FromTag);
        Assert.False(string.IsNullOrEmpty(request.CallId));
        Assert.Equal(request.Method, request.CSeqMethod);
    }
}
