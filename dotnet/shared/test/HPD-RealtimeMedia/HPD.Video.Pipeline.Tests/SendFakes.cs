#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Net;
using HPD.Media.RtpTransport;
using HPD.Media.Rtp.Video;
using HPD.Media.Transport;
using HPD.Video.Codecs;
using HPD.Video.Primitives;

namespace HPD.Video.Pipeline.Tests;

/// <summary>A path that keeps what the transport sends.</summary>
internal sealed class RecordingPath : IDatagramPath
{
    private readonly List<byte[]> sent = [];
    private long datagrams;

    /// <summary>False to only count, so that the path allocates nothing.</summary>
    public bool Records { get; set; } = true;

    public long Datagrams => Interlocked.Read(ref datagrams);

    public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 10000);

    public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 20000);

    public PathState State => PathState.Ready;

    public int Count
    {
        get
        {
            lock (sent)
            {
                return sent.Count;
            }
        }
    }

    public byte[] this[int index]
    {
        get
        {
            lock (sent)
            {
                return sent[index];
            }
        }
    }

    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<PathStateChange?>(null);

    public ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new DatagramReceiveResult { HasDatagram = false });

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref datagrams);
        if (Records)
        {
            lock (sent)
            {
                sent.Add(payload.ToArray());
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>What the test encoder was given for one frame.</summary>
internal sealed record EncodedInput(int Id, int Width, int Height, uint RtpTimestamp, bool KeyFrame, VideoPixelFormat PixelFormat, byte FirstSample);

/// <summary>
/// An encoder of the test codec: each frame refers to the one before, or to those of its temporal layers' pattern, so a frame that is not
/// sent is missed.
/// </summary>
internal sealed class SendTestEncoder(SendTestCodecs owner) : IVideoEncoder
{
    private VideoEncoderConfiguration configuration;
    private bool keyFrameNext = true;
    private VideoTemporalPattern pattern = new(VideoScalabilityMode.L1T1);
    private readonly List<int> made = [];
    private int sinceKeyFrame;

    public VideoEncoderInfo Info { get; } = new()
    {
        Encoding = VideoEncoding.Vp8,
        Implementation = "test",
        ScalabilityModes = Enum.GetValues<VideoScalabilityMode>(),
        MinWidth = 1,
        MinHeight = 1,
        MaxWidth = 16384,
        MaxHeight = 16384,
        MinBitrate = 30_000,
        MaxBitrate = 100_000_000,
    };

    public VideoCodecStatus Configure(in VideoEncoderConfiguration next)
    {
        if (owner.Refuses?.Invoke(next) == true)
        {
            return VideoCodecStatus.UnsupportedConfiguration;
        }

        configuration = next;
        owner.Configurations.Add(next);
        pattern = new VideoTemporalPattern(next.ScalabilityMode);
        keyFrameNext = true;
        return VideoCodecStatus.Success;
    }

    public void SetRates(in VideoEncoderRates rates) => owner.Rates.Add((rates.TotalBitrate, rates.FrameRate));

    public void RequestKeyFrame()
    {
        owner.KeyFramesRequested++;
        keyFrameNext = true;
    }

    public VideoCodecStatus Encode(in VideoFrame frame, IEncodedVideoFrameSink sink)
    {
        Assert.Equal(configuration.Width, frame.Format.Width);
        Assert.Equal(configuration.Height, frame.Format.Height);
        owner.BeforeEncode?.Invoke();
        owner.Costs?.Invoke(frame.Format.Width);
        if (owner.Status != VideoCodecStatus.Success)
        {
            return owner.Status;
        }

        if (owner.Drops?.Invoke() == true)
        {
            sink.FrameDropped(frame.RtpTimestamp!.Value);
            return VideoCodecStatus.Success;
        }

        bool key = keyFrameNext || (configuration.KeyFrameInterval is int interval && sinceKeyFrame >= interval);
        keyFrameNext = false;
        sinceKeyFrame = key ? 1 : sinceKeyFrame + 1;
        int id = owner.Frames.Count;
        VideoTemporalStep step = pattern.Next(key);
        pattern.Encoded(key);
        int[] references = [.. Enumerable.Range(0, step.Dependencies.ReferenceCount).Select(i => made[^step.Dependencies.GetReference(i)])];
        made.Add(id);
        int size = owner.Size(key);
        bool h264 = configuration.Format.Encoding == VideoEncoding.H264;
        int version = owner.Configurations.Count - 1;
        byte[] data;
        if (!h264)
        {
            data = TestCodec.Vp8(id, references, key, size);
        }
        else
        {
            var units = new List<byte[]>();
            if (key)
            {
                units.Add(TestCodec.Sps(version));
                units.Add(TestCodec.Pps(version));
            }

            // Mode 0 sends one unit a packet, so the frame is cut into slices that fit.
            int slices = configuration.Format.H264!.Value.Mode == H264PacketizationMode.SingleNal && !owner.OneSlice ? (size / 700) + 1 : 1;
            for (int i = 0; i < slices; i++)
            {
                units.Add(TestCodec.Slice(id, references, key, version, i * 20, (size / slices) + 20));
            }

            data = TestCodec.AnnexB(units);
        }

        owner.Frames.Add(id, new TestFrame { Id = id, References = references, IsKeyFrame = key, SetVersion = version, Data = data });
        owner.Inputs.Add(new EncodedInput(id, frame.Format.Width, frame.Format.Height, frame.RtpTimestamp!.Value, key, frame.Format.PixelFormat, frame.Y.Data.Span[0]));
        bool taken = sink.TryWrite(new EncodedVideoFrame
        {
            Format = configuration.Format,
            Data = data,
            IsKeyFrame = key,
            Width = frame.Format.Width,
            Height = frame.Format.Height,
            RtpTimestamp = frame.RtpTimestamp,
            Layers = step.Layers,
            Dependencies = step.Dependencies,
        });

        // As the real encoders answer a sink that refuses.
        return taken ? VideoCodecStatus.Success : VideoCodecStatus.SinkBackpressure;
    }

    public ValueTask DisposeAsync()
    {
        owner.Disposed++;
        return ValueTask.CompletedTask;
    }
}

/// <summary>Makes test encoders and records what was asked of them.</summary>
internal sealed class SendTestCodecs : IVideoCodecFactory
{
    public IReadOnlyList<VideoCodecCapability> Capabilities { get; } = [];

    public List<VideoEncoderConfiguration> Configurations { get; } = [];

    public List<(long Bitrate, double FrameRate)> Rates { get; } = [];

    public Dictionary<int, TestFrame> Frames { get; } = [];

    public List<EncodedInput> Inputs { get; } = [];

    public Func<bool, int> Size { get; set; } = static key => key ? 3000 : 600;

    public Func<bool>? Drops { get; set; }

    public Func<VideoEncoderConfiguration, bool>? Refuses { get; set; }

    public Action? BeforeEncode { get; set; }

    /// <summary>Told the width of each frame as it is encoded: where a test lets the time it took pass.</summary>
    public Action<int>? Costs { get; set; }

    public VideoCodecStatus Status { get; set; }

    public int KeyFramesRequested { get; set; }

    /// <summary>Makes each H.264 frame one unit, however long.</summary>
    public bool OneSlice { get; set; }

    public int Created { get; set; }

    public int Disposed { get; set; }

    public bool TryCreateEncoder(
        in EncodedVideoFormat format,
        in VideoEncoderConfiguration configuration,
        [NotNullWhen(true)] out IVideoEncoder? encoder,
        [NotNullWhen(false)] out string? reason)
    {
        var made = new SendTestEncoder(this);
        if (made.Configure(configuration) != VideoCodecStatus.Success)
        {
            encoder = null;
            reason = "refused by the test";
            return false;
        }

        Created++;
        encoder = made;
        reason = null;
        return true;
    }

    public bool TryCreateDecoder(in EncodedVideoFormat format, [NotNullWhen(true)] out IVideoDecoder? decoder, [NotNullWhen(false)] out string? reason)
    {
        decoder = null;
        reason = "not here";
        return false;
    }
}

/// <summary>The real packetiser, with a hook before each payload: the place to take the sender away inside a frame.</summary>
internal sealed class HookedPacketizer(IRtpVideoPacketizer inner, Action<int> before) : IRtpVideoPacketizer
{
    private int index;

    public VideoCodecStatus Begin(in EncodedVideoFrame frame, in RtpVideoPayloadLimits limits)
    {
        index = 0;
        return inner.Begin(frame, limits);
    }

    public bool TryNext(Span<byte> payload, out int length, out bool marker)
    {
        bool more = inner.TryNext(payload, out length, out marker);
        if (more)
        {
            before(index++);
        }

        return more;
    }
}
