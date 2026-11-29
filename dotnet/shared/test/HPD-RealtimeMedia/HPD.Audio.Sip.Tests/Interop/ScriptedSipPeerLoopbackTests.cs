#nullable enable

using System.Net;
using HPD.Audio.Calls;
using HPD.Audio.Rtp;
using HPD.Media.Sdes;
using HPD.Media.Sdp;

namespace HPD.Audio.Sip.Tests.Interop;

/// <summary>
/// Two <see cref="ScriptedSipPeer"/>s over loopback, one as UAC and one as UAS, with real <see cref="SipRtpMedia"/>
/// audio and RFC 4733 digits: the transaction behavior the PBX tests rely on, verified without a PBX.
/// </summary>
public sealed class ScriptedSipPeerLoopbackTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static readonly SipMediaOptions Media = new() { Inactivity = null, RtcpInterval = TimeSpan.FromMilliseconds(250) };

    [Fact]
    public async Task Invite_100_180_200_Ack_AudioBothWays_Bye()
    {
        var calleeLog = new List<string>();
        await using ScriptedSipPeer caller = StartPeer();
        await using ScriptedSipPeer callee = StartPeer(calleeLog);
        var callerAudio = new PcmRecorder();
        var calleeAudio = new PcmRecorder();
        using var cancel = new CancellationTokenSource(Timeout);

        Task<ScriptedSipCall> answering = callee.AcceptNextCallAsync(Answer(calleeAudio), cancel.Token);
        await using ScriptedSipCall outgoing = await caller.InviteAsync(Invite(callee, callerAudio), cancel.Token);
        await using ScriptedSipCall incoming = await answering;

        Assert.Equal([100, 180], outgoing.ProvisionalResponses.Select(r => r.StatusCode));
        Assert.Equal(outgoing.CallId, incoming.CallId);
        Assert.Equal(outgoing.LocalTag, incoming.RemoteTag);
        Assert.Equal(incoming.LocalTag, outgoing.RemoteTag);
        Assert.Contains(calleeLog, line => line.StartsWith("recv ACK", StringComparison.Ordinal));
        Assert.Equal(1, caller.InviteTransmissions);
        await AssertAudioBothWaysAsync(outgoing, callerAudio, incoming, calleeAudio, cancel.Token);

        Assert.Equal(200, await outgoing.ByeAsync(cancel.Token));
        await incoming.RemoteBye.WaitAsync(cancel.Token);
        Assert.True(incoming.Terminated);
    }

    [Fact]
    public async Task FirstInviteDropped_TimerARetransmits()
    {
        await using ScriptedSipPeer callee = StartPeer();
        int invites = 0;
        await using var relay = new LossyUdpRelay(callee.LocalEndPoint, (message, toServer) =>
            toServer && message.Method == "INVITE" && Interlocked.Increment(ref invites) == 1);
        await using ScriptedSipPeer caller = StartPeer();
        using var cancel = new CancellationTokenSource(Timeout);

        Task<ScriptedSipCall> answering = callee.AcceptNextCallAsync(Answer(new PcmRecorder()), cancel.Token);
        await using ScriptedSipCall outgoing = await caller.InviteAsync(Invite(callee, new PcmRecorder()) with { Proxy = relay.EndPoint }, cancel.Token);
        await using ScriptedSipCall incoming = await answering;

        Assert.Equal(1, relay.Dropped);
        Assert.True(caller.InviteRetransmissions >= 1, "Timer A should retransmit the dropped INVITE.");
        Assert.Equal(caller.InviteTransmissions, caller.InviteRetransmissions + 1);
        Assert.Equal(outgoing.CallId, incoming.CallId);
        Assert.Equal(200, await outgoing.ByeAsync(cancel.Token));
    }

    [Fact]
    public async Task First200AndAckDropped_UasRetransmitsAndUacAcksEachCopy()
    {
        await using ScriptedSipPeer callee = StartPeer();
        int oks = 0;
        int acks = 0;
        await using var relay = new LossyUdpRelay(callee.LocalEndPoint, (message, toServer) =>
            (!toServer && message.StatusCode == 200 && message.CSeqMethod == "INVITE" && Interlocked.Increment(ref oks) == 1) ||
            (toServer && message.Method == "ACK" && Interlocked.Increment(ref acks) == 1));
        await using ScriptedSipPeer caller = StartPeer();
        using var cancel = new CancellationTokenSource(Timeout);

        Task<ScriptedSipCall> answering = callee.AcceptNextCallAsync(Answer(new PcmRecorder()), cancel.Token);
        await using ScriptedSipCall outgoing = await caller.InviteAsync(Invite(callee, new PcmRecorder()) with { Proxy = relay.EndPoint }, cancel.Token);
        await using ScriptedSipCall incoming = await answering;

        Assert.Equal(2, relay.Dropped);
        Assert.True(callee.FinalResponseRetransmissions >= 2, $"The 200 should be retransmitted until the ACK; got {callee.FinalResponseRetransmissions}.");
        Assert.True(caller.AcksSent >= 2, "The UAC should ACK the retransmitted 200 again.");
        Assert.Equal(200, await outgoing.ByeAsync(cancel.Token));
    }

    [Fact]
    public async Task ResponsesFollowRport_ToTheRelaySource()
    {
        // The callee only sees the relay; responses and its BYE must go there (RFC 3581), not to the Via sent-by.
        await using ScriptedSipPeer callee = StartPeer();
        await using var relay = new LossyUdpRelay(callee.LocalEndPoint, (_, _) => false);
        await using ScriptedSipPeer caller = StartPeer(advertised: IPAddress.Parse("192.0.2.77"));
        using var cancel = new CancellationTokenSource(Timeout);

        Task<ScriptedSipCall> answering = callee.AcceptNextCallAsync(Answer(new PcmRecorder()), cancel.Token);
        await using ScriptedSipCall outgoing = await caller.InviteAsync(Invite(callee, new PcmRecorder()) with { Proxy = relay.EndPoint }, cancel.Token);
        await using ScriptedSipCall incoming = await answering;

        Assert.Equal(200, await incoming.ByeAsync(cancel.Token));
        await outgoing.RemoteBye.WaitAsync(cancel.Token);
    }

    [Fact]
    public async Task ReInvite_HoldAndResume()
    {
        await using ScriptedSipPeer caller = StartPeer();
        await using ScriptedSipPeer callee = StartPeer();
        var callerAudio = new PcmRecorder();
        var calleeAudio = new PcmRecorder();
        using var cancel = new CancellationTokenSource(Timeout * 2);

        Task<ScriptedSipCall> answering = callee.AcceptNextCallAsync(Answer(calleeAudio), cancel.Token);
        await using ScriptedSipCall outgoing = await caller.InviteAsync(Invite(callee, callerAudio), cancel.Token);
        await using ScriptedSipCall incoming = await answering;
        await AssertAudioBothWaysAsync(outgoing, callerAudio, incoming, calleeAudio, cancel.Token);

        SipNegotiatedMedia held = await outgoing.ReInviteAsync(SdpMediaDirection.SendOnly, cancel.Token);
        Assert.True(held.MediaMap.CanSend);
        Assert.False(held.MediaMap.CanReceive);
        Assert.Contains("a=recvonly", outgoing.RemoteAnswer!, StringComparison.Ordinal);
        await WaitUntilAsync(() => incoming.NegotiatedMedia.MediaMap.CanSend == false, cancel.Token);
        Assert.True(incoming.NegotiatedMedia.MediaMap.CanReceive);

        SipNegotiatedMedia resumed = await outgoing.ReInviteAsync(SdpMediaDirection.SendRecv, cancel.Token);
        Assert.True(resumed.MediaMap.CanReceive);
        await WaitUntilAsync(() => incoming.NegotiatedMedia.MediaMap.CanSend, cancel.Token);
        await AssertAudioBothWaysAsync(outgoing, callerAudio, incoming, calleeAudio, cancel.Token);
    }

    [Fact]
    public async Task OfferlessInvite_OfferIn200_AnswerInAck()
    {
        await using ScriptedSipPeer caller = StartPeer();
        await using ScriptedSipPeer callee = StartPeer();
        var callerAudio = new PcmRecorder();
        var calleeAudio = new PcmRecorder();
        using var cancel = new CancellationTokenSource(Timeout);

        Task<ScriptedSipCall> answering = callee.AcceptNextCallAsync(Answer(calleeAudio), cancel.Token);
        await using ScriptedSipCall outgoing = await caller.InviteAsync(Invite(callee, callerAudio) with { OfferLess = true }, cancel.Token);
        await using ScriptedSipCall incoming = await answering;

        Assert.NotNull(outgoing.RemoteOffer);
        Assert.Null(incoming.RemoteOffer);
        Assert.NotNull(incoming.RemoteAnswer);
        await AssertAudioBothWaysAsync(outgoing, callerAudio, incoming, calleeAudio, cancel.Token);
    }

    [Fact]
    public async Task Rfc4733Digits_BothWays()
    {
        await using ScriptedSipPeer caller = StartPeer();
        await using ScriptedSipPeer callee = StartPeer();
        using var cancel = new CancellationTokenSource(Timeout);

        Task<ScriptedSipCall> answering = callee.AcceptNextCallAsync(Answer(new PcmRecorder()), cancel.Token);
        await using ScriptedSipCall outgoing = await caller.InviteAsync(Invite(callee, new PcmRecorder()), cancel.Token);
        await using ScriptedSipCall incoming = await answering;

        Assert.True(outgoing.Session.CanSendDtmf);
        await outgoing.Session.SendDtmfAsync(Digits("1234#"), TimeSpan.FromMilliseconds(100), cancel.Token);
        Assert.Equal("1234#", await incoming.ReadDigitsAsync(5, TimeSpan.FromSeconds(10)));

        await incoming.Session.SendDtmfAsync(Digits("*09D"), TimeSpan.FromMilliseconds(80), cancel.Token);
        Assert.Equal("*09D", await outgoing.ReadDigitsAsync(4, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task EarlyMedia183_Then200WithoutSdpKeepsIt()
    {
        await using ScriptedSipPeer caller = StartPeer();
        await using ScriptedSipPeer callee = StartPeer();
        var callerAudio = new PcmRecorder();
        var calleeAudio = new PcmRecorder();
        using var cancel = new CancellationTokenSource(Timeout);

        Task<ScriptedSipCall> answering = callee.AcceptNextCallAsync(
            Answer(calleeAudio) with { EarlyMedia = true, RepeatSdpInFinal = false, RingTime = TimeSpan.FromMilliseconds(300) },
            cancel.Token);
        await using ScriptedSipCall outgoing = await caller.InviteAsync(Invite(callee, callerAudio), cancel.Token);
        await using ScriptedSipCall incoming = await answering;

        Assert.Contains(outgoing.ProvisionalResponses, r => r.StatusCode == 183 && r.HasSdp);
        Assert.NotNull(outgoing.EarlyMedia);
        Assert.Same(outgoing.EarlyMedia, outgoing.NegotiatedMedia);
        await AssertAudioBothWaysAsync(outgoing, callerAudio, incoming, calleeAudio, cancel.Token);
    }

    [Fact]
    public async Task Sdes_RequiredCallCarriesSrtp()
    {
        await using ScriptedSipPeer caller = StartPeer();
        await using ScriptedSipPeer callee = StartPeer();
        var callerAudio = new PcmRecorder();
        var calleeAudio = new PcmRecorder();
        using var cancel = new CancellationTokenSource(Timeout);
        SipMediaOptions srtp = Media with { Sdes = SdesMode.Required, CryptoSuites = [SdesCryptoSuite.AesCm128HmacSha1_32] };

        Task<ScriptedSipCall> answering = callee.AcceptNextCallAsync(
            new ScriptedAnswer { Media = new ScriptedMediaOptions { Media = Media with { Sdes = SdesMode.BestEffort }, Bind = IPAddress.Loopback, Inbound = calleeAudio } },
            cancel.Token);
        await using ScriptedSipCall outgoing = await caller.InviteAsync(
            Invite(callee, callerAudio) with { Media = new ScriptedMediaOptions { Media = srtp, Bind = IPAddress.Loopback, Inbound = callerAudio } },
            cancel.Token);
        await using ScriptedSipCall incoming = await answering;

        Assert.Equal(SdesCryptoSuite.AesCm128HmacSha1_32, outgoing.NegotiatedMedia.Suite);
        Assert.Contains("RTP/SAVP", incoming.RemoteOffer!, StringComparison.Ordinal);
        await AssertAudioBothWaysAsync(outgoing, callerAudio, incoming, calleeAudio, cancel.Token);
    }

    [Fact]
    public async Task UnansweredInvite_TimerBFires()
    {
        // A port that swallows datagrams: nothing ever answers.
        using var sink = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
        sink.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        await using ScriptedSipPeer caller = ScriptedSipPeer.Start(new ScriptedSipPeerOptions
        {
            BindAddress = IPAddress.Loopback,
            T1 = TimeSpan.FromMilliseconds(50)
        });

        var target = (IPEndPoint)sink.LocalEndPoint!;
        await Assert.ThrowsAsync<TimeoutException>(() => caller.InviteAsync(new ScriptedInvite
        {
            Proxy = target,
            RequestUri = $"sip:echo@127.0.0.1:{target.Port}",
            Media = new ScriptedMediaOptions { Media = Media, Bind = IPAddress.Loopback }
        }));

        // RFC 3261 section 17.1.1.2: Timer A doubles from T1, so transmissions go out at 0, 1, 3, 7, 15, 31, and 63 T1,
        // all before Timer B at 64 T1: 7 sends.
        Assert.Equal(7, caller.InviteTransmissions);
    }

    [Fact]
    public async Task ErrorFinalResponse_IsAckedAndThrown()
    {
        await using ScriptedSipPeer callee = StartPeer();
        await using ScriptedSipPeer caller = StartPeer();
        using var cancel = new CancellationTokenSource(Timeout);

        // The callee requires SRTP; the caller offers plain RTP: the UAS answers 488 and the UAC ACKs it.
        Task<ScriptedSipCall> answering = callee.AcceptNextCallAsync(
            new ScriptedAnswer { Media = new ScriptedMediaOptions { Media = Media with { Sdes = SdesMode.Required }, Bind = IPAddress.Loopback } },
            cancel.Token);
        Task<ScriptedSipCall> inviting = caller.InviteAsync(
            Invite(callee, new PcmRecorder()) with { Media = new ScriptedMediaOptions { Media = Media with { Sdes = SdesMode.Off }, Bind = IPAddress.Loopback }, AnswerTimeout = TimeSpan.FromSeconds(10) },
            cancel.Token);

        SipSdpException failure = await Assert.ThrowsAsync<SipSdpException>(() => answering);
        Assert.Equal(SipSdpFailure.CryptoRequired, failure.Failure);
        ScriptedSipException rejected = await Assert.ThrowsAsync<ScriptedSipException>(() => inviting);
        Assert.Equal(488, rejected.StatusCode);
        Assert.True(caller.AcksSent >= 1, "The 488 must be ACKed inside the INVITE transaction.");
    }

    internal static DtmfDigit[] Digits(string text) => text.Select(c => c switch
    {
        >= '0' and <= '9' => (DtmfDigit)(c - '0'),
        '*' => DtmfDigit.Star,
        '#' => DtmfDigit.Pound,
        >= 'A' and <= 'D' => (DtmfDigit)(12 + (c - 'A')),
        _ => throw new ArgumentOutOfRangeException(nameof(text))
    }).ToArray();

    private static ScriptedSipPeer StartPeer(List<string>? log = null, IPAddress? advertised = null) => ScriptedSipPeer.Start(new ScriptedSipPeerOptions
    {
        BindAddress = IPAddress.Loopback,
        AdvertisedAddress = advertised,
        T1 = TimeSpan.FromMilliseconds(100),
        T2 = TimeSpan.FromMilliseconds(800),
        Trace = log is null ? null : (sent, message, _) =>
        {
            lock (log)
            {
                log.Add((sent ? "sent " : "recv ") + message.Describe());
            }
        }
    });

    private static ScriptedInvite Invite(ScriptedSipPeer callee, PcmRecorder inbound) => new()
    {
        Proxy = callee.LocalEndPoint,
        RequestUri = $"sip:callee@127.0.0.1:{callee.LocalEndPoint.Port}",
        Media = new ScriptedMediaOptions { Media = Media, Bind = IPAddress.Loopback, Inbound = inbound }
    };

    private static ScriptedAnswer Answer(PcmRecorder inbound) => new()
    {
        Media = new ScriptedMediaOptions { Media = Media, Bind = IPAddress.Loopback, Inbound = inbound }
    };

    private static async Task AssertAudioBothWaysAsync(
        ScriptedSipCall a,
        PcmRecorder aAudio,
        ScriptedSipCall b,
        PcmRecorder bAudio,
        CancellationToken cancellationToken)
    {
        using var sending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task aSends = ToneAnalysis.SendToneAsync(a.Session.OutboundAudio!, 440, sending.Token);
        Task bSends = ToneAnalysis.SendToneAsync(b.Session.OutboundAudio!, 1000, sending.Token);
        bool bHears = await bAudio.WaitForToneAsync(440, TimeSpan.FromSeconds(10), cancellationToken);
        bool aHears = await aAudio.WaitForToneAsync(1000, TimeSpan.FromSeconds(10), cancellationToken);
        await sending.CancelAsync();
        await Task.WhenAll(aSends, bSends);
        Assert.True(bHears, "The callee did not hear the caller's 440 Hz tone.");
        Assert.True(aHears, "The caller did not hear the callee's 1000 Hz tone.");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            await Task.Delay(10, cancellationToken);
        }
    }
}
