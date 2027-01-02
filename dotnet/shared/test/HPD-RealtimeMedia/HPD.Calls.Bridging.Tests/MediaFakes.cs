#nullable enable

using System.Collections.Concurrent;
using HPD.Audio.Primitives;
using HPD.Buffers;
using HPD.Calls.Tests;
using HPD.Video.Primitives;

namespace HPD.Calls.Bridging.Tests;

/// <summary>A call with all four media that the test drives as its call kind would.</summary>
internal sealed class MediaCall : Call
{
    public static readonly VideoFrameFormat Small = new() { PixelFormat = VideoPixelFormat.I420, Width = 4, Height = 4 };

    private readonly TimeProvider? clock;
    private readonly CallAudioRoute voice;
    private readonly CallAudioRoute? screenSound;

    public MediaCall(
        string id,
        Leases leases,
        TimeProvider? clock = null,
        bool camera = true,
        bool screen = true,
        bool screenAudio = true,
        int pictureCapacity = 3,
        IAudioFrameViewSink? screenInboundSink = null)
        : base(id, CallDirection.Inbound, new CallIdentity("test"), new MediaCallOptions())
    {
        this.clock = clock;
        Leases = leases;
        voice = SupportAudio(Audio);
        voice.CreateEndpoints(TestCall.Pcm8k, true, true);
        Voice = new SoundEnd(voice);
        if (screenAudio)
        {
            screenSound = SupportAudio(ScreenAudio);
            if (screenInboundSink is not null)
            {
                screenSound.SetInboundOptions(screenInboundSink, 50);
            }

            screenSound.CreateEndpoints(TestCall.Pcm8k, true, true);
            ScreenSound = new SoundEnd(screenSound);
        }

        Camera = camera ? new PictureEnd(SupportVideo(Video, pictureCapacity), leases) : null!;
        Shared = screen ? new PictureEnd(SupportVideo(Screen), leases) : null!;
    }

    public Leases Leases { get; }

    public SoundEnd Voice { get; }

    public SoundEnd? ScreenSound { get; }

    public PictureEnd Camera { get; }

    public PictureEnd Shared { get; }

    public override CallStatistics Statistics => default;

    protected override TimeProvider TimeProvider => clock ?? base.TimeProvider;

    public void Connect()
    {
        Voice.Open();
        ScreenSound?.Open();
        SetConnected();
    }

    public void Degrade() => Transition(CallState.Disconnected);

    public void Restore() => Transition(CallState.Connected);

    protected override ValueTask OnClosingAsync() => ValueTask.CompletedTask;

    private sealed record MediaCallOptions : CallOptions;
}

/// <summary>One audio of a <see cref="MediaCall"/>: what the peer says, and what is sent to it.</summary>
internal sealed class SoundEnd(CallAudioRoute route)
{
    private int said;

    public SlowSink Sent { get; } = new();

    public void Open()
    {
        route.AttachOutbound(Sent);
        route.OpenOutbound();
    }

    public void SetDirections(bool canReceive, bool canSend) => route.SetDirections(canReceive, canSend);

    /// <summary>The peer says 20 ms, captured from <paramref name="milliseconds"/> on.</summary>
    public void Say(int? milliseconds = null)
    {
        short[] samples = new short[160];
        samples[0] = (short)Interlocked.Increment(ref said);
        route.InboundSink!.TryWrite(new AudioFrameView(
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples.AsSpan()), TestCall.Pcm8k, 160,
            captureTime: milliseconds is { } at ? TimeSpan.FromMilliseconds(at) : null));
    }
}

/// <summary>
/// An outbound sink that keeps what it is given: with <see cref="Hold"/> it queues it and sends a frame when told to, so
/// that the test says when a sound has left.
/// </summary>
internal sealed class SlowSink : IClearableAudioSink, IAudioPlaybackTracker
{
    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(20);
    private readonly object gate = new();
    private IAudioPlaybackObserver? observer;
    private long sent;
    private long queued;
    private int frames;
    private int clears;

    public bool Hold { get; set; }

    public int Frames => Volatile.Read(ref frames);

    public int Clears => Volatile.Read(ref clears);

    public TimeSpan? ReportedQueue { get; set; }

    public TimeSpan QueuedDuration
    {
        get
        {
            lock (gate)
            {
                return ReportedQueue ?? Frame * queued;
            }
        }
    }

    public AudioFormat? PreferredFormat => TestCall.Pcm8k;

    public AudioSinkState State => AudioSinkState.Open;

    public AudioPlaybackAccuracy PlaybackAccuracy => AudioPlaybackAccuracy.Sent;

