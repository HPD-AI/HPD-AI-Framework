#nullable enable

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.RtpTransport;
using Microsoft.Extensions.Logging;

namespace HPD.Audio.Rtp;

public sealed partial class AudioPipeline
{
    // A few remote SSRCs are remembered, so a stream that pauses for another and comes back keeps its decoders and event state.
    private const int MaxInboundSources = 4;
    private const int MaxDecodersPerSource = 3;

    /// <summary>The bytes a payload may take in the jitter buffer: the transport reads datagrams into 2048 bytes.</summary>
    private const int MaxInboundPayloadBytes = 2048;

    private readonly InboundSource?[] sources = new InboundSource?[MaxInboundSources];
    private InboundSource? currentSource;
    private DecoderEntry? playoutEntry;
    private RtpJitterBuffer? jitterBuffer;
    private PeriodicTimer? playoutTimer;
    private Task playoutLoop = Task.CompletedTask;
    private long countedBufferDrops;
    private bool pendingDiscontinuity;
    private byte[] comfortNoiseScratch = [];

    /// <summary>Reads one receiver until it ends or the pipeline stops, and handles each packet under the media gate.</summary>
    private async Task ReceiveLoopAsync(RtpReceiver receiver, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            RtpIncomingPacket? next;
            try
            {
                next = await receiver.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (next is not { } packet)
            {
                return;
            }

            using (packet)
            {
                lock (mediaGate)
                {
                    if (disposing)
                    {
                        return;
                    }

                    HandlePacketLocked(receiver, packet);
                }
            }
        }
    }

