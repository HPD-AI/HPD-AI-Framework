#nullable enable

using System.Buffers;
using System.Net.WebSockets;
using System.Threading.Tasks.Sources;
using HPD.Audio.Calls;
using HPD.Audio.Codecs;
using HPD.Audio.Codecs.G711;
using HPD.Audio.Primitives;

namespace HPD.Audio.Carriers;

/// <summary>
/// The call's outbound audio and the only writer to its socket. Writes are regrouped into
/// frame-duration units and G.711-encoded into reused slots; one sender task paces them to the
/// carrier and sends control messages (clear, marks, hang-up) ahead of media.
/// </summary>
/// <remarks>
/// <para>
/// The carrier buffers what it receives and plays it in real time, so the sender keeps that buffer
/// near <see cref="CarrierAudioCallOptions.PlayoutLead"/>: it sends media while the estimated carrier
/// buffer is below the lead. The estimate starts from the local clock at each talkspurt and is
/// corrected by marks: during continuous output a mark named <c>hpd-{n}</c> goes out after every
/// 200 ms of audio, and once the audio stops (nothing to send for 60 ms); its echo says the
/// carrier has played everything sent before it, and an echo about once a second re-anchors the
/// estimate, which cancels clock drift between the two sides.
/// Without echoes the local estimate stands.
/// </para>
/// <para>
/// The sink tracks playback (<see cref="IAudioPlaybackTracker"/>). When the protocol has marks the
/// played position is what the carrier confirmed (<see cref="AudioPlaybackAccuracy.CarrierConfirmed"/>):
/// it moves on each echo, so it lags the carrier by at most about 200 ms, and a playback mark sends a
/// carrier mark at its position and is reached on that mark's echo. Without marks the played position
/// is what was sent (<see cref="AudioPlaybackAccuracy.Sent"/>). The timeline counts everything queued
/// here in order, the DTMF tones the call queues behind the audio included. A clear sends the
/// carrier's clear and reports the cut as the last confirmed position plus the time played since by
/// the local estimate, at most what was sent; the audio the carrier dropped leaves the timeline.
/// </para>
/// <para>
/// The steady state does not allocate: slots, the message buffer, and the wake-up are reused.
/// <see cref="TryWriteUnitOrWait"/> queues a DTMF tone and its gap in one step and lets that one writer
/// wait for room on a reused signal, so digits stay whole and a long run of them under backpressure
/// does not allocate per frame either.
/// </para>
/// </remarks>
internal sealed class CarrierOutboundSink : IClearableAudioSink, IAudioPlaybackTracker
{
    private const string MarkPrefix = "hpd-";
    private const int MaxRoutineMarksPending = 64;
    private static readonly TimeSpan IdlePoll = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan MinWait = TimeSpan.FromMilliseconds(1);
    private static readonly TimeSpan FlushSafety = TimeSpan.FromSeconds(5);

    // How long the queue stays empty before the audio counts as stopped and gets its closing mark: long enough that a
    // real-time producer's timer jitter does not end a talkspurt.
    private static readonly TimeSpan StopAfter = TimeSpan.FromMilliseconds(60);

    private readonly WebSocket socket;
    private readonly ICarrierProtocol protocol;
    private readonly TimeProvider time;
    private readonly AudioEncoding encoding;
    private readonly AudioFormat format;
    private readonly int rate;
    private readonly int frameSamples;
    private readonly long leadSamples;
    private readonly long maxQueuedSamples;
    private readonly long markIntervalSamples;
    private readonly ArrayBufferWriter<byte> message = new(4096);
    private readonly WakeSignal wake;
    private readonly RoomSignal room = new();
    private readonly object gate = new();
    private readonly Task loop;

    // Queue of committed slots (media and flush marks) plus a partly filled media slot after them.
    private Slot[] ring;
    private int head;
    private int count;
    private long queuedSamples;
    private int partialSamples;