    /// <summary>The oldest queued frame leaves.</summary>
    public void Send()
    {
        lock (gate)
        {
            if (queued > 0)
            {
                queued--;
                sent++;
                observer?.OnPlaybackProgress(Frame * sent);
            }
        }
    }

    public void GetPlaybackPosition(out TimeSpan played, out TimeSpan written)
    {
        lock (gate)
        {
            played = Frame * sent;
            written = Frame * (sent + queued);
        }
    }

    public TimeSpan MarkPlaybackPosition() => Frame * (sent + queued);

    public void SetPlaybackObserver(IAudioPlaybackObserver? next)
    {
        lock (gate)
        {
            observer = next;
        }
    }

    public bool TryWrite(in AudioFrame frame)
    {
        lock (gate)
        {
            queued++;
            if (!Hold)
            {
                sent += queued;
                queued = 0;
                observer?.OnPlaybackProgress(Frame * sent);
            }
        }

        Interlocked.Increment(ref frames);
        return true;
    }

    public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
    {
        TryWrite(frame);
        return ValueTask.CompletedTask;
    }

    public ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            queued = 0;
        }

        Interlocked.Increment(ref clears);
        return ValueTask.CompletedTask;
    }

    public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask CompleteAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>One video of a <see cref="MediaCall"/>: what the peer shows and asks for, and what is sent to it.</summary>
internal sealed class PictureEnd : IVideoSink
{
    private readonly CallVideoRoute route;
    private readonly Leases leases;
    private readonly ConcurrentQueue<string> log = new();

    public PictureEnd(CallVideoRoute route, Leases leases)
    {
        this.route = route;
        this.leases = leases;
        route.SetDirections(true, true);
        route.AttachSender(this, static () => { });
        route.AttachPictureEnded(ended => log.Enqueue(ended ? "ended" : "began"));
        route.AttachSourceReduced(reduced => Reduced.Enqueue(reduced));
    }

    /// <summary>The marks of the pictures sent to the peer, with "ended" and "began" where the picture ended and began.</summary>
    public string[] Log => [.. log];

    public int Count => log.Count(entry => entry is not ("ended" or "began"));

    public ConcurrentQueue<bool> Reduced { get; } = new();

    public ConcurrentQueue<TimeSpan?> SentCaptureTimes { get; } = new();

    public VideoReceiveWanted Wanted => route.ReceiveWanted;

    public void SetDirections(bool canReceive, bool canSend) => route.SetDirections(canReceive, canSend);

    public void Ask(VideoReceiveRequest request) => route.SetPeerRequest(request);

    public void Pause(VideoPause reason, bool paused) => route.SetSendPaused(reason, paused);

    /// <summary>The peer's picture arrives; false when this side takes none now.</summary>
    public bool Show(int mark, int? milliseconds = null)
    {
        OwnedVideoFrame frame = leases.Picture(mark, milliseconds);
        if (route.InboundSink.TryWrite(frame))
        {
            return true;
        }

        frame.Dispose();
        return false;
    }

    public bool TryWrite(in VideoFrame frame) => throw new InvalidOperationException("A bridge hands pictures on with their ownership.");

    public bool TryWrite(in OwnedVideoFrame frame)
    {
        SentCaptureTimes.Enqueue(frame.Frame.CaptureTime);
        log.Enqueue(frame.Frame.Y.Data.Span[0].ToString(System.Globalization.CultureInfo.InvariantCulture));
        frame.Dispose();
        return true;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Hands out pictures and counts the ones not given back.</summary>
internal sealed class Leases
{
    private int outstanding;
    private int twice;

    public int Outstanding => Volatile.Read(ref outstanding);

    public int DisposedTwice => Volatile.Read(ref twice);

    public OwnedVideoFrame Picture(int mark, int? milliseconds = null)
    {
        var lease = new Lease(this);
        lease.Memory.Span[0] = (byte)mark;
        Interlocked.Increment(ref outstanding);
        return new OwnedVideoFrame
        {
            Frame = VideoFrame.CreateContiguous(MediaCall.Small, lease.Memory) with
            {
                CaptureTime = milliseconds is { } at ? TimeSpan.FromMilliseconds(at) : null
            },
            Lease = lease
        };
    }

    private sealed class Lease(Leases owner) : IByteBufferLease
    {
        private int disposed;

        public Memory<byte> Memory { get; } = new byte[MediaCall.Small.ByteLength];

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                Interlocked.Decrement(ref owner.outstanding);
            }
            else
            {
                Interlocked.Increment(ref owner.twice);
            }
        }
    }
}
