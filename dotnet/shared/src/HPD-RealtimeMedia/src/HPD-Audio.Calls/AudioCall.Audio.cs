#nullable enable

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HPD.Audio.Primitives;
using HPD.Audio.Resampling;

namespace HPD.Audio.Calls;

public abstract partial class AudioCall
{
    /// <summary>The duration of each frame <see cref="PlayAsync(IAudioSource, CancellationToken)"/> writes.</summary>
    private static readonly TimeSpan PlayFrameDuration = TimeSpan.FromMilliseconds(20);

    /// <summary>The most audio <see cref="PlayAsync(IAudioSource, CancellationToken)"/> leaves queued in the outbound path.</summary>
    private static readonly TimeSpan MaxPlayQueue = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// How far ahead of real time <see cref="PlayAsync(IAudioSource, CancellationToken)"/> keeps its audio: 100 ms, five
    /// 20 ms frames. A carrier buffers what it receives and an RTP queue sends on its own pacer, so audio written strictly in
    /// real time leaves them a single frame of margin, and any jitter in the carrier's network or in thread scheduling
    /// becomes a gap the listener hears. The first frames are written at once, so the first audio is not delayed; the
    /// lead stays within the 200 ms queue bound (<see cref="MaxPlayQueue"/>), and a clear discards it with the rest of
    /// the queue, so barge-in still takes effect at once.
    /// </summary>
    private static readonly TimeSpan PlayLead = TimeSpan.FromMilliseconds(100);

    /// <summary>How many frames <see cref="PlayLead"/> holds.</summary>
    private static readonly int LeadFrames = (int)(PlayLead.Ticks / PlayFrameDuration.Ticks);

    /// <summary>How many frames playback writes at once to catch up after a late tick; beyond that it restarts its schedule.</summary>
    private const int MaxCatchUpFrames = 10;

    /// <summary>
    /// Reads the peer's audio (<see cref="InboundAudio"/>) until the call's inbound side completes: when the call ends, or at
    /// once when the call does not receive (<see cref="CanReceiveAudio"/>). Each frame is valid until the next
    /// <see cref="IAsyncEnumerator{T}.MoveNextAsync"/>. One reader at a time.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops reading. When it fires because the call ended (the host cancels a handler's token then), the enumeration ends
    /// without an exception; otherwise it throws <see cref="OperationCanceledException"/>.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// <see cref="AudioCallOptions.InboundAudioSink"/> is set, so the sink receives the frames and there is nothing to read;
    /// or the call kind has not created its audio endpoints.
    /// </exception>
    public IAsyncEnumerable<AudioFrame> ReadAudioAsync(CancellationToken cancellationToken = default)
    {
        if (Options.InboundAudioSink is not null)
        {
            throw new InvalidOperationException(
                "This call delivers its inbound frames to AudioCallOptions.InboundAudioSink, so ReadAudioAsync has nothing to read; read them in the sink.");
        }

        return ReadAudioCoreAsync(InboundAudio, cancellationToken);
    }

    // Ends the enumeration, rather than throwing, when the token fires because the call ended: the host cancels a
    // handler's token when its call ends, and code after the read loop should still run.
    private async IAsyncEnumerable<AudioFrame> ReadAudioCoreAsync(IAudioSource source, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (true)
        {
            AudioReadResult result;
            try
            {
                result = await source.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && End is not null)
            {
                yield break;
            }

            if (!result.HasFrame)
            {
                yield break;
            }

            yield return result.Frame;
        }
    }