    // The carrier buffer model, in samples: played(now) = min(sent, anchorPlayed + elapsed since anchor).
    private long sentSamples;
    private long anchorTimestamp;
    private long anchorPlayed;
    private long samplesSinceMark;
    private bool driftMarkDue;
    private bool marksSupported;
    private readonly bool clearSupported;
    private readonly long stopTimestampTicks;
    private readonly long anchorEchoIntervalTicks;
    private long anchorEchoTimestamp;
    private bool anchoredByEcho;

    // The playback timeline, in samples: what was sent minus what clears dropped from the carrier's buffer.
    private IAudioPlaybackObserver? observer;
    private long discardedSamples;
    private long confirmedTimeline;
    private bool playbackActive;
    private long lastMediaTimestamp;

    // Marks sent and not yet echoed, oldest first.
    private PendingMark[] pending = new PendingMark[8];
    private int pendingHead;
    private int pendingCount;
    private long nextMarkId = 1;

    private bool clearPending;
    private bool hangUpPending;
    private bool stopping;
    private bool stopped;
    private bool completed;
    private bool disposed;
    private TaskCompletionSource? progress;

    private long mediaMessagesSent;
    private long marksSent;
    private long marksAcknowledged;

    public CarrierOutboundSink(WebSocket socket, ICarrierProtocol protocol, AudioEncoding encoding, int carrierRate, CarrierAudioCallOptions options)
    {
        this.socket = socket;
        this.protocol = protocol;
        this.encoding = encoding;
        time = options.TimeProvider;
        rate = carrierRate;
        format = new AudioFormat { SampleRate = carrierRate, ChannelCount = 1, SampleFormat = AudioSampleFormat.Pcm16 };
        frameSamples = ToSamples(options.FrameDuration);
        leadSamples = ToSamples(options.PlayoutLead);
        maxQueuedSamples = Math.Max(frameSamples, ToSamples(options.MaxQueuedDuration));
        markIntervalSamples = carrierRate / 5;
        anchorEchoIntervalTicks = time.TimestampFrequency;
        stopTimestampTicks = (long)(Math.Max(3 * options.FrameDuration.TotalSeconds, StopAfter.TotalSeconds) * time.TimestampFrequency);
        ring = new Slot[(int)((maxQueuedSamples + frameSamples - 1) / frameSamples) + 4];
        for (int i = 0; i < ring.Length; i++)
        {
            ring[i] = new Slot(frameSamples);
        }

        // Whether the carrier has marks and can clear decides how playback is tracked; the sender is not running yet.
        var probe = new ArrayBufferWriter<byte>(256);
        marksSupported = protocol.TryWriteMark("hpd-0", probe, out _);
        probe.ResetWrittenCount();
        clearSupported = protocol.TryWriteClear(probe, out _);

        wake = new WakeSignal(time);
        loop = Task.Run(RunAsync);
    }

    private enum WriteResult
    {
        Accepted,
        Full,
        Rejected
    }

    private enum Next
    {
        Wait,
        Send,
        Stop
    }

    public AudioFormat? PreferredFormat => format;

    public AudioSinkState State => disposed ? AudioSinkState.Disposed : completed ? AudioSinkState.Completed : AudioSinkState.Open;

    /// <summary>Gets the audio queued locally, waiting for a whole frame, and buffered at the carrier.</summary>
    public TimeSpan QueuedDuration
    {
        get
        {
            lock (gate)
            {
                return ToDuration(queuedSamples + partialSamples + BufferedLocked(time.GetTimestamp()));
            }
        }
    }

    public long MediaMessagesSent => Interlocked.Read(ref mediaMessagesSent);

    public long MarksSent => Interlocked.Read(ref marksSent);

    public long MarksAcknowledged => Interlocked.Read(ref marksAcknowledged);

    /// <summary>Gets the estimated audio buffered at the carrier, or null before any audio was sent.</summary>
    public TimeSpan? CarrierBuffered
    {
        get
        {
            lock (gate)
            {
                return sentSamples == 0 ? null : ToDuration(BufferedLocked(time.GetTimestamp()));
            }
        }
    }

