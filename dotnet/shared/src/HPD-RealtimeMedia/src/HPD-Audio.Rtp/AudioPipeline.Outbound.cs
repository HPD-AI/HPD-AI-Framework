#nullable enable

using HPD.Calls;
using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Media.Rtp.Audio;
using HPD.Media.RtpTransport;
using Microsoft.Extensions.Logging;

namespace HPD.Audio.Rtp;

public sealed partial class AudioPipeline
{
    /// <summary>
    /// Encodes and packetizes frames written by the application. Without scheduling each packet
    /// is sent as soon as it is complete. With scheduling, encoded access units wait in a queue of reused slots
    /// and the scheduler stamps and sends them one packet time apart.
    /// </summary>
    /// <remarks>
    /// <para>
    /// With a packet time (<see cref="AudioPipelineOptions.SendPacketTime"/>, else the remote <c>a=ptime</c>),
    /// written PCM is regrouped into packets of exactly that duration before the encoder, whatever frame size the
    /// application writes; a staging buffer of one packet makes the regrouping allocation-free. Without one,
    /// each written frame is encoded as it is.
    /// </para>
    /// <para>
    /// Idle fill keeps RTP flowing while the application writes nothing, and DTMF (RFC 4733 events or in-band
    /// tones) takes packet-time slots from the same schedule; see the partial part in
    /// <c>AudioPipeline.OutboundEvents.cs</c>. Everything runs under one gate, so the
    /// timeline is shared without races (the sender owns the sequence numbers). Without scheduling, a ticker is created once, the first
    /// time idle fill, a digit, or playback tracking needs one.
    /// </para>
    /// <para>
    /// The sink tracks playback (<see cref="IAudioPlaybackTracker"/>, <see cref="AudioPlaybackAccuracy.Sent"/>): the played
    /// position grows by each packet of written audio as it is handed to the network, the part of a padded packet that was
    /// written included and the padding not; idle fill, comfort noise, and DTMF slots never count. A mark is reached when
    /// the packet that holds its position is sent; a clear reports the exact position sent and the written audio it
    /// dropped. The queue drains once no written audio is left and the last of it has had its time on the schedule (plus
    /// 30 ms), the same rule that ends a talkspurt.
    /// </para>
    /// </remarks>
    private sealed partial class OutboundAudioSink : IClearableAudioSink, IAudioPlaybackTracker, IRtpSenderClock, IRtpSenderObserver
    {
        private static readonly TimeSpan PacerPeriod = TimeSpan.FromMilliseconds(10);
        private static readonly TimeSpan DefaultSlot = TimeSpan.FromMilliseconds(20);

        /// <summary>The least room a queued access unit gets: an Opus packet of 1275 bytes fits whatever the payload budget.</summary>
        private const int MinUnitBytes = 1280;

        /// <summary>A hole filled with more packets than this is a pause of the producer.</summary>
        private const int MaxFilledHole = 5;

        private readonly AudioFormat format;

        // The sender's transport clock: the one its sender reports are written from. Times below are its timestamps.
        private readonly TimeProvider time;
        private readonly long frequency;
        private readonly long dueToleranceTicks;
        private readonly long catchUpTicks;
        private readonly long idleTicks;
        private readonly long maxFillGraceTicks;
        private readonly long reserveTicks;
        private readonly long comfortNoiseRefreshTicks;
        private readonly long levelWindowTicks;
        private readonly ILogger logger;
        private bool pacingFailed;
        private readonly RtpAudioOutboundPump pump;
        private readonly IAudioEncoder encoder;
        private readonly int unitBytes;
        private readonly object gate = new();
        private readonly int bytesPerFrame;
        private readonly TimeSpan? configuredPacketTime;
        private RtpAudioMediaMap map;
        private long lastSentTimestamp;
        private bool disposed;
        private bool completed;
        private bool sending = true;
        private double packetSeconds = 0.02;

        // Packet time and regrouping, all under the gate.
        private TimeSpan? packetTime;
        private int packetSamples;
        private byte[] staging = [];
        private int stagedBytes;
        private TimeSpan slot;
        private int slotSamples;
        private uint slotUnits;
        private long slotTicks;
        private long fillGraceTicks;

        // A hole that idle fill closed in audio that goes on leaves the audio a packet behind: a reserve for the next late frame.
        // Kept until then, so that a producer that is unsteady gets one hole and not one for every late frame. 0: none is kept.
        private long reserveUntil;
        private int fillRun;
        private byte[] silence = [];
        private long lastWriteTicks;

        // Scheduling state, all under the gate.
        private readonly bool paced;
        private readonly int clockRate;
        private readonly long maxQueuedUnits;
        private readonly EncodeQueueSink enqueue;
        private readonly ITimer? pacerTimer;
        private TimeSpan pacerPeriod;
        private QueuedUnit[] queue = [];
        private int queueHead;
        private int queueCount;
        private long queuedUnits;
        private bool idle = true;
        private bool hasSent;
        private long nextDue;
        private TaskCompletionSource? progress;

