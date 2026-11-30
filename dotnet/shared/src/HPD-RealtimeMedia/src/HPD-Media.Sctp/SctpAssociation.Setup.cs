#nullable enable

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace HPD.Media.Sctp;

public sealed partial class SctpAssociation
{
    private const int MaxReportedText = 256;
    private static readonly TimeSpan TimerTolerance = TimeSpan.FromMilliseconds(15);

    private long t1Deadline;
    private long t2Deadline;
    private int t2Retransmissions;
    private bool cookieAckPending;
    private bool shutdownChunkPending;
    private bool shutdownAckPending;

    /// <summary>Processes one SCTP packet from the peer (the plaintext of one DTLS record).</summary>
    internal void HandlePacket(ReadOnlySpan<byte> packet)
    {
        lock (gate)
        {
            if (state == SctpAssociationState.Closed || (state == SctpAssociationState.New && !passive))
            {
                return;
            }

            long now = time.GetTimestamp();
            if (!SctpCommonHeader.TryRead(packet, out SctpCommonHeader header) ||
                header.DestinationPort != options.LocalPort ||
                header.SourcePort != remotePort ||
                !SctpCrc32c.Verify(packet))
            {
                malformedSinceLog++;
                FlushTelemetry(now, force: false);
                return;
            }

            dataInPacket = false;
            ProcessChunks(packet, header);
            if (state != SctpAssociationState.Closed)
            {
                AfterPacketLocked();
                Flush();
            }

            FlushTelemetry(now, force: false);
        }
    }

    private void ProcessChunks(ReadOnlySpan<byte> packet, in SctpCommonHeader header)
    {
        var reader = new SctpChunkReader(packet);
        bool first = true;
        while (state != SctpAssociationState.Closed && reader.TryRead(out SctpChunk chunk))
        {
            switch ((SctpChunkType)chunk.Type)
            {
                case SctpChunkType.Init:
                    // RFC 9260 section 8.5.1: INIT has verification tag 0 and travels alone.
                    if (!first || header.VerificationTag != 0 || reader.TryRead(out _))
                    {
                        malformedSinceLog++;
                        return;
                    }

                    OnInit(chunk.Value);
                    return;
                case SctpChunkType.CookieEcho:
                    if (!OnCookieEcho(header.VerificationTag, chunk.Value))
                    {
                        return;
                    }

                    break;
                case SctpChunkType.Abort:
                case SctpChunkType.ShutdownComplete:
                    {
                        // The T bit says the sender reflected our tag (it has no TCB): the tag is the peer's own then.
                        bool reflected = (chunk.Flags & 1) != 0;
                        uint expected = reflected ? peerTag : localTag;
                        if (expected == 0 || header.VerificationTag != expected)
                        {
                            malformedSinceLog++;
                            return;
                        }

                        if (chunk.Type == (byte)SctpChunkType.Abort)
                        {
                            OnAbort(chunk.Value);
                            return;
                        }

                        OnShutdownComplete();
                        return;
                    }

                default:
                    if (localTag == 0 || header.VerificationTag != localTag)
                    {
                        malformedSinceLog++;
                        return;
                    }

                    if (!ProcessChunk(chunk))
                    {
                        return;
                    }

                    break;
            }

            first = false;
        }

        if (reader.IsMalformed)
        {
            malformedSinceLog++;
        }
    }

