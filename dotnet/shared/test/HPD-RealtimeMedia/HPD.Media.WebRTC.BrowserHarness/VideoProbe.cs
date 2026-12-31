// The video call of the harness: it plays a 600 Hz tone, writes a numbered camera and screen when told to, reads what the
// browser sends on call.Video, call.Screen and call.Audio, and reports every picture and every window of sound at
// /video/status. ci/browser-video.mjs drives it through /video/control.

using System.Buffers.Binary;
using System.Collections.Concurrent;
using HPD.Audio.Primitives;
using HPD.Calls;
using HPD.Calls.WebRTC;
using HPD.Media.RtpTransport;
using HPD.Video.Primitives;

/// <summary>The video calls of the harness, by call id.</summary>
internal sealed class VideoCalls
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<VideoProbe>> calls = new();

    /// <summary>Whether the next calls read the page's camera from the start; a call that does not, reads once told to.</summary>
    public volatile bool ReadCameraAtStart = true;

    public Task RunAsync(Call call, CancellationToken cancellationToken)
    {
        var probe = new VideoProbe(call, ReadCameraAtStart);
        // A page that starts over keeps its call id: the new call takes the old one's place.
        calls.AddOrUpdate(call.Id, static (_, made) => Made(made), static (_, entry, made) => entry.TrySetResult(made) ? entry : Made(made), probe);
        return probe.RunAsync(cancellationToken);
    }

    /// <summary>
    /// The call's probe. A browser's call reaches its handler once it is connected, which is after the page has its answer, so
    /// this waits for it.
    /// </summary>
    public async Task<VideoProbe?> FindAsync(string id)
    {
        try
        {
            return await Entry(id).Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    private TaskCompletionSource<VideoProbe> Entry(string id) => calls.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

    private static TaskCompletionSource<VideoProbe> Made(VideoProbe probe)
    {
        var entry = new TaskCompletionSource<VideoProbe>(TaskCreationOptions.RunContinuationsAsynchronously);
        entry.SetResult(probe);
        return entry;
    }
}

internal sealed class VideoProbe(Call call, bool readCameraAtStart)
{
    // The connection of a browser call, which has its own transport; a LiveKit call shares its room's.
    private readonly WebRtcCall? browser = call as WebRtcCall;

    private const int SoundRate = 48000;

    // When this call reached the harness: what tells it from an earlier one under the same id.
    private readonly double born = Now;

    private readonly object gate = new();
    private readonly Received camera = new(Source.PageCamera);
    private readonly Received screen = new(Source.PageScreen);
    private readonly Heard voice = new();
    private readonly Tone tone = new();
    private volatile bool writeCamera;
    private volatile int writeScreen;
    private readonly TaskCompletionSource readCamera = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int cameraWritten;
    private int avatarSeconds;
    private int screenWritten;
    private string? error;

    private static double Now => DateTimeOffset.UtcNow.Ticks / (double)TimeSpan.TicksPerMillisecond - 62135596800000d;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (readCameraAtStart)
            {
                readCamera.TrySetResult();
            }

            await call.WaitForConnectedAsync(cancellationToken);
            using var ended = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task[] work =
            [
                ReadCameraAsync(ended.Token),
                ReadVideoAsync(call.Screen, screen, ended.Token),
                ReadAudioAsync(ended.Token),
                Task.Run(() => WriteVideoAsync(ended.Token), CancellationToken.None),
                PlayToneAsync(ended.Token)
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

    public async Task<object> ControlAsync(string command, int value)
    {
        switch (command)
        {
            case "camera": writeCamera = value != 0; break;
            // The application says there is no picture for now; "camera" starts the next one.
            case "end":
                writeCamera = false;
                call.Video.EndPicture();
                break;
            // 0 for none, 1 for all 30 pictures a second, 2 for every other one.
            case "screen": writeScreen = value; break;
            case "read": readCamera.TrySetResult(); break;
            // What the application wants of the page's camera: this width at 10 pictures a second, or all of it for 0.
            case "want":
                call.Video.ReceiveRequest = value == 0 ? VideoReceiveRequest.Full : new VideoReceiveRequest { MaxWidth = value, MaxFrameRate = 10 };
                break;
            case "pause": return new { paused = (await call.Audio.PauseAsync()).Paused };
            case "resume": return new { resumed = call.Audio.Resume() };
            case "clear": return new { discardedMs = (await call.Audio.ClearAsync()).Discarded.TotalMilliseconds };
            case "avatar":
                // A clear ends the tone, and the avatar plays next.
                Volatile.Write(ref avatarSeconds, value);
                await call.Audio.ClearAsync();
                break;
            case "underrun": tone.Stall(TimeSpan.FromMilliseconds(value)); break;
            default: throw new ArgumentException($"Unknown command {command}.");
        }

        return new { done = command };
    }

    /// <summary>The counters, and every picture, window of sound and beep after the ones already read.</summary>
    public object Status(int cameraSince, int screenSince, int windowSince, int beepSince)
    {
        lock (gate)
        {
            return new
            {
                state = call.State.ToString(),
                peerRequest = call.Video.State.PeerRequest,
                sendPause = call.Video.State.SendPause.ToString(),
                failure = call.Failure?.ToString(),
                media = call.Media.ToString(),
                error,
                born,
                cameraWritten,
                screenWritten,
                camera = camera.Status(call.Video, cameraSince),
                screen = screen.Status(call.Screen, screenSince),
                audio = voice.Status(call.Audio.State, windowSince, beepSince),
                audioLost = call.Audio.Statistics.LostPackets,
                roundTripMs = call.Statistics.RoundTripTime?.TotalMilliseconds,
                bandwidth = browser?.PeerConnection.Transport.Bandwidth,
                padding = browser?.PeerConnection.Transport.Statistics.PaddingPacketsSent,
                // What the browser itself says of its times: [SSRC, NTP time (Unix ms), RTP timestamp] of the latest report of each stream.
                senderReports = (browser?.PeerConnection.Transport.Receivers ?? [])
                    .Select(static receiver => receiver.RemoteSenderReport)
                    .OfType<RtpRemoteSenderReport>()
                    .Select(static report => new[] { report.Ssrc, (report.NtpTimestamp / 4294967296.0 * 1000) - 2208988800000d, report.RtpTimestamp })
                    .ToArray()
            };
        }
    }

    private async Task ReadCameraAsync(CancellationToken cancellationToken)
    {
        try
        {
            await readCamera.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await ReadVideoAsync(call.Video, camera, cancellationToken);
    }

    private async Task ReadVideoAsync(CallVideo video, Received received, CancellationToken cancellationToken)
    {
        byte[] expected = new byte[Source.Width * Source.Height];
        try
        {
            await foreach (OwnedVideoFrame owned in video.ReadAsync(cancellationToken))
            {
                using (owned)
                {
                    VideoFrame frame = owned.Frame;
                    double now = Now;
                    (int source, int number) = Source.Read(frame);
                    double? psnr = Source.Psnr(frame, expected);
                    lock (gate)
                    {
                        received.Add(source, number, frame, now, psnr);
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
                    voice.Add(frame, Now);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // Both pictures at 30 frames a second of the source's own clock, whether or not the browser takes them.
    private async Task WriteVideoAsync(CancellationToken cancellationToken)
    {
        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = Source.Width, Height = Source.Height };
        byte[] cameraPixels = new byte[format.ByteLength];
        byte[] screenPixels = new byte[format.ByteLength];
        cameraPixels.AsSpan().Fill(128);
        screenPixels.AsSpan().Fill(128);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long last = -1;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                long due = (long)(clock.Elapsed.TotalSeconds * 30);
                if (due == last)
                {
                    continue;
                }

                last = due;
                TimeSpan capture = TimeSpan.FromSeconds(due / 30.0);
                if (writeCamera)
                {
                    Source.Render(cameraPixels, Source.ServerCamera, ++cameraWritten);
                    call.Video.Outbound.TryWrite(VideoFrame.CreateContiguous(format, cameraPixels) with { CaptureTime = capture });
                }

                if (writeScreen is > 0 and int every && due % every == 0)
                {
                    Source.Render(screenPixels, Source.ServerScreen, ++screenWritten);
                    call.Screen.Outbound.TryWrite(VideoFrame.CreateContiguous(format, screenPixels) with { CaptureTime = capture });
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // The voice: a playback, so that pause and clear act on it. A clear ends it, and the next one goes on.
    private async Task PlayToneAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await foreach (CallAudioState state in call.Audio.ReadStatesAsync(cancellationToken))
                {
                    if (state.CanSend)
                    {
                        break;
                    }
                }

                int avatar = Interlocked.Exchange(ref avatarSeconds, 0);
                if (avatar > 0)
                {
                    await call.PlayAsync(new Beeps(avatar), new Avatar(avatar), cancellationToken);
                }
                else
                {
                    await call.Audio.PlayAsync(tone, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (CallException) when (call.State is CallState.Closed or CallState.Failed)
        {
        }
    }

    /// <summary>A 600 Hz tone, 20 ms at a read, which can be told to deliver nothing for a while.</summary>
    private sealed class Tone : IAudioSource
    {
        private long position;
        private long stallTicks;

        public AudioFormat Format { get; } = new()
        {
            SampleRate = SoundRate,
            ChannelCount = 1,
            SampleFormat = AudioSampleFormat.Pcm16
        };

        public bool CanChangeFormat => false;

        public AudioSourceState State => AudioSourceState.Open;

        public void Stall(TimeSpan duration) => Interlocked.Exchange(ref stallTicks, duration.Ticks);

        public async ValueTask<AudioReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            long stall = Interlocked.Exchange(ref stallTicks, 0);
            if (stall > 0)
            {
                await Task.Delay(TimeSpan.FromTicks(stall), cancellationToken);
            }

            byte[] pcm = new byte[SoundRate / 50 * 2];
            for (int i = 0; i < SoundRate / 50; i++, position++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)(Math.Sin(2 * Math.PI * 600 * position / SoundRate) * 8000));
            }

            return new AudioReadResult { HasFrame = true, Frame = new AudioFrame { Data = pcm, Format = Format, SamplesPerChannel = SoundRate / 50 } };
        }

        public bool TryRead(out AudioFrame frame)
        {
            frame = default;
            return false;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>The avatar's voice: silence, and 100 ms of 600 Hz with each flash of <see cref="Avatar"/>'s pictures.</summary>
    private sealed class Beeps(int seconds) : IAudioSource
    {
        private int position;

        public AudioFormat Format { get; } = new()
        {
            SampleRate = SoundRate,
            ChannelCount = 1,
            SampleFormat = AudioSampleFormat.Pcm16
        };

        public bool CanChangeFormat => false;

        public AudioSourceState State => position < seconds * SoundRate ? AudioSourceState.Open : AudioSourceState.Completed;

        public ValueTask<AudioReadResult> ReadAsync(CancellationToken cancellationToken = default) =>
            new(TryRead(out AudioFrame frame) ? new AudioReadResult { HasFrame = true, Frame = frame } : default);

        public bool TryRead(out AudioFrame frame)
        {
            frame = default;
            if (position >= seconds * SoundRate)
            {
                return false;
            }

            byte[] pcm = new byte[SoundRate / 50 * 2];
            for (int i = 0; i < SoundRate / 50; i++, position++)
            {
                // Picture n is at (n - 1) / 30 s, and every thirtieth begins a flash.
                bool beep = position >= SoundRate * 29 / 30 && (position + (SoundRate / 30)) % SoundRate < SoundRate / 10;
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), beep ? (short)(Math.Sin(2 * Math.PI * 600 * position / SoundRate) * 8000) : (short)0);
            }

            frame = new AudioFrame { Data = pcm, Format = Format, SamplesPerChannel = SoundRate / 50 };
            return true;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>The avatar's pictures, as fast as they are read: <c>call.PlayAsync</c> gives each its time.</summary>
    private sealed class Avatar(int seconds) : IVideoSource
    {
        private readonly VideoFrameFormat format = new() { PixelFormat = VideoPixelFormat.I420, Width = Source.Width, Height = Source.Height };
        private readonly RecyclingVideoFramePool pool = new();
        private int number;

        public ValueTask<OwnedVideoFrame?> ReadAsync(CancellationToken cancellationToken = default) => new(Task.Run(Next, cancellationToken));

        private OwnedVideoFrame? Next()
        {
            if (number >= seconds * 30)
            {
                return null;
            }

            OwnedVideoFrame picture = pool.Rent(format);
            VideoFrame frame = picture.Frame;
            Source.Render(frame.Y.Data.Span, Source.ServerCamera, ++number);
            frame.U.Data.Span.Fill(128);
            frame.V.Data.Span.Fill(128);
            return new OwnedVideoFrame { Frame = frame with { CaptureTime = TimeSpan.FromSeconds((number - 1) / 30.0) }, Lease = picture.Lease };
        }

        public ValueTask DisposeAsync()
        {
            pool.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Received(int expected)
    {
        // [arrival (Unix ms), number, PSNR, width, CaptureTime (ms), flash, source, RTP timestamp]
        private readonly List<object?[]> pictures = [];
        private int wrongSource;
        private int height;

        public void Add(int source, int number, in VideoFrame frame, double now, double? psnr)
        {
            wrongSource += source != expected ? 1 : 0;
            height = frame.Format.Height;
            pictures.Add(
            [
                now, number, psnr, frame.Format.Width, frame.CaptureTime?.TotalMilliseconds, Source.Flash(frame) ? 1 : 0, source, frame.RtpTimestamp
            ]);
        }

        public object Status(CallVideo video, int since)
        {
            VideoStatistics statistics = video.Statistics;
            return new
            {
                state = video.State,
                frames = pictures.Count,
                wrongSource,
                height,
                pictures = pictures.Skip(since).ToArray(),
                inbound = statistics.Inbound,
                written = statistics.Outbound.Source,
                sent = statistics.Outbound.Encodings[0],
                sizes = statistics.Outbound.Encodings
            };
        }
    }

    /// <summary>
    /// What arrives on call.Audio: the SNR of the page's 440 Hz tone over 200 ms windows (100 ms apart), how much of 1500 Hz is
    /// in each (the tone of a second audio section, which must never be there), the start of each beep on the call's timeline,
    /// and how much of that timeline no frame covers.
    /// </summary>
    private sealed class Heard
    {
        private readonly List<short> window = [];
        // [arrival (Unix ms), SNR of 440 Hz, amplitude of 440 Hz, amplitude of 1500 Hz, loudness (RMS) of everything]
        private readonly List<double[]> windows = [];
        // [CaptureTime (ms), arrival (Unix ms)]
        private readonly List<double[]> beeps = [];
        private int frames;
        private int framesWithoutCaptureTime;
        private double? nextCaptureMs;
        private double missingMs;
        private double? lastArrivalMs;
        private double longestArrivalGapMs;
        private int quiet;
        private int rate = SoundRate;

        public void Add(in AudioFrame frame, double now)
        {
            frames++;
            longestArrivalGapMs = lastArrivalMs is { } before ? Math.Max(longestArrivalGapMs, now - before) : 0;
            lastArrivalMs = now;
            rate = frame.Format.SampleRate;
            double? captureMs = frame.CaptureTime?.TotalMilliseconds;
            if (captureMs is { } captured)
            {
                if (nextCaptureMs is { } due && captured - due > 30)
                {
                    missingMs += captured - due;
                }

                nextCaptureMs = captured + frame.Duration.TotalMilliseconds;
            }
            else
            {
                framesWithoutCaptureTime++;
            }

            ReadOnlySpan<byte> data = frame.Data.Span;
            int stride = frame.Format.ChannelCount * 2;
            for (int offset = 0, index = 0; offset < data.Length; offset += stride, index++)
            {
                short sample = BinaryPrimitives.ReadInt16LittleEndian(data[offset..]);
                window.Add(sample);
                if (Math.Abs((int)sample) > 4000)
                {
                    // A beep starts after at least 300 ms without one.
                    if (quiet > rate * 3 / 10 && captureMs is { } start)
                    {
                        beeps.Add([start + (index * 1000.0 / rate), now]);
                    }

                    quiet = 0;
                }
                else
                {
                    quiet++;
                }
            }

            while (window.Count >= rate / 5)
            {
                short[] samples = [.. window.Take(rate / 5)];
                window.RemoveRange(0, rate / 10);
                (double snr, double amplitude) = SipBridge.SineSnr(samples, rate, 440);
                (_, double other) = SipBridge.SineSnr(samples, rate, 1500);
                // A window of digital silence has no ratio; JSON has no infinity.
                double loudness = Math.Sqrt(samples.Average(static sample => (double)sample * sample));
                windows.Add([now, double.IsFinite(snr) ? Math.Round(snr, 2) : -99, Math.Round(amplitude), Math.Round(other), Math.Round(loudness)]);
            }
        }

        public object Status(CallAudioState state, int windowSince, int beepSince) => new
        {
            state,
            frames,
            framesWithoutCaptureTime,
            missingMs,
            longestArrivalGapMs,
            windows = windows.Skip(windowSince).ToArray(),
            beeps = beeps.Skip(beepSince).ToArray()
        };
    }
}
