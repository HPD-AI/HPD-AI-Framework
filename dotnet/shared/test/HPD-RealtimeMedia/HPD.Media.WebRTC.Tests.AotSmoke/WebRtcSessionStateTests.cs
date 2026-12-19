#nullable enable

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.Transport;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

public sealed class WebRtcSessionStateTests
{
    private static readonly LocalCertificate Certificate = CreateCertificate();

    [Fact]
    public void AnswererFlow_CompletesGenerationWithRemoteNegotiationId()
    {
        var state = CreateState();

        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyRemoteOffer(RemoteOffer(), "browser-7", out WebRtcParsedSessionDescription offer));
        Assert.Equal(WebRtcNegotiationState.HaveRemoteOffer, state.NegotiationState);

        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyLocalAnswer(LocalAnswer(offer), out WebRtcMediaGeneration? generation));

        Assert.Equal(WebRtcNegotiationState.Stable, state.NegotiationState);
        Assert.NotNull(generation);
        Assert.Same(generation, state.CurrentGeneration);
        Assert.Equal(1UL, generation.Generation);
        Assert.Equal("browser-7", generation.NegotiationId);
        Assert.Equal(WebRtcNegotiationRole.Answerer, generation.LocalRole);
        Assert.Equal("remoteUfrag1", generation.RemoteIceCredentials.UsernameFragment);
        Assert.Equal(1UL, generation.IceGeneration);
        Assert.False(generation.IceRestart);
    }

    [Fact]
    public void AnswererFlow_AssignsNegotiationIdWhenRemoteOmitsOne()
    {
        var state = CreateState();
        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyRemoteOffer(RemoteOffer(), null, out WebRtcParsedSessionDescription offer));
        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyLocalAnswer(LocalAnswer(offer), out WebRtcMediaGeneration? generation));

        Assert.Equal("remote-1", generation!.NegotiationId);
    }

    [Fact]
    public void OffererFlow_IgnoresDuplicateAnswer()
    {
        var state = CreateState();
        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyLocalOffer(LocalOffer(), out string negotiationId));
        Assert.Equal("1", negotiationId);
        Assert.Equal("1", state.PendingLocalOfferId);

        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyRemoteAnswer(RemoteAnswer(), negotiationId, out WebRtcMediaGeneration? generation));
        Assert.Equal(WebRtcNegotiationRole.Offerer, generation!.LocalRole);
        Assert.Null(state.PendingLocalOfferId);

        Assert.Equal(WebRtcSessionStatus.DuplicateAnswer, state.ApplyRemoteAnswer(RemoteAnswer(), negotiationId, out _));
        Assert.Same(generation, state.CurrentGeneration);
    }

    [Fact]
    public void OffererFlow_IgnoresAnswerForOlderOffer()
    {
        var state = CreateState();
        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyLocalOffer(LocalOffer(), out string first));
        Assert.Equal(WebRtcSessionStatus.Success, state.RollBackLocalOffer());
        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyLocalOffer(LocalOffer(), out string second));
        Assert.Equal("2", second);

        Assert.Equal(WebRtcSessionStatus.StaleAnswer, state.ApplyRemoteAnswer(RemoteAnswer(), first, out _));
        Assert.Equal(WebRtcNegotiationState.HaveLocalOffer, state.NegotiationState);
        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyRemoteAnswer(RemoteAnswer(), second, out _));
    }

    [Fact]
    public void AnswerWithoutNegotiationId_IsNotCheckedForStaleness()
    {
        var state = CreateState();
        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyLocalOffer(LocalOffer(), out _));

        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyRemoteAnswer(RemoteAnswer(), null, out _));
    }

    [Fact]
    public void Transitions_RejectWrongStateAndWrongDescriptionType()
    {
        var state = CreateState();

        Assert.Equal(WebRtcSessionStatus.InvalidState, state.ApplyRemoteAnswer(RemoteAnswer(), null, out _));
        Assert.Equal(WebRtcSessionStatus.InvalidState, state.ApplyLocalAnswer(RemoteAnswer(), out _));
        Assert.Equal(WebRtcSessionStatus.InvalidState, state.ApplyRemoteRollback());
        Assert.Equal(WebRtcSessionStatus.InvalidDescription, state.ApplyRemoteOffer(RemoteAnswer(), null, out _));
        Assert.Equal(WebRtcSessionStatus.InvalidDescription, state.ApplyLocalOffer(RemoteAnswer(), out _));

        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyRemoteOffer(RemoteOffer(), null, out _));
        Assert.Equal(WebRtcSessionStatus.InvalidState, state.ApplyRemoteOffer(RemoteOffer(), null, out _));
        Assert.Equal(WebRtcSessionStatus.InvalidState, state.ApplyLocalOffer(LocalOffer(), out _));
    }

    [Fact]
    public void Glare_PolitePeerRollsBackItsOfferAndRenegotiatesAfterwards()
    {
        var state = CreateState(polite: true);
        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyLocalOffer(LocalOffer(), out string localOfferId));

        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyRemoteOffer(RemoteOffer(), null, out WebRtcParsedSessionDescription offer));
        Assert.Equal(WebRtcNegotiationState.HaveRemoteOffer, state.NegotiationState);
        Assert.False(state.NegotiationNeeded);

        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyLocalAnswer(LocalAnswer(offer), out _));
        Assert.True(state.NegotiationNeeded);

        // The answer to the rolled-back offer arrives late.
        Assert.Equal(WebRtcSessionStatus.StaleAnswer, state.ApplyRemoteAnswer(RemoteAnswer(), localOfferId, out _));
    }

    [Fact]
    public void Glare_ImpolitePeerKeepsItsOffer()
    {
        var state = CreateState(polite: false);
        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyLocalOffer(LocalOffer(), out _));

        Assert.Equal(WebRtcSessionStatus.Glare, state.ApplyRemoteOffer(RemoteOffer(), null, out _));
        Assert.Equal(WebRtcNegotiationState.HaveLocalOffer, state.NegotiationState);
    }

    [Fact]
    public void RemoteCandidates_AreQueuedUntilRemoteDescriptionThenDrainedInOrder()
    {
        var state = CreateState();

        AssertCandidate(state, Candidate("192.0.2.1", "remoteUfrag1"), WebRtcRemoteCandidateDisposition.Queued);
        AssertCandidate(state, Candidate("192.0.2.2", null), WebRtcRemoteCandidateDisposition.Queued);
        Assert.Equal(WebRtcSessionStatus.Success, state.AddRemoteEndOfCandidates(out WebRtcRemoteCandidateDisposition endDisposition));
        Assert.Equal(WebRtcRemoteCandidateDisposition.Queued, endDisposition);
        Assert.False(state.TryTakePendingRemoteCandidate(out _));

        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyRemoteOffer(RemoteOffer(), null, out _));

        Assert.False(state.TryTakePendingEndOfCandidates());
        Assert.True(state.TryTakePendingRemoteCandidate(out IceCandidate first));
        Assert.Equal("192.0.2.1", first.EndPoint!.Address.ToString());
        Assert.True(state.TryTakePendingRemoteCandidate(out IceCandidate second));
        Assert.Equal("192.0.2.2", second.EndPoint!.Address.ToString());
        Assert.False(state.TryTakePendingRemoteCandidate(out _));
        Assert.True(state.TryTakePendingEndOfCandidates());
        Assert.False(state.TryTakePendingEndOfCandidates());

        AssertCandidate(state, Candidate("192.0.2.3", "remoteUfrag1"), WebRtcRemoteCandidateDisposition.Accepted);
    }

    [Fact]
    public void RemoteCandidates_QueueIsBoundedAndDropsOldestFirst()
    {
        var state = new WebRtcSessionState(new WebRtcSessionStateOptions
        {
            SdpParser = new SdpParser(),
            MaxPendingRemoteCandidates = 2
        });
        AssertCandidate(state, Candidate("192.0.2.1", null), WebRtcRemoteCandidateDisposition.Queued);
        AssertCandidate(state, Candidate("192.0.2.2", null), WebRtcRemoteCandidateDisposition.Queued);
        AssertCandidate(state, Candidate("192.0.2.3", null), WebRtcRemoteCandidateDisposition.Queued);
        Assert.Equal(2, state.PendingRemoteCandidateCount);

        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyRemoteOffer(RemoteOffer(), null, out _));
        Assert.True(state.TryTakePendingRemoteCandidate(out IceCandidate first));
        Assert.Equal("192.0.2.2", first.EndPoint!.Address.ToString());
    }

    [Fact]
    public void RemoteIceRestart_StartsNewIceGenerationAndDropsOldGenerationCandidates()
    {
        var state = CreateState();
        CompleteAnswererExchange(state, RemoteOffer("remoteUfrag1", "remotePassword1"));

        WebRtcMediaGeneration generation = CompleteAnswererExchange(state, RemoteOffer("remoteUfrag2", "remotePassword2"));

        Assert.Equal(2UL, generation.Generation);
        Assert.True(generation.IceRestart);
        Assert.Equal(2UL, generation.IceGeneration);
        AssertCandidate(state, Candidate("192.0.2.1", "remoteUfrag1"), WebRtcRemoteCandidateDisposition.Stale);
        AssertCandidate(state, Candidate("192.0.2.2", "remoteUfrag2"), WebRtcRemoteCandidateDisposition.Accepted);
        AssertCandidate(state, Candidate("192.0.2.3", null), WebRtcRemoteCandidateDisposition.Accepted);
    }

    [Fact]
    public void RenegotiationWithSameCredentials_KeepsIceGeneration()
    {
        var state = CreateState();
        CompleteAnswererExchange(state, RemoteOffer());

        WebRtcMediaGeneration generation = CompleteAnswererExchange(state, RemoteOffer());

        Assert.Equal(2UL, generation.Generation);
        Assert.False(generation.IceRestart);
        Assert.Equal(1UL, generation.IceGeneration);
    }

    [Fact]
    public void LocalIceRestart_HoldsCandidatesUntilAnswerAndDiscardsOldGenerationOnes()
    {
        var state = CreateState();
        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyLocalOffer(LocalOffer("localUfrag1", "localPassword1"), out string first));
        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyRemoteAnswer(RemoteAnswer("remoteUfrag1", "remotePassword1"), first, out _));

        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyLocalOffer(LocalOffer("localUfrag2", "localPassword2"), out string restart));
        AssertCandidate(state, Candidate("192.0.2.1", "remoteUfrag1"), WebRtcRemoteCandidateDisposition.Queued);
        AssertCandidate(state, Candidate("192.0.2.2", "remoteUfrag2"), WebRtcRemoteCandidateDisposition.Queued);
        Assert.False(state.TryTakePendingRemoteCandidate(out _));

        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyRemoteAnswer(RemoteAnswer("remoteUfrag2", "remotePassword2"), restart, out WebRtcMediaGeneration? generation));

        Assert.True(generation!.IceRestart);
        Assert.True(state.TryTakePendingRemoteCandidate(out IceCandidate drained));
        Assert.Equal("192.0.2.2", drained.EndPoint!.Address.ToString());
        Assert.False(state.TryTakePendingRemoteCandidate(out _));
    }

    [Fact]
    public void RemoteRollback_RestoresPreviousIceCredentials()
    {
        var state = CreateState();
        CompleteAnswererExchange(state, RemoteOffer("remoteUfrag1", "remotePassword1"));
        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyRemoteOffer(RemoteOffer("remoteUfrag2", "remotePassword2"), null, out _));

        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyRemoteRollback());

        Assert.Equal(WebRtcNegotiationState.Stable, state.NegotiationState);
        AssertCandidate(state, Candidate("192.0.2.1", "remoteUfrag1"), WebRtcRemoteCandidateDisposition.Accepted);
        AssertCandidate(state, Candidate("192.0.2.2", "remoteUfrag2"), WebRtcRemoteCandidateDisposition.Stale);
    }

    [Fact]
    public void RequestNegotiation_IsCoalescedWhileAnExchangeIsInProgress()
    {
        var state = CreateState();
        Assert.True(state.RequestNegotiation());

        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyRemoteOffer(RemoteOffer(), null, out WebRtcParsedSessionDescription offer));
        Assert.False(state.RequestNegotiation());
        Assert.False(state.RequestNegotiation());
        Assert.False(state.NegotiationNeeded);

        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyLocalAnswer(LocalAnswer(offer), out _));
        Assert.True(state.NegotiationNeeded);

        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyLocalOffer(LocalOffer(), out _));
        Assert.False(state.NegotiationNeeded);
    }

    [Fact]
    public void Close_RejectsEverySubsequentTransition()
    {
        var state = CreateState();
        AssertCandidate(state, Candidate("192.0.2.1", null), WebRtcRemoteCandidateDisposition.Queued);

        state.Close();

        Assert.Equal(WebRtcNegotiationState.Closed, state.NegotiationState);
        Assert.Equal(0, state.PendingRemoteCandidateCount);
        Assert.False(state.RequestNegotiation());
        Assert.Equal(WebRtcSessionStatus.Closed, state.ApplyRemoteOffer(RemoteOffer(), null, out _));
        Assert.Equal(WebRtcSessionStatus.Closed, state.ApplyLocalOffer(LocalOffer(), out _));
        Assert.Equal(WebRtcSessionStatus.Closed, state.AddRemoteCandidate(Candidate("192.0.2.2", null), out _));
        Assert.Equal(WebRtcSessionStatus.Closed, state.AddRemoteEndOfCandidates(out _));
    }

    private static WebRtcMediaGeneration CompleteAnswererExchange(WebRtcSessionState state, WebRtcSessionDescription remoteOffer)
    {
        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyRemoteOffer(remoteOffer, null, out WebRtcParsedSessionDescription offer));
        Assert.Equal(WebRtcSessionStatus.Success, state.ApplyLocalAnswer(LocalAnswer(offer), out WebRtcMediaGeneration? generation));
        return generation!;
    }

    private static void AssertCandidate(
        WebRtcSessionState state,
        IceCandidate candidate,
        WebRtcRemoteCandidateDisposition expected)
    {
        Assert.Equal(WebRtcSessionStatus.Success, state.AddRemoteCandidate(candidate, out WebRtcRemoteCandidateDisposition disposition));
        Assert.Equal(expected, disposition);
    }

    private static WebRtcSessionState CreateState(bool polite = true)
    {
        return new WebRtcSessionState(new WebRtcSessionStateOptions
        {
            SdpParser = new SdpParser(),
            Polite = polite
        });
    }

    private static IceCandidate Candidate(string address, string? usernameFragment)
    {
        string text = $"candidate:1 1 udp 2122260223 {address} 54400 typ host generation 0" +
            (usernameFragment is null ? string.Empty : $" ufrag {usernameFragment}");
        Assert.True(IceCandidateParser.TryParse(text, "0", out IceCandidate candidate, out IceCandidateRejectReason reason));
        Assert.Equal(IceCandidateRejectReason.None, reason);
        return candidate;
    }

    private static WebRtcSessionDescription RemoteOffer(
        string usernameFragment = "remoteUfrag1",
        string password = "remotePassword1")
    {
        return new WebRtcSessionDescription
        {
            Type = WebRtcSessionDescriptionType.Offer,
            Sdp = AudioSdp(usernameFragment, password, "actpass")
        };
    }

    private static WebRtcSessionDescription RemoteAnswer(
        string usernameFragment = "remoteUfrag1",
        string password = "remotePassword1")
    {
        return new WebRtcSessionDescription
        {
            Type = WebRtcSessionDescriptionType.Answer,
            Sdp = AudioSdp(usernameFragment, password, "active")
        };
    }

    private static WebRtcSessionDescription LocalOffer(
        string usernameFragment = "localUfrag1",
        string password = "localPassword1")
    {
        Assert.True(WebRtcSessionDescriptionBuilder.TryCreateOffer(
            CreateOptions(usernameFragment, password),
            new SdpWriter(),
            out WebRtcSessionDescription offer,
            out SdpStatus status));
        Assert.Equal(SdpStatus.Success, status);
        return offer;
    }

    private static WebRtcSessionDescription LocalAnswer(in WebRtcParsedSessionDescription remoteOffer)
    {
        Assert.True(WebRtcSessionDescriptionBuilder.TryCreateAnswer(
            remoteOffer,
            CreateOptions("localUfrag1", "localPassword1"),
            new SdpWriter(),
            out WebRtcSessionDescription answer,
            out SdpStatus status));
        Assert.Equal(SdpStatus.Success, status);
        return answer;
    }

    private static string AudioSdp(string usernameFragment, string password, string setup)
    {
        return $"""
v=0
o=- 1 1 IN IP4 127.0.0.1
s=-
t=0 0
a=group:BUNDLE 0
a=ice-ufrag:{usernameFragment}
a=ice-pwd:{password}
a=fingerprint:sha-256 01:23:45:67:89:AB:CD:EF
m=audio 9 UDP/TLS/RTP/SAVPF 111 0
c=IN IP4 0.0.0.0
a=mid:0
a=sendrecv
a=rtcp-mux
a=rtpmap:111 opus/48000/2
a=rtpmap:0 PCMU/8000
a=setup:{setup}

""".ReplaceLineEndings("\r\n");
    }

    private static WebRtcDescriptionOptions CreateOptions(string usernameFragment, string password)
    {
        return new WebRtcDescriptionOptions
        {
            LocalIceCredentials = new IceCredentials
            {
                UsernameFragment = usernameFragment,
                Password = password
            },
            LocalCertificate = Certificate,
            FormatRules = AudioSdpFormatRules.Default,
            Audio = new SdpMediaOfferOptions
            {
                Kind = SdpMediaKind.Audio,
                Formats = new[]
                {
                    new SdpMediaFormat { RtpMap = new SdpRtpMap { PayloadType = 111, EncodingName = "opus", ClockRate = 48000, ChannelCount = 2 } },
                    new SdpMediaFormat { RtpMap = new SdpRtpMap { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 } }
                }
            }
        };
    }

    private static LocalCertificate CreateCertificate()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=HPD WebRTC Session Test", key, HashAlgorithmName.SHA256);
        return new LocalCertificate
        {
            Certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1))
        };
    }
}