    /// <summary>Processes one chunk whose packet carried this side's tag; false stops processing the packet.</summary>
    private bool ProcessChunk(in SctpChunk chunk)
    {
        switch ((SctpChunkType)chunk.Type)
        {
            case SctpChunkType.Data:
                if (!DataChunkView.TryParse(chunk.Flags, chunk.Value, out DataChunkView data))
                {
                    malformedSinceLog++;
                    return false;
                }

                if (IsEstablishedLike(state) || state == SctpAssociationState.ShutdownAckSent)
                {
                    OnData(data);
                }

                return true;
            case SctpChunkType.InitAck:
                OnInitAck(chunk.Value);
                return true;
            case SctpChunkType.Sack:
                if (!SackChunkView.TryParse(chunk.Value, out SackChunkView sack))
                {
                    malformedSinceLog++;
                    return false;
                }

                if (IsEstablishedLike(state) || state == SctpAssociationState.ShutdownAckSent)
                {
                    OnSack(sack);
                }

                return true;
            case SctpChunkType.Heartbeat:
                OnHeartbeat(chunk.Value);
                return true;
            case SctpChunkType.HeartbeatAck:
                // This side sends no heartbeats; an unsolicited acknowledgement is ignored.
                return true;
            case SctpChunkType.Shutdown:
                if (chunk.Value.Length < 4)
                {
                    malformedSinceLog++;
                    return false;
                }

                OnShutdown(BinaryPrimitives.ReadUInt32BigEndian(chunk.Value));
                return true;
            case SctpChunkType.ShutdownAck:
                OnShutdownAck();
                return false;
            case SctpChunkType.Error:
                OnError(chunk.Value);
                return true;
            case SctpChunkType.CookieAck:
                OnCookieAck();
                return true;
            case SctpChunkType.ReConfig:
                if (IsEstablishedLike(state))
                {
                    OnReconfig(chunk.Value);
                }

                return true;
            case SctpChunkType.ForwardTsn:
                if (!ForwardTsnChunkView.TryParse(chunk.Value, out ForwardTsnChunkView forward))
                {
                    malformedSinceLog++;
                    return false;
                }

                if (IsEstablishedLike(state))
                {
                    OnForwardTsn(forward);
                }

                return true;
            default:
                // RFC 9260 section 3.2: the two high bits of an unknown type say whether to go on and whether to report.
                int action = chunk.Type >> 6;
                if (action is 1 or 3)
                {
                    QueueError(SctpErrorCause.UnrecognizedChunkType, chunk.Whole);
                }

                return action >= 2;
        }
    }

    // ---- setup ----

    private static uint RandomTag()
    {
        Span<byte> bytes = stackalloc byte[4];
        while (true)
        {
            RandomNumberGenerator.Fill(bytes);
            uint value = BinaryPrimitives.ReadUInt32BigEndian(bytes);
            if (value != 0)
            {
                return value;
            }
        }
    }

    private void ConnectLocked()
    {
        localTag = RandomTag();
        localInitialTsn = RandomTag();
        InitializeSenderLocked(localInitialTsn);
        state = SctpAssociationState.CookieWait;
        initRetransmissions = 0;
        t1Interval = options.RtoInitial;
        SendInit();
        ArmT1();
    }

    private void SendInit()
    {
        int valueLength = InitChunkWriter.ValueLength(0, 0, cookiePreservativeMs > 0);
        var writer = new SctpPacketWriter(packetBuffer, options.LocalPort, remotePort, 0);
        if (writer.TryBeginChunk(SctpChunkType.Init, 0, valueLength, out Span<byte> value))
        {
            InitChunkWriter.Write(value, localTag, (uint)options.ReceiveBufferSize, LocalStreamCount, LocalStreamCount, localInitialTsn, [], [], cookiePreservativeMs);
            SendPacket(packetBuffer.AsSpan(0, writer.Finish()));
        }
    }

    private void SendCookieEcho()
    {
        var writer = new SctpPacketWriter(packetBuffer, options.LocalPort, remotePort, peerTag);
        if (cookieToEcho is not null && writer.TryBeginChunk(SctpChunkType.CookieEcho, 0, cookieToEcho.Length, out Span<byte> value))
        {
            cookieToEcho.CopyTo(value);
            SendPacket(packetBuffer.AsSpan(0, writer.Finish()));
        }
    }

    private void ArmT1()
    {
        t1Deadline = time.GetTimestamp() + Ticks.From(time, t1Interval);
        ArmTimer(t1Timer, t1Interval);
    }

    /// <summary>
    /// Whether a timer's deadline has come. A callback that is stale (the timer was re-armed later) re-arms for the rest and
    /// is ignored; a stopped timer's late callback is ignored.
    /// </summary>
    private bool IsDue(ref long deadline, ITimer timer)
    {
        if (deadline == 0)
        {
            return false;
        }

        long remaining = deadline - time.GetTimestamp();
        if (remaining > Ticks.From(time, TimerTolerance))
        {
            ArmTimer(timer, Ticks.ToSpan(time, remaining));
            return false;
        }

        deadline = 0;
        return true;
    }

