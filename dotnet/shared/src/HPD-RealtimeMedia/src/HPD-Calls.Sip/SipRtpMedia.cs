#nullable enable

using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls.Rtp;
using HPD.Media.Congestion;
using HPD.Media.Rtp.Audio;
using HPD.Media.RtpTransport;
using HPD.Media.Srtp;
using HPD.Media.Transport;

namespace HPD.Calls.Sip;

/// <summary>Callbacks a <see cref="SipRtpMedia"/> passes to the RTP transports and audio pipelines it runs.</summary>
public sealed record SipRtpMediaHandlers
{
    /// <summary>Gets the callback for each completed received RFC 4733 event (see <see cref="AudioPipelineOptions.TelephoneEventReceived"/>).</summary>
    public Action<RtpTelephoneEventObservation>? TelephoneEventReceived { get; init; }

    /// <summary>Gets the callback for media timeouts and expired SRTP keys (see <see cref="RtpTransportOptions.Alert"/>).</summary>
    public Action<RtpTransportAlert>? Alert { get; init; }

    /// <summary>Gets the callback for changes of the remote address media is sent to (see <see cref="RtpTransportOptions.RemoteChanged"/>).</summary>
    public Action<RtpRemoteChange>? RemoteChanged { get; init; }

    /// <summary>
    /// Gets the call's timeline of what it receives (<see cref="AudioPipelineOptions.CaptureTimeline"/>), or null for none: the
    /// same one for every pipeline this session runs.
    /// </summary>
    public RtpCaptureTimeline? CaptureTimeline { get; init; }
}

