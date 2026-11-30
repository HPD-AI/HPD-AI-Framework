#nullable enable

using System.Buffers.Binary;
using System.Diagnostics;
using System.Threading.Tasks.Sources;
using HPD.Audio.Calls;
using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Media.Rtp.Audio;

namespace HPD.Audio.Rtp;

public sealed partial class RtpAudioSession
{
    /// <summary>
    /// The DTMF and idle-fill half of the outbound sink: RFC 4733 events and in-band tones driven one packet-time
    /// slot at a time, comfort noise, and the ticker that drives them without pacing.
    /// </summary>
    private sealed partial class OutboundAudioSink
    {
        private static readonly TimeSpan IdleTickerPeriod = TimeSpan.FromMilliseconds(100);
        private static readonly long ComfortNoiseRefreshTicks = StopwatchTicks(TimeSpan.FromSeconds(1));
        private static readonly long LevelWindowTicks = StopwatchTicks(TimeSpan.FromSeconds(1));
        private static readonly TimeSpan MinInBandGap = TimeSpan.FromMilliseconds(40);

        private readonly RtpDtmfOptions dtmf;
        private readonly RtpIdleFill idleFill;
        private readonly RtpTelephoneEventSender events = new();
        private DtmfToneGenerator? tones;
        private short[] toneSamples = [];
        private byte[] tonePcm = [];

        // The digit waiting for or in its slots (one reused request: calls run one at a time), and the run of slots it owns.
        private readonly DigitRequest digitRequest = new();
        private DigitRequest? pendingDigit;
        private long gapUntil;
        private DtmfPath eventPath;
        private bool eventStarted;
        private bool eventSuppress;
        private bool mixedClock;
        private byte eventPayloadType;
        private int eventClockRate;
        private uint eventStartTimestamp;
        private int eventSlots;
        private long eventNextDue;
        private long toneSamplesLeft;
        private long generatorBacklog;
        private long suppressedFrames;

        // Comfort noise: active while idle, refreshed every second, at the quietest recent level.
        private bool comfortNoiseActive;
        private long nextComfortNoise;
        private double quietestRms = double.MaxValue;
        private double previousQuietestRms = double.MaxValue;
        private long levelWindowStart;

        /// <summary>How the current digit is sent.</summary>
        private enum DtmfPath
        {
            None,
            Rfc4733,
            InBand
        }

        /// <summary>Gets the number of outbound frames dropped because a digit owned their slots (without pacing).</summary>
        public long SuppressedFrames
        {
            get
            {
                lock (gate)
                {
                    return suppressedFrames;
                }
            }
        }

        /// <summary>Gets a value indicating whether a digit can be sent now: the session sends and a DTMF path is negotiated.</summary>
        public bool CanSendDtmf
        {
            get
            {
                lock (gate)
                {
                    return !disposed && sending && ResolvePathLocked(null) != DtmfPath.None;
                }
            }
        }

        /// <summary>
        /// Starts one digit, after the inter-digit gap that follows the previous one. The task completes after the
        /// digit's last RFC 4733 end packet, or when its in-band tone has been rendered; it fails when the digit is
        /// ended early by dispose or a direction change, or cancelled (<see cref="CancelPendingDigit"/>) before it began.
        /// Calls must not overlap: the session's semaphore runs them one at a time, which lets one request be reused.
        /// </summary>
        /// <param name="digit">The digit.</param>
        /// <param name="tone">The tone duration.</param>
        public ValueTask SendDigit(DtmfDigit digit, TimeSpan tone)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, typeof(RtpAudioSession));
                if (!sending)
                {
                    throw new InvalidOperationException("The session does not send; DTMF cannot be sent.");
                }

                DtmfPath path = ResolvePathLocked((byte)digit);
                if (path == DtmfPath.None)
                {
                    throw new NotSupportedException(
                        $"The digit {DtmfDigits.ToChar(digit)} cannot be sent: neither a telephone-event payload type that carries it nor an in-band capable codec (G.711, L16) is negotiated, or the DTMF mode forbids it.");
                }