    private void OnT1Timer()
    {
        lock (gate)
        {
            if (!IsDue(ref t1Deadline, t1Timer) || state is not (SctpAssociationState.CookieWait or SctpAssociationState.CookieEchoed))
            {
                return;
            }

            if (++initRetransmissions > options.MaxInitRetransmissions)
            {
                string reason = state == SctpAssociationState.CookieWait
                    ? "the peer did not answer INIT"
                    : "the peer did not answer COOKIE ECHO";
                SctpLog.SetupFailed(logger, reason);
                CloseLocked(reason, failed: true);
                return;
            }

            t1Interval = TimeSpan.FromTicks(Math.Min(t1Interval.Ticks * 2, options.RtoMax.Ticks));
            if (state == SctpAssociationState.CookieWait)
            {
                SendInit();
            }
            else
            {
                SendCookieEcho();
            }

            ArmT1();
        }
    }

    private void OnInit(ReadOnlySpan<byte> value)
    {
        if (!InitChunkView.TryParse(value, out InitChunkView init) || init.InitiateTag == 0)
        {
            // RFC 9260 section 5.1: an INIT with initiate tag 0 is silently discarded.
            malformedSinceLog++;
            return;
        }

        if (init.OutboundStreams == 0 || init.InboundStreams == 0)
        {
            SendAbortTo(init.InitiateTag, SctpErrorCause.InvalidMandatoryParameter, []);
            return;
        }

        uint tag;
        uint initialTsn;
        uint tieLocal = 0;
        uint tiePeer = 0;
        switch (state)
        {
            case SctpAssociationState.New:
                tag = RandomTag();
                initialTsn = RandomTag();
                break;
            case SctpAssociationState.CookieWait:
            case SctpAssociationState.CookieEchoed:
                // RFC 9260 section 5.2.1: an initiation collision is answered with the original INIT's parameters.
                collision = true;
                tag = localTag;
                initialTsn = localInitialTsn;
                if (state == SctpAssociationState.CookieEchoed)
                {
                    localTieTag = localTag;
                    peerTieTag = peerTag;
                    tieLocal = localTag;
                    tiePeer = peerTag;
                }

                break;
            case SctpAssociationState.ShutdownAckSent:
                // RFC 9260 section 9.2: retransmit SHUTDOWN ACK instead.
                shutdownAckPending = true;
                return;
            default:
                // RFC 9260 section 5.2.2: a new tag, with the current tags as tie-tags in the cookie.
                tag = RandomTag();
                initialTsn = RandomTag();
                localTieTag = localTag;
                peerTieTag = peerTag;
                tieLocal = localTag;
                tiePeer = peerTag;
                break;
        }

        uint lifespanMs = (uint)Math.Min(uint.MaxValue, options.CookieLifetime.TotalMilliseconds + Math.Min(init.CookiePreservativeMs, (uint)options.CookieLifetime.TotalMilliseconds));
        var cookie = new SctpStateCookie
        {
            CreatedAtMs = time.GetUtcNow().ToUnixTimeMilliseconds(),
            LifespanMs = lifespanMs,
            LocalTag = tag,
            PeerTag = init.InitiateTag,
            LocalInitialTsn = initialTsn,
            PeerInitialTsn = init.InitialTsn,
            PeerReceiverWindow = init.AdvertisedReceiverWindow,
            PeerOutboundStreams = init.OutboundStreams,
            PeerInboundStreams = init.InboundStreams,
            PeerSupportsForwardTsn = init.SupportsForwardTsn,
            PeerSupportsReconfig = init.SupportsReconfig,
            LocalTieTag = tieLocal,
            PeerTieTag = tiePeer,
            LocalOutboundStreams = LocalStreamCount,
            LocalInboundStreams = LocalStreamCount
        };
        Span<byte> cookieBytes = stackalloc byte[SctpStateCookie.Length];
        cookie.Write(cookieBytes, cookieKey);

        // Unrecognized parameters to report (RFC 9260 section 3.2.1), wrapped in Unrecognized Parameter parameters.
        Span<byte> unrecognized = stackalloc byte[512];
        int unrecognizedLength = CollectUnrecognized(init.Parameters, unrecognized);

        int valueLength = InitChunkWriter.ValueLength(SctpStateCookie.Length, unrecognizedLength, false);
        var writer = new SctpPacketWriter(packetBuffer, options.LocalPort, remotePort, init.InitiateTag);
        if (writer.TryBeginChunk(SctpChunkType.InitAck, 0, valueLength, out Span<byte> chunk))
        {
            InitChunkWriter.Write(chunk, tag, (uint)options.ReceiveBufferSize, LocalStreamCount, LocalStreamCount, initialTsn, cookieBytes, unrecognized[..unrecognizedLength], 0);
            SendPacket(packetBuffer.AsSpan(0, writer.Finish()));
        }
    }