    public AudioPlaybackAccuracy PlaybackAccuracy
    {
        get
        {
            lock (gate)
            {
                return marksSupported ? AudioPlaybackAccuracy.CarrierConfirmed : AudioPlaybackAccuracy.Sent;
            }
        }
    }

    public void GetPlaybackPosition(out TimeSpan played, out TimeSpan written)
    {
        lock (gate)
        {
            played = ToDuration(PlayedTimelineLocked());
            written = ToDuration(WrittenTimelineLocked());
        }
    }

    /// <summary>
    /// Places a playback mark at the end of what was written. With carrier marks it queues a carrier mark there (the
    /// partly filled frame goes out first), unless everything written is already confirmed; its echo reports progress.
    /// </summary>
    public TimeSpan MarkPlaybackPosition()
    {
        long position;
        bool queued = false;
        lock (gate)
        {
            if (!stopping && !stopped && !disposed)
            {
                // The mark follows everything written: a partly filled frame goes out ahead of it.
                if (partialSamples > 0)
                {
                    CommitPartialLocked();
                    queued = true;
                }

                if (marksSupported && WrittenTimelineLocked() > confirmedTimeline)
                {
                    Slot mark = TailLocked();
                    mark.IsMark = true;
                    mark.Length = 0;
                    mark.Flush = null;
                    count++;
                    queued = true;
                }
            }

            position = WrittenTimelineLocked();
        }

        if (queued)
        {
            wake.Set();
        }

        return ToDuration(position);
    }

    public void SetPlaybackObserver(IAudioPlaybackObserver? next)
    {
        lock (gate)
        {
            observer = next;
        }
    }

    public bool TryWrite(in AudioFrame frame)
    {
        WriteResult result;
        lock (gate)
        {
            result = TryWriteLocked(frame);
        }

        if (result == WriteResult.Accepted)
        {
            wake.Set();
        }

        return result == WriteResult.Accepted;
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
                if (result == WriteResult.Rejected)
                {
                    throw disposed || completed || stopped
                        ? new InvalidOperationException("The outbound audio cannot be written because the call has ended.")
                        : new InvalidOperationException($"The outbound frame must be mono PCM16 at {rate} Hz.");
                }

                if (result == WriteResult.Accepted)
                {
                    break;
                }

                // The queue is full: wait until the sender takes a frame.
                wait = (progress ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }

            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        wake.Set();
    }

    /// <summary>
    /// Queues a whole unit of audio, such as a DTMF tone and its gap, in one step, so no other writer's
    /// audio lands inside it; or, when the queue lacks room for it, returns false with a wait that
    /// completes once it has room (or the sink stopped), and the caller tries again. Like any write,
    /// a unit longer than the queue bound goes in once the queue is empty.
    /// </summary>
    /// <remarks>
    /// While the unit waits, other writes count as full (<see cref="TryWrite"/> refuses, <see cref="WriteAsync"/>
    /// waits), so frame-sized writers that refill the queue as each frame leaves cannot starve it; they
    /// go on after it. When the frame being filled afterwards holds more than <paramref name="trailingSilence"/>
    /// samples, it is padded with silence and queued, so the unit's last sound goes out without
    /// waiting for more audio; a partial frame of only that trailing silence stays to be continued by
    /// the next write. Only one caller at a time may use this method: the wait reuses one signal.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The call has ended, or the frame is not mono PCM16 at the carrier's rate.</exception>
    public bool TryWriteUnitOrWait(in AudioFrame frame, int trailingSilence, out ValueTask wait)
    {
        lock (gate)
        {
            // This writer's turn: other writers were held back for it since it last found no room.
            room.EndHold();
            WriteResult result = TryWriteLocked(frame);
            if (result == WriteResult.Rejected)
            {
                throw disposed || completed || stopped || stopping
                    ? new InvalidOperationException("The outbound audio cannot be written because the call has ended.")
                    : new InvalidOperationException($"The outbound frame must be mono PCM16 at {rate} Hz.");
            }

            if (result == WriteResult.Full)
            {
                wait = room.Arm(frame.SamplesPerChannel);
                return false;
            }

            // Writers held back for the unit go on after it.
            SignalProgressLocked();

            if (partialSamples > trailingSilence)
            {
                Slot slot = ring[(head + count) % ring.Length];
                byte silence = G711Codec.EncodeSample(0, encoding);
                slot.Data.AsSpan(partialSamples, frameSamples - partialSamples).Fill(silence);
                partialSamples = frameSamples;
                CommitPartialLocked();
            }
        }

        wait = default;
        wake.Set();
        return true;
    }

