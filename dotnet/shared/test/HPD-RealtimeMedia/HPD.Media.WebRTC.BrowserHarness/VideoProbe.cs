// The video call of the harness: it writes a numbered camera and a numbered screen and a 600 Hz tone, reads what the browser
// sends on call.Video, call.Screen and call.Audio, and reports what it saw at /video/status.

using System.Buffers.Binary;
using System.Collections.Concurrent;
using HPD.Audio.Primitives;
using HPD.Calls;
using HPD.Calls.WebRTC;
using HPD.Video.Primitives;

/// <summary>The pictures of the harness and its pages: 20 large blocks in a row, 4 bits saying which video, 16 the frame number.</summary>
internal static class Blocks
{
    public const int PageCamera = 1;
    public const int PageScreen = 2;
    public const int ServerCamera = 3;
    public const int ServerScreen = 4;

    public static void Write(Span<byte> luma, int width, int height, int source, int number)
    {
        int bits = (source << 16) | (number & 0xFFFF);
        for (int y = 0; y < height / 4; y++)
        {
            for (int block = 0; block < 20; block++)
            {
                int from = block * width / 20;
                luma.Slice((y * width) + from, ((block + 1) * width / 20) - from)
                    .Fill((bits & (1 << (19 - block))) != 0 ? (byte)235 : (byte)16);
            }
        }
    }

    public static (int Source, int Number) Read(in VideoFrame frame)
    {
        ReadOnlySpan<byte> luma = frame.Y.Data.Span;
        int width = frame.Format.Width;
        int row = frame.Format.Height / 8 * frame.Y.Stride;
        int bits = 0;
        for (int block = 0; block < 20; block++)
        {
            bits = (bits << 1) | (luma[row + (((2 * block) + 1) * width / 40)] > 128 ? 1 : 0);
        }

        return (bits >> 16, bits & 0xFFFF);
    }
}

/// <summary>The video calls of the harness, by call id.</summary>
internal sealed class VideoCalls
{
    private readonly ConcurrentDictionary<string, VideoProbe> calls = new();

    public Task RunAsync(WebRtcCall call, CancellationToken cancellationToken)
    {
        var probe = new VideoProbe(call);
        calls[call.Id] = probe;
        return probe.RunAsync(cancellationToken);
    }

    public object? Status(string id) => calls.TryGetValue(id, out VideoProbe? probe) ? probe.Status() : null;
}