    private static int CollectUnrecognized(ReadOnlySpan<byte> parameters, Span<byte> destination)
    {
        int written = 0;
        var reader = new SctpTlvReader(parameters);
        while (reader.TryRead(out ushort type, out _, out ReadOnlySpan<byte> whole))
        {
            if (InitChunkView.IsRecognized(type))
            {
                continue;
            }

            int action = type >> 14;
            if (action is 1 or 3)
            {
                int length = 4 + whole.Length;
                int padded = SctpPacketWriter.Padded(length);
                if (written + padded <= destination.Length)
                {
                    Span<byte> target = destination.Slice(written, padded);
                    BinaryPrimitives.WriteUInt16BigEndian(target, SctpParameterType.UnrecognizedParameter);
                    BinaryPrimitives.WriteUInt16BigEndian(target[2..], (ushort)length);
                    whole.CopyTo(target[4..]);
                    target[length..].Clear();
                    written += padded;
                }
            }

            if (action is 0 or 1)
            {
                break;
            }
        }

        return written;
    }

    private void OnInitAck(ReadOnlySpan<byte> value)
    {
        if (state != SctpAssociationState.CookieWait)
        {
            // RFC 9260 section 5.2.3: an INIT ACK outside COOKIE-WAIT is discarded.
            return;
        }

        if (!InitChunkView.TryParse(value, out InitChunkView ack) || ack.InitiateTag == 0)
        {
            malformedSinceLog++;
            return;
        }

        if (ack.StateCookie.IsEmpty)
        {
            peerTag = ack.InitiateTag;
            SctpLog.SetupFailed(logger, "the INIT ACK has no state cookie");
            SendAbortTo(peerTag, SctpErrorCause.MissingMandatoryParameter, [0, 0, 0, 1, 0, 7]);
            CloseLocked("the peer's INIT ACK has no state cookie", failed: true);
            return;
        }

        AdoptPeerLocked(ack.InitiateTag, ack.InitialTsn, ack.AdvertisedReceiverWindow, ack.InboundStreams, ack.SupportsForwardTsn, ack.SupportsReconfig);
        cookieToEcho = ack.StateCookie.ToArray();
        state = SctpAssociationState.CookieEchoed;
        initRetransmissions = 0;
        t1Interval = options.RtoInitial;
        SendCookieEcho();
        ArmT1();
        Span<byte> unrecognized = stackalloc byte[512];
        int length = CollectUnrecognizedBare(ack.Parameters, unrecognized);
        if (length > 0)
        {
            QueueError(SctpErrorCause.UnrecognizedParameters, unrecognized[..length]);
        }
    }

    /// <summary>The unrecognized parameters of an INIT ACK to report in an ERROR chunk (the parameters themselves).</summary>
    private static int CollectUnrecognizedBare(ReadOnlySpan<byte> parameters, Span<byte> destination)
    {
        int written = 0;
        var reader = new SctpTlvReader(parameters);
        while (reader.TryRead(out ushort type, out _, out ReadOnlySpan<byte> whole))
        {
            if (InitChunkView.IsRecognized(type))
            {
                continue;
            }

            int action = type >> 14;
            int padded = SctpPacketWriter.Padded(whole.Length);
            if (action is 1 or 3 && written + padded <= destination.Length)
            {
                whole.CopyTo(destination[written..]);
                destination.Slice(written + whole.Length, padded - whole.Length).Clear();
                written += padded;
            }

            if (action is 0 or 1)
            {
                break;
            }
        }

        return written;
    }

