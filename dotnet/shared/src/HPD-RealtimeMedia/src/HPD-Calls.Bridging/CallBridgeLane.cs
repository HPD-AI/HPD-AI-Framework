#nullable enable

using System.Runtime.CompilerServices;
using HPD.Audio.Primitives;
using HPD.Audio.Resampling;
using HPD.Video.Primitives;

namespace HPD.Calls.Bridging;

/// <summary>
/// One pair of sound and picture in one direction of a <see cref="CallBridge"/>: the voice with the camera, or the sound of
/// the shared screen with its picture. The picture waits for the sound by the pair's <see cref="PairClock"/>.
/// </summary>
internal sealed class CallBridgeLane
{
    // The bridge's own queue of pictures holds this many at most, and none for longer than PairClock.MaxWait, after which a
    // picture is due.
    internal const int MaxQueuedPictures = 16;

    private static readonly TimeSpan FrameDuration = TimeSpan.FromMilliseconds(20);

    private readonly CallBridgeLeg from;
    private readonly CallBridgeLeg to;
    private readonly CallAudio fromSound;
    private readonly CallAudio toSound;
    private readonly CallVideo fromPicture;
    private readonly CallVideo toPicture;
    private readonly CallBridgeMedia soundMedium;
    private readonly CallBridgeMedia pictureMedium;
    private readonly CallBridgeOptions options;
    private readonly PairClock pair;
    private readonly TimeProvider clock;

    // Orders a picture handed over and the end of the picture, so that none follows the end of its direction.
    private readonly Lock gate = new();
    private bool wrote;
    private int offs;

    private readonly PictureSpacing spacing = new();

    private IAudioSink? chain;
    private Heard? heard;
    private AudioFormat chainInput;

    private long soundFrames;
    private long soundDroppedForLatency;
    private long soundDroppedForPlayback;
    private long pictureFrames;
    private long pictureDropped;
    private long pictureDroppedForPlayback;

    private CallBridgeLane(
        CallBridgeLeg from, CallBridgeLeg to, CallBridgeMedia soundMedium, CallBridgeMedia pictureMedium, CallBridgeOptions options)
    {
        this.from = from;
        this.to = to;
        this.soundMedium = soundMedium;
        this.pictureMedium = pictureMedium;
        this.options = options;
        bool voice = soundMedium == CallBridgeMedia.Voice;
        fromSound = voice ? from.Call.Audio : from.Call.ScreenAudio;
        toSound = voice ? to.Call.Audio : to.Call.ScreenAudio;
        fromPicture = voice ? from.Call.Video : from.Call.Screen;
        toPicture = voice ? to.Call.Video : to.Call.Screen;
        clock = to.TimeProvider;
        pair = new PairClock(toSound, clock);
    }

    public CallBridgeAudioStatistics SoundStatistics => new()
    {
        Frames = Interlocked.Read(ref soundFrames),
        DroppedForLatency = Interlocked.Read(ref soundDroppedForLatency),
        DroppedForPlayback = Interlocked.Read(ref soundDroppedForPlayback)
    };

    public CallBridgeVideoStatistics PictureStatistics => new()
    {
        Frames = Interlocked.Read(ref pictureFrames),
        DroppedFrames = Interlocked.Read(ref pictureDropped),
        DroppedForPlayback = Interlocked.Read(ref pictureDroppedForPlayback)
    };

    // Fixed once the calls are connected: what each route carries.
    private bool CarriesSound => (options.Media & soundMedium) != 0 && fromSound.IsSupported && toSound.IsSupported;

    private bool CarriesPicture => (options.Media & pictureMedium) != 0 && fromPicture.IsSupported && toPicture.IsSupported;

    public static CallBridgeLane Voice(CallBridgeLeg from, CallBridgeLeg to, CallBridgeOptions options) =>
        new(from, to, CallBridgeMedia.Voice, CallBridgeMedia.Camera, options);

    public static CallBridgeLane Screen(CallBridgeLeg from, CallBridgeLeg to, CallBridgeOptions options) =>
        new(from, to, CallBridgeMedia.ScreenAudio, CallBridgeMedia.Screen, options);

    public static bool Supports(in AudioFormat input, in AudioFormat output) =>
        input.SampleFormat == AudioSampleFormat.Pcm16 &&
        output.SampleFormat == AudioSampleFormat.Pcm16 &&
        AudioChannelMixer.IsSupported(input.ChannelCount, output.ChannelCount) &&
        AudioResampler.IsSupported(input.SampleRate, output.SampleRate, 1);

