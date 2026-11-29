#nullable enable

using HPD.Media.Sip.Tests.Transport;

namespace HPD.Media.Sip.Tests.Sessions;

/// <summary>
/// RFC 3262 end to end: two INVITE sessions over the loop network with the real transaction and dialog layers and fake
/// time (design section 13.3, "100rel"). Scenarios follow pjsip's <c>pjt/inv_offer_answer_test.c:825-1002</c> ("Standard
/// INVITE with offer, with 100rel", "INVITE with no offer, with 100rel") plus the failure paths of design section 8.8.
/// </summary>
public sealed class SipReliableProvisionalsSessionTests
{
    private static SipReliableProvisionalsExtensionFactory Factory(SipReliableProvisionals policy = SipReliableProvisionals.WhenRequired, bool offer = true) =>
        new(policy, offer);

    private static Func<SipInviteOptions, SipInviteOptions> Require100rel =>
        options => options with { Decorate = request => request.Headers.Add(SipHeaderNames.Require, "100rel") };

    [Fact]
    public async Task UacAdvertises100rel_AndUasSendsUnreliableWhenOnlySupported()
    {
        await using var h = new SessionExtensionHarness([Factory()], [Factory()]);
        var alice = new RecordingDescriptions("alice");
        var bob = new RecordingDescriptions("bob");
        await h.ConnectAsync(alice, bob, answer: async uas =>
        {
            await uas.SendProvisionalAsync(180);
            await uas.AcceptAsync();
        });

        SipMessage invite = h.Messages(h.Alice, "INVITE ").First();
        Assert.Contains("100rel", invite.Headers.GetAll(SipHeaderNames.Supported));
        SipMessage ringing = h.Messages(h.Bob, "SIP/2.0 180").First();
        Assert.False(ringing.Headers.Contains(SipHeaderNames.RSeq));
        Assert.Empty(h.Sent(h.Alice, "PRACK "));
    }

    [Fact]
    public async Task OfferToPeersOff_RemovesTheTag()
    {
        await using var h = new SessionExtensionHarness([Factory(offer: false)], [Factory()]);
        await h.ConnectAsync(new RecordingDescriptions("alice"), new RecordingDescriptions("bob"));
        SipMessage invite = h.Messages(h.Alice, "INVITE ").First();
        Assert.DoesNotContain("100rel", invite.Headers.GetAll(SipHeaderNames.Supported));
    }

    [Fact]
    public async Task Reliable183WithAnswer_IsPracked_AndCompletesTheOfferEarly()
    {
        // pjt/inv_offer_answer_test.c "Standard INVITE with offer, with 100rel".
        await using var h = new SessionExtensionHarness([Factory()], [Factory()]);
        var alice = new RecordingDescriptions("alice");
        var bob = new RecordingDescriptions("bob");
        await h.ConnectAsync(alice, bob, Require100rel, async uas =>
        {
            await uas.SendProvisionalAsync(183, includeBody: true);
            await uas.AcceptAsync();
        });

        SipMessage progress = h.Messages(h.Bob, "SIP/2.0 183").First();
        Assert.Contains("100rel", progress.Headers.GetAll(SipHeaderNames.Require));
        Assert.True(progress.Headers.TryGet(SipHeaderFields.RSeq, out SipRSeq rseq));
        Assert.InRange(rseq.Value, 1u, (uint)int.MaxValue);

        SipRequest prack = Assert.IsType<SipRequest>(Assert.Single(h.Messages(h.Alice, "PRACK ")));
        Assert.True(prack.Headers.TryGet(SipHeaderFields.RAck, out SipRAck rack));
        Assert.Equal(rseq.Value, rack.RSeq);
        Assert.Equal(progress.CSeq.Number, rack.CSeqNumber);
        Assert.Equal(SipMethod.Invite, rack.Method);
        Assert.Single(h.Messages(h.Bob, "SIP/2.0 200 OK"), m => m.CSeq.Method == SipMethod.Prack);

        // The answer arrived reliably in the 183; the 2xx after it is not a second answer (issue 414).
        Assert.Contains(alice.Calls, call => call.Contains("reliable", StringComparison.Ordinal));
        Assert.Single(alice.AppliedAnswers);

        // The 2xx went out after the PRACK's 2xx.
        TimeSpan prackOk = h.Sent(h.Bob, "SIP/2.0 200").First(p => CSeqMethod(p) == SipMethod.Prack).SentAt;
        TimeSpan inviteOk = h.Sent(h.Bob, "SIP/2.0 200").First(p => CSeqMethod(p) == SipMethod.Invite).SentAt;
        Assert.True(inviteOk >= prackOk);
    }

