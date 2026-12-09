using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using HPD.Audio.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.Resampling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pipe = System.Threading.Channels;

namespace HPD.Agent.Voice.Pipeline.Inbound;

/// <summary>
/// The call's only inbound audio reader (tracker item 2). Each frame from <c>AudioCall.ReadAudioAsync</c> is valid only
/// until the next <c>MoveNext</c>, so the pump converts it once, straight into a pooled buffer, to 16 kHz mono PCM16, and
/// gives that buffer to every consumer. Each consumer has its own bounded buffer that drops its oldest frame when full.
/// </summary>
/// <remarks>
/// <para>
/// A pooled buffer goes back to the pool once every consumer has dropped its frame: read the next
/// frame, lost it to a full buffer, or completed. A consumer's frame is therefore valid until it reads its next frame.
/// </para>
/// <para>
/// Positions are the converted audio's own clock: the samples delivered so far, from the first frame the pump read.
/// Frames that are not PCM16 are skipped (calls deliver PCM16). <c>AudioCallOptions.InboundAudioSink</c> is not used: it
/// is fixed when the call is created, before the call is handed to voice.
/// </para>
/// </remarks>
internal sealed class InboundAudioPump : IInboundAudioPump
{
    /// <summary>The rate consumers get: what VAD, Smart Turn and STT read.</summary>
    public const int SampleRate = 16_000;

