#nullable enable

using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Transport;

namespace HPD.Audio.Sip;

/// <summary>Callbacks a <see cref="SipRtpMedia"/> passes to the RTP sessions it runs.</summary>
public sealed record SipRtpMediaHandlers
{
    /// <summary>Gets the callback for each completed received RFC 4733 event (see <see cref="RtpAudioSessionOptions.TelephoneEventReceived"/>).</summary>
    public Action<RtpTelephoneEventObservation>? TelephoneEventReceived { get; init; }

    /// <summary>Gets the callback for media timeouts and expired SRTP keys (see <see cref="RtpAudioSessionOptions.Alert"/>).</summary>
    public Action<RtpSessionAlert>? Alert { get; init; }

    /// <summary>Gets the callback for changes of the remote address media is sent to (see <see cref="RtpAudioSessionOptions.RemoteChanged"/>).</summary>
    public Action<RtpRemoteChange>? RemoteChanged { get; init; }
}

/// <summary>
/// The RTP media of one SIP call: owns the UDP port pair (RTP on an even port, RTCP on the next one) and the
/// <see cref="RtpAudioSession"/> that runs the media a <see cref="SipSdpNegotiator"/> negotiated, and applies
/// renegotiations (hold, resume, new remote address, new codecs, new SDES keys, rtcp-mux) to it.
/// </summary>
/// <remarks>
/// <para>
/// The session runs with symmetric RTP latching when <see cref="SipMediaOptions.Latching"/> is set (the paths then
/// report every source), a separate RTCP path unless rtcp-mux was negotiated (the RTCP socket is closed as soon as
/// mux is in use), SDES keying (<see cref="RtpKeying.Sdes"/>) or plain RTP, and the negotiated send packet time,
/// media timeout, idle fill, and DTMF settings.
/// </para>
/// <para>
/// <see cref="ApplyAsync"/> keeps the running session whenever it can: a new remote goes through
/// <see cref="RtpAudioSession.UpdateRemote"/>, new codecs or a narrower direction through
/// <see cref="RtpAudioSession.UpdateMediaMap"/>, and new keys through <see cref="RtpAudioSession.UpdateKeyingAsync"/>.
/// A change the session cannot take in place (rtcp-mux on or off, plain RTP to SRTP or back, a new send packet time,
/// a send or receive direction the session did not start with, a new sending codec) replaces the session; the call
/// then reattaches its audio to the returned session.
/// </para>
/// <para>Thread safety: every member may be called from any thread; calls are serialized.</para>
/// </remarks>
public sealed class SipRtpMedia : IAsyncDisposable
{
    private const int EphemeralPairAttempts = 128;

    private readonly SipMediaOptions options;
    private readonly IPAddress bindAddress;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly bool latching;
    private Socket? rtpSocket;
    private Socket? rtcpSocket;
    private UdpDatagramPath? rtpPath;
    private UdpDatagramPath? rtcpPath;
    private RtpAudioSession? session;
    private IAudioFrameViewSink? inbound;
    private SipRtpMediaHandlers? handlers;
    private SessionShape shape;
    private SipNegotiatedMedia? applied;
    private bool disposed;

    private SipRtpMedia(SipMediaOptions options, IPAddress bindAddress, Socket rtp, Socket rtcp, SipMediaAddresses addresses)
    {
        this.options = options;
        this.bindAddress = bindAddress;
        rtpSocket = rtp;
        rtcpSocket = rtcp;
        LocalAddresses = addresses;
        latching = options.Latching is { Mode: not RtpLatchingMode.Off };
    }

    /// <summary>Gets the addresses to advertise, for <see cref="SipSdpNegotiator(SipMediaOptions, SipMediaAddresses)"/>.</summary>
    public SipMediaAddresses LocalAddresses { get; }

    /// <summary>Gets the running session, or null before <see cref="StartAsync"/> and after disposal.</summary>
    public RtpAudioSession? Session => Volatile.Read(ref session);

    /// <summary>Gets a value indicating whether the RTCP port is still bound (false once rtcp-mux is in use).</summary>
    internal bool RtcpPortOpen => Volatile.Read(ref rtcpSocket) is not null || Volatile.Read(ref rtcpPath) is not null;