/// <summary>
/// The RTP media of one SIP call: owns the UDP port pair (RTP on an even port, RTCP on the next one) and the
/// <see cref="RtpTransport"/> and <see cref="AudioPipeline"/> that run the media a <see cref="SipSdpNegotiator"/> negotiated,
/// and applies renegotiations (hold, resume, new remote address, new codecs, new SDES keys, rtcp-mux) to them.
/// </summary>
/// <remarks>
/// <para>
/// The transport runs with symmetric RTP latching when <see cref="SipMediaOptions.Latching"/> is set (the paths then
/// report every source), a separate RTCP path unless rtcp-mux was negotiated (the RTCP socket is closed as soon as
/// mux is in use), SDES keying (<see cref="RtpKeying.Sdes"/>) or plain RTP, and the media timeout; the pipeline runs with
/// the negotiated send packet time, idle fill, and DTMF settings.
/// </para>
/// <para>
/// <see cref="ApplyAsync"/> keeps the running transport and pipeline whenever it can: a new remote goes through
/// <see cref="RtpTransport.UpdateRemote"/>, new codecs or a narrower direction through <see cref="RtpTransport.Apply"/> and
/// <see cref="AudioPipeline.UpdateMediaMap"/>, and new keys through <see cref="RtpTransport.UpdateKeyingAsync"/>.
/// A change they cannot take in place (rtcp-mux on or off, plain RTP to SRTP or back, a new send packet time,
/// a send or receive direction the pipeline did not start with, a new sending codec) replaces both; the call
/// then reattaches its audio to the returned pipeline.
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
    private RtpTransport? transport;
    private AudioPipeline? pipeline;
    private IAudioFrameViewSink? inbound;
    private SipRtpMediaHandlers? handlers;
    private MediaShape shape;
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

    /// <summary>Gets the running audio pipeline, or null before <see cref="StartAsync"/> and after disposal.</summary>
    public AudioPipeline? Pipeline => Volatile.Read(ref pipeline);

    /// <summary>Gets the running RTP transport, or null before <see cref="StartAsync"/> and after disposal.</summary>
    public RtpTransport? Transport => Volatile.Read(ref transport);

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
    /// Starts the RTP transport and audio pipeline for the first negotiated media (the answer to the initial offer, or a provisional
    /// answer for early media).
    /// </summary>
    /// <param name="media">The negotiated media.</param>
    /// <param name="inbound">
    /// A sink for decoded inbound frames (see <see cref="AudioPipelineOptions.InboundAudioSink"/>), or null to read
    /// them from <see cref="AudioPipeline.InboundAudio"/>. It carries over to replacement pipelines.
    /// </param>
    /// <param name="handlers">The callbacks, or null for none. They carry over to replacements.</param>
    /// <param name="cancellationToken">A token that cancels starting.</param>
    /// <returns>The running pipeline; <see cref="Transport"/> is its transport.</returns>
    /// <exception cref="InvalidOperationException">The media is already started, or <paramref name="media"/> is a removed stream.</exception>
    /// <exception cref="ObjectDisposedException">The media is disposed.</exception>
    public async ValueTask<AudioPipeline> StartAsync(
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
            if (pipeline is not null)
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
            AudioPipeline started = await StartPipelineAsync(media, cancellationToken).ConfigureAwait(false);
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
    /// <param name="cancellationToken">A token that cancels applying new keys or starting a replacement transport and pipeline.</param>
    /// <returns>The running pipeline: the same one when it took the change in place, else its replacement.</returns>
    /// <exception cref="InvalidOperationException">The media is not started.</exception>
    /// <exception cref="ObjectDisposedException">The media is disposed.</exception>
    public async ValueTask<AudioPipeline> ApplyAsync(SipNegotiatedMedia updated, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updated);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            AudioPipeline running = pipeline ?? throw new InvalidOperationException("The media is not started; call StartAsync first.");
            RtpTransport carrying = transport!;
            SipNegotiatedMedia previous = applied!;
            if ((updated.Changes & SipMediaChange.Removed) != 0)
            {
                // The peer removed the stream (port 0): stop sending; the signaling decides whether the call ends.
                carrying.UpdateRemote(null, null);
                running.ResetInbound();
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
                    // Latching starts over, the reception statistics and the media timeout restart (RtpTransport.UpdateRemote), and the
                    // inbound stream and jitter buffer restart (AudioPipeline.ResetInbound).
                    carrying.UpdateRemote(updated.RemoteRtp, updated.RemoteRtcp);
                    running.ResetInbound();
                }

                // The pipeline takes the map first only because it can refuse it: a map that changes the sending codec is refused and
                // leaves the transport as it is (Apply throws on a new clock rate of a sender that sent), and a new transport and pipeline
                // follow. A digit in progress ends through the sender observer, whichever of the two hears a stop first.
                bool compatible = running.UpdateMediaMap(updated.MediaMap);
                if (compatible)
                {
                    carrying.Apply(CreateParameters(updated, carrying));
                }

                if (!compatible)
                {
                    // The sending payload type no longer carries the same codec: a new pipeline encodes the new one.
                    restart = true;
                }
                else if (updated.Srtp is { } material && !SipMediaComparison.SameMaterial(previous.Srtp, material))
                {
                    // RFC 4568 section 7.1.4: new keys from the next packet, the old ones accepted for a grace period.
                    await carrying.UpdateKeyingAsync(CreateKeying(material), cancellationToken).ConfigureAwait(false);
                }
            }

            if (restart)
            {
                await running.DisposeAsync().ConfigureAwait(false);
                await carrying.DisposeAsync().ConfigureAwait(false);
                Volatile.Write(ref pipeline, null);
                Volatile.Write(ref transport, null);
                rtpPath!.SetRemoteEndPoint(updated.RemoteRtp);
                await ConfigureRtcpAsync(updated).ConfigureAwait(false);
                running = await StartPipelineAsync(updated, cancellationToken).ConfigureAwait(false);
            }

            applied = updated;
            return running;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Disposes the pipeline and the transport (which sends RTCP BYE) and closes the sockets.</summary>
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
            if (Volatile.Read(ref pipeline) is { } running)
            {
                await running.DisposeAsync().ConfigureAwait(false);
                Volatile.Write(ref pipeline, null);
            }

            if (Volatile.Read(ref transport) is { } carrying)
            {
                await carrying.DisposeAsync().ConfigureAwait(false);
                Volatile.Write(ref transport, null);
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

    /// <summary>
    /// The congestion control of a SIP call's transport. Many SIP endpoints send no RTCP, which RFC 8083 section 4 lets a breaker stand aside from: it arms on the
    /// first report about our SSRC, not on the first media packet (design section 4.5; a documented deviation, section 13.1). SIP audio is unpaced and the
    /// negotiated media has no feedback extension, so the controller runs on report-derived loss only.
    /// </summary>
    internal static RtpCongestionOptions CongestionOptions { get; } = new()
    {
        CircuitBreaker = new RtpCircuitBreakerOptions { Arming = CircuitBreakerArming.FirstReport }
    };

    private ValueTask<AudioPipeline> StartPipelineAsync(SipNegotiatedMedia media, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RtpTransport created = RtpTransport.Create(new RtpTransportOptions
        {
            Path = rtpPath!,
            RtcpPath = rtcpPath,
            Keying = media.Srtp is { } material ? CreateKeying(material) : RtpKeying.None,
            Rtcp = new RtpRtcpOptions { Interval = options.RtcpInterval },
            Congestion = CongestionOptions,
            Latching = options.Latching,
            Inactivity = options.Inactivity,
            RemoteChanged = handlers?.RemoteChanged,
            Alert = handlers?.Alert,
            TimeProvider = options.TimeProvider
        });
        AudioPipeline started;
        try
        {
            RtpSender? sender = media.MediaMap.CanSend ? created.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio }) : null;
            RtpReceiver receiver = created.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
            created.Apply(media.MediaMap.CreateTransportParameters(sender, receiver, media.RtcpMux));
            started = AudioPipeline.Start(new AudioPipelineOptions
            {
                Sender = sender,
                Receivers = [receiver],
                MediaMap = media.MediaMap,
                Codecs = RtpAudioCodec.Combine(options.Codecs),
                Encoding = options.Encoding,
                InboundAudioSink = inbound,
                JitterBuffer = options.JitterBuffer,
                Scheduling = options.Scheduling,
                Dtmf = options.Dtmf,
                SendPacketTime = media.SendPacketTime,
                IdleFill = options.IdleFill,
                TelephoneEventReceived = handlers?.TelephoneEventReceived,
                CaptureTimeline = handlers?.CaptureTimeline,
                TimeProvider = options.TimeProvider
            });
        }
        catch
        {
            _ = created.DisposeAsync().AsTask();
            throw;
        }

        shape = new MediaShape(
            Mux: rtcpPath is null,
            Keyed: media.Srtp is not null,
            SendPacketTime: media.SendPacketTime,
            CanSend: media.MediaMap.CanSend,
            CanReceive: media.MediaMap.CanReceive);
        Volatile.Write(ref transport, created);
        Volatile.Write(ref pipeline, started);
        return ValueTask.FromResult(started);
    }

    /// <summary>SDES keying with the audio replay window (RFC 3711 section 3.3.2: 64 packets).</summary>
    private static RtpKeying CreateKeying(SrtpProtectionMaterial material) =>
        RtpKeying.Sdes(material, new SrtpPacketProtectionOptions { ReplayWindowSize = 64 });

    private static RtpTransportParameters CreateParameters(SipNegotiatedMedia media, RtpTransport carrying) =>
        media.MediaMap.CreateTransportParameters(carrying.Senders.Count > 0 ? carrying.Senders[0] : null, carrying.Receivers[0], media.RtcpMux);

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

    private readonly record struct MediaShape(bool Mux, bool Keyed, TimeSpan SendPacketTime, bool CanSend, bool CanReceive);
}