        // Playback tracking, all under the gate, in TimeSpan ticks of written audio.
        private IAudioPlaybackObserver? observer;
        private long sentTicks;
        private long queuedRealTicks;
        private long encodeRealTicks;
        private bool playbackActive;
        private long realEndDue;

        // Without scheduling: where the timeline stands in wall-clock time, and the ticker created once when needed.
        private bool unpacedHasSent;
        private long unpacedNextDue;
        private ITimer? ticker;
        private TimeSpan tickerPeriod;

        public OutboundAudioSink(
            AudioFormat format,
            RtpAudioOutboundPump pump,
            IAudioEncoder encoder,
            byte payloadType,
            RtpAudioFormatBinding binding,
            RtpAudioMediaMap map,
            AudioPipelineOptions options,
            TimeProvider time,
            ILogger logger)
        {
            this.time = time;
            this.logger = logger;
            frequency = time.TimestampFrequency;
            dueToleranceTicks = Ticks(TimeSpan.FromMilliseconds(1));
            catchUpTicks = Ticks(TimeSpan.FromMilliseconds(60));
            idleTicks = Ticks(TimeSpan.FromMilliseconds(30));
            maxFillGraceTicks = Ticks(TimeSpan.FromMilliseconds(15));
            reserveTicks = Ticks(TimeSpan.FromMinutes(1));
            comfortNoiseRefreshTicks = Ticks(TimeSpan.FromSeconds(1));
            levelWindowTicks = Ticks(TimeSpan.FromSeconds(1));
            this.format = format;
            this.pump = pump;
            unitBytes = Math.Max(pump.MaxPayloadSize, MinUnitBytes);
            this.encoder = encoder;
            this.map = map;
            PayloadType = payloadType;
            Binding = binding;
            bytesPerFrame = format.ChannelCount * 2;
            configuredPacketTime = options.SendPacketTime;
            clockRate = binding.EncodedFormat.RtpClockRate ?? binding.EncodedFormat.SampleRate;
            enqueue = new EncodeQueueSink(this);
            dtmf = options.Dtmf;
            idleFill = options.IdleFill;
            ApplyPacketTimeLocked();
            if (options.Scheduling is { } scheduling)
            {
                paced = true;
                maxQueuedUnits = (long)Math.Round(scheduling.MaxQueuedDuration.TotalSeconds * clockRate);
                // Under the gate: a tick that comes at once finds the field set.
                lock (gate)
                {
                    pacerPeriod = PacerPeriod;
                    pacerTimer = time.CreateTimer(static state => ((OutboundAudioSink)state!).OnPacerTick(), this, PacerPeriod, PacerPeriod);
                }
            }
            else if (IdleFillActiveLocked())
            {
                EnsureTickerLocked();
            }
        }

        private enum WriteResult
        {
            Accepted,
            Full,
            Rejected
        }

        public byte PayloadType { get; }

        public RtpAudioFormatBinding Binding { get; }

        public AudioFormat? PreferredFormat => format;

        public AudioSinkState State => disposed ? AudioSinkState.Disposed : completed ? AudioSinkState.Completed : AudioSinkState.Open;

        /// <summary>Gets the packet time audio is regrouped to, or null when frames go out as written.</summary>
        public TimeSpan? PacketTime
        {
            get
            {
                lock (gate)
                {
                    return packetTime;
                }
            }
        }

        public TimeSpan QueuedDuration
        {
            get
            {
                lock (gate)
                {
                    return TimeSpan.FromTicks(queuedUnits * TimeSpan.TicksPerSecond / clockRate);
                }
            }
        }

        public AudioPlaybackAccuracy PlaybackAccuracy => AudioPlaybackAccuracy.Sent;

        public void GetPlaybackPosition(out TimeSpan played, out TimeSpan written)
        {
            lock (gate)
            {
                played = TimeSpan.FromTicks(sentTicks);
                written = TimeSpan.FromTicks(WrittenTicksLocked());
            }
        }

        public TimeSpan MarkPlaybackPosition()
        {
            // The pacer reports each packet as it goes, so a mark needs nothing in the stream.
            lock (gate)
            {
                return TimeSpan.FromTicks(WrittenTicksLocked());
            }
        }

        public void SetPlaybackObserver(IAudioPlaybackObserver? next)
        {
            lock (gate)
            {
                observer = next;
                if (!paced && next is not null && playbackActive)
                {
                    EnsureTickerLocked();
                }
            }
        }