    /// <summary>
    /// Drops what waits to be heard on the receiving call, as the bridge starts. What a playback has there stays: it goes
    /// before the bridge.
    /// </summary>
    public async ValueTask ClearAsync(CancellationToken cancellationToken)
    {
        if (CarriesSound && !to.IsPlaybackSending(toSound) && !toSound.Playback.IsPaused)
        {
            await toSound.ClearAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Adds the loops of what this pair carries.</summary>
    public void Start(List<Task> loops, CancellationToken cancellationToken)
    {
        if (CarriesSound)
        {
            loops.Add(PumpSoundAsync(cancellationToken));
        }

        if (CarriesPicture)
        {
            // Before the first read, so that a picture nobody takes is never asked for.
            Ask(toPicture.State);
            loops.Add(FollowReceiverAsync(cancellationToken));
            loops.Add(FollowSenderAsync(cancellationToken));
            loops.Add(FollowCallAsync(cancellationToken));
            loops.Add(PumpPicturesAsync(cancellationToken));
        }
    }

    /// <summary>Ends the picture the bridge has handed to the receiving call, if it has.</summary>
    public void EndPicture()
    {
        lock (gate)
        {
            if (wrote)
            {
                wrote = false;
                toPicture.EndPicture();
            }
        }
    }

    private async Task PumpSoundAsync(CancellationToken cancellationToken)
    {
        IAudioSource source = fromSound.Inbound;
        IAudioSink outbound = toSound.Outbound;
        long maxQueued = options.MaxQueuedLatency.Ticks;
        while (true)
        {
            AudioReadResult read = await source.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (!read.HasFrame)
            {
                return;
            }

            AudioFrame frame = read.Frame;
            TimeSpan duration = frame.Duration;
            TimeSpan? captureEnd = frame.CaptureTime + duration;
            bool playback = to.IsPlaybackSending(toSound);
            if (playback || (outbound is IClearableAudioSink clearable && clearable.QueuedDuration.Ticks > maxQueued))
            {
                Interlocked.Increment(ref playback ? ref soundDroppedForPlayback : ref soundDroppedForLatency);
                if (captureEnd is { } dropped)
                {
                    pair.Dropped(dropped);
                }

                continue;
            }

            if (ChainFor(frame.Format) is not { } sink)
            {
                continue; // A format the bridge cannot convert; Start validated the declared one.
            }

            Lend(frame);
            heard!.Next(captureEnd, duration);
            try
            {
                await sink.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested && (to.Call.End is not null || !toSound.State.CanSend))
            {
                continue; // The receiving call, or this sound of it, ended under the write.
            }

            Interlocked.Increment(ref soundFrames);
        }
    }

    private void Lend(in AudioFrame frame) => options.Tap?.OnAudio(
        from.Call,
        soundMedium,
        new AudioFrameView(
            frame.Data.Span, frame.Format, frame.SamplesPerChannel, frame.SequenceNumber, frame.CaptureTime, frame.ObservedAt,
            frame.RecoveryKind, frame.Flags));

    private void Ask(in CallVideoState receiver)
    {
        VideoReceiveRequest wanted = receiver.PeerRequest;

        // Not for Bandwidth: the link comes and goes within seconds, and each return would wait for a keyframe.
        if (receiver.SendPause is VideoPause.Off or VideoPause.Requested or VideoPause.NotWatched)
        {
            wanted = wanted with { IsPaused = true };
        }

        // The publication keeps its size from before the source is asked for less until after it is asked for all.
        bool less = wanted != VideoReceiveRequest.Full;
        if (less)
        {
            to.SetReducesSource(toPicture, true);
        }

        from.SetReceiveRequest(fromPicture, wanted);
        if (!less)
        {
            to.SetReducesSource(toPicture, false);
        }
    }

    private async Task FollowReceiverAsync(CancellationToken cancellationToken)
    {
        await foreach (CallVideoState state in toPicture.ReadStatesAsync(cancellationToken).ConfigureAwait(false))
        {
            Ask(state);
        }
    }

    private async Task FollowSenderAsync(CancellationToken cancellationToken)
    {
        bool on = false;
        await foreach (CallVideoState state in fromPicture.ReadStatesAsync(cancellationToken).ConfigureAwait(false))
        {
            if (on && !state.CanReceive)
            {
                Interlocked.Increment(ref offs);
                EndPicture();
            }

            on = state.CanReceive;
        }
    }

    // A call whose peer is away, and may come back (CallState.Disconnected), leaves no picture standing at the other side. The first one
    // that arrives again starts it anew.
    private async Task FollowCallAsync(CancellationToken cancellationToken)
    {
        await foreach (CallState state in from.Call.ReadStateChangesAsync(cancellationToken).ConfigureAwait(false))
        {
            if (state == CallState.Disconnected)
            {
                Interlocked.Increment(ref offs);
                EndPicture();
            }
        }
    }

    private async Task PumpPicturesAsync(CancellationToken cancellationToken)
    {
        // Its own token, so that the pending read is ended however the loop is left.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var timer = new PeriodicTimer(PairClock.Tick, clock);
        IVideoSource source = fromPicture.Inbound;
        var queue = new PictureQueue();
        ValueTask<OwnedVideoFrame?> read = default;
        bool reading = false;
        var turn = new PictureTurn();
        int seen = Volatile.Read(ref offs);
        try
        {
            while (true)
            {
                if (!reading)
                {
                    read = source.ReadAsync(stop.Token);
                    reading = true;
                }

                bool arrived = read.IsCompleted || queue.Count == 0;
                OwnedVideoFrame? next = null;
                if (arrived)
                {
                    reading = false;
                    next = await read.ConfigureAwait(false);
                    if (next is null)
                    {
                        return;
                    }
                }

                // What waits is from before the direction went off. A picture that arrives now is from after it.
                int off = Volatile.Read(ref offs);
                if (off != seen)
                {
                    seen = off;
                    while (queue.Count > 0)
                    {
                        Drop(queue.Take(out _));
                    }
                }

                if (next is { } picture)
                {
                    if (queue.Count == MaxQueuedPictures)
                    {
                        Drop(queue.Take(out _));
                    }

                    queue.Add(picture, clock.GetTimestamp());
                    continue;
                }

                if (queue.Count == 0)
                {
                    continue;
                }

                OwnedVideoFrame head = queue.Peek(out long arrivedAt);
                if (head.Frame.CaptureTime is not { } captureTime || (pair.IsDue(captureTime, arrivedAt) && turn.Comes(captureTime, clock)))
                {
                    HandOver(queue.Take(out _));
                }
                else
                {
                    await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            while (queue.Count > 0)
            {
                queue.Take(out _).Dispose();
            }

            if (reading)
            {
                stop.Cancel();
                try
                {
                    (await read.ConfigureAwait(false))?.Dispose();
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
    }

    private void Drop(in OwnedVideoFrame picture)
    {
        picture.Dispose();
        Interlocked.Increment(ref pictureDropped);
    }

    // Takes the frame: it goes to the receiving call, or back to its pool.
    private void HandOver(in OwnedVideoFrame picture)
    {
        bool taken = false;
        try
        {
            if (!fromPicture.State.CanReceive)
            {
                Interlocked.Increment(ref pictureDropped);
                return;
            }

            if (to.IsPlaybackSending(toPicture))
            {
                Interlocked.Increment(ref pictureDroppedForPlayback);
                return;
            }

            options.Tap?.OnPicture(from.Call, pictureMedium, new VideoFrameView(picture.Frame));
            lock (gate)
            {
                // Asked again under the gate: an end that comes after this finds the picture written.
                if (fromPicture.State.CanReceive)
                {
                    taken = to.TryWrite(toPicture, Stamp(picture));
                    if (taken)
                    {
                        wrote = true;
                        Interlocked.Increment(ref pictureFrames);
                    }
                }
            }
        }
        finally
        {
            if (!taken)
            {
                picture.Dispose();
            }
        }
    }

    // On the machine's clock, as the sound is, and with the spacing of its capture.
    private OwnedVideoFrame Stamp(in OwnedVideoFrame picture)
    {
        TimeSpan now = clock.GetElapsedTime(0, clock.GetTimestamp());
        return new()
        {
            Frame = picture.Frame with { CaptureTime = picture.Frame.CaptureTime is { } captured ? spacing.Place(captured, now) : now },
            Lease = picture.Lease
        };
    }

    // The chain for frames in this format, built on first use or when the format changes; null when it cannot be converted.
    private IAudioSink? ChainFor(in AudioFormat format)
    {
        if (chain is not null &&
            chainInput.SampleFormat == format.SampleFormat &&
            chainInput.SampleRate == format.SampleRate &&
            chainInput.ChannelCount == format.ChannelCount)
        {
            return chain;
        }

        IAudioSink outbound = toSound.Outbound;
        if (!Supports(format, outbound.PreferredFormat!.Value))
        {
            return null;
        }

        chainInput = format;
        heard = new Heard(outbound, pair);
        chain = CreateChain(format, heard, options.Quality);
        return chain;
    }

    // Mixes channels on the side with fewer of them, so the resampler always runs on the smaller channel count: stereo input
    // is mixed to mono before resampling, mono input is resampled before it is copied to stereo.
    private static IAudioSink CreateChain(in AudioFormat input, IAudioSink target, AudioResamplerQuality quality)
    {
        AudioFormat output = target.PreferredFormat!.Value;
        if (input.ChannelCount > output.ChannelCount)
        {
            var resampling = new ResamplingAudioSink(target, input with { ChannelCount = output.ChannelCount }, quality, FrameDuration, reuseOutputBuffer: true);
            return new ChannelMixingAudioSink(resampling, input);
        }

        if (input.ChannelCount < output.ChannelCount)
        {
            var mixing = new ChannelMixingAudioSink(target, output with { ChannelCount = input.ChannelCount });
            return new ResamplingAudioSink(mixing, input, quality, FrameDuration, reuseOutputBuffer: true);
        }

        return new ResamplingAudioSink(target, input, quality, FrameDuration, reuseOutputBuffer: true);
    }

    // The end of the chain: tells the pair's clock, for each piece written to the call, the capture time it ends at. That is
    // the end of the piece that went into the chain, less what the chain still holds.
    private sealed class Heard(IAudioSink outbound, PairClock pair) : IAudioSink
    {
        private TimeSpan? captureEnd;
        private long heldTicks;

        public AudioFormat? PreferredFormat => outbound.PreferredFormat;

        public AudioSinkState State => outbound.State;

        public void Next(TimeSpan? end, TimeSpan duration)
        {
            captureEnd = end;
            heldTicks += duration.Ticks;
        }

        public bool TryWrite(in AudioFrame frame)
        {
            if (!outbound.TryWrite(frame))
            {
                return false;
            }

            Written(frame.Duration);
            return true;
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        public async ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
        {
            TimeSpan duration = frame.Duration;
            await outbound.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            Written(duration);
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken = default) => outbound.FlushAsync(cancellationToken);

        public ValueTask CompleteAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private void Written(TimeSpan duration)
        {
            heldTicks = Math.Max(0, heldTicks - duration.Ticks);
            if (captureEnd is { } end)
            {
                pair.Written(end - TimeSpan.FromTicks(heldTicks), duration);
            }
        }
    }

    /// <summary>
    /// Gives pictures that leave the spacing they were captured with. Several may leave at once, because they arrived so or waited
    /// for the same sound; stamped with the time now, the viewer would show them at once too.
    /// </summary>
    internal sealed class PictureSpacing
    {
        /// <summary>A picture later than this beside the ones before it is not late but the first of a new time, as after a pause.</summary>
        public static readonly TimeSpan LongestLateness = TimeSpan.FromMilliseconds(250);

        // From a picture's capture to when it leaves, for the ones that are not late.
        private TimeSpan? usual;

        /// <summary>Gets the time the picture is to be stamped with: the time now, less how late it is beside the ones before it.</summary>
        public TimeSpan Place(TimeSpan captured, TimeSpan now)
        {
            TimeSpan transit = now - captured;

            // Follows a longer way slowly, as when the sound that is waited for is held longer.
            usual = usual is { } before && transit >= before && transit - before <= LongestLateness
                ? before + ((transit - before) / 16)
                : transit;
            return captured + usual.Value;
        }
    }

    /// <summary>
    /// Lets pictures that are due together, as after a stall, leave one after the other: a call takes the newest picture, so one
    /// handed over before the last was taken to be encoded would replace it. They catch up at twice the source's pace.
    /// </summary>
    internal struct PictureTurn
    {
        /// <summary>The longest a picture waits for the one before it.</summary>
        public static readonly TimeSpan LongestWait = TimeSpan.FromMilliseconds(20);

        private TimeSpan? lastCaptured;
        private long lastAt;

        /// <summary>Whether the picture of this capture time may leave now; if so, it is taken as the last that left.</summary>
        public bool Comes(TimeSpan captured, TimeProvider clock)
        {
            long now = clock.GetTimestamp();
            if (lastCaptured is { } last && captured > last)
            {
                TimeSpan wait = (captured - last) / 2;
                if (clock.GetElapsedTime(lastAt, now) < (wait < LongestWait ? wait : LongestWait))
                {
                    return false;
                }
            }

            lastCaptured = captured;
            lastAt = now;
            return true;
        }
    }

    // Pictures that wait, with the time each arrived. One loop uses it, and nothing is allocated for a picture.
    private sealed class PictureQueue
    {
        private readonly (OwnedVideoFrame Frame, long ArrivedAt)[] slots = new (OwnedVideoFrame, long)[MaxQueuedPictures];
        private int head;

        public int Count { get; private set; }

        public void Add(in OwnedVideoFrame frame, long arrivedAt)
        {
            slots[(head + Count) % slots.Length] = (frame, arrivedAt);
            Count++;
        }

        public OwnedVideoFrame Peek(out long arrivedAt)
        {
            arrivedAt = slots[head].ArrivedAt;
            return slots[head].Frame;
        }

        public OwnedVideoFrame Take(out long arrivedAt)
        {
            OwnedVideoFrame frame = Peek(out arrivedAt);
            slots[head] = default;
            head = (head + 1) % slots.Length;
            Count--;
            return frame;
        }
    }
}