    /// <summary>Takes the peer's initiation parameters; the receive side starts at its initial TSN.</summary>
    private void AdoptPeerLocked(uint tag, uint initialTsn, uint receiverWindow, ushort inboundStreams, bool forwardTsn, bool reconfig)
    {
        peerTag = tag;
        peerRwnd = receiverWindow;
        ssthresh = receiverWindow;
        peerInboundStreams = inboundStreams;
        peerForwardTsn = forwardTsn;
        peerReconfig = reconfig;
        InitializeReceiverLocked(initialTsn);
    }

    /// <summary>Handles COOKIE ECHO (RFC 9260 sections 5.1.5 and 5.2.4); false discards the rest of the packet.</summary>
    private bool OnCookieEcho(uint verificationTag, ReadOnlySpan<byte> value)
    {
        if (!SctpStateCookie.TryRead(value, cookieKey, out SctpStateCookie cookie) || verificationTag != cookie.LocalTag)
        {
            malformedSinceLog++;
            return false;
        }

        long ageMs = time.GetUtcNow().ToUnixTimeMilliseconds() - cookie.CreatedAtMs;
        bool stale = ageMs > cookie.LifespanMs || ageMs < -cookie.LifespanMs;
        if (state == SctpAssociationState.New)
        {
            if (stale)
            {
                SendStaleCookie(cookie, ageMs);
                return false;
            }

            EstablishFromCookieLocked(cookie);
            return true;
        }

        bool localMatch = cookie.LocalTag == localTag;
        bool peerMatch = peerTag != 0 && cookie.PeerTag == peerTag;
        if (stale && !(localMatch && peerMatch))
        {
            SendStaleCookie(cookie, ageMs);
            return false;
        }

        if (!localMatch && !peerMatch && cookie.LocalTieTag == localTag && cookie.PeerTieTag == peerTag)
        {
            // (A) The peer restarted.
            if (state == SctpAssociationState.ShutdownAckSent)
            {
                shutdownAckPending = true;
                QueueError(SctpErrorCause.CookieWhileShuttingDown, []);
                return false;
            }

            RestartFromCookieLocked(cookie);
            return true;
        }

        if (localMatch && !peerMatch)
        {
            // (B) Both sides initiated; the peer's tag comes from the cookie.
            collision = true;
            AdoptPeerLocked(cookie.PeerTag, cookie.PeerInitialTsn, cookie.PeerReceiverWindow, cookie.PeerInboundStreams, cookie.PeerSupportsForwardTsn, cookie.PeerSupportsReconfig);
            cookieAckPending = true;
            if (state is SctpAssociationState.CookieWait or SctpAssociationState.CookieEchoed)
            {
                OnEstablishedLocked();
            }

            return true;
        }

        if (!localMatch && peerMatch && cookie.LocalTieTag == 0 && cookie.PeerTieTag == 0)
        {
            // (C) A late cookie of ours: discarded.
            return false;
        }

        if (localMatch && peerMatch)
        {
            // (D) A duplicate, or the peer's half of a collision.
            cookieAckPending = true;
            if (state is SctpAssociationState.CookieWait or SctpAssociationState.CookieEchoed)
            {
                OnEstablishedLocked();
            }

            return true;
        }

        return false;
    }

    private void SendStaleCookie(in SctpStateCookie cookie, long ageMs)
    {
        // The measure of staleness, in microseconds, is how long past its lifespan the cookie is.
        Span<byte> staleness = stackalloc byte[4];
        long pastMs = Math.Max(1, ageMs - cookie.LifespanMs);
        BinaryPrimitives.WriteUInt32BigEndian(staleness, (uint)Math.Min(uint.MaxValue, pastMs * 1000));
        var writer = new SctpPacketWriter(packetBuffer, options.LocalPort, remotePort, cookie.PeerTag);
        if (writer.TryWriteCause(SctpChunkType.Error, 0, SctpErrorCause.StaleCookie, staleness))
        {
            SendPacket(packetBuffer.AsSpan(0, writer.Finish()));
        }
    }