        /// <summary>
        /// Gives the sender its RTP timestamp for a sender report (<see cref="IRtpSenderClock"/>): where the audio timeline stands
        /// at <paramref name="timestamp"/>, on the line through the slot of the last packet sent (RFC 3550 section 6.4.1).
        /// </summary>
        public bool TryGetRtpTimestamp(long timestamp, out uint rtpTimestamp)
        {
            lock (gate)
            {
                int rate = pump.LastClockRate;
                if (rate <= 0)
                {
                    rtpTimestamp = 0;
                    return false;
                }

                // A packet may have left up to a millisecond before its slot, so the difference has a sign.
                long units = (long)Math.Round((double)(timestamp - lastSentTimestamp) * rate / frequency);
                rtpTimestamp = unchecked(pump.LastTimestamp + (uint)units);
                return true;
            }
        }

        /// <summary>
        /// The transport is about to stop the sender: a digit in progress ends now, its end packets going out while the
        /// sender still accepts them.
        /// </summary>
        void IRtpSenderObserver.SendingStopping() =>
            EndDtmfNow(new InvalidOperationException("The session stopped sending; the digit was ended early."));

        /// <summary>
        /// The allocator gave the sender another share: the encoder follows it, within its own range. It only records the value; the encoding
        /// thread applies it before its next encode. It runs on the transport's coalescing work item, never under a lock.
        /// </summary>
        void IRtpSenderObserver.BitrateAllocated(in RtpSenderAllocation allocation)
        {
            if (encoder is IAudioEncoderRateControl control)
            {
                // The allocator counts every byte of a packet; the encoder is set to its payload only (libwebrtc subtracts the overhead the same way).
                long payload = allocation.Bitrate - OverheadBitsPerSecond;
                control.SetBitrate((int)Math.Clamp(payload, control.MinimumBitrate, control.MaximumBitrate));
            }
        }

        /// <summary>Gets or sets the sender whose per-packet overhead the allocation includes. Set once, before the sink is the sender's observer.</summary>
        public RtpSender? RateSender { get; set; }

        /// <summary>Gets how many packets a second the sink sends: one per packet time (a frame of the default slot when it sends frames as written).</summary>
        public double PacketsPerSecond => 1.0 / Volatile.Read(ref packetSeconds);

        /// <summary>Gets what the RTP header, the extension block and the SRTP tag add to the payload each second, in bit/s, as the sender reads them now.</summary>
        public long OverheadBitsPerSecond => RateSender is { } carrying ? (long)Math.Round(carrying.PacketOverheadBytes * 8 * PacketsPerSecond) : 0;

        /// <summary>
        /// Applies a renegotiated media map: payload types, direction, packet time, and the auxiliary payload types.
        /// A digit in progress ends at once (its end packets go out) when the session stops sending or the map no
        /// longer carries the telephone-event payload type it uses.
        /// </summary>
        public void UpdateFormatMap(RtpAudioMediaMap next)
        {
            lock (gate)
            {
                if (sending && !next.CanSend)
                {
                    EndDtmfNowLocked(new InvalidOperationException("The session stopped sending; the digit was ended early."));
                }
                else if (eventStarted && eventPath == DtmfPath.Rfc4733 && next.SendTelephoneEvent is null)
                {
                    EndDtmfNowLocked(new InvalidOperationException("The renegotiated media no longer carries telephone events; the digit was ended early."));
                }

                pump.UpdateFormatMap(next.SendFormats);
                map = next;
                sending = next.CanSend;
                ApplyPacketTimeLocked();
                if (!paced && IdleFillActiveLocked())
                {
                    EnsureTickerLocked();
                }
            }
        }

        public bool TryWrite(in AudioFrame frame)
        {
            lock (gate)
            {
                return TryWriteLocked(frame) == WriteResult.Accepted;
            }
        }

