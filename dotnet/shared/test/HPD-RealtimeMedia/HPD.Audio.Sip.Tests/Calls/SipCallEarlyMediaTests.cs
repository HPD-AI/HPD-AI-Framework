#nullable enable

using System.Net;
using HPD.Audio.Calls;
using HPD.Audio.Sip.Tests.Interop;
using HPD.Media.Sip;

namespace HPD.Audio.Sip.Tests.Calls;

/// <summary>
/// Design 5.4 and 12.2: early media both ways. An incoming call that starts early media is heard before the answer while the
/// caller's audio stays gated; an outbound call hears the early media of the first fork that sent SDP while another fork
/// rings, and the answering fork wins.
/// </summary>
public sealed class SipCallEarlyMediaTests
{
    [Fact]
    public async Task IncomingEarlyMedia_CalleeHeardBeforeAnswer_CallerGatedUntilConnected()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCall outgoing = CallKit.Dial(a, b.Uri("callee"));
        _ = outgoing.StartOutboundAsync(CallKit.Timeout);
        SipAudioCall incoming = CallKit.Incoming(await b.NextInviteAsync());
        await using AudioTap atA = AudioTap.Of(outgoing);
        await using AudioTap atB = AudioTap.Of(incoming);

        await incoming.StartEarlyMediaAsync();
        Assert.Equal(SipCallProgress.EarlyMedia, incoming.Progress);
        Assert.Equal(AudioCallState.Connecting, incoming.State);
        await CallKit.EventuallyAsync(() => outgoing.Progress == SipCallProgress.EarlyMedia, "the caller sees early media");
        Assert.Equal(AudioCallState.Connecting, outgoing.State);

        // The announcement before the answer reaches the caller; the caller's own audio does not go out before the 200.
        Assert.True(await CallKit.CarriesToneAsync(incoming, atA, 600), "The caller should hear the callee's early media.");
        Assert.False(await CallKit.HearsAnyToneAsync(outgoing, atB, 1000, TimeSpan.FromSeconds(1.5)), "The caller's audio must stay gated before the answer.");

        await incoming.AnswerAsync();
        await outgoing.WaitForConnectedAsync().WithTimeout();
        Assert.True(await CallKit.CarriesToneAsync(outgoing, atB, 1000), "After the answer the callee hears the caller.");
        Assert.True(await CallKit.CarriesToneAsync(incoming, atA, 600));
        Assert.Contains(b.Sent(m => CallKit.IsResponse(m, 183, "INVITE")), response => CallKit.Body(response).Contains("m=audio", StringComparison.Ordinal));
        await outgoing.HangUpAsync();
        await incoming.WaitForEndAsync().WithTimeout();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OutboundForks_EarlyMediaFromFirstForkWithSdp_AnsweringForkWins(bool otherForkAnswers)
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { Manual = true, BindAddress = IPAddress.Loopback });
        await using var responder = new ScriptedResponder(peer);
        SipAudioCall outgoing = CallKit.Dial(a, SipUri.Parse($"sip:forked@127.0.0.1:{peer.LocalEndPoint.Port}"));
        await using AudioTap atA = AudioTap.Of(outgoing);
        _ = outgoing.StartOutboundAsync(CallKit.Timeout);

        ScriptedSipDatagram invite = await peer.TakeAsync(m => m.IsRequest && m.Method == "INVITE");
        string offer = invite.Wire.Body;
        await using var forkA = new ScriptedFork(offer);
        await using var forkB = new ScriptedFork(offer);

        // Fork A sends early media (183 with SDP) and plays 440 Hz; fork B only rings.
        await peer.SendRawAsync(peer.CreateResponse(invite.Wire, invite.Source, 183, "Session Progress", "fork-a", await forkA.AnswerAsync()).ToBytes(), invite.Source);
        await peer.SendRawAsync(peer.CreateResponse(invite.Wire, invite.Source, 180, "Ringing", "fork-b").ToBytes(), invite.Source);
        using var stop = new CancellationTokenSource();
        Task toneA = forkA.SendToneAsync(440, stop.Token);
        await CallKit.EventuallyAsync(() => outgoing.Progress == SipCallProgress.EarlyMedia, "early media");
        Assert.True(await atA.WaitForToneAsync(440, TimeSpan.FromSeconds(5)), "Early media of fork A should arrive.");
        Assert.Equal(AudioCallState.Connecting, outgoing.State);

        // Our audio stays gated during early media.
        using var ours = new CancellationTokenSource();
        Task tone = CallKit.SendToneAsync(outgoing, 1200, TimeSpan.FromSeconds(30), ours.Token);
        Assert.False(await forkA.Inbound.WaitForToneAsync(1200, TimeSpan.FromSeconds(1.5)), "Fork A must not hear us before the 200.");

        ScriptedFork winner = otherForkAnswers ? forkB : forkA;
        string winnerTag = otherForkAnswers ? "fork-b" : "fork-a";
        Task toneB = Task.CompletedTask;
        string answer = otherForkAnswers ? await forkB.AnswerAsync() : forkA.Answer!;
        await peer.SendRawAsync(peer.CreateResponse(invite.Wire, invite.Source, 200, "OK", winnerTag, answer).ToBytes(), invite.Source);
        await peer.TakeAsync(m => m.IsRequest && m.Method == "ACK" && m.ToTag == winnerTag);
        await outgoing.WaitForConnectedAsync().WithTimeout();
        if (otherForkAnswers)
        {
            await stop.CancelAsync();
            toneB = forkB.SendToneAsync(880, ours.Token);
            Assert.True(await atA.WaitForToneAsync(880, TimeSpan.FromSeconds(5)), "The answering fork's audio should arrive after the switch.");
        }
        else
        {
            Assert.True(await atA.WaitForToneAsync(440, TimeSpan.FromSeconds(5)), "Fork A's audio continues after its 200.");
        }

        Assert.True(await winner.Inbound.WaitForToneAsync(1200, TimeSpan.FromSeconds(5)), "The answering fork hears us once connected.");
        await stop.CancelAsync();
        await ours.CancelAsync();
        await Task.WhenAll(toneA, toneB, tone);
        await outgoing.HangUpAsync();
        Assert.Equal(AudioCallEnd.HungUp, outgoing.End);
    }

    [Fact]
    public async Task OutboundEarlyMedia_FinalWithoutSdp_KeepsEarlyMediaAndCompletesTheOffer()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { Manual = true, BindAddress = IPAddress.Loopback });
        await using var responder = new ScriptedResponder(peer);
        SipAudioCall outgoing = CallKit.Dial(a, SipUri.Parse($"sip:ivr@127.0.0.1:{peer.LocalEndPoint.Port}"));
        await using AudioTap atA = AudioTap.Of(outgoing);
        _ = outgoing.StartOutboundAsync(CallKit.Timeout);
        ScriptedSipDatagram invite = await peer.TakeAsync(m => m.IsRequest && m.Method == "INVITE");
        await using var fork = new ScriptedFork(invite.Wire.Body);
        await peer.SendRawAsync(peer.CreateResponse(invite.Wire, invite.Source, 183, "Session Progress", "ivr", await fork.AnswerAsync()).ToBytes(), invite.Source);
        using var stop = new CancellationTokenSource();
        Task tone = fork.SendToneAsync(500, stop.Token);
        Assert.True(await atA.WaitForToneAsync(500, TimeSpan.FromSeconds(5)));

        // SIPSorcery issue 414: the 200 without SDP keeps the early answer.
        await peer.SendRawAsync(peer.CreateResponse(invite.Wire, invite.Source, 200, "OK", "ivr").ToBytes(), invite.Source);
        await outgoing.WaitForConnectedAsync().WithTimeout();
        Assert.True(await atA.WaitForToneAsync(500, TimeSpan.FromSeconds(5)));
        Assert.True(await CallKit.CarriesToneAsync(outgoing, new AudioTapOf(fork.Inbound), 1300), "The fork hears us after the 200.");
        await stop.CancelAsync();
        await tone;
        await outgoing.HangUpAsync();
    }
}

