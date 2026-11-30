#nullable enable

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Transport;
using Microsoft.Extensions.Logging;

namespace HPD.Audio.Rtp;

public sealed partial class RtpAudioSession
{
    // A few remote SSRCs are remembered, so a stream that pauses for another and comes back keeps its
    // SRTP context; forged SSRCs never get in, because a source is kept only once a packet authenticates.
    private const int MaxInboundSources = 4;
    private const int MaxDecodersPerSource = 3;

    private readonly InboundSource?[] sources = new InboundSource?[MaxInboundSources];
    private readonly byte[] graceScratch = new byte[ReceiveBufferBytes];
    private InboundSource? probe;
    private InboundSource? currentSource;
    private DecoderEntry? playoutEntry;
    private IPacketProtectorFactory? previousProtectors;
    private long rekeyDeadline;
    private RtpJitterBuffer? jitterBuffer;
    private PeriodicTimer? playoutTimer;
    private Task playoutLoop = Task.CompletedTask;
    private long countedBufferDrops;
    private bool pendingDiscontinuity;
    private byte[] comfortNoiseScratch = [];

    private ITimer? inactivityTimer;
    private long lastRtpArrival;
    private bool waitingForFirstPacket = true;
    private bool inactivitySuspended;
    private bool inactivityAlerted;

    /// <summary>
    /// Handles one inbound RTP or multiplexed RTCP datagram: RTCP to the RTCP state; RTP unprotected once by its
    /// SSRC's context, checked by latching, then classified and routed by payload type.
    /// </summary>
    private void HandleMediaLocked(byte[] datagram, int length, IPEndPoint? source)
    {
        if (length < 12 || disposing)
        {
            return;
        }

        // RFC 5761 section 4: with rtcp-mux, payload types 64-95 in the second byte are RTCP. They are
        // RTCP even when mux was not negotiated: a peer that sends them on this path means RTCP.
        int marker = datagram[1] & 0x7F;
        if (marker is >= 64 and <= 95)
        {
            RtcpReceiveStatus rtcpStatus = rtcp?.HandleSrtcp(datagram, length) ?? RtcpReceiveStatus.Rejected;
            if (rtcpStatus == RtcpReceiveStatus.Accepted)
            {
                Interlocked.Increment(ref receivedRtcpPackets);
            }
            else if (rtcpStatus == RtcpReceiveStatus.KeyExpired)
            {
                RaiseKeyExpired();
            }

            return;
        }

        if ((datagram[0] >> 6) != 2 || protectors is null)
        {
            Interlocked.Increment(ref droppedRtpPackets);
            return;
        }

        long now = time.GetTimestamp();
        uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(datagram.AsSpan(8, 4));
        InboundSource? stream = FindSource(ssrc);
        bool known = stream is not null;
        stream ??= PrepareProbe(ssrc, now);

        PacketProtectionStatus protection = UnprotectLocked(stream, datagram, length, now, out int clearLength);
        RtpPacketView view = default;
        bool parsed = protection == PacketProtectionStatus.Success &&
            RtpPacketReader.TryParse(datagram.AsSpan(0, clearLength), out view) == RtpPacketStatus.Success;
        if (!parsed)
        {
            Interlocked.Increment(ref droppedRtpPackets);
            if (protection == PacketProtectionStatus.KeyExpired)
            {
                RaiseKeyExpired();
            }

            ushort rejectedSequence = BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(2, 2));
            ObserveLatchLocked(source, valid: false, ssrc, rejectedSequence, now);
            return;
        }

        RtpHeader header = view.Header;
        ReadOnlySpan<byte> payload = view.Payload;
        RtpAudioMediaMap map = mediaMap;
        RtpPayloadKind kind = map.Classify(header.PayloadType);

        // SRTP: authentication makes a packet valid. Plain RTP: a negotiated receive payload type does (the
        // latch adds SSRC continuity while the current remote is live).
        bool valid = keyed || kind != RtpPayloadKind.Unknown;
        if (ObserveLatchLocked(source, valid, ssrc, header.SequenceNumber, now) == RtpLatchVerdict.Drop)
        {
            Interlocked.Increment(ref droppedRtpPackets);
            return;
        }

        if (!known)
        {
            StoreSourceLocked(stream);
        }

