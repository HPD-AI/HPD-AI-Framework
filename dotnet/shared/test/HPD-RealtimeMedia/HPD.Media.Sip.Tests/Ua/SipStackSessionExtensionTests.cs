#nullable enable

using System.Net;
using HPD.Media.Sip.Tests.Transport;

namespace HPD.Media.Sip.Tests.Ua;

/// <summary>
/// The session extensions as the stack wires them (decisions 25, 26; RFC 3891): calls between two stacks on the loop
/// network negotiate 100rel with PRACK and session timers end to end, and INVITEs advertise <c>Supported: replaces</c>.
/// </summary>
public sealed class SipStackSessionExtensionTests
{
    private static readonly IPEndPoint AEndPoint = new(IPAddress.Parse("192.0.2.1"), 5060);
    private static readonly IPEndPoint BEndPoint = new(IPAddress.Parse("192.0.2.2"), 5060);

    private static (SipLoopNetwork Network, SipStack A, SipStack B) Pair(Func<SipStackOptions, SipStackOptions>? a = null, Func<SipStackOptions, SipStackOptions>? b = null)
    {
        var network = new SipLoopNetwork(TimeProvider.System);
        var resolver = new LoopResolver();
        SipStackOptions Options(IPEndPoint endPoint) => new() { Listeners = [new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = endPoint }] };
        SipStack stackA = SipStack.Start((a ?? (o => o))(Options(AEndPoint)), network.CreateTransport(AEndPoint), resolver);
        SipStack stackB = SipStack.Start((b ?? (o => o))(Options(BEndPoint)), network.CreateTransport(BEndPoint), resolver);
        return (network, stackA, stackB);
    }

    private static IEnumerable<SipMessage> Sent(SipLoopNetwork network, IPEndPoint from) =>
        network.Log.Where(p => p.From.Equals(from) && !p.Dropped)
            .Select(p => SipMessageParser.Parse(p.Bytes, SipParseMode.Datagram).Message)
            .OfType<SipMessage>();

    private static string Joined(SipMessage message, string name) => string.Join(", ", message.Headers.GetAll(name));

    [Fact]
    public async Task ReliableProvisionalIsAcknowledgedWithPrackThroughTheStack()
    {
        (SipLoopNetwork network, SipStack a, SipStack b) = Pair(b: o => o with { ReliableProvisionals = SipReliableProvisionals.WhenSupported });
        try
        {
            b.IncomingInvite = (invite, token) =>
            {
                SipInviteSession session = invite.Accept(new FixedDescriptions());
                _ = Task.Run(async () =>
                {
                    await session.SendProvisionalAsync(180, reliable: true);

                    // Answer only once the PRACK arrived: loop deliveries on the system clock are independent timers, so a
                    // 2xx sent right away can overtake the 180 (UDP keeps no order), and a UAC that is already confirmed
                    // rightly ignores the late reliable 180 without acknowledging it.
                    await UaWait.UntilAsync(() => Sent(network, AEndPoint).OfType<SipRequest>().Any(r => r.Method == SipMethod.Prack));
                    await session.AcceptAsync();
                });
                return ValueTask.CompletedTask;
            };
            SipInviteSession caller = a.CreateInvite(
                new SipInviteOptions { Target = SipUri.Parse("sip:bob@192.0.2.2"), From = SipNameAddress.Parse("<sip:alice@example.com>") },
                new FixedDescriptions());
            Assert.Equal(SipInviteOutcomeKind.Connected, (await caller.InviteAsync().WithTimeout()).Kind);

            SipRequest invite = Sent(network, AEndPoint).OfType<SipRequest>().First(r => r.Method == SipMethod.Invite);
            Assert.Contains("100rel", Joined(invite, "Supported"), StringComparison.Ordinal);
            Assert.Contains("replaces", Joined(invite, "Supported"), StringComparison.Ordinal);
            Assert.Contains("PRACK", Joined(invite, "Allow"), StringComparison.Ordinal);

            SipResponse ringing = Sent(network, BEndPoint).OfType<SipResponse>().First(r => r.StatusCode == 180);
            Assert.Contains("100rel", Joined(ringing, "Require"), StringComparison.Ordinal);
            Assert.NotNull(ringing.Headers.Get("RSeq"));

            await UaWait.UntilAsync(() => Sent(network, AEndPoint).OfType<SipRequest>().Any(r => r.Method == SipMethod.Prack));
            SipRequest prack = Sent(network, AEndPoint).OfType<SipRequest>().First(r => r.Method == SipMethod.Prack);
            Assert.Equal($"{ringing.Headers.Get("RSeq")} {invite.CSeq.Number} INVITE", prack.Headers.Get("RAck"));
            await caller.EndAsync().WithTimeout();
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
        }
    }

    [Fact]
    public async Task RequiredReliableProvisionalsAreRefusedWhenDisabled()
    {
        (SipLoopNetwork _, SipStack a, SipStack b) = Pair(b: o => o with { ReliableProvisionals = SipReliableProvisionals.Never, OfferReliableProvisionals = false });
        try
        {
            b.IncomingInvite = (invite, token) => invite.RejectAsync(603);
            SipInviteSession caller = a.CreateInvite(
                new SipInviteOptions
                {
                    Target = SipUri.Parse("sip:bob@192.0.2.2"),
                    From = SipNameAddress.Parse("<sip:alice@example.com>"),
                    Decorate = request => request.Headers.Set("Require", "100rel")
                },
                new FixedDescriptions());
            SipInviteOutcome outcome = await caller.InviteAsync().WithTimeout();
            Assert.Equal(420, outcome.StatusCode);
            Assert.Contains("100rel", Joined(outcome.Response!, "Unsupported"), StringComparison.Ordinal);
            await caller.DisposeAsync();
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
        }
    }

    [Fact]
    public async Task SessionTimerIsNegotiatedThroughTheStack()
    {
        (SipLoopNetwork network, SipStack a, SipStack b) = Pair(
            a: o => o with { SessionTimers = new SipSessionTimerOptions { Mode = SipSessionTimerMode.Request, SessionExpires = TimeSpan.FromSeconds(300) } });
        try
        {
            var answered = new TaskCompletionSource<SipInviteSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            b.IncomingInvite = (invite, token) =>
            {
                SipInviteSession session = invite.Accept(new FixedDescriptions());
                answered.TrySetResult(session);
                _ = session.AcceptAsync().AsTask();
                return ValueTask.CompletedTask;
            };
            SipInviteSession caller = a.CreateInvite(
                new SipInviteOptions { Target = SipUri.Parse("sip:bob@192.0.2.2"), From = SipNameAddress.Parse("<sip:alice@example.com>") },
                new FixedDescriptions());
            Assert.Equal(SipInviteOutcomeKind.Connected, (await caller.InviteAsync().WithTimeout()).Kind);

            SipRequest invite = Sent(network, AEndPoint).OfType<SipRequest>().First(r => r.Method == SipMethod.Invite);
            Assert.Contains("timer", Joined(invite, "Supported"), StringComparison.Ordinal);
            Assert.StartsWith("300", invite.Headers.Get("Session-Expires"), StringComparison.Ordinal);
            Assert.NotNull(invite.Headers.Get("Min-SE"));

            SipResponse ok = Sent(network, BEndPoint).OfType<SipResponse>().First(r => r.StatusCode == 200 && r.CSeq.Method == SipMethod.Invite);
            string sessionExpires = ok.Headers.Get("Session-Expires")!;
            Assert.StartsWith("300", sessionExpires, StringComparison.Ordinal);
            Assert.Contains("refresher=", sessionExpires, StringComparison.Ordinal);
            Assert.Contains("timer", Joined(ok, "Require"), StringComparison.Ordinal);

            _ = await answered.Task.WithTimeout();
            await caller.EndAsync().WithTimeout();
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
        }
    }

    [Fact]
    public async Task OptionsAnswerAdvertisesTheEnabledExtensions()
    {
        await using StackHarness defaults = StackHarness.Create();
        defaults.SendToStack(StackHarness.Request("OPTIONS", callId: "ext1"));
        SipResponse answer = (await defaults.Peer.WaitForAsync(m => m.Status == 200)).Response;
        string supported = Joined(answer, "Supported");
        Assert.Contains("replaces", supported, StringComparison.Ordinal);
        Assert.Contains("100rel", supported, StringComparison.Ordinal);
        Assert.Contains("timer", supported, StringComparison.Ordinal);
        Assert.Contains("norefersub", supported, StringComparison.Ordinal);

        await using StackHarness off = StackHarness.Create(o => o with
        {
            ReliableProvisionals = SipReliableProvisionals.Never,
            OfferReliableProvisionals = false,
            SessionTimers = new SipSessionTimerOptions { Mode = SipSessionTimerMode.Off }
        });
        off.SendToStack(StackHarness.Request("OPTIONS", callId: "ext2"));
        SipResponse plain = (await off.Peer.WaitForAsync(m => m.Status == 200)).Response;
        Assert.DoesNotContain("100rel", Joined(plain, "Supported"), StringComparison.Ordinal);
        Assert.DoesNotContain("timer", Joined(plain, "Supported"), StringComparison.Ordinal);
        Assert.DoesNotContain("PRACK", Joined(plain, "Allow"), StringComparison.Ordinal);
    }

    private sealed class FixedDescriptions : ISipSessionDescriptionHandler
    {
        private static readonly SipBody Sdp = SipBody.Sdp("v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=-\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\nm=audio 4000 RTP/AVP 0\r\n");

        public IReadOnlyList<string> ContentTypes { get; } = ["application/sdp"];

        public ValueTask<SipBody> CreateOfferAsync(SipOfferContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Sdp);

        public ValueTask<SipAnswerResult> AnswerAsync(SipBody offer, SipOfferContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(SipAnswerResult.Accept(Sdp));

        public ValueTask<SipApplyResult> ApplyAnswerAsync(SipBody answer, SipAnswerContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(SipApplyResult.Accept());

        public void OfferFailed(SipOfferContext context, SipResponse? response)
        {
        }

        public void AnswerDiscarded(SipOfferContext context)
        {
        }
    }
}