    private void EstablishFromCookieLocked(in SctpStateCookie cookie)
    {
        localTag = cookie.LocalTag;
        localInitialTsn = cookie.LocalInitialTsn;
        InitializeSenderLocked(localInitialTsn);
        AdoptPeerLocked(cookie.PeerTag, cookie.PeerInitialTsn, cookie.PeerReceiverWindow, cookie.PeerInboundStreams, cookie.PeerSupportsForwardTsn, cookie.PeerSupportsReconfig);
        cookieAckPending = true;
        OnEstablishedLocked();
    }

    private void RestartFromCookieLocked(in SctpStateCookie cookie)
    {
        SctpLog.Restarted(logger);
        localTag = cookie.LocalTag;
        localInitialTsn = cookie.LocalInitialTsn;
        RestartSenderLocked(localInitialTsn);
        ReleaseReceiveState();
        AdoptPeerLocked(cookie.PeerTag, cookie.PeerInitialTsn, cookie.PeerReceiverWindow, cookie.PeerInboundStreams, cookie.PeerSupportsForwardTsn, cookie.PeerSupportsReconfig);
        ResetCongestionLocked();
        ssthresh = cookie.PeerReceiverWindow;
        StopTimer(t2Timer);
        t2Deadline = 0;
        cookieAckPending = true;
        OnEstablishedLocked();
    }

    private void OnCookieAck()
    {
        if (state == SctpAssociationState.CookieEchoed)
        {
            OnEstablishedLocked();
        }
    }

    private void OnEstablishedLocked()
    {
        StopTimer(t1Timer);
        t1Deadline = 0;
        cookieToEcho = null;
        cookiePreservativeMs = 0;
        bool first = state != SctpAssociationState.Established;
        state = SctpAssociationState.Established;
        if (first)
        {
            SctpLog.Established(logger, collision, peerForwardTsn, peerReconfig, packetSize);
        }

        foreach (DataChannel channel in channels.Values)
        {
            if (channel.State == DataChannelState.Connecting)
            {
                OpenChannelLocked(channel);
            }
        }

        establishedSignal.TrySetResult();
    }

    // ---- abort, error, heartbeat ----

    private void OnAbort(ReadOnlySpan<byte> causes)
    {
        string cause = DescribeCauses(causes);
        if (state is SctpAssociationState.CookieWait or SctpAssociationState.CookieEchoed)
        {
            SctpLog.SetupFailed(logger, "the peer aborted: " + cause);
        }
        else
        {
            SctpLog.AbortedByPeer(logger, cause);
        }

        CloseLocked("the peer aborted the association: " + cause, failed: true);
    }

    /// <summary>Aborts: an ABORT with a user-initiated cause carrying the reason, then closed.</summary>
    private void AbortLocked(string reason, bool sendAbort)
    {
        if (state == SctpAssociationState.Closed)
        {
            return;
        }

        if (sendAbort && peerTag != 0)
        {
            Span<byte> text = stackalloc byte[MaxReportedText];
            int length = Encoding.UTF8.GetBytes(reason.AsSpan(0, Math.Min(reason.Length, MaxReportedText / 4)), text);
            SendAbortTo(peerTag, SctpErrorCause.UserInitiatedAbort, text[..length]);
        }

        SctpLog.Aborted(logger, reason);
        CloseLocked(reason, failed: true);
    }

    /// <summary>Aborts for a protocol error with the given cause.</summary>
    private void AbortWithCauseLocked(ushort cause, ReadOnlySpan<byte> info, string reason)
    {
        if (peerTag != 0)
        {
            SendAbortTo(peerTag, cause, info);
        }

        SctpLog.Aborted(logger, reason);
        CloseLocked(reason, failed: true);
    }