    /// <summary>
    /// Plays <paramref name="source"/> to the peer in real time and returns how far it got: the audio is converted to
    /// the call's format (<see cref="IAudioSink.PreferredFormat"/> of <see cref="OutboundAudio"/>), resampled and mixed to
    /// its channel count, and written as 20 ms frames on the call's clock, 100 ms ahead of real time, with at most 200 ms
    /// queued in the outbound path so that <see cref="ClearOutboundAudioAsync"/> (barge-in) takes effect at once.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The source's frames must be PCM16 at 8, 16, 24, 32, 44.1, or 48 kHz; other rates throw
    /// <see cref="NotSupportedException"/> naming the rate. Mono and stereo convert to the call's channel count; audio with
    /// more channels is averaged into mono first. Each frame is converted before the next is read. The caller keeps
    /// ownership of the source: playing neither completes nor disposes it. Audio written before the call kind opens its
    /// outbound path (on connect, or for early media) is dropped, as any outbound audio is. One playback at a time.
    /// </para>
    /// <para>
    /// The first five frames (100 ms) are written at once and then one frame per 20 ms, so the outbound path always holds
    /// about 100 ms ahead of what is playing: a margin against jitter in the carrier's network and in thread scheduling,
    /// without delaying the first audio. A clear drops that lead with the rest of the queue; a playback started after the
    /// clear writes its own lead at once again.
    /// </para>
    /// <para>
    /// <see cref="PauseOutboundAudioAsync"/> stops the playback without ending it: the audio it queued and had not played
    /// is taken back, and on <see cref="ResumeOutboundAudio"/> it is written again first, with the lead, and the playback
    /// goes on. A playback started while paused waits for the pause to end. The source is not read while paused.
    /// </para>
    /// <para>
    /// The result says how the playback ended and how much of its audio played, on the call's
    /// <see cref="AudioCallPlayback.Accuracy"/>: <see cref="AudioPlaybackOutcome.Completed"/> once all of it played,
    /// <see cref="AudioPlaybackOutcome.Cleared"/> when a clear cut it off (up to the cut),
    /// <see cref="AudioPlaybackOutcome.CallEnded"/> when the call ended meanwhile, and
    /// <see cref="AudioPlaybackOutcome.Canceled"/> when <paramref name="cancellationToken"/> stopped it (what had played
    /// by then; what was queued still plays unless cleared).
    /// </para>
    /// <para>
    /// Playback rents its buffers and allocates nothing per frame once it runs. It writes each frame from one reused
    /// buffer, so it relies on the outbound path copying a frame before <see cref="IAudioSink.WriteAsync"/> returns, as
    /// every call kind's outbound path does.
    /// </para>
    /// </remarks>
    /// <param name="source">The audio to play.</param>
    /// <param name="cancellationToken">Stops playing, with <see cref="AudioPlaybackOutcome.Canceled"/>; what is already queued still goes out unless cleared.</param>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is null.</exception>
    /// <exception cref="NotSupportedException">The source's format cannot be converted to the call's.</exception>
    /// <exception cref="AudioCallException">
    /// The call ended before the playback started, or the call does not send audio (<see cref="CanSendAudio"/>); the
    /// reason is <see cref="AudioCallFailure.InvalidState"/>.
    /// </exception>
    public Task<AudioPlaybackResult> PlayAsync(IAudioSource source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        IAudioSink sink = PreparePlayback();
        return PlayCoreAsync(sink, source, default, default, cancellationToken);
    }

    /// <summary>
    /// Plays interleaved PCM16 samples to the peer in real time and returns how far they got, as
    /// <see cref="PlayAsync(IAudioSource, CancellationToken)"/> plays a source.
    /// </summary>
    /// <param name="samples">The samples, interleaved by channel; the caller must not change them while they play.</param>
    /// <param name="format">Their format: PCM16 at 8, 16, 24, 32, 44.1, or 48 kHz, with any channel count (more than two are averaged into mono).</param>
    /// <param name="cancellationToken">Stops playing, with <see cref="AudioPlaybackOutcome.Canceled"/>; what is already queued still goes out unless cleared.</param>
    /// <exception cref="ArgumentException"><paramref name="samples"/> does not hold whole sample frames of <paramref name="format"/>.</exception>
    /// <exception cref="NotSupportedException"><paramref name="format"/> cannot be converted to the call's.</exception>
    /// <exception cref="AudioCallException">
    /// The call ended before the playback started, or the call does not send audio (<see cref="CanSendAudio"/>); the
    /// reason is <see cref="AudioCallFailure.InvalidState"/>.
    /// </exception>
    public Task<AudioPlaybackResult> PlayAsync(ReadOnlyMemory<short> samples, AudioFormat format, CancellationToken cancellationToken = default)
    {
        if (format.ChannelCount > 0 && samples.Length % format.ChannelCount != 0)
        {
            throw new ArgumentException($"{samples.Length} samples are not whole frames of {format.ChannelCount} channels.", nameof(samples));
        }

        IAudioSink sink = PreparePlayback();
        PlaybackConverter.Validate(format, sink.PreferredFormat!.Value);
        return PlayCoreAsync(sink, null, samples, format, cancellationToken);
    }