    /// <summary>
    /// Handles one inbound RTP packet the transport authenticated, counted for the reception reports, and routed to a receiver:
    /// classified by payload type and routed to the decoder, the event receiver, or the comfort-noise generator.
    /// </summary>
    private void HandlePacketLocked(RtpReceiver receiver, in RtpIncomingPacket packet)
    {
        RtpHeader header = packet.Header;
        if (packet.IsSkipped)
        {
            // The transport dropped it for a payload type the section does not receive (RFC 9143 section 9.2): its sequence number
            // leaves playout without a loss and without concealment, as RFC 3550 asks of an unknown payload type.
            MarkSkippedLocked(header);
            return;
        }

        ReadOnlySpan<byte> payload = packet.Payload.Span;
        RtpAudioMediaMap map = mediaMap;
        RtpPayloadKind kind = map.Classify(header.PayloadType);
        if (kind == RtpPayloadKind.Unknown)
        {
            // RED, stray video, an unnegotiated event payload type: dropped without a restart, and its sequence number
            // leaves playout without a loss.
            Interlocked.Increment(ref unknownPayloadPackets);
            Interlocked.Increment(ref droppedRtpPackets);
            MarkSkippedLocked(header);
            return;
        }

        if (inboundSink is null || !map.CanReceive)
        {
            // Not receiving: the packet still counts for the reception reports and the media timeout, which are the transport's.
            return;
        }

        InboundSource stream = FindSource(header.Ssrc) ?? StoreSourceLocked(new InboundSource { Ssrc = header.Ssrc });
        if (!ReferenceEquals(currentSource, stream))
        {
            SwitchCurrentSourceLocked(stream);
        }

        switch (kind)
        {
            case RtpPayloadKind.Audio:
                ObserveCaptureLocked(receiver, stream, map, header);
                HandleAudioLocked(stream, map, header, payload);
                break;
            case RtpPayloadKind.TelephoneEvent:
                HandleTelephoneEventLocked(stream, map, header, payload);
                break;
            case RtpPayloadKind.ComfortNoise:
                HandleComfortNoiseLocked(stream, map, header, payload);
                break;
        }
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
                stream.Capture?.Restart();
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

        TimeSpan? captureTime = CaptureTimeLocked(stream, header.Timestamp, ClockRate(binding), out AudioFrameFlags flags);
        if (entry.Pump.DecodeAccepted(header, payload, binding, captureTime, flags) == RtpAudioInboundStatus.Success)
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

    /// <summary>Hands the call's timeline the latest sender report of the stream (design V-S5 section 5.3).</summary>
    private void ObserveCaptureLocked(RtpReceiver receiver, InboundSource stream, RtpAudioMediaMap map, in RtpHeader header)
    {
        if (options.CaptureTimeline is { } timeline &&
            map.ReceiveFormats.TryGetFormat(header.PayloadType, out RtpAudioFormatBinding binding) &&
            receiver.TryGetRemoteSenderReport(header.Ssrc, out RtpRemoteSenderReport report))
        {
            (stream.Capture ??= timeline.CreateStream()).Observe(report, ClockRate(binding));
        }
    }

    private static TimeSpan? CaptureTimeLocked(InboundSource stream, uint timestamp, int clockRate, out AudioFrameFlags flags)
    {
        bool moved = false;
        TimeSpan? captureTime = stream.Capture?.Map(timestamp, clockRate, out moved);
        flags = moved ? AudioFrameFlags.Discontinuity : AudioFrameFlags.None;
        return captureTime;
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
            AudioPipelineLog.StreamResynchronized(logger, buffer.Statistics.Resyncs);
        }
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

    private InboundSource StoreSourceLocked(InboundSource stream)
    {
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
        return stream;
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
    }

    /// <summary>
    /// Applies a renegotiated receive map: the first that receives makes the receiving half; one that stops receiving ends the
    /// stream being played; else decoders of codecs it keeps carry on, and a dropped codec restarts the stream.
    /// </summary>
    private void ApplyReceiveMapLocked(RtpAudioMediaMap map)
    {
        if (!map.CanReceive)
        {
            // Nothing is played from a stream that stopped: its open event is reported, and it starts afresh when it returns.
            SwitchCurrentSourceLocked(null);
            return;
        }

        StartReceivingLocked();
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

        jitterBuffer = new RtpJitterBuffer(options.JitterBuffer!, clockRate, MaxInboundPayloadBytes);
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

                TimeSpan? packetTime = CaptureTimeLocked(stream, item.Header.Timestamp, ClockRate(binding), out AudioFrameFlags jumped);
                AudioFrameFlags packetFlags = TakeFlags(item.IsDiscontinuity) | jumped;
                if (entry.Pump.Decode(item.Payload, item.Header, binding, duration, packetFlags, packetTime) != RtpAudioInboundStatus.Success)
                {
                    Interlocked.Increment(ref droppedRtpPackets);
                }

                continue;
            }

            // A step without a packet has the playout timestamp of the step: it is the time of the audio that stands in for it.
            TimeSpan? stepTime = CaptureTimeLocked(stream, item.Header.Timestamp, buffer.ClockRate, out AudioFrameFlags moved);
            AudioFrameFlags flags = TakeFlags(item.IsDiscontinuity) | moved;
            if (item.Kind == RtpPlayoutKind.Silence && stream.ComfortNoiseActive && stream.ComfortNoise is { } noise)
            {
                RenderComfortNoiseLocked(noise, duration, flags, stepTime);
                continue;
            }

            // Loss and gap steps continue the decoder that played last.
            if (playoutEntry is not { } last || !map.TryFindReceiveCodec(last.Codec, out RtpAudioFormatBinding gapBinding))
            {
                continue;
            }

            if (item.Kind == RtpPlayoutKind.Loss)
            {
                if (last.Pump.Conceal(gapBinding, duration, item.NextPayload, flags, out bool recovered, stepTime) == RtpAudioInboundStatus.Success && recovered)
                {
                    buffer.ReportFecRecovered();
                }
            }
            else
            {
                _ = last.Pump.PlayGap(gapBinding, duration, flags, stepTime);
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
    private void RenderComfortNoiseLocked(ComfortNoiseGenerator noise, TimeSpan duration, AudioFrameFlags flags, TimeSpan? captureTime)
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

        if (!inboundSink!.TryWrite(new AudioFrameView(data, inboundFormat, samples, captureTime: captureTime, flags: flags)))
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

    /// <summary>One remote SSRC: its RFC 4733 receiver, comfort-noise state, and decoders.</summary>
    private sealed class InboundSource : IDisposable
    {
        public uint Ssrc { get; set; }

        /// <summary>Gets or sets the stream's place on the call's timeline, once a sender report arrived.</summary>
        public RtpCaptureStream? Capture { get; set; }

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