                DigitRequest request = digitRequest;
                ValueTask done = request.Start(digit, tone, path);
                pendingDigit = request;
                if (eventStarted && eventPath == DtmfPath.InBand && path == DtmfPath.InBand)
                {
                    // The generator is still rendering the previous digit's gap: queue straight behind it.
                    EnqueueToneLocked(request);
                }

                long now = Stopwatch.GetTimestamp();
                if (paced)
                {
                    SendDueLocked(now, inline: false);
                }
                else
                {
                    EnsureTickerLocked();
                    ServiceUnpacedLocked(now);
                    SetTickerPeriodLocked(NextTickLocked(Stopwatch.GetTimestamp(), PacerPeriod));
                }

                return done;
            }
        }

        /// <summary>
        /// Drops the pending digit if it has not begun yet (it is still waiting for the inter-digit gap or its first
        /// slot), failing its task with <see cref="OperationCanceledException"/>. A digit that has begun finishes.
        /// </summary>
        public void CancelPendingDigit(CancellationToken cancellationToken)
        {
            lock (gate)
            {
                if (pendingDigit is { Begun: false } waiting)
                {
                    pendingDigit = null;
                    waiting.Fail(new OperationCanceledException(cancellationToken));
                }
            }
        }

        /// <summary>
        /// Ends a digit in progress at once, as on close (pjmedia <c>forced_last</c>, <c>stream.c:865,907-909</c>): its
        /// remaining end packets go out back to back with the duration already reported.
        /// </summary>
        public void EndDtmfNow(Exception reason)
        {
            lock (gate)
            {
                EndDtmfNowLocked(reason);
            }
        }

        private DtmfPath ResolvePathLocked(byte? code)
        {
            bool events = map.SendTelephoneEvent is { } format && (code is not { } value ? !format.Events.IsEmpty : format.Events.Contains(value));
            bool tonesCapable = Binding.EncodedFormat.Encoding is AudioEncoding.Pcmu or AudioEncoding.Pcma or AudioEncoding.L16 or AudioEncoding.L16LittleEndian;
            return dtmf.Mode switch
            {
                RtpDtmfMode.Auto => events ? DtmfPath.Rfc4733 : tonesCapable ? DtmfPath.InBand : DtmfPath.None,
                RtpDtmfMode.Rfc4733 => events ? DtmfPath.Rfc4733 : DtmfPath.None,
                RtpDtmfMode.InBand => tonesCapable ? DtmfPath.InBand : DtmfPath.None,
                _ => DtmfPath.None
            };
        }

        /// <summary>Gets whether a digit owns the slots, so outbound audio waits (paced) or is dropped (unpaced).</summary>
        private bool EventOwnsSlotsLocked() => eventStarted && eventSuppress;

        private bool IdleFillActiveLocked() =>
            idleFill == RtpIdleFill.Silence || (idleFill == RtpIdleFill.ComfortNoise && map.SendComfortNoisePayloadType is not null);

        /// <summary>Sends the event slots due at <paramref name="now"/>, starting the pending digit's run when there is none.</summary>
        /// <returns>True when a slot was sent.</returns>
        private bool ServiceEventsLocked(long now)
        {
            if (!eventStarted)
            {
                // The next digit waits out the inter-digit gap after the previous one's last end packet.
                if (pendingDigit is null || !sending || now < gapUntil)
                {
                    return false;
                }

                BeginRunLocked(now);
            }

            bool progressed = false;
            while (eventStarted)
            {
                if (now < eventNextDue - DueToleranceTicks)
                {
                    break;
                }

                if (now - eventNextDue > CatchUpTicks)
                {
                    eventNextDue = now;
                }

                SendEventSlotLocked();
                progressed = true;
            }

            return progressed;
        }

        /// <summary>Places the pending digit on the audio timeline and starts its run of slots.</summary>
        private void BeginRunLocked(long now)
        {
            DigitRequest request = pendingDigit!;
            request.Begun = true;
            eventPath = request.Path;
            eventSlots = 0;
            uint jump = 0;
            bool audioIdle;
            if (paced)
            {
                audioIdle = !hasSent || idle || (queueCount == 0 && now - nextDue > IdleTicks);
                if (audioIdle && hasSent)
                {
                    jump = UnitsSince(nextDue, now);
                }
            }
            else
            {
                audioIdle = !unpacedHasSent || now - unpacedNextDue > IdleTicks;
                if (audioIdle && unpacedHasSent)
                {
                    jump = UnitsSince(unpacedNextDue, now);
                }
            }

            if (eventPath == DtmfPath.Rfc4733)
            {
                RtpTelephoneEventFormat format = map.SendTelephoneEvent!.Value;
                eventPayloadType = format.PayloadType;
                eventClockRate = format.ClockRate;

                // Opus at 48 kHz with telephone-event/8000 (older Asterisk): the start timestamp comes from the audio
                // timeline, durations count in the event clock, and audio is always suppressed, because interleaved
                // audio and events on different clocks break those receivers (livekit/sip media_pipeline.go:300-310).
                mixedClock = eventClockRate != clockRate;
                eventSuppress = dtmf.SuppressAudioDuringEvents || mixedClock;
            }
            else
            {
                // In-band tones are the audio.
                mixedClock = false;
                eventSuppress = true;
            }

            eventStartTimestamp = unchecked(pump.NextTimestamp + jump);
            if (eventSuppress)
            {
                pump.NextTimestamp = eventStartTimestamp;
                eventNextDue = paced && !audioIdle ? Math.Max(nextDue, now - CatchUpTicks) : now;
                if (paced)
                {
                    hasSent = true;
                    idle = false;
                }
                else
                {
                    // Audio staged before the digit would play after it, out of place: drop it with the digit's slots.
                    stagedBytes = 0;
                }
            }
            else
            {
                // Interleaved: events run on their own schedule beside the audio, which carries on.
                eventNextDue = now;
            }

            comfortNoiseActive = false;
            eventStarted = true;
            if (eventPath == DtmfPath.Rfc4733)
            {
                int packetUnits = (int)Math.Max(1, RtpTelephoneEventSender.ToUnits(slot, eventClockRate));
                long durationUnits = Math.Max(1, RtpTelephoneEventSender.ToUnits(request.Tone, eventClockRate));
                events.Start((byte)request.Digit, eventStartTimestamp, packetUnits, durationUnits, dtmf.Volume, dtmf.EndPacketCount);
            }
            else
            {
                if (audioIdle)
                {
                    pump.MarkNextPacket();
                }

                EnqueueToneLocked(request);
            }
        }

        private void EnqueueToneLocked(DigitRequest request)
        {
            if (tones is null)
            {
                TimeSpan gap = dtmf.InterDigitGap < MinInBandGap ? MinInBandGap : dtmf.InterDigitGap;
                tones = new DtmfToneGenerator(format.SampleRate, format.ChannelCount, new DtmfToneOptions { Gap = gap });
            }

            if (toneSamples.Length != slotSamples * format.ChannelCount)
            {
                toneSamples = new short[slotSamples * format.ChannelCount];
                tonePcm = new byte[slotSamples * bytesPerFrame];
            }

            tones.Enqueue(request.Digit, request.Tone);
            request.Begun = true;

            // The digit's tone is out once what the generator still holds (a previous gap) and the tone are rendered.
            long tone = Math.Max(1, (long)Math.Round(request.Tone.TotalSeconds * format.SampleRate));
            toneSamplesLeft = generatorBacklog + tone;
            generatorBacklog += tone + (long)Math.Round(tones.Options.Gap.TotalSeconds * format.SampleRate);
            request.Enqueued = true;
        }

        /// <summary>Sends one slot of the current run: one RFC 4733 packet, or one packet time of tone audio.</summary>
        private void SendEventSlotLocked()
        {
            if (eventPath == DtmfPath.Rfc4733)
            {
                if (!events.TryGetNextPacket(out RtpTelephoneEventPacket packet))
                {
                    FinishRunLocked();
                    return;
                }

                WriteEventLocked(packet);
                lastSentTimestamp = eventNextDue;
                eventNextDue += slotTicks;
                if (packet.IsLast)
                {
                    FinishRunLocked();
                }

                return;
            }

            DtmfToneGenerator generator = tones!;
            if (pendingDigit is { Enqueued: false } next)
            {
                EnqueueToneLocked(next);
            }

            // The buffers were sized for the slot when the digit was queued, which a renegotiation may since have changed.
            int samples = toneSamples.Length / format.ChannelCount;
            int frames = generator.Render(toneSamples);
            generatorBacklog = Math.Max(0, generatorBacklog - frames);
            toneSamples.AsSpan(frames * format.ChannelCount).Clear();
            for (int i = 0; i < toneSamples.Length; i++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(tonePcm.AsSpan(i * 2), toneSamples[i]);
            }

            if (pendingDigit is { } digit)
            {
                toneSamplesLeft -= samples;
                if (toneSamplesLeft <= 0)
                {
                    // The tone is out; the gap the generator renders next still owns the slots.
                    pendingDigit = null;
                    digit.Succeed();
                }
            }

            RtpAudioOutboundStatus status = pump.ProcessFrame(new AudioFrameView(tonePcm, format, samples), scratch);
            if (status == RtpAudioOutboundStatus.KeyExpired)
            {
                keyExpired();
            }

            lastSentTimestamp = eventNextDue;
            eventSlots++;
            eventNextDue += slotTicks;
            if (!generator.IsActive && pendingDigit is null)
            {
                FinishRunLocked();
            }
        }

        /// <summary>Writes one telephone-event packet with the audio stream's SSRC, sequence counter, and protector.</summary>
        private void WriteEventLocked(in RtpTelephoneEventPacket packet)
        {
            uint timestamp = packet.Timestamp;
            if (mixedClock && timestamp != eventStartTimestamp)
            {
                // A long event's later segment: its offset counts in the event clock; the timestamp in the audio clock.
                uint offset = unchecked(timestamp - eventStartTimestamp);
                timestamp = unchecked(eventStartTimestamp + (uint)((long)offset * clockRate / eventClockRate));
            }

            Span<byte> payload = stackalloc byte[RtpTelephoneEvent.Size];
            _ = packet.Event.TryWrite(payload);
            uint timeline = unchecked(eventStartTimestamp + (uint)((long)eventSlots * slotUnits));
            RtpAudioOutboundStatus status = pump.WriteEventPacket(eventPayloadType, payload, timestamp, packet.Marker, scratch, timeline);
            if (status == RtpAudioOutboundStatus.KeyExpired)
            {
                keyExpired();
            }

            eventSlots++;
        }

        /// <summary>Ends the run: the audio timeline continues after the slots the digit used, without a marker.</summary>
        private void FinishRunLocked()
        {
            if (eventSuppress && eventPath == DtmfPath.Rfc4733)
            {
                // pjmedia stream.c:1183-1190: the timeline moves past every slot the event used.
                pump.NextTimestamp = unchecked(eventStartTimestamp + (uint)((long)eventSlots * slotUnits));
            }

            if (eventSuppress)
            {
                if (paced)
                {
                    nextDue = eventNextDue;
                    hasSent = true;
                    idle = false;
                }
                else
                {
                    unpacedNextDue = eventNextDue;
                    unpacedHasSent = true;
                }
            }

            DtmfPath ended = eventPath;
            eventStarted = false;
            eventPath = DtmfPath.None;
            if (ended == DtmfPath.Rfc4733)
            {
                // The next digit follows after the gap (in-band tones carry their gap in the generator).
                gapUntil = eventNextDue - slotTicks + StopwatchTicks(dtmf.InterDigitGap);
                if (pendingDigit is { Path: DtmfPath.Rfc4733, Begun: true } finished)
                {
                    // The call returns after the last end packet.
                    pendingDigit = null;
                    finished.Succeed();
                }
            }

            SignalProgressLocked();
        }

        private void EndDtmfNowLocked(Exception reason)
        {
            if (eventStarted)
            {
                if (eventPath == DtmfPath.Rfc4733)
                {
                    events.EndNow();
                    while (events.TryGetNextPacket(out RtpTelephoneEventPacket packet))
                    {
                        WriteEventLocked(packet);
                        eventNextDue += slotTicks;
                    }
                }
                else
                {
                    tones?.Clear();
                    generatorBacklog = 0;
                }

                DigitRequest? interrupted = pendingDigit;
                pendingDigit = null;
                FinishRunLocked();
                interrupted?.Fail(reason);
            }
            else if (pendingDigit is { } waiting)
            {
                pendingDigit = null;
                waiting.Fail(reason);
            }
        }

        /// <summary>Without pacing: event slots, then idle fill, as the ticker finds them due.</summary>
        private void ServiceUnpacedLocked(long now)
        {
            _ = ServiceEventsLocked(now);
            CheckDrainedLocked(now);
            if (EventOwnsSlotsLocked() || !sending || disposed)
            {
                return;
            }

            if (idleFill == RtpIdleFill.Silence)
            {
                if (!unpacedHasSent || now - unpacedNextDue > fillGraceTicks)
                {
                    if (stagedBytes > 0)
                    {
                        FlushStagingLocked(now);
                    }
                    else if (SendUnpacedLocked(new AudioFrameView(silence, format, slotSamples), now, realTicks: 0) == RtpAudioOutboundStatus.KeyExpired)
                    {
                        keyExpired();
                    }
                }
            }
            else if (idleFill == RtpIdleFill.ComfortNoise && (!unpacedHasSent || now - unpacedNextDue > IdleTicks))
            {
                _ = SendComfortNoiseIfDueLocked(now, ref unpacedNextDue, ref unpacedHasSent);
            }
        }

        /// <summary>
        /// Sends an RFC 3389 comfort-noise packet when idling starts and every second after, when comfort noise is the
        /// idle fill and negotiated. Its timestamp is the timeline position now; the timeline itself does not move,
        /// so the next audio packet's timestamp carries the whole pause.
        /// </summary>
        private bool SendComfortNoiseIfDueLocked(long now, ref long position, ref bool started)
        {
            if (idleFill != RtpIdleFill.ComfortNoise || map.SendComfortNoisePayloadType is not { } payloadType)
            {
                return false;
            }

            if (comfortNoiseActive && now < nextComfortNoise)
            {
                return false;
            }

            if (!started)
            {
                // Nothing sent yet: the timeline starts here.
                position = now;
                started = true;
            }

            Span<byte> payload = stackalloc byte[1];
            _ = RtpComfortNoisePayload.TryWrite(ComfortNoiseLevelLocked(), ReadOnlySpan<byte>.Empty, payload, out int length);
            uint timestamp = unchecked(pump.NextTimestamp + UnitsSince(position, now));
            RtpAudioOutboundStatus status = pump.WriteEventPacket(payloadType, payload[..length], timestamp, marker: false, scratch, timestamp);
            if (status == RtpAudioOutboundStatus.KeyExpired)
            {
                keyExpired();
            }

            lastSentTimestamp = now;
            nextComfortNoise = comfortNoiseActive && now - nextComfortNoise < CatchUpTicks ? nextComfortNoise + ComfortNoiseRefreshTicks : now + ComfortNoiseRefreshTicks;
            comfortNoiseActive = true;
            return true;
        }

        /// <summary>Tracks the quietest packet-sized stretch of written audio over the last second or two: the background level.</summary>
        private void ObserveLevelLocked(ReadOnlySpan<byte> pcm)
        {
            if (idleFill != RtpIdleFill.ComfortNoise)
            {
                return;
            }

            long now = Stopwatch.GetTimestamp();
            if (now - levelWindowStart > LevelWindowTicks)
            {
                previousQuietestRms = quietestRms;
                quietestRms = double.MaxValue;
                levelWindowStart = now;
            }

            double sum = 0;
            int count = 0;
            for (int offset = 0; offset + 1 < pcm.Length; offset += bytesPerFrame)
            {
                double sample = BinaryPrimitives.ReadInt16LittleEndian(pcm[offset..]);
                sum += sample * sample;
                count++;
            }

            if (count > 0)
            {
                quietestRms = Math.Min(quietestRms, Math.Sqrt(sum / count));
            }
        }

        /// <summary>The comfort-noise level in -dBov (RFC 3389 section 3): the background level, or 127 (silence) before any audio.</summary>
        private byte ComfortNoiseLevelLocked()
        {
            double rms = Math.Min(quietestRms, previousQuietestRms);
            if (rms == double.MaxValue || rms < 1)
            {
                return RtpComfortNoisePayload.MaxLevel;
            }

            double level = -20 * Math.Log10(rms / ComfortNoiseGenerator.FullScaleRms);
            return (byte)Math.Clamp(Math.Round(level), 0, RtpComfortNoisePayload.MaxLevel);
        }

        private void EnsureTickerLocked()
        {
            if (ticker is not null || disposed)
            {
                return;
            }

            tickerPeriod = PacerPeriod;
            ticker = new PeriodicTimer(PacerPeriod);
            tickerLoop = TickerLoopAsync(ticker);
        }

        private void SetTickerPeriodLocked(TimeSpan period)
        {
            if (ticker is not null && period != tickerPeriod)
            {
                tickerPeriod = period;
                ticker.Period = period;
            }
        }

        private async Task TickerLoopAsync(PeriodicTimer timer)
        {
            // No token: disposing the timer ends the wait, which keeps the wait allocation-free.
            while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
            {
                lock (gate)
                {
                    if (disposed)
                    {
                        return;
                    }

                    long now = Stopwatch.GetTimestamp();
                    ServiceUnpacedLocked(now);
                    bool busy = eventStarted || pendingDigit is not null || (IdleFillActiveLocked() && sending) || playbackActive;
                    SetTickerPeriodLocked(NextTickLocked(Stopwatch.GetTimestamp(), busy ? PacerPeriod : IdleTickerPeriod));
                }
            }
        }

        /// <summary>
        /// The digit handed to the sink: what to send, how, and the reusable completion its caller awaits, so a digit
        /// allocates no task.
        /// </summary>
        private sealed class DigitRequest : IValueTaskSource
        {
            private ManualResetValueTaskSourceCore<bool> core = new() { RunContinuationsAsynchronously = true };
            private bool armed;

            public DtmfDigit Digit { get; private set; }

            public TimeSpan Tone { get; private set; }

            public DtmfPath Path { get; private set; }

            /// <summary>Gets or sets whether the in-band generator holds the digit.</summary>
            public bool Enqueued { get; set; }

            /// <summary>Gets or sets whether the digit took its first slot (or the generator holds it); it then finishes.</summary>
            public bool Begun { get; set; }

            public ValueTask Start(DtmfDigit digit, TimeSpan tone, DtmfPath path)
            {
                Digit = digit;
                Tone = tone;
                Path = path;
                Enqueued = false;
                Begun = false;
                core.Reset();
                armed = true;
                return new ValueTask(this, core.Version);
            }

            public void Succeed()
            {
                if (armed)
                {
                    armed = false;
                    core.SetResult(true);
                }
            }

            public void Fail(Exception error)
            {
                if (armed)
                {
                    armed = false;
                    core.SetException(error);
                }
            }

            public void GetResult(short token) => core.GetResult(token);

            public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

            public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
                core.OnCompleted(continuation, state, token, flags);
        }
    }
}
