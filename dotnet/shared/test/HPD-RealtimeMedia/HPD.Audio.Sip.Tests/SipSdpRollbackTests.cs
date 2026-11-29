#nullable enable

using System.Net;
using HPD.Audio.Sip;
using HPD.Media.Sdes;
using HPD.Media.Sdp;
using static HPD.Audio.Sip.Tests.SipTestKit;

namespace HPD.Audio.Sip.Tests;

/// <summary>
/// Withdrawing a failed exchange: <see cref="SipSdpNegotiator.RollbackOffer"/> after a re-INVITE or UPDATE the peer
/// rejects (488, 491 glare, a failure after a provisional answer) and <see cref="SipSdpNegotiator.RollbackAnswer"/>
/// after the signaling discards this side's answer. The description, its o= version (RFC 3264 section 8), the keys,
/// the pending offer, and the negotiated media return to what they were.
/// </summary>
public sealed class SipSdpRollbackTests
{
    private static readonly SipMediaOptions Plain = new() { Sdes = SdesMode.Off };

    [Fact]
    public async Task RollbackOffer_ReInviteRejectedWith488_RestoresTheDescriptionVersionKeysAndPendingState()
    {
        SipSdpNegotiator negotiator = Negotiator(WithSdes);
        negotiator.CreateOffer();
        SipNegotiatedMedia established = await negotiator.ApplyAnswerAsync(PeerAnswerWithCryptoTo(negotiator.LocalDescription!));
        string description = negotiator.LocalDescription!;
        ulong version = negotiator.SessionVersion;
        Assert.False(negotiator.HasOutstandingOffer);

        // Hold re-INVITE; the peer answers 488 Not Acceptable Here.
        string hold = negotiator.CreateOffer(SdpMediaDirection.SendOnly);
        Assert.Equal(version + 1, negotiator.SessionVersion);
        Assert.True(negotiator.HasOutstandingOffer);

        Assert.Null(negotiator.RollbackOffer());

        Assert.Equal(description, negotiator.LocalDescription);
        Assert.Equal(version, negotiator.SessionVersion);
        Assert.False(negotiator.HasOutstandingOffer);
        Assert.Same(established, negotiator.CurrentMedia);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await negotiator.ApplyAnswerAsync(PeerAnswerWithCryptoTo(hold)));
        Assert.Throws<InvalidOperationException>(() => negotiator.RollbackOffer());