    /// <summary>
    /// Binds the UDP port pair of a SIP call: RTP on an even port and RTCP on the next (RFC 3550 section 11).
    /// </summary>
    /// <param name="options">The media options.</param>
    /// <param name="bind">The local address to bind, such as <see cref="IPAddress.Any"/> or a specific interface address.</param>
    /// <param name="advertised">
    /// The address to advertise in SDP, such as a public address in front of a NAT that forwards the ports, or null:
    /// the bind address, or for a wildcard bind the address of the interface that routes to the internet (loopback
    /// when there is none).
    /// </param>
    /// <param name="ports">The UDP ports to pick the pair from, such as the range a firewall opens, or null for any free pair.</param>
    /// <returns>The bound media, which owns the sockets.</returns>
    /// <exception cref="ArgumentException">An option is invalid, or <paramref name="advertised"/> is a different address family than <paramref name="bind"/>.</exception>
    /// <exception cref="IOException">No free port pair was found; the message names the range.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="ports"/> holds no even/odd port pair.</exception>
    public static SipRtpMedia Bind(SipMediaOptions options, IPAddress bind, IPAddress? advertised, UdpPortRange? ports)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(bind);
        options.Validate();
        if (bind.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
        {
            throw new ArgumentException("The bind address must be an IPv4 or IPv6 address.", nameof(bind));
        }

        if (advertised is not null && advertised.AddressFamily != bind.AddressFamily)
        {
            throw new ArgumentException("The advertised address must be the same address family as the bind address.", nameof(advertised));
        }

        IPAddress address = advertised ?? (IsWildcard(bind) ? DiscoverLocalAddress(bind.AddressFamily) : bind);
        (Socket rtp, Socket rtcp) = ports is null ? BindEphemeralPair(bind) : ports.BindUdpSocketPair(bind);
        try
        {
            var addresses = new SipMediaAddresses(
                address,
                ((IPEndPoint)rtp.LocalEndPoint!).Port,
                ((IPEndPoint)rtcp.LocalEndPoint!).Port);
            return new SipRtpMedia(options, bind, rtp, rtcp, addresses);
        }
        catch
        {
            rtp.Dispose();
            rtcp.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Starts the RTP session for the first negotiated media (the answer to the initial offer, or a provisional
    /// answer for early media).
    /// </summary>
    /// <param name="media">The negotiated media.</param>
    /// <param name="inbound">
    /// A sink for decoded inbound frames (see <see cref="RtpAudioSessionOptions.InboundAudioSink"/>), or null to read
    /// them from <see cref="RtpAudioSession.InboundAudio"/>. It carries over to replacement sessions.
    /// </param>
    /// <param name="handlers">The session callbacks, or null for none. They carry over to replacement sessions.</param>
    /// <param name="cancellationToken">A token that cancels starting.</param>
    /// <returns>The running session.</returns>
    /// <exception cref="InvalidOperationException">The media is already started, or <paramref name="media"/> is a removed stream.</exception>
    /// <exception cref="ObjectDisposedException">The media is disposed.</exception>
    public async ValueTask<RtpAudioSession> StartAsync(
        SipNegotiatedMedia media,
        IAudioFrameViewSink? inbound,
        SipRtpMediaHandlers? handlers = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(media);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (session is not null)
            {
                throw new InvalidOperationException("The media is already started; apply renegotiations with ApplyAsync.");
            }

            if ((media.Changes & SipMediaChange.Removed) != 0)
            {
                throw new InvalidOperationException("The negotiated audio stream was removed; there is no media to start.");
            }

            this.inbound = inbound;
            this.handlers = handlers;
            Socket socket = rtpSocket ?? throw new InvalidOperationException("The RTP socket is closed.");
            rtpPath = new UdpDatagramPath(socket, media.RemoteRtp, new UdpDatagramPathOptions { AcceptAnySource = latching }, ownsSocket: true);
            rtpSocket = null;
            await ConfigureRtcpAsync(media).ConfigureAwait(false);
            RtpAudioSession started = await StartSessionAsync(media, cancellationToken).ConfigureAwait(false);
            applied = media;
            return started;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Applies the media of a later exchange: a re-INVITE or UPDATE (hold, resume, new address, new keys, new codecs,
    /// rtcp-mux), or a final answer that replaces early media. Media whose <see cref="SipNegotiatedMedia.Changes"/> is
    /// <see cref="SipMediaChange.None"/> changes nothing; a removed stream suspends sending.
    /// </summary>
    /// <param name="updated">The newly negotiated media.</param>
    /// <param name="cancellationToken">A token that cancels applying new keys or starting a replacement session.</param>
    /// <returns>The running session: the same one when it took the change in place, else its replacement.</returns>
    /// <exception cref="InvalidOperationException">The media is not started.</exception>
    /// <exception cref="ObjectDisposedException">The media is disposed.</exception>
    public async ValueTask<RtpAudioSession> ApplyAsync(SipNegotiatedMedia updated, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updated);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            RtpAudioSession running = session ?? throw new InvalidOperationException("The media is not started; call StartAsync first.");
            SipNegotiatedMedia previous = applied!;
            if ((updated.Changes & SipMediaChange.Removed) != 0)
            {
                // The peer removed the stream (port 0): stop sending; the signaling decides whether the call ends.
                running.UpdateRemote(null, null);
                applied = updated;
                return running;
            }

            bool restart =
                updated.RtcpMux != shape.Mux ||
                (updated.Srtp is not null) != shape.Keyed ||
                updated.SendPacketTime != shape.SendPacketTime ||
                (updated.MediaMap.CanSend && !shape.CanSend) ||
                (updated.MediaMap.CanReceive && !shape.CanReceive);

            if (!restart)
            {
                if (!SipMediaComparison.SameEndPoint(previous.RemoteRtp, updated.RemoteRtp) ||
                    !SipMediaComparison.SameEndPoint(previous.RemoteRtcp, updated.RemoteRtcp) ||
                    (previous.Changes & SipMediaChange.Removed) != 0)
                {
                    running.UpdateRemote(updated.RemoteRtp, updated.RemoteRtcp);
                }

                if (!running.UpdateMediaMap(updated.MediaMap))
                {
                    // The sending payload type no longer carries the same codec: a new session encodes the new one.
                    restart = true;
                }
                else if (updated.Srtp is { } material && !SipMediaComparison.SameMaterial(previous.Srtp, material))
                {
                    // RFC 4568 section 7.1.4: new keys from the next packet, the old ones accepted for a grace period.
                    await running.UpdateKeyingAsync(RtpKeying.Sdes(material), cancellationToken).ConfigureAwait(false);
                }
            }

            if (restart)
            {
                await running.DisposeAsync().ConfigureAwait(false);
                Volatile.Write(ref session, null);
                rtpPath!.SetRemoteEndPoint(updated.RemoteRtp);
                await ConfigureRtcpAsync(updated).ConfigureAwait(false);
                running = await StartSessionAsync(updated, cancellationToken).ConfigureAwait(false);
            }

            applied = updated;
            return running;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Disposes the session (which sends RTCP BYE) and closes the sockets.</summary>
    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            if (Volatile.Read(ref session) is { } running)
            {
                await running.DisposeAsync().ConfigureAwait(false);
                Volatile.Write(ref session, null);
            }

            if (rtpPath is not null)
            {
                await rtpPath.DisposeAsync().ConfigureAwait(false);
                rtpPath = null;
            }

            await CloseRtcpAsync().ConfigureAwait(false);
            rtpSocket?.Dispose();
            rtpSocket = null;
        }
        finally
        {
            gate.Release();
        }
    }

    private async ValueTask<RtpAudioSession> StartSessionAsync(SipNegotiatedMedia media, CancellationToken cancellationToken)
    {
        RtpAudioSession started = await RtpAudioSession.StartAsync(
            new RtpAudioSessionOptions
            {
                Path = rtpPath!,
                RtcpPath = rtcpPath,
                Keying = media.Srtp is { } material ? RtpKeying.Sdes(material) : RtpKeying.None,
                MediaMap = media.MediaMap,
                Codecs = RtpAudioCodec.Combine(options.Codecs),
                InboundAudioSink = inbound,
                RtcpInterval = options.RtcpInterval,
                JitterBuffer = options.JitterBuffer,
                Pacing = options.Pacing,
                Latching = options.Latching,
                Inactivity = options.Inactivity,
                Dtmf = options.Dtmf,
                SendPacketTime = media.SendPacketTime,
                IdleFill = options.IdleFill,
                RemoteChanged = handlers?.RemoteChanged,
                TelephoneEventReceived = handlers?.TelephoneEventReceived,
                Alert = handlers?.Alert,
                TimeProvider = options.TimeProvider
            },
            cancellationToken).ConfigureAwait(false);

        shape = new SessionShape(
            Mux: rtcpPath is null,
            Keyed: media.Srtp is not null,
            SendPacketTime: media.SendPacketTime,
            CanSend: media.MediaMap.CanSend,
            CanReceive: media.MediaMap.CanReceive);
        Volatile.Write(ref session, started);
        return started;
    }

    // rtcp-mux in use: the RTCP socket is closed. Separate RTCP: the reserved socket becomes the RTCP path; after mux
    // was in use and the peer drops it, the RTCP port is bound again. When it is taken meanwhile, RTCP stays on the
    // RTP port, where a peer without rtcp-mux ignores it; RTCP is not needed for media to flow.
    private async ValueTask ConfigureRtcpAsync(SipNegotiatedMedia media)
    {
        if (media.RtcpMux)
        {
            await CloseRtcpAsync().ConfigureAwait(false);
            return;
        }

        if (rtcpPath is not null)
        {
            rtcpPath.SetRemoteEndPoint(media.RemoteRtcp);
            return;
        }

        Socket? socket = rtcpSocket ?? TryRebindRtcp();
        if (socket is null)
        {
            return;
        }

        rtcpPath = new UdpDatagramPath(socket, media.RemoteRtcp, new UdpDatagramPathOptions { AcceptAnySource = latching }, ownsSocket: true);
        Volatile.Write(ref rtcpSocket, null);
    }

    private Socket? TryRebindRtcp()
    {
        var socket = new Socket(bindAddress.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.Bind(new IPEndPoint(bindAddress, LocalAddresses.RtcpPort));
            return socket;
        }
        catch (SocketException)
        {
            socket.Dispose();
            return null;
        }
    }

    private async ValueTask CloseRtcpAsync()
    {
        if (rtcpPath is not null)
        {
            await rtcpPath.DisposeAsync().ConfigureAwait(false);
            Volatile.Write(ref rtcpPath, null);
        }

        rtcpSocket?.Dispose();
        Volatile.Write(ref rtcpSocket, null);
    }

    private static (Socket Rtp, Socket Rtcp) BindEphemeralPair(IPAddress bind)
    {
        // The operating system picks the RTP port; an odd pick, or a taken port + 1, is retried.
        for (int attempt = 0; attempt < EphemeralPairAttempts; attempt++)
        {
            var rtp = new Socket(bind.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                rtp.Bind(new IPEndPoint(bind, 0));
                int port = ((IPEndPoint)rtp.LocalEndPoint!).Port;
                if ((port & 1) != 0 || port >= IPEndPoint.MaxPort)
                {
                    rtp.Dispose();
                    continue;
                }

                var rtcp = new Socket(bind.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                try
                {
                    rtcp.Bind(new IPEndPoint(bind, port + 1));
                    return (rtp, rtcp);
                }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
                {
                    rtcp.Dispose();
                    rtp.Dispose();
                }
            }
            catch
            {
                rtp.Dispose();
                throw;
            }
        }

        throw new IOException(string.Create(CultureInfo.InvariantCulture, $"No free even/odd UDP port pair was found on {bind}."));
    }

    private static IPAddress DiscoverLocalAddress(AddressFamily family)
    {
        // Connecting a UDP socket sends nothing; it only selects the interface that routes to the documentation
        // address (RFC 5737 / RFC 3849), which is the interface toward the internet.
        bool ipv6 = family == AddressFamily.InterNetworkV6;
        try
        {
            using var probe = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(new IPEndPoint(ipv6 ? IPAddress.Parse("2001:db8::1") : IPAddress.Parse("192.0.2.1"), 9));
            if (probe.LocalEndPoint is IPEndPoint { Address: { } address } && !IsWildcard(address))
            {
                return address;
            }
        }
        catch (SocketException)
        {
        }

        return ipv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
    }

    private static bool IsWildcard(IPAddress address) => address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);

    private readonly record struct SessionShape(bool Mux, bool Keyed, TimeSpan SendPacketTime, bool CanSend, bool CanReceive);
}