    private static readonly AudioFormat Output = new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = SampleRate, ChannelCount = 1 };

    private readonly Func<CancellationToken, IAsyncEnumerable<AudioFrame>> _source;
    private readonly ILogger _logger;
    private readonly ArrayPool<byte> _pool;
    private readonly object _gate = new();
    private Subscription[] _subscriptions = [];
    private AudioResampler? _resampler;
    private byte[] _mix = [];
    private long _samples;
    private int _running;
    private bool _skippedFormat;
    private bool _completed;

    /// <summary>Reads <paramref name="call"/>'s inbound audio.</summary>
    public InboundAudioPump(AudioCall call, ILogger? logger = null)
        : this(call.ReadAudioAsync, logger)
    {
    }

    /// <summary>Reads the frames <paramref name="source"/> yields: each valid until the next <c>MoveNext</c>.</summary>
    /// <param name="source">The frames.</param>
    /// <param name="logger">Where format problems and drops are logged.</param>
    /// <param name="pool">Where frame buffers come from; <see cref="ArrayPool{T}.Shared"/> by default.</param>
    internal InboundAudioPump(
        Func<CancellationToken, IAsyncEnumerable<AudioFrame>> source,
        ILogger? logger = null,
        ArrayPool<byte>? pool = null)
    {
        _source = source;
        _logger = logger ?? NullLogger.Instance;
        _pool = pool ?? ArrayPool<byte>.Shared;
    }

    /// <summary>The frames each consumer lost to a full buffer, by consumer name.</summary>
    public IReadOnlyDictionary<string, long> Dropped
    {
        get
        {
            lock (_gate)
                return _subscriptions.ToDictionary(static s => s.Consumer, static s => Interlocked.Read(ref s.DroppedCount), StringComparer.Ordinal);
        }
    }

    public Pipe.ChannelReader<InboundAudioFrame> Subscribe(string consumer, int capacity)
    {
        ArgumentException.ThrowIfNullOrEmpty(consumer);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        var subscription = new Subscription(consumer, capacity);
        lock (_gate)
        {
            if (_completed)
                subscription.Complete();
            else
                _subscriptions = [.. _subscriptions, subscription];
        }
        return subscription.Reader;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0)
            throw new InvalidOperationException("The pump is already running: a call has one inbound audio reader.");

        Exception? failure = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                Reading? reading = null;
                Task? held;
                lock (_gate)
                {
                    held = _held?.Task;
                    if (held is null)
                        _reading = reading = new Reading(cancellationToken);
                }
                if (held is not null)
                {
                    // Paused: someone else reads the call's audio until the resume.
                    await held.WaitAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    await foreach (var frame in _source(reading!.Token.Token).ConfigureAwait(false))
                        Fan(frame);
                }
                catch (OperationCanceledException) when (reading!.Paused && !cancellationToken.IsCancellationRequested)
                {
                }
                finally
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_reading, reading))
                            _reading = null;
                    }
                    reading!.Token.Dispose();
                    reading.Stopped.TrySetResult();
                }

                if (!reading.Paused)
                    break; // the call's inbound side ended
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The call ended or the session stopped hearing it.
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            CompleteAll(failure);
        }
    }

    public async ValueTask PauseAsync(CancellationToken cancellationToken)
    {
        Reading? reading;
        lock (_gate)
        {
            if (_held is not null)
                return;
            _held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            reading = _reading;
            if (reading is not null)
                reading.Paused = true;
        }
        if (reading is null)
            return; // not reading now: the next read waits for the resume
        try
        {
            await reading.Token.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The read already ended.
        }
        await reading.Stopped.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Resume()
    {
        TaskCompletionSource? held;
        lock (_gate)
        {
            held = _held;
            _held = null;
        }
        held?.TrySetResult();
    }

    /// <summary>One stretch of reading the call's audio, between pauses.</summary>
    private sealed class Reading(CancellationToken stop)
    {
        public CancellationTokenSource Token { get; } = CancellationTokenSource.CreateLinkedTokenSource(stop);

        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public volatile bool Paused;
    }

    private Reading? _reading;
    private TaskCompletionSource? _held;

    public ValueTask DisposeAsync()
    {
        CompleteAll(null);
        Subscription[] subscriptions;
        lock (_gate)
            subscriptions = _subscriptions;
        foreach (var subscription in subscriptions)
            subscription.Drain();
        return ValueTask.CompletedTask;
    }

    // Converts one frame into a pooled buffer and gives it to every consumer. Runs on the reading task only.
    private void Fan(in AudioFrame frame)
    {
        var subscriptions = Volatile.Read(ref _subscriptions);
        var format = frame.Format;
        if (format.SampleFormat != AudioSampleFormat.Pcm16 || format.ChannelCount is not (1 or 2) ||
            !AudioResampler.IsSupported(format.SampleRate, SampleRate, 1))
        {
            if (!_skippedFormat)
            {
                _skippedFormat = true;
                _logger.LogWarning(
                    "Inbound audio in {Format} at {Rate} Hz with {Channels} channels is skipped: the pump reads PCM16, mono or stereo, at 8 to 48 kHz.",
                    format.SampleFormat, format.SampleRate, format.ChannelCount);
            }
            return;
        }

        var samples = frame.SamplesPerChannel;
        var data = frame.Data.Span;
        var length = samples * format.ChannelCount * 2;
        if (samples <= 0 || data.Length < length || subscriptions.Length == 0)
        {
            // Keep the clock right even when nobody listens.
            if (samples > 0)
                _samples += (long)samples * SampleRate / format.SampleRate;
            return;
        }

        ReadOnlySpan<byte> mono = data[..length];
        if (format.ChannelCount == 2)
        {
            if (_mix.Length < samples * 2)
                _mix = new byte[samples * 2];
            AudioChannelMixer.Mix(mono, 2, _mix, 1, samples);
            mono = _mix.AsSpan(0, samples * 2);
        }

        if (_resampler is null || _resampler.InputSampleRate != format.SampleRate)
            _resampler = new AudioResampler(format.SampleRate, SampleRate, 1);

        // The one copy: straight from the call's frame (or the mix) into the pooled buffer.
        var buffer = _pool.Rent(_resampler.GetMaxOutputLength(samples) * 2);
        var written = _resampler.Process(mono, buffer);
        if (written == 0)
        {
            _pool.Return(buffer);
            return;
        }

        var outSamples = written / 2;
        var position = TimeSpan.FromTicks(_samples * TimeSpan.TicksPerSecond / SampleRate);
        _samples += outSamples;
        var shared = new SharedBuffer(_pool, buffer, subscriptions.Length + 1);
        var inbound = new InboundAudioFrame(buffer.AsMemory(0, written), Output, outSamples, position);
        foreach (var subscription in subscriptions)
            subscription.Write(new Entry(shared, inbound));
        shared.Release(); // the pump's own reference
    }

    private void CompleteAll(Exception? failure)
    {
        Subscription[] subscriptions;
        lock (_gate)
        {
            if (_completed)
                return;
            _completed = true;
            subscriptions = _subscriptions;
        }

        foreach (var subscription in subscriptions)
        {
            subscription.Complete(failure);
            var dropped = Interlocked.Read(ref subscription.DroppedCount);
            if (dropped > 0)
                _logger.LogInformation(
                    "Inbound audio consumer {Consumer} fell behind and lost {Dropped} frames.", subscription.Consumer, dropped);
        }
    }

    /// <summary>A pooled buffer shared by the consumers it was given to; returned when the last lets go.</summary>
    internal sealed class SharedBuffer(ArrayPool<byte> pool, byte[] buffer, int references)
    {
        private int _references = references;

        public byte[] Buffer { get; } = buffer;

        public void Release()
        {
            var left = Interlocked.Decrement(ref _references);
            if (left == 0)
                pool.Return(Buffer);
            else if (left < 0)
                throw new InvalidOperationException("A pooled inbound frame was released twice.");
        }
    }

    private readonly record struct Entry(SharedBuffer Buffer, InboundAudioFrame Frame);

    /// <summary>One consumer: a drop-oldest buffer of shared frames, and the frame it is reading.</summary>
    private sealed class Subscription
    {
        private readonly Pipe.Channel<Entry> _queue;

        public long DroppedCount;

        public Subscription(string consumer, int capacity)
        {
            Consumer = consumer;
            _queue = Pipe.Channel.CreateBounded<Entry>(
                new Pipe.BoundedChannelOptions(capacity)
                {
                    FullMode = Pipe.BoundedChannelFullMode.DropOldest,
                    SingleReader = false, // the consumer, and Drain on dispose
                    SingleWriter = true,
                    AllowSynchronousContinuations = false
                },
                dropped =>
                {
                    Interlocked.Increment(ref DroppedCount);
                    dropped.Buffer.Release();
                });
            Reader = new FrameReader(_queue.Reader);
        }

        public string Consumer { get; }

        public FrameReader Reader { get; }

        public void Write(Entry entry)
        {
            if (!_queue.Writer.TryWrite(entry))
                entry.Buffer.Release(); // completed: the consumer is gone
        }

        public void Complete(Exception? failure = null) => _queue.Writer.TryComplete(failure);

        /// <summary>Returns the frames nobody read to the pool; the frame a consumer still holds is left to the GC.</summary>
        public void Drain() => Reader.Drain();
    }

    /// <summary>The consumer's reader: reading a frame lets go of the one read before it.</summary>
    private sealed class FrameReader(Pipe.ChannelReader<Entry> inner) : Pipe.ChannelReader<InboundAudioFrame>
    {
        private SharedBuffer? _held;

        public override Task Completion => inner.Completion;

        public override bool CanCount => inner.CanCount;

        public override int Count => inner.Count;

        public override bool TryRead([MaybeNullWhen(false)] out InboundAudioFrame item)
        {
            Interlocked.Exchange(ref _held, null)?.Release();
            if (inner.TryRead(out var entry))
            {
                _held = entry.Buffer;
                item = entry.Frame;
                return true;
            }
            item = default;
            return false;
        }

        public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) =>
            inner.WaitToReadAsync(cancellationToken);

        public void Drain()
        {
            while (inner.TryRead(out var entry))
                entry.Buffer.Release();
        }
    }
}