    [Fact]
    public async Task ApplicationAskedReliable_PeerOnlySupports_IsReliable()
    {
        await using var h = new SessionExtensionHarness([Factory()], [Factory()]);
        await h.ConnectAsync(new RecordingDescriptions("alice"), new RecordingDescriptions("bob"), answer: async uas =>
        {
            await uas.SendProvisionalAsync(180, reliable: true);
            await uas.AcceptAsync();
        });

        Assert.True(h.Messages(h.Bob, "SIP/2.0 180").First().Headers.Contains(SipHeaderNames.RSeq));
        Assert.Single(h.Sent(h.Alice, "PRACK "));
    }

    [Fact]
    public async Task WhenSupportedPolicy_MakesEveryProvisionalReliable_InOrder()
    {
        await using var h = new SessionExtensionHarness([Factory()], [Factory(SipReliableProvisionals.WhenSupported)]);
        await h.ConnectAsync(new RecordingDescriptions("alice"), new RecordingDescriptions("bob"), answer: async uas =>
        {
            await uas.SendProvisionalAsync(180);
            await uas.SendProvisionalAsync(183, includeBody: true);
            await uas.AcceptAsync();
        });

        IReadOnlyList<SipMessage> provisionals = h.Messages(h.Bob, "SIP/2.0 18");
        uint first = uint.Parse(provisionals.First(m => m.Headers.Get("CSeq")!.Contains("INVITE")).Headers.Get(SipHeaderNames.RSeq)!);
        Assert.Contains(provisionals, m => m.Headers.Get(SipHeaderNames.RSeq) == (first + 1).ToString());
        IReadOnlyList<SipMessage> pracks = h.Messages(h.Alice, "PRACK ");
        Assert.Equal(2, pracks.Count);
        Assert.StartsWith($"{first} ", pracks[0].Headers.Get(SipHeaderNames.RAck), StringComparison.Ordinal);
        Assert.StartsWith($"{first + 1} ", pracks[1].Headers.Get(SipHeaderNames.RAck), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OfferInReliableProvisional_IsAnsweredInThePrack()
    {
        // pjt/inv_offer_answer_test.c "INVITE with no offer, with 100rel"; RFC 3262 section 5.
        await using var h = new SessionExtensionHarness([Factory()], [Factory()]);
        var alice = new RecordingDescriptions("alice");
        var bob = new RecordingDescriptions("bob");
        await h.ConnectAsync(
            alice,
            bob,
            options => Require100rel(options) with { OfferInInvite = false },
            async uas =>
            {
                await uas.SendProvisionalAsync(183, includeBody: true, reliable: true);
                await uas.AcceptAsync();
            });

        SipMessage progress = h.Messages(h.Bob, "SIP/2.0 183").First();
        Assert.Contains("s=offer", SessionExtensionHarness.Body(progress), StringComparison.Ordinal);
        SipMessage prack = Assert.Single(h.Messages(h.Alice, "PRACK "));
        Assert.Contains("s=answer", SessionExtensionHarness.Body(prack), StringComparison.Ordinal);
        Assert.Contains(alice.AnsweredOffers, entry => entry.Context.Kind == SipOfferKind.OfferInReliableProvisional);
        Assert.Contains(bob.Calls, call => call.StartsWith("apply", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The2xxWaitsForThePrack()
    {
        // RFC 3262 sections 3 and 5; pjua/sip_100rel.c:787-802.
        await using var h = new SessionExtensionHarness([Factory()], [Factory()]);
        bool dropPrack = true;
        h.Network.DropRule = packet => dropPrack && packet.Text.StartsWith("PRACK ", StringComparison.Ordinal);
        SipInviteSession uac = h.Alice.Call(h.Bob, new RecordingDescriptions("alice"), Require100rel);
        Task<SipInviteOutcome> outcome = uac.InviteAsync().AsTask();
        SipIncomingInvite invite = await h.Bob.NextInviteAsync(h);
        SipInviteSession uas = invite.Accept(new RecordingDescriptions("bob"));
        await h.WaitAsync(uas.SendProvisionalAsync(183, includeBody: true).AsTask());
        Task accepting = uas.AcceptAsync().AsTask();
        await h.AdvanceAsync(TimeSpan.FromSeconds(3));
        Assert.False(accepting.IsCompleted);
        Assert.DoesNotContain(h.Sent(h.Bob, "SIP/2.0 200"), p => CSeqMethod(p) == SipMethod.Invite);

        // The UAS retransmits the 183; when PRACK gets through (on the PRACK's own retransmission), the 2xx follows.
        dropPrack = false;
        Assert.True(await h.AdvanceUntilAsync(() => accepting.IsCompleted && outcome.IsCompleted, TimeSpan.FromSeconds(10)));
        Assert.Equal(SipInviteOutcomeKind.Connected, (await outcome).Kind);
        await accepting;
    }

    [Fact]
    public async Task NoPrack_RetransmitsAtT1Doubling_ThenRejects504At64T1()
    {
        // RFC 3262 section 3; re/sipsess/reply.c:49-92; design section 8.8.
        await using var h = new SessionExtensionHarness([Factory()], [Factory()]);
        h.Network.DropRule = packet => packet.Text.StartsWith("PRACK ", StringComparison.Ordinal);
        SipInviteSession uac = h.Alice.Call(h.Bob, new RecordingDescriptions("alice"), Require100rel);
        Task<SipInviteOutcome> outcome = uac.InviteAsync().AsTask();
        SipIncomingInvite invite = await h.Bob.NextInviteAsync(h);
        SipInviteSession uas = invite.Accept(new RecordingDescriptions("bob"));
        TimeSpan start = h.Clock.Elapsed;
        await h.WaitAsync(uas.SendProvisionalAsync(180).AsTask());

        Assert.True(await h.AdvanceUntilAsync(() => uas.State == SipInviteSessionState.Terminated, TimeSpan.FromSeconds(40), TimeSpan.FromMilliseconds(50)));
        Assert.Equal(SipSessionEndCause.PrackTimeout, uas.Termination?.Cause);

        double[] instants = h.Sent(h.Bob, "SIP/2.0 180").Select(p => Math.Round((p.SentAt - start).TotalSeconds, 1)).ToArray();
        Assert.Equal([0, 0.5, 1.5, 3.5, 7.5, 15.5, 31.5], instants.Take(7));
        Assert.Single(h.Sent(h.Bob, "SIP/2.0 504"));
        SipInviteOutcome result = await h.WaitAsync(outcome);
        Assert.Equal(504, result.Response?.StatusCode);
    }

    [Fact]
    public async Task DuplicatedReliableProvisional_GetsOnePrack()
    {
        // RFC 3262 section 4: retransmissions of a reliable provisional are discarded, not re-PRACKed.
        await using var h = new SessionExtensionHarness([Factory()], [Factory()]);
        h.Network.Impairment = new SipLoopImpairment(DuplicateRate: 1);
        await h.ConnectAsync(new RecordingDescriptions("alice"), new RecordingDescriptions("bob"), Require100rel, async uas =>
        {
            await uas.SendProvisionalAsync(180);
            await h.AdvanceAsync(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(10));
            await uas.AcceptAsync();
        });

        Assert.Single(h.Sent(h.Alice, "PRACK "));
    }

    [Fact]
    public async Task RequireWithNeverPolicy_Is420()
    {
        await using var h = new SessionExtensionHarness([Factory()], [Factory(SipReliableProvisionals.Never)]);
        SipInviteSession uac = h.Alice.Call(h.Bob, new RecordingDescriptions("alice"), Require100rel);
        SipInviteOutcome outcome = await h.WaitAsync(uac.InviteAsync().AsTask());
        Assert.Equal(420, outcome.Response?.StatusCode);
        Assert.Contains("100rel", outcome.Response!.Headers.GetAll(SipHeaderNames.Unsupported));
    }

    private static SipMethod CSeqMethod(SipLoopPacket packet) =>
        SipMessageParser.Parse(packet.Bytes, SipParseMode.Datagram).Message!.CSeq.Method;
}
