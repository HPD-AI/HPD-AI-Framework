// The bridge paths of ci/bridge-paths.mjs (V-S8 design 7, rows 5, 7 to 10 and 14): POST /bridge/arm, then two pages call
// /video/offer (or /video/sharp/offer, and the same under /shaped) and are joined with CallBridge; POST /bridge/arm?phone=true
// joins the next page's call with a SIP phone in this process instead. /bridge/status says what the bridge, the calls and the
// phone saw; POST /bridge/play plays a tone to one side.

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using HPD.Audio.Primitives;
using HPD.Calls;
using HPD.Calls.Bridging;
using HPD.Calls.Sip;
using HPD.Calls.WebRTC;
using HPD.Media.Sip;
using HPD.RealtimeMedia;
using HPD.Video.Primitives;

internal sealed class BridgeHarness : ICallBridgeTap
{
    private readonly object gate = new();
    private readonly List<WebRtcCall> pages = [];
    private readonly List<object?[]> handed = [];
    private readonly List<double[]> phoneHeard = [];
    private readonly Flow pageVoice = new();
    private readonly Flow phoneVoice = new();
    private bool armed;
    private bool phoneNext;
    private CallBridge? bridge;
    private Call? first;
    private Call? second;
    private Phone? phone;
    private string? error;

    /// <summary>Gets whether the next browser call belongs to a bridge.</summary>
    public bool Armed
    {
        get
        {
            lock (gate)
            {
                return armed;
            }
        }
    }

    /// <summary>The next browser call waits for a second one, or with <paramref name="withPhone"/> is joined with the phone.</summary>
    public async Task<object> ArmAsync(bool withPhone)
    {
        CallBridge? old;
        lock (gate)
        {
            armed = true;
            phoneNext = withPhone;
            old = pages.Count == 0 ? bridge : null;
            if (pages.Count == 0)
            {
                (bridge, first, second, error) = (null, null, null, null);
                handed.Clear();
                phoneHeard.Clear();
                pageVoice.Clear();
                phoneVoice.Clear();
            }
        }

        if (old is not null)
        {
            await old.DisposeAsync();
        }

        if (withPhone)
        {
            phone ??= await Phone.StartAsync(this);
        }

        return new { armed = true };
    }

    public async Task RunAsync(WebRtcCall call, CancellationToken cancellationToken)
    {
        try
        {
            WebRtcCall? partner = null;
            bool withPhone;
            lock (gate)
            {
                armed = false;
                withPhone = phoneNext;
                if (!withPhone)
                {
                    if (pages.Count == 0)
                    {
                        pages.Add(call);
                        first = call;
                    }
                    else
                    {
                        partner = pages[0];
                        pages.Clear();
                        second = call;
                    }
                }
            }

            Call other;
            if (withPhone)
            {
                await call.WaitForConnectedAsync(cancellationToken);
                other = await phone!.DialAsync(cancellationToken);
                lock (gate)
                {
                    (first, second) = (call, other);
                }

                Start(call, other);
            }
            else if (partner is not null)
            {
                Start(partner, call);
            }

            await call.WaitForEndAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            lock (gate)
            {
                error = exception.GetType().Name + ": " + exception.Message;
            }
        }
        finally
        {
            lock (gate)
            {
                pages.Remove(call);
            }
        }
    }

    public object Play(string side, int hertz, int milliseconds)
    {
        Call? call;
        lock (gate)
        {
            call = side == "first" ? first : second;
        }

        AudioFormat format = new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 48000, ChannelCount = 1 };
        var tone = new short[48 * milliseconds];
        for (int i = 0; i < tone.Length; i++)
        {
            tone[i] = (short)(8000 * Math.Sin(2 * Math.PI * hertz * i / 48000));
        }

