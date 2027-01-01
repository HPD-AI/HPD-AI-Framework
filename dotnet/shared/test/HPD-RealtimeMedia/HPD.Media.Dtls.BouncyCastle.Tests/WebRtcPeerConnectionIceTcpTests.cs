#nullable enable

using HPD.Media.RtpTransport;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using HPD.Calls.WebRTC;
using HPD.Media.Dtls.BouncyCastle.Tests.Logging;
using HPD.Media.Transport;
using HPD.Media.Sdp;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia;
using Microsoft.Extensions.Logging;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// ICE-TCP end to end on the bundled peer connection (RFC 6544 active side, RFC 4571 framing): with UDP between the two
/// sides cut, a connection reaches its peer only through a passive TCP endpoint, and ICE, DTLS, SRTP and the RTP of every
/// stream run over that one TCP connection through the connection's receive loop. Also: UDP still wins where it works,
/// passive candidates are ignored with ICE-TCP off, and browser calls keep it off.
/// </summary>
public sealed partial class WebRtcPeerConnectionTests
{
    [Fact]
    public async Task WithUdpCut_TheConnectionRunsIceDtlsAndSrtpOverOneTcpConnection_InBothDirections()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options(PcmuOnly) with { IceTcp = IceTcpPolicy.Enabled, LoggerFactory = logs });
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        WebRtcTransceiver local = Add(offerer);
        await Task.WhenAll(offerer.WaitForGatheringCompleteAsync(), answerer.WaitForGatheringCompleteAsync()).WaitAsync(Timeout);
        IPEndPoint answererUdp = answerer.LocalCandidates.Single(c => c.CandidateType == IceCandidateType.Host && !c.IsTcp).EndPoint!;
        await using var bridge = new TcpToUdpBridge(answererUdp);

        // The offer carries the active candidate (port 9). The answerer sees no UDP candidate of the offerer, and the offerer
        // only the bridge's passive candidate: the one way between them is ICE-TCP.
        WebRtcLocalOffer offer = await offerer.CreateOfferAsync();
        Assert.Matches(@"a=candidate:tcp1 1 tcp \d+ 127\.0\.0\.1 9 typ host tcptype active", offer.Description.Sdp);
        WebRtcRemoteOfferResult remote = await answerer.SetRemoteOfferAsync(WithoutCandidates(offer.Description.Sdp, keep: " tcp "));
        Assert.Single(remote.Added).Direction = SdpMediaDirection.SendRecv;
        string answer = (await answerer.CreateAnswerAsync()).Sdp;
        string tcpOnly = WithCandidate(WithoutCandidates(answer, keep: null), $"a=candidate:7 1 tcp 1671430143 127.0.0.1 {bridge.EndPoint.Port} typ host tcptype passive");
        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync(tcpOnly, offer.OfferId));

        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        Assert.Equal(IceCandidatePairTransport.Tcp, offerer.SelectedPairTransport);
        Assert.Equal(bridge.EndPoint, offerer.RemoteEndPoint);
        Assert.Equal(1, bridge.Connections);

        // SRTP in both directions through the one receive loop, many packets each way.
        WebRtcTransceiver far = Assert.Single(answerer.Transceivers);
        for (ushort sequence = 1; sequence <= 20; sequence++)
        {
            local.Sender.Send(0, Pcmu(sequence, RtpAudioLevel.None));
            far.Sender.Send(0, Pcmu(sequence, RtpAudioLevel.None));
        }

        // All twenty each way: the bridge's counts below are of what crossed it, so they are read only once it has all arrived.
        for (int i = 0; i < 20; i++)
        {
            using RtpIncomingPacket atFar = await ReceiveRtpAsync(far.Receiver);
            Assert.Equal(local.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault(), atFar.Header.Ssrc);
            using RtpIncomingPacket atLocal = await ReceiveRtpAsync(local.Receiver);
            Assert.Equal(far.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault(), atLocal.Header.Ssrc);
        }

        Assert.Equal(0, offerer.Transport.Statistics.RejectedSrtpPackets);
        Assert.Equal(0, offerer.IceTcpDroppedPackets);
        Assert.Single(logs.WithId(5741));
        Assert.True(bridge.FramesToUdp > 20 && bridge.DatagramsToTcp > 20, $"{bridge.FramesToUdp} frames, {bridge.DatagramsToTcp} datagrams.");
    }

    [Fact]
    public async Task WithIceTcpOn_UdpStillWinsWhereItWorks_AndTcpActiveAndBrokenLinesAreIgnored()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options(PcmuOnly) with { IceTcp = IceTcpPolicy.Enabled, LoggerFactory = logs });
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Add(offerer);
        await Task.WhenAll(offerer.WaitForGatheringCompleteAsync(), answerer.WaitForGatheringCompleteAsync()).WaitAsync(Timeout);
        WebRtcLocalOffer offer = await offerer.CreateOfferAsync();
        Assert.Single((await answerer.SetRemoteOfferAsync(offer.Description.Sdp)).Added).Direction = SdpMediaDirection.SendRecv;
        string answer = (await answerer.CreateAnswerAsync()).Sdp;

        // As LiveKit answers with rtc.tcp_port on: a passive candidate (a listener that never answers ICE) beside the UDP one.
        string withTcp = WithCandidate(answer,
            $"a=candidate:2 1 tcp 1671430143 127.0.0.1 {((IPEndPoint)listener.LocalEndpoint).Port} typ host tcptype passive\r\n" +
            "a=candidate:3 1 tcp 1671430142 127.0.0.1 9 typ host tcptype active\r\n" +
            "a=candidate:garbage");
        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync(withTcp, offer.OfferId));
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);

        Assert.Equal(IceCandidatePairTransport.Udp, offerer.SelectedPairTransport);
        Assert.NotEqual(((IPEndPoint)listener.LocalEndpoint).Port, offerer.RemoteEndPoint!.Port);

        // The passive candidate was used (not counted as ignored); the active one and the broken line were not.
        Assert.Equal(2, Assert.IsType<int>(Assert.Single(logs.WithId(5737))["Count"]));
        await offerer.AddRemoteCandidateAsync(new WebRtcIceCandidate { Candidate = "candidate:4 1 tcp 1518280447 127.0.0.1 9 typ host tcptype active", SdpMid = "0" });
        await offerer.AddRemoteCandidateAsync(new WebRtcIceCandidate { Candidate = "candidate:5 1 tcp 1518280447 127.0.0.1 7999 typ host tcptype so", SdpMid = "0" });
        Assert.Equal(2, logs.WithId(5735).Count);
    }

    [Fact]
    public async Task WithIceTcpOff_NoActiveCandidateIsOffered_AndPassiveOnesAreIgnored()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options(PcmuOnly) with { LoggerFactory = logs });
        Add(offerer);
        await offerer.WaitForGatheringCompleteAsync().WaitAsync(Timeout);
        Assert.DoesNotContain(offerer.LocalCandidates, c => c.IsTcp);
        Assert.DoesNotContain(" tcp ", (await offerer.CreateOfferAsync()).Description.Sdp, StringComparison.Ordinal);
        Assert.Null(offerer.SelectedPairTransport);

        await offerer.AddRemoteCandidateAsync(new WebRtcIceCandidate { Candidate = "candidate:4 1 tcp 1518280447 127.0.0.1 7881 typ host tcptype passive", SdpMid = "0" });
        CapturedLog ignored = Assert.Single(logs.WithId(5735));
        Assert.Contains("ICE-TCP is disabled", ignored.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RelayOnly_ExcludesIceTcp_EvenWhenEnabled()
    {
        await using WebRtcPeerConnection relayOnly = WebRtcPeerConnection.Create(Options(PcmuOnly) with
        {
            IceTcp = IceTcpPolicy.Enabled,
            IcePolicy = IceGatheringPolicy.RelayOnly,
            GatheringTimeout = TimeSpan.FromMilliseconds(200)
        });
        await relayOnly.WaitForGatheringCompleteAsync().WaitAsync(Timeout);

        Assert.Empty(relayOnly.LocalCandidates);
    }

    [Fact]
    public async Task BrowserCalls_KeepIceTcpOff_ByDefault_AndTakeItWhenAsked()
    {
        WebRtcCallOptions defaults = RealtimeMediaDefaults.WebRtc with { BindAddress = IPAddress.Loopback };
        Assert.Equal(IceTcpPolicy.Disabled, defaults.IceTcp);
        await using (WebRtcCall call = await WebRtcCall.OfferAsync(defaults))
        {
            Assert.DoesNotContain("tcptype", call.LocalDescription.Sdp, StringComparison.Ordinal);
        }

        await using WebRtcCall withTcp = await WebRtcCall.OfferAsync(defaults with { IceTcp = IceTcpPolicy.Enabled });
        Assert.Contains("tcptype active", withTcp.LocalDescription.Sdp, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUndefinedIceTcpPolicy_IsRefused_NamingTheOption()
    {
        ArgumentOutOfRangeException refused = Assert.Throws<ArgumentOutOfRangeException>(() => WebRtcPeerConnection.Create(Options(PcmuOnly) with { IceTcp = (IceTcpPolicy)5 }));
        Assert.Equal("options.IceTcp", refused.ParamName);
    }

    /// <summary>Removes the candidate lines of a description, except those containing <paramref name="keep"/>.</summary>
    private static string WithoutCandidates(string sdp, string? keep)
    {
        var builder = new StringBuilder();
        foreach (string line in sdp.Split("\r\n"))
        {
            if (line.StartsWith("a=candidate:", StringComparison.Ordinal) && (keep is null || !line.Contains(keep, StringComparison.Ordinal)))
            {
                continue;
            }

            if (line.Length != 0)
            {
                builder.Append(line).Append("\r\n");
            }
        }

        return builder.ToString();
    }

    /// <summary>Adds candidate lines after the first m-line's <c>a=mid</c>.</summary>
    private static string WithCandidate(string sdp, string lines)
    {
        int mid = sdp.IndexOf("a=mid:", StringComparison.Ordinal);
        int end = sdp.IndexOf("\r\n", mid, StringComparison.Ordinal) + 2;
        return sdp.Insert(end, lines + "\r\n");
    }

    /// <summary>
    /// A passive ICE-TCP endpoint in front of a UDP-only agent: each accepted connection gets its own UDP socket; every
    /// RFC 4571 frame becomes one datagram to the agent, and every datagram back becomes one frame. The agent sees the
    /// UDP socket as a peer-reflexive candidate; the TCP side sees a passive candidate.
    /// </summary>
    private sealed class TcpToUdpBridge : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly IPEndPoint target;
        private readonly CancellationTokenSource stop = new();
        private readonly List<IDisposable> owned = [];
        private readonly List<Task> loops = [];
        private int connections;
        private int framesToUdp;
        private int datagramsToTcp;

        public TcpToUdpBridge(IPEndPoint target)
        {
            this.target = target;
            listener.Start();
            loops.Add(Task.Run(AcceptAsync));
        }

        public IPEndPoint EndPoint => (IPEndPoint)listener.LocalEndpoint;

        public int Connections => Volatile.Read(ref connections);

        public int FramesToUdp => Volatile.Read(ref framesToUdp);

        public int DatagramsToTcp => Volatile.Read(ref datagramsToTcp);

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            listener.Stop();
            lock (owned)
            {
                foreach (IDisposable disposable in owned)
                {
                    disposable.Dispose();
                }
            }

            try
            {
                await Task.WhenAll(loops).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
            }
        }

        private async Task AcceptAsync()
        {
            while (!stop.IsCancellationRequested)
            {
                Socket tcp;
                try
                {
                    tcp = await listener.AcceptSocketAsync(stop.Token);
                }
                catch (Exception)
                {
                    return;
                }

                Interlocked.Increment(ref connections);
                var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                var stream = new NetworkStream(tcp, ownsSocket: true);
                lock (owned)
                {
                    owned.Add(stream);
                    owned.Add(udp);
                    loops.Add(Task.Run(() => TcpToUdpAsync(stream, udp)));
                    loops.Add(Task.Run(() => UdpToTcpAsync(udp, stream)));
                }
            }
        }

        private async Task TcpToUdpAsync(NetworkStream stream, Socket udp)
        {
            byte[] header = new byte[2];
            byte[] payload = new byte[65535];
            try
            {
                while (true)
                {
                    await stream.ReadExactlyAsync(header, stop.Token);
                    int length = BinaryPrimitives.ReadUInt16BigEndian(header);
                    await stream.ReadExactlyAsync(payload.AsMemory(0, length), stop.Token);
                    await udp.SendToAsync(payload.AsMemory(0, length), SocketFlags.None, target, stop.Token);
                    Interlocked.Increment(ref framesToUdp);
                }
            }
            catch (Exception)
            {
            }
        }

        private async Task UdpToTcpAsync(Socket udp, NetworkStream stream)
        {
            byte[] buffer = new byte[2 + 2048];
            var writeGate = new SemaphoreSlim(1, 1);
            try
            {
                while (true)
                {
                    SocketReceiveFromResult received = await udp.ReceiveFromAsync(buffer.AsMemory(2), SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), stop.Token);
                    BinaryPrimitives.WriteUInt16BigEndian(buffer, (ushort)received.ReceivedBytes);
                    await stream.WriteAsync(buffer.AsMemory(0, 2 + received.ReceivedBytes), stop.Token);
                    Interlocked.Increment(ref datagramsToTcp);
                }
            }
            catch (Exception)
            {
            }
            finally
            {
                writeGate.Dispose();
            }
        }
    }
}