    /// <summary>
    /// Sends the audio waiting for a whole frame, then waits until the carrier has played everything
    /// queued: until the echo of a mark sent after it, a clear, or the call ending.
    /// </summary>
    public async ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        TaskCompletionSource done;
        TimeSpan safety;
        lock (gate)
        {
            if (stopped || stopping || disposed)
            {
                return;
            }

            if (partialSamples > 0)
            {
                CommitPartialLocked();
            }

            long buffered = BufferedLocked(time.GetTimestamp());
            if (count == 0 && buffered == 0)
            {
                return;
            }

            done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Slot mark = TailLocked();
            mark.IsMark = true;
            mark.Length = 0;
            mark.Flush = done;
            count++;
            safety = ToDuration(queuedSamples + buffered) + FlushSafety;
        }

        wake.Set();
        try
        {
            await done.Task.WaitAsync(safety, time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The carrier never echoed the mark; by now the audio has played or never will.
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

    /// <summary>Drops the local queue, sends a clear ahead of anything else, and completes pending flushes.</summary>
    public ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            if (stopped || stopping)
            {
                return ValueTask.CompletedTask;
            }

            // The cut: what the carrier confirmed plus what the local estimate says it played since, at most what was sent.
            long now = time.GetTimestamp();
            long timelineSent = sentSamples - discardedSamples;
            long playedAt = timelineSent;
            long dropped = queuedSamples + partialSamples;
            if (marksSupported && clearSupported)
            {
                playedAt = Math.Min(timelineSent, Math.Max(confirmedTimeline, sentSamples - BufferedLocked(now) - discardedSamples));
                dropped += timelineSent - playedAt;
                discardedSamples = sentSamples - playedAt;
                confirmedTimeline = playedAt;
            }

            DropQueueLocked();
            if (clearSupported)
            {
                CompletePendingMarksLocked();

                // The carrier drops its buffer: nothing sent so far is still to play.
                anchorPlayed = sentSamples;
                anchorTimestamp = now;
                samplesSinceMark = 0;
            }

            driftMarkDue = false;
            clearPending = true;
            SignalProgressLocked();
            observer?.OnPlaybackCleared(ToDuration(playedAt), ToDuration(dropped));
        }

        wake.Set();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            disposed = true;
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>Records the echo of a mark: the carrier has played everything sent before it.</summary>
    public void Acknowledge(ReadOnlySpan<byte> name)
    {
        if (!TryParseMarkId(name, out long id))
        {
            return;
        }

        lock (gate)
        {
            // A carrier may echo marks a clear dropped; those are no longer pending and are ignored.
            long confirmed = -1;
            while (pendingCount > 0 && pending[pendingHead].Id <= id)
            {
                PendingMark mark = pending[pendingHead];
                pending[pendingHead] = default;
                pendingHead = (pendingHead + 1) % pending.Length;
                pendingCount--;
                marksAcknowledged++;
                if (mark.Id == id)
                {
                    // Drift is slow: correcting the estimate about once a second cancels it, and correcting it on
                    // every echo would add each echo's delivery jitter to the pacing instead.
                    long now = time.GetTimestamp();
                    if (!anchoredByEcho || now - anchorEchoTimestamp >= anchorEchoIntervalTicks)
                    {
                        anchorTimestamp = now;
                        anchorPlayed = mark.SentSamples;
                        anchorEchoTimestamp = now;
                        anchoredByEcho = true;
                    }
                }

                confirmed = Math.Max(confirmed, mark.Timeline);
                mark.Flush?.TrySetResult();
            }

            if (marksSupported && confirmed > confirmedTimeline)
            {
                confirmedTimeline = confirmed;
                observer?.OnPlaybackProgress(ToDuration(confirmedTimeline));
                if (playbackActive && count == 0 && confirmedTimeline >= WrittenTimelineLocked())
                {
                    // Everything written has played at the carrier.
                    playbackActive = false;
                    observer?.OnPlaybackDrained(ToDuration(confirmedTimeline));
                }
            }
        }

        wake.Set();
    }

    /// <summary>
    /// Stops the sender after sending a hang-up when asked and the protocol has one. Returns false
    /// when the sender did not stop within <paramref name="timeout"/>, for example in a stalled send.
    /// </summary>
    public async Task<bool> StopAsync(bool sendHangUp, TimeSpan timeout)
    {
        lock (gate)
        {
            if (!stopping)
            {
                stopping = true;
                hangUpPending = sendHangUp;
                DropQueueLocked();
                CompletePendingMarksLocked();
                SignalProgressLocked();
            }
        }

        wake.Set();
        try
        {
            await loop.WaitAsync(timeout, time).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>Waits for the sender to end, after the socket was aborted, and releases the wake-up timer.</summary>
    public async Task ReleaseAsync()
    {
        await loop.ConfigureAwait(false);
        wake.Dispose();
    }

    private WriteResult TryWriteLocked(in AudioFrame frame)
    {
        if (disposed || completed || stopped || stopping)
        {
            return WriteResult.Rejected;
        }

        AudioFormat frameFormat = frame.Format;
        int samples = frame.SamplesPerChannel;
        if (frameFormat.SampleFormat != AudioSampleFormat.Pcm16 || frameFormat.ChannelCount != 1 ||
            frameFormat.SampleRate != rate || frame.Data.Length != samples * 2)
        {
            return WriteResult.Rejected;
        }

        // A unit writer waiting for room goes first (TryWriteUnitOrWait ends the hold before its own write).
        if (room.Holds)
        {
            return WriteResult.Full;
        }

        // A write always fits an empty queue, so one longer than the bound still goes out.
        if (queuedSamples > 0 && queuedSamples + partialSamples + samples > maxQueuedSamples)
        {
            return WriteResult.Full;
        }

        ReadOnlySpan<byte> pcm = frame.Data.Span;
        while (!pcm.IsEmpty)
        {
            Slot slot = TailLocked();
            if (partialSamples == 0)
            {
                slot.IsMark = false;
                slot.Flush = null;
            }

            int take = Math.Min(frameSamples - partialSamples, pcm.Length / 2);
            G711Codec.Encode(pcm[..(take * 2)], encoding, slot.Data.AsSpan(partialSamples), out _);
            partialSamples += take;
            pcm = pcm[(take * 2)..];
            if (partialSamples == frameSamples)
            {
                CommitPartialLocked();
            }
        }

        return WriteResult.Accepted;
    }

    /// <summary>Gets the slot after the committed ones, growing the ring when every slot is in use.</summary>
    private Slot TailLocked()
    {
        if (count == ring.Length)
        {
            var grown = new Slot[ring.Length * 2];
            for (int i = 0; i < count; i++)
            {
                grown[i] = ring[(head + i) % ring.Length];
            }

            for (int i = count; i < grown.Length; i++)
            {
                grown[i] = new Slot(frameSamples);
            }

            ring = grown;
            head = 0;
        }

        return ring[(head + count) % ring.Length];
    }

    private void CommitPartialLocked()
    {
        Slot slot = ring[(head + count) % ring.Length];
        slot.Length = partialSamples;
        count++;
        queuedSamples += partialSamples;
        partialSamples = 0;
    }

    private void DropQueueLocked()
    {
        for (int i = 0; i < count; i++)
        {
            Slot slot = ring[(head + i) % ring.Length];
            slot.Flush?.TrySetResult();
            slot.Flush = null;
        }

        head = 0;
        count = 0;
        queuedSamples = 0;
        partialSamples = 0;
    }

    private void CompletePendingMarksLocked()
    {
        while (pendingCount > 0)
        {
            pending[pendingHead].Flush?.TrySetResult();
            pending[pendingHead] = default;
            pendingHead = (pendingHead + 1) % pending.Length;
            pendingCount--;
        }

        pendingHead = 0;
    }

    private void SignalProgressLocked()
    {
        if (progress is { } waiting)
        {
            progress = null;
            waiting.TrySetResult();
        }

        // The unit writer waits for room for its whole unit, not for each frame that leaves.
        if (room.IsArmed && (queuedSamples == 0 || queuedSamples + partialSamples + room.Need <= maxQueuedSamples))
        {
            room.Set();
        }
    }

    private async Task RunAsync()
    {
        try
        {
            while (true)
            {
                TimeSpan wait;
                while (true)
                {
                    Next next;
                    WebSocketMessageType type;
                    lock (gate)
                    {
                        next = NextLocked(out type, out wait);
                    }

                    if (next == Next.Stop)
                    {
                        return;
                    }

                    if (next == Next.Wait)
                    {
                        break;
                    }

                    // No token: the call ends a stalled send by aborting the socket.
                    await socket.SendAsync(message.WrittenMemory, type, endOfMessage: true, CancellationToken.None).ConfigureAwait(false);
                }

                await wake.WaitAsync(wait).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or OperationCanceledException or IOException or InvalidOperationException)
        {
            // The socket closed or failed; the receive loop sees it and ends the call.
        }
        finally
        {
            lock (gate)
            {
                stopped = true;
                DropQueueLocked();
                CompletePendingMarksLocked();
                SignalProgressLocked();
            }
        }
    }

    /// <summary>Writes the next message into <see cref="message"/>: control first, then media within the lead.</summary>
    private Next NextLocked(out WebSocketMessageType type, out TimeSpan wait)
    {
        message.ResetWrittenCount();
        type = WebSocketMessageType.Text;
        wait = Timeout.InfiniteTimeSpan;
        if (stopping)
        {
            if (hangUpPending)
            {
                hangUpPending = false;
                if (protocol.TryWriteHangUp(message, out type))
                {
                    return Next.Send;
                }
            }

            return Next.Stop;
        }

        if (clearPending)
        {
            clearPending = false;
            if (protocol.TryWriteClear(message, out type))
            {
                return Next.Send;
            }
        }

        long now = time.GetTimestamp();
        if (driftMarkDue)
        {
            driftMarkDue = false;
            if (TryWriteMarkLocked(null, out type))
            {
                return Next.Send;
            }
        }

        long buffered = BufferedLocked(now);
        if (!marksSupported)
        {
            // Without marks a flush completes when the local estimate says the carrier played it.
            CompleteMarksPlayedLocked(sentSamples - buffered);
        }

        if (count > 0)
        {
            Slot slot = ring[head];
            if (slot.IsMark)
            {
                TaskCompletionSource? flush = slot.Flush;
                slot.Flush = null;
                Dequeue();
                if (TryWriteMarkLocked(flush, out type))
                {
                    return Next.Send;
                }

                return NextLocked(out type, out wait);
            }

            if (buffered < leadSamples)
            {
                if (buffered <= 0)
                {
                    // A new talkspurt: the carrier starts playing what is sent now. The audio sent since the last
                    // mark is still unconfirmed, so the mark interval keeps counting: a real-time producer can let the
                    // estimated buffer touch empty between frames, and restarting the count there would postpone the
                    // next mark for as long as that keeps happening.
                    anchorTimestamp = now;
                    anchorPlayed = sentSamples;
                }

                type = protocol.WriteMedia(slot.Data.AsSpan(0, slot.Length), message);
                if (!playbackActive)
                {
                    playbackActive = true;
                    observer?.OnPlaybackStarted(ToDuration(sentSamples - discardedSamples));
                }

                sentSamples += slot.Length;
                queuedSamples -= slot.Length;
                samplesSinceMark += slot.Length;
                lastMediaTimestamp = now;
                Dequeue();
                mediaMessagesSent++;
                if (samplesSinceMark >= markIntervalSamples && marksSupported && pendingCount < MaxRoutineMarksPending)
                {
                    samplesSinceMark = 0;
                    driftMarkDue = true;
                }

                if (!marksSupported)
                {
                    observer?.OnPlaybackProgress(ToDuration(sentSamples - discardedSamples));
                }

                SignalProgressLocked();
                return Next.Send;
            }

            long ticks = (buffered - leadSamples + 1) * TimeSpan.TicksPerSecond / rate;
            wait = TimeSpan.FromTicks(Math.Clamp(ticks, MinWait.Ticks, IdlePoll.Ticks));
            return Next.Wait;
        }

        // Nothing queued (a partly filled frame waits for the next write, a flush, or a mark).
        if (marksSupported && samplesSinceMark > 0 && pendingCount < MaxRoutineMarksPending)
        {
            // The audio stopped: a mark after its end lets the carrier confirm it has played all of it. The echo comes
            // when the carrier finishes playing, so sending the mark a little after the last frame costs nothing.
            long idleFor = now - lastMediaTimestamp;
            if (idleFor >= stopTimestampTicks)
            {
                samplesSinceMark = 0;
                if (TryWriteMarkLocked(null, out type))
                {
                    return Next.Send;
                }
            }
            else
            {
                wait = Until(stopTimestampTicks - idleFor);
            }
        }

        if (!marksSupported && playbackActive && buffered <= 0)
        {
            // Without marks the local estimate says when the carrier has played everything sent.
            playbackActive = false;
            observer?.OnPlaybackDrained(ToDuration(sentSamples - discardedSamples));
        }

        if ((buffered > 0 || pendingCount > 0) && (wait == Timeout.InfiniteTimeSpan || wait > IdlePoll))
        {
            wait = IdlePoll;
        }

        return Next.Wait;
    }

    /// <summary>The wait until <paramref name="timestampTicks"/> of the sink's clock have passed, from 1 to 10 ms.</summary>
    private TimeSpan Until(long timestampTicks) =>
        TimeSpan.FromTicks(Math.Clamp(timestampTicks * TimeSpan.TicksPerSecond / time.TimestampFrequency, MinWait.Ticks, IdlePoll.Ticks));

    /// <summary>Gets the played position on the timeline: confirmed with carrier marks, sent without.</summary>
    private long PlayedTimelineLocked() => marksSupported ? confirmedTimeline : sentSamples - discardedSamples;

    /// <summary>
    /// Gets the end of the written audio on the timeline: sent and queued. A partly filled frame joins it once it is
    /// queued: when it fills, on a flush, or when a playback mark is placed after it.
    /// </summary>
    private long WrittenTimelineLocked() => sentSamples - discardedSamples + queuedSamples;

    private void Dequeue()
    {
        head = (head + 1) % ring.Length;
        count--;
    }

    private bool TryWriteMarkLocked(TaskCompletionSource? flush, out WebSocketMessageType type)
    {
        long id = nextMarkId++;
        Span<char> name = stackalloc char[24];
        MarkPrefix.CopyTo(name);
        id.TryFormat(name[MarkPrefix.Length..], out int digits, provider: System.Globalization.CultureInfo.InvariantCulture);
        if (!marksSupported || !protocol.TryWriteMark(name[..(MarkPrefix.Length + digits)], message, out type))
        {
            marksSupported = false;
            type = WebSocketMessageType.Text;
            if (flush is not null)
            {
                AddPendingLocked(new PendingMark(id, sentSamples, sentSamples - discardedSamples, flush));
            }

            return false;
        }

        AddPendingLocked(new PendingMark(id, sentSamples, sentSamples - discardedSamples, flush));
        samplesSinceMark = 0;
        marksSent++;
        return true;
    }

    private void AddPendingLocked(in PendingMark mark)
    {
        if (pendingCount == pending.Length)
        {
            var grown = new PendingMark[pending.Length * 2];
            for (int i = 0; i < pendingCount; i++)
            {
                grown[i] = pending[(pendingHead + i) % pending.Length];
            }

            pending = grown;
            pendingHead = 0;
        }

        pending[(pendingHead + pendingCount) % pending.Length] = mark;
        pendingCount++;
    }

    private void CompleteMarksPlayedLocked(long played)
    {
        while (pendingCount > 0 && pending[pendingHead].SentSamples <= played)
        {
            pending[pendingHead].Flush?.TrySetResult();
            pending[pendingHead] = default;
            pendingHead = (pendingHead + 1) % pending.Length;
            pendingCount--;
        }
    }

    private long BufferedLocked(long now)
    {
        if (sentSamples == anchorPlayed)
        {
            return 0;
        }

        long elapsed = (long)((double)(now - anchorTimestamp) * rate / time.TimestampFrequency);
        long played = Math.Min(sentSamples, anchorPlayed + Math.Max(0, elapsed));
        return sentSamples - played;
    }

    private static bool TryParseMarkId(ReadOnlySpan<byte> name, out long id)
    {
        id = 0;
        if (name.Length <= MarkPrefix.Length || name.Length > MarkPrefix.Length + 18 ||
            !name.StartsWith("hpd-"u8))
        {
            return false;
        }

        foreach (byte digit in name[MarkPrefix.Length..])
        {
            if (digit is < (byte)'0' or > (byte)'9')
            {
                return false;
            }

            id = (id * 10) + (digit - '0');
        }

        return true;
    }

    private int ToSamples(TimeSpan duration) => (int)(duration.Ticks * rate / TimeSpan.TicksPerSecond);

    private TimeSpan ToDuration(long samples) => TimeSpan.FromTicks(samples * TimeSpan.TicksPerSecond / rate);

    /// <summary>One frame of encoded audio, or a flush mark, in a reused buffer.</summary>
    private sealed class Slot(int frameSamples)
    {
        public byte[] Data { get; } = new byte[frameSamples];

        public int Length { get; set; }

        public bool IsMark { get; set; }

        public TaskCompletionSource? Flush { get; set; }
    }

    /// <summary>
    /// A reusable wait for queue room for a single waiter, set once the room it needs is free.
    /// <see cref="Arm"/>, <see cref="Set"/>, and <see cref="EndHold"/> run under the sink's lock; the
    /// continuation runs on the thread pool, off that lock.
    /// </summary>
    private sealed class RoomSignal : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> core = new() { RunContinuationsAsynchronously = true };
        private bool woken;

        public bool IsArmed { get; private set; }

        /// <summary>Gets a value indicating whether other writers wait: the waiter waits, or was woken and has not written yet.</summary>
        public bool Holds => IsArmed || woken;

        /// <summary>Gets the samples the waiter needs room for.</summary>
        public int Need { get; private set; }

        public ValueTask Arm(int need)
        {
            core.Reset();
            Need = need;
            IsArmed = true;
            return new ValueTask(this, core.Version);
        }

        public void Set()
        {
            if (IsArmed)
            {
                IsArmed = false;
                woken = true;
                core.SetResult(true);
            }
        }

        public void EndHold() => woken = false;

        public void GetResult(short token) => core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            core.OnCompleted(continuation, state, token, flags);
    }

    private readonly record struct PendingMark(long Id, long SentSamples, long Timeline, TaskCompletionSource? Flush);
}
