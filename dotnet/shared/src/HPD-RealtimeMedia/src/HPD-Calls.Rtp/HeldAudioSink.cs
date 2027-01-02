#nullable enable

using System.Buffers;
using HPD.Audio.Primitives;

namespace HPD.Calls.Rtp;

/// <summary>
/// Where an audio's outbound frames go before there is anything to send them on (<see cref="RtpAudioChannel.HoldOutbound"/>):
/// they are held, up to a capacity, and handed to the first pipeline's sink when it is there, which this sink then forwards
/// to for as long as it stays attached. The playback timeline is one with that pipeline's: what is held counts as written and
/// not played, so a playback waits, a mark stays pending, and a picture that follows the sound does not run ahead.
/// </summary>
internal sealed class HeldAudioSink(AudioFormat format, TimeSpan capacity, Action firstWrite) : IClearableAudioSink, IAudioPlaybackTracker
{
    private readonly Lock gate = new();
    private readonly int frameBytes = format.SampleRate / 50 * format.ChannelCount * sizeof(short);
    private readonly int capacityBytes =
        (int)(capacity.Ticks * format.SampleRate / TimeSpan.TicksPerSecond) * format.ChannelCount * sizeof(short);
    private Action? first = firstWrite;
    private byte[]? held;
    private int length;
    private IAudioSink? target;
    private IAudioPlaybackTracker? tracker;
    private IAudioPlaybackObserver? observer;
    private bool abandoned;

    // Completed, and replaced, when what waits may look again: the hand-over, a clear, or the end.
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public AudioFormat? PreferredFormat => format;

    public AudioSinkState State => Volatile.Read(ref abandoned) ? AudioSinkState.Completed : AudioSinkState.Open;

    public AudioPlaybackAccuracy PlaybackAccuracy => AudioPlaybackAccuracy.Sent;

    public TimeSpan QueuedDuration
    {
        get
        {
            IAudioSink? sink;
            lock (gate)
            {
                sink = target;
                if (sink is null)
                {
                    return HeldLocked();
                }
            }

            return sink is IClearableAudioSink clearable ? clearable.QueuedDuration : TimeSpan.Zero;
        }
    }

    /// <summary>Hands what is held to the pipeline's sink, and forwards to it from now on.</summary>
    /// <param name="sink">The sink, converting to the pipeline's format if need be.</param>
    /// <param name="playback">The pipeline's own sink, whose timeline starts where this one does: at nothing.</param>
    public void Release(IAudioSink sink, IAudioPlaybackTracker? playback)
    {
        lock (gate)
        {
            if (abandoned || target is not null)
            {
                return;
            }

            playback?.SetPlaybackObserver(observer);
            for (int offset = 0; offset < length; offset += frameBytes)
            {
                int bytes = Math.Min(frameBytes, length - offset);
                sink.TryWrite(new AudioFrame
                {
                    Data = held.AsMemory(offset, bytes),
                    Format = format,
                    SamplesPerChannel = bytes / (format.ChannelCount * sizeof(short))
                });
            }

            tracker = playback;
            target = sink;
            ReturnLocked();
            SignalLocked();
        }
    }

    /// <summary>Drops what is held and takes no more, if it has not been handed over.</summary>
    public void Abandon()
    {
        lock (gate)
        {
            if (target is null)
            {
                Volatile.Write(ref abandoned, true);
                first = null;
                ReturnLocked();
                SignalLocked();
            }
        }
    }

    public bool TryWrite(in AudioFrame frame)
    {
        IAudioSink? sink;
        Action? announce;
        bool taken = false;
        lock (gate)
        {
            sink = target;
            announce = first;
            first = null;
            if (sink is null && !abandoned)
            {
                taken = TryHoldLocked(frame.Data.Span);
            }
        }

        announce?.Invoke();
        return sink?.TryWrite(frame) ?? taken;
    }

    public async ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (true)
        {
            IAudioSink? sink;
            Task wait;
            Action? announce;
            bool done;
            lock (gate)
            {
                sink = target;
                announce = first;
                first = null;

                // After the end what is written is dropped, as on any path nobody listens to.
                done = sink is null && (abandoned || TryHoldLocked(frame.Data.Span));
                wait = changed.Task;
            }

            announce?.Invoke();
            if (done)
            {
                return;
            }

            if (sink is not null)
            {
                await sink.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
                return;
            }

            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            IAudioSink? sink;
            Task wait;
            lock (gate)
            {
                sink = target;
                if (sink is null && (abandoned || length == 0))
                {
                    return;
                }

                wait = changed.Task;
            }

            if (sink is not null)
            {
                await sink.FlushAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        IAudioSink? sink;
        lock (gate)
        {
            sink = target;
            if (sink is null)
            {
                TimeSpan discarded = HeldLocked();
                length = 0;
                observer?.OnPlaybackCleared(TimeSpan.Zero, discarded);
                SignalLocked();
            }
        }

        return sink is IClearableAudioSink clearable ? clearable.ClearAsync(cancellationToken) : ValueTask.CompletedTask;
    }

    public ValueTask CompleteAsync(CancellationToken cancellationToken = default)
    {
        Abandon();
        IAudioSink? sink;
        lock (gate)
        {
            sink = target;
        }

        return sink?.CompleteAsync(cancellationToken) ?? ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Abandon();
        return ValueTask.CompletedTask;
    }

    public void GetPlaybackPosition(out TimeSpan played, out TimeSpan written)
    {
        IAudioPlaybackTracker? playback;
        lock (gate)
        {
            playback = tracker;
            if (playback is null)
            {
                played = TimeSpan.Zero;
                written = HeldLocked();
                return;
            }
        }

        playback.GetPlaybackPosition(out played, out written);
    }

    public TimeSpan MarkPlaybackPosition()
    {
        IAudioPlaybackTracker? playback;
        lock (gate)
        {
            playback = tracker;
            if (playback is null)
            {
                return HeldLocked();
            }
        }

        return playback.MarkPlaybackPosition();
    }

    public void SetPlaybackObserver(IAudioPlaybackObserver? next)
    {
        IAudioPlaybackTracker? playback;
        lock (gate)
        {
            observer = next;
            playback = tracker;
        }

        playback?.SetPlaybackObserver(next);
    }

    private TimeSpan HeldLocked() =>
        TimeSpan.FromTicks(length / (format.ChannelCount * sizeof(short)) * TimeSpan.TicksPerSecond / format.SampleRate);

    private bool TryHoldLocked(ReadOnlySpan<byte> data)
    {
        if (data.Length > capacityBytes - length)
        {
            return false;
        }

        held ??= ArrayPool<byte>.Shared.Rent(capacityBytes);
        data.CopyTo(held.AsSpan(length));
        length += data.Length;
        return true;
    }

    private void ReturnLocked()
    {
        length = 0;
        if (held is not null)
        {
            ArrayPool<byte>.Shared.Return(held);
            held = null;
        }
    }

    private void SignalLocked()
    {
        TaskCompletionSource signal = changed;
        changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.TrySetResult();
    }
}