        Task<AudioPlaybackResult> playing = call!.Audio.PlayAsync(tone, format);
        _ = playing.ContinueWith(
            done =>
            {
                lock (gate)
                {
                    error ??= done.IsFaulted ? done.Exception!.GetBaseException().Message : null;
                }
            },
            TaskScheduler.Default);
        return new { playing = true };
    }

    public void OnPicture(Call from, CallBridgeMedia medium, in VideoFrameView frame)
    {
        // Which picture of which video it is, from the number blocks of Source.cs.
        int width = frame.Format.Width;
        ReadOnlySpan<byte> row = frame.Y.Slice(frame.StrideY * (frame.Format.Height >> 3), width);
        int bits = 0;
        for (int block = 0; block < 20; block++)
        {
            bits = (bits << 1) | (row[((2 * block) + 1) * width / 40] > 128 ? 1 : 0);
        }

        lock (gate)
        {
            if (handed.Count < 20000)
            {
                handed.Add([Now(), ReferenceEquals(from, first) ? "first" : "second", medium.ToString(), bits >> 16, bits & 0xffff, width]);
            }
        }
    }

    public void OnAudio(Call from, CallBridgeMedia medium, in AudioFrameView frame)
    {
        lock (gate)
        {
            if (medium == CallBridgeMedia.Voice && ReferenceEquals(from, first))
            {
                pageVoice.Add(Now(), frame.Data, frame.SamplesPerChannel * 1000.0 / frame.Format.SampleRate, frame.RecoveryKind);
            }
        }
    }

    public object Status(int handedFrom, int heardFrom)
    {
        lock (gate)
        {
            using var process = Process.GetCurrentProcess();
            return new
            {
                error,
                bridged = bridge is not null,
                completed = bridge?.Completion.IsCompleted,
                failure = bridge?.Completion.Exception?.GetBaseException().ToString(),
                endedBy = bridge?.EndedBy is { } ender ? (ReferenceEquals(ender, first) ? "first" : "second") : null,
                statistics = bridge?.Statistics,
                first = Leg(first),
                second = Leg(second),
                handed = handed.Skip(handedFrom).ToArray(),
                phoneHeard = phoneHeard.Skip(heardFrom).ToArray(),
                pageVoice = pageVoice.Last(4000),
                phoneVoice = phoneVoice.Last(4000),
                processorSeconds = process.TotalProcessorTime.TotalSeconds,
                at = Now()
            };
        }
    }

    private static object? Leg(Call? call) => call is null ? null : new
    {
        id = call.Id,
        state = call.State.ToString(),
        camera = Video(call.Video),
        screen = Video(call.Screen),
        screenAudio = call.ScreenAudio.IsSupported ? call.ScreenAudio.State.ToString() : null
    };

    private static object? Video(CallVideo video) => !video.IsSupported ? null : new
    {
        canReceive = video.State.CanReceive,
        canSend = video.State.CanSend,
        inboundFrames = video.Statistics.Inbound.Frames,
        inboundDecoded = video.Statistics.Inbound,
        skippedFrames = video.Statistics.Outbound.Source.SkippedFrames,
        sentFrames = video.Statistics.Outbound.Encodings.Sum(encoding => encoding.Frames)
    };

    private void Start(Call one, Call other)
    {
        CallBridge started = CallBridge.Start(one, other, new CallBridgeOptions { Tap = this });
        lock (gate)
        {
            bridge = started;
        }
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    // How a sound came in: when each piece did, how long it is, whether it is quiet, and whether it was made up for a loss.
    private sealed class Flow
    {
        private readonly List<(long At, double Ms, bool Quiet, bool Recovered)> pieces = [];

        public void Clear() => pieces.Clear();

        public void Add(long at, ReadOnlySpan<byte> pcm, double milliseconds, AudioRecoveryKind recovery)
        {
            int loudest = 0;
            for (int i = 0; i + 1 < pcm.Length; i += 2)
            {
                loudest = Math.Max(loudest, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(pcm[i..])));
            }

            pieces.Add((at, milliseconds, loudest < 500, recovery != AudioRecoveryKind.None));
        }

        /// <summary>The last <paramref name="span"/> ms: a source that keeps up gives as many ms of sound.</summary>
        public object Last(int span)
        {
            long from = Now() - span;
            var last = pieces.Where(piece => piece.At >= from).ToList();
            return new
            {
                ofMs = span,
                soundMs = Math.Round(last.Sum(piece => piece.Ms)),
                quietMs = Math.Round(last.Where(piece => piece.Quiet).Sum(piece => piece.Ms)),
                recoveredMs = Math.Round(last.Where(piece => piece.Recovered).Sum(piece => piece.Ms)),
                longestWaitMs = last.Zip(last.Skip(1), (one, next) => next.At - one.At).DefaultIfEmpty().Max()
            };
        }
    }

    // A phone on loopback with its own call host: it sends a 600 Hz tone and measures the browser's 440 Hz tone.
    private sealed class Phone
    {
        private SipEndpoint caller = null!;
        private string address = string.Empty;

        public static async Task<Phone> StartAsync(BridgeHarness harness)
        {
            var phone = new Phone();
            SipEndpoint answering = await EndpointAsync("phone", new CallHost(harness.AnswerPhoneAsync));
            phone.address = "127.0.0.1:" + answering.Stack.Listeners[0].BoundEndPoint.Port;
            phone.caller = await EndpointAsync("bridge", new CallHost((call, token) => call.WaitForEndAsync(token)));
            return phone;
        }

        public async Task<Call> DialAsync(CancellationToken cancellationToken) =>
            await caller.PlaceCallAsync(new SipDialRequest { To = $"sip:phone@{address}", From = "hpd" }, cancellationToken);

        private static async Task<SipEndpoint> EndpointAsync(string name, CallHost host)
        {
            var endpoint = new SipEndpoint(host, new SipEndpointOptions
            {
                Name = name,
                Listeners = [new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = new IPEndPoint(IPAddress.Loopback, 0) }],
                Calls = RealtimeMediaDefaults.Sip with { BindAddress = IPAddress.Loopback, Inactivity = null },
                Trunks =
                [
                    new SipTrunk { Name = "loopback", Inbound = new SipInboundTrunk { AllowedSources = [SipAddressRange.Parse("127.0.0.0/8")] } }
                ],
                Stack = new SipStackOptions { Listeners = [], UserAgent = "HPD-BrowserHarness-Phone" }
            });
            await endpoint.StartAsync();
            return endpoint;
        }
    }

    private async Task AnswerPhoneAsync(Call call, CancellationToken cancellationToken)
    {
        await call.WaitForConnectedAsync(cancellationToken);
        _ = Task.Run(async () =>
        {
            AudioFormat format = call.Audio.Outbound.PreferredFormat!.Value;
            int samples = format.SampleRate / 50;
            var pcm = new byte[samples * 2];
            long sample = 0;
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
            while (call.End is null && await timer.WaitForNextTickAsync())
            {
                for (int i = 0; i < samples; i++, sample++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)(Math.Sin(2 * Math.PI * 600 * sample / format.SampleRate) * 8000));
                }

                _ = call.Audio.Outbound.TryWrite(new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples });
            }
        });

        var held = new List<short>();
        await foreach (AudioFrame frame in call.Audio.ReadAsync(cancellationToken))
        {
            ReadOnlySpan<byte> data = frame.Data.Span;
            lock (gate)
            {
                phoneVoice.Add(Now(), data, frame.Duration.TotalMilliseconds, frame.RecoveryKind);
            }

            for (int offset = 0; offset + 1 < data.Length; offset += 2 * frame.Format.ChannelCount)
            {
                held.Add(BinaryPrimitives.ReadInt16LittleEndian(data[offset..]));
            }

            while (held.Count >= frame.Format.SampleRate / 5)
            {
                short[] window = held.Take(frame.Format.SampleRate / 5).ToArray();
                held.RemoveRange(0, window.Length / 2);
                (double snr, double amplitude) = SipBridge.OwnTone(window, frame.Format.SampleRate, 440);
                lock (gate)
                {
                    phoneHeard.Add([Now(), snr, amplitude]);
                }
            }
        }
    }
}