internal sealed class VideoProbe(WebRtcCall call)
{
    private readonly object gate = new();
    private readonly Received camera = new(Blocks.PageCamera);
    private readonly Received screen = new(Blocks.PageScreen);
    private readonly Heard voice = new();
    private readonly System.Diagnostics.Stopwatch connected = new();
    private int cameraWritten;
    private int screenWritten;
    private string? error;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await call.WaitForConnectedAsync(cancellationToken);
            connected.Start();
            using var ended = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task[] work =
            [
                ReadVideoAsync(call.Video, camera, ended.Token),
                ReadVideoAsync(call.Screen, screen, ended.Token),
                ReadAudioAsync(ended.Token),
                WriteVideoAsync(ended.Token),
                WriteToneAsync(ended.Token)
            ];
            await call.WaitForEndAsync(cancellationToken);
            await ended.CancelAsync();
            await Task.WhenAll(work);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
        }
    }

    public object Status()
    {
        lock (gate)
        {
            return new
            {
                state = call.State.ToString(),
                media = call.Media.ToString(),
                error,
                cameraWritten,
                screenWritten,
                camera = camera.Status(call.Video),
                screen = screen.Status(call.Screen),
                audio = voice.Status(call.Audio.State),
                audioLost = call.Audio.Statistics.LostPackets,
                roundTripMs = call.Statistics.RoundTripTime?.TotalMilliseconds,
                bandwidth = call.PeerConnection.Transport.Bandwidth,
                padding = call.PeerConnection.Transport.Statistics.PaddingPacketsSent
            };
        }
    }

    private async Task ReadVideoAsync(CallVideo video, Received received, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (OwnedVideoFrame owned in video.ReadAsync(cancellationToken))
            {
                using (owned)
                {
                    VideoFrame frame = owned.Frame;
                    (int source, int number) = Blocks.Read(frame);
                    lock (gate)
                    {
                        received.Add(source, number, frame, connected.Elapsed);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ReadAudioAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (AudioFrame frame in call.Audio.ReadAsync(cancellationToken))
            {
                lock (gate)
                {
                    voice.Add(frame.CaptureTime, connected.Elapsed);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // Both pictures at 30 frames a second, whether or not the browser takes them.
    private async Task WriteVideoAsync(CancellationToken cancellationToken)
    {
        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = 640, Height = 480 };
        byte[] cameraPixels = new byte[format.ByteLength];
        byte[] screenPixels = new byte[format.ByteLength];
        cameraPixels.AsSpan().Fill(128);
        screenPixels.AsSpan().Fill(128);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1.0 / 30));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                Blocks.Write(cameraPixels, format.Width, format.Height, Blocks.ServerCamera, ++cameraWritten);
                call.Video.Outbound.TryWrite(VideoFrame.CreateContiguous(format, cameraPixels));
                Blocks.Write(screenPixels, format.Width, format.Height, Blocks.ServerScreen, ++screenWritten);
                call.Screen.Outbound.TryWrite(VideoFrame.CreateContiguous(format, screenPixels));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task WriteToneAsync(CancellationToken cancellationToken)
    {
        IAudioSink sink = call.Audio.Outbound;
        AudioFormat format = sink.PreferredFormat!.Value;
        int samples = format.SampleRate / 50;
        byte[] pcm = new byte[samples * format.ChannelCount * 2];
        long position = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                for (int i = 0; i < samples; i++, position++)
                {
                    short value = (short)(Math.Sin(2 * Math.PI * 600 * position / format.SampleRate) * 8000);
                    for (int channel = 0; channel < format.ChannelCount; channel++)
                    {
                        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * format.ChannelCount) + channel) * 2), value);
                    }
                }

                sink.TryWrite(new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples });
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // CaptureTime against the time of arrival on the same clock: how long before its arrival a frame says it was captured.
    private sealed class Ages
    {
        private readonly List<double> recent = [];
        private int without;
        private double? firstAtMs;

        public void Add(TimeSpan? captureTime, TimeSpan now)
        {
            if (captureTime is not { } captured)
            {
                without++;
                return;
            }

            firstAtMs ??= now.TotalMilliseconds;
            recent.Add((now - captured).TotalMilliseconds);
            if (recent.Count > 200)
            {
                recent.RemoveAt(0);
            }
        }

        public object Status()
        {
            double[] sorted = [.. recent.Order()];
            return new
            {
                framesWithoutCaptureTime = without,
                firstCaptureTimeAtMs = firstAtMs,
                medianAgeMs = sorted.Length == 0 ? (double?)null : sorted[sorted.Length / 2]
            };
        }
    }

    private sealed class Received(int expected)
    {
        private readonly Ages ages = new();
        private readonly HashSet<int> numbers = [];
        private int frames;
        private int wrongSource;
        private int backwards;
        private int discontinuities;
        private int last = -1;
        private int first = -1;
        private int width;
        private int height;
        private int lastSource;

        public void Add(int source, int number, in VideoFrame frame, TimeSpan now)
        {
            frames++;
            lastSource = source;
            if (source != expected)
            {
                wrongSource++;
            }
            else
            {
                backwards += number < last ? 1 : 0;
                first = first < 0 ? number : first;
                last = number;
                numbers.Add(number);
            }

            discontinuities += (frame.Flags & VideoFrameFlags.Discontinuity) != 0 ? 1 : 0;
            (width, height) = (frame.Format.Width, frame.Format.Height);
            ages.Add(frame.CaptureTime, now);
        }

        public object Status(CallVideo video)
        {
            VideoStatistics statistics = video.Statistics;
            return new
            {
                state = video.State,
                frames,
                distinct = numbers.Count,
                first,
                last,
                backwards,
                wrongSource,
                lastSource,
                discontinuities,
                width,
                height,
                capture = ages.Status(),
                inbound = statistics.Inbound,
                written = statistics.Outbound.Source,
                sent = statistics.Outbound.Encodings[0]
            };
        }
    }

    private sealed class Heard
    {
        private readonly Ages ages = new();
        private int frames;

        public void Add(TimeSpan? captureTime, TimeSpan now)
        {
            frames++;
            ages.Add(captureTime, now);
        }

        public object Status(CallAudioState state) => new { state, frames, capture = ages.Status() };
    }
}