    private void SendAbortTo(uint tag, ushort cause, ReadOnlySpan<byte> info)
    {
        var writer = new SctpPacketWriter(packetBuffer, options.LocalPort, remotePort, tag);
        if (writer.TryWriteCause(SctpChunkType.Abort, 0, cause, info))
        {
            SendPacket(packetBuffer.AsSpan(0, writer.Finish()));
        }
    }

    private void QueueError(ushort cause, ReadOnlySpan<byte> info)
    {
        int causeLength = 4 + info.Length;
        int chunkLength = 4 + SctpPacketWriter.Padded(causeLength);
        if (chunkLength > packetSize - SctpCommonHeader.Length)
        {
            return;
        }

        Span<byte> chunk = stackalloc byte[chunkLength];
        chunk.Clear();
        chunk[0] = (byte)SctpChunkType.Error;
        BinaryPrimitives.WriteUInt16BigEndian(chunk[2..], (ushort)chunkLength);
        BinaryPrimitives.WriteUInt16BigEndian(chunk[4..], cause);
        BinaryPrimitives.WriteUInt16BigEndian(chunk[6..], (ushort)causeLength);
        info.CopyTo(chunk[8..]);
        _ = control.TryAdd(chunk);
    }

    private void OnError(ReadOnlySpan<byte> causes)
    {
        var reader = new SctpTlvReader(causes);
        while (reader.TryRead(out ushort cause, out ReadOnlySpan<byte> info, out _))
        {
            switch (cause)
            {
                case SctpErrorCause.StaleCookie when state == SctpAssociationState.CookieEchoed && info.Length >= 4:
                    {
                        // RFC 9260 section 5.2.6: try again with a Cookie Preservative asking for a longer lifespan.
                        uint staleness = BinaryPrimitives.ReadUInt32BigEndian(info);
                        SctpLog.StaleCookie(logger, staleness);
                        if (++initRetransmissions > options.MaxInitRetransmissions)
                        {
                            SctpLog.SetupFailed(logger, "every state cookie went stale");
                            CloseLocked("every state cookie went stale", failed: true);
                            return;
                        }

                        cookiePreservativeMs = (uint)Math.Min(uint.MaxValue, (staleness / 1000UL * 2) + 1000);
                        state = SctpAssociationState.CookieWait;
                        cookieToEcho = null;
                        SendInit();
                        ArmT1();
                        break;
                    }

                case SctpErrorCause.UnrecognizedChunkType when info.Length >= 1:
                    peerReconfig &= info[0] != (byte)SctpChunkType.ReConfig;
                    peerForwardTsn &= info[0] != (byte)SctpChunkType.ForwardTsn;
                    SctpLog.PeerError(logger, SctpErrorCause.Name(cause) + " " + info[0].ToString(System.Globalization.CultureInfo.InvariantCulture));
                    break;
                default:
                    SctpLog.PeerError(logger, SctpErrorCause.Name(cause));
                    break;
            }
        }
    }

    private void OnHeartbeat(ReadOnlySpan<byte> value)
    {
        // This side sends no heartbeats but answers the peer's (RFC 9260 section 8.3), echoing the information.
        int chunkLength = 4 + value.Length;
        if (chunkLength > packetSize - SctpCommonHeader.Length)
        {
            return;
        }

        Span<byte> chunk = stackalloc byte[chunkLength];
        chunk[0] = (byte)SctpChunkType.HeartbeatAck;
        chunk[1] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(chunk[2..], (ushort)chunkLength);
        value.CopyTo(chunk[4..]);
        _ = control.TryAdd(chunk);
    }

    private static string DescribeCauses(ReadOnlySpan<byte> causes)
    {
        var reader = new SctpTlvReader(causes);
        if (!reader.TryRead(out ushort cause, out ReadOnlySpan<byte> info, out _))
        {
            return "no cause given";
        }

        string name = SctpErrorCause.Name(cause);
        if (cause == SctpErrorCause.UserInitiatedAbort && !info.IsEmpty)
        {
            // The peer's reason is text it chose; it is shown bounded and with control characters replaced.
            string text = Encoding.UTF8.GetString(info[..Math.Min(info.Length, MaxReportedText)]);
            var builder = new StringBuilder(text.Length);
            foreach (char c in text)
            {
                builder.Append(char.IsControl(c) ? ' ' : c);
            }

            return name + " (" + builder.ToString().Trim() + ")";
        }

        return name;
    }