        // Any authenticated packet of the session's media keeps the media timeout away.
        lastRtpArrival = now;
        waitingForFirstPacket = false;
        inactivityAlerted = false;

        if (inboundSink is null || !map.CanReceive)
        {
            // Not receiving: the packet still counts for latching, statistics, and the media timeout.
            rtcp?.OnRtpReceived(ssrc, header.SequenceNumber, header.Timestamp, ClockRate(map.PrimaryFormat), updateJitter: false);
            return;
        }

        if (!ReferenceEquals(currentSource, stream))
        {
            SwitchCurrentSourceLocked(stream);
        }

        switch (kind)
        {
            case RtpPayloadKind.Audio:
                HandleAudioLocked(stream, map, header, payload);
                break;
            case RtpPayloadKind.TelephoneEvent:
                HandleTelephoneEventLocked(stream, map, header, payload);
                break;
            case RtpPayloadKind.ComfortNoise:
                HandleComfortNoiseLocked(stream, map, header, payload);
                break;
            default:
                // RED, stray video, an unnegotiated event payload type: dropped without a restart, and its
                // sequence number leaves playout without a loss.
                Interlocked.Increment(ref unknownPayloadPackets);
                Interlocked.Increment(ref droppedRtpPackets);
                rtcp?.OnRtpReceived(ssrc, header.SequenceNumber, header.Timestamp, ClockRate(map.PrimaryFormat), updateJitter: false);
                MarkSkippedLocked(header);
                break;
        }
    }

    private RtpLatchVerdict ObserveLatchLocked(IPEndPoint? source, bool valid, uint ssrc, ushort sequenceNumber, long now)
    {
        RtpLatchVerdict verdict = latch.OnRtp(source, valid, ssrc, sequenceNumber, now, out RtpRemoteChange? change, out RtpRemoteChange? rtcpChange);
        if (change is { } moved)
        {
            ApplyRemote(Volatile.Read(ref path), moved.New);
            ReportRemoteChange(moved);
        }

        if (rtcpChange is { } followed && rtcpPath is not null)
        {
            ApplyRemote(rtcpPath, followed.New);
            ReportRemoteChange(followed);
        }

        return verdict;
    }

    private void HandleAudioLocked(InboundSource stream, RtpAudioMediaMap map, in RtpHeader header, ReadOnlySpan<byte> payload)
    {
        if (!map.ReceiveFormats.TryGetFormat(header.PayloadType, out RtpAudioFormatBinding binding) ||
            GetDecoderLocked(stream, map, binding) is not { } entry)
        {
            Interlocked.Increment(ref droppedRtpPackets);
            MarkSkippedLocked(header);
            return;
        }

        rtcp?.OnRtpReceived(header.Ssrc, header.SequenceNumber, header.Timestamp, ClockRate(binding), updateJitter: true);
        if (options.JitterBuffer is not null)
        {
            // Checked on arrival (unprotected, parsed, mapped), so replay and rollover state stay in arrival
            // order and forged packets are never buffered; decoded at playout with the decoder of its payload type.
            RtpJitterBuffer buffer = EnsureJitterBufferLocked(ClockRate(binding));
            Interlocked.Increment(ref receivedRtpPackets);
            RtpJitterBufferInsertResult inserted = buffer.Insert(header, payload, Stopwatch.GetTimestamp());
            if (inserted == RtpJitterBufferInsertResult.Duplicate)
            {
                Interlocked.Increment(ref droppedRtpPackets);
            }
            else if (inserted == RtpJitterBufferInsertResult.Resynchronized)
            {
                ReportResyncLocked(buffer);
            }

            CountDroppedPacketsLocked(buffer);
            return;
        }

        if (!ReferenceEquals(stream.Active, entry))
        {
            // A codec switch: the new decoder's timeline starts at this packet.
            entry.Pump.ResetTimeline();
            stream.Active = entry;
        }

        if (entry.Pump.DecodeAccepted(header, payload, binding) == RtpAudioInboundStatus.Success)
        {
            Interlocked.Increment(ref receivedRtpPackets);
        }
        else
        {
            Interlocked.Increment(ref droppedRtpPackets);
        }
    }

    private void HandleTelephoneEventLocked(InboundSource stream, RtpAudioMediaMap map, in RtpHeader header, ReadOnlySpan<byte> payload)
    {
        if (!map.TryGetTelephoneEventClockRate(header.PayloadType, out int clockRate))
        {
            clockRate = ClockRate(map.PrimaryFormat);
        }

        Interlocked.Increment(ref receivedRtpPackets);
        rtcp?.OnRtpReceived(header.Ssrc, header.SequenceNumber, header.Timestamp, clockRate, updateJitter: false);
        if (options.TelephoneEventReceived is { } handler)
        {
            stream.Events ??= new RtpTelephoneEventReceiver(
                handler,
                new RtpTelephoneEventReceiverOptions
                {
                    EndTimeout = options.Dtmf.ReceiveEndTimeout ??
                        RtpTelephoneEventReceiverOptions.GetDefaultEndTimeout(map.PrimaryFormat.DefaultPacketTime ?? TimeSpan.FromMilliseconds(20))
                },
                time);
            stream.Events.Receive(header, clockRate, payload);
        }

        MarkSkippedLocked(header);
    }

    private void HandleComfortNoiseLocked(InboundSource stream, RtpAudioMediaMap map, in RtpHeader header, ReadOnlySpan<byte> payload)
    {
        rtcp?.OnRtpReceived(header.Ssrc, header.SequenceNumber, header.Timestamp, ClockRate(map.PrimaryFormat), updateJitter: false);
        if (RtpComfortNoisePayload.TryRead(payload, out byte level, out ReadOnlySpan<byte> coefficients))
        {
            Interlocked.Increment(ref receivedRtpPackets);

            // RFC 3389: the level and spectrum hold until the next comfort-noise packet or audio. Without a jitter
            // buffer there is no silence to fill, so the level is only recorded.
            stream.ComfortNoise ??= new ComfortNoiseGenerator(inboundFormat.SampleRate, inboundFormat.ChannelCount);
            stream.ComfortNoise.Update(level, coefficients);
            stream.ComfortNoiseActive = true;
            stream.ComfortNoiseSequence = header.SequenceNumber;
        }
        else
        {
            Interlocked.Increment(ref droppedRtpPackets);
        }

        MarkSkippedLocked(header);
    }

    /// <summary>Tells the jitter buffer that a sequence number carried no audio, so playout steps over it without a loss.</summary>
    private void MarkSkippedLocked(in RtpHeader header)
    {
        if (jitterBuffer is { } buffer)
        {
            if (buffer.MarkSkipped(header, Stopwatch.GetTimestamp()) == RtpJitterBufferInsertResult.Resynchronized)
            {
                ReportResyncLocked(buffer);
            }

            // A skipped sequence number can drop a held audio packet as stray.
            CountDroppedPacketsLocked(buffer);
        }
    }

    /// <summary>
    /// Writes one event per resynchronization: the remote stream restarted its sequence or timestamp space without
    /// changing its SSRC, and the jitter buffer moved the new space onto its playout timeline.
    /// </summary>
    private void ReportResyncLocked(RtpJitterBuffer buffer)
    {
        if (logger.IsEnabled(LogLevel.Debug))
        {
            RtpAudioSessionLog.StreamResynchronized(logger, buffer.Statistics.Resyncs);
        }
    }

    /// <summary>
    /// Unprotects in place with the source's context; during a rekey grace period, the previous context too. The
    /// first success with the new keys ends the grace period for the source.
    /// </summary>
    private PacketProtectionStatus UnprotectLocked(InboundSource stream, byte[] datagram, int length, long now, out int clearLength)
    {
        if (stream.Previous is not null && now >= stream.PreviousDeadline)
        {
            stream.Previous = null;
        }

        if (stream.Previous is not { } previous)
        {
            return stream.Protector.Unprotect(datagram, length, out clearLength);
        }

        // A failed attempt may leave the buffer altered; the previous keys need the original bytes.
        datagram.AsSpan(0, length).CopyTo(graceScratch);
        PacketProtectionStatus status = stream.Protector.Unprotect(datagram, length, out clearLength);
        if (status == PacketProtectionStatus.Success)
        {
            stream.Previous = null;
            return status;
        }

        graceScratch.AsSpan(0, length).CopyTo(datagram);
        return previous.Unprotect(datagram, length, out clearLength) == PacketProtectionStatus.Success
            ? PacketProtectionStatus.Success
            : status;
    }

    private InboundSource? FindSource(uint ssrc)
    {
        foreach (InboundSource? candidate in sources)
        {
            if (candidate is not null && candidate.Ssrc == ssrc)
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Readies the reused probe source for a packet of an unknown SSRC: it is kept (<see cref="StoreSourceLocked"/>)
    /// only when the packet authenticates and latching accepts it, so forged SSRCs allocate no state.
    /// </summary>
    private InboundSource PrepareProbe(uint ssrc, long now)
    {
        InboundSource stream = probe ??= new InboundSource();
        stream.Ssrc = ssrc;
        stream.Protector = protectors!.Create(PacketProtectionPurpose.Rtp, PacketDirection.Inbound, ssrc);
        if (previousProtectors is not null && now < rekeyDeadline)
        {
            stream.Previous = previousProtectors.Create(PacketProtectionPurpose.Rtp, PacketDirection.Inbound, ssrc);
            stream.PreviousDeadline = rekeyDeadline;
        }
        else
        {
            stream.Previous = null;
        }

        return stream;
    }

    private void StoreSourceLocked(InboundSource stream)
    {
        if (ReferenceEquals(probe, stream))
        {
            probe = null;
        }

        int slot = -1;
        for (int i = 0; i < sources.Length; i++)
        {
            if (sources[i] is null)
            {
                slot = i;
                break;
            }
        }

        if (slot < 0)
        {
            // Evict the first stored source that is not the one playing.
            for (int i = 0; i < sources.Length; i++)
            {
                if (!ReferenceEquals(sources[i], currentSource))
                {
                    slot = i;
                    break;
                }
            }

            sources[slot]!.Dispose();
        }

        sources[slot] = stream;
    }

    /// <summary>
    /// Makes another SSRC the played stream: the previous one's open event is reported, its decoders are released,
    /// and the jitter buffer restarts (its next frame is a discontinuity).
    /// </summary>
    private void SwitchCurrentSourceLocked(InboundSource? next)
    {
        if (currentSource is { } previous)
        {
            previous.Events?.Flush();
            previous.ReleaseDecoders();
        }

        currentSource = next;
        playoutEntry = null;
        if (jitterBuffer is { } buffer)
        {
            CountDroppedPacketsLocked(buffer);
            buffer.Reset();
        }
    }

    /// <summary>Forgets every remote source and restarts the jitter buffer, as for a new remote.</summary>
    private void ResetInboundLocked()
    {
        SwitchCurrentSourceLocked(null);
        DisposeSourcesLocked();
        rtcp?.ResetReception();
    }

    private void DisposeSourcesLocked()
    {
        currentSource?.ReleaseDecoders();
        currentSource = null;
        playoutEntry = null;
        for (int i = 0; i < sources.Length; i++)
        {
            sources[i]?.Dispose();
            sources[i] = null;
        }

        probe = null;
    }

    /// <summary>Applies a renegotiated receive map: decoders of codecs it keeps carry on; a dropped codec restarts the stream.</summary>
    private void ApplyReceiveMapLocked(RtpAudioMediaMap map)
    {
        bool activeKept = true;
        foreach (InboundSource? stream in sources)
        {
            if (stream is null)
            {
                continue;
            }

            foreach (DecoderEntry? entry in stream.Decoders)
            {
                if (entry is null)
                {
                    continue;
                }

                entry.Pump.UpdateFormatMap(map.ReceiveFormats);
                if (ReferenceEquals(stream, currentSource) &&
                    (ReferenceEquals(entry, stream.Active) || ReferenceEquals(entry, playoutEntry)) &&
                    !map.ReceivesCodec(entry.Codec))
                {
                    activeKept = false;
                }
            }
        }

        if (!activeKept && currentSource is { } current)
        {
            current.ReleaseDecoders();
            playoutEntry = null;
            if (jitterBuffer is { } buffer)
            {
                CountDroppedPacketsLocked(buffer);
                buffer.Reset();
            }
        }
    }

    private void RekeyInboundLocked(IPacketProtectorFactory? previous, IPacketProtectorFactory next)
    {
        long now = time.GetTimestamp();
        rekeyDeadline = now + (long)(RekeyGrace.TotalSeconds * time.TimestampFrequency);
        previousProtectors = previous;
        foreach (InboundSource? stream in sources)
        {
            if (stream is null)
            {
                continue;
            }

            stream.Previous = stream.Protector;
            stream.PreviousDeadline = rekeyDeadline;
            stream.Protector = next.Create(PacketProtectionPurpose.Rtp, PacketDirection.Inbound, stream.Ssrc);
        }

        probe = null;
    }

    /// <summary>
    /// Gets the source's decoder for a codec, creating it when needed (at most three per source; the least recently
    /// used one other than the playing one is released). Payload types of the same codec share a decoder.
    /// </summary>
    private DecoderEntry? GetDecoderLocked(InboundSource stream, RtpAudioMediaMap map, in RtpAudioFormatBinding binding)
    {
        long stamp = ++stream.UseCounter;
        DecoderEntry?[] decoders = stream.Decoders;
        for (int i = 0; i < decoders.Length; i++)
        {
            if (decoders[i] is { } existing && RtpAudioMediaMap.SameCodec(existing.Codec, binding.EncodedFormat))
            {
                existing.LastUsed = stamp;
                return existing;
            }
        }

        if (!options.Codecs.TryCreateDecoder(binding.EncodedFormat, out IAudioDecoder decoder))
        {
            return null;
        }

        if (decoder is not IRealtimeAudioDecoder realtime ||
            decoder.OutputFormat.SampleRate != inboundFormat.SampleRate ||
            decoder.OutputFormat.ChannelCount != inboundFormat.ChannelCount)
        {
            // Decoded audio keeps one format for the whole session; a codec at another rate cannot play.
            _ = decoder.DisposeAsync();
            return null;
        }

        var entry = new DecoderEntry(
            binding.EncodedFormat,
            decoder,
            new RtpAudioInboundPump(null, map.ReceiveFormats, realtime, inboundSink!))
        {
            LastUsed = stamp
        };

        int slot = -1;
        long oldest = long.MaxValue;
        for (int i = 0; i < decoders.Length; i++)
        {
            if (decoders[i] is null)
            {
                slot = i;
                break;
            }

            if (!ReferenceEquals(decoders[i], stream.Active) && !ReferenceEquals(decoders[i], playoutEntry) && decoders[i]!.LastUsed < oldest)
            {
                oldest = decoders[i]!.LastUsed;
                slot = i;
            }
        }

        if (slot < 0)
        {
            slot = 0;
        }

        if (decoders[slot] is { } evicted)
        {
            if (ReferenceEquals(evicted, stream.Active))
            {
                stream.Active = null;
            }

            if (ReferenceEquals(evicted, playoutEntry))
            {
                playoutEntry = null;
            }

            evicted.Dispose();
        }

        decoders[slot] = entry;
        return entry;
    }

    /// <summary>
    /// Gets the jitter buffer for a clock rate: the current one when the rate matches, else a new one (a codec
    /// switch to another clock rate restarts playout; its first frame is a discontinuity).
    /// </summary>
    private RtpJitterBuffer EnsureJitterBufferLocked(int clockRate)
    {
        if (jitterBuffer is { } current && current.ClockRate == clockRate)
        {
            return current;
        }

        if (jitterBuffer is { } previous)
        {
            CountDroppedPacketsLocked(previous);
            pendingDiscontinuity = previous.Statistics.PlayedPackets > 0;
        }

        jitterBuffer = new RtpJitterBuffer(options.JitterBuffer!, clockRate, ReceiveBufferBytes);
        countedBufferDrops = 0;
        return jitterBuffer;
    }

    private async Task PlayoutLoopAsync(PeriodicTimer timer)
    {
        while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
        {
            lock (mediaGate)
            {
                PlayOutLocked(Stopwatch.GetTimestamp());
            }
        }
    }

    /// <summary>Decodes every playout step that is due into the inbound sink, with the decoder of each packet's payload type.</summary>
    private void PlayOutLocked(long now)
    {
        if (jitterBuffer is not { } buffer || currentSource is not { } stream || disposing)
        {
            return;
        }

        RtpAudioMediaMap map = mediaMap;
        while (buffer.TryDequeue(now, out RtpPlayoutItem item))
        {
            TimeSpan duration = TimeSpan.FromTicks(item.DurationUnits * TimeSpan.TicksPerSecond / buffer.ClockRate);
            if (item.Kind is RtpPlayoutKind.Packet or RtpPlayoutKind.Discard)
            {
                if (!map.ReceiveFormats.TryGetFormat(item.Header.PayloadType, out RtpAudioFormatBinding binding) ||
                    GetDecoderLocked(stream, map, binding) is not { } entry)
                {
                    Interlocked.Increment(ref droppedRtpPackets);
                    continue;
                }

                playoutEntry = entry;
                if (item.Kind == RtpPlayoutKind.Discard)
                {
                    // Decoded so the decoder's state follows the stream; nothing is played for it.
                    _ = entry.Pump.DecodeDiscarded(item.Payload, item.Header, binding, duration);
                    continue;
                }

                if (stream.ComfortNoiseActive && (short)(item.Header.SequenceNumber - stream.ComfortNoiseSequence) > 0)
                {
                    // Audio after comfort noise: the noise ends, and the next comfort noise fades in afresh.
                    stream.ComfortNoiseActive = false;
                    stream.ComfortNoise?.Reset();
                }

                AudioFrameFlags packetFlags = TakeFlags(item.IsDiscontinuity);
                if (entry.Pump.Decode(item.Payload, item.Header, binding, duration, packetFlags) != RtpAudioInboundStatus.Success)
                {
                    Interlocked.Increment(ref droppedRtpPackets);
                }

                continue;
            }

            AudioFrameFlags flags = TakeFlags(item.IsDiscontinuity);
            if (item.Kind == RtpPlayoutKind.Silence && stream.ComfortNoiseActive && stream.ComfortNoise is { } noise)
            {
                RenderComfortNoiseLocked(noise, duration, flags);
                continue;
            }

            // Loss and gap steps continue the decoder that played last.
            if (playoutEntry is not { } last || !map.TryFindReceiveCodec(last.Codec, out RtpAudioFormatBinding gapBinding))
            {
                continue;
            }

            if (item.Kind == RtpPlayoutKind.Loss)
            {
                if (last.Pump.Conceal(gapBinding, duration, item.NextPayload, flags, out bool recovered) == RtpAudioInboundStatus.Success && recovered)
                {
                    buffer.ReportFecRecovered();
                }
            }
            else
            {
                _ = last.Pump.PlayGap(gapBinding, duration, flags);
            }
        }

        CountDroppedPacketsLocked(buffer);
    }

    private AudioFrameFlags TakeFlags(bool isDiscontinuity)
    {
        AudioFrameFlags flags = isDiscontinuity || pendingDiscontinuity ? AudioFrameFlags.Discontinuity : AudioFrameFlags.None;
        pendingDiscontinuity = false;
        return flags;
    }

    /// <summary>Writes <paramref name="duration"/> of comfort noise in the decoded format (RFC 3389, during a transmission gap).</summary>
    private void RenderComfortNoiseLocked(ComfortNoiseGenerator noise, TimeSpan duration, AudioFrameFlags flags)
    {
        int samples = (int)Math.Round(duration.TotalSeconds * inboundFormat.SampleRate);
        if (samples <= 0)
        {
            return;
        }

        int bytes = samples * inboundFormat.ChannelCount * sizeof(short);
        if (comfortNoiseScratch.Length < bytes)
        {
            comfortNoiseScratch = new byte[bytes];
        }

        Span<byte> data = comfortNoiseScratch.AsSpan(0, bytes);
        Span<short> pcm = MemoryMarshal.Cast<byte, short>(data);
        noise.Render(pcm);
        if (!BitConverter.IsLittleEndian)
        {
            BinaryPrimitives.ReverseEndianness(pcm, pcm);
        }

        if (!inboundSink!.TryWrite(new AudioFrameView(data, inboundFormat, samples, flags: flags)))
        {
            Interlocked.Increment(ref droppedRtpPackets);
        }
    }

    /// <summary>
    /// Adds the packets the jitter buffer dropped since the last count, late ones and stray out-of-range ones, to
    /// <see cref="DroppedRtpPackets"/>.
    /// </summary>
    private void CountDroppedPacketsLocked(RtpJitterBuffer buffer)
    {
        RtpJitterBufferStatistics statistics = buffer.Statistics;
        long dropped = statistics.LatePackets + statistics.StrayPackets;
        if (dropped != countedBufferDrops)
        {
            Interlocked.Add(ref droppedRtpPackets, dropped - countedBufferDrops);
            countedBufferDrops = dropped;
        }
    }

    private static int ClockRate(in RtpAudioFormatBinding binding) =>
        binding.EncodedFormat.RtpClockRate ?? binding.EncodedFormat.SampleRate;

    private void StartInactivityLocked()
    {
        if (options.Inactivity is not { } inactivity)
        {
            return;
        }

        lastRtpArrival = time.GetTimestamp();
        waitingForFirstPacket = true;
        TimeSpan shortest = inactivity.Initial < inactivity.Ongoing ? inactivity.Initial : inactivity.Ongoing;
        TimeSpan period = TimeSpan.FromTicks(Math.Clamp(shortest.Ticks / 8, TimeSpan.TicksPerMillisecond * 10, TimeSpan.TicksPerSecond));
        inactivityTimer = time.CreateTimer(static state => ((RtpAudioSession)state!).CheckInactivity(), this, period, period);
    }

    /// <summary>Restarts the media timeout at its initial length, as for a new remote.</summary>
    private void RestartInactivityLocked()
    {
        lastRtpArrival = time.GetTimestamp();
        waitingForFirstPacket = true;
        inactivityAlerted = false;
    }

    private void CheckInactivity()
    {
        bool expired = false;
        TimeSpan expiredAfter = TimeSpan.Zero;
        lock (mediaGate)
        {
            if (disposing || options.Inactivity is not { } inactivity)
            {
                return;
            }

            long now = time.GetTimestamp();
            if (!mediaMap.CanReceive)
            {
                // On hold (sendonly or inactive): the peer sends nothing, and that is not a timeout.
                inactivitySuspended = true;
                return;
            }

            if (inactivitySuspended)
            {
                inactivitySuspended = false;
                RestartInactivityLocked();
                return;
            }

            TimeSpan limit = waitingForFirstPacket ? inactivity.Initial : inactivity.Ongoing;
            if (!inactivityAlerted && time.GetElapsedTime(lastRtpArrival, now) >= limit)
            {
                inactivityAlerted = true;
                expired = true;
                expiredAfter = limit;
            }
        }

        if (expired)
        {
            RtpAudioSessionLog.MediaTimeout(logger, expiredAfter);
            options.Alert?.Invoke(RtpSessionAlert.MediaTimeout);
        }
    }

    /// <summary>One remote SSRC: its SRTP context (and the previous one during a rekey grace period), RFC 4733 receiver, comfort-noise state, and decoders.</summary>
    private sealed class InboundSource : IDisposable
    {
        public uint Ssrc { get; set; }

        public IPacketProtector Protector { get; set; } = null!;

        public IPacketProtector? Previous { get; set; }

        public long PreviousDeadline { get; set; }

        public RtpTelephoneEventReceiver? Events { get; set; }

        public ComfortNoiseGenerator? ComfortNoise { get; set; }

        public bool ComfortNoiseActive { get; set; }

        public ushort ComfortNoiseSequence { get; set; }

        public DecoderEntry?[] Decoders { get; } = new DecoderEntry?[MaxDecodersPerSource];

        /// <summary>Gets or sets the decoder that decoded the latest packet without a jitter buffer.</summary>
        public DecoderEntry? Active { get; set; }

        public long UseCounter { get; set; }

        public void ReleaseDecoders()
        {
            for (int i = 0; i < Decoders.Length; i++)
            {
                Decoders[i]?.Dispose();
                Decoders[i] = null;
            }

            Active = null;
            ComfortNoiseActive = false;
            ComfortNoise?.Reset();
        }

        public void Dispose()
        {
            ReleaseDecoders();
            Events?.Dispose();
            Events = null;
        }
    }

    /// <summary>A decoder for one codec, with the pump that decodes into the inbound sink.</summary>
    private sealed class DecoderEntry(EncodedAudioFormat codec, IAudioDecoder decoder, RtpAudioInboundPump pump) : IDisposable
    {
        public EncodedAudioFormat Codec { get; } = codec;

        public RtpAudioInboundPump Pump { get; } = pump;

        public long LastUsed { get; set; }

        public void Dispose() => _ = decoder.DisposeAsync();
    }
}