/// <summary>One fork of a forked INVITE answered by a scripted peer: its own negotiator and media.</summary>
internal sealed class ScriptedFork : IAsyncDisposable
{
    private readonly string offer;
    private readonly PeerHandler handler = new();

    public ScriptedFork(string offer)
    {
        this.offer = offer;
    }

    public string? Answer { get; private set; }

    public PcmRecorder Inbound => handler.Inbound;

    public async Task<string> AnswerAsync()
    {
        Answer = (await handler.AnswerAsync(SipBody.Sdp(offer), new SipOfferContext(SipOfferKind.InitialInvite, null, null), CancellationToken.None)).Answer!.GetText();
        return Answer;
    }

    public Task SendToneAsync(double frequency, CancellationToken cancellationToken) => handler.SendToneAsync(frequency, TimeSpan.FromSeconds(30), cancellationToken);

    public ValueTask DisposeAsync() => handler.DisposeAsync();
}

/// <summary>Answers the in-dialog requests a manual scripted peer receives (BYE, CANCEL, INFO, OPTIONS) with 200 in the background.</summary>
internal sealed class ScriptedResponder : IAsyncDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly Task loop;

    public ScriptedResponder(ScriptedSipPeer peer, Func<SipWireMessage, bool>? match = null)
    {
        match ??= m => m.IsRequest && m.Method is "BYE" or "CANCEL" or "INFO" or "OPTIONS" or "NOTIFY";
        loop = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                ScriptedSipDatagram request;
                try
                {
                    request = await peer.TakeAsync(match, TimeSpan.FromSeconds(1));
                }
                catch (TimeoutException)
                {
                    continue;
                }

                await peer.SendRawAsync(peer.CreateResponse(request.Wire, request.Source, 200, "OK", request.Wire.ToTag ?? "x").ToBytes(), request.Source);
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        await loop;
    }
}

/// <summary>An <see cref="AudioTap"/>-like view of a <see cref="PcmRecorder"/>, for <see cref="CallKit.CarriesToneAsync"/>.</summary>
internal sealed class AudioTapOf(PcmRecorder recorder) : AudioTapView
{
    public override Task<bool> WaitForToneAsync(double frequency, TimeSpan timeout) => recorder.WaitForToneAsync(frequency, timeout);

    public override void Clear() => recorder.Clear();
}