    // ---- shutdown ----

    private void BeginShutdownLocked()
    {
        switch (state)
        {
            case SctpAssociationState.New:
                CloseLocked("the association was shut down before it started", failed: false);
                break;
            case SctpAssociationState.CookieWait:
            case SctpAssociationState.CookieEchoed:
                AbortLocked("the association was shut down before it was established", sendAbort: true);
                break;
            case SctpAssociationState.Established:
                state = SctpAssociationState.ShutdownPending;
                CheckShutdownProgressLocked();
                break;
        }
    }

    /// <summary>Moves a pending or received shutdown on once every queued message is sent and acknowledged.</summary>
    private void CheckShutdownProgressLocked()
    {
        if (state is not (SctpAssociationState.ShutdownPending or SctpAssociationState.ShutdownReceived) || !AllDataAcknowledged)
        {
            return;
        }

        StopTimer(t3Timer);
        t3Deadline = 0;
        t2Retransmissions = 0;
        if (state == SctpAssociationState.ShutdownPending)
        {
            state = SctpAssociationState.ShutdownSent;
            shutdownChunkPending = true;
        }
        else
        {
            state = SctpAssociationState.ShutdownAckSent;
            shutdownAckPending = true;
        }

        ArmT2();
    }

    private void ArmT2()
    {
        t2Deadline = time.GetTimestamp() + Ticks.From(time, rto);
        ArmTimer(t2Timer, rto);
    }

    private void OnShutdown(uint cumulativeTsnAck)
    {
        if (!IsEstablishedLike(state))
        {
            return;
        }

        ProcessCumulativeAckLocked(cumulativeTsnAck);
        if (state == SctpAssociationState.Closed)
        {
            return;
        }

        switch (state)
        {
            case SctpAssociationState.Established:
            case SctpAssociationState.ShutdownPending:
                state = SctpAssociationState.ShutdownReceived;
                CheckShutdownProgressLocked();
                break;
            case SctpAssociationState.ShutdownSent:
                // Both sides shut down at once: acknowledge.
                state = SctpAssociationState.ShutdownAckSent;
                shutdownAckPending = true;
                t2Retransmissions = 0;
                ArmT2();
                break;
            case SctpAssociationState.ShutdownReceived:
                CheckShutdownProgressLocked();
                break;
        }
    }

    private void OnShutdownAck()
    {
        if (state is not (SctpAssociationState.ShutdownSent or SctpAssociationState.ShutdownAckSent))
        {
            return;
        }

        var writer = new SctpPacketWriter(packetBuffer, options.LocalPort, remotePort, peerTag);
        if (writer.TryWriteEmpty(SctpChunkType.ShutdownComplete))
        {
            SendPacket(packetBuffer.AsSpan(0, writer.Finish()));
        }

        SctpLog.ShutDown(logger);
        CloseLocked("the association shut down", failed: false);
    }

    private void OnShutdownComplete()
    {
        if (state == SctpAssociationState.ShutdownAckSent)
        {
            SctpLog.ShutDown(logger);
            CloseLocked("the association shut down", failed: false);
        }
    }

    private void OnT2Timer()
    {
        lock (gate)
        {
            if (!IsDue(ref t2Deadline, t2Timer) || state is not (SctpAssociationState.ShutdownSent or SctpAssociationState.ShutdownAckSent))
            {
                return;
            }

            if (++t2Retransmissions > options.MaxRetransmissions)
            {
                AbortLocked("the peer did not complete the shutdown", sendAbort: true);
                return;
            }

            rto = TimeSpan.FromTicks(Math.Min(rto.Ticks * 2, options.RtoMax.Ticks));
            if (state == SctpAssociationState.ShutdownSent)
            {
                shutdownChunkPending = true;
            }
            else
            {
                shutdownAckPending = true;
            }

            ArmT2();
            Flush();
        }
    }
}