        // The retried hold continues the version sequence the peer saw and keeps the same keys.
        string retried = negotiator.CreateOffer(SdpMediaDirection.SendOnly);
        Assert.Equal(hold, retried);
        Assert.Equal(version + 1, OriginVersion(retried));
        Assert.Equal(CryptoLines(description), CryptoLines(retried));
    }

    [Fact]
    public async Task RollbackOffer_Glare491_ThenThePeersOfferIsAnswered_AndTheRetryFollowsIt()
    {
        SipSdpNegotiator negotiator = Negotiator(Plain);
        (string first, SipNegotiatedMedia established) = await negotiator.AnswerAsync(PbxOffer());
        Assert.Equal(1UL, OriginVersion(first));

        // Both sides re-INVITE at once; ours gets 491 Request Pending.
        negotiator.CreateOffer(SdpMediaDirection.SendOnly);
        Assert.Equal(2UL, negotiator.SessionVersion);
        Assert.Null(negotiator.RollbackOffer());
        Assert.Equal(1UL, negotiator.SessionVersion);
        Assert.Same(established, negotiator.CurrentMedia);

        // The peer's re-INVITE (it holds) is answered as if our offer had never been written.
        (string answer, SipNegotiatedMedia held) = await negotiator.AnswerAsync(PbxOffer("RTP/AVP", "a=sendonly"));
        Assert.Equal(2UL, OriginVersion(answer));
        Assert.Equal("a=recvonly", Direction(answer));
        Assert.Equal(SipMediaChange.Direction, held.Changes);

        // Our retry after the 491 back-off builds on the peer's exchange.
        string retry = negotiator.CreateOffer(SdpMediaDirection.SendOnly);
        Assert.Equal(3UL, OriginVersion(retry));
        Assert.True(negotiator.HasOutstandingOffer);
        SipNegotiatedMedia applied = await negotiator.ApplyAnswerAsync(PeerAnswer("a=inactive"));
        Assert.Equal(SdpMediaDirection.Inactive, applied.MediaMap.LocalDirection);
    }

    [Fact]
    public async Task RollbackOffer_ReInviteProvisionalAnswerThenFailure_ReturnsTheEarlierMediaToRunAgain()
    {
        SipSdpNegotiator negotiator = Negotiator(Plain);
        negotiator.CreateOffer();
        SipNegotiatedMedia established = await negotiator.ApplyAnswerAsync(PeerAnswer());
        string description = negotiator.LocalDescription!;
        SdpSessionDescription? remote = negotiator.RemoteDescription;

        // Re-INVITE answered first by a 183 from another media server with another codec, then by a 500.
        negotiator.CreateOffer();
        SipNegotiatedMedia early = await negotiator.ApplyAnswerAsync(OtherServerAnswer(), provisional: true);
        Assert.Same(early, negotiator.CurrentMedia);
        Assert.Equal(8, early.MediaMap.PrimarySendPayloadType);

        SipNegotiatedMedia? restored = negotiator.RollbackOffer();

        Assert.NotNull(restored);
        Assert.Same(restored, negotiator.CurrentMedia);
        Assert.Equal(SipMediaChange.Remote | SipMediaChange.Codecs, restored!.Changes);
        Assert.Equal(established.RemoteRtp, restored.RemoteRtp);
        Assert.Equal(0, restored.MediaMap.PrimarySendPayloadType);
        Assert.Same(established.MediaMap, restored.MediaMap);
        Assert.False(restored.Provisional);
        Assert.Equal(description, negotiator.LocalDescription);
        Assert.Equal("198.51.100.20", remote?.Connection?.Address);
        Assert.Equal(remote?.Connection?.Address, negotiator.RemoteDescription?.Connection?.Address);
        Assert.False(negotiator.HasOutstandingOffer);

        // The next exchange compares with the restored media, not the withdrawn provisional one.
        negotiator.CreateOffer();
        SipNegotiatedMedia again = await negotiator.ApplyAnswerAsync(PeerAnswer());
        Assert.Equal(SipMediaChange.None, again.Changes);
    }

    [Fact]
    public async Task RollbackOffer_InitialInviteProvisionalAnswerThenFailure_LeavesNoMedia()
    {
        SipSdpNegotiator negotiator = Negotiator(Plain);
        string initial = negotiator.CreateOffer();
        await negotiator.ApplyAnswerAsync(PeerAnswer(), provisional: true);
        Assert.NotNull(negotiator.CurrentMedia);

        // 486 Busy Here after the 183: there is no earlier media; the caller releases what the 183 started.
        Assert.Null(negotiator.RollbackOffer());

        Assert.Null(negotiator.CurrentMedia);
        Assert.Null(negotiator.LocalDescription);
        Assert.Null(negotiator.RemoteDescription);
        Assert.Equal(1UL, negotiator.SessionVersion);
        Assert.False(negotiator.HasOutstandingOffer);

        // A new attempt (such as the 488 retry without crypto) starts the sequence afresh.
        Assert.Equal(initial, negotiator.CreateOffer());
        SipNegotiatedMedia media = await negotiator.ApplyAnswerAsync(PeerAnswer());
        Assert.Equal(SipMediaChange.Remote | SipMediaChange.Direction | SipMediaChange.Codecs | SipMediaChange.Keys | SipMediaChange.Rtcp, media.Changes);
    }

    [Fact]
    public async Task RollbackOffer_InitialInviteRejectedWithoutAnswer_ReturnsToTheStart()
    {
        SipSdpNegotiator negotiator = Negotiator(WithSdes);
        string first = negotiator.CreateOffer();

        Assert.Null(negotiator.RollbackOffer());

        Assert.Null(negotiator.LocalDescription);
        Assert.Null(negotiator.CurrentMedia);
        Assert.Equal(1UL, negotiator.SessionVersion);

        // The local keys return to before the offer too (none), so the next offer carries fresh ones.
        string second = negotiator.CreateOffer();
        Assert.Equal(1UL, OriginVersion(second));
        Assert.Equal(3, CryptoLines(second).Length);
        Assert.NotEqual(CryptoLines(first), CryptoLines(second));
    }

    [Fact]
    public async Task RollbackOffer_UnchangedReOffer_ChangesNothing()
    {
        SipSdpNegotiator negotiator = Negotiator(WithSdes);
        negotiator.CreateOffer();
        SipNegotiatedMedia established = await negotiator.ApplyAnswerAsync(PeerAnswerWithCryptoTo(negotiator.LocalDescription!));
        string description = negotiator.LocalDescription!;
        ulong version = negotiator.SessionVersion;

        // A session refresh re-INVITE carries the same description and the same version.
        string refresh = negotiator.CreateOffer();
        Assert.Equal(description, refresh);
        Assert.Equal(version, negotiator.SessionVersion);

        Assert.Null(negotiator.RollbackOffer());

        Assert.Equal(description, negotiator.LocalDescription);
        Assert.Equal(version, negotiator.SessionVersion);
        Assert.Same(established, negotiator.CurrentMedia);
        Assert.Equal(description, negotiator.CreateOffer());
    }

    [Fact]
    public async Task RollbackOffer_AfterKeyRenewal_KeepsTheRenewalRequested()
    {
        SipSdpNegotiator negotiator = Negotiator(WithSdes);
        negotiator.CreateOffer();
        await negotiator.ApplyAnswerAsync(PeerAnswerWithCryptoTo(negotiator.LocalDescription!));
        string[] original = CryptoLines(negotiator.LocalDescription!);

        // A key-expiry re-INVITE with fresh keys is rejected; the next attempt still renews them.
        negotiator.RenewKeys();
        string[] renewed = CryptoLines(negotiator.CreateOffer());
        Assert.NotEqual(original, renewed);
        negotiator.RollbackOffer();

        Assert.Equal(original, CryptoLines(negotiator.LocalDescription!));
        string[] retried = CryptoLines(negotiator.CreateOffer());
        Assert.NotEqual(original, retried);
    }

    [Fact]
    public async Task RollbackOffer_OnlyWhileAnOfferIsOutstanding()
    {
        SipSdpNegotiator negotiator = Negotiator(Plain);
        Assert.False(negotiator.HasOutstandingOffer);
        Assert.Throws<InvalidOperationException>(() => negotiator.RollbackOffer());

        negotiator.CreateOffer();
        await negotiator.ApplyAnswerAsync(PeerAnswer());
        Assert.Throws<InvalidOperationException>(() => negotiator.RollbackOffer());

        // An answer to the peer's offer supersedes an outstanding one of ours (an UPDATE during early media).
        negotiator.CreateOffer(SdpMediaDirection.SendOnly);
        await negotiator.AnswerAsync(PbxOffer());
        Assert.False(negotiator.HasOutstandingOffer);
        Assert.Throws<InvalidOperationException>(() => negotiator.RollbackOffer());
    }

    [Fact]
    public async Task RollbackAnswer_DiscardedReOfferAnswer_ReturnsThePreviousMedia()
    {
        SipSdpNegotiator negotiator = Negotiator(Plain);
        (string first, SipNegotiatedMedia established) = await negotiator.AnswerAsync(PbxOffer());

        // The peer holds, then cancels the re-INVITE before our 200 goes out.
        (string held, SipNegotiatedMedia hold) = await negotiator.AnswerAsync(PbxOffer("RTP/AVP", "a=sendonly"));
        Assert.Equal(SdpMediaDirection.RecvOnly, hold.MediaMap.LocalDirection);
        Assert.True(negotiator.CanRollbackAnswer);

        SipNegotiatedMedia? previous = negotiator.RollbackAnswer();

        Assert.NotNull(previous);
        Assert.Same(previous, negotiator.CurrentMedia);
        Assert.Equal(SipMediaChange.Direction, previous!.Changes);
        Assert.Equal(SdpMediaDirection.SendRecv, previous.MediaMap.LocalDirection);
        Assert.Equal(established.RemoteRtp, previous.RemoteRtp);
        Assert.Equal(first, negotiator.LocalDescription);
        Assert.Equal(1UL, negotiator.SessionVersion);
        Assert.False(negotiator.CanRollbackAnswer);
        Assert.Throws<InvalidOperationException>(() => negotiator.RollbackAnswer());

        // The peer retries the hold and gets the same answer, numbered after the one it acknowledged.
        (string again, SipNegotiatedMedia holdAgain) = await negotiator.AnswerAsync(PbxOffer("RTP/AVP", "a=sendonly"));
        Assert.Equal(held, again);
        Assert.Equal(SipMediaChange.Direction, holdAgain.Changes);
    }

    [Fact]
    public async Task RollbackAnswer_DiscardedInitialAnswer_LeavesNoMedia()
    {
        SipSdpNegotiator negotiator = Negotiator(Plain);
        await negotiator.AnswerAsync(PbxOffer());

        Assert.Null(negotiator.RollbackAnswer());

        Assert.Null(negotiator.CurrentMedia);
        Assert.Null(negotiator.LocalDescription);
        Assert.Null(negotiator.RemoteDescription);
        Assert.Equal(1UL, negotiator.SessionVersion);
    }

    [Fact]
    public async Task RollbackAnswer_DiscardedRemoval_RestoresTheActiveStream()
    {
        SipSdpNegotiator negotiator = Negotiator(Plain);
        (string first, SipNegotiatedMedia established) = await negotiator.AnswerAsync(PbxOffer());
        (_, SipNegotiatedMedia removed) = await negotiator.AnswerAsync(PbxOffer().Replace("m=audio 30000", "m=audio 0", StringComparison.Ordinal));
        Assert.True((removed.Changes & SipMediaChange.Removed) != 0);

        SipNegotiatedMedia? restored = negotiator.RollbackAnswer();

        Assert.NotNull(restored);
        Assert.Equal(SipMediaChange.Remote | SipMediaChange.Direction | SipMediaChange.Codecs | SipMediaChange.Keys | SipMediaChange.Rtcp, restored!.Changes);
        Assert.Equal(established.RemoteRtp, restored.RemoteRtp);
        Assert.Equal(first, negotiator.LocalDescription);

        // The stream is active again: the next unchanged re-offer changes nothing.
        (_, SipNegotiatedMedia unchanged) = await negotiator.AnswerAsync(PbxOffer());
        Assert.Equal(SipMediaChange.None, unchanged.Changes);
    }

    [Fact]
    public async Task RollbackAnswer_RestoresTheOfferItSuperseded()
    {
        // Our INVITE got early media; the peer's UPDATE offer was answered, and that answer is discarded.
        SipSdpNegotiator negotiator = Negotiator(Plain);
        negotiator.CreateOffer();
        SipNegotiatedMedia early = await negotiator.ApplyAnswerAsync(PeerAnswer(), provisional: true);
        await negotiator.AnswerAsync(PbxOffer("RTP/AVP", "a=sendonly"));
        Assert.False(negotiator.HasOutstandingOffer);

        SipNegotiatedMedia? restored = negotiator.RollbackAnswer();

        Assert.True(negotiator.HasOutstandingOffer);
        Assert.NotNull(restored);
        Assert.Same(early.MediaMap, restored!.MediaMap);
        Assert.True(restored.Provisional);

        // The INVITE's final answer still completes the outstanding offer.
        SipNegotiatedMedia final = await negotiator.ApplyAnswerAsync(PeerAnswer());
        Assert.False(final.Provisional);
        Assert.Equal(SipMediaChange.None, final.Changes);
    }

    [Fact]
    public async Task RollbackAnswer_OnlyRightAfterThisSidesAnswer()
    {
        SipSdpNegotiator negotiator = Negotiator(Plain);
        Assert.False(negotiator.CanRollbackAnswer);
        Assert.Throws<InvalidOperationException>(() => negotiator.RollbackAnswer());

        await negotiator.AnswerAsync(PbxOffer());
        Assert.True(negotiator.CanRollbackAnswer);

        // Any later exchange confirms the answer.
        negotiator.CreateOffer();
        Assert.False(negotiator.CanRollbackAnswer);
        negotiator.RollbackOffer();
        Assert.False(negotiator.CanRollbackAnswer);

        await negotiator.AnswerAsync(PbxOffer());
        negotiator.CreateOffer();
        await negotiator.ApplyAnswerAsync(PeerAnswer());
        Assert.False(negotiator.CanRollbackAnswer);
        Assert.Throws<InvalidOperationException>(() => negotiator.RollbackAnswer());

        // A rejected offer changes no state: the last answer can still be rolled back.
        await negotiator.AnswerAsync(PbxOffer());
        await Assert.ThrowsAsync<SipSdpException>(async () => await negotiator.AnswerAsync(PbxOffer("RTP/SAVP")));
        Assert.True(negotiator.CanRollbackAnswer);
    }

    private static string PeerAnswer(params string[] extra)
    {
        var lines = new List<string>
        {
            "v=0",
            "o=peer 77 77 IN IP4 198.51.100.20",
            "s=peer",
            "c=IN IP4 198.51.100.20",
            "t=0 0",
            "m=audio 50000 RTP/AVP 0 101",
            "a=rtpmap:0 PCMU/8000",
            "a=rtpmap:101 telephone-event/8000",
            "a=fmtp:101 0-15",
            "a=ptime:20"
        };
        lines.AddRange(extra);
        if (!extra.Any(line => line is "a=sendrecv" or "a=sendonly" or "a=recvonly" or "a=inactive"))
        {
            lines.Add("a=sendrecv");
        }

        return Sdp([.. lines]);
    }

    /// <summary>An answer from another media server, with PCMA (SIPSorcery issue 414's shape).</summary>
    private static string OtherServerAnswer() => PeerAnswer()
        .Replace("c=IN IP4 198.51.100.20", "c=IN IP4 198.51.100.30", StringComparison.Ordinal)
        .Replace("RTP/AVP 0 101", "RTP/AVP 8 101", StringComparison.Ordinal)
        .Replace("a=rtpmap:0 PCMU/8000", "a=rtpmap:8 PCMA/8000", StringComparison.Ordinal);

    /// <summary>The peer's answer to an offer with crypto: the first offered tag and suite with a key of its own.</summary>
    private static string PeerAnswerWithCryptoTo(string offer)
    {
        string first = CryptoLines(offer)[0]["a=crypto:".Length..];
        string[] parts = first.Split(' ');
        SdesCryptoSuite suite = SdesCryptoSuites.TryParse(parts[1], out SdesCryptoSuite parsed) ? parsed : throw new InvalidOperationException(parts[1]);
        return PeerAnswer("a=crypto:" + CryptoValue(int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture), suite));
    }
}