    private IAudioSink PreparePlayback()
    {
        IAudioSink sink = OutboundAudio;
        if (IsEnded)
        {
            throw new AudioCallException(AudioCallFailure.InvalidState, "The call has ended; there is nobody to play to.");
        }

        if (!CanSendAudio)
        {
            throw new AudioCallException(AudioCallFailure.InvalidState, "The call does not send audio (CanSendAudio is false).");
        }

        return sink;
    }

    private bool IsEnded => IsClosing || State is AudioCallState.Failed or AudioCallState.Closed;

    private async Task<AudioPlaybackResult> PlayCoreAsync(IAudioSink sink, IAudioSource? source, ReadOnlyMemory<short> samples, AudioFormat samplesFormat, CancellationToken cancellationToken)
    {
        AudioFormat output = sink.PreferredFormat!.Value;
        TimeProvider clock = TimeProvider;
        AudioCallPlayback.PlaybackRun run = playback.BeginRun(cancellationToken, endedSource.Token);
        CancellationToken token = run.Token;
        TimeSpan start = playback.Written;
        run.StartTicks = start.Ticks;
        try
        {
            using var converter = new PlaybackConverter(output);
            using var timer = new PeriodicTimer(PlayFrameDuration, clock);
            int inputChunk = source is null ? Math.Max(samplesFormat.SampleRate / 50, 1) * samplesFormat.ChannelCount : 0;
            int offset = 0;
            bool sourceDone = false;

            // The pacing schedule: frames written since it started, and real time since then (less any restart).
            long scheduled = 0;
            long pausesSeen = 0;
            TimeSpan scheduleOffset = TimeSpan.Zero;
            long started = clock.GetTimestamp();
            while (true)
            {
                // One frame of converted audio, or the padded rest once the source ends.
                while (!converter.HasFrame && !sourceDone)
                {
                    if (source is not null)
                    {
                        AudioReadResult result = await source.ReadAsync(token).ConfigureAwait(false);
                        if (result.HasFrame)
                        {
                            converter.Append(result.Frame.Data.Span, result.Frame.Format);
                        }
                        else
                        {
                            sourceDone = true;
                        }
                    }
                    else if (offset < samples.Length)
                    {
                        int count = Math.Min(inputChunk, samples.Length - offset);
                        converter.Append(MemoryMarshal.AsBytes(samples.Span.Slice(offset, count)), samplesFormat);
                        offset += count;
                    }
                    else
                    {
                        sourceDone = true;
                    }

                    if (sourceDone)
                    {
                        converter.Finish();
                    }
                }

                // Each pause, even one already over, is waited out and its held audio put back first.
                if (run.Pauses != pausesSeen)
                {
                    pausesSeen = run.Pauses;
                    await WaitOutPauseAsync(run, converter, sourceDone).ConfigureAwait(false);
                    scheduled = 0;
                    scheduleOffset = TimeSpan.Zero;
                    started = clock.GetTimestamp();
                    continue;
                }

                if (!converter.HasFrame)
                {
                    // Returns once what was written has gone out. A clear meanwhile ends the wait early; a pause
                    // interrupts it, and the audio the pause took back is sent again before the wait resumes.
                    try
                    {
                        await sink.FlushAsync(run.WakeToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        continue;
                    }

                    if (run.Pauses != pausesSeen)
                    {
                        // Paused during the drain: what the pause held is sent again before the drain is waited for.
                        continue;
                    }

                    break;
                }

                // Write when the frame is due on the schedule and the outbound path has room.
                bool due = false;
                while (!due)
                {
                    // Frame n is due once real time reaches its start less the lead: the first LeadFrames at once.
                    TimeSpan elapsed = clock.GetElapsedTime(started) - scheduleOffset;
                    long dueFrames = (elapsed.Ticks / PlayFrameDuration.Ticks) + LeadFrames;
                    if (dueFrames - scheduled > MaxCatchUpFrames + LeadFrames - 1)
                    {
                        // Far behind (a stalled source or outbound path): start the schedule again from now, lead and all.
                        scheduleOffset += elapsed - TimeSpan.FromTicks(scheduled * PlayFrameDuration.Ticks);
                        dueFrames = scheduled + LeadFrames;
                    }

                    if (scheduled < dueFrames && QueuedDuration(sink) < MaxPlayQueue)
                    {
                        due = true;
                        break;
                    }

                    try
                    {
                        await timer.WaitForNextTickAsync(run.WakeToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        // The wake token fired: a pause.
                        break;
                    }
                }

                // A pause between the schedule and the write: nothing is written, and the frame stays for the resume.
                if (!due || !run.BeginWrite())
                {
                    continue;
                }

                try
                {
                    // Counted before the write ends, so a pause waiting for it holds this frame too.
                    await sink.WriteAsync(converter.TakeFrame(), token).ConfigureAwait(false);
                    run.AddWritten(PlayFrameDuration);
                }
                finally
                {
                    run.EndWrite();
                }

                scheduled++;
                if (run.Cleared)
                {
                    return await ClearedAsync(run, start).ConfigureAwait(false);
                }
            }

            if (run.Cleared)
            {
                return await ClearedAsync(run, start).ConfigureAwait(false);
            }

            return new AudioPlaybackResult(TimeSpan.FromTicks(run.WrittenTicks), AudioPlaybackOutcome.Completed);
        }
        catch (OperationCanceledException) when (run.Cleared)
        {
            return await ClearedAsync(run, start).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && IsEnded)
        {
            return new AudioPlaybackResult(PlayedSince(start, run), AudioPlaybackOutcome.CallEnded);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new AudioPlaybackResult(PlayedSince(start, run), AudioPlaybackOutcome.Canceled);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or AudioStreamException &&
                                          exception is not AudioCallException && IsEnded)
        {
            return new AudioPlaybackResult(PlayedSince(start, run), AudioPlaybackOutcome.CallEnded);
        }
        finally
        {
            playback.EndRun(run);
        }
    }

    // Waits for the pause to end, then puts the audio the pause took back from the outbound path ahead of the rest.
    private static async Task WaitOutPauseAsync(AudioCallPlayback.PlaybackRun run, PlaybackConverter converter, bool sourceDone)
    {
        await run.WaitResumedAsync().ConfigureAwait(false);
        long held = run.TakeHeld();
        if (held > 0)
        {
            converter.Requeue(TimeSpan.FromTicks(held), sourceDone);
        }
    }

    // How much of this playback's audio has played: the timeline past where it started, at most what it wrote.
    private TimeSpan PlayedSince(TimeSpan start, AudioCallPlayback.PlaybackRun run) => Clamp(playback.Played - start, run.WrittenTicks);

    private static async Task<AudioPlaybackResult> ClearedAsync(AudioCallPlayback.PlaybackRun run, TimeSpan start)
    {
        AudioPlaybackClear cut = await run.Cut.ConfigureAwait(false);
        return new AudioPlaybackResult(Clamp(cut.PlayedAt - start, run.WrittenTicks), AudioPlaybackOutcome.Cleared);
    }

    private static TimeSpan Clamp(TimeSpan played, long writtenTicks)
    {
        TimeSpan most = TimeSpan.FromTicks(Math.Max(0, writtenTicks));
        return played < TimeSpan.Zero ? TimeSpan.Zero : played > most ? most : played;
    }

    private static TimeSpan QueuedDuration(IAudioSink sink) =>
        sink is IClearableAudioSink clearable ? clearable.QueuedDuration : TimeSpan.Zero;

    /// <summary>
    /// Converts PCM16 input in any supported format to whole 20 ms frames in one output format: channels mixed on the side
    /// with fewer channels, rates resampled, the result gathered until a frame is whole. Buffers are rented and reused.
    /// </summary>
    private sealed class PlaybackConverter : IDisposable
    {
        private readonly AudioFormat output;
        private readonly int frameBytes;
        private byte[] pending;
        private byte[] frame;
        private byte[] mixed = [];
        private byte[] resampled = [];
        private byte[] surround = [];
        private byte[] history = [];
        private int historyEnd;
        private int historyBytes;
        private int pendingBytes;
        private AudioFormat? input;
        private AudioResampler? resampler;

        public PlaybackConverter(AudioFormat output)
        {
            this.output = output;
            frameBytes = output.SampleRate / 50 * output.ChannelCount * sizeof(short);
            pending = ArrayPool<byte>.Shared.Rent(frameBytes * 4);
            frame = ArrayPool<byte>.Shared.Rent(frameBytes);
        }

        public bool HasFrame => pendingBytes >= frameBytes;

        /// <summary>Checks that <paramref name="format"/> converts to <paramref name="target"/>, naming the format when it does not.</summary>
        public static void Validate(in AudioFormat format, in AudioFormat target)
        {
            if (format.SampleFormat != AudioSampleFormat.Pcm16 || format.ChannelCount < 1)
            {
                throw new NotSupportedException(
                    $"Audio in {format.SampleFormat} with {format.ChannelCount} channel(s) cannot be played; play PCM16 audio.");
            }

            int channels = Math.Min(MixedChannels(format.ChannelCount), target.ChannelCount);
            if (!AudioChannelMixer.IsSupported(MixedChannels(format.ChannelCount), target.ChannelCount) ||
                !AudioResampler.IsSupported(format.SampleRate, target.SampleRate, channels))
            {
                throw new NotSupportedException(
                    $"Audio at {format.SampleRate} Hz cannot be played on a call at {target.SampleRate} Hz with {target.ChannelCount} channel(s); " +
                    "play audio at 8000, 16000, 24000, 32000, 44100, or 48000 Hz.");
            }
        }

        public void Append(ReadOnlySpan<byte> data, AudioFormat format)
        {
            if (input is not { } current || !SameFormat(current, format))
            {
                Validate(format, output);
                Finish();
                input = format;
                int channels = Math.Min(MixedChannels(format.ChannelCount), output.ChannelCount);
                resampler = format.SampleRate == output.SampleRate
                    ? null
                    : new AudioResampler(format.SampleRate, output.SampleRate, channels, AudioResamplerQuality.Standard);
            }

            int inChannels = format.ChannelCount;
            int outChannels = output.ChannelCount;
            int sampleFrameBytes = inChannels * sizeof(short);
            data = data[..(data.Length / sampleFrameBytes * sampleFrameBytes)];
            if (data.IsEmpty)
            {
                return;
            }

            if (inChannels > 2)
            {
                // Surround and other multichannel audio: every channel averaged into mono first.
                int frames = data.Length / sampleFrameBytes;
                Ensure(ref surround, frames * sizeof(short));
                ReadOnlySpan<short> from = MemoryMarshal.Cast<byte, short>(data);
                Span<short> to = MemoryMarshal.Cast<byte, short>(surround.AsSpan(0, frames * sizeof(short)));
                for (int i = 0; i < frames; i++)
                {
                    int sum = 0;
                    ReadOnlySpan<short> sampleFrame = from.Slice(i * inChannels, inChannels);
                    foreach (short sample in sampleFrame)
                    {
                        sum += sample;
                    }

                    to[i] = (short)(sum / inChannels);
                }

                data = surround.AsSpan(0, frames * sizeof(short));
                inChannels = 1;
                sampleFrameBytes = sizeof(short);
            }

            if (inChannels > outChannels)
            {
                // Down-mix first, so the resampler runs on fewer channels.
                int samplesPerChannel = data.Length / sampleFrameBytes;
                Ensure(ref mixed, samplesPerChannel * outChannels * sizeof(short));
                Span<byte> down = mixed.AsSpan(0, samplesPerChannel * outChannels * sizeof(short));
                AudioChannelMixer.Mix(data, inChannels, down, outChannels, samplesPerChannel);
                AppendResampled(down);
            }
            else if (inChannels < outChannels)
            {
                // Resample first, then up-mix.
                ReadOnlySpan<byte> rate = Resample(data);
                int samplesPerChannel = rate.Length / sampleFrameBytes;
                int bytes = samplesPerChannel * outChannels * sizeof(short);
                EnsurePending(bytes);
                AudioChannelMixer.Mix(rate, inChannels, pending.AsSpan(pendingBytes, bytes), outChannels, samplesPerChannel);
                pendingBytes += bytes;
            }
            else
            {
                AppendResampled(data);
            }
        }

        /// <summary>Writes the resampler's delayed tail and pads the last partial frame with silence.</summary>
        public void Finish()
        {
            if (resampler is { } active && input is { } format)
            {
                int channels = Math.Min(MixedChannels(format.ChannelCount), output.ChannelCount);
                int maxSamples = active.GetMaxOutputLength((active.InputSampleRate / 50) * channels);
                short[] tail = ArrayPool<short>.Shared.Rent(Math.Max(maxSamples, 1));
                try
                {
                    int samples = active.Flush(tail);
                    ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(tail.AsSpan(0, samples));
                    if (channels < output.ChannelCount)
                    {
                        int samplesPerChannel = samples / channels;
                        int size = samplesPerChannel * output.ChannelCount * sizeof(short);
                        EnsurePending(size);
                        AudioChannelMixer.Mix(bytes, channels, pending.AsSpan(pendingBytes, size), output.ChannelCount, samplesPerChannel);
                        pendingBytes += size;
                    }
                    else
                    {
                        EnsurePending(bytes.Length);
                        bytes.CopyTo(pending.AsSpan(pendingBytes));
                        pendingBytes += bytes.Length;
                    }
                }
                finally
                {
                    ArrayPool<short>.Shared.Return(tail);
                }

                active.Reset();
            }

            input = null;
            resampler = null;
            int partial = pendingBytes % frameBytes;
            if (partial != 0)
            {
                int padding = frameBytes - partial;
                EnsurePending(padding);
                pending.AsSpan(pendingBytes, padding).Clear();
                pendingBytes += padding;
            }
        }

        /// <summary>Takes the next whole frame; it stays valid until the next call. The last second taken is kept for <see cref="Requeue"/>.</summary>
        public AudioFrame TakeFrame()
        {
            pending.AsSpan(0, frameBytes).CopyTo(frame);
            pending.AsSpan(frameBytes, pendingBytes - frameBytes).CopyTo(pending);
            pendingBytes -= frameBytes;
            Remember(frame.AsSpan(0, frameBytes));
            return new AudioFrame
            {
                Data = frame.AsMemory(0, frameBytes),
                Format = output,
                SamplesPerChannel = frameBytes / (output.ChannelCount * sizeof(short))
            };
        }

        /// <summary>
        /// Puts the last <paramref name="duration"/> of the frames taken back ahead of what is pending, to be taken again:
        /// the audio a pause took back from the outbound path. At most the last second is kept. Once the input has
        /// finished (<paramref name="finished"/>) the result is padded to whole frames again.
        /// </summary>
        /// <returns>How much audio was put back.</returns>
        public TimeSpan Requeue(TimeSpan duration, bool finished)
        {
            int sampleFrameBytes = output.ChannelCount * sizeof(short);
            long sampleFrames = (long)Math.Round(duration.Ticks * (double)output.SampleRate / TimeSpan.TicksPerSecond);
            int bytes = (int)Math.Min(sampleFrames * sampleFrameBytes, historyBytes);
            bytes -= bytes % sampleFrameBytes;
            if (bytes <= 0)
            {
                return TimeSpan.Zero;
            }

            EnsurePending(bytes);
            pending.AsSpan(0, pendingBytes).CopyTo(pending.AsSpan(bytes));

            // The newest bytes of the ring, oldest first.
            int begin = historyEnd - bytes;
            if (begin >= 0)
            {
                history.AsSpan(begin, bytes).CopyTo(pending);
            }
            else
            {
                int wrapped = -begin;
                history.AsSpan(history.Length - wrapped, wrapped).CopyTo(pending);
                history.AsSpan(0, historyEnd).CopyTo(pending.AsSpan(wrapped));
            }

            // Taken again, they are remembered again.
            historyEnd = begin >= 0 ? begin : history.Length + begin;
            historyBytes -= bytes;
            pendingBytes += bytes;
            if (finished)
            {
                int partial = pendingBytes % frameBytes;
                if (partial != 0)
                {
                    int padding = frameBytes - partial;
                    EnsurePending(padding);
                    pending.AsSpan(pendingBytes, padding).Clear();
                    pendingBytes += padding;
                }
            }

            return TimeSpan.FromTicks(bytes / sampleFrameBytes * TimeSpan.TicksPerSecond / output.SampleRate);
        }

        // Keeps the last second of the frames taken, in a ring rented on first use.
        private void Remember(ReadOnlySpan<byte> taken)
        {
            if (history.Length == 0)
            {
                history = ArrayPool<byte>.Shared.Rent(frameBytes * 50);
            }

            int capacity = history.Length;
            int first = Math.Min(taken.Length, capacity - historyEnd);
            taken[..first].CopyTo(history.AsSpan(historyEnd));
            taken[first..].CopyTo(history);
            historyEnd = (historyEnd + taken.Length) % capacity;
            historyBytes = Math.Min(capacity, historyBytes + taken.Length);
        }

        public void Dispose()
        {
            ArrayPool<byte>.Shared.Return(pending);
            ArrayPool<byte>.Shared.Return(frame);
            if (history.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(history);
            }

            if (mixed.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(mixed);
            }

            if (resampled.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(resampled);
            }

            if (surround.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(surround);
            }

            pending = frame = mixed = resampled = surround = history = [];
        }

        private void AppendResampled(ReadOnlySpan<byte> data)
        {
            ReadOnlySpan<byte> rate = Resample(data);
            EnsurePending(rate.Length);
            rate.CopyTo(pending.AsSpan(pendingBytes));
            pendingBytes += rate.Length;
        }

        private ReadOnlySpan<byte> Resample(ReadOnlySpan<byte> data)
        {
            if (resampler is null)
            {
                return data;
            }

            Ensure(ref resampled, resampler.GetMaxOutputLength(data.Length / sizeof(short)) * sizeof(short));
            int bytes = resampler.Process(data, resampled);
            return resampled.AsSpan(0, bytes);
        }

        private void EnsurePending(int more)
        {
            if (pendingBytes + more <= pending.Length)
            {
                return;
            }

            byte[] larger = ArrayPool<byte>.Shared.Rent(Math.Max(pendingBytes + more, pending.Length * 2));
            pending.AsSpan(0, pendingBytes).CopyTo(larger);
            ArrayPool<byte>.Shared.Return(pending);
            pending = larger;
        }

        private static void Ensure(ref byte[] buffer, int size)
        {
            if (buffer.Length >= size)
            {
                return;
            }

            if (buffer.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            buffer = ArrayPool<byte>.Shared.Rent(size);
        }

        // More than two channels are averaged into mono before anything else.
        private static int MixedChannels(int channels) => channels > 2 ? 1 : channels;

        private static bool SameFormat(in AudioFormat left, in AudioFormat right) =>
            left.SampleFormat == right.SampleFormat && left.SampleRate == right.SampleRate && left.ChannelCount == right.ChannelCount;
    }

    /// <summary>The inbound endpoint of a call that receives no audio here: already completed, so reads end at once.</summary>
    private sealed class CompletedAudioSource(AudioFormat format) : IAudioSource
    {
        public AudioFormat Format => format;

        public bool CanChangeFormat => false;

        public AudioSourceState State => AudioSourceState.Completed;

        public bool TryRead(out AudioFrame frame)
        {
            frame = default;
            return false;
        }

        public ValueTask<AudioReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<AudioReadResult>(new AudioReadResult { HasFrame = false });
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