        public async ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            while (true)
            {
                Task wait;
                lock (gate)
                {
                    WriteResult result = TryWriteLocked(frame);
                    if (result == WriteResult.Accepted)
                    {
                        return;
                    }

                    if (result == WriteResult.Rejected)
                    {
                        throw disposed || completed
                            ? new InvalidOperationException("The outbound audio cannot be written because the sink is completed or disposed.")
                            : new InvalidOperationException("The outbound audio frame could not be encoded and sent; check its format and frame size.");
                    }

                    // The scheduling queue is full: wait until the pacer sends something.
                    wait = WaitForProgressLocked();
                }

                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public async ValueTask FlushAsync(CancellationToken cancellationToken = default)
        {
            lock (gate)
            {
                // A partial packet is completed with silence, so everything written goes out.
                if (!disposed && sending)
                {
                    FlushStagingLocked(time.GetTimestamp());
                }
            }

            while (true)
            {
                Task wait;
                lock (gate)
                {
                    if (queueCount == 0 || disposed)
                    {
                        return;
                    }

                    wait = WaitForProgressLocked();
                }

                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public ValueTask CompleteAsync(CancellationToken cancellationToken = default)
        {
            lock (gate)
            {
                completed = true;
            }

            return FlushAsync(cancellationToken);
        }

        public ValueTask ClearAsync(CancellationToken cancellationToken = default)
        {
            lock (gate)
            {
                // Digits are not audio: a digit in progress carries on.
                long discarded = queuedRealTicks + StagedTicksLocked() + encodeRealTicks;
                ClearQueueLocked();
                stagedBytes = 0;
                encodeRealTicks = 0;
                observer?.OnPlaybackCleared(TimeSpan.FromTicks(sentTicks), TimeSpan.FromTicks(discarded));

                // What follows is a new talkspurt: marker bit set, timestamp moved past the pause.
                idle = true;
                SignalProgressLocked();
            }

            return ValueTask.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            lock (gate)
            {
                if (!disposed)
                {
                    EndDtmfNowLocked(new ObjectDisposedException(nameof(AudioPipeline)));
                }

                disposed = true;
                ClearQueueLocked();
                SignalProgressLocked();
            }

            // Disposing a timer waits for a tick under way, which finds the sink disposed.
            if (pacerTimer is not null)
            {
                await pacerTimer.DisposeAsync().ConfigureAwait(false);
            }

            ITimer? created;
            lock (gate)
            {
                created = ticker;
            }

            if (created is not null)
            {
                await created.DisposeAsync().ConfigureAwait(false);
            }

            await encoder.DisposeAsync().ConfigureAwait(false);
        }

        /// <summary>Works out the packet time and the slot DTMF and idle fill use; a partial packet of the old size is sent first.</summary>
        private void ApplyPacketTimeLocked()
        {
            TimeSpan? requested = configuredPacketTime ?? map.RemotePacketTime;
            int budget = pump.MaxPayloadSize;
            TimeSpan? next = requested is { } value ? RtpSendPacketTime.Clamp(value, map.RemoteMaxPacketTime, Binding.EncodedFormat, budget) : null;
            if (next == packetTime && slotSamples != 0)
            {
                return;
            }

            if (stagedBytes > 0)
            {
                FlushStagingLocked(time.GetTimestamp());
            }

            packetTime = next;
            slot = next ?? RtpSendPacketTime.Clamp(DefaultSlot, map.RemoteMaxPacketTime, Binding.EncodedFormat, budget);
            Volatile.Write(ref packetSeconds, slot.TotalSeconds);
            slotSamples = (int)(format.SampleRate * slot.Ticks / TimeSpan.TicksPerSecond);
            slotUnits = (uint)(clockRate * slot.Ticks / TimeSpan.TicksPerSecond);
            slotTicks = Ticks(slot);
            fillGraceTicks = Math.Min(slotTicks / 2, maxFillGraceTicks);
            packetSamples = next is null ? 0 : slotSamples;
            staging = packetSamples == 0 ? [] : new byte[packetSamples * bytesPerFrame];
            silence = new byte[slotSamples * bytesPerFrame];
            stagedBytes = 0;
        }

        private WriteResult TryWriteLocked(in AudioFrame frame)
        {
            if (disposed || completed)
            {
                return WriteResult.Rejected;
            }

            if (!sending)
            {
                // The renegotiated direction does not send; drop quietly rather than fail the caller.
                return WriteResult.Accepted;
            }

            if (!FormatsMatch(frame.Format, format) || frame.SamplesPerChannel <= 0 ||
                frame.Data.Length < frame.SamplesPerChannel * bytesPerFrame)
            {
                return WriteResult.Rejected;
            }

            long now = time.GetTimestamp();
            ReadOnlySpan<byte> pcm = frame.Data.Span[..(frame.SamplesPerChannel * bytesPerFrame)];
            if (!paced && eventStarted && eventSuppress)
            {
                // RFC 4733 or in-band DTMF owns the slots: audio written meanwhile is dropped and counted.
                suppressedFrames++;
                return WriteResult.Accepted;
            }

            if (!paced && stagedBytes > 0 && now - lastWriteTicks > Math.Max(slotTicks, idleTicks))
            {
                // The producer stopped mid-packet: what it left belongs to the talkspurt before the pause.
                FlushStaleStagingLocked();
            }

            lastWriteTicks = now;
            ObserveLevelLocked(pcm);
            if (!paced)
            {
                RtpAudioOutboundStatus status = packetSamples == 0
                    ? SendUnpacedLocked(new AudioFrameView(pcm, format, frame.SamplesPerChannel), now, SampleTicks(frame.SamplesPerChannel))
                    : StageLocked(pcm, now);
                return status == RtpAudioOutboundStatus.Success ? WriteResult.Accepted : WriteResult.Rejected;
            }

            // A frame always fits an empty queue, so one longer than the bound still goes out.
            long frameUnits = (long)Math.Round((double)frame.SamplesPerChannel * clockRate / frame.Format.SampleRate);
            if (queueCount > 0 && queuedUnits + frameUnits > maxQueuedUnits)
            {
                return WriteResult.Full;
            }

            bool wasEmpty = queueCount == 0;
            if (wasEmpty && !idle && now - nextDue > idleTicks)
            {
                // The producer paused and no tick has seen it yet: this frame begins a new talkspurt all the same.
                idle = true;
            }

            RtpAudioOutboundStatus encoded = packetSamples == 0
                ? EncodeRealLocked(new AudioFrameView(pcm, format, frame.SamplesPerChannel))
                : StageLocked(pcm, now);
            if (encoded != RtpAudioOutboundStatus.Success)
            {
                return WriteResult.Rejected;
            }

            // The fast path: a frame written on time is sent now, on the caller's thread. With
            // nothing queued ahead of it, a frame up to three quarters of its duration early is
            // a real-time producer slightly ahead of the schedule: it is sent now and the schedule
            // moves to it, rather than waiting for the pacer's next tick. After a filled hole it waits for its slot: the
            // schedule moved to it would give the reserve away, and the next late frame would leave a hole again.
            if (fillRun > 0)
            {
                // A longer fill was a pause of the producer, not a late frame: what comes now starts anew.
                reserveUntil = fillRun <= MaxFilledHole ? now + reserveTicks : 0;
                fillRun = 0;
            }

            SendDueLocked(now, inline: wasEmpty && now >= reserveUntil);
            return WriteResult.Accepted;
        }

        /// <summary>Copies PCM into the one-packet staging buffer and encodes each packet that fills.</summary>
        private RtpAudioOutboundStatus StageLocked(ReadOnlySpan<byte> pcm, long now)
        {
            int packetBytes = staging.Length;
            while (!pcm.IsEmpty)
            {
                int take = Math.Min(pcm.Length, packetBytes - stagedBytes);
                pcm[..take].CopyTo(staging.AsSpan(stagedBytes));
                stagedBytes += take;
                pcm = pcm[take..];
                if (stagedBytes == packetBytes)
                {
                    stagedBytes = 0;
                    RtpAudioOutboundStatus status = EmitPacketLocked(staging, packetSamples, now, SampleTicks(packetSamples));
                    if (status != RtpAudioOutboundStatus.Success)
                    {
                        return status;
                    }
                }
            }

            return RtpAudioOutboundStatus.Success;
        }

        /// <summary>Completes a partial staged packet with silence and encodes it.</summary>
        private void FlushStagingLocked(long now)
        {
            if (stagedBytes == 0)
            {
                return;
            }

            // The written part counts on the playback timeline; the padding does not.
            long written = SampleTicks(stagedBytes / bytesPerFrame);
            staging.AsSpan(stagedBytes).Clear();
            stagedBytes = 0;
            _ = EmitPacketLocked(staging, packetSamples, now, written);
        }

        /// <summary>
        /// Without scheduling: sends a partial packet its producer left behind, in the slot that follows the last one, not at the
        /// time of the write that found it.
        /// </summary>
        private void FlushStaleStagingLocked()
        {
            // As if it were that slot's time now, so no pause is put before it.
            FlushStagingLocked(unpacedHasSent ? unpacedNextDue : time.GetTimestamp());
        }

        /// <summary>Encodes one packet of PCM, <paramref name="realTicks"/> of it written: into the scheduling queue, or straight out without scheduling.</summary>
        private RtpAudioOutboundStatus EmitPacketLocked(ReadOnlySpan<byte> pcm, int samples, long now, long realTicks) =>
            paced
                ? EncodeRealLocked(new AudioFrameView(pcm, format, samples), realTicks)
                : SendUnpacedLocked(new AudioFrameView(pcm, format, samples), now, realTicks);

        /// <summary>Encodes written audio into the scheduling queue; its duration goes to the units the encoder produces from it.</summary>
        private RtpAudioOutboundStatus EncodeRealLocked(in AudioFrameView view, long realTicks = -1)
        {
            long ticks = realTicks < 0 ? SampleTicks(view.SamplesPerChannel) : realTicks;
            encodeRealTicks += ticks;
            RtpAudioOutboundStatus status = pump.Encode(view, enqueue);
            if (status != RtpAudioOutboundStatus.Success)
            {
                // Nothing of a refused frame reaches the queue.
                encodeRealTicks = Math.Max(0, encodeRealTicks - ticks);
            }

            return status;
        }

        /// <summary>Encodes and sends one frame now (no scheduling), and moves the wall-clock position of the timeline.</summary>
        /// <param name="view">The frame.</param>
        /// <param name="now">The time now.</param>
        /// <param name="realTicks">How much of the frame is written audio, which counts on the playback timeline; 0 for idle fill.</param>
        private RtpAudioOutboundStatus SendUnpacedLocked(in AudioFrameView view, long now, long realTicks)
        {
            if (comfortNoiseActive || (unpacedHasSent && now - unpacedNextDue > idleTicks))
            {
                // Audio after comfort noise, or after a pause longer than the talkspurt grace, starts a talkspurt: the
                // timestamp carries the pause (RFC 3551 section 4.1), so the sender report's line does not step.
                pump.NextTimestamp = unchecked(pump.NextTimestamp + UnitsSince(unpacedNextDue, now));
                pump.MarkNextPacket();
                unpacedNextDue = now;
                comfortNoiseActive = false;
            }

            RtpAudioOutboundStatus status = pump.ProcessFrame(view);
            if (status == RtpAudioOutboundStatus.Success)
            {
                lastSentTimestamp = now;
                long duration = (long)view.SamplesPerChannel * frequency / format.SampleRate;
                unpacedNextDue = (unpacedHasSent && unpacedNextDue >= now - idleTicks ? unpacedNextDue : now) + duration;
                unpacedHasSent = true;
            }

            if (status is RtpAudioOutboundStatus.Success)
            {
                AudioSentLocked(realTicks, unpacedNextDue);
                if (realTicks > 0 && observer is not null)
                {
                    // The ticker reports the drain once the producer stops.
                    EnsureTickerLocked();
                }
            }

            return status;
        }

        private void OnPacerTick()
        {
            try
            {
                lock (gate)
                {
                    if (disposed)
                    {
                        return;
                    }

                    long now = time.GetTimestamp();
                    SendDueLocked(now, inline: false);

                    // Aim the next tick at the next slot, so packets leave on time rather than on a
                    // fixed 10 ms grid that would round each one to the following tick.
                    TimeSpan next = NextTickLocked(now, PacerPeriod);
                    if (next != pacerPeriod)
                    {
                        // Under the gate: DisposeAsync marks the sink disposed under it before it disposes the timer.
                        pacerPeriod = next;
                        pacerTimer!.Change(next, next);
                    }
                }
            }
            catch (Exception exception)
            {
                PacingFailed(exception);
            }
        }

        // A timer callback must not throw; the first failure is logged, and the next tick tries again.
        private void PacingFailed(Exception exception)
        {
            if (!Volatile.Read(ref pacingFailed))
            {
                Volatile.Write(ref pacingFailed, true);
                AudioPipelineLog.PacingFailed(logger, exception);
            }
        }

        /// <summary>The time to the next thing due (a queued unit, an event slot, an idle fill), at most <paramref name="otherwise"/>.</summary>
        private TimeSpan NextTickLocked(long now, TimeSpan otherwise)
        {
            long due = long.MaxValue;
            if (eventStarted || pendingDigit is not null)
            {
                due = eventStarted ? eventNextDue : Math.Max(now, gapUntil);
            }

            if (!EventOwnsSlotsLocked())
            {
                if (paced && queueCount > 0)
                {
                    due = Math.Min(due, nextDue);
                }

                if (!paced && playbackActive)
                {
                    due = Math.Min(due, realEndDue + idleTicks + dueToleranceTicks);
                }

                if (IdleFillActiveLocked() && sending)
                {
                    long position = paced ? nextDue : unpacedNextDue;
                    due = Math.Min(due, idleFill == RtpIdleFill.Silence ? position + fillGraceTicks : comfortNoiseActive ? nextComfortNoise : position + idleTicks);
                }
            }

            if (due == long.MaxValue)
            {
                return otherwise;
            }

            return TimeSpan.FromTicks(Math.Clamp(
                (due - now) * TimeSpan.TicksPerSecond / frequency,
                TimeSpan.TicksPerMillisecond,
                Math.Min(otherwise.Ticks, PacerPeriod.Ticks)));
        }

        /// <summary>
        /// Sends what is due at <paramref name="now"/>: event slots, idle fill, and queued access units; with
        /// <paramref name="inline"/>, the first unit may be up to three quarters of its duration early, and the
        /// schedule moves to it.
        /// </summary>
        private void SendDueLocked(long now, bool inline)
        {
            bool progressed = ServiceEventsLocked(now);
            if (EventOwnsSlotsLocked())
            {
                // The audio queue waits while a digit owns the slots (pjmedia stream.c:1162-1192): nothing is lost,
                // and the audio's latency grows by the digit's length.
                if (progressed)
                {
                    SignalProgressLocked();
                }

                return;
            }

            if (sending && queueCount == 0)
            {
                if (stagedBytes > 0 && now - lastWriteTicks > slotTicks)
                {
                    // The producer stopped mid-packet: complete it with silence rather than hold it back.
                    fillRun++;
                    FlushStagingLocked(now);
                }
                else if (idleFill == RtpIdleFill.Silence && (!hasSent || now - nextDue > fillGraceTicks))
                {
                    // Encoded silence keeps RTP flowing for PBX RTP timeouts and NAT bindings (pjmedia
                    // stream.c:1218-1240 sends zero frames when there is nothing to send).
                    fillRun++;
                    if (stagedBytes > 0)
                    {
                        FlushStagingLocked(now);
                    }
                    else
                    {
                        _ = pump.Encode(new AudioFrameView(silence, format, slotSamples), enqueue);
                    }
                }
            }

            if (queueCount == 0 && !idle && now - nextDue > idleTicks)
            {
                // The producer stopped: the next frame begins a new talkspurt.
                idle = true;
            }

            if (queueCount == 0 && sending && (idle || !hasSent))
            {
                progressed |= SendComfortNoiseIfDueLocked(now, ref nextDue, ref hasSent);
            }

            while (queueCount > 0)
            {
                bool marker = false;
                uint jump = 0;
                if (idle)
                {
                    if (hasSent && now > nextDue)
                    {
                        // RFC 3551 section 4.1: the timestamp carries the pause, so the receiver plays it as silence.
                        jump = UnitsSince(nextDue, now);
                    }

                    marker = true;
                    idle = false;
                    nextDue = now;
                }
                else if (now < nextDue - dueToleranceTicks)
                {
                    if (!inline || now < nextDue - (queue[queueHead].Units * frequency * 3 / (4L * clockRate)))
                    {
                        break;
                    }

                    nextDue = now;
                }
                else if (now - nextDue > catchUpTicks)
                {
                    // Too far behind to catch up without a burst: move the schedule up instead. The timestamps go on without a
                    // gap, as no sound is missing, so the peer needs a report to know when this sound was sent: by the old one
                    // it would play the picture out of step.
                    nextDue = now;
                    RateSender?.RequestSenderReport();
                }

                QueuedUnit unit = queue[queueHead];
                queueHead = (queueHead + 1) % queue.Length;
                queueCount--;
                queuedUnits -= unit.Units;
                queuedRealTicks -= unit.RealTicks;
                RtpAudioOutboundStatus status = pump.WritePayload(unit.Data.AsSpan(0, unit.Length), unit.Units, marker, jump, unit.Level);
                if (status == RtpAudioOutboundStatus.Success)
                {
                    // The packet's RTP timestamp belongs to its slot in the schedule, not to the
                    // timer tick that sent it, so Sender Reports extrapolate from the schedule.
                    lastSentTimestamp = nextDue;
                    hasSent = true;
                    comfortNoiseActive = false;
                }

                nextDue += unit.Units * frequency / clockRate;
                AudioSentLocked(unit.RealTicks, nextDue);
                progressed = true;
                inline = false;
            }

            CheckDrainedLocked(now);
            if (progressed)
            {
                SignalProgressLocked();
            }
        }

        /// <summary>Gets the end of the written audio: sent, queued, staged, and still inside the encoder.</summary>
        private long WrittenTicksLocked() => sentTicks + queuedRealTicks + StagedTicksLocked() + encodeRealTicks;

        private long StagedTicksLocked() => bytesPerFrame == 0 ? 0 : SampleTicks(stagedBytes / bytesPerFrame);

        private long SampleTicks(int samples) => (long)samples * TimeSpan.TicksPerSecond / format.SampleRate;

        /// <summary>Moves the playback timeline past <paramref name="realTicks"/> of written audio just sent, whose slot ends at <paramref name="endDue"/>.</summary>
        private void AudioSentLocked(long realTicks, long endDue)
        {
            if (realTicks <= 0)
            {
                return;
            }

            if (!playbackActive)
            {
                playbackActive = true;
                observer?.OnPlaybackStarted(TimeSpan.FromTicks(sentTicks));
            }

            sentTicks += realTicks;
            realEndDue = endDue;
            observer?.OnPlaybackProgress(TimeSpan.FromTicks(sentTicks));
        }

        /// <summary>Reports the drain once no written audio is left and the last of it has had its slot, plus the talkspurt grace.</summary>
        private void CheckDrainedLocked(long now)
        {
            if (!playbackActive || queuedRealTicks > 0 || stagedBytes > 0 || now - realEndDue <= idleTicks)
            {
                return;
            }

            if (encodeRealTicks > 0)
            {
                // Rounding between sample and clock units can leave a sliver unassigned; it went out with the last unit.
                sentTicks += encodeRealTicks;
                encodeRealTicks = 0;
                observer?.OnPlaybackProgress(TimeSpan.FromTicks(sentTicks));
            }

            playbackActive = false;
            observer?.OnPlaybackDrained(TimeSpan.FromTicks(sentTicks));
        }

        /// <summary>Copies one encoded access unit into the next queue slot, growing the slots when they are all in use.</summary>
        private bool EnqueueLocked(in EncodedAudioFrameView frame)
        {
            if (frame.Data.Length > unitBytes ||
                !RtpAudioOutboundPump.TryGetTimestampUnits(frame.Duration, Binding.EncodedFormat, out uint units))
            {
                return false;
            }

            if (queueCount == queue.Length)
            {
                GrowQueueLocked();
            }

            QueuedUnit unit = queue[(queueHead + queueCount) % queue.Length];
            frame.Data.CopyTo(unit.Data);
            unit.Length = frame.Data.Length;
            unit.Units = units;
            unit.Level = pump.MeasuredLevel;

            // Written audio the encoder took in goes to the units it produces, in order; idle fill carries none.
            long real = Math.Min(encodeRealTicks, units * TimeSpan.TicksPerSecond / clockRate);
            unit.RealTicks = real;
            encodeRealTicks -= real;
            queuedRealTicks += real;
            queueCount++;
            queuedUnits += units;
            return true;
        }

        private void GrowQueueLocked()
        {
            var grown = new QueuedUnit[Math.Max(16, queue.Length * 2)];
            for (int i = 0; i < queueCount; i++)
            {
                grown[i] = queue[(queueHead + i) % queue.Length];
            }

            for (int i = queueCount; i < grown.Length; i++)
            {
                grown[i] = new QueuedUnit(unitBytes);
            }

            queue = grown;
            queueHead = 0;
        }

        private void ClearQueueLocked()
        {
            queueHead = 0;
            queueCount = 0;
            queuedUnits = 0;
            queuedRealTicks = 0;
        }

        private Task WaitForProgressLocked() =>
            (progress ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        private void SignalProgressLocked()
        {
            if (progress is { } waiting)
            {
                progress = null;
                waiting.TrySetResult();
            }
        }

        /// <summary>RTP units of the sending clock between two timestamps (0 when <paramref name="to"/> is not later).</summary>
        private uint UnitsSince(long from, long to) =>
            to <= from ? 0 : (uint)Math.Min(uint.MaxValue / 2, Math.Round((double)(to - from) * clockRate / frequency));

        private static bool FormatsMatch(in AudioFormat actual, in AudioFormat expected) =>
            actual.SampleFormat == expected.SampleFormat &&
            actual.SampleRate == expected.SampleRate &&
            actual.ChannelCount == expected.ChannelCount;

        private long Ticks(TimeSpan duration) =>
            (long)(duration.TotalSeconds * frequency);

        /// <summary>One encoded access unit waiting to be sent, in a reused buffer.</summary>
        private sealed class QueuedUnit
        {
            public QueuedUnit(int capacity) => Data = new byte[capacity];

            public byte[] Data { get; }

            public int Length { get; set; }

            public uint Units { get; set; }

            /// <summary>Gets or sets the RFC 6464 level of the audio the unit was encoded from.</summary>
            public RtpAudioLevel Level { get; set; }

            /// <summary>Gets or sets how much of the unit is written audio, in TimeSpan ticks; 0 for idle fill.</summary>
            public long RealTicks { get; set; }
        }

        /// <summary>Receives the encoder's access units into the scheduling queue.</summary>
        private sealed class EncodeQueueSink(OutboundAudioSink owner) : IEncodedAudioFrameViewSink
        {
            public bool TryWrite(in EncodedAudioFrameView frame) => owner.EnqueueLocked(frame);
        }
    }
}

/// <summary>The packet-time rules outbound RTP audio follows.</summary>
internal static class RtpSendPacketTime
{
    /// <summary>
    /// Clamps a requested packet time to what the codec, the remote <c>a=maxptime</c>, and the sender's payload budget
    /// allow: a multiple of 10 ms from 10 to 200 ms (rounded down); for Opus 10, 20, 40, or 60 ms (RFC 7587
    /// section 4.2); for fixed-rate codecs (G.711, L16) the largest that keeps the payload within
    /// <paramref name="payloadBudget"/> bytes, at least 10 ms (L16 splits larger frames into several packets).
    /// </summary>
    public static TimeSpan Clamp(TimeSpan requested, TimeSpan? maxPacketTime, in EncodedAudioFormat codec, int payloadBudget)
    {
        int milliseconds = (int)Math.Clamp(requested.Ticks / TimeSpan.TicksPerMillisecond / 10 * 10, 10, 200);
        if (maxPacketTime is { } max && max >= TimeSpan.FromMilliseconds(10))
        {
            milliseconds = Math.Min(milliseconds, (int)(max.Ticks / TimeSpan.TicksPerMillisecond / 10 * 10));
        }

        if (codec.Encoding == AudioEncoding.Opus)
        {
            milliseconds = milliseconds >= 60 ? 60 : milliseconds >= 40 ? 40 : milliseconds >= 20 ? 20 : 10;
            return TimeSpan.FromMilliseconds(milliseconds);
        }

        int bytesPerSample = codec.Encoding is AudioEncoding.L16 or AudioEncoding.L16LittleEndian ? 2 : 1;
        long bytesPer10Ms = (long)codec.SampleRate / 100 * codec.ChannelCount * bytesPerSample;
        while (milliseconds > 10 && bytesPer10Ms * (milliseconds / 10) > payloadBudget)
        {
            milliseconds -= 10;
        }

        return TimeSpan.FromMilliseconds(milliseconds);
    }
}
