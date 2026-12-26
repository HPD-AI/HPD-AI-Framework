#nullable enable

using System.Text.RegularExpressions;
using HPD.Audio.Rtp;
using HPD.Calls;
using HPD.Media.LiveKit;
using HPD.Media.LiveKit.Tests.Fakes;
using HPD.Media.RtpTransport;
using HPD.Media.WebRTC;

namespace HPD.Calls.LiveKit.Tests;

/// <summary>
/// One RTCP compound per transport (design V-S1 section 3.6 and section 11 item 3): the calls of a room share the peer
/// connection's transport, so their senders are reported together in one compound packet, under one CNAME
/// (RFC 3550 section 6.1, RFC 8834 section 4.9).
/// </summary>
public sealed class LiveKitRtcpTests
{
    [Fact]
    public async Task SeveralCalls_ShareOneTransport_OneCompoundPerReport_AndOneCname()
    {
        await using CallsHarness harness = CallsHarness.Create(o => o with
        {
            Calls = o.Calls with { RtcpInterval = TimeSpan.FromMilliseconds(100) }
        });
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0,
            FakeRoom.Participant("PA_b", "bob"),
            FakeRoom.Participant("PA_c", "carol")));
        LiveKitCall bob = await harness.CallAsync("bob");
        LiveKitCall carol = await harness.CallAsync("carol");
        await bob.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        await carol.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);

        WebRtcPeerConnection peer = ((LiveKitConnectionMembership)harness.Rooms.Rooms.Single().Membership).Connection.Peer;
        RtpTransport transport = peer.Transport;

        // Both calls send on the one transport: two senders, one SSRC each.
        Assert.Equal(2, transport.Senders.Count);
        Assert.Equal(2, transport.Senders.Select(s => s.CurrentEncoding(0).Ssrc.GetValueOrDefault()).Distinct().Count());
        RtpReceiver bobAtSfu = sfu.TransceiverOf(bob.PublishedTrack!.Mid).Receiver;
        RtpReceiver carolAtSfu = sfu.TransceiverOf(carol.PublishedTrack!.Mid).Receiver;
        RtpTransport sfuTransport = sfu.Sfu.Transport;
        long compoundsBefore = sfuTransport.Statistics.ReceivedRtcpPackets;

        // Both calls speak for about 1 s; the transport reports about every 100 ms.
        await Task.WhenAll(
            Media.StreamToneAsync(bob.Audio.Outbound, 500, 50),
            Media.StreamToneAsync(carol.Audio.Outbound, 700, 50));
        long compounds = sfuTransport.Statistics.ReceivedRtcpPackets - compoundsBefore;
        long bobReports = bobAtSfu.Statistics.SenderReportsReceived;
        long carolReports = carolAtSfu.Statistics.SenderReportsReceived;

        Assert.True(bobReports >= 3 && carolReports >= 3, $"Too few sender reports to compare ({bobReports}, {carolReports}).");

        // A compound carries a sender report for both calls' SSRCs, so there are about half as many compounds as reports; with
        // a session per call there would be at least as many. The limit is two thirds, between the two: a few compounds
        // carry one report or none, those sent before both calls spoke and after one stopped.
        Assert.True(compounds * 3 <= (bobReports + carolReports) * 2,
            $"{compounds} compounds arrived for {bobReports} and {carolReports} sender reports: the senders are not reported together.");

        // One CNAME for the connection: every sending section of the offer carries the transport's canonical name.
        Assert.False(string.IsNullOrEmpty(transport.CanonicalName));
        string offer = sfu.Requests.Where(r => r.Offer is not null).Last().Offer!.Sdp;
        string[] cnames = [.. Regex.Matches(offer, @"^a=ssrc:\d+ cname:(\S+)\r?$", RegexOptions.Multiline).Select(m => m.Groups[1].Value)];
        Assert.True(cnames.Length >= 2, "The offer names the senders' SSRCs.");
        Assert.Equal([transport.CanonicalName], cnames.Distinct());
    }
}
